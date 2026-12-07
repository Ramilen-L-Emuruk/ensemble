using MultiTrackPlayer.Engine;
using MultiTrackPlayer.Engine.Video;

namespace MultiTrackPlayer.Tests.Video;

public sealed class RetainedLeaseTests
{
    [Fact]
    public void UiRelease_DoesNotFreeSlot_WhileVoutStillOwnsIt()
    {
        int freed = 0;
        var slots = new SlotSequencer(1, _ => freed++);
        int index = slots.BeginWrite(SeekEpoch.Initial, _ => { });
        slots.CommitWrite(index, 1);
        Assert.True(slots.TryLeaseDue(1, 1.0 / 60, out _, out _, out _));
        Assert.True(slots.TryRetainLease(index));
        slots.ReturnLease(index);
        slots.DisposeSlots();
        Assert.Equal(0, freed);
        slots.ReturnLease(index);
        Assert.Equal(1, freed);
        slots.ReturnLease(index);
        Assert.Equal(1, freed);
    }

    [Fact]
    public void Flush_PreservesBothReaders_UntilTheirLastRelease()
    {
        var slots = new SlotSequencer(1, _ => { });
        int index = slots.BeginWrite(SeekEpoch.Initial, _ => { });
        slots.CommitWrite(index, 1);
        Assert.True(slots.TryLeaseOldest(TimeSpan.Zero, SeekEpoch.Initial, out _, out _));
        Assert.True(slots.TryRetainLease(index));
        slots.Flush(new SeekEpoch(1));
        slots.ReturnLease(index);
        Assert.Contains("Leased", slots.DescribeSlots());
        slots.ReturnLease(index);
        Assert.Equal(index, slots.BeginWrite(new SeekEpoch(1), _ => { }));
        slots.AbortWrite(index);
    }

    [Fact]
    public void FreeOrClosedSlot_CannotBeRetained()
    {
        var slots = new SlotSequencer(1, _ => { });
        Assert.False(slots.TryRetainLease(0));
        int index = slots.BeginWrite(SeekEpoch.Initial, _ => { });
        slots.CommitWrite(index, 0);
        Assert.True(slots.TryLeaseDue(0, 1.0 / 60, out _, out _, out _));
        slots.Close();
        Assert.False(slots.TryRetainLease(index));
        slots.ReturnLease(index);
    }
}
