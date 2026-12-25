// The steps of ToneProcessor.cs, which is the definition, for the preview of the editor. A test compares both.
// Pixels are whole numbers here too (0xFFRRGGBB), rounded in the same places: a graphics card may round its own way when it
// writes colours, and sharpening makes a difference of one level four times bigger.

Texture2D<uint> Picture : register(t0);
Texture2D<float4> Tables : register(t1); // exposure, white balance and the way back to sRGB of each of the 256 levels
RWTexture2D<uint> Result : register(u0);

cbuffer Numbers : register(b0)
{
    uint2 Size;
    float2 Centre;
    float Farthest;
    float Vignette;
    float Sharpness;
    uint HasTone;
    float Shadows;
    float Highlights;
    float Gamma; // 1 when the tables have it
    float Contrast;
    float Vibrance;
    float Saturation;
    float Grey;
    uint HasLight;
};

static const float3 LumaOf = float3(0.2126, 0.7152, 0.0722);

float Smooth(float from, float to, float x)
{
    float t = saturate((x - from) / (to - from));
    return t * t * (3 - 2 * t);
}

uint3 Levels(uint pixel) { return uint3(pixel >> 16, pixel >> 8, pixel) & 255; }

uint Pixel(uint3 levels) { return 0xFF000000 | (levels.r << 16) | (levels.g << 8) | levels.b; }

uint3 ToneOf(uint3 levels)
{
    float3 c = float3(Tables[uint2(levels.r, 0)].r, Tables[uint2(levels.g, 0)].g, Tables[uint2(levels.b, 0)].b);
    if (HasLight)
    {
        float l = dot(LumaOf, c);
        float target = saturate(l
            + 0.35 * Shadows * (1 - Smooth(0, 0.55, l)) * (Shadows > 0 ? 1 - l : l)
            + 0.35 * Highlights * Smooth(0.45, 1, l) * (Highlights > 0 ? 1 - l : l));
        c = l > 1e-4 ? c * (target / l) : target.xxx;
    }

    if (Gamma != 1)
    {
        c = saturate(c);
        c = c > 0 ? pow(c, Gamma) : 0;
    }

    if (Contrast != 1) c = (c - 0.5) * Contrast + 0.5;
    if (Vibrance != 0 || Saturation != 1)
    {
        float l = dot(LumaOf, c);
        float saturation = saturate(max(c.r, max(c.g, c.b)) - min(c.r, min(c.g, c.b)));
        c = l + (c - l) * max(0, Saturation * (1 + Vibrance * (1 - saturation)));
    }

    if (Grey > 0) c += (dot(LumaOf, c) - c) * Grey;
    return uint3(saturate(c) * 255 + 0.5);
}

[numthreads(8, 8, 1)]
void Tone(uint3 at : SV_DispatchThreadID)
{
    if (any(at.xy >= Size)) return;
    uint3 levels = Levels(Picture[at.xy]);
    if (HasTone) levels = ToneOf(levels);
    if (Vignette > 0)
    {
        float2 d = float2(at.xy) - Centre;
        levels = uint3(min(levels * (1 - Vignette * 0.85 * Smooth(0.35, 1.05, sqrt(d.x * d.x + d.y * d.y) / Farthest)) + 0.5, 255));
    }

    Result[at.xy] = Pixel(levels);
}

[numthreads(8, 8, 1)]
void Sharpen(uint3 at : SV_DispatchThreadID)
{
    if (any(at.xy >= Size)) return;
    uint pixel = Picture[at.xy];
    if (all(at.xy > 0) && all(at.xy + 1 < Size)) // the edges stay as they are
    {
        uint3 around = Levels(Picture[at.xy - uint2(1, 0)]) + Levels(Picture[at.xy + uint2(1, 0)]) + Levels(Picture[at.xy - uint2(0, 1)]) + Levels(Picture[at.xy + uint2(0, 1)]);
        pixel = Pixel(uint3(clamp(round(Levels(pixel) * (1 + 4 * Sharpness) - Sharpness * around), 0, 255)));
    }

    Result[at.xy] = pixel;
}
