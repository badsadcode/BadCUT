using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Decode;
using BadCut.Timeline;

namespace BadCut.Playback;

/// <summary>
/// Mixes a sequence's audio in-process for live playback (Milestone 2, step 5): any stretch of the timeline as
/// interleaved stereo float at 48 kHz. The maths mirrors the exporter's FFmpeg audio graph (FilterGraphBuilder) so
/// what you hear is what you export:
///   • clip i occupies timeline samples [⌊Start·sr⌋, ⌊Start·sr⌋ + ⌊Duration·sr⌋); source from SourceIn (looping wraps);
///   • gain = clip volume + track volume + master volume (dB); keyframed gain is evaluated at the start of every
///     256-sample block of the clip, exactly where the exporter's asetnsamples + volume(eval=frame) steps;
///   • fades are FFmpeg afade: tri / qsin / hsin, crossfades qsin, lengths rounded like afade does;
///   • pan: left × (pan &gt; 0 ? 1 − pan : 1), right × (pan &lt; 0 ? 1 + pan : 1); clips are summed (amix normalize=0).
/// Export-only steps (loudness normalization, limiter) are not applied here.
///
/// Not exact live yet, and listed in <see cref="NotExact"/>: reversed audio (silent) and pitch-preserving speed
/// changes (played as varispeed: right speed, shifted pitch). Not thread-safe; give it a project snapshot.
/// </summary>
public sealed class TimelineAudioMixer : IDisposable
{
    public const int SampleRate = 48000;
    /// <summary>Keyframed gain steps every this many clip samples, like the exporter (FilterGraphBuilder.VolumeBlock).</summary>
    public const int VolumeBlock = 256;

    private readonly Project _project;
    private readonly Sequence _sequence;
    private readonly Dictionary<Guid, Voice> _voices = [];
    private float[] _scratch = new float[4096];
    private float[] _trackMix = new float[4096];
    private readonly Dictionary<Guid, AudioEffects.Chain?> _trackFx = [];

    /// <summary>When set, every rendered block's levels (per track and master) and loudness go here (live meters).</summary>
    public MixMeters? Meters { get; set; }

    /// <summary>Clips the live mix can't reproduce exactly (named, with the reason).</summary>
    public IReadOnlyList<string> NotExact { get; }

    public TimelineAudioMixer(Project snapshot, Guid sequenceId)
    {
        _project = snapshot;
        _sequence = snapshot.Sequences.First(s => s.Id == sequenceId);
        var notExact = new List<string>();
        foreach (var track in _sequence.AudioTracks)
            foreach (var c in track.Clips)
            {
                if (c.Reverse) notExact.Add($"'{c.Name}': reversed audio is silent in live playback");
                else if (Math.Abs(c.Speed - 1) > 1e-9 && c.PreservePitch) notExact.Add($"'{c.Name}': speed change plays without pitch correction live");
            }
        NotExact = notExact;
    }

    /// <summary>Timeline sample index of a time (the exporter's floor rounding).</summary>
    public static long SampleAt(long time) => Flicks.ToSamplesFloor(time, SampleRate);

    /// <summary>Renders timeline samples [<paramref name="startSample"/>, +stereo.Length/2) into <paramref name="stereo"/>.</summary>
    public void Render(long startSample, Span<float> stereo)
    {
        stereo.Clear();
        int frames = stereo.Length / 2;
        long end = startSample + frames;
        // Each track is summed on its own first (so it can be metered), then added to the mix: the same sum as before.
        var meters = Meters;
        var tracks = meters == null ? null : _sequence.AudioTracks.Select(t => t.Id).ToArray();
        float[]? peak = meters == null ? null : new float[tracks!.Length * 2], rms = meters == null ? null : new float[tracks!.Length * 2];
        if (_trackMix.Length < stereo.Length) _trackMix = new float[stereo.Length];
        int ti = -1;
        foreach (var track in _sequence.AudioTracks)
        {
            ti++;
            if (!TimelineEvaluator.IsTrackAudible(_sequence, track)) continue;
            var trackMix = _trackMix.AsSpan(0, stereo.Length);
            trackMix.Clear();
            bool any = false;
            if (!_trackFx.TryGetValue(track.Id, out var trackChain))
                _trackFx[track.Id] = trackChain = track.FxHost is { } host ? AudioEffects.CreateChain(host, SampleRate) : null;
            foreach (var c in track.Clips)
            {
                long clipStart = SampleAt(c.Start), clipLen = Flicks.ToSamplesFloor(c.Duration, SampleRate);
                long from = Math.Max(startSample, clipStart), to = Math.Min(end, clipStart + clipLen);
                if (to <= from || c.Reverse) continue;
                var media = _project.FindMedia(c.MediaId);
                if (media == null || media.IsMissing || !media.HasAudio || c.AudioStream < 0 || c.AudioStream >= media.AudioStreamCount) continue;
                if (!_voices.TryGetValue(c.Id, out var voice)) _voices[c.Id] = voice = new Voice(track, c, media, _sequence);
                int offset = (int)(from - startSample), count = (int)(to - from);
                if (_scratch.Length < count * 2) _scratch = new float[count * 2];
                var block = _scratch.AsSpan(0, count * 2);
                if (!voice.Read(from - clipStart, block)) continue;            // undecodable: silent, like a missing file
                voice.MixInto(trackMix[(offset * 2)..], block, from - clipStart);
                any = true;
            }
            if (!any && trackChain == null) continue;
            trackChain?.Process(trackMix);                                     // track effects on the track's mix, every block (as FFmpeg)
            float pl = 0, pr = 0; double sl = 0, sr = 0;
            for (int i = 0; i < frames; i++)
            {
                float l = trackMix[i * 2], r = trackMix[i * 2 + 1];
                stereo[i * 2] += l; stereo[i * 2 + 1] += r;
                if (meters == null) continue;
                pl = Math.Max(pl, Math.Abs(l)); pr = Math.Max(pr, Math.Abs(r));
                sl += l * l; sr += r * r;
            }
            if (meters != null)
            {
                peak![ti * 2] = pl; peak[ti * 2 + 1] = pr;
                rms![ti * 2] = (float)Math.Sqrt(sl / Math.Max(1, frames)); rms[ti * 2 + 1] = (float)Math.Sqrt(sr / Math.Max(1, frames));
            }
        }
        meters?.Add(startSample, stereo, tracks!, peak!, rms!);
    }

    public void Dispose()
    {
        foreach (var v in _voices.Values) v.Dispose();
        _voices.Clear();
    }

    /// <summary>One clip's audio: a streaming decoder plus the clip's gain, fades and pan.</summary>
    private sealed class Voice : IDisposable
    {
        private readonly Clip _clip;
        private readonly MediaAsset _media;
        private readonly double _gainDb, _panL, _panR;
        private readonly AnimatedValue? _volume;
        private readonly Fade? _fadeIn, _fadeOut;
        private AudioDecoder? _decoder;
        private bool _broken;
        private long _nextLocal = -1;                    // clip-local sample the decoder will deliver next
        private AudioEffects.Chain? _fx;                 // the clip's effects (fresh after a seek, as the export starts them at the clip's start)

        public Voice(Track track, Clip clip, MediaAsset media, Sequence seq)
        {
            _clip = clip;
            _media = media;
            _gainDb = track.VolumeDb + seq.MasterVolumeDb;
            clip.Params.TryGetValue(ParamIds.Volume, out _volume);
            double pan = Math.Clamp(track.Pan + (clip.Params.TryGetValue(ParamIds.Pan, out var pn) ? pn.Value : 0), -1, 1);
            _panL = pan > 0 ? 1 - pan : 1;
            _panR = pan < 0 ? 1 + pan : 1;
            var env = ClipTiming.GetEnvelope(track, clip);
            if (env.FadeIn > 0) _fadeIn = new Fade(0, env.FadeIn, ClipTiming.AudioInCurve(clip, env), fadeIn: true);
            if (env.FadeOut > 0) _fadeOut = new Fade(clip.Duration - env.FadeOut, env.FadeOut, ClipTiming.AudioOutCurve(clip, env), fadeIn: false);
        }

        /// <summary>Fills <paramref name="block"/> with clip-local samples starting at <paramref name="local"/>.</summary>
        public bool Read(long local, Span<float> block)
        {
            if (_broken) return false;
            try
            {
                _decoder ??= AudioDecoder.Open(_media.Path, _clip.AudioStream, SampleRate, _clip.Speed);
                if (local != _nextLocal) { SeekTo(local); _fx = AudioEffects.CreateChain(_clip, SampleRate); }
                int got = 0, frames = block.Length / 2;
                while (got < frames)
                {
                    int n = _decoder.Read(block[(got * 2)..]);
                    if (n == 0)
                    {
                        if (!_clip.Loop || _media.Duration <= 0) { block[(got * 2)..].Clear(); break; }   // apad: silence
                        _decoder.Seek(0);                                       // -stream_loop: wrap to the start
                        if (_decoder.Read(block[(got * 2)..(got * 2 + 2)]) == 0) { block[(got * 2)..].Clear(); break; }
                        got++;
                        continue;
                    }
                    got += n;
                }
                _nextLocal = local + frames;
                _fx?.Process(block);                                           // clip effects: before volume, fades and pan
                return true;
            }
            catch (NativeDecodeException) { _broken = true; return false; }
        }

        private void SeekTo(long local)
        {
            // Source time of clip-local sample `local` (varispeed: the source advances `speed` per output sample).
            long src = _clip.SourceIn + (long)Math.Round(Flicks.FromSamples(local, SampleRate) * _clip.Speed);
            if (_clip.Loop && _media.Duration > 0 && src >= _media.Duration) src %= _media.Duration;
            _decoder!.Seek(src);
        }

        public void MixInto(Span<float> mix, Span<float> block, long local)
        {
            int frames = block.Length / 2;
            double staticGain = _volume is { IsAnimated: true } ? 0 : DbToGain(_gainDb + (_volume?.Value ?? 0));
            for (int i = 0; i < frames; i++)
            {
                long k = local + i;
                double g = _volume is { IsAnimated: true }
                    ? DbToGain(_gainDb + _volume.Evaluate(Flicks.FromSamples(k - k % VolumeBlock, SampleRate)))   // the exporter's steps
                    : staticGain;
                if (_fadeIn is { } fi) g *= fi.Gain(k);
                if (_fadeOut is { } fo) g *= fo.Gain(k);
                mix[i * 2] += (float)(block[i * 2] * g * _panL);
                mix[i * 2 + 1] += (float)(block[i * 2 + 1] * g * _panR);
            }
        }

        public void Dispose() => _decoder?.Dispose();

        private static double DbToGain(double db) => Math.Pow(10, db / 20);
    }


    /// <summary>
    /// FFmpeg's afade for one fade. Start and length are parsed as microseconds and rescaled to samples, as afade does
    /// with the exporter's "st=…:d=…" seconds; the gain is fade_gain(curve, index, range) from af_afade.c.
    /// </summary>
    private readonly struct Fade
    {
        private readonly long _start, _length;
        private readonly FadeCurve _curve;
        private readonly bool _in;

        public Fade(long startFlicks, long lengthFlicks, FadeCurve curve, bool fadeIn)
        {
            _start = ToAfadeSamples(startFlicks);
            _length = Math.Max(1, ToAfadeSamples(lengthFlicks));
            _curve = curve;
            _in = fadeIn;
        }

        private static long ToAfadeSamples(long flicks)
        {
            long us = (long)Math.Round(Flicks.ToSeconds(flicks) * 1_000_000);
            return (long)Math.Round(us * (double)SampleRate / 1_000_000);
        }

        public double Gain(long sample)
        {
            long i = sample - _start;
            if (_in) return i < 0 ? 0 : i >= _length ? 1 : Shape(i);
            return i < 0 ? 1 : i >= _length ? 0 : Shape(_length - i);
        }

        private double Shape(long index) => ClipTiming.Shape(_curve, Math.Clamp((double)index / _length, 0, 1));
    }
}
