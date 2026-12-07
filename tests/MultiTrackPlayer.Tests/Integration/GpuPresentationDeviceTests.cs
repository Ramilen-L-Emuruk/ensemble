using System.Runtime.InteropServices;
using MultiTrackPlayer.Engine;
using MultiTrackPlayer.Engine.Rendering;
using MultiTrackPlayer.Engine.Video;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MultiTrackPlayer.Tests.Integration;

/// <summary>ウィンドウを作らず、別デバイス間の書き込み完了・読み取り完了・スロット再利用を実GPUで検証する。</summary>
public sealed class GpuPresentationDeviceTests
{
    [Fact]
    public void SharedFrames_AreCompleteOnSeparateDevice_BeforeSlotReuse()
    {
        using var producer = new GpuDeviceContext();
        using var consumer = new GpuPresentationDevice(producer);
        Assert.NotEqual(producer.NativeDevicePointer, consumer.Device.NativePointer);
        using var ring = new GpuVideoFrameRing(producer);
        using var readFence = new GpuSharedFence(consumer.Device, consumer.Context);
        using var writeFence = ring.ConnectPresentationDevice(consumer.Device, readFence);
        using var fenceContext = consumer.Context.QueryInterface<ID3D11DeviceContext4>();
        using var readCompletion = new GpuReadbackCompletion(consumer.Device, consumer.Context);
        using var readback = consumer.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = 16, Height = 16, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
        });

        for (int i = 0; i < 12; i++)
        {
            int index = ring.BeginWrite(16, 16, SeekEpoch.Initial);
            var (handle, _) = ring.GetSharedTexture(index);
            using var output = producer.Device.OpenSharedResource<ID3D11Texture2D>(handle);
            using var view = producer.Device.CreateRenderTargetView(output);
            bool red = i % 2 == 0;
            producer.ImmediateContext.ClearRenderTargetView(view, red
                ? new Color4(1, 0, 0, 1) : new Color4(0, 0, 1, 1));
            ring.CommitWrite(index, i);
            Assert.True(ring.TryLeaseDue(i, 1.0 / 60, out var lease, out _));
            Assert.NotNull(lease);
            try
            {
                using var input = consumer.Device.OpenSharedResource<ID3D11Texture2D>(handle);
                fenceContext.Wait(writeFence, ring.GetWriteValue(index));
                consumer.Context.CopyResource(readback, input);
                ring.SetReadValue(index, readFence.Signal());
                readCompletion.Wait();
                var mapped = consumer.Context.Map(readback, 0, MapMode.Read);
                try
                {
                    Assert.Equal(red ? 0 : 255, Marshal.ReadByte(mapped.DataPointer));
                    Assert.Equal(red ? 255 : 0, Marshal.ReadByte(mapped.DataPointer, 2));
                }
                finally { consumer.Context.Unmap(readback, 0); }
            }
            finally { ring.ReturnLease(lease.SlotIndex); }
        }
    }
}
