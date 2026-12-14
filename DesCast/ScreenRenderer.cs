using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DesCast;

public sealed class ScreenRenderer : IDisposable
{
    private const int MaxTextureDim = 8192;

    private readonly GameView game;

    private ID3D11VertexShader? vs;
    private ID3D11PixelShader? ps;
    private ID3D11Buffer? cb;
    private ID3D11SamplerState? sampler;
    private ID3D11BlendState? blend;
    private ID3D11RasterizerState? raster;
    private ID3D11DepthStencilState? noDepth;

    private int[] order = Array.Empty<int>();
    private float[] orderKeys = Array.Empty<float>();

    private ID3D11Texture2D? target;
    private ID3D11RenderTargetView? targetRtv;
    private ID3D11ShaderResourceView? targetSrv;
    private int targetW, targetH;
    private readonly ID3D11RenderTargetView[] savedRtvs = new ID3D11RenderTargetView[1];

    public bool Initialised { get; private set; }

    private System.Threading.Tasks.Task<(ReadOnlyMemory<byte> Vs, ReadOnlyMemory<byte> Ps)>? compileTask;

    public string? Error { get; private set; }

    public nint OutputHandle => targetSrv?.NativePointer ?? 0;

    public ScreenRenderer(GameView game) => this.game = game;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public Matrix4x4 ViewProj;
        public Matrix4x4 InvViewProj;
        public Vector4 CamPos;
        public Vector4 Center;
        public Vector4 AxisX;
        public Vector4 AxisY;
        public Vector4 Flags;
        public Vector4 Flags2;
        public Vector4 Grade;
        public Vector4 Tint;
        public Vector4 Uv;
        public Vector4 Edge;
        public Vector4 Change;
        public Vector4 Osd;
        public Vector4 LoadBar;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParamsBlock
    {
        public Params Head;
        public UiRectArray Rects;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16 * UiRects.Max)]
    private struct UiRectArray { }

    private const string Hlsl = @"
cbuffer Params : register(b0)
{
    row_major float4x4 ViewProj;
    row_major float4x4 InvViewProj;
    float4 CamPos;
    float4 Center;
    float4 AxisX;
    float4 AxisY;
    float4 Flags;
    float4 Flags2;
    float4 Grade;
    float4 Tint;
    float4 Uv;
    float4 Edge;
    float4 Change;
    float4 Osd;
    float4 LoadBar;
    float4 UiRects[64];
};

static const uint2 OsGlyphs[16] = {
    uint2(14u | (17u<<5) | (19u<<10) | (21u<<15) | (25u<<20) | (17u<<25), 14u), // 0
    uint2( 4u | (12u<<5) | ( 4u<<10) | ( 4u<<15) | ( 4u<<20) | ( 4u<<25), 14u), // 1
    uint2(14u | (17u<<5) | ( 1u<<10) | ( 6u<<15) | ( 8u<<20) | (16u<<25), 31u), // 2
    uint2(30u | ( 1u<<5) | ( 1u<<10) | (14u<<15) | ( 1u<<20) | ( 1u<<25), 30u), // 3
    uint2(17u | (17u<<5) | (17u<<10) | (31u<<15) | ( 1u<<20) | ( 1u<<25),  1u), // 4
    uint2(31u | (16u<<5) | (30u<<10) | ( 1u<<15) | ( 1u<<20) | (17u<<25), 14u), // 5
    uint2(14u | (16u<<5) | (16u<<10) | (30u<<15) | (17u<<20) | (17u<<25), 14u), // 6
    uint2(31u | ( 1u<<5) | ( 2u<<10) | ( 4u<<15) | ( 8u<<20) | ( 8u<<25),  8u), // 7
    uint2(14u | (17u<<5) | (17u<<10) | (14u<<15) | (17u<<20) | (17u<<25), 14u), // 8
    uint2(14u | (17u<<5) | (17u<<10) | (15u<<15) | ( 1u<<20) | ( 1u<<25), 14u), // 9
    uint2(17u | (17u<<5) | (17u<<10) | (17u<<15) | (17u<<20) | (10u<<25),  4u), // V
    uint2(14u | (17u<<5) | (17u<<10) | (17u<<15) | (17u<<20) | (17u<<25), 14u), // O
    uint2(16u | (16u<<5) | (16u<<10) | (16u<<15) | (16u<<20) | (16u<<25), 31u), // L
    uint2(17u | (17u<<5) | (17u<<10) | (17u<<15) | (17u<<20) | (17u<<25), 14u), // U
    uint2(17u | (27u<<5) | (21u<<10) | (21u<<15) | (17u<<20) | (17u<<25), 17u), // M
    uint2(31u | (16u<<5) | (16u<<10) | (30u<<15) | (16u<<20) | (16u<<25), 31u)  // E
};

bool SampleOsdGlyph(uint2 g, float gx, float gy)
{
    int col = clamp((int)floor(gx * 5.0), 0, 4);
    int row = clamp((int)floor(gy * 7.0), 0, 6);
    uint rowBits = (row < 6) ? ((g.x >> (row * 5)) & 31u) : (g.y & 31u);
    return ((rowBits >> (4 - col)) & 1u) != 0u;
}

Texture2D<float4> Content     : register(t0);
Texture2D<float4> NextContent : register(t2);
Texture2D<float>  SceneDepth  : register(t1);
SamplerState      LinearClamp : register(s0);

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

// Fullscreen triangle from the vertex id, no vertex or index buffer.
VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv  = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float4 PSMain(VSOut i) : SV_Target
{
    // Rebuild the camera ray by unprojecting at mid-depth. Mid-depth so it comes out the
    // same whether or not the game uses reversed depth.
    float2 ndc = float2(i.uv.x * 2.0 - 1.0, 1.0 - i.uv.y * 2.0);
    float4 p = mul(float4(ndc, 0.5, 1.0), InvViewProj);
    p /= p.w;
    float3 dir = normalize(p.xyz - CamPos.xyz);

    float3 ax = AxisX.xyz;
    float3 ay = AxisY.xyz;
    float3 n  = normalize(cross(ax, ay));

    float halfT = Uv.z;
    float u, v, t;
    bool onFace = true;

    if (halfT < 0.0005)
    {
        // Flat panel is just a plane. Own path so zero thickness behaves like it always did.
        float denom = dot(dir, n);
        if (abs(denom) < 1e-6) discard;

        t = dot(Center.xyz - CamPos.xyz, n) / denom;
        if (t <= 0.0) discard;

        float3 local = (CamPos.xyz + dir * t) - Center.xyz;
        u = dot(local, ax) / dot(ax, ax);
        v = dot(local, ay) / dot(ay, ay);
        if (abs(u) > 1.0 || abs(v) > 1.0) discard;
    }
    else
    {
        // A box, so the panel is an object and not a decal. Picture on the front face, the
        // sides are what make it look mounted instead of floating.
        //
        // Slab test against the three axes. The box sits behind the picture plane so the
        // front face stays where a flat panel would be, and thickness never moves the image.
        float lx = length(ax), ly = length(ay);
        float3 nx = ax / lx, ny = ay / ly;
        float3 c  = Center.xyz - n * halfT;

        float tmin = -1e30, tmax = 1e30;
        int axis = 2;

        [unroll] for (int i = 0; i < 3; i++)
        {
            float3 a = (i == 0) ? nx : ((i == 1) ? ny : n);
            float  h = (i == 0) ? lx : ((i == 1) ? ly : halfT);

            float e = dot(a, c - CamPos.xyz);
            float f = dot(a, dir);

            if (abs(f) > 1e-6)
            {
                float t1 = (e + h) / f;
                float t2 = (e - h) / f;
                if (t1 > t2) { float sw = t1; t1 = t2; t2 = sw; }
                if (t1 > tmin) { tmin = t1; axis = i; }
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) discard;
            }
            else if (-e - h > 0.0 || -e + h < 0.0) discard;
        }

        t = tmin;
        if (t <= 0.0) discard;

        float3 local = (CamPos.xyz + dir * t) - c;

        // The picture is on the front face only: the slab hit on the normal axis, on the
        // side facing out. Everything else is an edge.
        onFace = (axis == 2) && (dot(local, n) > 0.0);

        u = dot(local, nx) / lx;
        v = dot(local, ny) / ly;
    }

    float3 hit = CamPos.xyz + dir * t;

    // Occlusion. The hit point is projected with the game's own view-projection, so its
    // depth is directly comparable with the depth buffer without any linearisation.
    if (Flags.y < 0.5)
    {
        float4 clip = mul(float4(hit, 1.0), ViewProj);
        float ndcZ = clip.z / clip.w;

        int2 dcoord = int2(i.uv * float2(Flags.z, Flags.w));
        float scene = SceneDepth.Load(int3(dcoord, 0));

        // With reversed depth, nearer geometry holds the larger value.
        bool occluded = (Flags.x > 0.5) ? (ndcZ < scene) : (ndcZ > scene);
        if (occluded) discard;
    }

    // Do not paint over the game UI. Bounding boxes not outlines, so it takes a rectangle
    // out of the picture. Reading your hotbar matters more than the corner of a poster.
    int rectCount = (int)Flags2.x;
    for (int r = 0; r < rectCount; r++)
    {
        float4 box = UiRects[r];
        if (i.pos.x >= box.x && i.pos.x <= box.z && i.pos.y >= box.y && i.pos.y <= box.w)
            discard;
    }

    // Sides take a flat colour and none of the picture handling below.
    if (!onFace)
    {
        float4 side = float4(Edge.rgb, Center.w);
        return side;
    }

    float2 baseUv = float2(u * 0.5 + 0.5, 0.5 - v * 0.5);
    float4 c;
    bool hasPicture = true;

    if (Grade.w >= 2.5)
    {
        // Screensaver mode: charcoal vignette backing (distinct from flat black off state)
        // with a bouncing logo texture tinted by Tint.rgb.
        float vigR = min(1.0, length(float2(u, v)) * 0.78);
        float3 bg = float3(0.065, 0.070, 0.082) * (1.0 - 0.45 * vigR * vigR);
        float2 luv = (baseUv - (float2(0.5, 0.5) + Flags2.zw)) * Uv.xy + 0.5;
        bool insideLogo = (luv.x >= 0.0 && luv.x <= 1.0 && luv.y >= 0.0 && luv.y <= 1.0);
        float logoA = insideLogo ? Content.SampleLevel(LinearClamp, luv, 0).a : 0.0;
        c = float4(lerp(bg, Tint.rgb, logoA) * Flags2.y, 1.0);
        hasPicture = false;
    }
    else
    {
        // Fit the picture to a panel of a different shape. The scale is worked out on the CPU
        // from the two aspect ratios: below 1 crops (fill), above 1 insets (letterbox), 1 is
        // an untouched stretch.
        float2 uv = (baseUv - 0.5) * Uv.xy + 0.5;

        // Letterboxing leaves real emptiness unless solid black screen backing is requested.
        bool outside = (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0);
        // Grade.w: 0 = no clip, 1 = transparent letterbox (discard), 2 = solid black screen backing.
        if (Grade.w > 0.5 && Grade.w < 1.5 && outside) discard;

        c = (Grade.w >= 1.5 && outside)
            ? float4(0.0, 0.0, 0.0, 1.0)
            : Content.SampleLevel(LinearClamp, uv, 0);

        hasPicture = !(Grade.w >= 1.5 && outside);

        // Blend into the next slide. Both are resident already so it costs one extra lookup.
        // Progress comes off the wall clock, so everyone in the room crosses over together.
        float progress = Change.x;
        if (progress > 0.0)
        {
            // The incoming picture gets its own fit, since an album's images are rarely all
            // the same shape.
            float2 nuv = (baseUv - 0.5) * Change.zw + 0.5;
            bool nOutside = (nuv.x < 0.0 || nuv.x > 1.0 || nuv.y < 0.0 || nuv.y > 1.0);
            float4 nx = (Grade.w >= 1.5 && nOutside)
                ? float4(0.0, 0.0, 0.0, 1.0)
                : NextContent.SampleLevel(LinearClamp, nuv, 0);

            int mode = (int)Change.y;
            float mix = progress;

            if (mode >= 2)
            {
                // Wipes use a moving edge instead of a global fade. The soft band stops it
                // looking like a hard line sweeping across.
                float along = (mode == 2) ? (0.5 - v * 0.5)      // down
                            : (mode == 3) ? (0.5 + v * 0.5)      // up
                            : (mode == 4) ? (u * 0.5 + 0.5)      // right
                                          : (0.5 - u * 0.5);     // left

                float edge = progress * 1.2 - 0.1;
                mix = smoothstep(edge - 0.08, edge + 0.08, 1.0 - along);
            }

            c = lerp(c, nx, saturate(mix));
            hasPicture = hasPicture || !(Grade.w >= 1.5 && nOutside);
        }
    }

    if (hasPicture)
    {
        // Colour only. Scaling alpha too would make dimming and fading the same control.
        c.rgb *= Flags2.y;
        c.rgb *= Tint.rgb;
        c.rgb = (c.rgb - 0.5) * Grade.x + 0.5;

        // Rec. 709 luminance, so desaturating does not lighten or darken the picture.
        float luma = dot(c.rgb, float3(0.2126, 0.7152, 0.0722));
        c.rgb = lerp(luma.xxx, c.rgb, Grade.y);

        c.rgb = saturate(c.rgb);
    }

    // In-world loading bar below the centered status label.
    if (LoadBar.y > 0.5)
    {
        float px = u * 0.5 + 0.5;
        float py = 0.5 - v * 0.5;

        float asp = max(LoadBar.w, 0.35);
        float barH = clamp(0.038 * min(1.0, asp), 0.020, 0.044);
        float barW = clamp(0.92 / asp, 0.28, 0.66);
        float x0 = 0.5 - barW * 0.5;
        float x1 = 0.5 + barW * 0.5;
        float cy = 0.565;
        float y0 = cy - barH * 0.5;
        float y1 = cy + barH * 0.5;

        if (px >= x0 && px <= x1 && py >= y0 && py <= y1)
        {
            float bx = (px - x0) / barW;
            float by = (py - y0) / barH;
            float barPhysAsp = max((barW * asp) / barH, 2.0);
            float bwY = 0.095;
            float bwX = bwY / barPhysAsp;

            float3 trackCol = float3(0.055, 0.068, 0.088);
            float3 borderCol = float3(0.30, 0.36, 0.44);
            float3 barRgb = trackCol;

            if (bx < bwX || bx > 1.0 - bwX || by < bwY || by > 1.0 - bwY)
            {
                barRgb = borderCol;
            }
            else
            {
                float ibx = (bx - bwX) / max(1.0 - 2.0 * bwX, 0.001);
                float iby = (by - bwY) / max(1.0 - 2.0 * bwY, 0.001);
                float vertShade = 0.88 + 0.16 * (1.0 - abs(iby - 0.35));
                float3 fillBase = float3(0.32, 0.76, 0.98) * vertShade;

                if (LoadBar.x >= 0.0)
                {
                    float fill = saturate(LoadBar.x);
                    if (ibx <= fill)
                    {
                        float sweep = frac(LoadBar.z * 0.55) * 1.4 - 0.2;
                        float ds = (ibx - sweep) / 0.11;
                        float de = (fill - ibx) / 0.025;
                        float shimmer = exp(-(ds * ds)) * 0.24;
                        float edgeGlow = exp(-(de * de)) * 0.18;
                        barRgb = saturate(fillBase + (shimmer + edgeGlow).xxx);
                    }
                }
                else
                {
                    float cycle = frac(LoadBar.z * 0.65);
                    float pos = cycle * 1.38 - 0.19;
                    float halfPill = 0.17;
                    float mask = 1.0 - smoothstep(halfPill * 0.55, halfPill, abs(ibx - pos));
                    barRgb = lerp(trackCol, fillBase, mask);
                }
            }

            c.rgb = barRgb;
            c.a = 1.0;
        }
    }

    // Classic television volume OSD on the bottom of the glass itself, inside the fiction.
    if (Osd.y > 0.001)
    {
        float px = u * 0.5 + 0.5;
        float py = 0.5 - v * 0.5;

        float asp = max(Osd.w, 0.35);
        float boxH = 0.125;
        float boxW = min(0.82, boxH * 5.6 / asp);
        float x0 = 0.5 - boxW * 0.5;
        float x1 = 0.5 + boxW * 0.5;
        float y1 = 0.93;
        float y0 = y1 - boxH;

        if (px >= x0 && px <= x1 && py >= y0 && py <= y1)
        {
            float bx = (px - x0) / boxW;
            float by = (py - y0) / boxH;
            float osdAlpha = saturate(Osd.y);
            float boxPhysAsp = max((boxW * asp) / boxH, 2.2);

            float3 panelRgb = float3(0.03, 0.04, 0.05);
            float panelA = 0.84 * osdAlpha;

            float bwY = 0.022;
            float bwX = bwY / boxPhysAsp;
            if (bx < bwX || bx > 1.0 - bwX || by < bwY || by > 1.0 - bwY)
            {
                float borderA = 0.24 + 0.65 * saturate(Osd.z);
                panelRgb = lerp(panelRgb, float3(0.88, 0.94, 1.0), borderA);
            }

            float3 inkRgb = float3(0.92, 0.96, 1.0);

            if (by >= 0.15 && by <= 0.44)
            {
                float gy = (by - 0.15) / 0.29;
                float glyphW = 0.29 * (5.0 / 7.0) / boxPhysAsp;
                float adv = glyphW * 1.35;

                // VOLUME
                float lx = (bx - 0.045) / adv;
                if (lx >= 0.0 && lx < 6.0)
                {
                    int idx = (int)floor(lx);
                    float gx = (bx - (0.045 + idx * adv)) / glyphW;
                    if (gx >= 0.0 && gx < 1.0 && SampleOsdGlyph(OsGlyphs[10 + idx], gx, gy))
                        panelRgb = inkRgb;
                }

                // Right-aligned 0..100 readout
                int pct = clamp((int)round(Osd.x * 100.0), 0, 100);
                int digits = (pct >= 100) ? 3 : ((pct >= 10) ? 2 : 1);
                float rx0 = 0.955 - (digits * adv - (adv - glyphW));
                float rx = (bx - rx0) / adv;
                if (rx >= 0.0 && rx < (float)digits)
                {
                    int dIdx = (int)floor(rx);
                    float gx = (bx - (rx0 + dIdx * adv)) / glyphW;
                    if (gx >= 0.0 && gx < 1.0)
                    {
                        int place = digits - 1 - dIdx;
                        int val = (place == 2) ? (pct / 100)
                                : (place == 1) ? ((pct / 10) % 10)
                                               : (pct % 10);
                        if (SampleOsdGlyph(OsGlyphs[val], gx, gy))
                            panelRgb = inkRgb;
                    }
                }
            }
            else if (by >= 0.55 && by <= 0.84 && bx >= 0.045 && bx <= 0.955)
            {
                float segF = ((bx - 0.045) / (0.955 - 0.045)) * 20.0;
                int seg = (int)floor(segF);
                if (frac(segF) < 0.76)
                {
                    int filled = (int)round(Osd.x * 20.0);
                    float3 segCol = (seg < filled) ? inkRgb : float3(0.20, 0.24, 0.28);
                    panelRgb = lerp(panelRgb, segCol, (seg < filled) ? 0.95 : 0.70);
                }
            }

            c.rgb = lerp(c.rgb, panelRgb, panelA);
        }
    }

    // TV power-on shutter & power-off CRT phosphor collapse animation.
    if (Edge.w < 0.999)
    {
        if (Edge.w >= 0.0)
        {
            float p = saturate(Edge.w);
            float halfX = smoothstep(0.0, 0.30, p) * 1.06;
            float halfY = max(0.022, smoothstep(0.24, 0.88, p) * 1.06);
            float mx = 1.0 - smoothstep(max(0.0, halfX - 0.05), halfX + 0.02, abs(u));
            float my = 1.0 - smoothstep(max(0.0, halfY - 0.06), halfY + 0.025, abs(v));
            float openMask = mx * my;
            float scanline = exp(-(v * v) / 0.0022) * mx * smoothstep(0.0, 0.08, p) * (1.0 - smoothstep(0.22, 0.78, p));
            float reveal = saturate(openMask * smoothstep(0.24, 0.72, p));
            float3 animRgb = saturate(c.rgb * reveal + float3(0.76, 0.89, 1.0) * scanline * 0.95);
            c.rgb = lerp(animRgb, c.rgb, smoothstep(0.84, 1.0, p));
            c.a = 1.0;
        }
        else
        {
            float p = saturate(-Edge.w);
            float halfY = lerp(0.018, 1.05, pow(smoothstep(0.38, 1.0, p), 1.6));
            float halfX = lerp(0.030, 1.05, smoothstep(0.08, 0.54, p));
            float my = exp(-pow(abs(v) / halfY, 2.5));
            float mx = 1.0 - smoothstep(max(0.0, halfX - 0.04), halfX + 0.025, abs(u));
            float beam = mx * my * smoothstep(0.0, 0.16, p);
            float dotGlow = exp(-(u * u * 38.0 + v * v * 72.0)) * smoothstep(0.02, 0.20, p) * (1.0 - smoothstep(0.50, 0.88, p));
            float3 glowCol = float3(0.76, 0.90, 1.0);
            float env = 0.85 * (1.0 - 0.45 * smoothstep(0.75, 1.0, p));
            c.rgb = saturate(glowCol * (beam * env + dotGlow * 1.15));
            c.a = 1.0;
        }
    }

    // Soften the panel edge in panel space, not image space, so the fade stays put when
    // the picture is cropped or letterboxed.
    if (Grade.z > 0.0001)
    {
        float edge = 1.0 - max(abs(u), abs(v));
        c.a *= smoothstep(0.0, Grade.z, edge);
    }

    c.a *= Center.w;
    return c;
}
";

    public bool Initialise()
    {
        if (Initialised) return true;
        if (!game.Ready) return false;

        compileTask ??= System.Threading.Tasks.Task.Run(() =>
        {
            if (!TryCompile("VSMain", "vs_5_0", out var v)) throw new InvalidOperationException(Error ?? "vertex shader");
            if (!TryCompile("PSMain", "ps_5_0", out var p)) throw new InvalidOperationException(Error ?? "pixel shader");
            return (v, p);
        });

        if (!compileTask.IsCompleted) return false;

        if (compileTask.IsFaulted)
        {
            Error ??= compileTask.Exception?.GetBaseException().Message ?? "Shader compilation failed.";
            return false;
        }

        try
        {
            var dev = game.Device!;
            var (vsCode, psCode) = compileTask.Result;

            vs = dev.CreateVertexShader(vsCode.Span);
            ps = dev.CreatePixelShader(psCode.Span);

            cb = dev.CreateBuffer(
                (uint)Marshal.SizeOf<ParamsBlock>(),
                BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write);

            sampler = dev.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MaxLOD = float.MaxValue,
            });

            var bd = new BlendDescription();
            bd.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SourceBlend = Blend.SourceAlpha,
                DestinationBlend = Blend.InverseSourceAlpha,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend = dev.CreateBlendState(bd);

            raster = dev.CreateRasterizerState(new RasterizerDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                DepthClipEnable = false,
                ScissorEnable = true,
            });

            noDepth = dev.CreateDepthStencilState(new DepthStencilDescription
            {
                DepthEnable = false,
                DepthWriteMask = DepthWriteMask.Zero,
                StencilEnable = false,
            });

            Initialised = true;
            Error = null;
            return true;
        }
        catch (Exception ex)
        {
            Error = $"Renderer init failed: {ex.Message}";
            return false;
        }
    }

    private bool TryCompile(string entryPoint, string profile, out ReadOnlyMemory<byte> code)
    {
        code = default;
        Blob? blob = null, errors = null;
        try
        {
            var result = Compiler.Compile(Hlsl, entryPoint, "DesCast", profile, out blob, out errors);
            if (result.Failure || blob is null)
            {
                var detail = errors?.AsString()?.Trim();
                Error = string.IsNullOrEmpty(detail)
                    ? $"Shader {entryPoint} failed to compile ({result.Description})."
                    : $"Shader {entryPoint} failed to compile: {detail}";
                return false;
            }

            code = blob.AsSpan().ToArray();
            return true;
        }
        finally
        {
            errors?.Dispose();
            blob?.Dispose();
        }
    }

    private bool EnsureTarget(int w, int h)
    {
        if (w <= 0 || h <= 0 || w > MaxTextureDim || h > MaxTextureDim) return false;
        if (target != null && targetW == w && targetH == h) return true;

        targetSrv?.Dispose();
        targetRtv?.Dispose();
        target?.Dispose();
        targetSrv = null; targetRtv = null; target = null;

        var dev = game.Device!;
        target = dev.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1u,
            ArraySize = 1u,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
        });
        targetRtv = dev.CreateRenderTargetView(target);
        targetSrv = dev.CreateShaderResourceView(target);
        targetW = w; targetH = h;
        return true;
    }

    public readonly record struct Panel(
        Vector3 Center,
        Vector3 AxisX,
        Vector3 AxisY,
        float Opacity,
        float Brightness,
        float Contrast,
        float Saturation,
        Vector3 Tint,
        float EdgeSoftness,
        Vector2 UvScale,
        bool ClipOutside,
        float Thickness,
        Vector3 EdgeColour,
        nint ContentSrv,
        nint NextSrv,
        Vector2 NextUvScale,
        float ChangeProgress,
        int ChangeMode,
        Vector4 Osd = default,
        bool BlackBacking = false,
        Vector2 UvOffset = default,
        bool Screensaver = false,
        Vector4 LoadBar = default,
        float PowerAnim = 1f);

    public bool Render(
        int width, int height,
        GameView.CameraState cam,
        ReadOnlySpan<Panel> screens,
        bool reverseDepth, bool disableOcclusion, bool avoidGameUi)
    {
        if (!Initialised || screens.Length == 0) return false;
        if (game.DepthSrv == null && !disableOcclusion) return false;
        if (!EnsureTarget(width, height)) return false;

        var ctx = game.Context!;

        Span<Vector4> uiRects = stackalloc Vector4[UiRects.Max];
        var uiRectCount = avoidGameUi ? UiRects.Collect(uiRects, width, height) : 0;

        savedRtvs[0] = null!;
        ctx.OMGetRenderTargets(1u, savedRtvs, out var savedDsv);

        try
        {
            ctx.ClearRenderTargetView(targetRtv!, new Color4(0f, 0f, 0f, 0f));
            ctx.OMSetRenderTargets(targetRtv!);
            ctx.RSSetViewport(0, 0, width, height);
            ctx.RSSetState(raster);
            ctx.OMSetBlendState(blend, new Color4(0f, 0f, 0f, 0f), uint.MaxValue);
            ctx.OMSetDepthStencilState(noDepth, 0);

            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.IASetInputLayout(null);
            ctx.VSSetShader(vs);
            ctx.PSSetShader(ps);
            ctx.PSSetSampler(0, sampler);
            ctx.PSSetConstantBuffer(0, cb);
            ctx.PSSetShaderResource(1, game.DepthSrv);

            if (order.Length < screens.Length)
            {
                order = new int[screens.Length];
                orderKeys = new float[screens.Length];
            }

            for (var i = 0; i < screens.Length; i++)
            {
                order[i] = i;
                orderKeys[i] = Vector3.DistanceSquared(screens[i].Center, cam.Position);
            }

            Array.Sort(orderKeys, order, 0, screens.Length);

            var drew = false;
            for (var oi = screens.Length - 1; oi >= 0; oi--)
            {
                var panel = screens[order[oi]];
                if (panel.ContentSrv == 0) continue;

                var p = new Params
                {
                    ViewProj = cam.ViewProjection,
                    InvViewProj = cam.InverseViewProjection,
                    CamPos = new Vector4(cam.Position, 0f),
                    Center = new Vector4(panel.Center, Math.Clamp(panel.Opacity, 0f, 1f)),
                    AxisX = new Vector4(panel.AxisX, 0f),
                    AxisY = new Vector4(panel.AxisY, 0f),
                    Flags = new Vector4(
                        reverseDepth ? 1f : 0f,
                        disableOcclusion ? 1f : 0f,
                        game.RenderWidth > 0 ? game.RenderWidth : width,
                        game.RenderHeight > 0 ? game.RenderHeight : height),
                    Flags2 = new Vector4(uiRectCount, MathF.Max(panel.Brightness, 0f), panel.UvOffset.X, panel.UvOffset.Y),
                    Grade = new Vector4(
                        MathF.Max(panel.Contrast, 0f),
                        MathF.Max(panel.Saturation, 0f),
                        Math.Clamp(panel.EdgeSoftness, 0f, 0.5f),
                        panel.Screensaver ? 3f : (panel.ClipOutside ? (panel.BlackBacking ? 2f : 1f) : 0f)),
                    Tint = new Vector4(panel.Tint, 0f),
                    Uv = new Vector4(panel.UvScale, MathF.Max(panel.Thickness, 0f) * 0.5f, 0f),
                    Edge = new Vector4(panel.EdgeColour, panel.PowerAnim),
                    Change = new Vector4(
                        panel.NextSrv != 0 ? Math.Clamp(panel.ChangeProgress, 0f, 1f) : 0f,
                        panel.ChangeMode,
                        panel.NextUvScale.X,
                        panel.NextUvScale.Y),
                    Osd = panel.Osd,
                    LoadBar = panel.LoadBar,
                };

                if (!TryGetScissor(panel, cam, width, height, out var sx, out var sy, out var sw, out var sh))
                    (sx, sy, sw, sh) = (0, 0, width, height);
                ctx.RSSetScissorRect(sx, sy, sw, sh);

                var mapped = ctx.Map(cb!, MapMode.WriteDiscard);
                unsafe
                {
                    var dst = (byte*)mapped.DataPointer;
                    *(Params*)dst = p;

                    var rectDst = (Vector4*)(dst + Marshal.SizeOf<Params>());
                    for (var r = 0; r < uiRectCount; r++) rectDst[r] = uiRects[r];
                }
                ctx.Unmap(cb!, 0);

                Marshal.AddRef(panel.ContentSrv);
                using var content = new ID3D11ShaderResourceView(panel.ContentSrv);
                ctx.PSSetShaderResource(0, content);

                var nextPtr = panel.NextSrv != 0 ? panel.NextSrv : panel.ContentSrv;
                Marshal.AddRef(nextPtr);
                using var nextContent = new ID3D11ShaderResourceView(nextPtr);
                ctx.PSSetShaderResource(2, nextContent);

                ctx.Draw(3, 0);
                drew = true;
            }

            return drew;
        }
        catch (Exception ex)
        {
            Error = $"Render failed: {ex.Message}";
            return false;
        }
        finally
        {

            ctx.PSSetShaderResource(0, null);
            ctx.PSSetShaderResource(1, null);
            ctx.PSSetShaderResource(2, null);
            ctx.OMSetRenderTargets(savedRtvs, savedDsv);
            foreach (var r in savedRtvs) r?.Dispose();
            savedRtvs[0] = null!;
            savedDsv?.Dispose();
        }
    }

    private static bool TryGetScissor(
        Panel panel, GameView.CameraState cam, int width, int height,
        out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;

        var c = panel.Center;
        var ax = panel.AxisX;
        var ay = panel.AxisY;

        var back = Vector3.Normalize(Vector3.Cross(ax, ay)) * MathF.Max(panel.Thickness, 0f);

        Span<Vector3> corners = stackalloc Vector3[8];
        corners[0] = c - ax + ay;
        corners[1] = c + ax + ay;
        corners[2] = c + ax - ay;
        corners[3] = c - ax - ay;
        corners[4] = corners[0] - back;
        corners[5] = corners[1] - back;
        corners[6] = corners[2] - back;
        corners[7] = corners[3] - back;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        foreach (var world in corners)
        {
            var clip = Vector4.Transform(new Vector4(world, 1f), cam.ViewProjection);
            if (clip.W <= 0.0001f) return false;

            var px = (clip.X / clip.W * 0.5f + 0.5f) * width;
            var py = (0.5f - clip.Y / clip.W * 0.5f) * height;

            minX = MathF.Min(minX, px); maxX = MathF.Max(maxX, px);
            minY = MathF.Min(minY, py); maxY = MathF.Max(maxY, py);
        }

        var l = Math.Clamp((int)MathF.Floor(minX) - 1, 0, width);
        var t = Math.Clamp((int)MathF.Floor(minY) - 1, 0, height);
        var r = Math.Clamp((int)MathF.Ceiling(maxX) + 1, 0, width);
        var b = Math.Clamp((int)MathF.Ceiling(maxY) + 1, 0, height);

        if (r <= l || b <= t) return false;

        x = l; y = t; w = r - l; h = b - t;
        return true;
    }

    public void Dispose()
    {
        targetSrv?.Dispose();
        targetRtv?.Dispose();
        target?.Dispose();
        noDepth?.Dispose();
        raster?.Dispose();
        blend?.Dispose();
        sampler?.Dispose();
        cb?.Dispose();
        ps?.Dispose();
        vs?.Dispose();
        Initialised = false;
    }
}
