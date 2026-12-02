namespace NoorCut.Audio;

/// <summary>Final loudness numbers (EBU R128 / ITU-R BS.1770-4 / EBU Tech 3342).</summary>
public sealed record LoudnessResult(
    double IntegratedLufs,
    double LoudnessRangeLu,
    double MaxMomentaryLufs,
    double MaxShortTermLufs,
    double SamplePeakDbfs,
    double TruePeakDbtp,
    double DurationSeconds)
{
    public bool IsSilent => double.IsNegativeInfinity(IntegratedLufs);
}

/// <summary>
/// Streaming loudness meter implementing ITU-R BS.1770-4 (K-weighting, 400 ms blocks with 75% overlap,
/// absolute −70 LUFS and relative −10 LU gating), EBU Tech 3342 loudness range, and 4× oversampled true peak.
/// Feed interleaved float samples with <see cref="Process"/>; read live <see cref="MomentaryLufs"/> /
/// <see cref="ShortTermLufs"/> any time, and <see cref="Result"/> at the end.
/// </summary>
public sealed class LoudnessMeter
{
    private const double AbsoluteGate = -70.0;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly double[] _weights;
    private readonly KWeighting[] _filters;
    private readonly TruePeakDetector[] _truePeak;
    private readonly int _subBlockLength;       // 100 ms of samples
    private readonly double[] _subBlockEnergy;  // per channel, current partial sub-block
    private int _subBlockFill;
    private readonly List<double> _subBlocks = []; // weighted mean-square energy of each completed 100 ms sub-block
    private readonly List<double> _blocks400 = []; // energies of 400 ms gating blocks (every 100 ms)
    private readonly List<double> _shortTerm = []; // energies of 3 s windows (every 100 ms), for LRA
    private double _samplePeak;
    private long _frames;
    private double _maxMomentary = double.NegativeInfinity, _maxShortTerm = double.NegativeInfinity;

    public int Channels => _channels;
    public int SampleRate => _sampleRate;

    public LoudnessMeter(int channels, int sampleRate)
    {
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        if (sampleRate < 8000 || sampleRate % 10 != 0) throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be ≥ 8 kHz and divisible by 10.");
        _channels = channels;
        _sampleRate = sampleRate;
        _weights = ChannelWeights(channels);
        _filters = Enumerable.Range(0, channels).Select(_ => new KWeighting(sampleRate)).ToArray();
        _truePeak = Enumerable.Range(0, channels).Select(_ => new TruePeakDetector(sampleRate)).ToArray();
        _subBlockLength = sampleRate / 10;
        _subBlockEnergy = new double[channels];
    }

    /// <summary>BS.1770 channel weights. 5.1 order assumed: L R C LFE Ls Rs (LFE is excluded).</summary>
    public static double[] ChannelWeights(int channels) => channels switch
    {
        6 => [1, 1, 1, 0, 1.41, 1.41],
        5 => [1, 1, 1, 1.41, 1.41],
        _ => Enumerable.Repeat(1.0, channels).ToArray(),
    };

    /// <summary>Processes interleaved samples (length must be a multiple of the channel count).</summary>
    public void Process(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / _channels;
        for (int f = 0; f < frames; f++)
        {
            for (int ch = 0; ch < _channels; ch++)
            {
                double x = interleaved[f * _channels + ch];
                double ax = Math.Abs(x);
                if (ax > _samplePeak) _samplePeak = ax;
                _truePeak[ch].Push(x);
                if (_weights[ch] == 0) continue;
                double y = _filters[ch].Process(x);
                _subBlockEnergy[ch] += y * y;
            }
            if (++_subBlockFill == _subBlockLength) CompleteSubBlock();
        }
        _frames += frames;
    }

    private void CompleteSubBlock()
    {
        double e = 0;
        for (int ch = 0; ch < _channels; ch++)
        {
            e += _weights[ch] * _subBlockEnergy[ch] / _subBlockLength;
            _subBlockEnergy[ch] = 0;
        }
        _subBlockFill = 0;
        _subBlocks.Add(e);
        int n = _subBlocks.Count;
        if (n >= 4)
        {
            double m = (_subBlocks[n - 1] + _subBlocks[n - 2] + _subBlocks[n - 3] + _subBlocks[n - 4]) / 4;
            _blocks400.Add(m);
            _maxMomentary = Math.Max(_maxMomentary, ToLufs(m));
        }
        if (n >= 30)
        {
            double s = 0;
            for (int i = n - 30; i < n; i++) s += _subBlocks[i];
            s /= 30;
            _shortTerm.Add(s);
            _maxShortTerm = Math.Max(_maxShortTerm, ToLufs(s));
        }
    }

    public static double ToLufs(double energy) => energy <= 0 ? double.NegativeInfinity : -0.691 + 10 * Math.Log10(energy);
    private static double ToEnergy(double lufs) => Math.Pow(10, (lufs + 0.691) / 10);

    /// <summary>Loudness of the last 400 ms (live meter).</summary>
    public double MomentaryLufs => _blocks400.Count == 0 ? double.NegativeInfinity : ToLufs(_blocks400[^1]);

    /// <summary>Loudness of the last 3 s (live meter).</summary>
    public double ShortTermLufs => _shortTerm.Count == 0 ? double.NegativeInfinity : ToLufs(_shortTerm[^1]);

    public LoudnessResult Result
    {
        get
        {
            double tp = _truePeak.Select(t => t.Peak).DefaultIfEmpty(0).Max();
            return new LoudnessResult(Integrated(_blocks400), LoudnessRange(_shortTerm), _maxMomentary, _maxShortTerm,
                Db(Math.Max(_samplePeak, 0)), Db(Math.Max(tp, _samplePeak)), _frames / (double)_sampleRate);
        }
    }

    private static double Db(double amplitude) => amplitude <= 0 ? double.NegativeInfinity : 20 * Math.Log10(amplitude);

    /// <summary>BS.1770-4 gated integrated loudness.</summary>
    public static double Integrated(IReadOnlyList<double> blockEnergies)
    {
        double absEnergy = ToEnergy(AbsoluteGate);
        var aboveAbs = blockEnergies.Where(e => e > absEnergy).ToList();
        if (aboveAbs.Count == 0) return double.NegativeInfinity;
        double relativeGate = ToLufs(aboveAbs.Average()) - 10;
        double relEnergy = ToEnergy(relativeGate);
        var gated = aboveAbs.Where(e => e > relEnergy).ToList();
        return gated.Count == 0 ? double.NegativeInfinity : ToLufs(gated.Average());
    }

    /// <summary>EBU Tech 3342 loudness range: 10th–95th percentile of gated short-term loudness.</summary>
    public static double LoudnessRange(IReadOnlyList<double> shortTermEnergies)
    {
        double absEnergy = ToEnergy(AbsoluteGate);
        var aboveAbs = shortTermEnergies.Where(e => e > absEnergy).ToList();
        if (aboveAbs.Count == 0) return 0;
        double relEnergy = ToEnergy(ToLufs(aboveAbs.Average()) - 20);
        var values = aboveAbs.Where(e => e > relEnergy).Select(ToLufs).OrderBy(v => v).ToList();
        if (values.Count < 2) return 0;
        return Percentile(values, 0.95) - Percentile(values, 0.10);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        double idx = p * (sorted.Count - 1);
        int lo = (int)Math.Floor(idx), hi = (int)Math.Ceiling(idx);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }
}

/// <summary>BS.1770 K-weighting: high-shelf "head" pre-filter followed by the RLB high-pass, for any sample rate.</summary>
internal sealed class KWeighting
{
    private readonly Biquad _shelf, _highPass;

    public KWeighting(int fs)
    {
        // Coefficients derived from the analogue prototypes (as in libebur128), exact at 48 kHz.
        double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196;
        double k = Math.Tan(Math.PI * f0 / fs);
        double vh = Math.Pow(10, g / 20), vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1 + k / q + k * k;
        _shelf = new Biquad((vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
                            2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
        f0 = 38.13547087602444; q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / fs);
        a0 = 1 + k / q + k * k;
        _highPass = new Biquad(1, -2, 1, 2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
    }

    public double Process(double x) => _highPass.Process(_shelf.Process(x));
}

internal sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
{
    private double _z1, _z2;   // transposed direct form II

    public double Process(double x)
    {
        double y = b0 * x + _z1;
        _z1 = b1 * x - a1 * y + _z2;
        _z2 = b2 * x - a2 * y;
        return y;
    }
}

/// <summary>
/// True-peak estimate per BS.1770-4 Annex 2: upsample (4× below 96 kHz, 2× below 192 kHz) with a windowed-sinc
/// polyphase FIR and take the maximum absolute interpolated value.
/// </summary>
internal sealed class TruePeakDetector
{
    private const int TapsPerPhase = 24;
    private readonly int _factor;
    private readonly double[][] _phases;
    // Doubled ring buffer: every sample is written twice so the newest TapsPerPhase samples are always
    // contiguous at [_pos, _pos + TapsPerPhase) — no modulo in the inner loop.
    private readonly double[] _history = new double[TapsPerPhase * 2];
    private int _pos;

    public double Peak { get; private set; }

    public TruePeakDetector(int fs)
    {
        _factor = fs < 96000 ? 4 : fs < 192000 ? 2 : 1;
        int n = TapsPerPhase * _factor;
        var h = new double[n];
        double center = (n - 1) / 2.0;
        for (int i = 0; i < n; i++)
        {
            double t = (i - center) / _factor;
            double sinc = Math.Abs(t) < 1e-12 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t);
            // Blackman–Harris window keeps ripple low so the interpolation doesn't invent peaks.
            double w = 0.35875 - 0.48829 * Math.Cos(2 * Math.PI * i / (n - 1)) + 0.14128 * Math.Cos(4 * Math.PI * i / (n - 1)) - 0.01168 * Math.Cos(6 * Math.PI * i / (n - 1));
            h[i] = sinc * w;
        }
        _phases = new double[_factor][];
        for (int p = 0; p < _factor; p++)
        {
            _phases[p] = new double[TapsPerPhase];
            double sum = 0;
            for (int k = 0; k < TapsPerPhase; k++) { _phases[p][k] = h[k * _factor + p]; sum += _phases[p][k]; }
            for (int k = 0; k < TapsPerPhase; k++) _phases[p][k] /= sum;   // unity DC gain per phase
        }
    }

    public void Push(double x)
    {
        _history[_pos] = x;
        _history[_pos + TapsPerPhase] = x;
        _pos = (_pos + 1) % TapsPerPhase;
        if (_factor == 1) { Peak = Math.Max(Peak, Math.Abs(x)); return; }
        var window = _history.AsSpan(_pos, TapsPerPhase);   // oldest → newest
        for (int p = 0; p < _factor; p++)
        {
            var c = _phases[p];
            double acc = 0;
            for (int k = 0; k < TapsPerPhase; k++)
                acc += c[k] * window[k];
            double a = Math.Abs(acc);
            if (a > Peak) Peak = a;
        }
    }
}
