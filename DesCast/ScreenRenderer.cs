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
    private ID3D11PixelShader? psBeam;
    private ID3D11PixelShader? psGlow;
    private ID3D11PixelShader? psBlit;
    private ID3D11Buffer? cb;
    private ID3D11Buffer? lightCb;
    private ID3D11Buffer? beamCb;
    private ID3D11SamplerState? sampler;
    private ID3D11BlendState? blend;
    private ID3D11BlendState? premulBlend;
    private ID3D11BlendState? additiveBlend;
    private ID3D11BlendState? glowBlend;
    private ID3D11BlendState? glowBlendOffscreen;
    private ID3D11RasterizerState? raster;
    private ID3D11DepthStencilState? noDepth;

    private int[] order = Array.Empty<int>();
    private float[] orderKeys = Array.Empty<float>();
    private int[] pendingGlows = Array.Empty<int>();

    private ID3D11Texture2D? target;
    private ID3D11RenderTargetView? targetRtv;
    private ID3D11ShaderResourceView? targetSrv;
    private int targetW, targetH;
    private readonly ID3D11RenderTargetView[] savedRtvs = new ID3D11RenderTargetView[1];

    public bool Initialised { get; private set; }
    private int initStage;

    private System.Threading.Tasks.Task<(ReadOnlyMemory<byte> Vs, ReadOnlyMemory<byte> Ps, ReadOnlyMemory<byte> PsBeam, ReadOnlyMemory<byte> PsGlow, ReadOnlyMemory<byte> PsBlit)>? compileTask;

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
        public Vector4 MountBounds;
        public Vector4 MountParams;
        public Vector4 Curve;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LightGpu
    {
        public Vector4 PosRange;
        public Vector4 DirCosOut;
        public Vector4 ColorInt;
        public Vector4 Extra;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64 * 64)]
    private struct LightGpuArray { }

    [StructLayout(LayoutKind.Sequential)]
    private struct LightsBlock
    {
        public Vector4 LightMeta;
        public Vector4 EnvAmbient;
        public LightGpuArray Lights;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BeamParams
    {
        public Matrix4x4 ViewProj;
        public Matrix4x4 InvViewProj;
        public Vector4 CamPos;
        public Vector4 ApexRange;
        public Vector4 DirTan;
        public Vector4 ColorDens;
        public Vector4 Flags;
        public Vector4 Flags2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BeamBlock
    {
        public BeamParams Head;
        public UiRectArray Rects;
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
    float4 MountBounds;
    float4 MountParams;
    float4 Curve;
    float4 UiRects[64];
};

struct SceneLightGpu
{
    float4 PosRange;
    float4 DirCosOut;
    float4 ColorInt;
    float4 Extra;
};

cbuffer SceneLights : register(b1)
{
    float4 LightMeta; // x = count, y = hasSceneColor, z = sceneW, w = sceneH
    float4 EnvAmbient; // rgb = stable room ambient from EnvManager
    SceneLightGpu Lights[64];
};

cbuffer BeamParams : register(b2)
{
    row_major float4x4 BViewProj;
    row_major float4x4 BInvViewProj;
    float4 BCamPos;    // xyz = eye, w = timeSeconds
    float4 BApexRange; // xyz = apex, w = range
    float4 BDirTan;    // xyz = dir, w = tanHalfAngle
    float4 BColorDens; // rgb = color, w = density
    float4 BFlags;     // x reverseZ, y disableOcclusion, z depthW, w depthH
    float4 BFlags2;    // x uiRectCount, y cosHalfAngle, z level, w 0
    float4 BUiRects[64];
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
Texture2D<float4> SceneColor  : register(t3);
Texture2D<float4> GlowTex     : register(t4);
Texture2D<float4> OverlayTex  : register(t5);
SamplerState      LinearClamp : register(s0);

static const float GlowPad = 0.22;

float3 EvaluateDynamicLighting(float3 worldPos, float3 surfNormal, float2 screenUv)
{
    float hemi = lerp(0.90, 1.08, saturate(surfNormal.y * 0.5 + 0.5));
    float3 accum = EnvAmbient.rgb * hemi;
    int count = clamp((int)LightMeta.x, 0, 16);
    [loop] for (int li = 0; li < count; li++)
    {
        float3 lPos = Lights[li].PosRange.xyz;
        float range = max(Lights[li].PosRange.w, 0.5);
        float3 delta = lPos - worldPos;
        float dist = length(delta);
        if (dist >= range) continue;

        float3 lDir = (dist > 1e-4) ? (delta / dist) : surfNormal;
        float normDist = saturate(dist / range);
        float falloffExp = max(Lights[li].Extra.y, 0.2);
        float atten = pow(saturate(1.0 - normDist * normDist), falloffExp) / (1.0 + 0.14 * dist * dist);

        float cone = 1.0;
        int lShape = (int)(Lights[li].Extra.z + 0.5);
        if (lShape == 0)
        {
            float3 spotFwd = normalize(Lights[li].DirCosOut.xyz);
            float cosTheta = dot(-lDir, spotFwd);
            float cosOut = Lights[li].DirCosOut.w;
            float cosIn = max(Lights[li].Extra.x, cosOut + 0.001);
            cone = smoothstep(cosOut, cosIn, cosTheta);
        }
        else if (lShape == 1)
        {
            float3 flatFwd = normalize(Lights[li].DirCosOut.xyz);
            cone = smoothstep(-0.15, 0.45, dot(-lDir, flatFwd));
        }

        float ndl = saturate((dot(surfNormal, lDir) + 0.20) / 1.20);
        accum += Lights[li].ColorInt.rgb * (Lights[li].ColorInt.w * atten * cone * ndl * 0.85);
    }

    return clamp(accum, float3(0.28, 0.28, 0.30), float3(1.40, 1.40, 1.40));
}

float3 EvaluateGlassSpecular(float3 worldPos, float3 surfNormal, float3 viewDir)
{
    float3 specAccum = float3(0.0, 0.0, 0.0);
    int count = clamp((int)LightMeta.x, 0, 16);
    float3 vDir = -viewDir;
    [loop] for (int li = 0; li < count; li++)
    {
        float3 lPos = Lights[li].PosRange.xyz;
        float range = max(Lights[li].PosRange.w, 0.5);
        float3 delta = lPos - worldPos;
        float dist = length(delta);
        if (dist >= range) continue;

        float3 lDir = (dist > 1e-4) ? (delta / dist) : surfNormal;
        float normDist = saturate(dist / range);
        float falloffExp = max(Lights[li].Extra.y, 0.2);
        float atten = pow(saturate(1.0 - normDist * normDist), falloffExp) / (1.0 + 0.10 * dist * dist);

        float cone = 1.0;
        int lShape = (int)(Lights[li].Extra.z + 0.5);
        if (lShape == 0)
        {
            float3 spotFwd = normalize(Lights[li].DirCosOut.xyz);
            float cosTheta = dot(-lDir, spotFwd);
            float cosOut = Lights[li].DirCosOut.w;
            float cosIn = max(Lights[li].Extra.x, cosOut + 0.001);
            cone = smoothstep(cosOut, cosIn, cosTheta);
        }
        else if (lShape == 1)
        {
            float3 flatFwd = normalize(Lights[li].DirCosOut.xyz);
            cone = smoothstep(-0.15, 0.45, dot(-lDir, flatFwd));
        }

        float3 hDir = normalize(lDir + vDir);
        float ndh = saturate(dot(surfNormal, hDir));
        float sharp = pow(ndh, 96.0) * 1.10;
        float broad = pow(ndh, 18.0) * 0.22;
        specAccum += Lights[li].ColorInt.rgb * (Lights[li].ColorInt.w * atten * cone * (sharp + broad));
    }
    return specAccum;
}

float3 SampleSceneReflection(float3 hitPos, float3 reflDir, float2 screenUv)
{
    if (LightMeta.y <= 0.5 || LightMeta.z <= 4.0 || LightMeta.w <= 4.0)
        return float3(0.0, 0.0, 0.0);

    float4 rClip = mul(float4(hitPos + reflDir * 2.4, 1.0), ViewProj);
    if (rClip.w <= 0.001)
        return float3(0.0, 0.0, 0.0);

    float2 rNdc = rClip.xy / rClip.w;
    float2 rUv = float2(rNdc.x * 0.5 + 0.5, 0.5 - rNdc.y * 0.5);
    float edgeFade = smoothstep(0.02, 0.16, rUv.x)
                   * smoothstep(0.02, 0.16, 1.0 - rUv.x)
                   * smoothstep(0.02, 0.16, rUv.y)
                   * smoothstep(0.02, 0.16, 1.0 - rUv.y);
    if (edgeFade <= 0.001)
        return float3(0.0, 0.0, 0.0);

    int2 maxSc = int2((int)LightMeta.z - 1, (int)LightMeta.w - 1);
    int2 rc = clamp(int2(rUv * LightMeta.zw), int2(0, 0), maxSc);
    float3 r0 = SceneColor.Load(int3(rc, 0)).rgb;
    float3 r1 = SceneColor.Load(int3(clamp(rc + int2(-5,  0), int2(0, 0), maxSc), 0)).rgb;
    float3 r2 = SceneColor.Load(int3(clamp(rc + int2( 5,  0), int2(0, 0), maxSc), 0)).rgb;
    float3 r3 = SceneColor.Load(int3(clamp(rc + int2( 0, -5), int2(0, 0), maxSc), 0)).rgb;
    float3 r4 = SceneColor.Load(int3(clamp(rc + int2( 0,  5), int2(0, 0), maxSc), 0)).rgb;
    float3 avg = (r0 * 2.0 + r1 + r2 + r3 + r4) * (1.0 / 6.0);
    float luma = dot(avg, float3(0.2126, 0.7152, 0.0722));
    return avg * (smoothstep(0.03, 0.28, luma) * edgeFade);
}

float3 SampleFrostedScene(float2 baseUv, float frost, float2 uvOff)
{
    int2 maxSc = int2((int)LightMeta.z - 1, (int)LightMeta.w - 1);
    float2 sampleUv = saturate(baseUv + uvOff);
    int2 center = clamp(int2(sampleUv * LightMeta.zw), int2(0, 0), maxSc);
    if (frost <= 0.005)
        return SceneColor.Load(int3(center, 0)).rgb;

    float radPx = frost * 11.0;
    float innerRad = radPx * 0.48;
    float3 accum = SceneColor.Load(int3(center, 0)).rgb * 1.5;
    float wSum = 1.5;
    static const float2 kInner[4] = {
        float2( 0.707,  0.707), float2(-0.707,  0.707),
        float2( 0.707, -0.707), float2(-0.707, -0.707)
    };
    [unroll] for (int ii = 0; ii < 4; ii++)
    {
        int2 ic = clamp(center + int2(round(kInner[ii] * innerRad)), int2(0, 0), maxSc);
        accum += SceneColor.Load(int3(ic, 0)).rgb * 1.15;
        wSum += 1.15;
    }
    static const float2 kOffsets[8] = {
        float2( 1.0,  0.0), float2(-1.0,  0.0),
        float2( 0.0,  1.0), float2( 0.0, -1.0),
        float2( 0.707,  0.707), float2(-0.707,  0.707),
        float2( 0.707, -0.707), float2(-0.707, -0.707)
    };
    [unroll] for (int oi = 0; oi < 8; oi++)
    {
        int2 oc = clamp(center + int2(round(kOffsets[oi] * radPx)), int2(0, 0), maxSc);
        accum += SceneColor.Load(int3(oc, 0)).rgb * 0.85;
        wSum += 0.85;
    }
    return accum / wSum;
}

float Hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

void EvalRainDropLayer(
    float2 worldXY, float2 cellScale, float baseSpeed, float2 radiusRangeM, float spawnBias,
    float timeSec, float seed, float rainAmt,
    out float2 lensOff, out float dropMask, out float trailClear, out float caustic, out float topShade)
{
    lensOff = float2(0.0, 0.0);
    dropMask = 0.0;
    trailClear = 0.0;
    caustic = 0.0;
    topShade = 0.0;

    float2 st = worldXY * cellScale + float2(seed * 3.17, seed * 1.91);
    float colHash = Hash21(float2(floor(st.x), seed + 4.3));
    st.y += colHash * 5.73;

    float2 id = floor(st);
    float2 gv = frac(st) - 0.5;

    float cellPhase = Hash21(id + seed);
    float cellRateVar = Hash21(id * 1.93 + seed + 17.2);
    float cellRate = baseSpeed * lerp(0.55, 1.45, cellRateVar);
    float tLocal = timeSec * cellRate + cellPhase * 23.17;
    float epoch = floor(tLocal);
    float cycle = frac(tLocal);

    float ep = fmod(epoch, 4096.0);
    float2 epKey = id + float2(ep * 17.31, ep * 31.17) + seed;
    float rSpawn = Hash21(epKey + 3.7);
    float rPos = Hash21(epKey * 1.37 + 11.9);
    float rSize = Hash21(epKey * 2.13 + 29.4);
    float rMot = Hash21(epKey * 1.71 + 43.1);
    float rSpan = Hash21(epKey * 2.67 + 61.3);

    float spawnThresh = saturate(lerp(0.76, 0.18, saturate(rainAmt)) + spawnBias);
    float active = smoothstep(spawnThresh - 0.04, spawnThresh + 0.04, rSpawn);
    if (active <= 0.001) return;

    float runStart = 0.01 + 0.05 * rMot;
    float runEnd = lerp(0.93, 0.98, frac(rSpan * 3.91));
    if (cycle <= runStart || cycle >= runEnd) return;

    float u = saturate((cycle - runStart) / max(runEnd - runStart, 0.05));
    float p1 = rMot * 6.283185;
    float p2 = rSpan * 6.283185;
    float f0 = sin(p1) * 0.052 + sin(p2) * 0.014;
    float f1 = 1.0 + sin(8.4823 + p1) * 0.052 + sin(16.6504 + p2) * 0.014;
    float fu = u + sin(u * 8.4823 + p1) * 0.052 + sin(u * 16.6504 + p2) * 0.014;
    float slip = saturate((fu - f0) / max(f1 - f0, 0.1));

    float startY = lerp(0.22, 0.45, rSpan);
    float maxTravel = startY + 0.45;
    float travel = maxTravel * lerp(0.68, 1.0, frac(rSpan * 7.13));
    float dropY = startY - slip * travel;
    float birth = smoothstep(0.0, 0.08, u);
    float tailFade = 1.0 - smoothstep(0.80, 1.0, u);
    float life = birth * tailFade;

    float wy = (id.y + gv.y + 0.5) * (1.2 / max(cellScale.y, 0.5));
    float wig = sin(wy * 4.2 + rPos * 6.283185) * pow(sin(wy * 2.1 + rMot * 6.283185), 2.0) * 0.09;
    float dropX = (rPos - 0.5) * 0.42 + wig;

    float2 dM = (gv - float2(dropX, dropY)) / cellScale;
    dM.y *= 0.90;
    float sizeVar = rSize * rSize;
    float rMain = lerp(radiusRangeM.x, radiusRangeM.y, sizeVar) * lerp(0.82, 1.0, tailFade);
    float distMain = length(dM);
    float mainDrop = smoothstep(rMain, rMain * 0.58, distMain) * life * active;
    float2 mainNorm = (dM / max(rMain, 1e-4)) * mainDrop;
    float rimR = smoothstep(rMain * 0.42, rMain * 0.95, distMain);
    float2 pinOff = dM - float2(-rMain * 0.28, rMain * 0.34);
    float pinGlint = smoothstep(rMain * 0.32, rMain * 0.06, length(pinOff))
                   * smoothstep(0.006, 0.011, rMain)
                   * mainDrop * 0.52;
    float mainCaustic = saturate(
        rimR * pow(smoothstep(0.0012, -rMain * 0.80, dM.y), 1.8) * mainDrop + pinGlint);
    float mainTop = rimR * smoothstep(-0.0006, rMain * 0.78, dM.y) * mainDrop;

    float aboveM = (gv.y - dropY) / cellScale.y;
    float trailLenM = lerp(0.18, 0.48, frac(rSize * 4.73)) * (0.70 + 0.55 * sizeVar);
    float belowStart = smoothstep(startY + 0.015, startY - 0.03, gv.y);
    float trailFade = 1.0 - smoothstep(0.76, 1.0, u);
    float inTrail = smoothstep(rMain * 0.8, rMain * 2.4, aboveM)
                  * smoothstep(trailLenM, rMain * 2.6, aboveM)
                  * belowStart * birth * trailFade * active;

    float cellH = 1.0 / cellScale.y;
    float subFreq = max(floor(cellH * 15.0 + 0.5), 4.0);
    float subIdx = floor((gv.y + 0.5) * subFreq);
    float subHash = Hash21(epKey + float2(subIdx * 11.7, seed * 5.3));
    float subKeep = step(lerp(0.82, 0.58, saturate(rainAmt)), subHash);
    float subJitterM = (frac(subHash * 19.3) - 0.5) * 0.007;
    float subYM = ((frac((gv.y + 0.5) * subFreq) - 0.5) / subFreq) * cellH;
    float2 trD = float2((gv.x - dropX) / cellScale.x - subJitterM, subYM);
    float rTrail = lerp(0.0022, 0.0044, frac(subHash * 7.1)) * smoothstep(trailLenM, 0.015, aboveM);
    float distTrail = length(trD);
    float trailDrop = smoothstep(rTrail, rTrail * 0.48, distTrail) * inTrail * subKeep;
    float2 trailNorm = (trD / max(rTrail, 1e-4)) * trailDrop * 0.70;
    float trailCaustic = smoothstep(rTrail * 0.35, rTrail * 0.94, distTrail)
                       * pow(smoothstep(0.0006, -rTrail * 0.75, trD.y), 1.6)
                       * trailDrop * 0.45;

    float clearHalfW = rMain * 1.15;
    trailClear = smoothstep(clearHalfW, clearHalfW * 0.32, abs(gv.x - dropX) / cellScale.x) * inTrail;
    lensOff = mainNorm + trailNorm;
    dropMask = saturate(mainDrop + trailDrop);
    caustic = saturate(mainCaustic + trailCaustic);
    topShade = mainTop;
}

void EvaluateRainGlass(
    float2 worldXY, float timeSec, float rainAmt, float staticMix, float sillSplash,
    out float2 normalOff, out float dropMask, out float trailClear, out float caustic, out float topShade)
{
    normalOff = float2(0.0, 0.0);
    dropMask = 0.0;
    trailClear = 0.0;
    caustic = 0.0;
    topShade = 0.0;
    if (rainAmt <= 0.005) return;

    float moveAmt = saturate(rainAmt * lerp(1.15, 0.22, staticMix));
    float2 n1, n2, n3;
    float m1, m2, m3, tc1, tc2, tc3, c1, c2, c3, ts1, ts2, ts3;
    EvalRainDropLayer(worldXY, float2(9.5, 1.35), 0.145, float2(0.0058, 0.0120), -0.04, timeSec, 1.7, moveAmt, n1, m1, tc1, c1, ts1);
    EvalRainDropLayer(worldXY, float2(15.5, 2.15), 0.205, float2(0.0038, 0.0082), -0.02, timeSec, 13.9, moveAmt, n2, m2, tc2, c2, ts2);
    EvalRainDropLayer(worldXY, float2(21.0, 3.05), 0.260, float2(0.0025, 0.0055), 0.02, timeSec, 37.3, moveAmt, n3, m3, tc3, c3, ts3);

    trailClear = saturate(tc1 + tc2 * 0.85 + tc3 * 0.65);

    // Fine mist-scale clinging condensation beads (~2.2-5.2 mm), driven by Moving/Static slider + sill splash band.
    float staticAmt = saturate(max(staticMix, sillSplash * 0.85)) * rainAmt;
    float2 staticNorm = float2(0.0, 0.0);
    float staticDrop = 0.0;
    float staticCaustic = 0.0;
    if (staticAmt > 0.005)
    {
        float2 stS = worldXY * 24.0;
        float2 idS = floor(stS);
        float2 gvS = frac(stS) - 0.5;
        float hs1 = Hash21(idS + 23.1);
        float hs2 = Hash21(idS * 1.91 + 7.4);
        float2 sv = gvS - float2((hs1 - 0.5) * 0.56, (hs2 - 0.5) * 0.56);
        float sVar = frac(hs1 * 19.3);
        float rS = lerp(0.052, 0.125, sVar * sVar);
        float dS = length(sv);
        float staticVis = smoothstep(0.01, 0.14, staticAmt);
        float staticThresh = lerp(0.92, 0.34, saturate(staticAmt));
        float staticKeep = smoothstep(staticThresh - 0.04, staticThresh + 0.04, hs1)
                         * staticVis
                         * (1.0 - saturate(trailClear * 1.25));
        staticDrop = smoothstep(rS, rS * 0.48, dS) * staticKeep;
        staticNorm = (sv / max(rS, 1e-4)) * staticDrop * 0.42;
        staticCaustic = smoothstep(rS * 0.35, rS * 0.94, dS)
                      * pow(smoothstep(0.01, -rS * 0.72, sv.y), 1.6)
                      * staticDrop * 0.42;
    }

    // Brief rain-impact micro-beads that pop on and wash off in active rain (replaces frozen mid-pane dots on storms).
    float impactAmt = rainAmt * (1.0 - staticMix * 0.70);
    float2 impNorm = float2(0.0, 0.0);
    float impDrop = 0.0;
    float impCaustic = 0.0;
    if (impactAmt > 0.02)
    {
        float2 stI = worldXY * 19.0 + float2(5.1, 8.7);
        float2 idI = floor(stI);
        float2 gvI = frac(stI) - 0.5;
        float iPhase = Hash21(idI + 41.3);
        float iRate = lerp(0.28, 0.72, Hash21(idI * 1.73 + 9.2));
        float iTime = timeSec * iRate + iPhase * 17.9;
        float iEp = fmod(floor(iTime), 4096.0);
        float iCyc = frac(iTime);
        float2 iKey = idI + float2(iEp * 13.7, iEp * 29.3);
        float ih1 = Hash21(iKey + 6.1);
        float ih2 = Hash21(iKey * 1.61 + 19.7);
        float iThresh = lerp(0.90, 0.58, saturate(impactAmt));
        float iActive = smoothstep(iThresh - 0.04, iThresh + 0.04, ih1);
        float iEnv = smoothstep(0.02, 0.09, iCyc) * (1.0 - smoothstep(0.45, 0.88, iCyc));
        if (iActive * iEnv > 0.001)
        {
            float2 iv = gvI - float2((ih1 - 0.5) * 0.54, (ih2 - 0.5) * 0.54);
            float rI = lerp(0.036, 0.084, frac(ih2 * 13.1)) * lerp(0.75, 1.0, iEnv);
            float dI = length(iv);
            float iKeep = iActive * iEnv * (1.0 - saturate(trailClear * 1.25));
            impDrop = smoothstep(rI, rI * 0.48, dI) * iKeep;
            impNorm = (iv / max(rI, 1e-4)) * impDrop * 0.36;
            impCaustic = smoothstep(rI * 0.35, rI * 0.94, dI)
                       * pow(smoothstep(0.01, -rI * 0.72, iv.y), 1.6)
                       * impDrop * 0.38;
        }
    }

    float intensity = smoothstep(0.0, 0.20, rainAmt);
    normalOff = (n1 + n2 * 0.84 + n3 * 0.68 + staticNorm + impNorm) * intensity;
    dropMask = saturate((m1 + m2 * 0.90 + m3 * 0.78 + staticDrop * 0.72 + impDrop * 0.58) * intensity);
    trailClear = saturate(trailClear * intensity);
    caustic = saturate((c1 + c2 * 0.88 + c3 * 0.76 + staticCaustic + impCaustic) * intensity);
    topShade = saturate((ts1 + ts2 * 0.85 + ts3 * 0.72) * intensity);
}

void EvaluateRainSill(
    float wx, float dyM, float timeSec, float rainAmt,
    out float2 sillNorm, out float sillMask, out float sillCaustic, out float sillTop)
{
    sillNorm = float2(0.0, 0.0);
    sillMask = 0.0;
    sillCaustic = 0.0;
    sillTop = 0.0;
    if (rainAmt <= 0.005) return;

    float fill = 0.55 + 0.45 * saturate(rainAmt);
    float baseShape = 0.0105
                    + 0.0032 * sin(wx * 8.5 + 0.6)
                    + 0.0018 * sin(wx * 19.0 + 2.1);
    float breathe = 0.90 + 0.10 * sin(timeSec * 0.28 + wx * 2.4);
    float micro = 0.0006 * sin(wx * 31.0 + timeSec * 0.38 + 1.1);
    float wave = (baseShape * breathe + micro) * fill;
    float dwave = ((0.0032 * 8.5 * cos(wx * 8.5 + 0.6) + 0.0018 * 19.0 * cos(wx * 19.0 + 2.1)) * breathe
                 + 0.0006 * 31.0 * cos(wx * 31.0 + timeSec * 0.38 + 1.1)) * fill;

    if (dyM >= -0.003 && dyM <= wave)
    {
        float hNorm = saturate(dyM / max(wave, 1e-4));
        float pool = smoothstep(-0.002, 0.0045, dyM) * smoothstep(wave, wave * 0.62, dyM);
        float topRidge = smoothstep(0.60, 0.92, hNorm) * smoothstep(1.0, 0.86, hNorm);
        float baseMod = 0.18 + 0.36 * saturate(0.5 + 0.5 * sin(wx * 13.7 + 1.2) * cos(wx * 5.3));
        float baseCaust = smoothstep(0.45, 0.08, hNorm) * baseMod;
        sillMask = pool;
        sillNorm = float2(-dwave * 4.5, (hNorm - 0.36) * 1.35) * pool;
        sillCaustic = saturate((topRidge * 0.72 + baseCaust) * pool);
        sillTop = smoothstep(0.55, 0.95, hNorm) * pool * 0.45;
    }

    if (dyM >= 0.0 && dyM <= wave + 0.032)
    {
        float bx = wx * 22.0;
        float cid = floor(bx);
        float gx = frac(bx) - 0.5;
        float ch = Hash21(float2(cid, 5.71));
        float ch2 = Hash21(float2(cid * 1.63, 19.2));
        if (ch > 0.36)
        {
            float cx = (ch2 - 0.5) * 0.45;
            float r = lerp(0.004, 0.011, ch2 * ch2) * fill;
            float cy = wave * 0.85 + r * 0.55 + frac(ch * 13.3) * 0.010;
            float2 bd = float2((gx - cx) / 22.0, dyM - cy);
            float bDist = length(bd);
            float bead = smoothstep(r, r * 0.48, bDist);
            float rimR = smoothstep(r * 0.35, r * 0.94, bDist);
            sillMask = max(sillMask, bead);
            sillNorm += (bd / max(r, 1e-4)) * bead * 0.80;
            sillCaustic = max(sillCaustic, rimR * pow(smoothstep(0.002, -r * 0.75, bd.y), 1.6) * bead * 0.85);
            sillTop = max(sillTop, rimR * smoothstep(-0.001, r * 0.75, bd.y) * bead * 0.55);
        }
    }

    float intensity = smoothstep(0.0, 0.20, rainAmt);
    sillNorm *= intensity;
    sillMask = saturate(sillMask * intensity);
    sillCaustic = saturate(sillCaustic * intensity);
    sillTop = saturate(sillTop * intensity);
}

void EvalPuddleRippleLayer(
    float2 worldXZ, float scale, float baseSpeed, float timeSec, float seed, float puddleMask,
    out float2 slope, out float glint)
{
    slope = float2(0.0, 0.0);
    glint = 0.0;
    float2 pCoord = worldXZ * scale + float2(seed * 2.13, seed * 1.37);
    float2 pid = floor(pCoord);
    float2 pgv = frac(pCoord) - 0.5;
    float ph = Hash21(pid + seed);
    float ph2 = Hash21(pid * 1.83 + seed + 19.4);

    float rTime = timeSec * baseSpeed * (0.65 + 0.70 * ph2) + ph * 11.3;
    float rCycle = floor(rTime);
    float rPhase = frac(rTime);
    float cHash1 = Hash21(pid + float2(rCycle * 17.13, seed * 3.7));
    float cHash2 = Hash21(pid * 1.37 + float2(rCycle * 29.41, seed * 5.1));
    float cKeep = step(0.38, cHash1);
    if (cKeep < 0.5) return;

    float2 rc = pgv - float2((cHash1 - 0.5) * 0.56, (cHash2 - 0.5) * 0.56);
    float rDist = length(rc);
    float ringR = 0.04 + rPhase * 0.40;
    float dr = (rDist - ringR) * 16.0;
    float env = (1.0 - rPhase) * (1.0 - rPhase) * smoothstep(0.0, 0.07, rPhase);
    float waveSlope = -dr * exp(-(dr * dr)) * env;
    float2 rDir = (rDist > 1e-4) ? (rc / rDist) : float2(0.0, 0.0);
    slope = rDir * waveSlope * 0.30 * puddleMask;
    float dirLit = saturate(dot(rDir, float2(-0.35, -0.94)) * 0.85 + 0.25);
    glint = saturate(max(0.0, waveSlope) * dirLit * 1.15) * puddleMask;
}

void EvaluateRainSillPuddle(
    float poolX, float depthBack, float timeSec, float rainAmt,
    out float2 rippleSlope, out float puddleMask, out float wetMargin, out float rippleRing)
{
    float fill = 0.55 + 0.45 * saturate(rainAmt);
    float reach = (0.068
                 + 0.018 * sin(poolX * 7.2 + 0.8)
                 + 0.010 * sin(poolX * 16.5 + 2.3)) * fill;
    puddleMask = smoothstep(-0.002, 0.006, depthBack) * smoothstep(reach, reach * 0.62, depthBack);
    wetMargin = smoothstep(-0.002, 0.005, depthBack) * smoothstep(reach + 0.024, reach * 0.70, depthBack);

    rippleSlope = float2(0.0, 0.0);
    rippleRing = 0.0;
    if (puddleMask > 0.005)
    {
        float2 s1, s2;
        float g1, g2;
        EvalPuddleRippleLayer(float2(poolX, depthBack), 11.5, 0.58, timeSec, 7.31, puddleMask, s1, g1);
        EvalPuddleRippleLayer(float2(poolX, depthBack), 17.5, 0.78, timeSec, 23.7, puddleMask, s2, g2);
        rippleSlope = s1 + s2 * 0.75 + float2(
            cos(poolX * 29.0 + timeSec * 0.42) * 0.025,
            sin(depthBack * 65.0 - timeSec * 0.36) * 0.025) * puddleMask;
        rippleRing = saturate(g1 + g2 * 0.85);
    }

    float intensity = smoothstep(0.0, 0.20, rainAmt);
    rippleSlope *= intensity;
    puddleMask *= intensity;
    wetMargin *= intensity;
    rippleRing *= intensity;
}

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

bool EvalTubeRange(float4 tex, bool neonTubes, bool hasMount, out float zBack, out float zFront)
{
    float solidThresh = neonTubes ? 0.86 : 0.50;
    if (tex.a < solidThresh)
    {
        zBack = 0.0;
        zFront = 0.0;
        return false;
    }

    if (neonTubes)
    {
        float round = smoothstep(0.86, 0.98, tex.a);
        float halfTube = lerp(0.16, 0.24, round);
        zBack = 0.76 - halfTube;
        zFront = 0.76 + halfTube;
        return true;
    }

    zBack = hasMount ? 0.46 : 0.0;
    zFront = 1.0;
    return true;
}

float4 SamplePanelTex(float2 pu, out bool outside)
{
    float2 uv = (float2(pu.x * 0.5 + 0.5, 0.5 - pu.y * 0.5) - 0.5) * Uv.xy + 0.5;
    outside = (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0);
    if (outside) return float4(0.0, 0.0, 0.0, 0.0);
    return Content.SampleLevel(LinearClamp, uv, 0);
}

float4 SampleContentAA(Texture2D tex, float2 uv, float2 dUvX, float2 dUvY)
{
    uint tw = 1, th = 1;
    tex.GetDimensions(tw, th);
    float2 texSz = float2((float)tw, (float)th);
    float foot = max(length(dUvX * texSz), length(dUvY * texSz));

    if (foot <= 1.25)
        return tex.SampleLevel(LinearClamp, uv, 0);

    if (foot <= 2.6)
    {
        float2 o1 = dUvX * 0.375 + dUvY * 0.125;
        float2 o2 = -dUvX * 0.125 + dUvY * 0.375;
        float4 t0 = tex.SampleLevel(LinearClamp, uv + o1, 0);
        float4 t1 = tex.SampleLevel(LinearClamp, uv - o1, 0);
        float4 t2 = tex.SampleLevel(LinearClamp, uv + o2, 0);
        float4 t3 = tex.SampleLevel(LinearClamp, uv - o2, 0);
        float3 rgbSum = t0.rgb * t0.a + t1.rgb * t1.a + t2.rgb * t2.a + t3.rgb * t3.a;
        float aSum = t0.a + t1.a + t2.a + t3.a;
        return float4(aSum > 1e-4 ? (rgbSum / aSum) : float3(0.0, 0.0, 0.0), aSum * 0.25);
    }

    float2 dx = dUvX;
    float2 dy = dUvY;
    if (foot > 10.0)
    {
        float sc = 10.0 / foot;
        dx *= sc;
        dy *= sc;
    }

    static const float kTap[4] = { -0.375, -0.125, 0.125, 0.375 };
    static const float kW[4]   = {  0.75,   1.25,  1.25,  0.75 };
    float3 rgbSum = float3(0.0, 0.0, 0.0);
    float aSum = 0.0;
    float wSum = 0.0;
    [unroll] for (int iy = 0; iy < 4; iy++)
    {
        [unroll] for (int ix = 0; ix < 4; ix++)
        {
            float w = kW[ix] * kW[iy];
            float4 s = tex.SampleLevel(LinearClamp, uv + dx * kTap[ix] + dy * kTap[iy], 0);
            rgbSum += s.rgb * (s.a * w);
            aSum += s.a * w;
            wSum += w;
        }
    }
    return float4(aSum > 1e-4 ? (rgbSum / aSum) : float3(0.0, 0.0, 0.0), aSum / wSum);
}

float3 ShadeGlassFrame(
    float3 hitPos, float3 frameN, float3 dir, float2 screenUv,
    float3 baseCol, bool isWood, float alongM, float acrossM,
    float miterDim, float pxSizeM)
{
    float3 litEnv = EvaluateDynamicLighting(hitPos, frameN, screenUv);
    float3 sceneSpec = EvaluateGlassSpecular(hitPos, frameN, dir);
    float3 V = -dir;
    float ndv = saturate(dot(frameN, V));
    float3 R = reflect(dir, frameN);
    float detailFade = 1.0 - smoothstep(0.004, 0.012, pxSizeM);

    if (isWood)
    {
        float gWarp = sin(alongM * 5.2 + acrossM * 22.0) * 0.45 + sin(alongM * 13.7 - acrossM * 9.0) * 0.25;
        float rings = sin((acrossM * 95.0 + gWarp * 3.8));
        float fibers = sin(acrossM * 260.0 + alongM * 3.5) * 0.5 + 0.5;
        float grain = (rings * 0.11 + (fibers - 0.5) * 0.07) * detailFade;
        float3 woodCol = saturate(baseCol * (1.0 + grain)) * miterDim;
        float fres = 0.04 + 0.18 * pow(1.0 - ndv, 4.0);
        float3 env = lerp(float3(0.05, 0.05, 0.055), float3(0.24, 0.24, 0.26), smoothstep(0.10, 0.85, R.y)) * litEnv;
        return saturate(woodCol * litEnv * 0.92 + fres * (env + sceneSpec * 0.45));
    }

    float brush = (sin(acrossM * 310.0 + sin(alongM * 8.0) * 0.6) * 0.045) * detailFade;
    float3 metalCol = saturate(baseCol * (1.0 + brush)) * miterDim;
    float luma = dot(metalCol, float3(0.2126, 0.7152, 0.0722));
    float metallic = lerp(0.55, 0.92, smoothstep(0.08, 0.55, luma));
    float gloss = lerp(0.32, 0.78, smoothstep(0.08, 0.55, luma));
    float3 F0 = lerp(float3(0.05, 0.05, 0.05), metalCol, metallic);
    float3 F = F0 + (1.0 - F0) * pow(1.0 - ndv, 4.0);

    float ceilBand = smoothstep(0.12, 0.85, R.y);
    float wallBand = 1.0 - abs(R.y);
    float3 envBase = lerp(float3(0.04, 0.045, 0.055), float3(0.40, 0.41, 0.44), ceilBand)
                   + float3(0.06, 0.065, 0.075) * wallBand * wallBand;
    float3 keyDir = normalize(float3(0.32, 0.72, 0.62));
    float keyGlint = pow(saturate(dot(R, keyDir)), lerp(10.0, 48.0, gloss)) * (0.24 + 0.42 * gloss);
    float3 envRefl = (envBase + keyGlint) * litEnv;
    float3 diff = metalCol * (1.0 - metallic * 0.82) * litEnv * 0.62;
    float3 refl = F * (envRefl + sceneSpec * (0.55 + 0.55 * gloss));
    return saturate(diff + refl);
}

float3 GradePanelRgb(float3 rgb, float3 hitPos, float3 hitN, float2 screenUv)
{
    rgb *= Flags2.y;
    rgb *= Tint.rgb;
    rgb = (rgb - 0.5) * Grade.x + 0.5;
    float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    rgb = lerp(luma.xxx, rgb, Grade.y);
    rgb = saturate(rgb);
    if ((Tint.w > 0.5 && Tint.w < 1.5) || Tint.w > 2.5)
        rgb = saturate(rgb * EvaluateDynamicLighting(hitPos, hitN, screenUv));
    return rgb;
}

void IntersectCylZ(float3 ro, float3 rd, float cx, float cy, float r, float z0, float z1, inout float bestT, inout float3 bestN)
{
    float ox = ro.x - cx;
    float oy = ro.y - cy;
    float a = rd.x * rd.x + rd.y * rd.y;
    if (a > 1e-7)
    {
        float b = ox * rd.x + oy * rd.y;
        float cc = ox * ox + oy * oy - r * r;
        float disc = b * b - a * cc;
        if (disc >= 0.0)
        {
            float sd = sqrt(disc);
            float tHit = (-b - sd) / a;
            if (tHit <= 0.0) tHit = (-b + sd) / a;
            if (tHit > 0.0 && tHit < bestT)
            {
                float hz = ro.z + rd.z * tHit;
                if (hz >= z0 && hz <= z1)
                {
                    bestT = tHit;
                    float3 hn = float3((ox + rd.x * tHit) / r, (oy + rd.y * tHit) / r, 0.0);
                    bestN = normalize(hn);
                }
            }
        }
    }

    if (abs(rd.z) > 1e-6)
    {
        float tCap = (z1 - ro.z) / rd.z;
        if (tCap > 0.0 && tCap < bestT)
        {
            float dx = ox + rd.x * tCap;
            float dy = oy + rd.y * tCap;
            if (dx * dx + dy * dy <= r * r)
            {
                bestT = tCap;
                bestN = float3(0.0, 0.0, 1.0);
            }
        }
        float tBack = (z0 - ro.z) / rd.z;
        if (tBack > 0.0 && tBack < bestT)
        {
            float dx = ox + rd.x * tBack;
            float dy = oy + rd.y * tBack;
            if (dx * dx + dy * dy <= r * r)
            {
                bestT = tBack;
                bestN = float3(0.0, 0.0, -1.0);
            }
        }
    }
}

void IntersectCylX(float3 ro, float3 rd, float x0, float x1, float cy, float cz, float r, inout float bestT, inout float3 bestN)
{
    float oy = ro.y - cy;
    float oz = ro.z - cz;
    float a = rd.y * rd.y + rd.z * rd.z;
    if (a > 1e-7)
    {
        float b = oy * rd.y + oz * rd.z;
        float cc = oy * oy + oz * oz - r * r;
        float disc = b * b - a * cc;
        if (disc >= 0.0)
        {
            float sd = sqrt(disc);
            float tHit = (-b - sd) / a;
            if (tHit <= 0.0) tHit = (-b + sd) / a;
            if (tHit > 0.0 && tHit < bestT)
            {
                float hx = ro.x + rd.x * tHit;
                if (hx >= x0 && hx <= x1)
                {
                    bestT = tHit;
                    float3 hn = float3(0.0, (oy + rd.y * tHit) / r, (oz + rd.z * tHit) / r);
                    bestN = normalize(hn);
                }
            }
        }
    }

    if (abs(rd.x) > 1e-6)
    {
        float tL = (x0 - ro.x) / rd.x;
        if (tL > 0.0 && tL < bestT)
        {
            float dy = oy + rd.y * tL;
            float dz = oz + rd.z * tL;
            if (dy * dy + dz * dz <= r * r)
            {
                bestT = tL;
                bestN = float3(-1.0, 0.0, 0.0);
            }
        }
        float tR = (x1 - ro.x) / rd.x;
        if (tR > 0.0 && tR < bestT)
        {
            float dy = oy + rd.y * tR;
            float dz = oz + rd.z * tR;
            if (dy * dy + dz * dz <= r * r)
            {
                bestT = tR;
                bestN = float3(1.0, 0.0, 0.0);
            }
        }
    }
}

void IntersectCylY(float3 ro, float3 rd, float cx, float y0, float y1, float cz, float r, inout float bestT, inout float3 bestN)
{
    float ox = ro.x - cx;
    float oz = ro.z - cz;
    float a = rd.x * rd.x + rd.z * rd.z;
    if (a > 1e-7)
    {
        float b = ox * rd.x + oz * rd.z;
        float cc = ox * ox + oz * oz - r * r;
        float disc = b * b - a * cc;
        if (disc >= 0.0)
        {
            float sd = sqrt(disc);
            float tHit = (-b - sd) / a;
            if (tHit <= 0.0) tHit = (-b + sd) / a;
            if (tHit > 0.0 && tHit < bestT)
            {
                float hy = ro.y + rd.y * tHit;
                if (hy >= y0 && hy <= y1)
                {
                    bestT = tHit;
                    float3 hn = float3((ox + rd.x * tHit) / r, 0.0, (oz + rd.z * tHit) / r);
                    bestN = normalize(hn);
                }
            }
        }
    }

    if (abs(rd.y) > 1e-6)
    {
        float tB = (y0 - ro.y) / rd.y;
        if (tB > 0.0 && tB < bestT)
        {
            float dx = ox + rd.x * tB;
            float dz = oz + rd.z * tB;
            if (dx * dx + dz * dz <= r * r)
            {
                bestT = tB;
                bestN = float3(0.0, -1.0, 0.0);
            }
        }
        float tT = (y1 - ro.y) / rd.y;
        if (tT > 0.0 && tT < bestT)
        {
            float dx = ox + rd.x * tT;
            float dz = oz + rd.z * tT;
            if (dx * dx + dz * dz <= r * r)
            {
                bestT = tT;
                bestN = float3(0.0, 1.0, 0.0);
            }
        }
    }
}

bool IntersectBoxLocal(float3 ro, float3 rd, float3 bMin, float3 bMax, out float tEnter, out float tExit, out float3 enterN)
{
    tEnter = -1e30;
    tExit = 1e30;
    enterN = float3(0.0, 0.0, 1.0);
    float3 bCenter = (bMin + bMax) * 0.5;
    float3 bHalf = (bMax - bMin) * 0.5;

    [unroll] for (int k = 0; k < 3; k++)
    {
        float e = (k == 0 ? bCenter.x : (k == 1 ? bCenter.y : bCenter.z))
                - (k == 0 ? ro.x      : (k == 1 ? ro.y      : ro.z));
        float f = (k == 0 ? rd.x      : (k == 1 ? rd.y      : rd.z));
        float h = (k == 0 ? bHalf.x   : (k == 1 ? bHalf.y   : bHalf.z));

        if (abs(f) > 1e-6)
        {
            float t1 = (e - h) / f;
            float t2 = (e + h) / f;
            float sgn = -1.0;
            if (t1 > t2) { float sw = t1; t1 = t2; t2 = sw; sgn = 1.0; }
            if (t1 > tEnter)
            {
                tEnter = t1;
                enterN = (k == 0) ? float3(sgn, 0.0, 0.0)
                       : (k == 1) ? float3(0.0, sgn, 0.0)
                                  : float3(0.0, 0.0, sgn);
            }
            if (t2 < tExit) tExit = t2;
            if (tEnter > tExit) return false;
        }
        else if (-e - h > 0.0 || -e + h < 0.0)
        {
            return false;
        }
    }

    return tExit > 0.0;
}

bool EvaluateMount(
    int mountMode,
    float3 ro, float3 rd,
    float lx, float ly, float baseHalfT, float slabHalfT,
    float3 nx, float3 ny, float3 n,
    float3 dir, float2 screenUv,
    out float mT, out float4 mCol, out float3 mNorm)
{
    mT = 1e30;
    mCol = float4(0.0, 0.0, 0.0, 0.0);
    mNorm = n;

    float baseThick = 2.0 * baseHalfT;
    float tubeBackZ = slabHalfT - baseThick;
    float wallZ = -slabHalfT;

    float invUx = 1.0 / max(Uv.x, 1e-4);
    float invUy = 1.0 / max(Uv.y, 1e-4);
    float bMinX = clamp(((MountBounds.x - 0.5) * invUx) * 2.0, -1.0, 1.0);
    float bMaxX = clamp(((MountBounds.z - 0.5) * invUx) * 2.0, -1.0, 1.0);
    float bMinY = clamp(((0.5 - MountBounds.w) * invUy) * 2.0, -1.0, 1.0);
    float bMaxY = clamp(((0.5 - MountBounds.y) * invUy) * 2.0, -1.0, 1.0);
    if (bMaxX <= bMinX || bMaxY <= bMinY)
    {
        bMinX = -1.0; bMaxX = 1.0; bMinY = -1.0; bMaxY = 1.0;
    }

    float midX = (bMinX + bMaxX) * 0.5 * lx;
    float midY = (bMinY + bMaxY) * 0.5 * ly;
    float halfSpanX = max((bMaxX - bMinX) * 0.5 * lx, 0.04);
    float halfSpanY = max((bMaxY - bMinY) * 0.5 * ly, 0.04);

    float mountW = clamp(MountParams.x, 0.15, 1.15);
    float mountH = clamp(MountParams.y, 0.15, 1.15);
    float angleRad = clamp(MountParams.z, -1.5707963, 1.5707963);
    int rungCount = clamp((int)round(MountParams.w), 0, 6);

    if (mountMode == 1)
    {
        float boxHalfW = max(halfSpanX * mountW, 0.03);
        float boxHalfH = max(halfSpanY * mountH, 0.03);
        float cA = cos(angleRad);
        float sA = sin(angleRad);
        float railHalfLen = sqrt((boxHalfW * cA) * (boxHalfW * cA) + (boxHalfH * sA) * (boxHalfH * sA));
        float rungHalfSpan = sqrt((boxHalfW * sA) * (boxHalfW * sA) + (boxHalfH * cA) * (boxHalfH * cA));
        float railSpread = max(rungHalfSpan * 0.72, 0.025);

        float extX = railHalfLen * abs(cA) + railSpread * abs(sA);
        float extY = railHalfLen * abs(sA) + railSpread * abs(cA);
        float availX = max(lx * 0.98 - abs(midX), 0.02);
        float availY = max(ly * 0.98 - abs(midY), 0.02);
        float fitScale = min(1.0, min(availX / max(extX, 1e-4), availY / max(extY, 1e-4)));
        railHalfLen *= fitScale;
        railSpread *= fitScale;

        float2 dRo = ro.xy - float2(midX, midY);
        float3 mRo = float3(dRo.x * cA + dRo.y * sA, -dRo.x * sA + dRo.y * cA, ro.z);
        float3 mRd = float3(rd.x * cA + rd.y * sA, -rd.x * sA + rd.y * cA, rd.z);

        float rz = tubeBackZ + baseThick * 0.34;
        float rBar = clamp(min(baseHalfT * 0.28, max(min(halfSpanX, halfSpanY), 0.08) * 0.065), 0.004, 0.014);
        float rPost = rBar * 0.82;
        float rVert = rBar * 0.85;
        float postX = railHalfLen * 0.68;

        float bestT = 1e30;
        float3 bestN = float3(0.0, 0.0, 1.0);
        IntersectCylX(mRo, mRd, -railHalfLen, railHalfLen,  railSpread, rz, rBar, bestT, bestN);
        IntersectCylX(mRo, mRd, -railHalfLen, railHalfLen, -railSpread, rz, rBar, bestT, bestN);
        float rungSpan = railHalfLen * 0.72;
        [loop] for (int ri = 0; ri < rungCount; ri++)
        {
            float rx = (rungCount == 1) ? 0.0 : lerp(-rungSpan, rungSpan, (float)ri / (float)(rungCount - 1));
            IntersectCylY(mRo, mRd, rx, -railSpread, railSpread, rz, rVert, bestT, bestN);
        }
        IntersectCylZ(mRo, mRd, -postX,  railSpread, rPost, wallZ, rz, bestT, bestN);
        IntersectCylZ(mRo, mRd,  postX,  railSpread, rPost, wallZ, rz, bestT, bestN);
        IntersectCylZ(mRo, mRd, -postX, -railSpread, rPost, wallZ, rz, bestT, bestN);
        IntersectCylZ(mRo, mRd,  postX, -railSpread, rPost, wallZ, rz, bestT, bestN);

        if (bestT >= 1e29) return false;

        mT = bestT;
        float3 panelN = float3(bestN.x * cA - bestN.y * sA, bestN.x * sA + bestN.y * cA, bestN.z);
        mNorm = normalize(nx * panelN.x + ny * panelN.y + n * panelN.z);
        float3 mHit = CamPos.xyz + dir * mT;
        float3 hitLocal = ro + rd * mT;
        float3 lit = EvaluateDynamicLighting(mHit, mNorm, screenUv);
        float3 specH = normalize(-dir + float3(0.15, 0.65, 0.15));
        float spec = pow(saturate(dot(mNorm, specH)), 18.0) * 0.42;

        bool outM;
        float4 neonTex = SamplePanelTex(float2(hitLocal.x / max(lx, 1e-4), hitLocal.y / max(ly, 1e-4)), outM);
        float3 bounce = (!outM ? neonTex.rgb * neonTex.a : 0.0.xxx) * (0.28 + 0.22 * saturate(dot(mNorm, n)));

        float3 steel = float3(0.24, 0.26, 0.30) * lit + spec.xxx + bounce;
        mCol = float4(saturate(steel), 1.0);
        return true;
    }

    if (mountMode == 2)
    {
        float sheetHalfW = clamp(halfSpanX * mountW, 0.03, lx * 0.99);
        float sheetHalfH = clamp(halfSpanY * mountH, 0.03, ly * 0.99);
        float sz0 = tubeBackZ + baseThick * 0.16;
        float sz1 = tubeBackZ + baseThick * 0.34;
        float boltX = max(sheetHalfW - 0.035, sheetHalfW * 0.72);
        float boltY = max(sheetHalfH - 0.035, sheetHalfH * 0.72);
        float boltZ1 = tubeBackZ + baseThick * 0.42;
        float rBolt = clamp(min(baseHalfT * 0.30, min(sheetHalfW, sheetHalfH) * 0.09), 0.005, 0.015);

        float boltT = 1e30;
        float3 boltN = float3(0.0, 0.0, 1.0);
        IntersectCylZ(ro, rd, midX - boltX, midY + boltY, rBolt, wallZ, boltZ1, boltT, boltN);
        IntersectCylZ(ro, rd, midX + boltX, midY + boltY, rBolt, wallZ, boltZ1, boltT, boltN);
        IntersectCylZ(ro, rd, midX - boltX, midY - boltY, rBolt, wallZ, boltZ1, boltT, boltN);
        IntersectCylZ(ro, rd, midX + boltX, midY - boltY, rBolt, wallZ, boltZ1, boltT, boltN);

        float sEnter, sExit;
        float3 sNorm;
        bool hitSheet = IntersectBoxLocal(
            ro, rd,
            float3(midX - sheetHalfW, midY - sheetHalfH, sz0),
            float3(midX + sheetHalfW, midY + sheetHalfH, sz1),
            sEnter, sExit, sNorm);
        float sheetT = (hitSheet && sEnter > 0.0) ? sEnter : 1e30;

        if (boltT >= 1e29 && sheetT >= 1e29) return false;

        if (boltT < sheetT)
        {
            mT = boltT;
            mNorm = normalize(nx * boltN.x + ny * boltN.y + n * boltN.z);
            float3 mHit = CamPos.xyz + dir * mT;
            float3 lit = EvaluateDynamicLighting(mHit, mNorm, screenUv);
            float3 specH = normalize(-dir + float3(0.15, 0.65, 0.15));
            float spec = pow(saturate(dot(mNorm, specH)), 22.0) * 0.55;
            mCol = float4(saturate(float3(0.45, 0.48, 0.52) * lit + spec.xxx), 1.0);
            return true;
        }

        mT = sheetT;
        mNorm = normalize(nx * sNorm.x + ny * sNorm.y + n * sNorm.z);
        float3 hitLocal = ro + rd * mT;
        bool outM;
        float4 neonTex = SamplePanelTex(float2(hitLocal.x / max(lx, 1e-4), hitLocal.y / max(ly, 1e-4)), outM);
        float3 neonTint = !outM ? (neonTex.rgb * neonTex.a) : 0.0.xxx;

        if (abs(sNorm.z) < 0.5)
        {
            float3 edgeCol = float3(0.58, 0.68, 0.78) * 0.65 + neonTint * 0.85;
            mCol = float4(saturate(edgeCol), 0.58);
        }
        else
        {
            float fresnel = pow(1.0 - abs(dot(mNorm, -dir)), 3.0);
            float edgeDist = min(sheetHalfW - abs(hitLocal.x - midX), sheetHalfH - abs(hitLocal.y - midY));
            float rimBand = 1.0 - smoothstep(0.0, 0.012, edgeDist);
            float alpha = saturate(0.10 + 0.20 * fresnel + 0.28 * rimBand);
            float3 glass = lerp(float3(0.76, 0.84, 0.94) * (0.26 + 0.45 * fresnel), float3(0.84, 0.92, 1.0), rimBand * 0.65) + neonTint * 0.18;
            mCol = float4(saturate(glass), alpha);
        }
        return true;
    }

    return false;
}

float4 PSMain(VSOut i) : SV_Target
{
    // Rebuild the camera ray by unprojecting at mid-depth. Mid-depth so it comes out the
    // same whether or not the game uses reversed depth.
    float2 ndc = float2(i.uv.x * 2.0 - 1.0, 1.0 - i.uv.y * 2.0);
    float4 p = mul(float4(ndc, 0.5, 1.0), InvViewProj);
    p /= p.w;
    float3 dir = normalize(p.xyz - CamPos.xyz);
    float3 dDirX = ddx(dir);
    float3 dDirY = ddy(dir);

    float3 ax = AxisX.xyz;
    float3 ay = AxisY.xyz;
    float3 n  = normalize(cross(ax, ay));

    float halfT = Uv.z;
    float u, v, t;
    int axis = 2;
    bool onFace = true;
    bool hasExtruded = false;
    float4 extrudedCol = float4(0.0, 0.0, 0.0, 0.0);
    float3 hitNormal = n;
    float3 surfNx = normalize(ax);
    float curveRad = Curve.x;
    bool isCurved = (abs(curveRad) > 0.005) && !(AxisX.w >= 0.5 && Grade.w < 2.5);

    if (isCurved)
    {
        float lx = max(length(ax), 1e-4);
        float ly = max(length(ay), 1e-4);
        float3 nx = ax / lx;
        float3 ny = ay / ly;
        float absPhi = min(abs(curveRad), 3.14159265);
        float halfPhi = absPhi * 0.5;
        float sgn = (curveRad >= 0.0) ? 1.0 : -1.0;
        float R = (2.0 * lx) / absPhi;
        float cz = sgn * R;

        float3 relCam = CamPos.xyz - Center.xyz;
        float3 ro = float3(dot(relCam, nx), dot(relCam, ny), dot(relCam, n));
        float3 rd = float3(dot(dir, nx), dot(dir, ny), dot(dir, n));

        if (halfT < 0.0005)
        {
            float ox = ro.x;
            float oz = ro.z - cz;
            float qa = rd.x * rd.x + rd.z * rd.z;
            if (qa < 1e-8) discard;
            float qb = ox * rd.x + oz * rd.z;
            float qc = ox * ox + oz * oz - R * R;
            float disc = qb * qb - qa * qc;
            if (disc < 0.0) discard;
            float sd = sqrt(disc);
            float t0 = (-qb - sd) / qa;
            float t1 = (-qb + sd) / qa;

            bool found = false;
            t = 0.0;
            u = 0.0;
            v = 0.0;
            [unroll] for (int ri = 0; ri < 2; ri++)
            {
                if (!found)
                {
                    float tc = (ri == 0) ? t0 : t1;
                    if (tc > 0.0)
                    {
                        float hx = ro.x + rd.x * tc;
                        float hy = ro.y + rd.y * tc;
                        float hz = ro.z + rd.z * tc;
                        float theta = atan2(hx, sgn * (cz - hz));
                        if (abs(hy) <= ly && abs(theta) <= halfPhi)
                        {
                            t = tc;
                            u = theta / halfPhi;
                            v = hy / ly;
                            float ct = cos(theta);
                            float st = sin(theta);
                            hitNormal = normalize(nx * (-sgn * st) + n * ct);
                            surfNx = normalize(nx * ct + n * (sgn * st));
                            onFace = true;
                            axis = 2;
                            found = true;
                        }
                    }
                }
            }
            if (!found) discard;
        }
        else
        {
            float thick = 2.0 * halfT;
            float rFront = R;
            float rBack = (sgn > 0.0) ? (R + thick) : max(R - thick, 0.02);
            float rMin = min(rFront, rBack);
            float rMax = max(rFront, rBack);

            float bestT = 1e30;
            int bestAxis = 2;
            bool bestOnFace = false;
            float bestU = 0.0;
            float bestV = 0.0;
            float3 bestNorm = n;
            float3 bestTanX = nx;

            float ox = ro.x;
            float oz = ro.z - cz;
            float qa = rd.x * rd.x + rd.z * rd.z;
            if (qa >= 1e-8)
            {
                float qb = ox * rd.x + oz * rd.z;
                [unroll] for (int ci = 0; ci < 2; ci++)
                {
                    float rc = (ci == 0) ? rFront : rBack;
                    float qc = ox * ox + oz * oz - rc * rc;
                    float disc = qb * qb - qa * qc;
                    if (disc >= 0.0)
                    {
                        float sd = sqrt(disc);
                        float t0 = (-qb - sd) / qa;
                        float t1 = (-qb + sd) / qa;
                        [unroll] for (int ri = 0; ri < 2; ri++)
                        {
                            float tc = (ri == 0) ? t0 : t1;
                            if (tc > 0.0 && tc < bestT)
                            {
                                float hx = ro.x + rd.x * tc;
                                float hy = ro.y + rd.y * tc;
                                float hz = ro.z + rd.z * tc;
                                float theta = atan2(hx, sgn * (cz - hz));
                                if (abs(hy) <= ly && abs(theta) <= halfPhi)
                                {
                                    float ct = cos(theta);
                                    float st = sin(theta);
                                    float3 fN = normalize(nx * (-sgn * st) + n * ct);
                                    bestT = tc;
                                    bestAxis = 2;
                                    bestOnFace = (ci == 0);
                                    bestU = theta / halfPhi;
                                    bestV = hy / ly;
                                    bestNorm = (ci == 0) ? fN : -fN;
                                    bestTanX = normalize(nx * ct + n * (sgn * st));
                                }
                            }
                        }
                    }
                }
            }

            if (abs(rd.y) > 1e-6)
            {
                [unroll] for (int yi = 0; yi < 2; yi++)
                {
                    float capY = (yi == 0) ? ly : -ly;
                    float tCap = (capY - ro.y) / rd.y;
                    if (tCap > 0.0 && tCap < bestT)
                    {
                        float hx = ro.x + rd.x * tCap;
                        float hz = ro.z + rd.z * tCap;
                        float rHit = length(float2(hx, hz - cz));
                        float theta = atan2(hx, sgn * (cz - hz));
                        if (rHit >= rMin && rHit <= rMax && abs(theta) <= halfPhi)
                        {
                            bestT = tCap;
                            bestAxis = 1;
                            bestOnFace = false;
                            bestU = theta / halfPhi;
                            bestV = capY / ly;
                            bestNorm = (yi == 0) ? ny : -ny;
                            bestTanX = nx;
                        }
                    }
                }
            }

            float ch = cos(halfPhi);
            float sh = sin(halfPhi);
            [unroll] for (int si = 0; si < 2; si++)
            {
                float sideSign = (si == 0) ? -1.0 : 1.0;
                float3 capN = float3(sideSign * ch, 0.0, sgn * sh);
                float3 radDir = float3(sideSign * sh, 0.0, -sgn * ch);
                float denom = rd.x * capN.x + rd.z * capN.z;
                if (abs(denom) > 1e-6)
                {
                    float tCap = -(ro.x * capN.x + (ro.z - cz) * capN.z) / denom;
                    if (tCap > 0.0 && tCap < bestT)
                    {
                        float hx = ro.x + rd.x * tCap;
                        float hy = ro.y + rd.y * tCap;
                        float hz = ro.z + rd.z * tCap;
                        float rAlong = hx * radDir.x + (hz - cz) * radDir.z;
                        if (abs(hy) <= ly && rAlong >= rMin && rAlong <= rMax)
                        {
                            bestT = tCap;
                            bestAxis = 0;
                            bestOnFace = false;
                            bestU = sideSign;
                            bestV = hy / ly;
                            bestNorm = normalize(nx * capN.x + n * capN.z);
                            bestTanX = nx;
                        }
                    }
                }
            }

            if (bestT >= 1e29) discard;
            t = bestT;
            axis = bestAxis;
            onFace = bestOnFace;
            u = bestU;
            v = bestV;
            hitNormal = bestNorm;
            surfNx = bestTanX;
        }
    }
    else if (halfT < 0.0005)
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
        float extraStandoff = (AxisX.w >= 0.5 && AxisY.w >= 0.5 && Grade.w < 2.5) ? max(Uv.w, 0.0) : 0.0;
        float slabHalfT = halfT + extraStandoff * 0.5;
        float3 c  = Center.xyz - n * slabHalfT;

        float tmin = -1e30, tmax = 1e30;

        [unroll] for (int axisIdx = 0; axisIdx < 3; axisIdx++)
        {
            float3 a = (axisIdx == 0) ? nx : ((axisIdx == 1) ? ny : n);
            float  h = (axisIdx == 0) ? lx : ((axisIdx == 1) ? ly : slabHalfT);

            float e = dot(a, c - CamPos.xyz);
            float f = dot(a, dir);

            if (abs(f) > 1e-6)
            {
                float t1 = (e + h) / f;
                float t2 = (e - h) / f;
                if (t1 > t2) { float sw = t1; t1 = t2; t2 = sw; }
                if (t1 > tmin) { tmin = t1; axis = axisIdx; }
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) discard;
            }
            else if (-e - h > 0.0 || -e + h < 0.0) discard;
        }

        if (AxisX.w >= 0.5 && Grade.w < 2.5)
        {
            float tStart = max(tmin, 0.0);
            float tEnd = tmax;
            if (tEnd <= tStart) discard;

            bool neonTubes  = (AxisX.w >= 1.5);
            int mountMode   = (int)round(AxisY.w);
            bool hasMount   = (mountMode > 0);
            float baseThick = 2.0 * halfT;
            float tubeBackZ = slabHalfT - baseThick;

            float zS = dot((CamPos.xyz + dir * tStart) - c, n);
            float zE = dot((CamPos.xyz + dir * tEnd) - c, n);
            float tTubeStart = tStart;
            float tTubeEnd = tEnd;
            bool hasTubeBand = (zS >= tubeBackZ - 1e-4) || (zE >= tubeBackZ - 1e-4);
            if (hasTubeBand)
            {
                if (zS < tubeBackZ)
                    tTubeStart = lerp(tStart, tEnd, saturate((tubeBackZ - zS) / max(zE - zS, 1e-5)));
                if (zE < tubeBackZ)
                    tTubeEnd = lerp(tStart, tEnd, saturate((zS - tubeBackZ) / max(zS - zE, 1e-5)));
                hasTubeBand = (tTubeEnd > tTubeStart);
            }

            bool hasTubeLayer = false;
            float tubeT = 1e30;
            float2 tubeUv = float2(0.0, 0.0);
            float3 tubeNorm = n;
            float4 tubeCol = float4(0.0, 0.0, 0.0, 0.0);

            if (hasTubeBand)
            {
                float3 locStart = (CamPos.xyz + dir * tTubeStart) - c;
                float3 locEnd   = (CamPos.xyz + dir * tTubeEnd)   - c;
                float3 pStart   = float3(dot(locStart, nx) / lx, dot(locStart, ny) / ly, (dot(locStart, n) - tubeBackZ) / max(baseThick, 1e-4));
                float3 pEnd     = float3(dot(locEnd,   nx) / lx, dot(locEnd,   ny) / ly, (dot(locEnd,   n) - tubeBackZ) / max(baseThick, 1e-4));

                bool solidHit = false;
                float hitFrac = 0.0;
                float marchInvSteps = 0.04;
                float3 hitP = pStart;
                float4 hitTex = float4(0.0, 0.0, 0.0, 0.0);
                float hitZBack = 0.0;
                float hitZFront = 1.0;

                bool out0;
                float4 tex0 = SamplePanelTex(pStart.xy, out0);
                float zb0, zf0;
                if (!out0 && EvalTubeRange(tex0, neonTubes, hasMount, zb0, zf0) && pStart.z >= zb0 - 1e-4 && pStart.z <= zf0 + 1e-4)
                {
                    solidHit = true;
                    hitFrac = 0.0;
                    hitP = pStart;
                    hitTex = tex0;
                    hitZBack = zb0;
                    hitZFront = zf0;
                }
                else
                {
                    float2 duv = (pEnd.xy - pStart.xy) * 0.5 * Uv.xy;
                    int steps = clamp((int)ceil(length(duv) * 1600.0), 16, 64);
                    float invSteps = 1.0 / (float)steps;
                    marchInvSteps = invSteps;
                    float prevFrac = 0.0;
                    [loop] for (int stepIdx = 1; stepIdx <= steps; stepIdx++)
                    {
                        float frac = (float)stepIdx * invSteps;
                        float3 sp = lerp(pStart, pEnd, frac);
                        bool sout;
                        float4 stex = SamplePanelTex(sp.xy, sout);
                        float szb, szf;
                        if (!sout && EvalTubeRange(stex, neonTubes, hasMount, szb, szf) && sp.z >= szb - 1e-4 && sp.z <= szf + 1e-4)
                        {
                            float lo = prevFrac;
                            float hi = frac;
                            hitP = sp;
                            hitTex = stex;
                            hitZBack = szb;
                            hitZFront = szf;
                            [unroll] for (int bStep = 0; bStep < 4; bStep++)
                            {
                                float mid = (lo + hi) * 0.5;
                                float3 mp = lerp(pStart, pEnd, mid);
                                bool mout;
                                float4 mtex = SamplePanelTex(mp.xy, mout);
                                float mzb, mzf;
                                if (!mout && EvalTubeRange(mtex, neonTubes, hasMount, mzb, mzf) && mp.z >= mzb - 1e-4 && mp.z <= mzf + 1e-4)
                                {
                                    hi = mid;
                                    hitP = mp;
                                    hitTex = mtex;
                                    hitZBack = mzb;
                                    hitZFront = mzf;
                                }
                                else
                                {
                                    lo = mid;
                                }
                            }
                            hitFrac = hi;
                            solidHit = true;
                            break;
                        }
                        prevFrac = frac;
                    }
                }

                float4 haloTex = float4(0.0, 0.0, 0.0, 0.0);
                float haloA = 0.0;
                float haloFrac = 0.0;
                float3 haloP = pStart;
                bool hasHaloPlane = false;
                float haloZ = neonTubes ? 0.76 : (hasMount ? 0.72 : 0.50);
                float dz = pEnd.z - pStart.z;
                if (abs(dz) > 1e-5)
                {
                    float hf = (haloZ - pStart.z) / dz;
                    if (hf >= 0.0 && hf <= 1.0)
                    {
                        float3 hp = lerp(pStart, pEnd, hf);
                        if (abs(hp.x) <= 1.0 && abs(hp.y) <= 1.0)
                        {
                            bool hout;
                            haloTex = SamplePanelTex(hp.xy, hout);
                            if (!hout)
                            {
                                hasHaloPlane = true;
                                haloFrac = hf;
                                haloP = hp;
                                haloA = neonTubes
                                    ? (haloTex.a * smoothstep(0.96, 0.84, haloTex.a))
                                    : (haloTex.a * smoothstep(0.58, 0.44, haloTex.a));
                            }
                        }
                    }
                }

                if (solidHit)
                {
                    tubeT = lerp(tTubeStart, tTubeEnd, hitFrac);
                    tubeUv = hitP.xy;
                    if (neonTubes && hitTex.a < 0.96)
                    {
                        float innerFrac = min(1.0, hitFrac + max(marchInvSteps * 0.75, 0.02));
                        float3 innerP = lerp(pStart, pEnd, innerFrac);
                        bool innerOut;
                        float4 innerTex = SamplePanelTex(innerP.xy, innerOut);
                        if (!innerOut && innerTex.a > hitTex.a)
                        {
                            float pull = saturate((innerTex.a - hitTex.a) / max(1.0 - hitTex.a, 0.05));
                            hitTex.rgb = lerp(hitTex.rgb, innerTex.rgb, pull);
                        }
                    }

                    bool isSideWall = (hitFrac > 0.001) && (hitP.z < hitZFront - 0.015) && (hitP.z > hitZBack + 0.01);
                    tubeNorm = isSideWall
                        ? normalize(lerp(n, -dir, 0.55))
                        : ((hitP.z <= hitZBack + 0.02 && hitFrac > 0.001) ? -n : n);

                    float3 solidRgb = GradePanelRgb(hitTex.rgb, CamPos.xyz + dir * tubeT, tubeNorm, i.uv);
                    if (isSideWall)
                    {
                        float midSpan = max(hitZFront - hitZBack, 0.05);
                        float along = saturate((hitP.z - hitZBack) / midSpan);
                        float sideShade = neonTubes
                            ? lerp(0.84, 1.00, along)
                            : lerp(0.52, 0.84, along);
                        solidRgb *= sideShade;
                    }

                    float solidA = (neonTubes || isSideWall || hitFrac > 0.001)
                        ? 1.0
                        : saturate((hitTex.a - 0.44) / 0.12);

                    if (hasHaloPlane && haloA > 0.002)
                    {
                        float3 haloRgb = GradePanelRgb(haloTex.rgb, CamPos.xyz + dir * lerp(tTubeStart, tTubeEnd, haloFrac), n, i.uv);
                        float outA = solidA + haloA * (1.0 - solidA);
                        float3 outRgb = (outA > 1e-4)
                            ? ((solidRgb * solidA + haloRgb * haloA * (1.0 - solidA)) / outA)
                            : solidRgb;
                        tubeCol = float4(outRgb, outA);
                    }
                    else
                    {
                        tubeCol = float4(solidRgb, solidA);
                    }
                    hasTubeLayer = tubeCol.a > 0.002;
                }
                else if (hasHaloPlane && haloA > 0.002)
                {
                    tubeT = lerp(tTubeStart, tTubeEnd, haloFrac);
                    tubeUv = haloP.xy;
                    tubeNorm = n;
                    float3 haloRgb = GradePanelRgb(haloTex.rgb, CamPos.xyz + dir * tubeT, n, i.uv);
                    tubeCol = float4(haloRgb, haloA);
                    hasTubeLayer = true;
                }
            }

            bool mountHit = false;
            float mT = 1e30;
            float4 mCol = float4(0.0, 0.0, 0.0, 0.0);
            float3 mNorm = n;
            if (hasMount)
            {
                float3 roLoc = float3(dot(CamPos.xyz - c, nx), dot(CamPos.xyz - c, ny), dot(CamPos.xyz - c, n));
                float3 rdLoc = float3(dot(dir, nx), dot(dir, ny), dot(dir, n));
                mountHit = EvaluateMount(mountMode, roLoc, rdLoc, lx, ly, halfT, slabHalfT, nx, ny, n, dir, i.uv, mT, mCol, mNorm);
            }

            if (!hasTubeLayer && !mountHit) discard;

            if (hasTubeLayer && mountHit)
            {
                if (mT < tubeT)
                {
                    t = mT;
                    float3 mLocal = (CamPos.xyz + dir * t) - c;
                    u = dot(mLocal, nx) / lx;
                    v = dot(mLocal, ny) / ly;
                    hitNormal = mNorm;
                    float outA = mCol.a + tubeCol.a * (1.0 - mCol.a);
                    float3 outRgb = (outA > 1e-4)
                        ? ((mCol.rgb * mCol.a + tubeCol.rgb * tubeCol.a * (1.0 - mCol.a)) / outA)
                        : mCol.rgb;
                    extrudedCol = float4(outRgb, outA);
                }
                else
                {
                    t = tubeT;
                    u = tubeUv.x;
                    v = tubeUv.y;
                    hitNormal = tubeNorm;
                    float outA = tubeCol.a + mCol.a * (1.0 - tubeCol.a);
                    float3 outRgb = (outA > 1e-4)
                        ? ((tubeCol.rgb * tubeCol.a + mCol.rgb * mCol.a * (1.0 - tubeCol.a)) / outA)
                        : tubeCol.rgb;
                    extrudedCol = float4(outRgb, outA);
                }
            }
            else if (hasTubeLayer)
            {
                t = tubeT;
                u = tubeUv.x;
                v = tubeUv.y;
                hitNormal = tubeNorm;
                extrudedCol = tubeCol;
            }
            else
            {
                t = mT;
                float3 mLocal = (CamPos.xyz + dir * t) - c;
                u = dot(mLocal, nx) / lx;
                v = dot(mLocal, ny) / ly;
                hitNormal = mNorm;
                extrudedCol = mCol;
            }

            onFace = true;
            hasExtruded = true;
        }
        else if (Grade.w >= 5.5)
        {
            float3 roLoc = float3(dot(CamPos.xyz - c, nx), dot(CamPos.xyz - c, ny), dot(CamPos.xyz - c, n));
            float3 rdLoc = float3(dot(dir, nx), dot(dir, ny), dot(dir, n));
            float sideSign = (MountParams.y >= 0.0) ? 1.0 : -1.0;
            float glassZ = -sideSign * slabHalfT;
            float bestT = 1e30;
            float3 bestN = float3(0.0, 0.0, sideSign);

            if (MountParams.x < 1.5)
            {
                // Cylindrical vertical pull bar + 2 round standoffs + 2 glass mounting rosettes
                float barR = min(lx * 0.56, slabHalfT * 0.42);
                float barZ = sideSign * (slabHalfT - barR);
                float postY = ly * 0.68;
                float postR = barR * 0.68;
                float rosR = min(lx * 0.94, barR * 1.40);
                float rosZ1 = glassZ + sideSign * 0.0045;
                float zMin = min(glassZ, barZ);
                float zMax = max(glassZ, barZ);
                float rMin = min(glassZ, rosZ1);
                float rMax = max(glassZ, rosZ1);

                IntersectCylY(roLoc, rdLoc, 0.0, -ly, ly, barZ, barR, bestT, bestN);
                IntersectCylZ(roLoc, rdLoc, 0.0,  postY, postR, zMin, zMax, bestT, bestN);
                IntersectCylZ(roLoc, rdLoc, 0.0, -postY, postR, zMin, zMax, bestT, bestN);
                IntersectCylZ(roLoc, rdLoc, 0.0,  postY, rosR,  rMin, rMax, bestT, bestN);
                IntersectCylZ(roLoc, rdLoc, 0.0, -postY, rosR,  rMin, rMax, bestT, bestN);
            }
            else
            {
                // Cylindrical turned knob: glass rosette + narrower neck + round knob cap
                float rosR = lx * 0.68;
                float stemR = lx * 0.36;
                float knobR = lx * 0.92;
                float rosZ1 = glassZ + sideSign * 0.0045;
                float capBackZ = sideSign * (slabHalfT - 0.015);
                float capFrontZ = sideSign * slabHalfT;

                IntersectCylZ(roLoc, rdLoc, 0.0, 0.0, rosR,  min(glassZ, rosZ1),     max(glassZ, rosZ1),     bestT, bestN);
                IntersectCylZ(roLoc, rdLoc, 0.0, 0.0, stemR, min(glassZ, capBackZ),  max(glassZ, capBackZ),  bestT, bestN);
                IntersectCylZ(roLoc, rdLoc, 0.0, 0.0, knobR, min(capBackZ, capFrontZ), max(capBackZ, capFrontZ), bestT, bestN);
            }

            if (bestT >= 1e29) discard;
            t = bestT;
            hitNormal = normalize(nx * bestN.x + ny * bestN.y + n * bestN.z);
            onFace = true;
            u = 0.0;
            v = 0.0;
        }
        else
        {
            if (tmin <= 0.0) discard;
            t = tmin;

            float3 local = (CamPos.xyz + dir * t) - c;

            // The picture is on the front face only: the slab hit on the normal axis, on the
            // side facing out. Everything else is an edge.
            onFace = (axis == 2) && (dot(local, n) > 0.0);
            if (axis == 0)      hitNormal = (dot(local, nx) >= 0.0) ? nx : -nx;
            else if (axis == 1) hitNormal = (dot(local, ny) >= 0.0) ? ny : -ny;
            else                hitNormal = (dot(local, n)  >= 0.0) ? n  : -n;

            u = dot(local, nx) / lx;
            v = dot(local, ny) / ly;
        }
    }

    float3 hit = CamPos.xyz + dir * t;

    float panelLx = max(length(ax), 1e-4);
    float panelLy = max(length(ay), 1e-4);
    float3 panelNy = ay / panelLy;
    float pxSizeM = t * max(length(dDirX), length(dDirY));
    float dirDotN = dot(dir, hitNormal);
    float safeDotN = (abs(dirDotN) < 0.15) ? ((dirDotN >= 0.0) ? 0.15 : -0.15) : dirDotN;
    float3 dHitX = t * (dDirX - dir * (dot(dDirX, hitNormal) / safeDotN));
    float3 dHitY = t * (dDirY - dir * (dot(dDirY, hitNormal) / safeDotN));
    float duX = dot(dHitX, surfNx) / panelLx;
    float duY = dot(dHitY, surfNx) / panelLx;
    float dvX = dot(dHitX, panelNy) / panelLy;
    float dvY = dot(dHitY, panelNy) / panelLy;
    float duPx = max(length(float2(duX, duY)), 1e-5);
    float dvPx = max(length(float2(dvX, dvY)), 1e-5);
    float2 dBaseUvX = float2(duX * 0.5, -dvX * 0.5);
    float2 dBaseUvY = float2(duY * 0.5, -dvY * 0.5);

    // Occlusion. The hit point is projected with the game's own view-projection, so its
    // depth is directly comparable with the depth buffer without any linearisation.
    if (Flags.y < 0.5)
    {
        float4 clip = mul(float4(hit, 1.0), ViewProj);
        float ndcZ = clip.z / clip.w;

        int2 maxD = int2((int)Flags.z - 1, (int)Flags.w - 1);
        int2 dcoord = clamp(int2(i.uv * float2(Flags.z, Flags.w)), int2(0, 0), maxD);
        float scene = SceneDepth.Load(int3(dcoord, 0));

        // With reversed depth, nearer geometry holds the larger value.
        bool rev = (Flags.x > 0.5);
        bool occluded = rev ? (ndcZ < scene) : (ndcZ > scene);
        if (occluded) discard;

        // Glass panes composite after TAA/DLAA against single-frame jittered SceneDepth.
        // Guard thin foreground geometry (poles, mullions, frames) from strobing under
        // sub-pixel depth jitter by yielding whenever an immediate cardinal neighbor is nearer.
        if (Grade.w >= 4.5 && Grade.w < 5.5)
        {
            float sL = SceneDepth.Load(int3(clamp(dcoord + int2(-1,  0), int2(0, 0), maxD), 0));
            float sR = SceneDepth.Load(int3(clamp(dcoord + int2( 1,  0), int2(0, 0), maxD), 0));
            float sU = SceneDepth.Load(int3(clamp(dcoord + int2( 0, -1), int2(0, 0), maxD), 0));
            float sD = SceneDepth.Load(int3(clamp(dcoord + int2( 0,  1), int2(0, 0), maxD), 0));
            float nearN = rev ? max(max(sL, sR), max(sU, sD)) : min(min(sL, sR), min(sU, sD));
            bool nOcc = rev ? (ndcZ < nearN) : (ndcZ > nearN);
            if (nOcc) discard;
        }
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

    // Ephemeral 3D turned-metal hardware (cylindrical door pull bars & knobs).
    if (Grade.w >= 5.5)
    {
        float metallic = clamp(MountParams.z, 0.0, 1.0);
        float gloss = clamp(MountParams.w, 0.1, 1.0);
        float3 litEnv = EvaluateDynamicLighting(hit, hitNormal, i.uv);
        float3 sceneSpec = EvaluateGlassSpecular(hit, hitNormal, dir);
        float3 V = -dir;
        float ndv = saturate(dot(hitNormal, V));
        float3 R = reflect(dir, hitNormal);

        float3 F0 = lerp(float3(0.04, 0.04, 0.04), Tint.rgb, metallic);
        float3 F = F0 + (1.0 - F0) * pow(1.0 - ndv, 4.0);

        // Moody indoor cylindrical reflection: dark floor below, charcoal mid, soft warm ceiling band + key glint.
        float ceilBand = smoothstep(0.12, 0.85, R.y);
        float wallBand = 1.0 - abs(R.y);
        float3 envBase = lerp(float3(0.04, 0.045, 0.055), float3(0.42, 0.43, 0.46), ceilBand)
                       + float3(0.06, 0.065, 0.075) * wallBand * wallBand;
        float3 keyDir = normalize(float3(0.32, 0.72, 0.62));
        float keyGlint = pow(saturate(dot(R, keyDir)), lerp(12.0, 56.0, gloss)) * (0.30 + 0.50 * gloss);
        float3 envRefl = (envBase + keyGlint) * litEnv;

        float3 diff = Tint.rgb * (1.0 - metallic * 0.88) * litEnv * 0.50;
        float3 refl = F * (envRefl + sceneSpec * (0.60 + 0.60 * gloss));
        return float4(saturate(diff + refl), Center.w);
    }

    // Architectural Glass Pane (double-sided, clear/tinted/frosted/rainy, tempered edge bevel).
    if (Grade.w >= 4.5)
    {
        float clarity = clamp(MountParams.x, 0.0, 0.95);
        float frost = clamp(MountParams.y, 0.0, 1.0);
        float reflectAmt = clamp(MountParams.z, 0.0, 1.5);
        float rainAmt = clamp(MountParams.w, 0.0, 1.0);
        bool isGlassEdge = (halfT >= 0.0005) && (axis != 2);

        float frameW = MountBounds.z;
        int frameMask = (int)round(MountBounds.w);
        bool hasFrame = (frameMask != 0) && (frameW > 0.001);
        bool fTop = hasFrame && ((frameMask & 1) != 0);
        bool fBot = hasFrame && ((frameMask & 2) != 0);
        bool fLeft = hasFrame && ((frameMask & 4) != 0);
        bool fRight = hasFrame && ((frameMask & 8) != 0);
        bool isWood = (Curve.y > 0.5);
        float3 frameBaseCol = Edge.rgb;

        float dLeft = (1.0 + u) * panelLx;
        float dRight = (1.0 - u) * panelLx;
        float dBot = (1.0 + v) * panelLy;
        float dTop = (1.0 - v) * panelLy;
        float dT = fTop ? dTop : 1e6;
        float dB = fBot ? dBot : 1e6;
        float dL = fLeft ? dLeft : 1e6;
        float dR = fRight ? dRight : 1e6;
        float dHoriz = min(dT, dB);
        float dVert = min(dL, dR);
        float dEdge = min(dHoriz, dVert);
        bool railHoriz = (dHoriz < dVert);

        if (isGlassEdge)
        {
            bool sideFramed = hasFrame && (
                ((axis == 0) && ((u < 0.0 && fLeft) || (u >= 0.0 && fRight) || dHoriz < frameW)) ||
                ((axis == 1) && ((v >= 0.0 && fTop) || (v < 0.0 && fBot) || dVert < frameW)));
            if (sideFramed)
            {
                float alongCap = (axis == 0) ? (v * panelLy) : (u * panelLx);
                float3 capCol = ShadeGlassFrame(hit, hitNormal, dir, i.uv, frameBaseCol, isWood, alongCap, 0.0, 1.0, pxSizeM);
                return float4(capCol, Center.w);
            }

            float edgeProjPx = (2.0 * halfT * abs(dot(hitNormal, -dir))) / max(pxSizeM, 1e-5);
            float edgeVis = smoothstep(0.20, 1.80, edgeProjPx);
            float3 edgeLit = EvaluateDynamicLighting(hit, hitNormal, i.uv);
            float3 edgeCol = Tint.rgb * (0.48 + 0.52 * edgeLit)
                           + float3(0.14, 0.22, 0.22) * ((0.4 + 0.6 * reflectAmt) * edgeVis);
            if (edgeVis < 0.999 && (frost > 0.005 || rainAmt > 0.005) && LightMeta.y > 0.5)
            {
                float3 bg = SampleFrostedScene(i.uv, frost, float2(0.0, 0.0));
                float3 calmBg = lerp(bg, bg * Tint.rgb + Tint.rgb * (0.10 * frost), saturate(clarity + frost * 0.18));
                edgeCol = lerp(calmBg, edgeCol, edgeVis);
                return float4(saturate(edgeCol), lerp(1.0, saturate(0.58 + clarity * 0.32), edgeVis) * Center.w);
            }
            return float4(saturate(edgeCol), saturate(lerp(clarity * 0.5, 0.58 + clarity * 0.32, edgeVis)) * Center.w);
        }

        float3 faceN = (dot(hitNormal, -dir) >= 0.0) ? hitNormal : -hitNormal;
        float lx = panelLx;
        float ly = panelLy;
        float3 nx = surfNx;
        float3 ny = panelNy;

        float frameCov = 0.0;
        float3 frameRgb = float3(0.0, 0.0, 0.0);
        if (hasFrame)
        {
            float lipM = frameW - dEdge;
            frameCov = smoothstep(-0.65, 0.65, lipM / max(pxSizeM, 1e-5));
            if (frameCov > 0.001)
            {
                float3 railInDir = railHoriz
                    ? ((dT < dB) ? -ny : ny)
                    : ((dL < dR) ? nx : -nx);
                float bevelW = min(frameW * 0.24, 0.007);
                float inBevel = (1.0 - smoothstep(0.0, max(bevelW, 1e-4), max(lipM, 0.0))) * 0.42;
                float outBevel = (1.0 - smoothstep(0.0, max(bevelW * 0.65, 1e-4), max(dEdge, 0.0))) * 0.28;
                float3 frameN = normalize(faceN + railInDir * (inBevel - outBevel));
                float detailFade = 1.0 - smoothstep(0.004, 0.012, pxSizeM);
                float miterDim = 1.0;
                if (dHoriz < frameW && dVert < frameW)
                {
                    float mDist = abs(dHoriz - dVert);
                    miterDim = 1.0 - (1.0 - smoothstep(0.0005, 0.0025, mDist)) * 0.32 * detailFade;
                }
                float alongM = railHoriz ? (u * lx) : (v * ly);
                frameRgb = ShadeGlassFrame(hit, frameN, dir, i.uv, frameBaseCol, isWood, alongM, dEdge, miterDim, pxSizeM);
                if (frameCov >= 0.999)
                    return float4(frameRgb, Center.w);
            }
        }

        float2 rainOff = float2(0.0, 0.0);
        float dropMask = 0.0;
        float trailClear = 0.0;
        float rainCaustic = 0.0;
        float rainTopShade = 0.0;
        float3 puddleHit = hit;
        float3 puddleN = ny;
        float puddleMask = 0.0;
        float puddleWet = 0.0;
        float puddleRipple = 0.0;
        if (rainAmt > 0.005)
        {
            float sillFrac = clamp(MountBounds.x, 0.0, 0.5);
            float staticMix = clamp(MountBounds.y, 0.0, 1.0);
            float dyM = ((v * 0.5 + 0.5) - sillFrac) * (2.0 * ly);
            float sillSplash = (sillFrac > 0.0005) ? smoothstep(0.24, 0.02, dyM) * smoothstep(-0.006, 0.004, dyM) : 0.0;
            EvaluateRainGlass(float2(u * lx, v * ly), CamPos.w, rainAmt, staticMix, sillSplash, rainOff, dropMask, trailClear, rainCaustic, rainTopShade);
            if (sillFrac > 0.0005)
            {
                float aboveSill = smoothstep(-0.006, 0.004, dyM);
                rainOff *= aboveSill;
                dropMask *= aboveSill;
                trailClear *= aboveSill;
                rainCaustic *= aboveSill;
                rainTopShade *= aboveSill;

                float2 sNorm;
                float sMask, sCaust, sTop;
                EvaluateRainSill(u * lx, dyM, CamPos.w, rainAmt, sNorm, sMask, sCaust, sTop);
                rainOff += sNorm;
                dropMask = max(dropMask, sMask);
                trailClear = max(trailClear, sMask * 0.85);
                rainCaustic = max(rainCaustic, sCaust);
                rainTopShade = max(rainTopShade, sTop);

                float denomY = dot(dir, ny);
                if (denomY < -0.02 && dyM > 0.0)
                {
                    float tPool = -dyM / denomY;
                    float3 poolStep = dir * tPool;
                    float depthBack = dot(poolStep, -faceN);
                    float poolX = u * lx + dot(poolStep, nx);
                    if (depthBack > 0.0 && depthBack < 0.14 && abs(poolX) <= lx)
                    {
                        float2 pSlope;
                        EvaluateRainSillPuddle(poolX, depthBack, CamPos.w, rainAmt, pSlope, puddleMask, puddleWet, puddleRipple);
                        puddleHit = hit + poolStep;
                        puddleN = normalize(ny + nx * pSlope.x - faceN * pSlope.y);
                    }
                }
            }
        }

        float rainDistFade = 1.0 - smoothstep(0.0045, 0.012, pxSizeM);
        rainOff *= rainDistFade;
        rainCaustic *= rainDistFade;
        rainTopShade *= rainDistFade;

        float3 surfN = normalize(faceN + nx * (rainOff.x * 1.35) + ny * (rainOff.y * 1.35));
        float ndv = saturate(dot(surfN, -dir));
        float fresnel = pow(1.0 - ndv, 3.0);
        float3 reflDir = reflect(dir, surfN);

        float3 spec = EvaluateGlassSpecular(hit, surfN, dir) * reflectAmt;
        float3 sceneRefl = SampleSceneReflection(hit, reflDir, i.uv) * ((0.10 + 0.48 * fresnel) * reflectAmt);
        float envSheen = (0.04 + 0.16 * fresnel) * (0.45 + 0.55 * saturate(reflDir.y * 0.65 + 0.45)) * reflectAmt;
        float rimPxX = max(0.0, 1.0 - abs(u)) / duPx;
        float rimPxY = max(0.0, 1.0 - abs(v)) / dvPx;
        float physRimX = 0.016 / duPx;
        float physRimY = 0.016 / dvPx;
        float effRimX = max(physRimX, 1.6);
        float effRimY = max(physRimY, 1.6);
        float rimX = (1.0 - smoothstep(0.0, effRimX, rimPxX)) * saturate(physRimX / effRimX)
                   * (((u < 0.0 && fLeft) || (u >= 0.0 && fRight)) ? 0.0 : 1.0);
        float rimY = (1.0 - smoothstep(0.0, effRimY, rimPxY)) * saturate(physRimY / effRimY)
                   * (((v >= 0.0 && fTop) || (v < 0.0 && fBot)) ? 0.0 : 1.0);
        float rim = max(rimX, rimY) * (0.24 + 0.30 * reflectAmt);

        float3 dropPop = (Tint.rgb * 0.35 + float3(0.65, 0.72, 0.80))
            * (rainCaustic * (0.28 + 0.28 * reflectAmt));
        float3 reflLight = spec + sceneRefl + dropPop + (Tint.rgb * 0.55 + float3(0.45, 0.50, 0.55)) * (envSheen + rim * 0.55);
        float clearAlpha = saturate(max(
            clarity + (0.05 + 0.34 * fresnel) * reflectAmt + rim * 0.45,
            max(reflLight.r, max(reflLight.g, reflLight.b)) * 0.85));
        float3 clearRgb = saturate((Tint.rgb * clarity + reflLight) / max(clearAlpha, 0.08));
        float4 outCol = float4(clearRgb, clearAlpha);

        float rainMist = rainAmt * 0.14 * (1.0 - saturate(trailClear * 0.95));
        float effFrost = max(frost * (1.0 - saturate(trailClear * 0.75)), rainMist);
        if ((frost > 0.005 || rainAmt > 0.005) && LightMeta.y > 0.5)
        {
            float3 bg = SampleFrostedScene(i.uv, effFrost, rainOff * (0.036 * rainAmt));
            bg *= (1.0 - rainTopShade * 0.24);
            float3 tintedBg = lerp(
                bg,
                bg * Tint.rgb + Tint.rgb * (0.10 * effFrost),
                saturate(clarity + effFrost * 0.18));
            outCol = float4(saturate(tintedBg + reflLight * 0.90), 1.0);
        }

        if (puddleWet > 0.002)
        {
            float pNdv = saturate(dot(puddleN, -dir));
            float pFres = pow(1.0 - pNdv, 3.0);
            float3 pReflDir = reflect(dir, puddleN);
            float3 pSpec = EvaluateGlassSpecular(puddleHit, puddleN, dir) * (0.65 + 0.55 * reflectAmt);
            float3 pSceneRefl = SampleSceneReflection(puddleHit, pReflDir, i.uv) * ((0.18 + 0.55 * pFres) * (0.55 + 0.45 * reflectAmt));
            float pSheen = (0.04 + 0.18 * pFres) * (0.45 + 0.55 * saturate(pReflDir.y * 0.7 + 0.35)) * (0.5 + 0.5 * reflectAmt);
            float3 pLight = pSpec + pSceneRefl + (Tint.rgb * 0.45 + float3(0.55, 0.62, 0.70)) * (pSheen + puddleRipple * 0.18);
            if (LightMeta.y > 0.5)
            {
                outCol.rgb *= (1.0 - puddleWet * 0.28);
                outCol.rgb = saturate(outCol.rgb + pLight * puddleMask);
                outCol.a = max(outCol.a, saturate(puddleWet * 0.55 + puddleMask * 0.45));
            }
            else
            {
                outCol.rgb = lerp(outCol.rgb, saturate(Tint.rgb * 0.28 + pLight), puddleMask * 0.65);
                outCol.a = max(outCol.a, saturate(puddleMask * 0.32 + max(pLight.r, max(pLight.g, pLight.b)) * 0.60));
            }
        }

        if (Grade.z > 0.0001)
        {
            float edge = 1.0 - max(abs(u), abs(v));
            outCol.a *= smoothstep(0.0, Grade.z, edge);
        }

        if (frameCov > 0.001)
            outCol = lerp(outCol, float4(frameRgb, 1.0), frameCov);

        outCol.a *= Center.w;
        return outCol;
    }

    // Ephemeral House Light fixture (Square Ceiling Lamp): matte charcoal housing + recessed dimming diffuser.
    if (Grade.w >= 3.5)
    {
        float fLevel = saturate(Uv.w);
        float3 litEnv = EvaluateDynamicLighting(hit, hitNormal, i.uv);
        if (!onFace)
        {
            float3 frameRgb = float3(0.088, 0.092, 0.100) * litEnv + Tint.rgb * (fLevel * 0.025);
            return float4(saturate(frameRgb), Center.w);
        }

        float edgeDist = max(abs(u), abs(v));
        if (edgeDist > 0.87)
        {
            float3 bezel = float3(0.092, 0.096, 0.106) * litEnv;
            return float4(saturate(bezel), Center.w);
        }
        if (edgeDist > 0.82)
        {
            float3 groove = float3(0.042, 0.045, 0.052) * litEnv + Tint.rgb * (fLevel * 0.16);
            return float4(saturate(groove), Center.w);
        }

        float du = u / 0.82;
        float dv = v / 0.82;
        float rad = length(float2(du, dv));
        float3 offGlass = float3(0.115, 0.120, 0.130) * litEnv;
        float glowProfile = (0.72 + 0.36 * exp(-rad * rad * 1.9)) * smoothstep(1.04, 0.74, max(abs(du), abs(dv)));
        float3 onGlass = Tint.rgb * glowProfile * (0.95 + 0.25 * fLevel);
        return float4(saturate(lerp(offGlass, onGlass, fLevel)), Center.w);
    }

    // Sides take a flat colour (lit when non-backlit) and none of the picture handling below.
    if (!onFace)
    {
        float3 sideCol = Edge.rgb;
        if ((Tint.w > 0.5 && Tint.w < 1.5) || Tint.w > 2.5) sideCol *= EvaluateDynamicLighting(hit, hitNormal, i.uv);
        return float4(saturate(sideCol), Center.w);
    }

    float2 baseUv = float2(u * 0.5 + 0.5, 0.5 - v * 0.5);
    float4 c;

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
        if (Curve.z > 0.5)
        {
            float4 ov = OverlayTex.SampleLevel(LinearClamp, baseUv, 0);
            c.rgb = lerp(c.rgb, ov.rgb, ov.a);
            c.a = max(c.a, ov.a);
        }
    }
    else
    {
        if (hasExtruded)
        {
            c = extrudedCol;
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
                : SampleContentAA(Content, uv, dBaseUvX * Uv.xy, dBaseUvY * Uv.xy);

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
                    : SampleContentAA(NextContent, nuv, dBaseUvX * Change.zw, dBaseUvY * Change.zw);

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
            }

            // Colour only. Scaling alpha too would make dimming and fading the same control.
            c.rgb = GradePanelRgb(c.rgb, hit, hitNormal, i.uv);
        }

        if (Curve.z > 0.5)
        {
            float4 ov = OverlayTex.SampleLevel(LinearClamp, baseUv, 0);
            c.rgb = lerp(c.rgb, ov.rgb, ov.a);
            c.a = max(c.a, ov.a);
        }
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

    // Subtle obsidian glass sheen on powered-off Video screens (Tint.w == 2)
    // and satin melamine glare/SSR on lit Whiteboards (Tint.w == 3).
    if (Tint.w > 1.5 && Tint.w < 2.5 && onFace)
    {
        float3 faceN = (dot(hitNormal, -dir) >= 0.0) ? hitNormal : -hitNormal;
        float ndv = saturate(dot(faceN, -dir));
        float fresnel = pow(1.0 - ndv, 3.2);
        float3 reflDir = reflect(dir, faceN);
        float3 spec = EvaluateGlassSpecular(hit, faceN, dir) * 0.42;
        float3 sceneRefl = SampleSceneReflection(hit, reflDir, i.uv) * (0.04 + 0.22 * fresnel);
        float envSheen = (0.012 + 0.065 * fresnel) * (0.4 + 0.6 * saturate(reflDir.y * 0.65 + 0.45));
        c.rgb = saturate(c.rgb + spec + sceneRefl + float3(0.75, 0.82, 0.90) * envSheen);
    }
    else if (Tint.w > 2.5 && onFace)
    {
        float sheen = clamp(Curve.w, 0.0, 1.5);
        float3 faceN = (dot(hitNormal, -dir) >= 0.0) ? hitNormal : -hitNormal;
        float ndv = saturate(dot(faceN, -dir));
        float fresnel = pow(1.0 - ndv, 3.0);
        float3 reflDir = reflect(dir, faceN);
        float3 spec = EvaluateGlassSpecular(hit, faceN, dir) * (0.48 * sheen);
        float3 sceneRefl = SampleSceneReflection(hit, reflDir, i.uv) * ((0.03 + 0.24 * fresnel) * sheen);
        float overhead = pow(saturate(reflDir.y * 0.85 + 0.25), 2.2) * (0.04 + 0.14 * fresnel) * sheen;
        float3 overheadTint = lerp(float3(0.92, 0.94, 0.98), EnvAmbient.rgb / max(dot(EnvAmbient.rgb, float3(0.2126, 0.7152, 0.0722)), 0.08), 0.35);
        c.rgb = saturate(c.rgb + spec + sceneRefl + overheadTint * overhead);
    }

    // Soften the panel edge in panel space, not image space, so the fade stays put when
    // the picture is cropped or letterboxed.
    if (Grade.z > 0.0001)
    {
        float edge = 1.0 - max(abs(u), abs(v));
        c.a *= smoothstep(0.0, Grade.z, edge);
    }

    if (halfT < 0.0005 && !hasExtruded)
    {
        float silPx = min(max(0.0, 1.0 - abs(u)) / duPx, max(0.0, 1.0 - abs(v)) / dvPx);
        c.a *= smoothstep(0.0, 1.0, silPx);
    }

    c.a *= Center.w;
    return c;
}

float4 PSGlow(VSOut i) : SV_Target
{
    float glowStrength = CamPos.w;
    if (glowStrength <= 0.001) discard;

    float2 ndc = float2(i.uv.x * 2.0 - 1.0, 1.0 - i.uv.y * 2.0);
    float4 p = mul(float4(ndc, 0.5, 1.0), InvViewProj);
    p /= p.w;
    float3 dir = normalize(p.xyz - CamPos.xyz);

    float3 ax = AxisX.xyz;
    float3 ay = AxisY.xyz;
    float3 n  = normalize(cross(ax, ay));
    float uvLimit = 1.0 + 2.0 * GlowPad;

    float3 hit;
    float u;
    float v;
    if (abs(Curve.x) > 0.005)
    {
        float lx = max(length(ax), 1e-4);
        float ly = max(length(ay), 1e-4);
        float3 nx = ax / lx;
        float3 ny = ay / ly;
        float absPhi = min(abs(Curve.x), 3.14159265);
        float halfPhi = absPhi * 0.5;
        float maxTheta = min(halfPhi * uvLimit, 3.10);
        float sgn = (Curve.x >= 0.0) ? 1.0 : -1.0;
        float R = (2.0 * lx) / absPhi;
        float cz = sgn * R;
        float3 relCam = CamPos.xyz - Center.xyz;
        float3 ro = float3(dot(relCam, nx), dot(relCam, ny), dot(relCam, n));
        float3 rd = float3(dot(dir, nx), dot(dir, ny), dot(dir, n));
        float ox = ro.x;
        float oz = ro.z - cz;
        float qa = rd.x * rd.x + rd.z * rd.z;
        if (qa < 1e-8) discard;
        float qb = ox * rd.x + oz * rd.z;
        float qc = ox * ox + oz * oz - R * R;
        float disc = qb * qb - qa * qc;
        if (disc < 0.0) discard;
        float sd = sqrt(disc);
        float t0 = (-qb - sd) / qa;
        float t1 = (-qb + sd) / qa;
        bool found = false;
        float t = 0.0;
        u = 0.0;
        v = 0.0;
        [unroll] for (int ri = 0; ri < 2; ri++)
        {
            if (!found)
            {
                float tc = (ri == 0) ? t0 : t1;
                if (tc > 0.0)
                {
                    float hx = ro.x + rd.x * tc;
                    float hy = ro.y + rd.y * tc;
                    float hz = ro.z + rd.z * tc;
                    float theta = atan2(hx, sgn * (cz - hz));
                    if (abs(hy) <= ly * uvLimit && abs(theta) <= maxTheta)
                    {
                        t = tc;
                        u = theta / halfPhi;
                        v = hy / ly;
                        found = true;
                    }
                }
            }
        }
        if (!found) discard;
        hit = CamPos.xyz + dir * t;
    }
    else
    {
        float denom = dot(dir, n);
        if (abs(denom) < 1e-6) discard;

        float t = dot(Center.xyz - CamPos.xyz, n) / denom;
        if (t <= 0.0) discard;

        hit = CamPos.xyz + dir * t;
        float3 local = hit - Center.xyz;
        u = dot(local, ax) / dot(ax, ax);
        v = dot(local, ay) / dot(ay, ay);
        if (abs(u) > uvLimit || abs(v) > uvLimit) discard;
    }

    if (Flags.y < 0.5)
    {
        float4 clip = mul(float4(hit, 1.0), ViewProj);
        float ndcZ = clip.z / clip.w;

        int2 dcoord = int2(i.uv * float2(Flags.z, Flags.w));
        float scene = SceneDepth.Load(int3(dcoord, 0));

        bool occluded = (Flags.x > 0.5) ? (ndcZ < scene) : (ndcZ > scene);
        if (occluded) discard;
    }

    int rectCount = (int)Flags2.x;
    for (int r = 0; r < rectCount; r++)
    {
        float4 box = UiRects[r];
        if (i.pos.x >= box.x && i.pos.x <= box.z && i.pos.y >= box.y && i.pos.y <= box.w)
            discard;
    }

    float2 baseUv = float2(u * 0.5 + 0.5, 0.5 - v * 0.5);
    float2 fitUv = (baseUv - 0.5) * Uv.xy + 0.5;
    float2 glowUv = (fitUv + GlowPad) / (1.0 + 2.0 * GlowPad);
    if (glowUv.x < 0.0 || glowUv.x > 1.0 || glowUv.y < 0.0 || glowUv.y > 1.0) discard;

    float4 g = GlowTex.SampleLevel(LinearClamp, glowUv, 0);
    float gPeak = g.a;
    if (gPeak < 0.001) discard;

    float gEdge = min(min(glowUv.x, 1.0 - glowUv.x), min(glowUv.y, 1.0 - glowUv.y));
    float gMask = smoothstep(0.0, 0.08, gEdge);

    float3 gRgb = saturate((g.rgb / max(gPeak, 0.0005)) * Tint.rgb * Flags2.y);
    float gAlpha = saturate(pow(saturate(gPeak), 0.78) * glowStrength * 0.92 * gMask * Center.w);
    if (gAlpha < 0.002) discard;
    return float4(gRgb, gAlpha);
}

float4 PSBlit(VSOut i) : SV_Target
{
    return Content.SampleLevel(LinearClamp, i.uv, 0);
}

float Hash31(float3 p)
{
    p = frac(p * float3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return frac((p.x + p.y) * p.z);
}

float DustField(float3 wp, float tSec)
{
    float3 drift1 = float3(tSec * 0.07, -tSec * 0.11, tSec * 0.05);
    float3 p1 = (wp + drift1) * 3.4;
    float3 cell1 = floor(p1);
    float3 frac1 = frac(p1);
    float r1 = Hash31(cell1);
    float3 off1 = float3(Hash31(cell1 + 7.1), Hash31(cell1 + 13.7), Hash31(cell1 + 29.3)) * 0.62 + 0.19;
    float d1 = length(frac1 - off1);
    float mote1 = (r1 > 0.72) ? smoothstep(0.085, 0.012, d1) : 0.0;

    float3 drift2 = float3(-tSec * 0.05, -tSec * 0.08, tSec * 0.06);
    float3 p2 = (wp + drift2) * 5.2 + 19.3;
    float3 cell2 = floor(p2);
    float3 frac2 = frac(p2);
    float r2 = Hash31(cell2);
    float3 off2 = float3(Hash31(cell2 + 3.3), Hash31(cell2 + 11.9), Hash31(cell2 + 23.1)) * 0.62 + 0.19;
    float d2 = length(frac2 - off2);
    float mote2 = (r2 > 0.78) ? smoothstep(0.075, 0.010, d2) * 0.65 : 0.0;

    return mote1 + mote2;
}

float4 PSBeam(VSOut i) : SV_Target
{
    int rectCount = (int)BFlags2.x;
    for (int r = 0; r < rectCount; r++)
    {
        float4 box = BUiRects[r];
        if (i.pos.x >= box.x && i.pos.x <= box.z && i.pos.y >= box.y && i.pos.y <= box.w)
            discard;
    }

    float2 ndc = float2(i.uv.x * 2.0 - 1.0, 1.0 - i.uv.y * 2.0);
    float4 p = mul(float4(ndc, 0.5, 1.0), BInvViewProj);
    p /= p.w;
    float3 dir = normalize(p.xyz - BCamPos.xyz);

    float tScene = 1000.0;
    if (BFlags.y < 0.5)
    {
        int2 dcoord = int2(i.uv * float2(BFlags.z, BFlags.w));
        float sceneZ = SceneDepth.Load(int3(dcoord, 0));
        bool atFar = (BFlags.x > 0.5) ? (sceneZ <= 1e-6) : (sceneZ >= 0.999999);
        if (!atFar)
        {
            float4 sp = mul(float4(ndc, sceneZ, 1.0), BInvViewProj);
            sp /= sp.w;
            tScene = length(sp.xyz - BCamPos.xyz);
        }
    }

    float3 spotD = normalize(BDirTan.xyz);
    float3 apex = BApexRange.xyz - spotD * 0.06;
    float beamLen = max(BApexRange.w, 0.5) + 0.06;
    float cosT = clamp(BFlags2.y, 0.02, 0.9995);
    float cos2 = cosT * cosT;
    float tanT = max(BDirTan.w, 0.01);

    float3 co = BCamPos.xyz - apex;
    float vD = dot(dir, spotD);
    float coD = dot(co, spotD);

    // Intersect ray with axial slab 0 <= dot(P(t) - apex, spotD) <= beamLen.
    float s0, s1;
    if (abs(vD) < 1e-5)
    {
        if (coD < 0.0 || coD > beamLen) discard;
        s0 = 0.05;
        s1 = tScene;
    }
    else
    {
        float ts0 = -coD / vD;
        float ts1 = (beamLen - coD) / vD;
        s0 = max(min(ts0, ts1), 0.05);
        s1 = min(max(ts0, ts1), tScene);
    }
    if (s1 <= s0) discard;

    // Solve (h(t))^2 - cos2 * |P(t) - apex|^2 >= 0 on the convex forward half-space h(t) >= 0.
    float qa = vD * vD - cos2;
    float qb = 2.0 * (coD * vD - cos2 * dot(co, dir));
    float qc = coD * coD - cos2 * dot(co, co);

    float tEnter = s0;
    float tExit = s1;
    if (abs(qa) < 1e-5)
    {
        if (abs(qb) < 1e-5)
        {
            if (qc < 0.0) discard;
        }
        else
        {
            float rLin = -qc / qb;
            if (qb > 0.0) tEnter = max(s0, rLin);
            else          tExit  = min(s1, rLin);
        }
    }
    else
    {
        float disc = qb * qb - 4.0 * qa * qc;
        if (disc <= 0.0)
        {
            if (qa < 0.0) discard;
        }
        else
        {
            float sd = sqrt(disc);
            float r0 = (-qb - sd) / (2.0 * qa);
            float r1 = (-qb + sd) / (2.0 * qa);
            if (r0 > r1) { float tmp = r0; r0 = r1; r1 = tmp; }

            if (qa < 0.0)
            {
                tEnter = max(s0, r0);
                tExit  = min(s1, r1);
            }
            else
            {
                if (s0 >= r0 && s1 <= r1) discard;
                tEnter = (s0 > r0 && s0 < r1) ? r1 : s0;
                tExit  = (s1 > r0 && s1 < r1) ? r0 : s1;
            }
        }
    }

    if (tExit <= tEnter) discard;

    float pathLen = tExit - tEnter;
    float jitter = frac(52.9829189 * frac(dot(i.pos.xy, float2(0.06711056, 0.00583715))));
    const int steps = 8;
    float stepSz = pathLen / (float)steps;

    float fogAccum = 0.0;
    float dustAccum = 0.0;
    float tSec = BCamPos.w;

    [unroll] for (int si = 0; si < steps; si++)
    {
        float ts = tEnter + ((float)si + jitter) * stepSz;
        float3 wp = BCamPos.xyz + dir * ts;
        float3 rel = wp - apex;
        float axial = dot(rel, spotD);
        float maxR = max(axial * tanT, 0.02);
        float radDist = length(rel - spotD * axial);

        float radialAtten = pow(saturate(1.0 - radDist / maxR), 1.85);
        float axialAtten = pow(saturate(1.0 - axial / beamLen), 1.35) * smoothstep(0.04, 0.34, axial);
        float depthSoft = saturate((tScene - ts) / 0.45);
        float localDensity = radialAtten * axialAtten * depthSoft;

        fogAccum += localDensity * stepSz;
        if (localDensity > 0.02)
        {
            float mote = DustField(wp, tSec);
            dustAccum += mote * radialAtten * axialAtten * depthSoft * min(stepSz * 1.4, 0.45);
        }
    }

    // Subtle bulb flare right at the fixture mouth.
    float3 toMouth = BApexRange.xyz - BCamPos.xyz;
    float mouthDist = length(toMouth);
    float flare = 0.0;
    if (mouthDist > 0.15 && tScene > mouthDist - 0.18)
    {
        float3 toMouthDir = toMouth / mouthDist;
        float align = dot(dir, toMouthDir);
        float perp = mouthDist * sqrt(max(0.0, 1.0 - align * align));
        float facing = smoothstep(-0.25, 0.35, dot(-toMouthDir, spotD));
        flare = exp(-(perp * perp) / 0.032) * facing * smoothstep(0.15, 0.55, mouthDist) * 0.22;
    }

    float density = max(BColorDens.w, 0.0);
    float beamAlpha = (1.0 - exp(-fogAccum * density * 0.52)) * 0.55 + dustAccum * density * 0.28 + flare * BFlags2.z;
    beamAlpha = saturate(beamAlpha);
    if (beamAlpha < 0.002) discard;

    float3 outCol = saturate(BColorDens.rgb + float3(0.08, 0.08, 0.08) * dustAccum);
    return float4(outCol, beamAlpha);
}
";

    public void PrewarmShaders()
    {
        compileTask ??= System.Threading.Tasks.Task.Run(() =>
        {
            if (!TryCompile("VSMain", "vs_5_0", out var v)) throw new InvalidOperationException(Error ?? "vertex shader");
            if (!TryCompile("PSMain", "ps_5_0", out var p)) throw new InvalidOperationException(Error ?? "pixel shader");
            if (!TryCompile("PSBeam", "ps_5_0", out var pb)) throw new InvalidOperationException(Error ?? "beam shader");
            if (!TryCompile("PSGlow", "ps_5_0", out var pg)) throw new InvalidOperationException(Error ?? "glow shader");
            if (!TryCompile("PSBlit", "ps_5_0", out var pbl)) throw new InvalidOperationException(Error ?? "blit shader");
            return (v, p, pb, pg, pbl);
        });
    }

    public bool Initialise()
    {
        if (Initialised) return true;
        if (!game.Ready) return false;

        PrewarmShaders();

        if (compileTask is not { IsCompleted: true } task) return false;

        if (task.IsFaulted)
        {
            Error ??= task.Exception?.GetBaseException().Message ?? "Shader compilation failed.";
            return false;
        }

        try
        {
            var dev = game.Device!;
            var (vsCode, psCode, psBeamCode, psGlowCode, psBlitCode) = task.Result;

            switch (initStage)
            {
                case 0:
                    vs ??= dev.CreateVertexShader(vsCode.Span);
                    cb ??= dev.CreateBuffer(
                        (uint)Marshal.SizeOf<ParamsBlock>(),
                        BindFlags.ConstantBuffer,
                        ResourceUsage.Dynamic,
                        CpuAccessFlags.Write);
                    lightCb ??= dev.CreateBuffer(
                        (uint)Marshal.SizeOf<LightsBlock>(),
                        BindFlags.ConstantBuffer,
                        ResourceUsage.Dynamic,
                        CpuAccessFlags.Write);
                    beamCb ??= dev.CreateBuffer(
                        (uint)Marshal.SizeOf<BeamBlock>(),
                        BindFlags.ConstantBuffer,
                        ResourceUsage.Dynamic,
                        CpuAccessFlags.Write);
                    sampler ??= dev.CreateSamplerState(new SamplerDescription
                    {
                        Filter = Filter.MinMagMipLinear,
                        AddressU = TextureAddressMode.Clamp,
                        AddressV = TextureAddressMode.Clamp,
                        AddressW = TextureAddressMode.Clamp,
                        ComparisonFunc = ComparisonFunction.Never,
                        MaxLOD = float.MaxValue,
                    });
                    if (blend is null)
                    {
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
                    }
                    if (premulBlend is null)
                    {
                        var pbd = new BlendDescription();
                        pbd.RenderTarget[0] = new RenderTargetBlendDescription
                        {
                            BlendEnable = true,
                            SourceBlend = Blend.One,
                            DestinationBlend = Blend.InverseSourceAlpha,
                            BlendOperation = BlendOperation.Add,
                            SourceBlendAlpha = Blend.One,
                            DestinationBlendAlpha = Blend.InverseSourceAlpha,
                            BlendOperationAlpha = BlendOperation.Add,
                            RenderTargetWriteMask = ColorWriteEnable.All,
                        };
                        premulBlend = dev.CreateBlendState(pbd);
                    }
                    if (additiveBlend is null)
                    {
                        var abd = new BlendDescription();
                        abd.RenderTarget[0] = new RenderTargetBlendDescription
                        {
                            BlendEnable = true,
                            SourceBlend = Blend.SourceAlpha,
                            DestinationBlend = Blend.One,
                            BlendOperation = BlendOperation.Add,
                            SourceBlendAlpha = Blend.Zero,
                            DestinationBlendAlpha = Blend.One,
                            BlendOperationAlpha = BlendOperation.Add,
                            RenderTargetWriteMask = ColorWriteEnable.All,
                        };
                        additiveBlend = dev.CreateBlendState(abd);
                    }
                    if (glowBlend is null)
                    {
                        var gbd = new BlendDescription();
                        gbd.RenderTarget[0] = new RenderTargetBlendDescription
                        {
                            BlendEnable = true,
                            SourceBlend = Blend.SourceAlpha,
                            DestinationBlend = Blend.One,
                            BlendOperation = BlendOperation.Add,
                            SourceBlendAlpha = Blend.One,
                            DestinationBlendAlpha = Blend.InverseSourceAlpha,
                            BlendOperationAlpha = BlendOperation.Add,
                            RenderTargetWriteMask = ColorWriteEnable.All,
                        };
                        glowBlend = dev.CreateBlendState(gbd);
                    }
                    if (glowBlendOffscreen is null)
                    {
                        var gbo = new BlendDescription();
                        gbo.RenderTarget[0] = new RenderTargetBlendDescription
                        {
                            BlendEnable = true,
                            SourceBlend = Blend.InverseDestinationAlpha,
                            DestinationBlend = Blend.One,
                            BlendOperation = BlendOperation.Add,
                            SourceBlendAlpha = Blend.One,
                            DestinationBlendAlpha = Blend.InverseSourceAlpha,
                            BlendOperationAlpha = BlendOperation.Add,
                            RenderTargetWriteMask = ColorWriteEnable.All,
                        };
                        glowBlendOffscreen = dev.CreateBlendState(gbo);
                    }

                    raster ??= dev.CreateRasterizerState(new RasterizerDescription
                    {
                        CullMode = CullMode.None,
                        FillMode = FillMode.Solid,
                        DepthClipEnable = false,
                        ScissorEnable = true,
                    });
                    noDepth ??= dev.CreateDepthStencilState(new DepthStencilDescription
                    {
                        DepthEnable = false,
                        DepthWriteMask = DepthWriteMask.Zero,
                        StencilEnable = false,
                    });
                    initStage = 1;
                    return false;

                case 1:
                    ps ??= dev.CreatePixelShader(psCode.Span);
                    initStage = 2;
                    return false;

                case 2:
                    psBeam ??= dev.CreatePixelShader(psBeamCode.Span);
                    initStage = 3;
                    return false;

                case 3:
                    psGlow ??= dev.CreatePixelShader(psGlowCode.Span);
                    initStage = 4;
                    return false;

                default:
                    psBlit ??= dev.CreatePixelShader(psBlitCode.Span);
                    initStage = 5;
                    Initialised = true;
                    Error = null;
                    return true;
            }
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

    public readonly record struct SceneLightData(
        Vector3 Position,
        Vector3 Direction,
        Vector3 Color,
        float Intensity,
        float Range,
        float CosOuter,
        float CosInner,
        float FalloffFactor,
        int Shape);

    public readonly record struct VolumetricBeam(
        Vector3 Position,
        Vector3 Direction,
        Vector3 Color,
        float Range,
        float HalfAngleRad,
        float Density,
        float Level);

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
        float PowerAnim = 1f,
        bool ReceiveLighting = false,
        int FixtureMode = 0,
        float FixtureLevel = 1f,
        nint GlowSrv = 0,
        float GlowStrength = 0f,
        int ExtrudeMode = 0,
        int MountMode = 0,
        Vector4 MountBounds = default,
        Vector4 MountParams = default,
        float MountStandoff = 0f,
        bool OffGlassSheen = false,
        float GlassRainSpeed = 1f,
        float GlassRainSill = 0f,
        float GlassRainStatic = 0.35f,
        int GlassFrameSides = 0,
        float GlassFrameWidth = 0.035f,
        int GlassFrameStyle = 0,
        float CurveDegrees = 0f,
        nint OverlaySrv = 0,
        float SheenStrength = 0f);

    public bool Render(
        int width, int height,
        GameView.CameraState cam,
        ReadOnlySpan<Panel> screens,
        bool reverseDepth, bool disableOcclusion, bool avoidGameUi,
        ReadOnlySpan<VolumetricBeam> beams = default,
        ReadOnlySpan<SceneLightData> sceneLights = default,
        float timeSeconds = 0f,
        ID3D11RenderTargetView? directTargetRtv = null,
        Vector3? envAmbient = null)
    {
        if (!Initialised || (screens.Length == 0 && beams.Length == 0)) return false;
        if (game.DepthSrv == null && !disableOcclusion) return false;
        if (directTargetRtv == null && !EnsureTarget(width, height)) return false;

        var ctx = game.Context!;

        Span<Vector4> uiRects = stackalloc Vector4[UiRects.Max];
        var uiRectCount = avoidGameUi ? UiRects.Collect(uiRects, width, height) : 0;

        savedRtvs[0] = null!;
        ctx.OMGetRenderTargets(1u, savedRtvs, out var savedDsv);

        try
        {
            if (directTargetRtv != null)
            {
                ctx.OMSetRenderTargets(directTargetRtv);
            }
            else
            {
                ctx.ClearRenderTargetView(targetRtv!, new Color4(0f, 0f, 0f, 0f));
                ctx.OMSetRenderTargets(targetRtv!);
            }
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
            ctx.PSSetConstantBuffer(1, lightCb);
            ctx.PSSetShaderResource(1, game.DepthSrv);
            if (game.SceneColorSrv != null)
                ctx.PSSetShaderResource(3, game.SceneColorSrv);

            var lightCount = Math.Min(sceneLights.Length, 64);
            var mappedLights = ctx.Map(lightCb!, MapMode.WriteDiscard);
            unsafe
            {
                var lDst = (byte*)mappedLights.DataPointer;
                var amb = envAmbient ?? new Vector3(0.42f, 0.42f, 0.44f);
                *(Vector4*)lDst = new Vector4(
                    lightCount,
                    game.SceneColorSrv != null ? 1f : 0f,
                    game.SceneColorWidth,
                    game.SceneColorHeight);
                *(Vector4*)(lDst + sizeof(Vector4)) = new Vector4(amb, 0f);
                var gDst = (LightGpu*)(lDst + 2 * sizeof(Vector4));
                for (var li = 0; li < lightCount; li++)
                {
                    var sl = sceneLights[li];
                    gDst[li] = new LightGpu
                    {
                        PosRange = new Vector4(sl.Position, sl.Range),
                        DirCosOut = new Vector4(sl.Direction, sl.CosOuter),
                        ColorInt = new Vector4(sl.Color, sl.Intensity),
                        Extra = new Vector4(sl.CosInner, sl.FalloffFactor, sl.Shape, 0f),
                    };
                }
            }
            ctx.Unmap(lightCb!, 0);

            var drew = false;
            if (screens.Length > 0)
            {
                if (order.Length < screens.Length)
                {
                    order = new int[screens.Length];
                    orderKeys = new float[screens.Length];
                }
                if (pendingGlows.Length < screens.Length)
                    pendingGlows = new int[screens.Length];

                for (var i = 0; i < screens.Length; i++)
                {
                    order[i] = i;
                    orderKeys[i] = ClosestPointDistSq(screens[i], cam.Position);
                }

                Array.Sort(orderKeys, order, 0, screens.Length);
                FixGlassDrawOrder(screens, order, screens.Length, cam.Position);

                var pendingGlowCount = 0;
                var drewSinceSceneCapture = false;

                for (var oi = screens.Length - 1; oi >= 0; oi--)
                {
                    var panelIdx = order[oi];
                    var panel = screens[panelIdx];
                    if (panel.ContentSrv == 0 && panel.FixtureMode <= 0) continue;

                    if (panel.FixtureMode == 2 && drewSinceSceneCapture && game.SceneColorSrv != null)
                    {
                        if (pendingGlowCount > 0 && psGlow is not null)
                        {
                            FlushPendingGlows(
                                ctx, cam, screens, width, height, reverseDepth, disableOcclusion,
                                uiRects, uiRectCount, directTargetRtv != null, ref pendingGlowCount);
                            drew = true;
                        }

                        if (directTargetRtv != null)
                        {
                            ctx.PSSetShaderResource(3, null!);
                            game.CaptureSceneColor(directTargetRtv);
                            if (game.SceneColorSrv != null)
                                ctx.PSSetShaderResource(3, game.SceneColorSrv);
                        }
                        else if (targetSrv != null && psBlit != null && premulBlend != null)
                        {
                            ctx.PSSetShaderResource(3, null!);
                            game.CaptureSceneColor();
                            if (game.SceneColorRtv != null && game.SceneColorSrv != null)
                            {
                                ctx.OMSetRenderTargets(game.SceneColorRtv);
                                ctx.RSSetViewport(0, 0, (int)game.SceneColorWidth, (int)game.SceneColorHeight);
                                ctx.RSSetScissorRect(0, 0, (int)game.SceneColorWidth, (int)game.SceneColorHeight);
                                ctx.OMSetBlendState(premulBlend, new Color4(0f, 0f, 0f, 0f), uint.MaxValue);
                                ctx.PSSetShader(psBlit);
                                ctx.PSSetShaderResource(0, targetSrv);
                                ctx.Draw(3, 0);
                                ctx.PSSetShaderResource(0, null!);
                                ctx.OMSetRenderTargets(targetRtv!);
                                ctx.RSSetViewport(0, 0, width, height);
                                ctx.OMSetBlendState(blend, new Color4(0f, 0f, 0f, 0f), uint.MaxValue);
                                ctx.PSSetShader(ps);
                                ctx.PSSetShaderResource(3, game.SceneColorSrv);
                            }
                        }

                        drewSinceSceneCapture = false;
                    }

                    if (panel.GlowSrv != 0 && panel.GlowStrength > 0.001f)
                        pendingGlows[pendingGlowCount++] = panelIdx;
                    var modeGradeW = panel.FixtureMode == 3
                        ? 6f
                        : (panel.FixtureMode == 2
                            ? 5f
                            : (panel.FixtureMode > 0
                                ? 4f
                                : (panel.Screensaver ? 3f : (panel.ClipOutside ? (panel.BlackBacking ? 2f : 1f) : 0f))));
                    var extraStandoff = panel.FixtureMode <= 0 && panel.ExtrudeMode > 0 && panel.MountMode > 0 && panel.Thickness > 0.0005f
                        ? Math.Clamp(panel.MountStandoff, 0f, 0.30f)
                        : 0f;
                    var panelTime = panel.FixtureMode == 2
                        ? timeSeconds * Math.Clamp(panel.GlassRainSpeed, 0.1f, 3.0f)
                        : timeSeconds;
                    var effectiveCurveRad = panel.FixtureMode != 1 && !(panel.FixtureMode <= 0 && panel.ExtrudeMode > 0)
                        ? Math.Clamp(panel.CurveDegrees, -180f, 180f) * (MathF.PI / 180f)
                        : 0f;
                    var p = new Params
                    {
                        ViewProj = cam.ViewProjection,
                        InvViewProj = cam.InverseViewProjection,
                        CamPos = new Vector4(cam.Position, panelTime),
                        Center = new Vector4(panel.Center, Math.Clamp(panel.Opacity, 0f, 1f)),
                        AxisX = new Vector4(panel.AxisX, panel.ExtrudeMode),
                        AxisY = new Vector4(panel.AxisY, panel.MountMode),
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
                            modeGradeW),
                        Tint = new Vector4(panel.Tint, panel.OffGlassSheen ? (panel.ReceiveLighting ? 3f : 2f) : (panel.ReceiveLighting ? 1f : 0f)),
                        Uv = new Vector4(panel.UvScale, MathF.Max(panel.Thickness, 0f) * 0.5f, panel.FixtureMode > 0 ? panel.FixtureLevel : extraStandoff),
                        Edge = new Vector4(panel.EdgeColour, panel.PowerAnim),
                        Change = new Vector4(
                            panel.NextSrv != 0 ? Math.Clamp(panel.ChangeProgress, 0f, 1f) : 0f,
                            panel.ChangeMode,
                            panel.NextUvScale.X,
                            panel.NextUvScale.Y),
                        Osd = panel.Osd,
                        LoadBar = panel.LoadBar,
                        MountBounds = panel.FixtureMode == 2
                            ? new Vector4(
                                Math.Clamp(panel.GlassRainSill, 0f, 0.5f),
                                Math.Clamp(panel.GlassRainStatic, 0f, 1f),
                                (panel.GlassFrameSides & 15) != 0 ? Math.Clamp(panel.GlassFrameWidth, 0.01f, 0.15f) : 0f,
                                panel.GlassFrameSides & 15)
                            : (panel.MountBounds.Z > panel.MountBounds.X && panel.MountBounds.W > panel.MountBounds.Y
                                ? panel.MountBounds
                                : new Vector4(0f, 0f, 1f, 1f)),
                        MountParams = (panel.FixtureMode >= 2 || panel.MountParams.X > 0.01f)
                            ? panel.MountParams
                            : new Vector4(0.85f, 0.85f, 0f, 2f),
                        Curve = new Vector4(effectiveCurveRad, panel.FixtureMode == 2 ? panel.GlassFrameStyle : 0f, panel.OverlaySrv != 0 ? 1f : 0f, Math.Clamp(panel.SheenStrength, 0f, 1.5f)),
                    };

                    if (!TryGetScissor(panel, cam, width, height, expandForGlow: false, out var sx, out var sy, out var sw, out var sh))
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

                    if (panel.OverlaySrv != 0)
                    {
                        Marshal.AddRef(panel.OverlaySrv);
                        using var overlayContent = new ID3D11ShaderResourceView(panel.OverlaySrv);
                        ctx.PSSetShaderResource(5, overlayContent);
                    }
                    else
                    {
                        ctx.PSSetShaderResource(5, null!);
                    }

                    if (panel.ContentSrv != 0)
                    {
                        Marshal.AddRef(panel.ContentSrv);
                        using var content = new ID3D11ShaderResourceView(panel.ContentSrv);
                        ctx.PSSetShaderResource(0, content);

                        var nextPtr = panel.NextSrv != 0 ? panel.NextSrv : panel.ContentSrv;
                        Marshal.AddRef(nextPtr);
                        using var nextContent = new ID3D11ShaderResourceView(nextPtr);
                        ctx.PSSetShaderResource(2, nextContent);

                        ctx.Draw(3, 0);
                    }
                    else
                    {
                        ctx.PSSetShaderResource(0, null!);
                        ctx.PSSetShaderResource(2, null!);
                        ctx.Draw(3, 0);
                    }
                    ctx.PSSetShaderResource(5, null!);
                    drew = true;
                    drewSinceSceneCapture = true;
                }

                if (pendingGlowCount > 0 && psGlow is not null)
                {
                    FlushPendingGlows(
                        ctx, cam, screens, width, height, reverseDepth, disableOcclusion,
                        uiRects, uiRectCount, directTargetRtv != null, ref pendingGlowCount);
                    drew = true;
                }
            }

            if (beams.Length > 0)
            {
                ctx.PSSetShaderResource(0, null!);
                ctx.PSSetShaderResource(2, null!);
                ctx.PSSetShaderResource(4, null!);
                ctx.OMSetBlendState(additiveBlend, new Color4(0f, 0f, 0f, 0f), uint.MaxValue);
                ctx.PSSetShader(psBeam);
                ctx.PSSetConstantBuffer(2, beamCb);

                for (var bi = 0; bi < beams.Length; bi++)
                {
                    var b = beams[bi];
                    if (b.Level <= 0.002f || b.Density <= 0.002f) continue;

                    var dir = b.Direction.LengthSquared() > 1e-6f
                        ? Vector3.Normalize(b.Direction)
                        : -Vector3.UnitY;
                    var halfRad = Math.Clamp(b.HalfAngleRad, 0.008f, 1.48f);
                    var bp = new BeamParams
                    {
                        ViewProj = cam.ViewProjection,
                        InvViewProj = cam.InverseViewProjection,
                        CamPos = new Vector4(cam.Position, timeSeconds),
                        ApexRange = new Vector4(b.Position, Math.Clamp(b.Range, 0.5f, 35f)),
                        DirTan = new Vector4(dir, MathF.Tan(halfRad)),
                        ColorDens = new Vector4(Vector3.Clamp(b.Color, Vector3.Zero, Vector3.One), b.Density * Math.Clamp(b.Level, 0f, 1f)),
                        Flags = new Vector4(
                            reverseDepth ? 1f : 0f,
                            disableOcclusion ? 1f : 0f,
                            game.RenderWidth > 0 ? game.RenderWidth : width,
                            game.RenderHeight > 0 ? game.RenderHeight : height),
                        Flags2 = new Vector4(uiRectCount, MathF.Cos(halfRad), Math.Clamp(b.Level, 0f, 1f), 0f),
                    };

                    if (!TryGetBeamScissor(b.Position, dir, bp.ApexRange.W, bp.DirTan.W, cam, width, height,
                            out var bx, out var by, out var bw, out var bh))
                        (bx, by, bw, bh) = (0, 0, width, height);
                    ctx.RSSetScissorRect(bx, by, bw, bh);

                    var bMapped = ctx.Map(beamCb!, MapMode.WriteDiscard);
                    unsafe
                    {
                        var dst = (byte*)bMapped.DataPointer;
                        *(BeamParams*)dst = bp;
                        var rectDst = (Vector4*)(dst + Marshal.SizeOf<BeamParams>());
                        for (var r = 0; r < uiRectCount; r++) rectDst[r] = uiRects[r];
                    }
                    ctx.Unmap(beamCb!, 0);

                    ctx.Draw(3, 0);
                    drew = true;
                }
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

            ctx.PSSetShaderResource(0, null!);
            ctx.PSSetShaderResource(1, null!);
            ctx.PSSetShaderResource(2, null!);
            ctx.PSSetShaderResource(3, null!);
            ctx.PSSetShaderResource(4, null!);
            ctx.PSSetShaderResource(5, null!);
            ctx.OMSetRenderTargets(savedRtvs, savedDsv);
            foreach (var r in savedRtvs) r?.Dispose();
            savedRtvs[0] = null!;
            savedDsv?.Dispose();
        }
    }

    private void FlushPendingGlows(
        ID3D11DeviceContext ctx,
        GameView.CameraState cam,
        ReadOnlySpan<Panel> screens,
        int width, int height,
        bool reverseDepth, bool disableOcclusion,
        ReadOnlySpan<Vector4> uiRects, int uiRectCount,
        bool isDirectTarget,
        ref int pendingGlowCount)
    {
        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(2, null!);
        ctx.OMSetBlendState(
            isDirectTarget ? glowBlend : (glowBlendOffscreen ?? glowBlend),
            new Color4(0f, 0f, 0f, 0f),
            uint.MaxValue);
        ctx.PSSetShader(psGlow);

        for (var gi = 0; gi < pendingGlowCount; gi++)
        {
            var panel = screens[pendingGlows[gi]];
            if (panel.GlowSrv == 0 || panel.GlowStrength <= 0.001f) continue;

            var gp = new Params
            {
                ViewProj = cam.ViewProjection,
                InvViewProj = cam.InverseViewProjection,
                CamPos = new Vector4(cam.Position, Math.Clamp(panel.GlowStrength, 0f, 1f)),
                Center = new Vector4(panel.Center, Math.Clamp(panel.Opacity, 0f, 1f)),
                AxisX = new Vector4(panel.AxisX, 0f),
                AxisY = new Vector4(panel.AxisY, 0f),
                Flags = new Vector4(
                    reverseDepth ? 1f : 0f,
                    disableOcclusion ? 1f : 0f,
                    game.RenderWidth > 0 ? game.RenderWidth : width,
                    game.RenderHeight > 0 ? game.RenderHeight : height),
                Flags2 = new Vector4(uiRectCount, MathF.Max(panel.Brightness, 0f), 0f, 0f),
                Tint = new Vector4(panel.Tint, 0f),
                Uv = new Vector4(panel.UvScale, 0f, 0f),
                MountBounds = new Vector4(0f, 0f, 1f, 1f),
                Curve = new Vector4(
                    panel.FixtureMode != 1 && !(panel.FixtureMode <= 0 && panel.ExtrudeMode > 0)
                        ? Math.Clamp(panel.CurveDegrees, -180f, 180f) * (MathF.PI / 180f)
                        : 0f,
                    0f, 0f, 0f),
            };

            if (!TryGetScissor(panel, cam, width, height, expandForGlow: true, out var sx, out var sy, out var sw, out var sh))
                (sx, sy, sw, sh) = (0, 0, width, height);
            ctx.RSSetScissorRect(sx, sy, sw, sh);

            var mapped = ctx.Map(cb!, MapMode.WriteDiscard);
            unsafe
            {
                var dst = (byte*)mapped.DataPointer;
                *(Params*)dst = gp;

                var rectDst = (Vector4*)(dst + Marshal.SizeOf<Params>());
                for (var r = 0; r < uiRectCount; r++) rectDst[r] = uiRects[r];
            }
            ctx.Unmap(cb!, 0);

            Marshal.AddRef(panel.GlowSrv);
            using var glowContent = new ID3D11ShaderResourceView(panel.GlowSrv);
            ctx.PSSetShaderResource(4, glowContent);
            ctx.Draw(3, 0);
        }

        ctx.PSSetShaderResource(4, null!);
        pendingGlowCount = 0;
        ctx.OMSetBlendState(blend, new Color4(0f, 0f, 0f, 0f), uint.MaxValue);
        ctx.PSSetShader(ps);
    }

    private static float ClosestPointDistSq(Panel panel, Vector3 camPos)
    {
        if (MathF.Abs(panel.CurveDegrees) > 0.3f)
            return Vector3.DistanceSquared(panel.Center, camPos);

        var lx = panel.AxisX.Length();
        var ly = panel.AxisY.Length();
        if (lx < 1e-4f || ly < 1e-4f)
            return Vector3.DistanceSquared(panel.Center, camPos);

        var nx = panel.AxisX / lx;
        var ny = panel.AxisY / ly;
        var d = camPos - panel.Center;
        var tx = Math.Clamp(Vector3.Dot(d, nx), -lx, lx);
        var ty = Math.Clamp(Vector3.Dot(d, ny), -ly, ly);
        var closest = panel.Center + nx * tx + ny * ty;
        return Vector3.DistanceSquared(closest, camPos);
    }

    private static void FixGlassDrawOrder(ReadOnlySpan<Panel> screens, int[] order, int count, Vector3 camPos)
    {
        var anyGlass = false;
        for (var i = 0; i < count; i++)
        {
            if (screens[i].FixtureMode == 2)
            {
                anyGlass = true;
                break;
            }
        }
        if (!anyGlass) return;

        for (var pass = 0; pass < count; pass++)
        {
            var swapped = false;
            for (var a = 0; a < count; a++)
            {
                for (var b = a + 1; b < count; b++)
                {
                    var pa = screens[order[a]];
                    var pb = screens[order[b]];
                    var ga = pa.FixtureMode == 2;
                    var gb = pb.FixtureMode == 2;
                    if (ga == gb) continue;

                    if (ga)
                    {
                        var n = Vector3.Cross(pa.AxisX, pa.AxisY);
                        if (n.LengthSquared() < 1e-8f) continue;
                        var camSide = Vector3.Dot(camPos - pa.Center, n);
                        var pSide = Vector3.Dot(pb.Center - pa.Center, n);
                        if (camSide * pSide > 1e-4f)
                        {
                            (order[a], order[b]) = (order[b], order[a]);
                            swapped = true;
                        }
                    }
                    else
                    {
                        var n = Vector3.Cross(pb.AxisX, pb.AxisY);
                        if (n.LengthSquared() < 1e-8f) continue;
                        var camSide = Vector3.Dot(camPos - pb.Center, n);
                        var pSide = Vector3.Dot(pa.Center - pb.Center, n);
                        if (camSide * pSide < -1e-4f)
                        {
                            (order[a], order[b]) = (order[b], order[a]);
                            swapped = true;
                        }
                    }
                }
            }
            if (!swapped) break;
        }
    }

    private static bool TryGetScissor(
        Panel panel, GameView.CameraState cam, int width, int height,
        bool expandForGlow,
        out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;

        var c = panel.Center;
        var ax = panel.AxisX;
        var ay = panel.AxisY;
        if (expandForGlow)
        {
            var expand = 1f + 2f * ImageDecode.GlowPadFraction;
            ax *= expand;
            ay *= expand;
        }

        var totalDepth = MathF.Max(panel.Thickness, 0f)
            + (panel.FixtureMode <= 0 && panel.ExtrudeMode > 0 && panel.MountMode > 0 && panel.Thickness > 0.0005f
                ? Math.Clamp(panel.MountStandoff, 0f, 0.30f)
                : 0f);

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        if (panel.FixtureMode != 1 && !(panel.FixtureMode <= 0 && panel.ExtrudeMode > 0) && MathF.Abs(panel.CurveDegrees) > 0.3f)
        {
            var lx = panel.AxisX.Length();
            var ly = panel.AxisY.Length();
            if (lx < 1e-4f || ly < 1e-4f) return false;
            var nx = panel.AxisX / lx;
            var ny = panel.AxisY / ly;
            var n = Vector3.Cross(nx, ny);
            var nLen = n.Length();
            if (nLen < 1e-6f) return false;
            n /= nLen;

            var phi = Math.Clamp(panel.CurveDegrees, -180f, 180f) * (MathF.PI / 180f);
            var absPhi = MathF.Abs(phi);
            var halfPhi = absPhi * 0.5f;
            var sgn = phi >= 0f ? 1f : -1f;
            var rFront = (2f * lx) / absPhi;
            var cz = sgn * rFront;
            var arcHalfPhi = expandForGlow ? MathF.Min(halfPhi * (1f + 2f * ImageDecode.GlowPadFraction), 3.10f) : halfPhi;
            var hasDepth = totalDepth > 0.0005f;
            var rBack = sgn > 0f ? rFront + totalDepth : MathF.Max(rFront - totalDepth, 0.02f);

            const int segs = 9;
            for (var si = 0; si < segs; si++)
            {
                var frac = si / (float)(segs - 1);
                var theta = -arcHalfPhi + 2f * arcHalfPhi * frac;
                var st = MathF.Sin(theta);
                var ct = MathF.Cos(theta);

                var fx = rFront * st;
                var fz = cz - sgn * rFront * ct;
                var topF = c + nx * fx + ay + n * fz;
                var botF = c + nx * fx - ay + n * fz;
                if (!ProjectCorner(topF, cam.ViewProjection, width, height, ref minX, ref minY, ref maxX, ref maxY)) return false;
                if (!ProjectCorner(botF, cam.ViewProjection, width, height, ref minX, ref minY, ref maxX, ref maxY)) return false;

                if (hasDepth)
                {
                    var bx = rBack * st;
                    var bz = cz - sgn * rBack * ct;
                    var topB = c + nx * bx + ay + n * bz;
                    var botB = c + nx * bx - ay + n * bz;
                    if (!ProjectCorner(topB, cam.ViewProjection, width, height, ref minX, ref minY, ref maxX, ref maxY)) return false;
                    if (!ProjectCorner(botB, cam.ViewProjection, width, height, ref minX, ref minY, ref maxX, ref maxY)) return false;
                }
            }
        }
        else
        {
            var back = Vector3.Normalize(Vector3.Cross(ax, ay)) * totalDepth;

            Span<Vector3> corners = stackalloc Vector3[8];
            corners[0] = c - ax + ay;
            corners[1] = c + ax + ay;
            corners[2] = c + ax - ay;
            corners[3] = c - ax - ay;
            corners[4] = corners[0] - back;
            corners[5] = corners[1] - back;
            corners[6] = corners[2] - back;
            corners[7] = corners[3] - back;

            foreach (var world in corners)
            {
                if (!ProjectCorner(world, cam.ViewProjection, width, height, ref minX, ref minY, ref maxX, ref maxY)) return false;
            }
        }

        var l = Math.Clamp((int)MathF.Floor(minX) - 1, 0, width);
        var t = Math.Clamp((int)MathF.Floor(minY) - 1, 0, height);
        var r = Math.Clamp((int)MathF.Ceiling(maxX) + 1, 0, width);
        var b = Math.Clamp((int)MathF.Ceiling(maxY) + 1, 0, height);

        if (r <= l || b <= t) return false;

        x = l; y = t; w = r - l; h = b - t;
        return true;
    }

    private static bool ProjectCorner(
        Vector3 world, Matrix4x4 viewProj, int width, int height,
        ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), viewProj);
        if (clip.W <= 0.0001f) return false;

        var px = (clip.X / clip.W * 0.5f + 0.5f) * width;
        var py = (0.5f - clip.Y / clip.W * 0.5f) * height;

        minX = MathF.Min(minX, px); maxX = MathF.Max(maxX, px);
        minY = MathF.Min(minY, py); maxY = MathF.Max(maxY, py);
        return true;
    }

    private static bool TryGetBeamScissor(
        Vector3 apex, Vector3 dir, float range, float tanHalfAngle,
        GameView.CameraState cam, int width, int height,
        out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;
        var up = MathF.Abs(Vector3.Dot(dir, Vector3.UnitY)) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        var rx = Vector3.Normalize(Vector3.Cross(up, dir));
        var ry = Vector3.Normalize(Vector3.Cross(dir, rx));
        var farCenter = apex + dir * range;
        var rad = range * tanHalfAngle;

        Span<Vector3> pts = stackalloc Vector3[5];
        pts[0] = apex;
        pts[1] = farCenter - rx * rad - ry * rad;
        pts[2] = farCenter + rx * rad - ry * rad;
        pts[3] = farCenter + rx * rad + ry * rad;
        pts[4] = farCenter - rx * rad + ry * rad;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        foreach (var world in pts)
        {
            var clip = Vector4.Transform(new Vector4(world, 1f), cam.ViewProjection);
            if (clip.W <= 0.0001f) return false;
            var px = (clip.X / clip.W * 0.5f + 0.5f) * width;
            var py = (0.5f - clip.Y / clip.W * 0.5f) * height;
            minX = MathF.Min(minX, px); maxX = MathF.Max(maxX, px);
            minY = MathF.Min(minY, py); maxY = MathF.Max(maxY, py);
        }

        var l = Math.Clamp((int)MathF.Floor(minX) - 2, 0, width);
        var t = Math.Clamp((int)MathF.Floor(minY) - 2, 0, height);
        var r = Math.Clamp((int)MathF.Ceiling(maxX) + 2, 0, width);
        var b = Math.Clamp((int)MathF.Ceiling(maxY) + 2, 0, height);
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
        glowBlendOffscreen?.Dispose();
        glowBlend?.Dispose();
        additiveBlend?.Dispose();
        premulBlend?.Dispose();
        blend?.Dispose();
        sampler?.Dispose();
        beamCb?.Dispose();
        lightCb?.Dispose();
        cb?.Dispose();
        psBlit?.Dispose();
        psGlow?.Dispose();
        psBeam?.Dispose();
        ps?.Dispose();
        vs?.Dispose();
        initStage = 0;
        Initialised = false;
    }
}
