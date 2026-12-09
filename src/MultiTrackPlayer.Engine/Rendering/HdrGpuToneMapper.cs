using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>10bit PQ RGBをSDR BGRAへ変換する。デコード用コンテキストだけで使用する。</summary>
internal sealed unsafe class HdrGpuToneMapper : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private ID3D11VertexShader? _vertex;
    private ID3D11PixelShader? _pixel;
    private ID3D11RasterizerState? _rasterizer;

    public HdrGpuToneMapper(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device=device; _context=context;
        try
        {
            _vertex=device.CreateVertexShader(GpuShaderCompiler.Compile(Shader,"vs", "vs_5_0"));
            _pixel=device.CreatePixelShader(GpuShaderCompiler.Compile(Shader,"ps", "ps_5_0"));
            _rasterizer=device.CreateRasterizerState(new RasterizerDescription { FillMode=FillMode.Solid, CullMode=CullMode.None, DepthClipEnable=true });
        }
        catch { Dispose(); throw; }
    }

    public void Convert(ID3D11Texture2D input, ID3D11Texture2D output)
    {
        using var resource = _device.CreateShaderResourceView(input);
        using var target = _device.CreateRenderTargetView(output);
        try
        {
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.RSSetState(_rasterizer);
            _context.IASetInputLayout(null);
            _context.VSSetShader(_vertex);
            _context.PSSetShader(_pixel);
            _context.PSSetShaderResource(0, resource);
            _context.OMSetRenderTargets(target);
            _context.RSSetViewport(0,0,output.Description.Width,output.Description.Height);
            _context.Draw(3,0);
        }
        finally
        {
            _context.PSSetShaderResource(0,null!);
            _context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        }
    }

    private const string Shader = """
        Texture2D<float4> image : register(t0);
        float4 vs(uint id : SV_VertexID) : SV_Position {
            return float4(id == 2 ? 3 : -1, id == 1 ? -3 : 1, 0, 1);
        }
        float3 pq(float3 v) {
            float3 p=pow(saturate(v),1.0/78.84375);
            return 10000*pow(max(p-.8359375,0)/(18.8515625-18.6875*p),1.0/.1593017578125);
        }
        float3 hable(float3 x) {
            return (x*(.15*x+.05)+.004)/(x*(.15*x+.5)+.06)-1.0/15;
        }
        float4 ps(float4 position : SV_Position) : SV_Target {
            float3 c=pq(image.Load(int3(position.xy,0)).rgb)/100;
            c=mul(float3x3(1.660491,-.587641,-.072850,-.124550,1.132900,-.008349,-.018151,-.100579,1.118730),c);
            c=saturate(hable(max(c,0))/hable(11.2));
            c=pow(c,1.0/2.2);
            return float4(c,1);
        }
        """;

    public void Dispose() { _rasterizer?.Dispose(); _rasterizer=null; _pixel?.Dispose(); _pixel=null; _vertex?.Dispose(); _vertex=null; }
}
