using ErpWeb.UI.Services;
using Xunit;

namespace ErpWeb.Tests.Other;

public sealed class EntryPostSaveNoticeServiceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset start) => _utcNow = start;

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    [Fact]
    public void TryConsume_MatchesNormalizedPath_AndConsumesOnlyOnce()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        var service = new EntryPostSaveNoticeService(clock);

        service.Set("/sales/sales-orders/edit/SO%20001?returnUrl=%2Fsales%2Finquiry%2Fso", "Sales order SO 001 saved.");

        Assert.True(service.TryConsume("sales/sales-orders/edit/so 001/?returnUrl=/sales/inquiry/so", out var msg));
        Assert.Equal("Sales order SO 001 saved.", msg);

        // Second consume (e.g., browser refresh) must not replay the stale banner.
        Assert.False(service.TryConsume("/sales/sales-orders/edit/SO%20001", out var second));
        Assert.Null(second);
    }

    [Fact]
    public void TryConsume_MatchesAbsoluteUriAndStripsQueryAndFragment()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        var service = new EntryPostSaveNoticeService(clock);

        service.Set("/inventory/misc-receipt/edit/42", "Miscellaneous receipt 42 saved.");

        Assert.True(service.TryConsume("https://localhost:5001/inventory/misc-receipt/edit/42?qaCase=QA-1#top", out var msg));
        Assert.Equal("Miscellaneous receipt 42 saved.", msg);
    }

    [Fact]
    public void Set_OverwritesPreviousPendingNotice()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        var service = new EntryPostSaveNoticeService(clock);

        service.Set("/sales/sales-orders/edit/SO-001", "Sales order SO-001 saved.");
        service.Set("/sales/sales-orders/edit/SO-002", "Sales order SO-002 saved.");

        Assert.False(service.TryConsume("/sales/sales-orders/edit/SO-001", out var first));
        Assert.Null(first);

        Assert.True(service.TryConsume("/sales/sales-orders/edit/SO-002", out var second));
        Assert.Equal("Sales order SO-002 saved.", second);
    }

    [Fact]
    public void TryConsume_DiscardsNoticeAfterTtlExpires()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        var service = new EntryPostSaveNoticeService(clock);

        service.Set("/sales/sales-orders/edit/SO-001", "Sales order SO-001 saved.");

        clock.Advance(EntryPostSaveNoticeService.DefaultTtl + TimeSpan.FromMilliseconds(1));

        Assert.False(service.TryConsume("/sales/sales-orders/edit/SO-001", out var msg));
        Assert.Null(msg);
    }

    [Fact]
    public void TryConsume_NonMatchingRouteDoesNotConsumePendingNotice()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        var service = new EntryPostSaveNoticeService(clock);

        service.Set("/sales/sales-orders/view/SO-001", "Sales order SO-001 saved.");

        Assert.False(service.TryConsume("/sales/sales-orders/new", out _));
        Assert.True(service.TryConsume("/sales/sales-orders/view/SO-001", out var msg));
        Assert.Equal("Sales order SO-001 saved.", msg);
    }
}
