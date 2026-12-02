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
