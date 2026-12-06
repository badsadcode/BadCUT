using BadCut.Audio;

namespace BadCut.Playback;

/// <summary>Levels of one mixed block (≈ 21 ms): per audio track and for the master, plus the master's loudness so far.</summary>
/// <param name="Sample">Timeline sample the block starts at.</param>
/// <param name="Peak">Per track, left and right: [track · 2 + channel], linear (1 = 0 dBFS).</param>
/// <param name="Rms">Same layout as <paramref name="Peak"/>.</param>
public sealed record MeterBlock(long Sample, int Frames, Guid[] Tracks, float[] Peak, float[] Rms,
    float MasterPeakL, float MasterPeakR, float MasterRmsL, float MasterRmsR,
    double MomentaryLufs, double ShortTermLufs, double IntegratedLufs)
{
    public int IndexOf(Guid track) => Array.IndexOf(Tracks, track);
}

/// <summary>
/// Meters for live playback. The mixer runs ahead of the sound card (≈ 300 ms), so every block's levels are kept with
/// the timeline sample they belong to, and the UI asks for the block being HEARD (<see cref="At"/>, with the sound
/// card's clock): the meters move with the sound, not before it. Filled on the audio feeder thread, read on the UI
/// thread. Loudness (BS.1770 momentary / short-term / integrated since playback started) is measured on the master,
/// with the same meter as Analyze loudness and the export's normalization.
/// </summary>
public sealed class MixMeters
{
    private const int Keep = 128;                          // ≈ 2.7 s of blocks: well past the mixer's lead
    private readonly MeterBlock?[] _ring = new MeterBlock?[Keep];
    private int _next;
    private readonly object _lock = new();
    private readonly LoudnessMeter _loudness = new(2, TimelineAudioMixer.SampleRate);
    private double _integratedCache = double.NegativeInfinity;
    private int _blocksSinceIntegrated;

    /// <summary>Called by the mixer for each block it renders.</summary>
    internal void Add(long sample, ReadOnlySpan<float> master, Guid[] tracks, float[] peak, float[] rms)
    {
        float pl = 0, pr = 0; double sl = 0, sr = 0;
        int frames = master.Length / 2;
        for (int i = 0; i < frames; i++)
        {
            float l = master[i * 2], r = master[i * 2 + 1];
            pl = Math.Max(pl, Math.Abs(l)); pr = Math.Max(pr, Math.Abs(r));
            sl += l * l; sr += r * r;
        }
        _loudness.Process(master);
        // Integrated loudness gates over every block so far: recompute it about twice a second, not per block.
        if (++_blocksSinceIntegrated >= 24) { _blocksSinceIntegrated = 0; _integratedCache = _loudness.Result.IntegratedLufs; }
        var block = new MeterBlock(sample, frames, tracks, peak, rms, pl, pr,
            (float)Math.Sqrt(sl / Math.Max(1, frames)), (float)Math.Sqrt(sr / Math.Max(1, frames)),
            _loudness.MomentaryLufs, _loudness.ShortTermLufs, _integratedCache);
        lock (_lock) { _ring[_next] = block; _next = (_next + 1) % Keep; }
    }

    /// <summary>The block that contains timeline sample <paramref name="sample"/> (or the newest one before it).</summary>
    public MeterBlock? At(long sample)
    {
        lock (_lock)
        {
            MeterBlock? best = null;
            foreach (var b in _ring)
                if (b != null && b.Sample <= sample && (best == null || b.Sample > best.Sample)) best = b;
            return best;
        }
    }

    /// <summary>The most recent block mixed (for tests and offline use).</summary>
    public MeterBlock? Latest { get { lock (_lock) return _ring[(_next + Keep - 1) % Keep]; } }

    public static double ToDb(double linear) => linear <= 1e-9 ? double.NegativeInfinity : 20 * Math.Log10(linear);
}
