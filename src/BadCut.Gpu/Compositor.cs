using System.Numerics;
using System.Runtime.InteropServices;
using BadCut.Core.Model;
using BadCut.Decode;
using BadCut.Timeline;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BadCut.Gpu;

/// <summary>A composited frame read back to memory (BGRA, opaque) plus anything that could not be drawn on the GPU yet.</summary>
public sealed record CompositeFrame(int Width, int Height, byte[] Bgra, IReadOnlyList<string> NotOnGpu);

/// <summary>
/// Milestone 2, step 3: the D3D11 compositor. For time t it asks <see cref="TimelineEvaluator"/> what is on screen,
/// uploads each layer's decoded frame, and draws the layers bottom to top: Fit/Fill/Blur, position, scale, rotation,
/// colour grading, fades/opacity, with the exporter's maths (see <see cref="Placement"/> and <see cref="Shaders"/>).
///
/// Titles come in as images (drawn once by the exporter's drawtext, see BadCut.Export.TitleImageCache) through
/// <c>titleAt</c>; without it, or if a title can't be drawn, it is reported in <see cref="CompositeFrame.NotOnGpu"/> so
/// the caller can fall back. Not thread-safe: one compositor per GPU device context.
/// </summary>
public sealed class Compositor : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps, _psDown, _psBlur, _psSharpen, _psVignette, _psLut, _psHighlight, _psGlowAdd, _psMaskAlpha, _psMaskMerge;
    private readonly ID3D11Buffer _constants;
    private readonly ID3D11SamplerState _linear;
    private readonly ID3D11BlendState _alphaBlend, _noBlend;
    private RenderTexture? _target, _quarterA, _quarterB;
    private ID3D11Texture2D? _staging;

    private ID3D11Device Device => _gpu.Device;
    private ID3D11DeviceContext Ctx => _gpu.Context;

    public Compositor(GpuDevice gpu)
    {
        _gpu = gpu;
        _vs = Device.CreateVertexShader(Compile("VS", "vs_5_0"));
        _ps = Device.CreatePixelShader(Compile("PS", "ps_5_0"));
        _psDown = Device.CreatePixelShader(Compile("PSDown", "ps_5_0"));
        _psBlur = Device.CreatePixelShader(Compile("PSBlur", "ps_5_0"));
        _psSharpen = Device.CreatePixelShader(Compile("PSSharpen", "ps_5_0"));
        _psVignette = Device.CreatePixelShader(Compile("PSVignette", "ps_5_0"));
        _psLut = Device.CreatePixelShader(Compile("PSLut", "ps_5_0"));
        _psHighlight = Device.CreatePixelShader(Compile("PSHighlight", "ps_5_0"));
        _psGlowAdd = Device.CreatePixelShader(Compile("PSGlowAdd", "ps_5_0"));
        _psMaskAlpha = Device.CreatePixelShader(Compile("PSMaskAlpha", "ps_5_0"));
        _psMaskMerge = Device.CreatePixelShader(Compile("PSMaskMerge", "ps_5_0"));
        _constants = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<LayerConstants>(), BindFlags.ConstantBuffer));
        _linear = Device.CreateSamplerState(SamplerDescription.LinearClamp);
        // Straight alpha like FFmpeg's overlay: rgb = src·a + dst·(1 − a). The target stays opaque.
        var blend = new BlendDescription();
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.SourceAlpha, DestinationBlend = Blend.InverseSourceAlpha, BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.Zero, DestinationBlendAlpha = Blend.One, BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _alphaBlend = Device.CreateBlendState(blend);
        _noBlend = Device.CreateBlendState(BlendDescription.Opaque);
    }

    private static ReadOnlySpan<byte> Compile(string entry, string profile) =>
        Compiler.Compile(Shaders.Source, entry, "BadCUT compositor", profile).Span;

    /// <summary>Composites the frame at <paramref name="time"/> at <paramref name="width"/>×<paramref name="height"/>.</summary>
    /// <param name="frameAt">Decoded frame of a media file at a source time (the frame server in the app, a decoder in tests).</param>
    /// <param name="titleAt">A title as straight-alpha BGRA at the frame size (null = can't draw titles).</param>
    public CompositeFrame Render(Project p, Sequence seq, long time, int width, int height, Func<MediaAsset, long, DecodedFrame?> frameAt,
        Func<TitleSettings, int, int, int, byte[]?>? titleAt = null)
    {
        var target = _target = RenderTexture.Ensure(Device, _target, width, height);
        var notOnGpu = new List<string>();
        var bg = ParseColor(p.Settings.BackgroundColor);
        Ctx.ClearRenderTargetView(target.Rtv, new Color4(bg.X, bg.Y, bg.Z, 1));
        double posScale = width / (double)p.Settings.Width;

        foreach (var layer in TimelineEvaluator.EvaluateVideo(p, seq, time))
        {
            var c = layer.Clip;
            SourceTexture? titleTexture = null;
            if (c.Kind == ClipKind.Title)
            {
                var image = titleAt?.Invoke(c.Title ?? new TitleSettings(), width, height, TitleAnimations.VisibleAt(c, time));
                if (image == null) { notOnGpu.Add($"title '{c.Name}'"); continue; }
                titleTexture = TitleTexture(image, width, height);
            }
            using var owned = titleTexture == null ? (c.Kind == ClipKind.SolidColor ? SolidTexture(c.SolidColor) : MediaTexture(layer, frameAt)) : null;
            var source = titleTexture ?? owned;
            if (source == null) continue;                                     // missing media / no frame: the exporter skips it too

            var fit = c.Kind == ClipKind.Media ? c.EffectiveFit(p.Settings) : FrameFit.Fit;
            // Pan/Crop: the cropped part is the picture (its size drives Fit/Fill; only it is sampled).
            var crop = c.Kind == ClipKind.Media && layer.Media != null ? Cropping.Effective(c, layer.Media, time - c.Start) : CropRect.None;
            (int W, int H)? picture = crop.IsNone ? null : Cropping.PictureSize(c, layer.Media!);
            var fitted = Placement.Fitted(layer.Media, c.Kind, fit, width, height, picture);
            if (fit == FrameFit.Blur && (fitted.W < width - 2 || fitted.H < height - 2))
                DrawBlurBackdrop(source, layer, width, height, crop, picture);

            bool scaleAnimated = c.Params.TryGetValue(ParamIds.Scale, out var sc) && sc.IsAnimated;
            // Camera shake moves the picture (1080-line pixels → project pixels), like the exporter's overlay expression.
            double shakeX = 0, shakeY = 0;
            if (c.Kind == ClipKind.Media)
                foreach (var sh in Effects.Active(c).Where(e => e.Type == Effects.Shake))
                {
                    var (dx, dy) = Effects.ShakeOffset(c, sh, time);
                    shakeX += dx * p.Settings.Height / 1080.0; shakeY += dy * p.Settings.Height / 1080.0;
                }
            var (stretchX, stretchY) = Placement.Stretch(c);
            var quad = Placement.Corners(width, height, Placement.Stretched(fitted, stretchX, stretchY), layer.Scale, scaleAnimated, layer.Rotation, layer.X + shakeX, layer.Y + shakeY, posScale);
            var uv = crop.IsNone ? FullUv(source.Rotation)
                : UvCorners(new Vector2((float)crop.Left, (float)crop.Top), new Vector2((float)(1 - crop.Right), (float)(1 - crop.Bottom)), source.Rotation);
            ITextureSource drawFrom = source;
            var fx = c.Kind == ClipKind.Media ? Effects.PixelEffects(c).ToList() : [];
            bool masked = Masks.Any(c) && (c.MaskTarget == MaskTarget.Picture || fx.Count > 0);
            if (fx.Count > 0 || masked)
            {
                // Effects and masks work on the picture at its fitted size (as the exporter, right after its fit scale).
                int fw = (int)Math.Max(2, fitted.W), fh = (int)Math.Max(2, fitted.H);
                var full = new Quad(new(0, 0), new(fw, 0), new(0, fh), new(fw, fh));
                var identity = UvCorners(Vector2.Zero, Vector2.One, 0);
                if (masked && c.MaskTarget == MaskTarget.Effects)
                {
                    // Effects only inside the masks: original and effected pictures, blended by the mask.
                    var orig = _fxO = RenderTexture.Ensure(Device, _fxO, fw, fh);
                    Draw(orig, _ps, _noBlend, source, full, uv, Pass(Vector2.Zero));
                    var effected = RunEffects(c, fx, source, uv, fw, fh, time, height);
                    var merged = _fxM = RenderTexture.Ensure(Device, _fxM, fw, fh);
                    Draw(merged, _psMaskMerge, _noBlend, orig, full, identity, Pass(Vector2.Zero), effected, mask: MaskTexture(c, time, fw, fh, height));
                    drawFrom = merged;
                }
                else
                {
                    var pic = RunEffects(c, fx, source, uv, fw, fh, time, height);       // with no effects: just the fitted picture
                    drawFrom = pic;
                    if (masked)
                    {
                        var cut = _fxM = RenderTexture.Ensure(Device, _fxM, fw, fh);
                        Draw(cut, _psMaskAlpha, _noBlend, pic, full, identity, Pass(Vector2.Zero), mask: MaskTexture(c, time, fw, fh, height));
                        drawFrom = cut;
                    }
                }
                uv = identity;
            }
            Draw(target, _ps, _alphaBlend, drawFrom, quad, uv, Grade(layer, brightness: 0));
        }
        return new CompositeFrame(width, height, ReadBack(target), notOnGpu);
    }

    // ------------------------------------------------------------------ layers

    /// <summary>
    /// The Blur backdrop (exporter: scale to cover, crop, quarter-size area downscale, gblur, upscale, eq=brightness=-0.08),
    /// drawn full-frame under the clip. Ignores position/scale/rotation; keeps grading, fades and opacity.
    /// </summary>
    private RenderTexture? _fxA, _fxB, _fxC, _fxO, _fxM;
    private readonly Dictionary<string, SourceTexture> _masks = [];
    private readonly Queue<string> _maskOrder = new();

    /// <summary>The clip's mask image at this time and size (Masks.Raster, the exporter's PNG), cached by its state.</summary>
    private SourceTexture MaskTexture(Clip c, long time, int w, int h, int frameH)
    {
        string key = $"{c.Id:N}|{w}x{h}|{frameH}|{Masks.StateKey(c, time)}";
        if (_masks.TryGetValue(key, out var have)) return have;
        var gray = Masks.Raster(c, time, w, h, frameH);
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < gray.Length; i++) { byte v = gray[i]; bgra[i * 4] = v; bgra[i * 4 + 1] = v; bgra[i * 4 + 2] = v; bgra[i * 4 + 3] = 255; }
        var tex = SourceTexture.Upload(Device, bgra, w, h, 0);
        _masks[key] = tex;
        _maskOrder.Enqueue(key);
        while (_maskOrder.Count > 24 && _maskOrder.TryDequeue(out var old))
            if (_masks.Remove(old, out var gone)) gone.Dispose();
        return tex;
    }
    private readonly Dictionary<string, (CubeLut Lut, ID3D11Texture3D Texture, ID3D11ShaderResourceView Srv)> _luts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The .cube LUT as a 3D texture (half floats: filterable everywhere), made once per file version.</summary>
    private unsafe (CubeLut Lut, ID3D11Texture3D Texture, ID3D11ShaderResourceView Srv)? LutTexture(string path)
    {
        CubeLut lut;
        try { lut = CubeLut.Load(path); } catch { return null; }
        if (_luts.TryGetValue(path, out var have) && have.Lut == lut) return have;
        if (have.Texture != null) { have.Srv.Dispose(); have.Texture.Dispose(); }
        int n = lut.Size;
        var halves = new Half[n * n * n * 4];
        for (int i = 0; i < n * n * n; i++)
        {
            halves[i * 4] = (Half)lut.Data[i * 3]; halves[i * 4 + 1] = (Half)lut.Data[i * 3 + 1]; halves[i * 4 + 2] = (Half)lut.Data[i * 3 + 2]; halves[i * 4 + 3] = (Half)1f;
        }
        fixed (Half* ptr = halves)
        {
            var tex = Device.CreateTexture3D(new Texture3DDescription
            {
                Width = (uint)n, Height = (uint)n, Depth = (uint)n, MipLevels = 1, Format = Format.R16G16B16A16_Float,
                Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
            }, [new SubresourceData(ptr, (uint)(n * 8), (uint)(n * n * 8))]);
            var entry = (lut, tex, Device.CreateShaderResourceView(tex));
            _luts[path] = entry;
            return entry;
        }
    }

    /// <summary>
    /// The clip's effects, in order, on its picture at the fitted size <paramref name="w"/>×<paramref name="h"/>:
    /// copy the (cropped, upright) source there, then ping-pong between two textures, one pass per step.
    /// <paramref name="frameH"/> is the output height: effect sizes are in pixels of a 1080-line frame.
    /// </summary>
    private RenderTexture RunEffects(Clip clip, List<EffectInstance> effects, SourceTexture source, Quad uv, int w, int h, long time, int frameH)
    {
        var a = _fxA = RenderTexture.Ensure(Device, _fxA, w, h);
        var b = _fxB = RenderTexture.Ensure(Device, _fxB, w, h);
        var full = new Quad(new(0, 0), new(w, 0), new(0, h), new(w, h));
        var identity = UvCorners(Vector2.Zero, Vector2.One, 0);
        Draw(a, _ps, _noBlend, source, full, uv, Pass(Vector2.Zero));
        var (cur, other) = (a, b);
        double px = frameH / 1080.0;
        foreach (var fx in effects)
        {
            switch (fx.Type)
            {
                case Effects.Blur:
                {
                    float sigma = (float)(Effects.Value(clip, fx, "amount", time) * px);
                    if (sigma < 0.05f) break;
                    Draw(other, _psBlur, _noBlend, cur, full, identity, Pass(Vector2.Zero, new Vector2(1f / w, 0), sigma));
                    Draw(cur, _psBlur, _noBlend, other, full, identity, Pass(Vector2.Zero, new Vector2(0, 1f / h), sigma));
                    break;
                }
                case Effects.Sharpen:
                {
                    double amount = Effects.Value(clip, fx, "amount", time);
                    float sigma = (float)Math.Max(0.01, Effects.Value(clip, fx, "radius", time) * px);
                    var blurred = _fxC = RenderTexture.Ensure(Device, _fxC, w, h);
                    Draw(other, _psBlur, _noBlend, cur, full, identity, Pass(Vector2.Zero, new Vector2(1f / w, 0), sigma));
                    Draw(blurred, _psBlur, _noBlend, other, full, identity, Pass(Vector2.Zero, new Vector2(0, 1f / h), sigma));
                    var (imin, imax, omin, omax) = Effects.SharpenLevels(amount);
                    var k = Pass(Vector2.Zero);
                    k.Blur = new Vector4(imin, imax, omin, omax);
                    Draw(other, _psSharpen, _noBlend, cur, full, identity, k, blurred);
                    (cur, other) = (other, cur);
                    break;
                }
                case Effects.Lut:
                {
                    if (LutTexture(fx.File!) is not { } lt) break;
                    var k = Pass(Vector2.Zero);
                    k.Grade = new Vector4(1, (float)Math.Clamp(Effects.Value(clip, fx, "strength", time), 0, 1), 1, 0);
                    k.Blur = new Vector4(lt.Lut.DomainMin[0], lt.Lut.DomainMin[1], lt.Lut.DomainMin[2], lt.Lut.Size);
                    k.Mix = new Vector4(lt.Lut.DomainMax[0], lt.Lut.DomainMax[1], lt.Lut.DomainMax[2], 0);
                    Draw(other, _psLut, _noBlend, cur, full, identity, k, lut: lt.Srv);
                    (cur, other) = (other, cur);
                    break;
                }
                case Effects.Glow:
                {
                    // highlights (cur → C), blur them (C → other → C), add onto the picture (cur + C → other).
                    var high = _fxC = RenderTexture.Ensure(Device, _fxC, w, h);
                    var k = Pass(Vector2.Zero);
                    k.Grade = new Vector4(1, (float)Math.Round(Effects.StaticValue(clip, fx, "threshold") * 255), 1, 0);
                    Draw(high, _psHighlight, _noBlend, cur, full, identity, k);
                    float sigma = (float)Math.Max(0.01, Effects.Value(clip, fx, "radius", time) * px);
                    Draw(other, _psBlur, _noBlend, high, full, identity, Pass(Vector2.Zero, new Vector2(1f / w, 0), sigma));
                    Draw(high, _psBlur, _noBlend, other, full, identity, Pass(Vector2.Zero, new Vector2(0, 1f / h), sigma));
                    var add = Pass(Vector2.Zero);
                    add.Grade = new Vector4(1, (float)Math.Clamp(Effects.Value(clip, fx, "amount", time), 0, 1), 1, 0);
                    Draw(other, _psGlowAdd, _noBlend, cur, full, identity, add, high);
                    (cur, other) = (other, cur);
                    break;
                }
                case Effects.Vignette:
                {
                    var k = Pass(Vector2.Zero);
                    k.Grade = new Vector4(1, (float)Math.Clamp(Effects.Value(clip, fx, "amount", time), 0, 1), 1, 0);
                    k.Blur = new Vector4((float)Effects.StaticValue(clip, fx, "size"), (float)Effects.StaticValue(clip, fx, "softness"), 0, 0);
                    Draw(other, _psVignette, _noBlend, cur, full, identity, k);
                    (cur, other) = (other, cur);
                    break;
                }
            }
        }
        return cur;
    }

    private void DrawBlurBackdrop(SourceTexture source, VideoLayer layer, int width, int height, CropRect crop, (int W, int H)? picture)
    {
        int qw = EvenRound(width / 4.0), qh = EvenRound(height / 4.0);
        var a = _quarterA = RenderTexture.Ensure(Device, _quarterA, qw, qh);
        var b = _quarterB = RenderTexture.Ensure(Device, _quarterB, qw, qh);

        // Cover-crop in display space (within the Pan/Crop part, if any), then down to quarter size.
        double mw = picture?.W ?? layer.Media!.Width, mh = picture?.H ?? layer.Media!.Height;
        double s = Math.Max(width / mw, height / mh);
        double cu = width / s / mw, cv = height / s / mh, u0 = (1 - cu) / 2, v0 = (1 - cv) / 2;
        var cmin = new Vector2((float)(crop.Left + u0 * crop.Width), (float)(crop.Top + v0 * crop.Height));
        var cmax = new Vector2((float)(crop.Left + (u0 + cu) * crop.Width), (float)(crop.Top + (v0 + cv) * crop.Height));
        var coverUv = UvCorners(cmin, cmax, source.Rotation);
        var fullQ = new Quad(new(0, 0), new(qw, 0), new(0, qh), new(qw, qh));
        var texel = new Vector2(1f / source.Width, 1f / source.Height);
        Draw(a, _psDown, _noBlend, source, fullQ, coverUv, Pass(texel));

        // Separable Gaussian at quarter size: horizontal into B, vertical back into A.
        float sigma = (float)Math.Max(2, Math.Min(qw, qh) / 22.0);
        var identity = UvCorners(Vector2.Zero, Vector2.One, 0);
        Draw(b, _psBlur, _noBlend, a, fullQ, identity, Pass(Vector2.Zero, new Vector2(1f / qw, 0), sigma));
        Draw(a, _psBlur, _noBlend, b, fullQ, identity, Pass(Vector2.Zero, new Vector2(0, 1f / qh), sigma));

        // Up to full frame, darkened, graded and faded like the clip.
        var full = new Quad(new(0, 0), new(width, 0), new(0, height), new(width, height));
        Draw(_target!, _ps, _alphaBlend, a, full, identity, Grade(layer, brightness: -0.08f));
    }

    private SourceTexture? MediaTexture(VideoLayer layer, Func<MediaAsset, long, DecodedFrame?> frameAt)
    {
        var media = layer.Media;
        if (media == null || media.IsMissing || !media.HasVideo) return null;
        var frame = frameAt(media, layer.SourceTime);
        return frame == null ? null : SourceTexture.Upload(Device, frame.Bgra, frame.Width, frame.Height, media.Rotation);
    }

    private SourceTexture SolidTexture(string? hex)
    {
        var c = ParseColor(hex ?? "#000000");
        byte[] px = [(byte)(c.Z * 255), (byte)(c.Y * 255), (byte)(c.X * 255), 255];
        return SourceTexture.Upload(Device, px, 1, 1, 0);
    }

    private static LayerConstants Grade(VideoLayer l, float brightness)
    {
        // Same switches as the exporter: eq only when contrast/saturation (or the blur's brightness) differ,
        // the channel mixer only when exposure/temperature/tint differ.
        // FFmpeg's eq only touches a plane whose setting differs from neutral.
        bool contrast = Math.Abs(l.Contrast - 1) > 1e-6, saturation = Math.Abs(l.Saturation - 1) > 1e-6;
        bool mix = Math.Abs(l.Exposure) > 1e-6 || Math.Abs(l.Temperature) > 1e-6 || Math.Abs(l.Tint) > 1e-6;
        double k = Math.Pow(2, l.Exposure);
        var wheels = ColorWheels.Of(l.Clip);
        static Vector4 V(double[] v) => new((float)v[0], (float)v[1], (float)v[2], 0);
        return new LayerConstants
        {
            Grade = new Vector4((float)l.Opacity, (float)l.Contrast, (float)l.Saturation, brightness),
            Mix = new Vector4((float)(k * (1 + l.Temperature / 400)), (float)(k * (1 - l.Tint / 400)), (float)(k * (1 - l.Temperature / 400)),
                (contrast ? 1 : 0) | (mix ? 2 : 0) | (saturation ? 4 : 0) | (brightness != 0 ? 8 : 0) | (wheels.IsNeutral ? 0 : 16)),
            Lift = V(wheels.Lift), Gain = V(wheels.Gain), Expo = V(wheels.Exponent),
        };
    }

    private static LayerConstants Pass(Vector2 texel, Vector2 blurStep = default, float sigma = 0) => new()
    {
        Grade = new Vector4(1, 1, 1, 0),
        Target = new Vector4(0, 0, texel.X, texel.Y),
        Blur = new Vector4(blurStep.X, blurStep.Y, sigma, MathF.Ceiling(sigma * 3)),
    };

    // ------------------------------------------------------------------ drawing

    private void Draw(RenderTexture into, ID3D11PixelShader shader, ID3D11BlendState blend, ITextureSource from, Quad quad, Quad uv, LayerConstants k,
        ITextureSource? second = null, ID3D11ShaderResourceView? lut = null, ITextureSource? mask = null)
    {
        k.Pos01 = new Vector4(quad.TopLeft, quad.TopRight.X, quad.TopRight.Y);
        k.Pos23 = new Vector4(quad.BottomLeft, quad.BottomRight.X, quad.BottomRight.Y);
        k.Uv01 = new Vector4(uv.TopLeft, uv.TopRight.X, uv.TopRight.Y);
        k.Uv23 = new Vector4(uv.BottomLeft, uv.BottomRight.X, uv.BottomRight.Y);
        k.Target = new Vector4(into.Width, into.Height, k.Target.Z, k.Target.W);
        Ctx.UpdateSubresource(in k, _constants);

        Ctx.OMSetRenderTargets(into.Rtv);
        Ctx.OMSetBlendState(blend);
        Ctx.RSSetViewport(new Viewport(into.Width, into.Height));
        Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        Ctx.VSSetShader(_vs);
        Ctx.VSSetConstantBuffer(0, _constants);
        Ctx.PSSetShader(shader);
        Ctx.PSSetConstantBuffer(0, _constants);
        Ctx.PSSetSampler(0, _linear);
        Ctx.PSSetShaderResource(0, from.Srv);
        if (second != null) Ctx.PSSetShaderResource(1, second.Srv);
        if (lut != null) Ctx.PSSetShaderResource(2, lut);
        if (mask != null) Ctx.PSSetShaderResource(3, mask.Srv);
        Ctx.Draw(4, 0);
        if (mask != null) Ctx.PSSetShaderResource(3, null!);
        if (lut != null) Ctx.PSSetShaderResource(2, null!);
        Ctx.PSSetShaderResource(0, null!);                                     // unbind: it may be a render target next
        if (second != null) Ctx.PSSetShaderResource(1, null!);
        Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    private static Quad FullUv(int rotation) => UvCorners(Vector2.Zero, Vector2.One, rotation);

    /// <summary>Source UVs for the corners of a display-space rectangle, honouring rotation metadata.</summary>
    private static Quad UvCorners(Vector2 min, Vector2 max, int rotation) => new(
        Placement.DisplayToSourceUv(new(min.X, min.Y), rotation), Placement.DisplayToSourceUv(new(max.X, min.Y), rotation),
        Placement.DisplayToSourceUv(new(min.X, max.Y), rotation), Placement.DisplayToSourceUv(new(max.X, max.Y), rotation));

    private byte[] ReadBack(RenderTexture target)
    {
        var desc = target.Texture.Description with { Usage = ResourceUsage.Staging, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read };
        if (_staging == null || _staging.Description.Width != desc.Width || _staging.Description.Height != desc.Height)
        {
            _staging?.Dispose();
            _staging = Device.CreateTexture2D(desc);
        }
        Ctx.CopyResource(_staging, target.Texture);
        var map = Ctx.Map(_staging, 0, MapMode.Read);
        try
        {
            int row = target.Width * 4;
            var bgra = new byte[row * target.Height];
            for (int y = 0; y < target.Height; y++)
                Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, bgra, y * row, row);
            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;            // the frame is opaque
            return bgra;
        }
        finally { Ctx.Unmap(_staging, 0); }
    }

    private static Vector3 ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length < 6) return Vector3.Zero;
        int v = Convert.ToInt32(hex[..6], 16);
        return new Vector3(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f);
    }

    /// <summary>Same rounding as the exporter's Even().</summary>
    // Title images stay on the GPU while they're in use: a title is one unchanging image, so uploading 8 MB of it on every
    // frame of playback would be wasted bus time. Keyed by the image array itself (the title cache hands out the same one).
    private readonly Dictionary<byte[], (SourceTexture Texture, long LastUsed)> _titleTextures = new(ReferenceEqualityComparer.Instance);
    private long _renderCount;
    private const int MaxResidentTitles = 8;

    private SourceTexture TitleTexture(byte[] image, int width, int height)
    {
        long now = ++_renderCount;
        if (_titleTextures.TryGetValue(image, out var hit) && hit.Texture.Width == width && hit.Texture.Height == height)
        {
            _titleTextures[image] = (hit.Texture, now);
            return hit.Texture;
        }
        if (_titleTextures.Remove(image, out var stale)) stale.Texture.Dispose();
        while (_titleTextures.Count >= MaxResidentTitles)
        {
            var oldest = _titleTextures.MinBy(kv => kv.Value.LastUsed);
            oldest.Value.Texture.Dispose();
            _titleTextures.Remove(oldest.Key);
        }
        var tex = SourceTexture.Upload(Device, image, width, height, 0);
        _titleTextures[image] = (tex, now);
        return tex;
    }

    private static int EvenRound(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);

    public void Dispose()
    {
        foreach (var t in _titleTextures.Values) t.Texture.Dispose();
        _titleTextures.Clear();
        _fxA?.Dispose(); _fxB?.Dispose();
        _target?.Dispose(); _quarterA?.Dispose(); _quarterB?.Dispose(); _staging?.Dispose();
        _vs.Dispose(); _ps.Dispose(); _psDown.Dispose(); _psBlur.Dispose(); _psSharpen.Dispose(); _psVignette.Dispose();
        _psLut.Dispose(); _psHighlight.Dispose(); _psGlowAdd.Dispose(); _psMaskAlpha.Dispose(); _psMaskMerge.Dispose();
        foreach (var m in _masks.Values) m.Dispose();
        _masks.Clear();
        foreach (var l in _luts.Values) { l.Srv.Dispose(); l.Texture.Dispose(); }
        _luts.Clear();
        _fxC?.Dispose(); _fxO?.Dispose(); _fxM?.Dispose();
        _constants.Dispose(); _linear.Dispose(); _alphaBlend.Dispose(); _noBlend.Dispose();
    }

    // ------------------------------------------------------------------ GPU resources

    [StructLayout(LayoutKind.Sequential)]
    private struct LayerConstants
    {
        public Vector4 Pos01, Pos23, Uv01, Uv23, Target, Grade, Mix, Blur, Lift, Gain, Expo;
    }

    private interface ITextureSource { ID3D11ShaderResourceView Srv { get; } }

    /// <summary>A decoded frame (or solid colour) uploaded for one render.</summary>
    private sealed class SourceTexture : ITextureSource, IDisposable
    {
        public required ID3D11Texture2D Texture { get; init; }
        public required ID3D11ShaderResourceView Srv { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int Rotation { get; init; }

        public static unsafe SourceTexture Upload(ID3D11Device device, byte[] bgra, int w, int h, int rotation)
        {
            var desc = new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
            };
            fixed (byte* p = bgra)
            {
                var tex = device.CreateTexture2D(desc, new SubresourceData(p, (uint)(w * 4)));
                return new SourceTexture { Texture = tex, Srv = device.CreateShaderResourceView(tex), Width = w, Height = h, Rotation = rotation };
            }
        }

        public void Dispose() { Srv.Dispose(); Texture.Dispose(); }
    }

    /// <summary>A texture we render into and can also sample (target frame, blur scratch).</summary>
    private sealed class RenderTexture : ITextureSource, IDisposable
    {
        public required ID3D11Texture2D Texture { get; init; }
        public required ID3D11RenderTargetView Rtv { get; init; }
        public required ID3D11ShaderResourceView Srv { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }

        public static RenderTexture Ensure(ID3D11Device device, RenderTexture? existing, int w, int h)
        {
            if (existing != null && existing.Width == w && existing.Height == h) return existing;
            existing?.Dispose();
            var tex = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
            return new RenderTexture { Texture = tex, Rtv = device.CreateRenderTargetView(tex), Srv = device.CreateShaderResourceView(tex), Width = w, Height = h };
        }

        public void Dispose() { Srv.Dispose(); Rtv.Dispose(); Texture.Dispose(); }
    }
}
