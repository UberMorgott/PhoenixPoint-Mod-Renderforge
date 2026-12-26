// Code-only scene stylization. Ordinals cross the managed/native ABI; append only.
#pragma once

struct SceneStyleParams
{
    unsigned mode;       // 0 = Off, 1 = Cartoon, 2 = PixelArt
    float strength;      // 0..1 blend; zero bypasses the style
    unsigned pixelSize;  // output pixels per block, 2..16
};

inline bool SceneStyleEnabled(const SceneStyleParams& style)
{
    return style.mode >= 1 && style.mode <= 2 && style.strength > 0.0f;
}

// Included as a string fragment after the shared shader's resources, cbuffer, L(), StyleDisplay/StyleLinear and RcasDisp().
// Edges are image contrast, not depth/normal silhouettes: this is a cartoon post filter, not material cel shading.
#define RF_SCENE_STYLE_HLSL R"hlsl(
float StyleLuma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }
// Sharpened display-referred sample: preserves Sharpness under 100% Cartoon and PixelArt while keeping blocks uniform.
float3 StyleSample(int2 p) { return RcasDisp(p); }
// PixelArt block-centre snap: the one sample every pixel of a block is drawn from. Also used by the clarity mask
// (Grade.h), so both stay block-uniform.
int2 StyleBlockCentre(int2 p) { int block = int(max(pixelSize, 2u)); return (p / block) * block + block / 2; }
float3 Stylize(int2 p, float3 original) {
    if (styleMode == 0 || styleStrength <= 0.0) return original;
    float3 c;
    if (styleMode == 2) {
        // Retain small material/lighting differences; the grid supplies the style, not a coarse eight-level palette.
        c = floor(StyleSample(StyleBlockCentre(p)) * 31.0 + 0.5) / 31.0;
    } else {
        // A small cross smooths fine texture before banding. Ink uses the sharpened local contrast.
        int radius = max(1, int(H / 720));
        float3 e = StyleDisplay(original);
        float3 b = StyleSample(p + int2(0, -radius)), d = StyleSample(p + int2(-radius, 0));
        float3 f = StyleSample(p + int2(radius, 0)), h = StyleSample(p + int2(0, radius));
        c = (e * 4.0 + b + d + f + h) / 8.0;
        float y = StyleLuma(c);
        float band = (floor(saturate(y) * 5.0) + 0.5) / 5.0;
        c *= lerp(1.0, band / max(y, 0.04), 0.75);
        float edge = max(abs(StyleLuma(b) - StyleLuma(h)), abs(StyleLuma(d) - StyleLuma(f)));
        c *= 1.0 - 0.85 * smoothstep(0.08, 0.24, edge);
    }
    // Blend in display space on both D3D11 and D3D12 FP16 so partial strength matches; skip lerp at 100% so PixelArt blocks stay exact.
    float3 blended = styleStrength >= 1.0 ? c : lerp(StyleDisplay(original), c, styleStrength);
    return StyleLinear(blended);
}
)hlsl"
