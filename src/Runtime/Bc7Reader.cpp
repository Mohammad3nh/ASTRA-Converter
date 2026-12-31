// Read a BC7 texture into RGBA8 using the Windows WARP software renderer.
// No game process, GPU window, or hardware adapter attachment is needed.
#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <cstring>

using Microsoft::WRL::ComPtr;

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "d3dcompiler.lib")

#define TRY(x) do { HRESULT r = (x); if (FAILED(r)) return r; } while (0)

extern "C" __declspec(dllexport) HRESULT __cdecl DecodeBc7(
    const unsigned char* src,
    int bytes,
    unsigned w,
    unsigned h,
    unsigned char* dst,
    int cap)
{
    if (!src || !dst || !w || !h || w > 4096 || h > 4096 || bytes < 0 || cap < 0 || unsigned(cap) < 4 * w * h)
        return E_INVALIDARG;
    const UINT pitch = 16 * ((w + 3) / 4);
    if (unsigned(bytes) < pitch * ((h + 3) / 4))
        return E_INVALIDARG;

    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;
    D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
    TRY(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, &level, 1, D3D11_SDK_VERSION, &dev, nullptr, &ctx));

    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w;
    d.Height = h;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.SampleDesc.Count = 1;
    d.Format = DXGI_FORMAT_BC7_UNORM;
    d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    d.Usage = D3D11_USAGE_IMMUTABLE;

    D3D11_SUBRESOURCE_DATA data = { src, pitch, 0 };
    ComPtr<ID3D11Texture2D> image, out, read;
    TRY(dev->CreateTexture2D(&d, &data, &image));

    ComPtr<ID3D11ShaderResourceView> input;
    TRY(dev->CreateShaderResourceView(image.Get(), nullptr, &input));

    d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    d.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
    d.Usage = D3D11_USAGE_DEFAULT;
    TRY(dev->CreateTexture2D(&d, nullptr, &out));

    ComPtr<ID3D11UnorderedAccessView> output;
    TRY(dev->CreateUnorderedAccessView(out.Get(), nullptr, &output));

    d.Usage = D3D11_USAGE_STAGING;
    d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    d.BindFlags = 0;
    TRY(dev->CreateTexture2D(&d, nullptr, &read));

    static const char shader[] =
        "Texture2D<float4> s:register(t0); "
        "RWTexture2D<unorm float4> t:register(u0); "
        "[numthreads(8,8,1)] void main(uint3 i:SV_DispatchThreadID){"
        "uint w,h;t.GetDimensions(w,h);if(i.x<w&&i.y<h)t[i.xy]=s.Load(int3(i.xy,0));}";

    ComPtr<ID3DBlob> binary;
    TRY(D3DCompile(shader, sizeof(shader) - 1, nullptr, nullptr, nullptr, "main", "cs_5_0", 0, 0, &binary, nullptr));

    ComPtr<ID3D11ComputeShader> cs;
    TRY(dev->CreateComputeShader(binary->GetBufferPointer(), binary->GetBufferSize(), nullptr, &cs));

    ctx->CSSetShader(cs.Get(), nullptr, 0);
    ctx->CSSetShaderResources(0, 1, input.GetAddressOf());
    ctx->CSSetUnorderedAccessViews(0, 1, output.GetAddressOf(), nullptr);
    ctx->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
    ctx->ClearState();
    ctx->CopyResource(read.Get(), out.Get());

    D3D11_MAPPED_SUBRESOURCE m = {};
    TRY(ctx->Map(read.Get(), 0, D3D11_MAP_READ, 0, &m));
    for (unsigned y = 0; y < h; y++)
        std::memcpy(dst + 4 * w * y, static_cast<unsigned char*>(m.pData) + m.RowPitch * y, w * 4);
    ctx->Unmap(read.Get(), 0);
    return S_OK;
}
