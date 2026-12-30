using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Harness;

/// <summary>Hardware D3D11 device and texture/buffer readback utilities for the headless workbench.</summary>
internal sealed unsafe class Gpu : IDisposable
{
    public ID3D11Device* Device { get; }
    public ID3D11DeviceContext* Context { get; }
    public string Adapter { get; }

    /// <summary>Live local VRAM usage and OS budget (bytes) via DXGI, for spotting GPU/VRAM contention before benchmarking.</summary>
    public (ulong UsedBytes, ulong BudgetBytes, ulong DedicatedBytes) QueryVram()
    {
        IDXGIDevice* dxgi = null;
        IDXGIAdapter* adapter = null;
        IDXGIAdapter3* adapter3 = null;
        try
        {
            if (Device->QueryInterface(TerraFX.Interop.Windows.Windows.__uuidof<IDXGIDevice>(), (void**)&dxgi).FAILED) return (0, 0, 0);
            if (dxgi->GetAdapter(&adapter).FAILED) return (0, 0, 0);
            DXGI_ADAPTER_DESC desc;
            var dedicated = adapter->GetDesc(&desc).SUCCEEDED ? (ulong)desc.DedicatedVideoMemory : 0UL;
            if (adapter->QueryInterface(TerraFX.Interop.Windows.Windows.__uuidof<IDXGIAdapter3>(), (void**)&adapter3).SUCCEEDED)
            {
                DXGI_QUERY_VIDEO_MEMORY_INFO info;
                if (adapter3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info).SUCCEEDED)
                    return (info.CurrentUsage, info.Budget, dedicated);
            }
            return (0, dedicated, dedicated);
        }
        finally
        {
            Release(ref adapter3);
            Release(ref adapter);
            Release(ref dxgi);
        }
    }

    public Gpu()
    {
        ID3D11Device* device;
        ID3D11DeviceContext* context;
        var levels = stackalloc D3D_FEATURE_LEVEL[2] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        Check(DirectX.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, HMODULE.NULL, 0, levels, 2, D3D11.D3D11_SDK_VERSION, &device, null, &context), "D3D11CreateDevice");
        Device = device;
        Context = context;
        Adapter = Describe(device);
    }

    private static string Describe(ID3D11Device* device)
    {
        IDXGIDevice* dxgi;
        Check(device->QueryInterface(TerraFX.Interop.Windows.Windows.__uuidof<IDXGIDevice>(), (void**)&dxgi), "QueryInterface(IDXGIDevice)");
        IDXGIAdapter* adapter;
        var hr = dxgi->GetAdapter(&adapter);
        dxgi->Release();
        Check(hr, "GetAdapter");
        try
        {
            DXGI_ADAPTER_DESC desc;
            Check(adapter->GetDesc(&desc), "GetDesc");
            ReadOnlySpan<char> name = desc.Description;
            var end = name.IndexOf('\0');
            LARGE_INTEGER umd;
            var v = adapter->CheckInterfaceSupport(TerraFX.Interop.Windows.Windows.__uuidof<IDXGIDevice>(), &umd).SUCCEEDED ? umd.QuadPart : 0;
            return $"{name[..(end < 0 ? name.Length : end)]}, driver {v >> 48}.{v >> 32 & 0xFFFF}.{v >> 16 & 0xFFFF}.{v & 0xFFFF}";
        }
        finally { adapter->Release(); }
    }

    public ID3D11Texture2D* Texture(D3D11_TEXTURE2D_DESC desc, D3D11_SUBRESOURCE_DATA[]? data = null)
    {
        if (desc.SampleDesc.Count == 0) desc.SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 };
        desc.Usage = D3D11_USAGE_DEFAULT;
        ID3D11Texture2D* texture;
        fixed (D3D11_SUBRESOURCE_DATA* d = data)
            Check(Device->CreateTexture2D(&desc, d, &texture), $"CreateTexture2D({desc.Width}x{desc.Height} {desc.Format}, bind 0x{desc.BindFlags:X})");
        return texture;
    }

    public ID3D11ShaderResourceView* View(ID3D11Texture2D* texture, DXGI_FORMAT format, uint mostDetailedMip = 0, uint mipLevels = uint.MaxValue)
    {
        D3D11_TEXTURE2D_DESC texDesc;
        texture->GetDesc(&texDesc);
        var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = format,
            ViewDimension = texDesc.SampleDesc.Count > 1 ? D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2DMS : D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D,
        };
        if (texDesc.SampleDesc.Count <= 1)
        {
            desc.Texture2D.MostDetailedMip = mostDetailedMip;
            desc.Texture2D.MipLevels = mipLevels;
        }
        ID3D11ShaderResourceView* view;
        Check(Device->CreateShaderResourceView((ID3D11Resource*)texture, &desc, &view), $"CreateShaderResourceView({format})");
        return view;
    }

    public ID3D11RenderTargetView* Rtv(ID3D11Texture2D* texture)
    {
        ID3D11RenderTargetView* rtv;
        Check(Device->CreateRenderTargetView((ID3D11Resource*)texture, null, &rtv), "CreateRenderTargetView");
        return rtv;
    }

    public Image ReadImage(ID3D11Texture2D* texture)
    {
        D3D11_TEXTURE2D_DESC desc;
        texture->GetDesc(&desc);
        var bgra = desc.Format is DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB or DXGI_FORMAT_B8G8R8A8_TYPELESS;
        var rgb10 = desc.Format is DXGI_FORMAT_R10G10B10A2_UNORM or DXGI_FORMAT_R10G10B10A2_TYPELESS;
        var half = desc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT; // HDR scene captures: shown clipped at 1
        if (!bgra && !rgb10 && !half && desc.Format is not (DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT_R8G8B8A8_UNORM_SRGB or DXGI_FORMAT_R8G8B8A8_TYPELESS))
            throw new NotSupportedException($"reading back {desc.Format}");
        var width = (int)desc.Width;
        var rgba = new byte[width * desc.Height * 4];
        Read(texture, 0, (row, y) =>
        {
            var to = rgba.AsSpan((int)y * width * 4, width * 4);
            for (var x = 0; x < width; x++)
            {
                if (half)
                {
                    for (var c = 0; c < 4; c++)
                        to[x * 4 + c] = (byte)(Math.Clamp((float)BitConverter.ToHalf(row.Slice(x * 8 + c * 2, 2)), 0f, 1f) * 255 + 0.5f);
                    continue;
                }
                var p = row.Slice(x * 4, 4);
                if (rgb10)
                {
                    var v = BitConverter.ToUInt32(p);
                    for (var c = 0; c < 3; c++) to[x * 4 + c] = (byte)(((v >> (10 * c)) & 1023) * 255 / 1023);
                    to[x * 4 + 3] = (byte)((v >> 30) * 85);
                }
                else (to[x * 4], to[x * 4 + 1], to[x * 4 + 2], to[x * 4 + 3]) = bgra ? (p[2], p[1], p[0], p[3]) : (p[0], p[1], p[2], p[3]);
            }
        });
        return new Image(width, (int)desc.Height, rgba);
    }

    public void Read(ID3D11Texture2D* texture, uint subresource, Action<ReadOnlySpan<byte>, uint> row)
    {
        D3D11_TEXTURE2D_DESC desc;
        texture->GetDesc(&desc);
        var mip = (int)(subresource % desc.MipLevels);
        var (width, height) = (Math.Max(desc.Width >> mip, 1u), Math.Max(desc.Height >> mip, 1u));
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;
        ID3D11Texture2D* staging;
        Check(Device->CreateTexture2D(&desc, null, &staging), "CreateTexture2D(staging)");
        try
        {
            Context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)texture);
            D3D11_MAPPED_SUBRESOURCE mapped;
            Check(Context->Map((ID3D11Resource*)staging, subresource, D3D11_MAP_READ, 0, &mapped), "Map");
            try
            {
                var bytes = (int)Math.Min(mapped.RowPitch, width * 16);
                for (var y = 0u; y < height; y++) row(new ReadOnlySpan<byte>((byte*)mapped.pData + y * mapped.RowPitch, bytes), y);
            }
            finally { Context->Unmap((ID3D11Resource*)staging, subresource); }
        }
        finally { staging->Release(); }
    }

    public static void Check(HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    public static void Release<T>(ref T* p) where T : unmanaged
    {
        if (p != null) ((IUnknown*)p)->Release();
        p = null;
    }

    public void Dispose()
    {
        Context->ClearState();
        Context->Release();
        Device->Release();
    }
}
