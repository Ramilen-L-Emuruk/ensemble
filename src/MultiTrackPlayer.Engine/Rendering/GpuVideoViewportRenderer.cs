using System.Numerics;
using MultiTrackPlayer.Core.Models;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>表示専用コンテキスト上で、色変換せず映像の一部を拡大する。SDR/HDR10共通。</summary>
internal sealed class GpuVideoViewportRenderer : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private ID3D11VertexShader? _vertex;
    private ID3D11PixelShader? _pixel;
    private ID3D11Buffer? _parameters;
    private ID3D11SamplerState? _sampler;
    private ID3D11RasterizerState? _rasterizer;

    public GpuVideoViewportRenderer(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device; _context = context;
        try
        {
            _vertex = device.CreateVertexShader(GpuShaderCompiler.Compile(Shader, "vs", "vs_5_0"));
            _pixel = device.CreatePixelShader(GpuShaderCompiler.Compile(Shader, "ps", "ps_5_0"));
            _parameters = device.CreateBuffer(16, BindFlags.ConstantBuffer);
            _sampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaxLOD = float.MaxValue,
            });
            _rasterizer = device.CreateRasterizerState(new RasterizerDescription
            { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = true });
        }
        catch { Dispose(); throw; }
    }

    public void Render(ID3D11Texture2D input, ID3D11RenderTargetView target, uint width, uint height, VideoViewport viewport)
    {
        using var resource = _device.CreateShaderResourceView(input);
        var crop = new Vector4((float)viewport.Left, (float)viewport.Top, (float)viewport.Extent, (float)viewport.Extent);
        _context.UpdateSubresource(crop, _parameters!);
        try
        {
            _context.IASetInputLayout(null);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.RSSetState(_rasterizer);
            _context.RSSetViewport(0, 0, width, height);
            _context.VSSetShader(_vertex);
            _context.PSSetShader(_pixel);
            _context.PSSetConstantBuffer(0, _parameters!);
            _context.PSSetSampler(0, _sampler!);
            _context.PSSetShaderResource(0, resource);
            _context.OMSetRenderTargets(target);
            _context.Draw(3, 0);
        }
        finally
        {
            _context.PSSetShaderResource(0, null!);
            _context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        }
    }

    private const string Shader = """
        cbuffer Parameters : register(b0) { float4 crop; };
        Texture2D<float4> image : register(t0);
        SamplerState linearClamp : register(s0);
        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
        Vertex vs(uint id : SV_VertexID) {
            Vertex v;
            v.uv=float2(id==2 ? 2 : 0, id==1 ? 2 : 0);
            v.position=float4(v.uv.x*2-1,1-v.uv.y*2,0,1);
            return v;
        }
        float4 ps(Vertex v) : SV_Target {
            return image.SampleLevel(linearClamp,crop.xy+v.uv*crop.zw,0);
        }
        """;

    public void Dispose()
    {
        _rasterizer?.Dispose(); _rasterizer = null;
        _sampler?.Dispose(); _sampler = null;
        _parameters?.Dispose(); _parameters = null;
        _pixel?.Dispose(); _pixel = null;
        _vertex?.Dispose(); _vertex = null;
    }
}
