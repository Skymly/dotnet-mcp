using DotNetMcp.Core;

namespace DotNetMcp.Tests;

public class FindHitCacheTests
{
    [Fact]
    public void stale_write_cannot_repopulate_after_epoch_advance_or_evict_new_results()
    {
        var cache = new FindHitCache();
        cache.SetByDocument(7, "old", "scope", new[] { new[] { "old" } });
        cache.AdvanceTo(8);
        cache.SetByDocument(7, "late-before", "scope", new[] { new[] { "late" } });
        Assert.False(cache.TryGetByDocument<string>(7, "late-before", "scope", out _));
        cache.SetByDocument(8, "new", "scope", new[] { new[] { "new" } });
        cache.SetByDocument(7, "late-after", "scope", new[] { new[] { "late" } });
        Assert.False(cache.TryGetByDocument<string>(7, "late-after", "scope", out _));
        Assert.True(cache.TryGetByDocument<string>(8, "new", "scope", out var current));
        Assert.Equal("new", Assert.Single(Assert.Single(current!)));
    }

    [Fact]
    public void set_by_document_hits_same_document_and_epoch()
    {
        var cache = new FindHitCache();
        IReadOnlyList<IReadOnlyList<string>> hits = [["loc-a"], ["loc-b"]];

        cache.SetByDocument(7L, "handle", "document-scope", hits);

        Assert.True(cache.TryGetByDocument<string>(7L, "handle", "document-scope", out var found));
        Assert.Same(hits, found);
    }

    [Fact]
    public void try_get_by_document_misses_when_epoch_differs()
    {
        var cache = new FindHitCache();
        cache.SetByDocument(7L, "handle", "document-scope", new[] { new[] { "loc-a" } });

        Assert.False(cache.TryGetByDocument<string>(8L, "handle", "document-scope", out var found));
        Assert.Null(found);
    }

    [Fact]
    public void clear_then_try_get_by_document_misses()
    {
        var cache = new FindHitCache();
        cache.SetByDocument(7L, "handle", "document-scope", new[] { new[] { "loc-a" } });
        cache.Clear();

        Assert.False(cache.TryGetByDocument<string>(7L, "handle", "document-scope", out var found));
        Assert.Null(found);
    }

    [Fact]
    public void set_by_document_drops_other_epochs()
    {
        var cache = new FindHitCache();
        cache.SetByDocument(7L, "handle", "document-scope", new[] { new[] { "loc-a" } });
        cache.SetByDocument(8L, "other", "document-scope", new[] { new[] { "loc-b" } });

        Assert.False(cache.TryGetByDocument<string>(7L, "handle", "document-scope", out var stale));
        Assert.Null(stale);
        Assert.True(cache.TryGetByDocument<string>(8L, "other", "document-scope", out var found));
        Assert.Equal("loc-b", Assert.Single(Assert.Single(found!)));
    }
}
