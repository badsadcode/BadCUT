using BadCut.Core.Time;
using FFmpeg.AutoGen;

namespace BadCut.Decode;

/// <summary>What the decoder found in the file (video stream only; audio is the audio engine's job, step 5).</summary>
public sealed record VideoStreamInfo(
    int Width, int Height, string Codec, string PixelFormat, bool HasAlpha,
    Rational TimeBase, Rational AverageFrameRate,
    /// <summary>Container duration in flicks (0 when unknown).</summary>
    long Duration,
    /// <summary>Rotation metadata in degrees. NOT applied here: the compositor (step 3) rotates.</summary>
    int Rotation);

/// <summary>One decoded picture as straight-alpha BGRA (4 bytes/pixel, rows tightly packed).</summary>
public sealed class DecodedFrame
{
    /// <summary>Source time of this frame in flicks, relative to the file's start (what the exporter's -ss uses).</summary>
    public required long Time { get; init; }
    /// <summary>The stream's raw timestamp, for tests and diagnostics.</summary>
    public required long Pts { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required byte[] Bgra { get; init; }
    public bool IsKeyFrame { get; init; }
    /// <summary>
    /// The source times this frame is on screen: [ShownFrom, ShownUntil). ShownUntil is the next frame's time
    /// (long.MaxValue for the last frame); the FIRST frame also covers everything before it (ShownFrom = long.MinValue).
    /// This is what lets the frame cache answer "what's on screen at t" without the decoder.
    /// </summary>
    public required long ShownFrom { get; init; }
    public required long ShownUntil { get; init; }
    public bool IsShownAt(long time) => time >= ShownFrom && time < ShownUntil;
    public long SizeBytes => Bgra.LongLength;
}

/// <summary>
/// In-process video decoding with frame-accurate random access (Milestone 2, step 1: CPU decode).
///
/// Time rule (the engine's contract, shared with the CLI exporter): the frame shown at source time t is the LAST
/// frame whose timestamp is ≤ t, where t is measured from the container's start_time. Before the first frame you
/// get the first frame; past the last you get the last.
///
/// Seeking = jump to the keyframe at or before t, then decode forward. Nearby forward requests (playback,
/// scrubbing right) just keep decoding without a seek. Not thread-safe: FrameServer gives each file its own worker thread and decoder.
/// </summary>
public sealed unsafe class VideoDecoder : IDisposable
{
    /// <summary>Requests up to this far ahead of the current position decode forward instead of seeking.</summary>
    public static readonly long ForwardDecodeLimit = Flicks.PerSecond * 2;

    private AVFormatContext* _fmt;
    private AVCodecContext* _codec;
    private SwsContext* _sws;
    private AVPacket* _packet;
    private AVFrame* _work;       // receives the next decoded frame
    private AVFrame* _held;       // latest frame with Time <= the last request (what is "on screen")
    private AVFrame* _ahead;      // first frame past the last request, kept for the next call
    private AVFrame* _rgb;        // conversion target
    private readonly int _stream;
    private readonly Rational _timeBase;
    private readonly long _startOffset;          // container start_time in flicks
    private bool _draining, _eof;
    private long _heldTime = long.MinValue, _aheadTime = long.MinValue;
    private DecodedFrame? _heldConverted;

    public VideoStreamInfo Info { get; }
    public string Path { get; }
    /// <summary>Time of the first frame in the stream (requests before it get this frame).</summary>
    public long FirstFrameTime { get; }

    public static VideoDecoder Open(string path)
    {
        if (!NativeFfmpeg.TryInitialize()) throw new NativeDecodeException("Native decoding unavailable: " + NativeFfmpeg.Status);
        return new VideoDecoder(path);
    }

    private VideoDecoder(string path)
    {
        Path = path;
        try
        {
            AVFormatContext* fmt = null;
            NativeFfmpeg.ThrowIfError(ffmpeg.avformat_open_input(&fmt, path, null, null), $"Open '{System.IO.Path.GetFileName(path)}'");
            _fmt = fmt;
            NativeFfmpeg.ThrowIfError(ffmpeg.avformat_find_stream_info(_fmt, null), "Read stream info");

            // Same choice as MediaProbe: the first video stream that is not cover art.
            _stream = -1;
            for (int i = 0; i < _fmt->nb_streams; i++)
            {
                var s = _fmt->streams[i];
                if (s->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && (s->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0) { _stream = i; break; }
            }
            if (_stream < 0) throw new NativeDecodeException($"'{System.IO.Path.GetFileName(path)}' has no video stream.");
            var st = _fmt->streams[_stream];
            _timeBase = new Rational(st->time_base.num, st->time_base.den);
            _startOffset = _fmt->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : Flicks.FromTimebase(_fmt->start_time, new Rational(1, ffmpeg.AV_TIME_BASE));

            var codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
            if (codec == null) throw new NativeDecodeException($"No decoder for {ffmpeg.avcodec_get_name(st->codecpar->codec_id)}.");
            _codec = ffmpeg.avcodec_alloc_context3(codec);
            NativeFfmpeg.ThrowIfError(ffmpeg.avcodec_parameters_to_context(_codec, st->codecpar), "Codec parameters");
            _codec->pkt_timebase = st->time_base;
            _codec->thread_count = 0;                                            // auto
            _codec->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
            NativeFfmpeg.ThrowIfError(ffmpeg.avcodec_open2(_codec, codec, null), "Open decoder");

            _packet = ffmpeg.av_packet_alloc();
            _work = ffmpeg.av_frame_alloc();
            _held = ffmpeg.av_frame_alloc();
            _ahead = ffmpeg.av_frame_alloc();
            _rgb = ffmpeg.av_frame_alloc();
            _sws = ffmpeg.sws_alloc_context();

            var pixFmt = (AVPixelFormat)st->codecpar->format;
            var desc = ffmpeg.av_pix_fmt_desc_get(pixFmt);
            bool alpha = desc != null && (desc->flags & ffmpeg.AV_PIX_FMT_FLAG_ALPHA) != 0;
            var avg = st->avg_frame_rate.den != 0 && st->avg_frame_rate.num != 0 ? new Rational(st->avg_frame_rate.num, st->avg_frame_rate.den) : new Rational(0, 1);
            long duration = _fmt->duration > 0 ? Flicks.FromTimebase(_fmt->duration, new Rational(1, ffmpeg.AV_TIME_BASE)) : 0;
            Info = new VideoStreamInfo(st->codecpar->width, st->codecpar->height, ffmpeg.avcodec_get_name(st->codecpar->codec_id),
                ffmpeg.av_get_pix_fmt_name(pixFmt) ?? "?", alpha, _timeBase, avg, duration, ReadRotation(st));

            // Peek at the first frame so every frame can tell whether it is the first (see DecodedFrame.ShownFrom).
            if (!PeekAhead()) throw new NativeDecodeException($"No video frames in '{System.IO.Path.GetFileName(path)}'.");
            FirstFrameTime = _aheadTime;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Source time (flicks from the container start) of a raw stream timestamp.</summary>
    public long TimeOf(long pts) => Flicks.FromTimebase(pts, _timeBase) - _startOffset;

    // ------------------------------------------------------------------ sequential

    /// <summary>Decodes the next frame in presentation order (null at the end). Resets random-access state.</summary>
    public DecodedFrame? ReadNext()
    {
        if (!PeekAhead()) return null;
        MoveAheadToHeld();
        PeekAhead();                                    // know where this frame ends
        return _heldConverted = ConvertHeld();
    }

    // ------------------------------------------------------------------ random access

    /// <summary>The frame shown at source time <paramref name="time"/> (flicks), decoded exactly.</summary>
    public DecodedFrame GetFrameAt(long time)
    {
        // Already holding the answer (e.g. the same frame asked again, or a step within one frame's duration).
        if (_heldTime != long.MinValue && time >= _heldTime && _aheadTime != long.MinValue && time < _aheadTime)
            return _heldConverted ??= ConvertHeld();

        bool forward = _heldTime != long.MinValue && time >= _heldTime && time - _heldTime <= ForwardDecodeLimit;
        if (!forward) Seek(time);

        for (int attempt = 0; ; attempt++)
        {
            DecodeUpTo(time);
            if (_heldTime != long.MinValue) break;
            // Nothing at or before `time`: either time is before the first frame, or the seek overshot (some files
            // index keyframes loosely). Back off and retry; after a few tries accept the first frame.
            if (attempt >= 3 || time <= 0) { MoveAheadToHeld(); break; }
            Seek(time - Flicks.PerSecond * (1L << attempt) * 2);
        }
        if (_heldTime == long.MinValue) throw new NativeDecodeException($"No video frames in '{System.IO.Path.GetFileName(Path)}'.");
        PeekAhead();                                    // know where this frame ends (false only at the end of the stream)
        return _heldConverted ??= ConvertHeld();
    }

    /// <summary>Decode until the next frame would be past <paramref name="time"/>: _held = answer, _ahead = next.</summary>
    private void DecodeUpTo(long time)
    {
        while (true)
        {
            if (!PeekAhead()) return;                                  // end of stream: _held is the last frame
            if (_aheadTime > time) return;
            MoveAheadToHeld();
        }
    }

    /// <summary>Makes sure _ahead holds the next frame; false at the end of the stream.</summary>
    private bool PeekAhead()
    {
        if (_aheadTime != long.MinValue) return true;
        if (!ReceiveFrame(_work)) return false;
        ffmpeg.av_frame_unref(_ahead);
        ffmpeg.av_frame_move_ref(_ahead, _work);
        _aheadTime = FrameTime(_ahead);
        return true;
    }

    private void MoveAheadToHeld()
    {
        if (_aheadTime == long.MinValue) return;
        ffmpeg.av_frame_unref(_held);
        ffmpeg.av_frame_move_ref(_held, _ahead);
        _heldTime = _aheadTime;
        _aheadTime = long.MinValue;
        _heldConverted = null;
    }

    private void Seek(long time)
    {
        long ts = Flicks.ToTimebase(Math.Max(0, time) + _startOffset, _timeBase);
        int ret = ffmpeg.av_seek_frame(_fmt, _stream, ts, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (ret < 0) NativeFfmpeg.ThrowIfError(ffmpeg.av_seek_frame(_fmt, _stream, long.MinValue + 1, ffmpeg.AVSEEK_FLAG_BACKWARD | ffmpeg.AVSEEK_FLAG_ANY), "Seek");
        ffmpeg.avcodec_flush_buffers(_codec);
        _draining = _eof = false;
        ffmpeg.av_frame_unref(_held);
        ffmpeg.av_frame_unref(_ahead);
        _heldTime = _aheadTime = long.MinValue;
        _heldConverted = null;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Next decoded frame into <paramref name="into"/>; false at the end of the stream.</summary>
    private bool ReceiveFrame(AVFrame* into)
    {
        while (true)
        {
            if (_eof) return false;
            int ret = ffmpeg.avcodec_receive_frame(_codec, into);
            if (ret == 0) return true;
            if (ret == ffmpeg.AVERROR_EOF) { _eof = true; return false; }
            if (ret != ffmpeg.AVERROR(ffmpeg.EAGAIN)) NativeFfmpeg.ThrowIfError(ret, "Decode");
            if (_draining) { _eof = true; return false; }

            // The decoder wants input: feed it the next packet of our stream.
            ret = ffmpeg.av_read_frame(_fmt, _packet);
            if (ret == ffmpeg.AVERROR_EOF)
            {
                _draining = true;
                NativeFfmpeg.ThrowIfError(ffmpeg.avcodec_send_packet(_codec, null), "Flush decoder");
                continue;
            }
            NativeFfmpeg.ThrowIfError(ret, "Read");
            try
            {
                if (_packet->stream_index != _stream) continue;
                ret = ffmpeg.avcodec_send_packet(_codec, _packet);
                // A damaged packet shouldn't stop playback; real errors resurface on receive.
                if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN) && ret != ffmpeg.AVERROR_INVALIDDATA) NativeFfmpeg.ThrowIfError(ret, "Decode packet");
            }
            finally { ffmpeg.av_packet_unref(_packet); }
        }
    }

    private long FrameTime(AVFrame* f)
    {
        long pts = f->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? f->best_effort_timestamp : f->pts;
        if (pts == ffmpeg.AV_NOPTS_VALUE) pts = 0;
        return TimeOf(pts);
    }

    /// <summary>
    /// To straight-alpha BGRA at the native size. sws_scale_frame reads the frame's own colour tags (matrix, range),
    /// exactly like FFmpeg's scale filter, so these pixels match what the CLI decodes. Untagged video uses FFmpeg's
    /// defaults; the compositor (step 3) owns colour management beyond that.
    /// </summary>
    private DecodedFrame ConvertHeld()
    {
        long from = _heldTime == FirstFrameTime ? long.MinValue : _heldTime;
        long until = _aheadTime == long.MinValue ? long.MaxValue : _aheadTime;
        return Convert(_held, _heldTime, from, until);
    }

    private DecodedFrame Convert(AVFrame* src, long time, long shownFrom, long shownUntil)
    {
        ffmpeg.av_frame_unref(_rgb);
        _rgb->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
        _rgb->width = src->width;
        _rgb->height = src->height;
        _rgb->color_range = AVColorRange.AVCOL_RANGE_JPEG;
        _rgb->colorspace = AVColorSpace.AVCOL_SPC_RGB;
        NativeFfmpeg.ThrowIfError(ffmpeg.av_frame_get_buffer(_rgb, 0), "Allocate RGB frame");
        // Accurate rounding + full chroma interpolation: the same precision the exporter uses (see FilterGraphBuilder.SwsPrecision).
        _sws->flags = (uint)(SwsFlags.SWS_BICUBIC | SwsFlags.SWS_ACCURATE_RND | SwsFlags.SWS_FULL_CHR_H_INT);
        NativeFfmpeg.ThrowIfError(ffmpeg.sws_scale_frame(_sws, _rgb, src), "Convert to BGRA");

        int w = src->width, h = src->height, row = w * 4;
        var bgra = new byte[row * h];
        fixed (byte* dst = bgra)
            for (int y = 0; y < h; y++)
                Buffer.MemoryCopy(_rgb->data[0] + (long)y * _rgb->linesize[0], dst + (long)y * row, row, row);
        long pts = src->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? src->best_effort_timestamp : src->pts;
        return new DecodedFrame
        {
            Time = time, Pts = pts, Width = w, Height = h, Bgra = bgra, IsKeyFrame = (src->flags & ffmpeg.AV_FRAME_FLAG_KEY) != 0,
            ShownFrom = shownFrom, ShownUntil = shownUntil,
        };
    }

    private static int ReadRotation(AVStream* st)
    {
        var sd = ffmpeg.av_packet_side_data_get(st->codecpar->coded_side_data, st->codecpar->nb_coded_side_data, AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
        if (sd == null || sd->size < 36) return 0;
        var matrix = *(int_array9*)sd->data;
        double deg = ffmpeg.av_display_rotation_get(in matrix);
        return double.IsNaN(deg) ? 0 : ((int)Math.Round(-deg) % 360 + 360) % 360;
    }

    public void Dispose()
    {
        if (_sws != null) { var s = _sws; ffmpeg.sws_free_context(&s); _sws = null; }
        foreach (var f in new[] { _work, _held, _ahead, _rgb }) if (f != null) { var ff = f; ffmpeg.av_frame_free(&ff); }
        _work = _held = _ahead = _rgb = null;
        if (_packet != null) { var p = _packet; ffmpeg.av_packet_free(&p); _packet = null; }
        if (_codec != null) { var c = _codec; ffmpeg.avcodec_free_context(&c); _codec = null; }
        if (_fmt != null) { var f = _fmt; ffmpeg.avformat_close_input(&f); _fmt = null; }
    }
}
