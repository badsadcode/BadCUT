using System.Globalization;
using System.Text;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Media;
using BadCut.Timeline;

namespace BadCut.Export;

public sealed class ExportPlan
{
    public List<string> InputArgs { get; } = [];
    public string FilterGraph { get; set; } = "";
    public List<string> OutputArgs { get; } = [];
    public List<string> Warnings { get; } = [];
    public long Duration { get; set; }
    public long FrameCount { get; set; }
    public long SampleCount { get; set; }
    public string EncoderDescription { get; set; } = "";
    public int InputCount { get; set; }
    /// <summary>Render in two FFmpeg runs; the output arguments contain "%PASS%" where the pass number goes.</summary>
    public bool TwoPass { get; set; }
}

/// <summary>
/// Interim render engine (Milestone 1): compiles the timeline into one FFmpeg filter graph.
/// The same <see cref="ClipTiming"/> rules as <see cref="TimelineEvaluator"/> decide fades/crossfades,
/// so the export follows the edit semantics exactly. It will be replaced by the D3D11 compositor
/// for preview; the export path may keep using this graph as the CPU fallback.
/// </summary>
public static class FilterGraphBuilder
{
    /// <summary>
    /// swscale precision for conversions that touch RGB. swscale's default fast path biases RGB→YUV by 1–4 levels
    /// (mid-grey 128 came back as 124 after a round trip), which darkened exposure/temperature/tint (colorchannelmixer
    /// is RGB-only) and still images. Used ONLY there: on the per-frame YUV→YUV scale of every video clip it cost ~40 %
    /// export time for a ~1-level shift nobody can see (measured on Tom's PC, 2026-12-02).
    /// </summary>
    private const string SwsPrecision = "+accurate_rnd+full_chroma_int";

    private static string N(double v) => v.ToString("0.#########", CultureInfo.InvariantCulture);
    private static string Sec(long flicks) => N(Flicks.ToSeconds(flicks));

    /// <param name="masterGainDb">Extra gain on the final mix (loudness normalization).</param>
    /// <param name="limiterCeilingDb">When set, a true-peak-style limiter holds the mix under this level (dBTP).</param>
    /// <summary>Samples per step of keyframed clip gain (export and live mix both step on these boundaries).</summary>
    public const int VolumeBlock = 256;

    public static ExportPlan Build(Project p, Sequence seq, ExportProfile prof, EncoderInfo? encoder, long rangeStart, long rangeEnd, string workDir, double masterGainDb = 0, double? limiterCeilingDb = null)
    {
        if (rangeEnd <= rangeStart) throw new ArgumentException("Export range is empty.");
        var plan = new ExportPlan();
        var s = p.Settings;
        int W = prof.Width > 0 ? prof.Width : s.Width;
        int H = prof.Height > 0 ? prof.Height : s.Height;
        if (prof.Name.StartsWith("Preview", StringComparison.Ordinal)) { W = Even(s.Width / 4.0); H = Even(s.Height / 4.0); W = Math.Max(W, 320); H = Math.Max(H, 180); }
        W = Even(W); H = Even(H);
        var fps = prof.FrameRate != null && Rational.TryParse(prof.FrameRate, out var fr) ? fr : s.FrameRate;
        int sr = prof.SampleRate > 0 ? prof.SampleRate : s.SampleRate;
        double posScale = W / (double)s.Width;

        long len = rangeEnd - rangeStart;
        plan.Duration = len;
        plan.FrameCount = Math.Max(1, (long)Math.Ceiling(Flicks.ToSeconds(len) * fps.ToDouble() - 1e-6));
        plan.SampleCount = Flicks.ToSamplesFloor(len, sr);

        var g = new StringBuilder();
        int input = 0;
        void AddInput(params string[] args) { plan.InputArgs.AddRange(args); input++; }

        // ------------------------------------------------------------------ video
        if (prof.HasVideo)
        {
            bool alphaOut = prof.PixelFormat.Contains("yuva") || prof.PixelFormat.Contains("rgba");
            string bg = alphaOut ? "black@0" : s.BackgroundColor.Replace("#", "0x");
            // NB: FFmpeg's colour source only keeps "@0" transparency when RGBA is forced right after it.
            AddInput("-f", "lavfi", "-i", $"color=c={bg}:s={W}x{H}:r={fps}:d={Sec(len + p.FrameDuration)}{(alphaOut ? ",format=rgba" : "")}");
            string current = "[0:v]";
            g.Append($"{current}format={(alphaOut ? "yuva444p" : "yuv420p")},setsar=1[base];");
            current = "[base]";
            int layer = 0;
            // Bottom track first (Tracks[0] is on top).
            foreach (var track in Enumerable.Reverse(seq.Tracks))
            {
                if (track.Kind != TrackKind.Video || !TimelineEvaluator.IsTrackAudible(seq, track)) continue;
                foreach (var c0 in track.Clips.OrderBy(c => c.Start))
                {
                    var c = TrackEffects.Apply(track, c0);          // the clip's own effects, then the track's (as the GPU sees it)
                    long visStart = Math.Max(c.Start, rangeStart), visEnd = Math.Min(c.End, rangeEnd);
                    if (visEnd <= visStart) continue;
                    var media = p.FindMedia(c.MediaId);
                    if (c.Kind == ClipKind.Media && (media == null || media.IsMissing || !media.HasVideo))
                    {
                        if (media is { IsMissing: true }) plan.Warnings.Add($"Skipped '{c.Name}': media file is missing.");
                        continue;
                    }
                    long localA = visStart - c.Start, localB = visEnd - c.Start;
                    if (NeedsBlurBackground(p, c, media, W, H))
                    {
                        // Blur mode: a blurred, frame-filling copy of the clip goes underneath the sharp, fitted
                        // picture. It ignores position/scale/rotation (always fills the frame) but shares fades,
                        // opacity and grading. The interim engine simply decodes the source a second time.
                        string bgLbl = $"[bg{layer}]", bgOut = $"[bo{layer}]";
                        g.Append(BuildVideoClipChain(p, track, c, media, fps, W, H, posScale, workDir, plan, AddInput, () => input, blurBackground: true))
                         .Append($",trim=start={Sec(localA)}:end={Sec(localB)},setpts=PTS-STARTPTS+{Sec(visStart - rangeStart)}/TB{bgLbl};");
                        g.Append($"{current}{bgLbl}overlay=x=0:y=0:eof_action=pass:format=auto{bgOut};");
                        current = bgOut;
                    }
                    string chain = BuildVideoClipChain(p, track, c, media, fps, W, H, posScale, workDir, plan, AddInput, () => input);
                    string lbl = $"[v{layer}]";
                    g.Append(chain)
                     .Append($",trim=start={Sec(localA)}:end={Sec(localB)},setpts=PTS-STARTPTS+{Sec(visStart - rangeStart)}/TB{lbl};");
                    // Position (+ keyframes) is applied at overlay time in timeline seconds.
                    string tl = $"(t-{Sec(c.Start - rangeStart)})";
                    string xe = c.Params.TryGetValue(ParamIds.PositionX, out var px) ? ExprBuilder.Build(px, tl, v => v * posScale) : "0";
                    string ye = c.Params.TryGetValue(ParamIds.PositionY, out var py) ? ExprBuilder.Build(py, tl, v => v * posScale) : "0";
                    bool animatedPos = (px?.IsAnimated ?? false) || (py?.IsAnimated ?? false);
                    if (ShakeExpr(c, tl, p.Settings.Height, posScale) is { } shake)
                    {
                        xe = $"({xe})+{shake.X}"; ye = $"({ye})+{shake.Y}";
                        animatedPos = true;
                    }
                    string outLbl = $"[o{layer}]";
                    g.Append($"{current}{lbl}overlay=x='(W-w)/2+({xe})':y='(H-h)/2+({ye})':eof_action=pass:format=auto{(animatedPos ? ":eval=frame" : "")}{outLbl};");
                    current = outLbl;
                    layer++;
                }
            }
            // RGB output (preview frames, PNG sequences): convert precisely; it's one conversion per frame at the end.
            bool rgbOut = prof.PixelFormat.StartsWith("rgb") || prof.PixelFormat.StartsWith("bgr") || prof.PixelFormat.StartsWith("gbr");
            g.Append($"{current}fps={fps},{(rgbOut ? $"scale=flags=bicubic{SwsPrecision}," : "")}format={prof.PixelFormat}[vout];");
            plan.InputCount = input;
        }

        // ------------------------------------------------------------------ audio
        if (prof.HasAudio)
        {
            var labels = new List<string>();
            int ai = 0;
            foreach (var track in seq.AudioTracks)
            {
                if (!TimelineEvaluator.IsTrackAudible(seq, track)) continue;
                var trackLabels = new List<string>();
                foreach (var c in track.Clips.OrderBy(c => c.Start))
                {
                    long visStart = Math.Max(c.Start, rangeStart), visEnd = Math.Min(c.End, rangeEnd);
                    if (visEnd <= visStart) continue;
                    var media = p.FindMedia(c.MediaId);
                    // A stream index past the end can happen after "Replace media" with a file that has fewer streams.
                    if (media == null || media.IsMissing || !media.HasAudio || c.AudioStream < 0 || c.AudioStream >= media.AudioStreamCount) continue;
                    int idx = input;
                    AddInput(SourceInputArgs(c, media, p.FrameDuration));
                    long durSamples = Flicks.ToSamplesFloor(c.Duration, sr);
                    var env = ClipTiming.GetEnvelope(track, c);
                    var a = new StringBuilder($"[{idx}:a:{c.AudioStream}]aresample={sr},aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS");
                    if (Math.Abs(c.Speed - 1) > 1e-9) a.Append(c.PreservePitch ? "," + Atempo(c.Speed) : $",asetrate={N(sr * c.Speed)},aresample={sr}");
                    if (c.Reverse) a.Append(",areverse");
                    a.Append($",apad=whole_len={durSamples},atrim=end_sample={durSamples}");
                    a.Append(AudioEffects.FfmpegChain(c));                       // clip effects: on its own sound, before volume/fades/pan
                    double gainDb = track.VolumeDb + seq.MasterVolumeDb;
                    if (c.Params.TryGetValue(ParamIds.Volume, out var vol) && vol.IsAnimated)
                        // Keyframed gain is evaluated once per audio frame; fixed 256-sample frames (5.3 ms steps, no zipper
                        // noise) make the step points known, so the live mixer (VolumeBlock) can match them exactly.
                        a.Append($",asetnsamples=n={VolumeBlock}:p=0,volume=volume='pow(10,(({ExprBuilder.Build(vol, "t")})+{N(gainDb)})/20)':eval=frame");
                    else
                        a.Append($",volume={N(gainDb + (vol?.Value ?? 0))}dB");
                    if (env.FadeIn > 0) a.Append($",afade=t=in:st=0:d={Sec(env.FadeIn)}:curve={ClipTiming.AfadeName(ClipTiming.AudioInCurve(c, env))}");
                    if (env.FadeOut > 0) a.Append($",afade=t=out:st={Sec(c.Duration - env.FadeOut)}:d={Sec(env.FadeOut)}:curve={ClipTiming.AfadeName(ClipTiming.AudioOutCurve(c, env))}");
                    double pan = Math.Clamp(track.Pan + (c.Params.TryGetValue(ParamIds.Pan, out var pn) ? pn.Value : 0), -1, 1);
                    if (Math.Abs(pan) > 1e-6)
                    {
                        double l = pan > 0 ? 1 - pan : 1, r = pan < 0 ? 1 + pan : 1;
                        a.Append($",pan=stereo|c0={N(l)}*c0|c1={N(r)}*c1");
                    }
                    long sA = Flicks.ToSamplesFloor(visStart - c.Start, sr), sB = Flicks.ToSamplesFloor(visEnd - c.Start, sr);
                    long delay = Flicks.ToSamplesFloor(visStart - rangeStart, sr);
                    a.Append($",atrim=start_sample={sA}:end_sample={sB},asetpts=PTS-STARTPTS,adelay=delays={delay}S:all=1[a{ai}];");
                    g.Append(a);
                    trackLabels.Add($"[a{ai}]");
                    ai++;
                }
                // Track effects run on the track's mix (padded to the full length, so filter tails ring out as live).
                string trackFx = track.FxHost is { } host ? AudioEffects.FfmpegChain(host) : "";
                if (trackFx.Length > 0 && trackLabels.Count > 0)
                {
                    string sum = trackLabels.Count == 1 ? $"{trackLabels[0]}anull" : $"{string.Concat(trackLabels)}amix=inputs={trackLabels.Count}:normalize=0:dropout_transition=0";
                    g.Append($"{sum},apad=whole_len={plan.SampleCount}{trackFx}[at{ai}];");
                    labels.Add($"[at{ai}]");
                    ai++;
                }
                else labels.AddRange(trackLabels);
            }
            if (labels.Count == 0)
            {
                AddInput("-f", "lavfi", "-i", $"anullsrc=r={sr}:cl=stereo");
                labels.Add($"[{input - 1}:a]");
            }
            string ch = prof.AudioChannels == 1 ? "mono" : "stereo";
            if (labels.Count == 1) g.Append($"{labels[0]}anull");
            else g.Append($"{string.Concat(labels)}amix=inputs={labels.Count}:normalize=0:dropout_transition=0");
            if (Math.Abs(masterGainDb) > 1e-4) g.Append($",volume={N(masterGainDb)}dB");
            if (limiterCeilingDb is double ceiling) g.Append(PeakLimiter(ceiling, sr));
            g.Append($",apad=whole_len={plan.SampleCount},atrim=end_sample={plan.SampleCount},aformat=sample_fmts=fltp:channel_layouts={ch}[aout];");
            plan.InputCount = input;
        }

        plan.FilterGraph = g.ToString().TrimEnd(';');

        // ------------------------------------------------------------------ outputs
        if (prof.HasVideo)
        {
            plan.OutputArgs.AddRange(["-map", "[vout]", "-frames:v", plan.FrameCount.ToString(CultureInfo.InvariantCulture)]);
            plan.EncoderDescription = AddVideoEncoderArgs(plan, prof, encoder, fps, len);
            if (prof.Container != ContainerFormat.PngSequence)
                plan.OutputArgs.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv"]);
        }
        if (prof.HasAudio)
        {
            plan.OutputArgs.AddRange(["-map", "[aout]"]);
            plan.OutputArgs.AddRange(AudioEncoderArgs(prof, sr));
        }
        if (prof.Container is ContainerFormat.Mp4 or ContainerFormat.Mov) plan.OutputArgs.AddRange(["-movflags", "+faststart"]);
        return plan;
    }


    private static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);

    private static string Atempo(double speed)
    {
        var parts = new List<string>();
        double s = speed;
        while (s > 2.0) { parts.Add("atempo=2.0"); s /= 2.0; }
        while (s < 0.5) { parts.Add("atempo=0.5"); s /= 0.5; }
        parts.Add($"atempo={N(s)}");
        return string.Join(",", parts);
    }

    /// <summary>
    /// Lookahead limiter holding the mix under <paramref name="ceilingDb"/>. It runs 4× oversampled so the peaks it
    /// sees are close to true (inter-sample) peaks, with a small safety margin for the resampler. Auto-level is
    /// OFF (it would undo the normalization gain) and latency compensation ON (else audio drifts ~attack ms late).
    /// </summary>
    internal static string PeakLimiter(double ceilingDb, int sampleRate)
    {
        double limit = Math.Clamp(Math.Pow(10, (ceilingDb - 0.3) / 20), 0.0625, 1);
        return $",aresample={sampleRate * 4},alimiter=limit={N(limit)}:attack=1.5:release=60:level=false:latency=true,aresample={sampleRate}";
    }

    /// <summary>
    /// Pan/Crop (see <see cref="Cropping"/>): a still crop cuts whole even pixels; an animated one uses perspective
    /// (sub-pixel, evaluated per frame, so slow pans glide instead of stepping a pixel at a time) to stretch the
    /// moving rectangle over the frame, then scales it to the crop's starting size, which FFmpeg needs to stay fixed.
    /// </summary>
    private static string CropChain(Clip c, MediaAsset media, Rational fps, ExportPlan plan)
    {
        if (!Cropping.IsAnimated(c))
        {
            var (x, y, w, h) = Cropping.Pixels(Cropping.At(c, 0), media.Width, media.Height);
            return $",crop=w={w}:h={h}:x={x}:y={y}:exact=1";
        }
        if (Cropping.ChangesShape(c, media))
            plan.Warnings.Add($"'{c.Name}': the Pan/Crop frame changes shape while it moves; the export keeps the starting shape.");
        string time = $"(in/{N(fps.ToDouble())})";                      // perspective knows frames, not time
        string E(string id, string fallback) => c.Params.TryGetValue(id, out var v) ? $"({ExprBuilder.Build(v, time, x => Math.Clamp(x / 100.0, 0, 0.99))})" : fallback;
        string l = E(ParamIds.CropLeft, "0"), t = E(ParamIds.CropTop, "0"), r = E(ParamIds.CropRight, "0"), b = E(ParamIds.CropBottom, "0");
        // perspective maps pixel INDEXES (destination pixel i -> x0 + i·k), not pixel centres; shift by ½(1 − k) source
        // pixels so destination centres land on the right source centres, as the GPU's texture sampling does.
        string ox = $"0.5*(1-(1-{r}-{l}))", oy = $"0.5*(1-(1-{b}-{t}))";
        string X0 = $"({l}*W+{ox})", X1 = $"((1-{r})*W+{ox})", Y0 = $"({t}*H+{oy})", Y1 = $"((1-{b})*H+{oy})";
        var (pw, ph) = Cropping.PictureSize(c, media);
        return $",perspective=x0='{X0}':y0='{Y0}':x1='{X1}':y1='{Y0}':x2='{X0}':y2='{Y1}':x3='{X1}':y3='{Y1}':sense=source:interpolation=cubic:eval=frame" +
               $",scale={pw}:{ph}:flags=bicubic";
    }

    /// <summary>
    /// The clip's effects (BadFX), in order, on the fitted picture: the same maths as the GPU compositor's RunEffects.
    /// Keyframed settings reach filters that can't evaluate time through sendcmd, frame by frame.
    /// </summary>
    private static string EffectsChain(Clip c, Rational fps, int frameH, string workDir, (int W, int H) fitted,
        Action<string[]> addInput, Func<int> inputIndex)
    {
        var sb = new StringBuilder();
        double px = frameH / 1080.0;
        bool Anim(EffectInstance fx, string key) => c.Params.TryGetValue(fx.ParamId(key), out var v) && v.IsAnimated;
        const string ToRgb = ",scale=flags=bicubic" + SwsPrecision + ",format=gbrap", ToYuv = ",scale=flags=bicubic" + SwsPrecision + ",format=yuva420p";
        foreach (var fx in Effects.PixelEffects(c))
        {
            string tag = fx.Id.ToString("N")[..10];
            switch (fx.Type)
            {
                case Effects.Blur:
                {
                    // Gaussian in full-resolution RGB(A), like the GPU's separable pass (see the Blur backdrop notes).
                    // sigmaV is set too: gblur copies sigma into it only at start-up, so commands must change both.
                    string name = "gblur@fx" + tag;
                    double Sigma(long t) => Math.Max(0.01, Effects.Value(c, fx, "amount", t) * px);
                    string cmd = SendCmd(c, fps, workDir, tag, t => $"{name} sigma {N(Sigma(t))}, {name} sigmaV {N(Sigma(t))}", c.Params.TryGetValue(fx.ParamId("amount"), out var v) && v.IsAnimated);
                    sb.Append($",scale=flags=bicubic{SwsPrecision},format=gbrap{cmd},{name}=sigma={N(Sigma(c.Start))}:sigmaV={N(Sigma(c.Start))}:steps=4,scale=flags=bicubic{SwsPrecision},format=yuva420p");
                    break;
                }
                case Effects.Sharpen:
                {
                    // Unsharp mask from filters that take keyframes: E = grainextract(A, blur A), scaled around 128 by
                    // colorlevels, then grainmerge back onto A (the GPU's PSSharpen does the same 8-bit steps).
                    string gb = "gblur@sh" + tag, cl = "colorlevels@sh" + tag;
                    double Sigma(long t) => Math.Max(0.01, Effects.Value(c, fx, "radius", t) * px);
                    string Levels(long t)
                    {
                        var (a, b, o1, o2) = Effects.SharpenLevels(Effects.Value(c, fx, "amount", t));
                        return string.Join(", ", new[] { "r", "g", "b" }.SelectMany(ch => new[] { $"{cl} {ch}imin {N(a / 255.0)}", $"{cl} {ch}imax {N(b / 255.0)}", $"{cl} {ch}omin {N(o1 / 255.0)}", $"{cl} {ch}omax {N(o2 / 255.0)}" }));
                    }
                    string LevelsInit()
                    {
                        var (a, b, o1, o2) = Effects.SharpenLevels(Effects.Value(c, fx, "amount", c.Start));
                        return string.Join(":", new[] { "r", "g", "b" }.SelectMany(ch => new[] { $"{ch}imin={N(a / 255.0)}", $"{ch}imax={N(b / 255.0)}", $"{ch}omin={N(o1 / 255.0)}", $"{ch}omax={N(o2 / 255.0)}" }));
                    }
                    string cmd = SendCmd(c, fps, workDir, tag, t => $"{gb} sigma {N(Sigma(t))}, {gb} sigmaV {N(Sigma(t))}, " + Levels(t),
                        Anim(fx, "amount") || Anim(fx, "radius"));
                    string L(string n) => $"[{n}{tag}]";
                    sb.Append($"{ToRgb}{cmd},split=2{L("sa")}{L("sb")};{L("sb")}{gb}=sigma={N(Sigma(c.Start))}:sigmaV={N(Sigma(c.Start))}:steps=4{L("sc")};")
                      .Append($"{L("sa")}split=2{L("sd")}{L("se")};{L("sd")}{L("sc")}blend=all_mode=grainextract,{cl}={LevelsInit()}{L("sf")};")
                      .Append($"{L("se")}{L("sf")}blend=all_mode=grainmerge{ToYuv}");
                    break;
                }
                case Effects.Lut:
                {
                    // lut3d (trilinear, like the GPU's filtered 3D texture), then mix with the original by strength.
                    string mx = "mix@lt" + tag;
                    double Strength(long t) => Math.Clamp(Effects.Value(c, fx, "strength", t), 0, 1);
                    string W(long t) => $"{N(1 - Strength(t))} {N(Strength(t))}";
                    string cmd = SendCmd(c, fps, workDir, tag, t => $"{mx} weights '{W(t)}'", Anim(fx, "strength"));
                    string L(string n) => $"[{n}{tag}]";
                    sb.Append($"{ToRgb}{cmd},split=2{L("la")}{L("lb")};{L("lb")}lut3d=file='{TitleRenderer.EscapePath(fx.File!)}':interp=trilinear{L("lc")};")
                      .Append($"{L("la")}{L("lc")}{mx}=inputs=2:weights='{W(c.Start)}':scale=1{ToYuv}");
                    break;
                }
                case Effects.Glow:
                {
                    // Highlights (lutrgb, the GPU's PSHighlight curve), blurred, added on with opacity = amount.
                    int th = (int)Math.Round(Effects.StaticValue(c, fx, "threshold") * 255);
                    string curve = th >= 255 ? "0" : $"clip(round((val-{th})*255/{255 - th}),0,255)";
                    string gb = "gblur@gl" + tag, bl = "blend@gl" + tag;
                    double Sigma(long t) => Math.Max(0.01, Effects.Value(c, fx, "radius", t) * px);
                    double Amount(long t) => Math.Clamp(Effects.Value(c, fx, "amount", t), 0, 1);
                    string cmd = SendCmd(c, fps, workDir, tag, t => $"{gb} sigma {N(Sigma(t))}, {gb} sigmaV {N(Sigma(t))}, {bl} all_opacity {N(Amount(t))}",
                        Anim(fx, "radius") || Anim(fx, "amount"));
                    string L(string n) => $"[{n}{tag}]";
                    sb.Append($"{ToRgb}{cmd},split=2{L("ga")}{L("gb")};{L("gb")}lutrgb=r='{curve}':g='{curve}':b='{curve}',")
                      .Append($"{gb}=sigma={N(Sigma(c.Start))}:sigmaV={N(Sigma(c.Start))}:steps=4{L("gc")};")
                      .Append($"{L("ga")}{L("gc")}{bl}=all_mode=addition:all_opacity={N(Amount(c.Start))}{ToYuv}");
                    break;
                }
                case Effects.Vignette:
                {
                    // Multiply by BadCUT's own mask image (Effects.VignetteMask, the GPU's formula) with opacity = amount.
                    double size = Effects.StaticValue(c, fx, "size"), soft = Effects.StaticValue(c, fx, "softness");
                    Directory.CreateDirectory(workDir);
                    string mask = Path.Combine(workDir, $"vignette_{tag}_{fitted.W}x{fitted.H}.png");
                    PngWriter.WriteGray(mask, fitted.W, fitted.H, (x, y) =>
                        (byte)Math.Round(Effects.VignetteMask((x + 0.5) / fitted.W * 2 - 1, (y + 0.5) / fitted.H * 2 - 1, size, soft) * 255));
                    int idx = inputIndex();
                    addInput(["-loop", "1", "-framerate", fps.ToString(), "-i", mask]);
                    string bl = "blend@vg" + tag;
                    double Amount(long t) => Math.Clamp(Effects.Value(c, fx, "amount", t), 0, 1);
                    string cmd = SendCmd(c, fps, workDir, tag, t => $"{bl} all_opacity {N(Amount(t))}", Anim(fx, "amount"));
                    sb.Append($"{ToRgb}{cmd}[vA{tag}];[{idx}:v]format=gbrap[vM{tag}];[vA{tag}][vM{tag}]{bl}=all_mode=multiply:all_opacity={N(Amount(c.Start))}:shortest=1{ToYuv}");
                    break;
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Camera shake as overlay expressions (output pixels): the same three sine waves as Effects.ShakeOffset, scaled
    /// from 1080-line pixels to project pixels to output pixels. Null when the clip doesn't shake.
    /// </summary>
    private static (string X, string Y)? ShakeExpr(Clip c, string tl, int projectHeight, double posScale)
    {
        if (c.Kind != ClipKind.Media) return null;
        var parts = new List<(string X, string Y)>();
        foreach (var fx in Effects.Active(c).Where(e => e.Type == Effects.Shake))
        {
            string amount = c.Params.TryGetValue(fx.ParamId("amount"), out var a) ? ExprBuilder.Build(a, tl) : "0";
            double speed = Effects.StaticValue(c, fx, "speed"), scale = projectHeight / 1080.0 * posScale;
            var (phx, phy) = Effects.ShakePhases(fx.Id);
            string Wave(double[] ph) => string.Join("+", Enumerable.Range(0, 3).Select(i =>
                $"{N(Effects.ShakeWeights[i])}*sin({N(2 * Math.PI * Effects.ShakeFrequencies[i] * speed)}*{tl}+{N(ph[i])})"));
            parts.Add(($"({amount})*{N(scale)}*({Wave(phx)})", $"({amount})*{N(scale)}*({Wave(phy)})"));
        }
        return parts.Count == 0 ? null : (string.Join("+", parts.Select(x => x.X)), string.Join("+", parts.Select(x => x.Y)));
    }

    /// <summary>
    /// ",sendcmd=f='…'" feeding per-frame values to a named filter (written to a file in the work folder; each line
    /// takes effect half a frame before its frame), or "" when the value doesn't move.
    /// </summary>
    private static string SendCmd(Clip c, Rational fps, string workDir, string tag, Func<long, string> commandsAt, bool animated)
    {
        if (!animated) return "";
        var lines = new StringBuilder();
        long frames = (long)Math.Ceiling(Flicks.ToSeconds(c.Duration) * fps.ToDouble());
        for (long i = 1; i <= frames; i++)
            lines.Append(N((i - 0.5) / fps.ToDouble())).Append(' ').Append(commandsAt(c.Start + FrameRates.FrameToFlicks(i, fps))).Append(";\n");
        Directory.CreateDirectory(workDir);
        string file = Path.Combine(workDir, $"fx_{tag}_{c.Id:N}.cmd");
        File.WriteAllText(file, lines.ToString());
        return $",sendcmd=f='{TitleRenderer.EscapePath(file)}'";
    }

    /// <summary>True when a Blur-framed clip's shape differs from the frame, so there are bars to fill.</summary>
    private static bool NeedsBlurBackground(Project p, Clip c, MediaAsset? media, int W, int H)
    {
        if (c.Kind != ClipKind.Media || media == null || c.EffectiveFit(p.Settings) != FrameFit.Blur) return false;
        var (fw, fh) = FittedSize(c, media, W, H, FrameFit.Fit);
        return fw < W - 2 || fh < H - 2;
    }

    /// <param name="blurBackground">Build the Blur-mode backdrop instead of the clip itself: cover the frame,
    /// blur, darken; no scale/rotation (fades, opacity and grading still apply).</param>
    /// <summary>A short, stable name for some content (file names of generated pictures).</summary>
    private static string ContentHash(string content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..16].ToLowerInvariant();

    /// <summary>
    /// Writes a generated file once: to a temporary name, then moved into place, so a render running at the same time
    /// never reads it half-written. An existing file (same name = same content) is reused.
    /// </summary>
    private static void WriteOnce(string path, Action<string> write)
    {
        if (File.Exists(path)) return;
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            write(tmp);
            try { File.Move(tmp, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }               // someone else finished it first: same content
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    /// <summary>
    /// The clip's mask image as an input (gray, at the picture's fitted size): one looping PNG when nothing moves, or a
    /// timed list of PNGs (one per distinct mask state, frame by frame) when the masks are keyframed.
    /// </summary>
    private static int MaskInput(Clip c, Rational fps, int frameH, (int W, int H) size, long duration, string workDir,
        Action<string[]> addInput, Func<int> inputIndex)
    {
        Directory.CreateDirectory(workDir);
        var files = new Dictionary<string, string>();
        string Png(long t)
        {
            string key = Masks.StateKey(c, t);
            if (files.TryGetValue(key, out var have)) return have;
            // Named after the mask's exact state: renders running side by side (the gallery) never share a wrong file.
            string png = Path.Combine(workDir, $"mask_{ContentHash(key + frameH)}_{size.W}x{size.H}.png");
            WriteOnce(png, tmp =>
            {
                var gray = Masks.Raster(c, t, size.W, size.H, frameH);
                PngWriter.WriteGray(tmp, size.W, size.H, (x, y) => gray[y * size.W + x]);
            });
            return files[key] = png;
        }
        int idx = inputIndex();
        if (!Masks.IsAnimated(c))
        {
            addInput(["-loop", "1", "-framerate", fps.ToString(), "-t", Sec(duration), "-i", Png(c.Start)]);
            return idx;
        }
        long frames = (long)Math.Ceiling(Flicks.ToSeconds(duration) * fps.ToDouble());
        var list = new StringBuilder("ffconcat version 1.0\n");
        string? current = null; long runStart = 0;
        void Flush(long end)
        {
            if (current == null) return;
            list.Append($"file '{current.Replace("\\", "/")}'\nduration {N((end - runStart) / fps.ToDouble())}\n");
        }
        for (long i = 0; i < frames; i++)
        {
            string png = Png(c.Start + FrameRates.FrameToFlicks(i, fps));
            if (png == current) continue;
            Flush(i);
            current = png; runStart = i;
        }
        Flush(frames);
        list.Append($"file '{current!.Replace("\\", "/")}'\n");                    // concat needs the last picture once more
        string listFile = Path.Combine(workDir, $"mask_{c.Id:N}_{size.W}x{size.H}.ffconcat");
        File.WriteAllText(listFile, list.ToString());
        addInput(["-f", "concat", "-safe", "0", "-i", listFile]);
        return idx;
    }

    private static string BuildVideoClipChain(Project p, Track track, Clip c, MediaAsset? media, Rational fps, int W, int H, double posScale,
        string workDir, ExportPlan plan, Action<string[]> addInput, Func<int> inputIndex, bool blurBackground = false)
    {
        var sb = new StringBuilder();
        long durWithPad = c.Duration + p.FrameDuration;
        if (c.Kind == ClipKind.Title && TitleRasterizer.Current is { } rasterizer)
        {
            // The shared title renderer (the GPU preview draws the very same picture), handed over as a still PNG.
            var title = c.Title ?? new TitleSettings();
            Directory.CreateDirectory(workDir);
            string Png(int visible)
            {
                // Named after the content: an edited title (same clip, same size) can never pick up an old picture.
                string png = Path.Combine(workDir, $"title_{ContentHash(System.Text.Json.JsonSerializer.Serialize(title))}_{W}x{H}_{visible}.png");
                WriteOnce(png, tmp =>
                {
                    var img = rasterizer.Render(title, W, H, visible);
                    PngWriter.WriteBgra(tmp, img.Width, img.Height, img.Bgra);
                });
                return png;
            }
            int idx = inputIndex();
            if (c.Params.TryGetValue(ParamIds.TitleReveal, out var reveal) && reveal.IsAnimated)
            {
                // Typewriter: one picture per letter count, timed frame by frame (FFmpeg's concat demuxer), the
                // count the GPU preview shows at each frame time.
                long frames = (long)Math.Ceiling(Flicks.ToSeconds(durWithPad) * fps.ToDouble());
                var list = new StringBuilder("ffconcat version 1.0\n");
                int? current = null; long runStart = 0;
                void Flush(long end)
                {
                    if (current is not int k) return;
                    list.Append($"file '{Png(k).Replace("\\", "/")}'\nduration {N((end - runStart) / fps.ToDouble())}\n");
                }
                for (long i = 0; i < frames; i++)
                {
                    int k = TitleAnimations.VisibleAt(c, c.Start + FrameRates.FrameToFlicks(i, fps));
                    if (k == current) continue;
                    Flush(i);
                    current = k; runStart = i;
                }
                Flush(frames);
                list.Append($"file '{Png(current ?? -1).Replace("\\", "/")}'\n");               // concat needs the last picture once more
                string listFile = Path.Combine(workDir, $"title_{c.Id:N}_{W}x{H}.ffconcat");
                File.WriteAllText(listFile, list.ToString());
                addInput(["-f", "concat", "-safe", "0", "-i", listFile]);
            }
            else
                addInput(["-loop", "1", "-framerate", fps.ToString(), "-t", Sec(durWithPad), "-i", Png(TitleAnimations.VisibleAt(c, c.Start))]);
            sb.Append($"[{idx}:v]format=rgba,setpts=PTS-STARTPTS");
        }
        else if (c.Kind == ClipKind.Title)
        {
            int idx = inputIndex();
            addInput(["-f", "lavfi", "-i", $"color=c=black@0:s={W}x{H}:r={fps}:d={Sec(durWithPad)},format=rgba"]);   // see note on base
            sb.Append($"[{idx}:v]format=yuva444p,{TitleRenderer.DrawText(c.Title ?? new TitleSettings(), workDir, H / 1080.0)}");
        }
        else if (c.Kind == ClipKind.SolidColor)
        {
            int idx = inputIndex();
            addInput(["-f", "lavfi", "-i", $"color=c={(c.SolidColor ?? "#000000").Replace("#", "0x")}:s={W}x{H}:r={fps}:d={Sec(durWithPad)}"]);
            sb.Append($"[{idx}:v]format=yuva420p");
        }
        else if (media!.Kind == MediaKind.Image)
        {
            int idx = inputIndex();
            addInput(["-loop", "1", "-framerate", fps.ToString(), "-t", Sec(durWithPad), "-i", media.Path]);
            sb.Append($"[{idx}:v]setpts=PTS-STARTPTS");
        }
        else
        {
            int idx = inputIndex();
            addInput(SourceInputArgs(c, media, p.FrameDuration));
            sb.Append($"[{idx}:v]setpts=PTS-STARTPTS");
            if (c.Reverse)
            {
                sb.Append(",reverse");
                if (c.SourceLength > Flicks.PerSecond * 30) plan.Warnings.Add($"'{c.Name}': reversing long clips needs a lot of RAM in the interim export engine.");
            }
            if (Math.Abs(c.Speed - 1) > 1e-9) sb.Append($",setpts=(PTS-STARTPTS)/{N(c.Speed)}");
            if (media.IsHdr) plan.Warnings.Add($"'{c.Name}' is HDR ({media.ColorTransfer}); HDR→SDR tone mapping is not implemented yet, colours will look flat.");
        }
        sb.Append($",fps={fps},trim=duration={Sec(c.Duration)},setpts=PTS-STARTPTS");
        if (c.Kind == ClipKind.Media && media != null && Cropping.HasCrop(c)) sb.Append(CropChain(c, media, fps, plan));

        if (blurBackground)
        {
            // Cover the frame exactly, then blur at quarter resolution (fast, and smoother) and darken a little so
            // the sharp picture on top stands out. Blur in full-resolution RGB (gbrp): on 4:2:0 YUV, gblur would blur
            // the half-size colour planes twice as wide as brightness. steps=4 makes gblur's recursive filter close to
            // a true Gaussian. Both so the export matches the GPU compositor's Gaussian of the same sigma.
            int qw = Even(W / 4.0), qh = Even(H / 4.0);
            double sigma = Math.Max(2, Math.Min(qw, qh) / 22.0);
            sb.Append($",scale={W}:{H}:force_original_aspect_ratio=increase:out_color_matrix=bt709:out_range=tv:flags=bilinear,crop={W}:{H}");
            sb.Append($",scale={qw}:{qh}:flags=area{SwsPrecision},format=gbrp,gblur=sigma={N(sigma)}:steps=4,scale={W}:{H}:flags=bicubic{SwsPrecision},eq=brightness=-0.08");
        }
        else if (c.Kind != ClipKind.Title && c.Kind != ClipKind.SolidColor)
        {
            // Fit/Blur (whole picture) or Fill (cover the frame). The overlay onto the frame-sized base crops
            // the overflow and already centres + offsets by Position X/Y, so panning a filled clip needs nothing
            // extra. Fill rounds UP so float error can never leave a sliver of bar. Then convert to Rec.709 limited.
            bool fill = c.EffectiveFit(p.Settings) == FrameFit.Fill;
            string fit = $"{(fill ? "max" : "min")}({W}/iw\\,{H}/ih)", round = fill ? "ceil" : "trunc";
            string precision = media?.Kind == MediaKind.Image ? SwsPrecision : "";      // stills are usually RGB (PNG)
            sb.Append($",scale=w='{round}(iw*{fit}/2)*2':h='{round}(ih*{fit}/2)*2':out_color_matrix=bt709:out_range=tv:flags=bicubic{precision}");
        }
        sb.Append(",format=yuva420p");
        if (!blurBackground && c.Kind == ClipKind.Media)
        {
            var fitted = FittedSize(c, media, W, H, c.EffectiveFit(p.Settings));
            string effects = EffectsChain(c, fps, H, workDir, fitted, addInput, inputIndex);
            bool masked = Masks.Any(c) && (c.MaskTarget == MaskTarget.Picture || effects.Length > 0);
            if (!masked) sb.Append(effects);
            else
            {
                // Masks: the very image the GPU uses (Masks.Raster), as an input stream at the picture's fitted size.
                string tag = c.Id.ToString("N")[..10];
                int mi = MaskInput(c, fps, H, fitted, durWithPad, workDir, addInput, inputIndex);
                if (c.MaskTarget == MaskTarget.Effects)
                {
                    // Effects only inside: original and effected copies, merged through the mask (every plane, so the
                    // mask is copied into all four planes of a yuva420p picture, chroma at half size).
                    sb.Append($"[mo{tag}];[{mi}:v]format=gray,split=4[my{tag}][mu{tag}][mv{tag}][ma{tag}];" +
                              $"[mu{tag}]scale=w=iw/2:h=ih/2:flags=bilinear[mu2{tag}];[mv{tag}]scale=w=iw/2:h=ih/2:flags=bilinear[mv2{tag}];" +
                              $"[my{tag}][mu2{tag}][mv2{tag}][ma{tag}]mergeplanes=format=yuva420p:map0s=0:map0p=0:map1s=1:map1p=0:map2s=2:map2p=0:map3s=3:map3p=0[mk{tag}];" +
                              $"[mo{tag}]split[mb{tag}][me{tag}];[me{tag}]null{effects}[mf{tag}];[mb{tag}][mf{tag}][mk{tag}]maskedmerge");
                }
                else
                {
                    // Cut the picture: its alpha × the mask (8-bit, truncated), as the GPU's PSMaskAlpha.
                    sb.Append(effects);
                    sb.Append($"[mo{tag}];[{mi}:v]format=gray[mg{tag}];[mo{tag}]split[mp{tag}][mx{tag}];[mx{tag}]alphaextract[mal{tag}];" +
                              $"[mal{tag}][mg{tag}]blend=all_mode=multiply[mam{tag}];[mp{tag}][mam{tag}]alphamerge,format=yuva420p");
                }
            }
        }

        // Stretch (Width/Height %), then scale relative to that size (never on the blur backdrop, which always fills the frame).
        double stretchX = c.Params.TryGetValue(ParamIds.StretchX, out var stx) ? stx.Value : 100;
        double stretchY = c.Params.TryGetValue(ParamIds.StretchY, out var sty) ? sty.Value : 100;
        bool stretched = !blurBackground && (Math.Abs(stretchX - 100) > 1e-6 || Math.Abs(stretchY - 100) > 1e-6);
        if (stretched)
            sb.Append($",scale=w='max(2\\,trunc(iw*{N(stretchX / 100)}/2)*2)':h='max(2\\,trunc(ih*{N(stretchY / 100)}/2)*2)':flags=bicubic");
        AnimatedValue? sc = null, rot = null;
        if (!blurBackground) { c.Params.TryGetValue(ParamIds.Scale, out sc); c.Params.TryGetValue(ParamIds.Rotation, out rot); }
        if (sc != null && sc.IsAnimated)
        {
            // Animated scale must NOT change the frame size per frame: FFmpeg >= 7 rejects mid-stream size
            // changes. Pad onto a fixed transparent canvas and zoom with zoompan, whose output size is constant.
            var (fw, fh) = FittedSize(c, media, W, H, c.EffectiveFit(p.Settings));
            if (stretched)
            {
                fw = Math.Max(2, (int)Math.Truncate(fw * stretchX / 100 / 2) * 2);
                fh = Math.Max(2, (int)Math.Truncate(fh * stretchY / 100 / 2) * 2);
            }
            double maxS = 0, minS = double.MaxValue;
            for (int i = 0; i <= 64; i++)
            {
                double v = sc.Evaluate(c.Duration * i / 64) / 100.0;
                maxS = Math.Max(maxS, v); minS = Math.Min(minS, v);
            }
            foreach (var k in sc.Keyframes) { maxS = Math.Max(maxS, k.Value / 100.0); minS = Math.Min(minS, k.Value / 100.0); }
            maxS = Math.Max(maxS, 0.02);
            if (minS < maxS / 8) { plan.Warnings.Add($"'{c.Name}': scale animation range limited to 8:1 in export."); minS = maxS / 8; }
            minS = Math.Max(minS, 0.0025);
            int ow = Even(fw * maxS), oh = Even(fh * maxS);
            int pw = Even(fw * maxS / minS), ph = Even(fh * maxS / minS);
            string se = ExprBuilder.Build(sc, "it", v => Math.Max(v / 100.0, minS) / minS);
            sb.Append($",pad=w={pw}:h={ph}:x=(ow-iw)/2:y=(oh-ih)/2:color=black@0");
            sb.Append($",zoompan=z='{se}':x='iw/2-iw/zoom/2':y='ih/2-ih/zoom/2':d=1:s={ow}x{oh}:fps={fps},format=yuva420p");
        }
        else if (sc != null && Math.Abs(sc.Value - 100) > 1e-6)
        {
            string f = N(sc.Value / 100.0);
            sb.Append($",scale=w='max(2\\,trunc(iw*{f}/2)*2)':h='max(2\\,trunc(ih*{f}/2)*2)':flags=bicubic");
        }
        if (rot != null && (rot.IsAnimated || Math.Abs(rot.Value) > 1e-6))
        {
            string re = ExprBuilder.Build(rot, "t", v => v * Math.PI / 180);
            sb.Append($",rotate=a='{re}':ow='hypot(iw\\,ih)':oh='hypot(iw\\,ih)':c=none");
        }

        // Colour grading.
        double Val(string id) => c.Params.TryGetValue(id, out var v) ? v.Value : ParamIds.DefaultOf(id);
        bool Anim(string id) => c.Params.TryGetValue(id, out var v) && v.IsAnimated;
        if (Anim(ParamIds.Contrast) || Anim(ParamIds.Saturation) || Math.Abs(Val(ParamIds.Contrast) - 1) > 1e-6 || Math.Abs(Val(ParamIds.Saturation) - 1) > 1e-6)
        {
            string ce = c.Params.TryGetValue(ParamIds.Contrast, out var cv) ? ExprBuilder.Build(cv, "t") : "1";
            string se2 = c.Params.TryGetValue(ParamIds.Saturation, out var sv) ? ExprBuilder.Build(sv, "t") : "1";
            sb.Append($",eq=contrast='{ce}':saturation='{se2}':eval={(Anim(ParamIds.Contrast) || Anim(ParamIds.Saturation) ? "frame" : "init")}");
        }
        double exposure = Val(ParamIds.Exposure), temp = Val(ParamIds.Temperature), tint = Val(ParamIds.Tint);
        bool mixAnimated = Anim(ParamIds.Exposure) || Anim(ParamIds.Temperature) || Anim(ParamIds.Tint);
        (double R, double G, double B) Mix(double e, double tp, double tn)
        {
            double k = Math.Pow(2, e);
            return (k * (1 + tp / 400.0), k * (1 - tn / 400.0), k * (1 - tp / 400.0));
        }
        // Colour wheels: lutrgb with the ColorWheels formula per channel, inside the same RGB stretch as the mixer.
        var wheels = ColorWheels.Of(c);
        string wheelsLut = "";
        if (!wheels.IsNeutral)
        {
            string Ch(int i) => $"clip(round(255*pow(clip({N(wheels.Gain[i])}*(val/255+{N(wheels.Lift[i])}*(1-val/255))\\,0\\,1)\\,{N(wheels.Exponent[i])}))\\,0\\,255)";
            wheelsLut = $",lutrgb=r='{Ch(0)}':g='{Ch(1)}':b='{Ch(2)}'";
        }
        if (mixAnimated || Math.Abs(exposure) > 1e-6 || Math.Abs(temp) > 1e-6 || Math.Abs(tint) > 1e-6)
        {
            // colorchannelmixer is RGB-only: convert there and back explicitly, with precise rounding.
            var (r, gC, b) = Mix(c.Param(ParamIds.Exposure, c.Start), c.Param(ParamIds.Temperature, c.Start), c.Param(ParamIds.Tint, c.Start));
            string name = "colorchannelmixer@grade" + c.Id.ToString("N")[..10];
            string cmds = "";
            if (mixAnimated)
            {
                // colorchannelmixer can't take expressions of time, but it accepts commands: sendcmd feeds it the
                // keyframed values frame by frame (written to a file; each takes effect half a frame early, so it is
                // in place for its frame). Same values the GPU evaluates at the same frame times.
                var lines = new StringBuilder();
                long frames = (long)Math.Ceiling(Flicks.ToSeconds(c.Duration) * fps.ToDouble());
                for (long i = 1; i <= frames; i++)
                {
                    long local = FrameRates.FrameToFlicks(i, fps);
                    var (ri, gi, bi) = Mix(c.Param(ParamIds.Exposure, c.Start + local), c.Param(ParamIds.Temperature, c.Start + local), c.Param(ParamIds.Tint, c.Start + local));
                    double at = (i - 0.5) / fps.ToDouble();
                    lines.Append(N(at)).Append(' ').Append($"{name} rr {N(ri)}, {name} gg {N(gi)}, {name} bb {N(bi)};").Append('\n');
                }
                string file = Path.Combine(workDir, $"grade_{c.Id:N}.cmd");
                Directory.CreateDirectory(workDir);
                File.WriteAllText(file, lines.ToString());
                cmds = $",sendcmd=f='{TitleRenderer.EscapePath(file)}'";
            }
            sb.Append($",scale=flags=bicubic{SwsPrecision},format=gbrap{cmds},{name}=rr={N(r)}:gg={N(gC)}:bb={N(b)}{wheelsLut},scale=flags=bicubic{SwsPrecision},format=yuva420p");
        }
        else if (wheelsLut.Length > 0)
            sb.Append($",scale=flags=bicubic{SwsPrecision},format=gbrap{wheelsLut},scale=flags=bicubic{SwsPrecision},format=yuva420p");

        // Fades / crossfades (alpha) and opacity — the same envelope rules as the evaluator.
        var env = ClipTiming.GetEnvelope(track, c);
        long outLen = env.CrossfadeOut ? c.FadeOut : env.FadeOut;
        if (env.FadeIn > 0 || outLen > 0)
        {
            // Fades of any shape: the alpha multiplier the preview uses (ClipTiming.VideoFadeFactor), fed to
            // colorchannelmixer frame by frame. (FFmpeg's fade filter is linear only, so a Smooth fade used to
            // export as a straight line while the preview curved.)
            string name = "colorchannelmixer@fade" + c.Id.ToString("N")[..10];
            double F(long t) => ClipTiming.VideoFadeFactor(c, env, t);
            sb.Append(SendCmd(c, fps, workDir, "fade" + (blurBackground ? "bg" : ""), t => $"{name} aa {N(F(t))}", animated: true));
            sb.Append($",{name}=aa={N(F(c.Start))}");
        }
        double trackOpacity = track.Opacity / 100.0;
        if (c.Params.TryGetValue(ParamIds.Opacity, out var op) && op.IsAnimated)
        {
            string oe = ExprBuilder.Build(op, "T", v => v / 100.0 * trackOpacity);
            sb.Append($",geq=lum='lum(X\\,Y)':cb='cb(X\\,Y)':cr='cr(X\\,Y)':a='alpha(X\\,Y)*clip({oe}\\,0\\,1)'");
        }
        else
        {
            double o = (op?.Value ?? 100) / 100.0 * trackOpacity;
            if (o < 0.9999) sb.Append($",colorchannelmixer=aa={N(Math.Clamp(o, 0, 1))}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Input arguments for a media clip. A looping clip (trimmed past the end of its media) reads the file
    /// with -stream_loop: the first pass starts at the clip's source in-point, later passes from the start.
    /// </summary>
    private static string[] SourceInputArgs(Clip c, MediaAsset media, long frame)
    {
        if (c.IsLooping(media.Duration))
            return ["-stream_loop", "-1", "-ss", Sec(c.SourceIn % media.Duration), "-t", Sec(c.SourceLength + frame), "-i", media.Path];
        return ["-ss", Sec(c.SourceIn), "-t", Sec(c.SourceLength + frame), "-i", media.Path];
    }

    /// <summary>The clip's size after Fit/Fill — mirrors the scale expression used in the chain.</summary>
    private static (int W, int H) FittedSize(Clip c, MediaAsset? media, int W, int H, FrameFit mode)
    {
        if (c.Kind != ClipKind.Media || media == null || media.Width <= 0 || media.Height <= 0) return (W, H);
        var (mw, mh) = Cropping.PictureSize(c, media);                  // the Pan/Crop part is the picture
        double sx = W / (double)mw, sy = H / (double)mh;
        if (mode == FrameFit.Fill)
        {
            double cover = Math.Max(sx, sy);
            return ((int)Math.Ceiling(mw * cover / 2) * 2, (int)Math.Ceiling(mh * cover / 2) * 2);
        }
        double fit = Math.Min(sx, sy);     // Fit, and the sharp picture in Blur mode
        return ((int)Math.Floor(mw * fit / 2) * 2, (int)Math.Floor(mh * fit / 2) * 2);
    }

    /// <summary>Encoders that do two-pass as two FFmpeg runs (the runner swaps "%PASS%" for 1, then 2).</summary>
    public static bool SupportsTwoPass(string ffmpegEncoder) => ffmpegEncoder is "libx264" or "libx265" or "libvpx-vp9" or "libaom-av1";

    /// <summary>Speed step 0 (ultrafast) … 8 (veryslow) from the profile's x264-style name.</summary>
    private static int SpeedStep(ExportProfile prof)
    {
        int i = ExportProfile.SpeedPresets.ToList().IndexOf(prof.Preset);
        return i < 0 ? 5 : i;
    }

    private static string AddVideoEncoderArgs(ExportPlan plan, ExportProfile prof, EncoderInfo? enc, Rational fps, long len)
    {
        if (enc == null) throw new InvalidOperationException($"No working encoder for {prof.VideoCodec}.");
        var o = plan.OutputArgs;
        o.AddRange(["-c:v", enc.FfmpegName]);
        int gop = Math.Max(1, (int)Math.Round(fps.ToDouble() * prof.KeyframeIntervalSeconds));
        int kbps = prof.VideoBitrateKbps;
        bool bitrate = prof.RateControl != RateControl.Quality;
        bool twoPass = prof.TwoPass && bitrate && SupportsTwoPass(enc.FfmpegName);
        bool nvencMultipass = prof.TwoPass && bitrate && enc.FfmpegName.EndsWith("_nvenc");
        if (prof.TwoPass && bitrate && !twoPass && !nvencMultipass)
            plan.Warnings.Add($"Two-pass isn't available with {enc.FfmpegName}; rendered in one pass.");
        if (prof.RateControl == RateControl.TargetSize)
        {
            double sec = Math.Max(0.1, Flicks.ToSeconds(len));
            kbps = Math.Max(100, (int)(prof.TargetSizeMB * 8 * 1024 * 1024 / sec / 1000) - (prof.HasAudio ? prof.AudioBitrateKbps : 0) - 16);
            plan.Warnings.Add(twoPass || nvencMultipass
                ? $"Target size mode: video bitrate set to {kbps} kbps (two-pass)."
                : $"Target size mode: video bitrate set to {kbps} kbps (single pass — size is approximate).");
        }
        int maxKbps = prof.MaxBitrateKbps > kbps && prof.RateControl == RateControl.Bitrate ? prof.MaxBitrateKbps : kbps;
        string q = prof.Quality.ToString(CultureInfo.InvariantCulture);
        string b = $"{kbps}k", max = $"{maxKbps}k", buf = $"{maxKbps * 2}k";
        int step = SpeedStep(prof);
        string Pix8or10(string tenBitFormat) => prof.TenBit ? tenBitFormat : "yuv420p";
        switch (enc.FfmpegName)
        {
            case "libx264":
            case "libx265":
                o.AddRange(["-preset", ExportProfile.SpeedPresets[step]]);
                if (bitrate) o.AddRange(["-b:v", b, "-maxrate", max, "-bufsize", buf]); else o.AddRange(["-crf", q]);
                if (enc.FfmpegName == "libx265")
                    o.AddRange(["-x265-params", "log-level=error" + (twoPass ? ":pass=%PASS%:stats=badcut_pass.x265" : ""), "-tag:v", "hvc1"]);
                else if (twoPass) o.AddRange(["-pass", "%PASS%", "-passlogfile", "badcut_pass"]);
                o.AddRange(["-g", gop.ToString(), "-pix_fmt", prof.PixelFormat.StartsWith("yuv420p") ? Pix8or10("yuv420p10le") : prof.PixelFormat]);
                break;
            case var n when n.EndsWith("_nvenc"):
                o.AddRange(["-preset", $"p{Math.Clamp(step - 1, 1, 7)}", "-tune", "hq"]);              // medium -> p4... veryslow -> p7
                if (bitrate) o.AddRange(["-rc", "vbr", "-b:v", b, "-maxrate", max, "-bufsize", buf]); else o.AddRange(["-rc", "vbr", "-cq", q, "-b:v", "0"]);
                if (nvencMultipass) o.AddRange(["-multipass", "fullres"]);
                bool nv10 = prof.TenBit && !n.StartsWith("h264");                                   // NVENC H.264 is 8-bit only
                if (prof.TenBit && !nv10) plan.Warnings.Add("NVENC H.264 is 8-bit only; rendered in 8-bit (choose HEVC for 10-bit on the GPU).");
                o.AddRange(["-g", gop.ToString(), "-pix_fmt", nv10 ? "p010le" : "yuv420p"]);
                if (n.StartsWith("hevc")) o.AddRange(["-tag:v", "hvc1"]);
                break;
            case var n when n.EndsWith("_amf"):
                o.AddRange(["-quality", step <= 2 ? "speed" : step <= 5 ? "balanced" : "quality"]);
                if (bitrate) o.AddRange(["-rc", "vbr_peak", "-b:v", b, "-maxrate", max]); else o.AddRange(["-rc", "cqp", "-qp_i", q, "-qp_p", q, "-qp_b", q]);
                o.AddRange(["-g", gop.ToString(), "-pix_fmt", "yuv420p"]);
                if (prof.TenBit) plan.Warnings.Add("AMF renders 8-bit here.");
                if (n.StartsWith("hevc")) o.AddRange(["-tag:v", "hvc1"]);
                break;
            case var n when n.EndsWith("_qsv"):
                o.AddRange(["-preset", ExportProfile.SpeedPresets[Math.Max(2, step)]]);              // QSV starts at veryfast
                if (bitrate) o.AddRange(["-b:v", b, "-maxrate", max]); else o.AddRange(["-global_quality", q]);
                bool q10 = prof.TenBit && !n.StartsWith("h264");
                o.AddRange(["-g", gop.ToString(), "-pix_fmt", q10 ? "p010le" : "nv12"]);
                if (n.StartsWith("hevc")) o.AddRange(["-tag:v", "hvc1"]);
                break;
            case "libsvtav1":
                o.AddRange(["-preset", (12 - Math.Max(0, step - 1)).ToString(), "-g", gop.ToString(), "-pix_fmt", Pix8or10("yuv420p10le")]);   // medium -> 8
                if (bitrate) o.AddRange(["-b:v", b]); else o.AddRange(["-crf", (prof.Quality + 10).ToString()]);
                break;
            case "libaom-av1":
                o.AddRange(["-cpu-used", Math.Clamp(8 - step, 1, 8).ToString(), "-row-mt", "1", "-g", gop.ToString(), "-pix_fmt", Pix8or10("yuv420p10le")]);
                if (bitrate) o.AddRange(["-b:v", b, "-maxrate", max]); else o.AddRange(["-crf", (prof.Quality + 10).ToString(), "-b:v", "0"]);
                if (twoPass) o.AddRange(["-pass", "%PASS%", "-passlogfile", "badcut_pass"]);
                break;
            case "libvpx-vp9":
                o.AddRange(["-row-mt", "1", "-deadline", "good", "-cpu-used", Math.Clamp(8 - step, 0, 8).ToString(), "-g", gop.ToString(), "-pix_fmt", Pix8or10("yuv420p10le")]);
                if (bitrate) o.AddRange(["-b:v", b, "-maxrate", max]); else o.AddRange(["-crf", q, "-b:v", "0"]);
                if (twoPass) o.AddRange(["-pass", "%PASS%", "-passlogfile", "badcut_pass"]);
                break;
            case "prores_ks":
                bool alpha = prof.PixelFormat.StartsWith("yuva");
                o.AddRange(["-profile:v", alpha ? "4444" : "hq", "-vendor", "apl0", "-pix_fmt", alpha ? "yuva444p10le" : "yuv422p10le"]);
                if (alpha) o.AddRange(["-alpha_bits", "16"]);
                break;
            case "dnxhd":
                o.AddRange(["-profile:v", "dnxhr_hq", "-pix_fmt", "yuv422p"]);
                break;
            case "ffv1":
                o.AddRange(["-level", "3", "-g", "1", "-slicecrc", "1", "-pix_fmt", prof.PixelFormat]);
                break;
            case "png":
                o.AddRange(["-pix_fmt", prof.PixelFormat]);
                break;
        }
        plan.TwoPass = twoPass;
        return $"{enc.Vendor} ({enc.FfmpegName}){(twoPass || nvencMultipass ? ", two-pass" : "")}";
    }

    private static IEnumerable<string> AudioEncoderArgs(ExportProfile prof, int sr)
    {
        var a = new List<string>();
        switch (prof.AudioCodec)
        {
            case AudioCodec.Aac: a.AddRange(["-c:a", "aac", "-b:a", $"{prof.AudioBitrateKbps}k"]); break;
            case AudioCodec.Opus: a.AddRange(["-c:a", "libopus", "-b:a", $"{prof.AudioBitrateKbps}k"]); break;
            case AudioCodec.Mp3: a.AddRange(["-c:a", "libmp3lame", "-b:a", $"{prof.AudioBitrateKbps}k"]); break;
            case AudioCodec.Flac: a.AddRange(["-c:a", "flac"]); break;
            case AudioCodec.Pcm: a.AddRange(["-c:a", prof.Container == ContainerFormat.Mov ? "pcm_s24le" : "pcm_s16le"]); break;
        }
        a.AddRange(["-ar", sr.ToString(CultureInfo.InvariantCulture), "-ac", prof.AudioChannels.ToString(CultureInfo.InvariantCulture)]);
        return a;
    }
}
