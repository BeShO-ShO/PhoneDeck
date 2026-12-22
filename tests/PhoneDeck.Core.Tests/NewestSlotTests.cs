using PhoneDeck.Core;
using Xunit;

namespace PhoneDeck.Core.Tests;

public sealed class NewestSlotTests
{
    private sealed class Item : IDisposable
    {
        public int Disposed;
        public void Dispose() => Disposed++;
    }

    [Fact]
    public void Only_the_newest_is_kept_and_the_rest_are_disposed_and_counted()
    {
        using var slot = new NewestSlot<Item>();
        var items = new[] { new Item(), new Item(), new Item() };
        foreach (var item in items) slot.Put(item);

        Assert.Same(items[2], slot.Take(0));
        Assert.Equal([1, 1, 0], items.Select(i => i.Disposed));
        Assert.Equal(2, slot.TakeDropped());
        Assert.Equal(0, slot.TakeDropped());
        Assert.Null(slot.Take(0));
    }

    [Fact]
    public async Task A_waiting_taker_gets_the_item_as_it_arrives()
    {
        using var slot = new NewestSlot<Item>();
        var taking = Task.Run(() => slot.Take(10_000));
        var item = new Item();
        slot.Put(item);
        Assert.Same(item, await taking.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void The_producers_failure_reaches_the_taker()
    {
        using var slot = new NewestSlot<Item>();
        slot.Fail(new InvalidOperationException("the capture device stopped"));
        Assert.Equal("the capture device stopped", Assert.Throws<InvalidOperationException>(() => slot.Take(0)).Message);
    }

    [Fact]
    public void Closing_disposes_what_waits_and_what_still_comes()
    {
        var slot = new NewestSlot<Item>();
        var (waiting, late) = (new Item(), new Item());
        slot.Put(waiting);
        slot.Dispose();
        slot.Put(late);
        Assert.Equal((1, 1), (waiting.Disposed, late.Disposed));
        Assert.Null(slot.Take(0));
    }
}
