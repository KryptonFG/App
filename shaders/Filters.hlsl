// Filters.hlsl — audio-reactive fullscreen filter chain for ARM-Overlay.
// ONE pass, ONE pixel shader: all active filters are applied sequentially inside a single
// shader using a fixed-size parameter array (no per-filter RTV ping-pong → minimal GPU cost).
// Compile at build time with:  fxc /T ps_5_0 /E PS_Main Filters.hlsl /Fh Filters_generated.h
// (or D3DCompile at runtime — OverlayRenderer uses D3DCompile via Vortice when no blob is shipped).

#define MAX_FILTERS 16

struct FilterParam
{
    int   kind;        // must match C# FilterKind enum
    int   blendMode;   // 0 lerp, 1 add, 2 multiply, 3 screen, 4 overlay
    float amount;      // final audio-modulated strength 0..1
    float baseValue;   // static component (-1..1)
};

cbuffer PerFrame : register(b0)
{
    float  g_globalIntensity;   // master mix
    float  g_aspect;
    float2 g_texel;             // 1/width, 1/height
    float  g_time;              // seconds, for grain/wave animation
    float  g_audioLevel;        // RMS (debug)
    uint   g_activeCount;
    uint   g_flags;             // bit0 captureAlive, bit1 hud

    // NOTE: HLSL std140-style packing would expand each float4 FilterParam to 16 bytes anyway,
    // but we deliberately declare the cbuffer as a flat float array so the C# staging buffer
    // (8 header floats + 4 floats per filter, no padding) maps 1:1 without layout surprises.
    float  g_raw[8 + MAX_FILTERS * 4];
};

// Accessor matching the C# writer in FilterEngine.BuildConstantBuffer.
FilterParam GetFilter(uint i)
{
    int o = 8 + int(i) * 4;
    FilterParam f;
    f.kind      = asint(g_raw[o + 0]);
    f.blendMode = asint(g_raw[o + 1]);
    f.amount    = g_raw[o + 2];
    f.baseValue = g_raw[o + 3];
    return f;
}

Texture2D    g_src   : register(t0);
SamplerState g_samp0 : register(s0);

// ---------- helpers ----------
float3 BlendOne(float3 base, float3 effect, int mode, float t)
{
    t = saturate(t * g_globalIntensity);
    float3 r;
    if      (mode == 1) r = base + effect * t;                       // add
    else if (mode == 2) r = lerp(base, base * (effect * 2), t);      // multiply-ish
    else if (mode == 3) r = lerp(base, 1 - (1 - base) * (1 - effect), t); // screen
    else if (mode == 4)                                             // overlay
    {
        float3 o = (base < 0.5) ? (2 * base * effect) : (1 - 2 * (1 - base) * (1 - effect));
        r = lerp(base, o, t);
    }
    else r = lerp(base, effect, t);                                  // lerp
    return r;
}

float3 Rgb2Hsv(float3 c){ float4 K = float4(0,-1.0/3.0,2.0/3.0,-1.0);
    float4 p = lerp(float4(c.xy, K.w, K.z), float4(c.yx, K.x, K.y), step(c.x, c.y));
    float4 q = lerp(float4(p.xyw, c.z), float4(c.z, p.yzx), step(p.x, c.z));
    float d = q.x - min(q.w, q.y); float e = 1.0e-10;
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x); }

float3 Hsv2Rgb(float3 c){ float4 K = float4(1, 2.0/3.0, 1.0/3.0, 3.0);
    float3 p = abs(frac(c.xxx + K.xyz) * 6.0 - K.www);
    return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y); }

float Hash21(float2 p){ p = frac(p * float2(123.34, 456.21)); p += dot(p, p + 45.32); return frac(p.x * p.y); }

// ---------- individual filter bodies (each returns the "effect image" to be blended) ----------
float3 F_Brightness(float3 c, float amt, float b){ return saturate(c + (b + amt * 0.8)); }
float3 F_Contrast   (float3 c, float amt, float b){ float k = 1 + b * 0.5 + amt * 0.9; return saturate((c - 0.5) * k + 0.5); }
float3 F_Saturation (float3 c, float amt, float b){ float s = 1 + b + amt * 1.5; float g = dot(c, float3(0.2126,0.7152,0.0722)); return saturate(lerp(g.xxx, c, s)); }
float3 F_HueShift   (float3 c, float amt, float b){ float3 h = Rgb2Hsv(c); h.x = frac(h.x + b * 0.5 + amt * 0.25); return Hsv2Rgb(h); }
float3 F_Vignette   (float3 c, float2 uv, float amt, float b){ float2 d = uv - 0.5; float v = 1 - saturate(dot(d,d) * (2.2 + b)) * (0.3 + amt * 0.9); return c * v; }
float3 F_Temperature(float3 c, float amt, float b){ float t = b + amt; return saturate(c * float3(1 + t*0.25, 1, 1 - t*0.25)); }
float3 F_Gamma      (float3 c, float amt, float b){ float gm = 1/(1.0 + b*0.5 + amt*0.8); return pow(max(c,0), gm); }
float3 F_NightMode  (float3 c, float amt, float b){ float k = amt + b*0.5; return saturate(lerp(c, c * float3(1.1, 0.95, 0.6), k)); }
float3 F_Posterize  (float3 c, float amt, float b){ float levels = max(2, floor(lerp(64, 3, amt))); return floor(c*levels)/levels; }
float3 F_Colorblind (float3 c, float amt, float b){ // deuteranopia-ish compensation mixed by amount
    float3 l = mul(c, float3x3(0.625,0.7,0, 0.7,0.625,0, 0,0.3,1.0));
    return lerp(c, l, amt); }
float3 F_Scanlines  (float3 c, float2 uv, float amt, float b){ float sl = 0.5 + 0.5*sin(uv.y * 900.0); return c * (1 - sl * amt * 0.45); }
float3 F_Grain      (float3 c, float2 uv, float amt){ float n = Hash21(uv * 1024 + g_time * 37.13) - 0.5; return saturate(c + n * amt * 0.35); }
float3 F_EdgeDetect (ID3D11SamplerState S, float3 c, float2 uv, float amt){
    float3 tl=g_src.Sample(S,uv+float2(-g_texel.x,-g_texel.y)), t=g_src.Sample(S,uv+float2(0,-g_texel.y)),
           tr=g_src.Sample(S,uv+float2(g_texel.x,-g_texel.y)),  l=g_src.Sample(S,uv+float2(-g_texel.x,0)),
           r=g_src.Sample(S,uv+float2(g_texel.x,0)), bl=g_src.Sample(S,uv+float2(-g_texel.x,g_texel.y)),
           b2=g_src.Sample(S,uv+float2(0,g_texel.y)), br=g_src.Sample(S,uv+float2(g_texel.x,g_texel.y));
    float3 gx = (tr + 2*r + br) - (tl + 2*l + bl);
    float3 gy = (bl + 2*b2 + br) - (tl + 2*t + tr);
    float3 e = sqrt(gx*gx + gy*gy);
    return lerp(c, saturate(e * 2.0), amt); }
float3 F_Pixelate(ID3D11SamplerState S, float3 c, float2 uv, float amt){
    float cells = lerp(640, 12, amt); float2 px = floor(uv * cells) / cells + 0.5/cells;
    return g_src.Sample(S, px); }
float3 F_Warp(ID3D11SamplerState S, float2 uv, float amt, out bool sampled){
    if (amt <= 0.001) { sampled=false; return 0; }
    float2 w = float2(sin(uv.y*22.0 + g_time*3.0), cos(uv.x*18.0 + g_time*2.3)) * g_texel * 40.0 * amt;
    sampled = true; return g_src.Sample(S, uv + w); }
float3 F_Ca(ID3D11SamplerState S, float2 uv, float amt){
    float o = amt * 6.0;
    float r = g_src.Sample(S, uv + float2(o,0)*g_texel.x*8).r;
    float g = g_src.Sample(S, uv).g;
    float b = g_src.Sample(S, uv - float2(o,0)*g_texel.x*8).b;
    return float3(r,g,b); }
float3 F_Blur(ID3D11SamplerState S, float3 c, float2 uv, float amt){
    float rad = amt * 3.0; float3 acc=0; float wsum=0;
    [unroll] for (int i=-2;i<=2;i++) [unroll] for (int j=-2;j<=2;j++){
        float w = 1.0 - length(float2(i,j))/3.0; acc += g_src.Sample(S, uv + float2(i,j)*g_texel*rad*2)*w; wsum+=w; }
    return lerp(c, acc/wsum, min(amt*1.6,1)); }
float3 F_Sharpen(ID3D11SamplerState S, float3 c, float2 uv, float amt){
    float3 blur = (g_src.Sample(S,uv+float2(g_texel.x,0)) + g_src.Sample(S,uv-float2(g_texel.x,0))
                 + g_src.Sample(S,uv+float2(0,g_texel.y)) + g_src.Sample(S,uv-float2(0,g_texel.y))) * 0.25;
    return saturate(c + (c - blur) * amt * 2.2); }
float3 F_Bloom(ID3D11SamplerState S, float3 c, float2 uv, float amt){
    float3 acc=0; [unroll] for(int i=-2;i<=2;i++) [unroll] for(int j=-2;j<=2;j++){
        float3 s = g_src.Sample(S, uv + float2(i,j)*g_texel*4.0);
        acc += max(s - 0.75, 0); }
    return saturate(c + acc * amt * 0.25); }

// ---------- main ----------
float4 PS_Main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_TARGET
{
    SamplerState S = g_samp0;
    float3 c = g_src.Sample(S, uv);

    for (uint i = 0u; i < g_activeCount && i < MAX_FILTERS; ++i)
    {
        FilterParam f = GetFilter(i);
        float3 outc = c;
        bool warped = false;
        switch (f.kind)
        {
            case 0:  outc = F_Brightness(c, f.amount, f.baseValue); break;
            case 1:  outc = F_Contrast  (c, f.amount, f.baseValue); break;
            case 2:  outc = F_Saturation(c, f.amount, f.baseValue); break;
            case 3:  outc = F_HueShift  (c, f.amount, f.baseValue); break;
            case 4:  outc = F_Vignette  (c, uv, f.amount, f.baseValue); break;
            case 5:  outc = F_Temperature(c, f.amount, f.baseValue); break;
            case 6:  outc = F_Gamma(c, f.amount, f.baseValue); break;
            case 7:  outc = F_Sharpen(S, c, uv, f.amount); break;
            case 8:  outc = F_Blur(S, c, uv, f.amount); break;
            case 9:  outc = F_Bloom(S, c, uv, f.amount); break;
            case 10: outc = F_Ca(S, uv, f.amount); break;
            case 11: outc = F_Grain(c, uv, f.amount); break;
            case 12: outc = F_Scanlines(c, uv, f.amount, f.baseValue); break;
            case 13: outc = F_Posterize(c, f.amount, f.baseValue); break;
            case 14: outc = F_NightMode(c, f.amount, f.baseValue); break;
            case 15: outc = F_Colorblind(c, f.amount, f.baseValue); break;
            case 16: outc = F_EdgeDetect(S, c, uv, f.amount); break;
            case 17: outc = F_Pixelate(S, c, uv, f.amount); break;
            case 18: { float3 w = F_Warp(S, uv, f.amount + abs(f.baseValue)*0.2, warped); if (warped) outc = w; } break;
        }
        c = BlendOne(c, outc, f.blendMode, 1.0);
    }

    // HUD strip (optional): thin bottom bar showing global audio level
    if ((g_flags & 2u) != 0u && uv.y > 0.985)
        c = lerp(c, float3(0.1, 0.9, 0.4), g_audioLevel);

    return float4(saturate(c), 1.0);
}
