using BadCut.Core.Time;
using FFmpeg.AutoGen;

namespace BadCut.Decode;

/// <summary>
/// In-process audio decoding for live playback (Milestone 2, step 5): one audio stream of a file, as interleaved
/// stereo float at <see cref="OutputRate"/>, from a sample-accurate position.
///
/// It reproduces what the exporter's FFmpeg graph does per clip: `-ss t` trims the source at sample t (we seek a bit
/// earlier, decode, and drop exactly the samples before t), then `aresample` + `aformat=stereo` convert rate and
/// channels with libswresample's DEFAULT settings (same library, same defaults, same result). Times are flicks from
/// the container start, like <see cref="VideoDecoder"/>. Not thread-safe.
/// </summary>
public sealed unsafe class AudioDecoder : IDisposable
{
    private AVFormatContext* _fmt;
    private AVCodecContext* _codec;
    private SwrContext* _swr;
    private AVPacket* _packet;
    private AVFrame* _frame;
    private readonly int _stream;
    private readonly Rational _timeBase;
    private readonly long _startOffset;
    private readonly double _speed;
    private bool _draining, _eof, _flushed;
    private long _dropBefore = long.MinValue;      // source time (flicks): samples earlier than this are discarded
    private long _position = long.MinValue;        // source-sample index of the next decoded sample (MinValue = unknown)
    private float[] _fifo = new float[16384];       // converted output waiting to be read (interleaved L/R)
    private int _fifoFrames;

    public string Path { get; }
    public int OutputRate { get; }
    public int SourceRate { get; }
    public int SourceChannels { get; }

    /// <param name="audioStream">Audio-relative stream index (FFmpeg a:N), as Clip.AudioStream.</param>
    /// <param name="speed">Varispeed (pitch follows speed), like the exporter's asetrate path. 1 = normal.</param>
    public static AudioDecoder Open(string path, int audioStream = 0, int outputRate = 48000, double speed = 1.0)
    {
        if (!NativeFfmpeg.TryInitialize()) throw new NativeDecodeException("Native decoding unavailable: " + NativeFfmpeg.Status);
        return new AudioDecoder(path, audioStream, outputRate, speed);
    }

    private AudioDecoder(string path, int audioStream, int outputRate, double speed)
    {
        Path = path;
        OutputRate = outputRate;
        _speed = speed;
        try
        {
            AVFormatContext* fmt = null;
            NativeFfmpeg.ThrowIfError(ffmpeg.avformat_open_input(&fmt, path, null, null), $"Open '{System.IO.Path.GetFileName(path)}'");
            _fmt = fmt;
            NativeFfmpeg.ThrowIfError(ffmpeg.avformat_find_stream_info(_fmt, null), "Read stream info");
            _stream = -1;
            for (int i = 0, n = 0; i < _fmt->nb_streams; i++)
                if (_fmt->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && n++ == audioStream) { _stream = i; break; }
            if (_stream < 0) throw new NativeDecodeException($"'{System.IO.Path.GetFileName(path)}' has no audio stream {audioStream + 1}.");

            var st = _fmt->streams[_stream];
            _timeBase = new Rational(st->time_base.num, st->time_base.den);
            _startOffset = _fmt->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : Flicks.FromTimebase(_fmt->start_time, new Rational(1, ffmpeg.AV_TIME_BASE));
            var codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
            if (codec == null) throw new NativeDecodeException($"No decoder for {ffmpeg.avcodec_get_name(st->codecpar->codec_id)}.");
            _codec = ffmpeg.avcodec_alloc_context3(codec);
            NativeFfmpeg.ThrowIfError(ffmpeg.avcodec_parameters_to_context(_codec, st->codecpar), "Codec parameters");
            _codec->pkt_timebase = st->time_base;
            NativeFfmpeg.ThrowIfError(ffmpeg.avcodec_open2(_codec, codec, null), "Open audio decoder");
            SourceRate = _codec->sample_rate;
            SourceChannels = _codec->ch_layout.nb_channels;
            _packet = ffmpeg.av_packet_alloc();
            _frame = ffmpeg.av_frame_alloc();
            ResetResampler();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The next <see cref="Read"/> starts exactly at source time <paramref name="time"/> (flicks).</summary>
    public void Seek(long time)
    {
        // Seek exactly like the FFmpeg CLI's -ss (container-level avformat_seek_file to the target, nothing later), then
        // drop to `time`. Same call, same landing frame: in containers with coarse timestamps (MKV: milliseconds) the
        // landing frame decides the sample alignment, and the exporter's per-clip -ss is what we must match.
        long us = Flicks.ToTimebase(Math.Max(0, time) + _startOffset, new Rational(1, ffmpeg.AV_TIME_BASE));
        if (ffmpeg.avformat_seek_file(_fmt, -1, long.MinValue, us, us, 0) < 0)
            ffmpeg.av_seek_frame(_fmt, _stream, long.MinValue + 1, ffmpeg.AVSEEK_FLAG_BACKWARD | ffmpeg.AVSEEK_FLAG_ANY);
        ffmpeg.avcodec_flush_buffers(_codec);
        _draining = _eof = _flushed = false;
        _fifoFrames = 0;
        _dropBefore = time;
        _position = long.MinValue;                     // re-anchor on the first frame after the seek
        ResetResampler();                              // a fresh resampler starts on the first kept sample, like -ss
    }

    /// <summary>Fills <paramref name="stereo"/> (interleaved L, R) and returns the frames written; fewer only at the end.</summary>
    public int Read(Span<float> stereo)
    {
        int want = stereo.Length / 2;
        while (_fifoFrames < want && !_flushed) DecodeMore();
        int n = Math.Min(want, _fifoFrames);
        _fifo.AsSpan(0, n * 2).CopyTo(stereo);
        Array.Copy(_fifo, n * 2, _fifo, 0, (_fifoFrames - n) * 2);
        _fifoFrames -= n;
        return n;
    }

    private void DecodeMore()
    {
        if (_eof) { Convert(null, 0); _flushed = true; return; }       // drain the resampler's tail
        int ret = ffmpeg.avcodec_receive_frame(_codec, _frame);
        if (ret == 0) { Consume(); ffmpeg.av_frame_unref(_frame); return; }
        if (ret == ffmpeg.AVERROR_EOF) { _eof = true; return; }
        if (ret != ffmpeg.AVERROR(ffmpeg.EAGAIN)) NativeFfmpeg.ThrowIfError(ret, "Decode audio");
        if (_draining) { _eof = true; return; }
        ret = ffmpeg.av_read_frame(_fmt, _packet);
        if (ret == ffmpeg.AVERROR_EOF) { _draining = true; ffmpeg.avcodec_send_packet(_codec, null); return; }
        NativeFfmpeg.ThrowIfError(ret, "Read audio");
        try
        {
            if (_packet->stream_index == _stream)
            {
                ret = ffmpeg.avcodec_send_packet(_codec, _packet);
                if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN) && ret != ffmpeg.AVERROR_INVALIDDATA) NativeFfmpeg.ThrowIfError(ret, "Decode audio packet");
            }
        }
        finally { ffmpeg.av_packet_unref(_packet); }
    }

    /// <summary>
    /// Drops samples before the seek target, then resamples the rest into the FIFO. Positions are counted in samples
    /// from the first frame's timestamp, like the FFmpeg CLI does: per-frame timestamps can be coarse (MKV stores
    /// milliseconds, ±22 samples at 44.1 kHz), the sample count is exact.
    /// </summary>
    private void Consume()
    {
        int n = _frame->nb_samples, skip = 0;
        if (_position == long.MinValue)
        {
            long pts = _frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? _frame->best_effort_timestamp : _frame->pts;
            _position = pts == ffmpeg.AV_NOPTS_VALUE ? 0 : Flicks.RoundDiv((Int128)(Flicks.FromTimebase(pts, _timeBase) - _startOffset) * SourceRate, Flicks.PerSecond);
        }
        long frameStart = _position;
        _position += n;
        if (_dropBefore != long.MinValue)
        {
            long target = Flicks.RoundDiv((Int128)_dropBefore * SourceRate, Flicks.PerSecond);
            long drop = target - frameStart;
            if (drop >= n) return;                                      // entirely before the target
            skip = (int)Math.Max(0, drop);
            _dropBefore = long.MinValue;                               // the rest of the stream is kept
        }
        int bps = ffmpeg.av_get_bytes_per_sample((AVSampleFormat)_frame->format);
        bool planar = ffmpeg.av_sample_fmt_is_planar((AVSampleFormat)_frame->format) != 0;
        int planes = planar ? _frame->ch_layout.nb_channels : 1;
        var input = stackalloc byte*[planes];
        for (int p = 0; p < planes; p++)
            input[p] = _frame->extended_data[p] + (long)skip * bps * (planar ? 1 : _frame->ch_layout.nb_channels);
        Convert(input, n - skip);
    }

    private void Convert(byte** input, int count)
    {
        int room = ffmpeg.swr_get_out_samples(_swr, count) + 32;
        EnsureFifo(_fifoFrames + room);
        fixed (float* fifo = _fifo)
        {
            byte* dst = (byte*)(fifo + _fifoFrames * 2);
            int got = ffmpeg.swr_convert(_swr, &dst, room, input, count);
            NativeFfmpeg.ThrowIfError(got, "Resample audio");
            _fifoFrames += got;
        }
    }

    private void EnsureFifo(int frames)
    {
        if (_fifo.Length >= frames * 2) return;
        Array.Resize(ref _fifo, Math.Max(frames * 2, _fifo.Length * 2));
    }

    private void ResetResampler()
    {
        if (_swr != null) { var old = _swr; ffmpeg.swr_free(&old); _swr = null; }
        AVChannelLayout stereo;
        ffmpeg.av_channel_layout_default(&stereo, 2);
        SwrContext* swr = null;
        var inLayout = _codec->ch_layout;
        int inRate = (int)Math.Round(_codec->sample_rate * _speed);    // varispeed = reinterpret the rate (asetrate)
        NativeFfmpeg.ThrowIfError(ffmpeg.swr_alloc_set_opts2(&swr, &stereo, AVSampleFormat.AV_SAMPLE_FMT_FLT, OutputRate,
            &inLayout, _codec->sample_fmt, inRate, 0, null), "Configure resampler");
        NativeFfmpeg.ThrowIfError(ffmpeg.swr_init(swr), "Start resampler");
        _swr = swr;
    }

    public void Dispose()
    {
        if (_swr != null) { var s = _swr; ffmpeg.swr_free(&s); _swr = null; }
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
        if (_packet != null) { var p = _packet; ffmpeg.av_packet_free(&p); _packet = null; }
        if (_codec != null) { var c = _codec; ffmpeg.avcodec_free_context(&c); _codec = null; }
        if (_fmt != null) { var f = _fmt; ffmpeg.avformat_close_input(&f); _fmt = null; }
    }
}
