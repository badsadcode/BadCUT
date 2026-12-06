namespace BadCut.Gpu;

/// <summary>
/// HLSL for the compositor, compiled at startup by Windows' own shader compiler (d3dcompiler_47.dll).
/// The colour maths deliberately mirrors the exporter's FFmpeg graph so preview and export agree:
///   • contrast / saturation / brightness like FFmpeg's eq filter, on BT.709 limited-range YUV
///     (the exporter runs eq on yuva420p tagged BT.709 TV range);
///   • exposure / temperature / tint as RGB channel multipliers (the exporter's colorchannelmixer);
///   • straight (non-premultiplied) alpha, blended like FFmpeg's overlay filter.
/// Values are 8-bit code values scaled to 0..1, exactly as the filters see them (no gamma/linear-light maths).
/// </summary>
internal static class Shaders
{
    public const string Source = """
        Texture2D Src : register(t0);
        Texture2D Src2 : register(t1);          // a second input (Sharpen: the blurred copy; Glow: blurred highlights)
        Texture3D Lut3 : register(t2);          // LUT effect: the .cube table
        Texture2D Mask : register(t3);          // masks: the clip's mask image (Masks.Raster), in .r
        SamplerState Linear : register(s0);

        cbuffer Layer : register(b0)
        {
            float4 Pos01;   // quad corners in target pixels: TL.xy, TR.xy
            float4 Pos23;   //                                 BL.xy, BR.xy
            float4 Uv01;    // source texture UV at TL, TR
            float4 Uv23;    //                       BL, BR
            float4 Target;  // target width, height; 1/source width, 1/source height
            float4 Grade;   // opacity, contrast, saturation, brightness
            float4 Mix;     // R, G, B multipliers; flags: 1 contrast, 2 channel mixer, 4 saturation, 8 brightness
            float4 Blur;    // direction in UV per tap (x, y), sigma (taps), radius (taps)
            float4 Lift;    // colour wheels (flag 16): per-channel lift, gain and gamma exponent (ColorWheels)
            float4 Gain;
            float4 Expo;
        };

        struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        VsOut VS(uint id : SV_VertexID)
        {
            float2 p  = id == 0 ? Pos01.xy : id == 1 ? Pos01.zw : id == 2 ? Pos23.xy : Pos23.zw;
            float2 uv = id == 0 ? Uv01.xy  : id == 1 ? Uv01.zw  : id == 2 ? Uv23.xy  : Uv23.zw;
            VsOut o;
            o.pos = float4(p.x / Target.x * 2 - 1, 1 - p.y / Target.y * 2, 0, 1);
            o.uv = uv;
            return o;
        }

        // BT.709, limited ("TV") range, as normalised 8-bit code values.
        float3 RgbToYuv(float3 c)
        {
            float ey = dot(c, float3(0.2126, 0.7152, 0.0722));
            return float3((16 + 219 * ey) / 255, (128 + 224 * (c.b - ey) / 1.8556) / 255, (128 + 224 * (c.r - ey) / 1.5748) / 255);
        }

        float3 YuvToRgb(float3 yuv)
        {
            float ey = (yuv.x * 255 - 16) / 219, cb = (yuv.y * 255 - 128) / 224, cr = (yuv.z * 255 - 128) / 224;
            float r = ey + 1.5748 * cr, b = ey + 1.8556 * cb;
            return float3(r, (ey - 0.2126 * r - 0.0722 * b) / 0.7152, b);
        }

        // FFmpeg's eq filter, integer fast path (vf_eq.c process_c, used when gamma == 1), on 8-bit code values:
        //   pel = ((x * C) >> 12) + B,  C = (int)(k * 4096),  B = ((int)(100 b + 100) * 511) / 200 - 128 - C / 32
        // i.e. k·(x − 128) + 127 for b = 0 — NOT the textbook k·(x − 127.5) + 127.5 (that is 1–3 levels brighter).
        float EqPlane(float v, float k, float b)
        {
            float C = floor(k * 4096);
            float B = floor(floor(100 * b + 100) * 511 / 200) - 128 - floor(C / 32);
            return saturate((floor(round(saturate(v) * 255) * C / 4096) + B) / 255);
        }

        float4 Shade(float4 c)
        {
            uint flags = (uint)Mix.w;
            if (flags & (1 | 4 | 8))
            {
                float3 y = RgbToYuv(saturate(c.rgb));
                if (flags & 8) y.x = EqPlane(y.x, 1, Grade.w);                                    // Blur backdrop: eq=brightness first
                if (flags & 1) y.x = EqPlane(y.x, Grade.y, 0);                                    // contrast (luma plane)
                if (flags & 4) { y.y = EqPlane(y.y, Grade.z, 0); y.z = EqPlane(y.z, Grade.z, 0); } // saturation (chroma planes)
                c.rgb = saturate(YuvToRgb(y));
            }
            if (flags & 2) c.rgb = saturate(c.rgb * Mix.rgb);               // exposure / temperature / tint
            if (flags & 16)                                                 // colour wheels = the exporter's lutrgb, 8-bit in and out
            {
                float3 v = floor(saturate(c.rgb) * 255 + 0.5) / 255;
                float3 y = saturate(Gain.rgb * (v + Lift.rgb * (1 - v)));
                c.rgb = floor(255 * pow(y, Expo.rgb) + 0.5) / 255;
            }
            c.a *= Grade.x;                                                 // fades × opacity × track opacity
            return c;
        }

        float4 PS(VsOut i) : SV_Target { return Shade(Src.Sample(Linear, i.uv)); }

        // 4×4 box average from 4 bilinear taps: the Blur backdrop's quarter-size downscale (FFmpeg: flags=area).
        float4 PSDown(VsOut i) : SV_Target
        {
            float2 t = Target.zw;
            return (Src.Sample(Linear, i.uv + float2(-t.x, -t.y)) + Src.Sample(Linear, i.uv + float2(t.x, -t.y))
                  + Src.Sample(Linear, i.uv + float2(-t.x,  t.y)) + Src.Sample(Linear, i.uv + float2(t.x,  t.y))) / 4;
        }

        // Sharpen = FFmpeg's blend=grainextract → colorlevels → blend=grainmerge, in 8-bit like the exporter:
        //   E = clip(A − B + 128), E' = omin + (E − imin)·(omax − omin)/(imax − imin) (truncated), out = clip(A + E' − 128).
        // So out ≈ A + amount·(A − blur(A)), an unsharp mask. Blur = (imin, imax, omin, omax) in 0..255.
        float4 PSSharpen(VsOut i) : SV_Target
        {
            float4 a = round(Src.Sample(Linear, i.uv) * 255), b = round(Src2.Sample(Linear, i.uv) * 255);
            float4 e = clamp(a - b + 128, 0, 255);
            float3 l = clamp(floor(Blur.z + (e.rgb - Blur.x) * (Blur.w - Blur.z) / (Blur.y - Blur.x)), 0, 255);
            return clamp(a + float4(l, e.a) - 128, 0, 255) / 255;
        }

        // Vignette = FFmpeg's blend=multiply with all_opacity = amount against BadCUT's mask image (Effects.VignetteMask):
        //   M = mask (8-bit), mul = A·M/255 (truncated), out = A + (mul − A)·amount (truncated). Blur = (size, softness).
        float4 PSVignette(VsOut i) : SV_Target
        {
            float4 a = round(Src.Sample(Linear, i.uv) * 255);
            float2 p = i.uv * 2 - 1;
            float x = saturate((length(p) - Blur.x) / max(1e-6, Blur.y));
            float m = round((1 - x * x * (3 - 2 * x)) * 255);
            float3 mul = floor(a.rgb * m / 255);
            return float4(floor(a.rgb + (mul - a.rgb) * Grade.y), a.a) / 255;
        }

        // LUT = FFmpeg's lut3d (trilinear) then mix with the original by strength, in 8-bit:
        //   L = round(lut(A)·255), out = (A·(1 − s) + L·s) truncated. Blur = (domain min RGB, size), Mix.xyz = domain max.
        float4 PSLut(VsOut i) : SV_Target
        {
            float4 a = round(Src.Sample(Linear, i.uv) * 255);
            float n = Blur.w;
            float3 t = saturate((a.rgb / 255 - Blur.xyz) / (Mix.xyz - Blur.xyz));
            float3 l = clamp(round(Lut3.Sample(Linear, (t * (n - 1) + 0.5) / n).rgb * 255), 0, 255);
            return float4(floor(a.rgb * (1 - Grade.y) + l * Grade.y), a.a) / 255;
        }

        // Glow, step 1 = FFmpeg's lutrgb: what's above the threshold T (Grade.y, 0..255), stretched to full range.
        float4 PSHighlight(VsOut i) : SV_Target
        {
            float4 a = round(Src.Sample(Linear, i.uv) * 255);
            float t = Grade.y;
            float3 h = t >= 255 ? 0 : clamp(round((a.rgb - t) * 255 / (255 - t)), 0, 255);
            return float4(h, a.a) / 255;
        }

        // Glow, step 3 = FFmpeg's blend=addition with all_opacity (Grade.y): out = A + (min(A + B, 255) − A)·o, truncated.
        float4 PSGlowAdd(VsOut i) : SV_Target
        {
            float4 a = round(Src.Sample(Linear, i.uv) * 255), b = round(Src2.Sample(Linear, i.uv) * 255);
            float3 add = min(a.rgb + b.rgb, 255);
            return float4(floor(a.rgb + (add - a.rgb) * Grade.y), a.a) / 255;
        }

        // Mask the picture = the exporter's alphaextract → blend=multiply → alphamerge, in 8-bit: a' = a·m / 255 (truncated).
        float4 PSMaskAlpha(VsOut i) : SV_Target
        {
            float4 a = round(Src.Sample(Linear, i.uv) * 255);
            float m = round(Mask.Sample(Linear, i.uv).r * 255);
            return float4(a.rgb, floor(a.a * m / 255)) / 255;
        }

        // Mask the effects = the exporter's maskedmerge: the original (Src) where the mask is 0, the effected
        // picture (Src2) where it is 255, blended in between.
        float4 PSMaskMerge(VsOut i) : SV_Target
        {
            float4 o = round(Src.Sample(Linear, i.uv) * 255), e = round(Src2.Sample(Linear, i.uv) * 255);
            float m = round(Mask.Sample(Linear, i.uv).r * 255);
            return round(o + (e - o) * m / 255) / 255;
        }

        // One direction of a separable Gaussian (FFmpeg: gblur). Run twice: horizontal, then vertical.
        float4 PSBlur(VsOut i) : SV_Target
        {
            float sigma = Blur.z;
            int radius = (int)Blur.w;
            float4 sum = 0;
            float weights = 0;
            for (int k = -radius; k <= radius; k++)
            {
                float w = exp(-(k * k) / (2 * sigma * sigma));
                sum += Src.Sample(Linear, i.uv + Blur.xy * k) * w;
                weights += w;
            }
            return sum / weights;
        }
        """;
}
