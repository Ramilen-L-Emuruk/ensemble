using MultiTrackPlayer.Engine.Diagnostics;

namespace MultiTrackPlayer.Tests.Diagnostics;

public sealed class DiagnosticLogQueueTests
{
    [Fact]
    public void BlockedWriter_DoesNotBlockProducers_AndReservesFatalCapacity()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var written = new List<int>();
        int writerId = 0;
        using var queue = new DiagnosticLogQueue<int>(item =>
        {
            writerId = Environment.CurrentManagedThreadId;
            started.Set();
            release.Wait();
            written.Add(item);
        }, () => { }, capacity: 2, reserve: 1);
        try
        {
            Assert.True(queue.TryWrite(1));
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(queue.TryWrite(2));
            Assert.True(queue.TryWrite(3));
            Assert.False(queue.TryWrite(4));
            Assert.True(queue.TryWrite(5, critical: true));
            Assert.False(queue.TryWrite(6, critical: true));
            long firstReport = 0;
            queue.ReportDropped(count =>
            {
                firstReport = count;
                return queue.TryWrite(7, critical: true); // 通知自身も満杯で失敗する。
            });
            Assert.Equal(2, firstReport);
            long recoveredReport = 0;
            queue.ReportDropped(count => { recoveredReport = count; return true; });
            Assert.Equal(3, recoveredReport); // 元の2件と、通知自体の欠落1件。
            Assert.Equal(0, queue.TakeDropped());
            Assert.NotEqual(Environment.CurrentManagedThreadId, writerId);
            Assert.False(queue.Flush(TimeSpan.FromMilliseconds(25)));
        }
        finally { release.Set(); }
        Assert.True(queue.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 1, 2, 3, 5 }, written);
    }

    [Fact]
    public void FailedWrite_DoesNotTerminateWriter_AndMaintenanceIsFlushed()
    {
        var written = new List<int>();
        int maintained = 0;
        using var queue = new DiagnosticLogQueue<int>(item =>
        {
            if (item == 1) throw new IOException("simulated write failure");
            written.Add(item);
        }, () => Interlocked.Increment(ref maintained));
        queue.TryWrite(1);
        queue.TryWrite(2);
        queue.Wake();
        Assert.True(queue.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 2 }, written);
        Assert.True(maintained >= 2);
    }
}
