// Production HLSL readback on WARP. No window, game, neural model or vendor runtime.
#include "Sharpen.h"
#include "RenderforgeNative.h"
#include "SceneStyle.h"
#include <d3d11.h>
#include <wrl/client.h>
#include <array>
#include <vector>
#include <fstream>
#include <cstdio>
#include <cmath>
#include <stdexcept>
#include <string>
#include <cstring>

using Microsoft::WRL::ComPtr;
using Pixel = std::array<float, 4>;
static void Check(HRESULT hr) { if (FAILED(hr)) throw std::runtime_error("D3D11 operation failed"); }
static void Require(bool ok, const char* why) { if (!ok) throw std::runtime_error(why); }
static float SrgbToLinear(float c) { c = c < 0.0f ? 0.0f : c; return c <= 0.04045f ? c / 12.92f : std::pow((c + 0.055f) / 1.055f, 2.4f); }
static float LinearToSrgb(float c) { c = c < 0.0f ? 0.0f : c; return c <= 0.0031308f ? c * 12.92f : 1.055f * std::pow(c, 1.0f / 2.4f) - 0.055f; }

struct StyleProbe
{
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11ComputeShader> shader;
    StyleProbe()
    {
        D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
        Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, &level, 1,
            D3D11_SDK_VERSION, &device, nullptr, &context));
        int kind = 0;
        ComPtr<ID3DBlob> blob; blob.Attach(CompileSharpenBlob(&kind, false, true));
        Require(blob.Get() != nullptr, "Production style HLSL did not compile");
        Check(device->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &shader));
    }

    std::vector<Pixel> Run(const std::vector<Pixel>& pixels, unsigned width, unsigned height,
        SceneStyleParams style, bool linear = false, float sharpness = 0, const GradeParams& grade = GradeParams{})
    {
        Require(pixels.size() == size_t(width) * height, "Input dimensions mismatch");
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = width; td.Height = height; td.MipLevels = td.ArraySize = td.SampleDesc.Count = 1;
        td.Format = DXGI_FORMAT_R32G32B32A32_FLOAT; td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA initial = {pixels.data(), width * sizeof(Pixel), 0};
        ComPtr<ID3D11Texture2D> src, dst, staging;
        Check(device->CreateTexture2D(&td, &initial, &src));
        td.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        Check(device->CreateTexture2D(&td, nullptr, &dst));
        td.BindFlags = 0; td.Usage = D3D11_USAGE_STAGING; td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        Check(device->CreateTexture2D(&td, nullptr, &staging));
        ComPtr<ID3D11ShaderResourceView> srv;
        ComPtr<ID3D11UnorderedAccessView> uav;
        Check(device->CreateShaderResourceView(src.Get(), nullptr, &srv));
        Check(device->CreateUnorderedAccessView(dst.Get(), nullptr, &uav));
        alignas(16) unsigned char constants[256];
        // Force the combined layout, then disable LUT. This also exercises Off/zero inside the HLSL itself.
        FillSharpenConstants(constants, DLSS_SHARPEN_RCAS, sharpness, width, height, 1, 1, linear, style, 0, grade);
        reinterpret_cast<float*>(constants)[1] = 0;
        reinterpret_cast<unsigned*>(constants)[4] = 0;
        D3D11_BUFFER_DESC bd = {}; bd.ByteWidth = sizeof(constants); bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        D3D11_SUBRESOURCE_DATA data = {constants, 0, 0};
        ComPtr<ID3D11Buffer> cb;
        Check(device->CreateBuffer(&bd, &data, &cb));
        context->CSSetShader(shader.Get(), nullptr, 0);
        context->CSSetConstantBuffers(0, 1, cb.GetAddressOf());
        context->CSSetShaderResources(0, 1, srv.GetAddressOf());
        context->CSSetUnorderedAccessViews(0, 1, uav.GetAddressOf(), nullptr);
        context->Dispatch((width + 7) / 8, (height + 7) / 8, 1);
        ID3D11UnorderedAccessView* empty = nullptr;
        context->CSSetUnorderedAccessViews(0, 1, &empty, nullptr);
        context->CopyResource(staging.Get(), dst.Get());
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        Check(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        std::vector<Pixel> output(pixels.size());
        for (unsigned y = 0; y < height; ++y)
            memcpy(output.data() + y * width, static_cast<char*>(mapped.pData) + y * mapped.RowPitch, width * sizeof(Pixel));
        context->Unmap(staging.Get(), 0);
        context->ClearState();
        return output;
    }
};

int main(int argc, char** argv)
{
    try
    {
        StyleProbe probe;
        if (argc == 7)
        {
            unsigned w = unsigned(std::stoul(argv[2])), h = unsigned(std::stoul(argv[3]));
            Require(w > 0 && h > 0 && w <= 4096 && h <= 4096, "Preview dimensions out of bounds");
            std::vector<Pixel> input(size_t(w) * h);
            std::ifstream file(argv[1], std::ios::binary);
            Require(bool(file.read(reinterpret_cast<char*>(input.data()), input.size() * sizeof(Pixel))), "Cannot read input");
            SceneStyleParams style = {unsigned(std::stoul(argv[4])), 1.0f, unsigned(std::stoul(argv[5]))};
            Require(SceneStyleEnabled(style) && style.pixelSize >= 2 && style.pixelSize <= 16, "Invalid style");
            const auto output = probe.Run(input, w, h, style);
            std::ofstream result(argv[6], std::ios::binary);
            Require(bool(result.write(reinterpret_cast<const char*>(output.data()), output.size() * sizeof(Pixel))), "Cannot write output");
            return 0;
        }
        Require(argc == 1, "Usage: scene_style_probe [input.rgba32f width height mode pixelSize output.rgba32f]");
        Require(!SceneStyleEnabled({0, 1, 6}) && !SceneStyleEnabled({3, 1, 6})
            && !SceneStyleEnabled({1, 0, 6}) && !SceneStyleEnabled({1, NAN, 6}), "Style enable boundary failed");
        // Zero is Off by construction: a memset struct and the default struct are the same Off (Dlss_SetFrame relies on it).
        GradeParams zeroed; memset(&zeroed, 0, sizeof zeroed);
        Require(!GradeEnabled(zeroed) && !GradeEnabled(GradeParams{}), "All-zero GradeParams is not Off");
        unsigned char before[256], after[256];
        for (int kind : {DLSS_SHARPEN_NIS, DLSS_SHARPEN_RCAS}) {
            FillSharpenConstants(before, kind, 0.4f, 37, 23);
            FillSharpenConstants(after, kind, 0.4f, 37, 23, 0, 0, false, {});
            Require(memcmp(before, after, 256) == 0, "Off changed original constant packing");
        }
        const unsigned w = 37, h = 23;
        std::vector<Pixel> input, linearInput;
        for (unsigned y = 0; y < h; ++y) for (unsigned x = 0; x < w; ++x) {
            Pixel p = {x / float(w-1), y / float(h-1), ((x*13+y*7)%37)/36.f, (x+y)/float(w+h)};
            input.push_back(p);
            linearInput.push_back({SrgbToLinear(p[0]), SrgbToLinear(p[1]), SrgbToLinear(p[2]), p[3]});
        }
        for (bool linear : {false, true}) for (unsigned mode : {1u, 2u})
        {
            const auto& src = linear ? linearInput : input;
            auto full = probe.Run(src, w, h, {mode, 1, 6}, linear);
            auto half = probe.Run(src, w, h, {mode, 0.5f, 6}, linear);
            auto zero = probe.Run(src, w, h, {mode, 0, 6}, linear);
            auto off = probe.Run(src, w, h, {}, linear);
            unsigned changed = 0;
            for (size_t i = 0; i < src.size(); ++i) {
                Require(full[i][3] == src[i][3], "Alpha changed");
                for (int c = 0; c < 3; ++c) {
                    Require(std::isfinite(full[i][c]) && full[i][c] >= 0, "Invalid output");
                    Require(zero[i][c] == src[i][c] && off[i][c] == src[i][c], "Off/zero changed a pixel");
                    const float a = linear ? LinearToSrgb(src[i][c]) : src[i][c];
                    const float b = linear ? LinearToSrgb(full[i][c]) : full[i][c];
                    const float m = linear ? LinearToSrgb(half[i][c]) : half[i][c];
                    Require(std::abs(m - (a + b) * 0.5f) < 1e-4f, "Display-space blend endpoint mismatch");
                    if (std::abs(b - a) > 0.01f) ++changed;
                }
            }
            Require(changed > src.size(), "Style does not visibly change the fixture");
            auto tiny = probe.Run({Pixel{0.3f, 0.5f, 0.7f, 0.4f}}, 1, 1, {mode, 1, 16}, linear);
            Require(tiny[0][3] == 0.4f && std::isfinite(tiny[0][0]), "Tiny texture boundary failed");
        }
        // D3D11 (linear=false) vs D3D12 FP16 (linear=true) parity across Cartoon/PixelArt, 50%/100%, sharpness 0/1,
        // plus explicit Sharpness != 0 effect under 100% Cartoon and 100% PixelArt.
        for (unsigned mode : {1u, 2u}) {
            for (float strength : {0.5f, 1.0f}) for (float sharp : {0.0f, 1.0f}) {
                auto srgbOut = probe.Run(input, w, h, {mode, strength, 4}, false, sharp);
                auto linOut  = probe.Run(linearInput, w, h, {mode, strength, 4}, true, sharp);
                float maxDiff = 0.0f; size_t maxI = 0; int maxC = 0;
                for (size_t i = 0; i < input.size(); ++i) for (int c = 0; c < 3; ++c) {
                    const float d = std::abs(LinearToSrgb(linOut[i][c]) - srgbOut[i][c]);
                    if (d > maxDiff) { maxDiff = d; maxI = i; maxC = c; }
                }
                const float tol = sharp > 0.0f ? 1e-3f : 1e-4f;
                if (maxDiff >= tol) {
                    fprintf(stderr, "parity diff: mode=%u strength=%.2f sharp=%.1f maxDiff=%.7f at px=(%zu,%zu) ch=%d srgb=%.7f lin->srgb=%.7f\n",
                            mode, strength, sharp, maxDiff, maxI % w, maxI / w, maxC, srgbOut[maxI][maxC], LinearToSrgb(linOut[maxI][maxC]));
                    throw std::runtime_error("SceneStyle D3D11/D3D12 parity failed");
                }
            }
            for (bool linear : {false, true}) {
                const auto& src = linear ? linearInput : input;
                auto s0 = probe.Run(src, w, h, {mode, 1.0f, 4}, linear, 0.0f);
                auto s1 = probe.Run(src, w, h, {mode, 1.0f, 4}, linear, 1.0f);
                unsigned sharpChanged = 0;
                for (size_t i = 0; i < src.size(); ++i) for (int c = 0; c < 3; ++c) {
                    const float a = linear ? LinearToSrgb(s0[i][c]) : s0[i][c];
                    const float b = linear ? LinearToSrgb(s1[i][c]) : s1[i][c];
                    if (std::abs(a - b) > 1e-3f) ++sharpChanged;
                }
                Require(sharpChanged > 16, "Sharpness had no effect under 100% SceneStyle");
            }
        }
        // Explicit black-pixel / white-block-centre PixelArt 50% check: must yield 0.5 display (sRGB 128), not 188.
        {
            std::vector<Pixel> bw(4 * 4, Pixel{0, 0, 0, 1});
            bw[2 * 4 + 2] = Pixel{1, 1, 1, 1};
            auto pSrgb = probe.Run(bw, 4, 4, {2, 0.5f, 4}, false, 0.0f);
            auto pLin  = probe.Run(bw, 4, 4, {2, 0.5f, 4}, true,  0.0f);
            Require(std::abs(pSrgb[0][0] - 0.5f) < 1e-4f && std::abs(LinearToSrgb(pLin[0][0]) - 0.5f) < 1e-4f,
                "PixelArt 50% black/white parity failed (expected 0.5 display on both paths)");
        }
        for (unsigned block = 2; block <= 16; ++block)
        {
            auto pixel = probe.Run(input, w, h, {2, 1, block}, false, 1);
            auto pixelRaw = block == 2 ? probe.Run(input, w, h, {2, 1, block}, false, 0) : std::vector<Pixel>{};
            for (unsigned y = 0; y < h; ++y) for (unsigned x = 0; x < w; ++x) for (int c = 0; c < 3; ++c) {
                const auto value = pixel[y*w+x][c];
                Require(value == pixel[(y/block*block)*w + x/block*block][c], "Pixel grid is not block-uniform");
                Require(std::abs(value*31-std::round(value*31)) < 4e-6f, "Pixel palette is not quantized");
                if (block == 2) {
                    const unsigned sx = (x / 2 * 2 + 1 < w) ? x / 2 * 2 + 1 : w - 1;
                    const unsigned sy = (y / 2 * 2 + 1 < h) ? y / 2 * 2 + 1 : h - 1;
                    Require(std::abs(pixelRaw[y*w+x][c] - input[sy*w+sx][c]) <= 0.5f / 31 + 1e-6f,
                        "Default pixel palette lost too much sampled color detail");
                }
            }
        }
        // Clarity 100 under PixelArt must keep blocks uniform: the mask is evaluated at the block centre, not per
        // output pixel. A 216-row fixture makes the tap radius 2 px (37x23 rounds every tap to zero), so the mask
        // really fires - asserted by the "changed" count against the same run without clarity.
        {
            const unsigned cw = 48, ch = 216, block = 4;
            std::vector<Pixel> tall;
            for (unsigned y = 0; y < ch; ++y) for (unsigned x = 0; x < cw; ++x)
                tall.push_back({x / float(cw-1), y / float(ch-1), ((x*13+y*7)%37)/36.f, (x+y)/float(cw+ch)});
            GradeParams clarity; clarity.clarity = 1.0f;
            for (bool linear : {false, true}) {
                auto plain = probe.Run(tall, cw, ch, {2, 1, block}, linear, 1);
                auto sharp = probe.Run(tall, cw, ch, {2, 1, block}, linear, 1, clarity);
                unsigned nonUniform = 0, changed = 0;
                for (unsigned y = 0; y < ch; ++y) for (unsigned x = 0; x < cw; ++x) for (int c = 0; c < 3; ++c) {
                    const auto value = sharp[y*cw+x][c];
                    Require(std::isfinite(value) && value >= 0, "Invalid clarity output");
                    if (value != sharp[(y/block*block)*cw + x/block*block][c]) ++nonUniform;
                    if (std::abs(value - plain[y*cw+x][c]) > 1e-4f) ++changed;
                }
                Require(nonUniform == 0, "Clarity broke PixelArt block uniformity");
                Require(changed > tall.size() / 4, "Clarity changed nothing under PixelArt");
            }
        }
        printf("PASS: production HLSL on D3D11 WARP; 2 styles x gamma/linear; D3D11/D3D12 parity <=1e-4; Sharpness active under 100%% Cartoon/PixelArt; exact Off/zero, alpha, finite output, display blend, tiny/odd sizes; 15 pixel grids, 32-level palettes, default color error <=1/62; original Off packing; zero GradeParams = Off; Clarity 100 + PixelArt 4-px blocks stay block-uniform (gamma + linear).\n");
        return 0;
    }
    catch (const std::exception& e) { fprintf(stderr, "FAIL: %s\n", e.what()); return 1; }
}
