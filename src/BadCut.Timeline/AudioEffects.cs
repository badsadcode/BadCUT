using System.Globalization;
using BadCut.Core.Model;

namespace BadCut.Timeline;

/// <summary>
/// Audio effects (EQ, compressor, noise gate), in one place for both sides:
///   • <see cref="FfmpegChain"/> writes the exporter's filters (FFmpeg highpass / lowshelf / equalizer / highshelf,
///     acompressor, agate) with every option spelled out;
///   • <see cref="Chain"/> runs the same algorithms in the live mixer: ported from FFmpeg's af_biquads.c,
///     af_sidechaincompress.c and af_agate.c (LGPL-2.1-or-later, © the FFmpeg developers; see THIRD-PARTY-NOTICES),
///     with the same arithmetic (the EQ in 32-bit float, the dynamics in double), so the live mix is the export.
/// Settings are one value per clip or track (FFmpeg's filters take fixed settings).
/// Clip effects run on the clip's own sound, before its volume, fades and pan; track effects on the track's mix.
/// </summary>
public static class AudioEffects
{
    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    private static double Lin(double db) => Math.Pow(10, db / 20);

    private static double V(Clip host, EffectInstance fx, string key) =>
        host.Params.TryGetValue(fx.ParamId(key), out var v) ? v.Value : Effects.Describe(fx.ParamId(key))?.Default ?? 0;

    // ------------------------------------------------------------------ settings → FFmpeg's numbers

    private sealed record EqBand(string Filter, double Freq, double Width, double Gain);

    private static List<EqBand> EqBands(Clip host, EffectInstance fx)
    {
        var bands = new List<EqBand>();
        double lowcut = V(host, fx, "lowcut"), bass = V(host, fx, "bass"), mid = V(host, fx, "mid"), treble = V(host, fx, "treble");
        if (lowcut >= 1) bands.Add(new("highpass", lowcut, 0.707, 0));
        if (Math.Abs(bass) > 1e-6) bands.Add(new("lowshelf", 100, 0.707, bass));
        if (Math.Abs(mid) > 1e-6) bands.Add(new("equalizer", V(host, fx, "midfreq"), 1.0, mid));
        if (Math.Abs(treble) > 1e-6) bands.Add(new("highshelf", 8000, 0.707, treble));
        return bands;
    }

    private sealed record Dynamics(double Threshold, double Ratio, double Attack, double Release, double Makeup, double Range);

    private static Dynamics CompressorOf(Clip host, EffectInstance fx) =>
        new(Lin(V(host, fx, "threshold")), Math.Clamp(V(host, fx, "ratio"), 1, 20), V(host, fx, "attack"), V(host, fx, "release"), Lin(V(host, fx, "makeup")), 0);

    private const double GateRatio = 4;
    private static Dynamics GateOf(Clip host, EffectInstance fx) =>
        new(Lin(V(host, fx, "threshold")), GateRatio, V(host, fx, "attack"), V(host, fx, "release"), 1, Lin(V(host, fx, "reduction")));

    private const double CompKnee = 2.82843, GateKnee = 2.828427125;

    /// <summary>The exporter's filters for <paramref name="host"/>'s audio effects ("" when none), each starting with a comma.</summary>
    public static string FfmpegChain(Clip host)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var fx in Effects.ActiveAudio(host))
            switch (fx.Type)
            {
                case Effects.Eq:
                    foreach (var b in EqBands(host, fx))
                        sb.Append(b.Filter == "highpass"
                            ? $",highpass=f={N(b.Freq)}:t=q:w={N(b.Width)}:p=2:r=f32"
                            : $",{b.Filter}=f={N(b.Freq)}:t=q:w={N(b.Width)}:g={N(b.Gain)}{(b.Filter == "equalizer" ? "" : ":p=2")}:r=f32");
                    break;
                case Effects.Compressor:
                {
                    var d = CompressorOf(host, fx);
                    sb.Append($",acompressor=level_in=1:mode=downward:threshold={N(d.Threshold)}:ratio={N(d.Ratio)}:attack={N(d.Attack)}:release={N(d.Release)}" +
                              $":makeup={N(d.Makeup)}:knee={N(CompKnee)}:link=average:detection=rms:level_sc=1:mix=1");
                    break;
                }
                case Effects.Gate:
                {
                    var d = GateOf(host, fx);
                    sb.Append($",agate=level_in=1:mode=downward:range={N(d.Range)}:threshold={N(d.Threshold)}:ratio={N(d.Ratio)}:attack={N(d.Attack)}" +
                              $":release={N(d.Release)}:makeup=1:knee={N(GateKnee)}:detection=rms:link=average:level_sc=1");
                    break;
                }
            }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ the live side

    /// <summary>A host's audio effects as live processors, in order (null when there are none). Stateful: one per stream.</summary>
    public static Chain? CreateChain(Clip host, int sampleRate)
    {
        var steps = new List<IProcessor>();
        foreach (var fx in Effects.ActiveAudio(host))
            switch (fx.Type)
            {
                case Effects.Eq: foreach (var b in EqBands(host, fx)) steps.Add(new Biquad(b, sampleRate)); break;
                case Effects.Compressor: steps.Add(new Compressor(CompressorOf(host, fx), sampleRate)); break;
                case Effects.Gate: steps.Add(new GateProcessor(GateOf(host, fx), sampleRate)); break;
            }
        return steps.Count == 0 ? null : new Chain(steps);
    }

    public sealed class Chain
    {
        private readonly List<IProcessor> _steps;
        internal Chain(List<IProcessor> steps) => _steps = steps;
        /// <summary>Processes interleaved stereo in place.</summary>
        public void Process(Span<float> stereo) { foreach (var s in _steps) s.Process(stereo); }
    }

    internal interface IProcessor { void Process(Span<float> stereo); }

    /// <summary>af_biquads.c, direct form I, 32-bit float (precision f32): coefficients in double, then cast.</summary>
    private sealed class Biquad : IProcessor
    {
        private readonly float _a1, _a2, _b0, _b1, _b2;
        private readonly float[] _i1 = new float[2], _i2 = new float[2], _o1 = new float[2], _o2 = new float[2];

        public Biquad(EqBand band, int sampleRate)
        {
            double A = Math.Pow(10, band.Gain / 40), w0 = 2 * Math.PI * band.Freq / sampleRate;
            double alpha = Math.Sin(w0) / (2 * band.Width);                       // width type q
            double beta = 2 * Math.Sqrt(A);
            double a0, a1, a2, b0, b1, b2;
            switch (band.Filter)
            {
                case "equalizer":
                    a0 = 1 + alpha / A; a1 = -2 * Math.Cos(w0); a2 = 1 - alpha / A;
                    b0 = 1 + alpha * A; b1 = -2 * Math.Cos(w0); b2 = 1 - alpha * A;
                    break;
                case "lowshelf":
                    a0 = (A + 1) + (A - 1) * Math.Cos(w0) + beta * alpha;
                    a1 = -2 * ((A - 1) + (A + 1) * Math.Cos(w0));
                    a2 = (A + 1) + (A - 1) * Math.Cos(w0) - beta * alpha;
                    b0 = A * ((A + 1) - (A - 1) * Math.Cos(w0) + beta * alpha);
                    b1 = 2 * A * ((A - 1) - (A + 1) * Math.Cos(w0));
                    b2 = A * ((A + 1) - (A - 1) * Math.Cos(w0) - beta * alpha);
                    break;
                case "highshelf":
                    a0 = (A + 1) - (A - 1) * Math.Cos(w0) + beta * alpha;
                    a1 = 2 * ((A - 1) - (A + 1) * Math.Cos(w0));
                    a2 = (A + 1) - (A - 1) * Math.Cos(w0) - beta * alpha;
                    b0 = A * ((A + 1) + (A - 1) * Math.Cos(w0) + beta * alpha);
                    b1 = -2 * A * ((A - 1) + (A + 1) * Math.Cos(w0));
                    b2 = A * ((A + 1) + (A - 1) * Math.Cos(w0) - beta * alpha);
                    break;
                default:                                                         // highpass, 2 poles
                    a0 = 1 + alpha; a1 = -2 * Math.Cos(w0); a2 = 1 - alpha;
                    b0 = (1 + Math.Cos(w0)) / 2; b1 = -(1 + Math.Cos(w0)); b2 = (1 + Math.Cos(w0)) / 2;
                    break;
            }
            a1 /= a0; a2 /= a0; b0 /= a0; b1 /= a0; b2 /= a0;
            // The filter loop uses a1 = −a[1], a2 = −a[2] (float).
            _a1 = -(float)a1; _a2 = -(float)a2; _b0 = (float)b0; _b1 = (float)b1; _b2 = (float)b2;
        }

        public void Process(Span<float> stereo)
        {
            int n = stereo.Length / 2;
            for (int ch = 0; ch < 2; ch++)
            {
                float i1 = _i1[ch], i2 = _i2[ch], o1 = _o1[ch], o2 = _o2[ch];
                for (int k = 0; k < n; k++)
                {
                    float x = stereo[k * 2 + ch];
                    // FFmpeg's loop is unrolled by two with rotating names; per sample it is exactly this, in this order
                    // (float rounding depends on it): older input · b2 + newer input · b1 + x · b0 + older out · a2 + newer out · a1.
                    float o0 = i2 * _b2 + i1 * _b1 + x * _b0 + o2 * _a2 + o1 * _a1;
                    i2 = i1; i1 = x; o2 = o1; o1 = o0;
                    stereo[k * 2 + ch] = o0;
                }
                _i1[ch] = i1; _i2[ch] = i2; _o1[ch] = o1; _o2[ch] = o2;
            }
        }
    }

    /// <summary>libavfilter/hermite.h: cubic Hermite between (x0, p0, slope m0) and (x1, p1, slope m1).</summary>
    private static double Hermite(double x, double x0, double x1, double p0, double p1, double m0, double m1)
    {
        double width = x1 - x0, t = (x - x0) / width;
        m0 *= width; m1 *= width;
        double t2 = t * t, t3 = t2 * t;
        double ct0 = p0, ct1 = m0, ct2 = -3 * p0 - 2 * m0 + 3 * p1 - m1, ct3 = 2 * p0 + m0 - 2 * p1 + m1;
        return ct3 * t3 + ct2 * t2 + ct1 * t + ct0;
    }

    /// <summary>af_sidechaincompress.c, acompressor: downward, RMS detection, average link, mix 1, in double.</summary>
    private sealed class Compressor : IProcessor
    {
        private readonly double _ratio, _thres, _knee, _kneeStart, _kneeStop, _compKneeStop, _adjKneeStart, _attack, _release, _makeup;
        private double _linSlope;

        public Compressor(Dynamics d, int sampleRate)
        {
            _ratio = d.Ratio; _knee = CompKnee; _makeup = d.Makeup;
            _thres = Math.Log(d.Threshold);
            double linKneeStart = d.Threshold / Math.Sqrt(_knee), linKneeStop = d.Threshold * Math.Sqrt(_knee);
            _adjKneeStart = linKneeStart * linKneeStart;
            _kneeStart = Math.Log(linKneeStart);
            _kneeStop = Math.Log(linKneeStop);
            _compKneeStop = (_kneeStop - _thres) / _ratio + _thres;
            _attack = Math.Min(1.0, 1.0 / (d.Attack * sampleRate / 4000.0));
            _release = Math.Min(1.0, 1.0 / (d.Release * sampleRate / 4000.0));
        }

        private double Gain()
        {
            double slope = Math.Log(_linSlope) * 0.5;                        // rms detection
            double gain = (slope - _thres) / _ratio + _thres, delta = 1.0 / _ratio;
            if (_knee > 1.0 && slope < _kneeStop)
                gain = Hermite(slope, _kneeStart, _kneeStop, _kneeStart, _compKneeStop, 1.0, delta);
            return Math.Exp(gain - slope);
        }

        public void Process(Span<float> stereo)
        {
            int n = stereo.Length / 2;
            for (int k = 0; k < n; k++)
            {
                double l = stereo[k * 2], r = stereo[k * 2 + 1];
                double abs = Math.Abs(l);
                abs += Math.Abs(r);
                abs /= 2;                                                     // link = average
                abs *= abs;                                                   // rms
                _linSlope += (abs - _linSlope) * (abs > _linSlope ? _attack : _release);
                double gain = 1.0;
                if (_linSlope > 0.0 && _linSlope > _adjKneeStart) gain = Gain();
                double factor = 1.0 * (gain * _makeup * 1.0 + (1.0 - 1.0));   // level_in · (gain · makeup · mix + (1 − mix))
                stereo[k * 2] = (float)(l * factor);
                stereo[k * 2 + 1] = (float)(r * factor);
            }
        }
    }

    /// <summary>af_agate.c, agate: downward, RMS detection, average link, in double.</summary>
    private sealed class GateProcessor : IProcessor
    {
        private readonly double _ratio, _thres, _knee, _kneeStart, _kneeStop, _linKneeStop, _range, _attack, _release;
        private double _linSlope;

        public GateProcessor(Dynamics d, int sampleRate)
        {
            _ratio = d.Ratio; _knee = GateKnee; _range = d.Range;
            double linThreshold = d.Threshold * d.Threshold;                  // rms detection
            double linKneeSqrt = Math.Sqrt(_knee);
            _attack = Math.Min(1.0, 1.0 / (d.Attack * sampleRate / 4000.0));
            _release = Math.Min(1.0, 1.0 / (d.Release * sampleRate / 4000.0));
            _linKneeStop = linThreshold * linKneeSqrt;
            double linKneeStart = linThreshold / linKneeSqrt;
            _thres = Math.Log(linThreshold);
            _kneeStart = Math.Log(linKneeStart);
            _kneeStop = Math.Log(_linKneeStop);
        }

        private double Gain()
        {
            double slope = Math.Log(_linSlope);
            double tratio = _ratio;
            double gain = (slope - _thres) * tratio + _thres, delta = tratio;
            if (_knee > 1.0 && slope > _kneeStart)
                gain = Hermite(slope, _kneeStart, _kneeStop, (_kneeStart - _thres) * tratio + _thres, _kneeStop, delta, 1.0);
            return Math.Max(_range, Math.Exp(gain - slope));
        }

        public void Process(Span<float> stereo)
        {
            int n = stereo.Length / 2;
            for (int k = 0; k < n; k++)
            {
                double l = stereo[k * 2], r = stereo[k * 2 + 1];
                double abs = Math.Abs(l);
                abs += Math.Abs(r);
                abs /= 2;
                abs *= abs;
                _linSlope += (abs - _linSlope) * (abs > _linSlope ? _attack : _release);
                double gain = 1.0;
                if (_linSlope > 0.0 && _linSlope < _linKneeStop) gain = Gain();
                double factor = 1.0 * gain * 1.0;                             // level_in · gain · makeup
                stereo[k * 2] = (float)(l * factor);
                stereo[k * 2 + 1] = (float)(r * factor);
            }
        }
    }
}
