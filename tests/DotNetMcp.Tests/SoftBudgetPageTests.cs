using System.Text;
using System.Text.Json;
using DotNetMcp.Core;

namespace DotNetMcp.Tests;

public class SoftBudgetPageTests
{
    [Fact]
    public void scan_cursor_authenticates_and_is_local_to_its_runtime_key()
    {
        var first = new ScanCursorCodec(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var restarted = new ScanCursorCodec(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var cursor = first.Encode(3, "project_diagnostics", "*", 1, 2, 4, "child", "state");
        Assert.True(first.TryDecode(cursor, out var epoch, out var tool, out var query, out var stage,
            out var unit, out var offset, out var child, out var state, out var error));
        Assert.Null(error);
        Assert.Equal((3L, "project_diagnostics", "*", 1, 2, 4, "child", "state"),
            (epoch, tool, query, stage, unit, offset, child, state));
        Assert.False(restarted.TryDecode(cursor, out _, out _, out _, out _, out _, out _, out _, out _, out _));
        Assert.False(first.TryDecode("AQID", out _, out _, out _, out _, out _, out _, out _, out _, out _));
        Assert.False(first.TryDecode(Convert.ToBase64String(new byte[64]),
            out _, out _, out _, out _, out _, out _, out _, out _, out _));
        Assert.False(first.TryDecode("not base64", out _, out _, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void scan_cursor_external_state_is_small_replayable_and_explicitly_evicted()
    {
        var codec = new ScanCursorCodec(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            maxEntries: 1, maxBytes: 100_000);
        var child = codec.Encode(4, "project_diagnostics", "child", 2, 0, 3);
        var state = new string('界', 6000);
        var cursor = codec.Encode(4, "project_diagnostics", "*", 1, 3, 0, child, state);
        Assert.True(cursor.Length < 1000);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(codec.TryDecode(cursor, out _, out _, out _, out _, out _, out _, out var decodedChild,
                out var decodedState, out var error));
            Assert.Null(error);
            Assert.Equal(child, decodedChild);
            Assert.Equal(state, decodedState);
        }
        var next = codec.Encode(4, "project_diagnostics", "*", 1, 4, 0, child, state + "next");
        Assert.True(next.Length < 1000);
        Assert.False(codec.TryDecode(cursor, out _, out _, out _, out _, out _, out _, out _, out _, out var evicted));
        Assert.Contains("no longer available", evicted, StringComparison.OrdinalIgnoreCase);
        Assert.True(codec.TryDecode(next, out _, out _, out _, out _, out _, out _, out _, out var result, out _));
        Assert.Equal(state + "next", result);
        for (var offset = 0; offset < 20; offset++)
        {
            var nested = codec.Encode(4, "project_diagnostics", "child", 2, 0, offset);
            var outer = codec.Encode(4, "project_diagnostics", "*", 1, 4, 0, nested, state);
            Assert.True(outer.Length < 1000);
            Assert.True(codec.TryDecode(outer, out _, out _, out _, out _, out _, out _,
                out var currentChild, out var currentState, out _));
            Assert.Equal(nested, currentChild);
            Assert.Equal(state, currentState);
        }
    }

    [Fact]
    public void oversized_scan_state_fails_before_issuing_a_cursor()
    {
        var codec = new ScanCursorCodec(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            maxEntries: 1, maxBytes: 9000);
        var storedState = new string('a', 4100);
        var cursor = codec.Encode(1, "project_diagnostics", "*", 1, 0, 0, state: storedState);
        Assert.Throws<ScanStateCapacityException>(() =>
            codec.Encode(1, "project_diagnostics", "*", 1, 1, 0, state: new string('a', 5000)));
        Assert.True(codec.TryDecode(cursor, out _, out _, out _, out _, out _, out _,
            out _, out var state, out _));
        Assert.Equal(storedState, state);
    }

    [Fact]
    public void scan_cursor_rejects_implausibly_future_issue_time()
    {
        var now = DateTimeOffset.UtcNow;
        var cursor = ScanPageCursor.Encode(1, "project_diagnostics", "*", 1, 0, 0,
            issuedAt: now.AddMinutes(2));
        Assert.False(ScanPageCursor.TryDecode(cursor, out _, out _, out _, out _, out _, out _,
            out _, out _, out var error, now));
        Assert.NotNull(error);
    }

    [Fact]
    public void scan_cursor_rejects_foreign_scope_epoch_and_expiry()
    {
        var now = DateTimeOffset.UtcNow;
        var cursor = ScanPageCursor.Encode(4, "project_diagnostics", "*", 1, 2, 0, "child", "state", now);
        Assert.True(SoftBudgetPage.TryReadScan(cursor, 4, "project_diagnostics", "*", out var stage,
            out var unit, out var offset, out var child, out var state, out var error));
        Assert.Null(error);
        Assert.Equal((1, 2, 0, "child", "state"), (stage, unit, offset, child, state));
        Assert.False(SoftBudgetPage.TryReadScan(cursor, 5, "project_diagnostics", "*", out _, out _, out _,
            out _, out _, out var stale));
        Assert.IsType<StaleCursorError>(stale);
        Assert.False(SoftBudgetPage.TryReadScan(cursor, 4, "xaml_diagnostics", "*", out _, out _, out _,
            out _, out _, out var foreign));
        Assert.IsType<StaleCursorError>(foreign);
        Assert.False(ScanPageCursor.TryDecode(cursor, out _, out _, out _, out _, out _, out _, out _, out _,
            out var expired, now + TimeSpan.FromMinutes(31)));
        Assert.Contains("expired", expired, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void scan_incomplete_with_items_that_fit_one_page_emits_cursor()
    {
        var items = new[] { "a", "b", "c" };

        var (page, error) = SoftBudgetPage.Page(
            items,
            epoch: 7,
            budgetHit: true,
            cursor: null,
            pageLimit: 50,
            tool: "symbol_members",
            queryId: "h1",
            emptyMessage: "No members.",
            completeMessage: "Page complete.",
            scanIncomplete: true);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.Equal(items, page!.Items);
        Assert.True(page.Truncated);
        Assert.False(string.IsNullOrWhiteSpace(page.NextCursor));
        Assert.DoesNotContain("Page complete.", page.Message, StringComparison.Ordinal);
        Assert.Contains("Soft budget", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(MemberPageCursor.TryDecode(
            page.NextCursor,
            out var epoch,
            out var offset,
            out var tool,
            out var queryId,
            out var cursorError));
        Assert.Null(cursorError);
        Assert.Equal(7, epoch);
        Assert.Equal(3, offset);
        Assert.Equal("symbol_members", tool);
        Assert.Equal("h1", queryId);
    }

    [Fact]
    public void budget_hit_find_refs_with_more_items_keeps_find_refs_cursor_payload()
    {
        var items = new[] { "r1", "r2", "r3" };

        var (page, error) = SoftBudgetPage.PageFindRefs(
            items,
            epoch: 3,
            entireSolution: true,
            budgetHit: true,
            cursor: null,
            pageLimit: 2,
            tool: "symbol_find_references",
            queryId: "href",
            emptyMessage: "No references were found.",
            completeMessage: "Page complete.");

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.True(page!.Truncated);
        Assert.True(FindRefsPageCursor.TryDecode(
            page.NextCursor,
            out var epoch,
            out var entire,
            out var docIndex,
            out var locOffset,
            out var stage,
            out var tool,
            out var queryId,
            out var cursorError));
        Assert.Null(cursorError);
        Assert.Equal(3, epoch);
        Assert.True(entire);
        Assert.Equal(2, docIndex);
        Assert.Equal(0, locOffset);
        Assert.Equal(0, stage);
        Assert.Equal("symbol_find_references", tool);
        Assert.Equal("href", queryId);
        Assert.DoesNotContain("Page complete.", page.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void member_cursor_wrong_tool_or_handle_is_stale()
    {
        var (page, _) = SoftBudgetPage.Page(
            new[] { "a", "b", "c" },
            epoch: 1,
            budgetHit: false,
            cursor: null,
            pageLimit: 1,
            tool: "symbol_members",
            queryId: "ha",
            emptyMessage: "none",
            completeMessage: "done");
        Assert.False(string.IsNullOrWhiteSpace(page!.NextCursor));

        var (_, wrongTool) = SoftBudgetPage.Page(
            new[] { "a", "b", "c" },
            epoch: 1,
            budgetHit: false,
            cursor: page.NextCursor,
            pageLimit: 1,
            tool: "symbol_find_implementations",
            queryId: "ha",
            emptyMessage: "none",
            completeMessage: "done");
        Assert.IsType<StaleCursorError>(wrongTool);
        Assert.Contains("different tool or symbol", wrongTool!.Message, StringComparison.OrdinalIgnoreCase);

        var (_, wrongHandle) = SoftBudgetPage.Page(
            new[] { "a", "b", "c" },
            epoch: 1,
            budgetHit: false,
            cursor: page.NextCursor,
            pageLimit: 1,
            tool: "symbol_members",
            queryId: "hb",
            emptyMessage: "none",
            completeMessage: "done");
        Assert.IsType<StaleCursorError>(wrongHandle);
    }

    [Fact]
    public void find_refs_cursor_wrong_handle_is_stale()
    {
        var (page, _) = SoftBudgetPage.PageFindRefs(
            new[] { "r1", "r2", "r3" },
            epoch: 1,
            entireSolution: false,
            budgetHit: false,
            cursor: null,
            pageLimit: 1,
            tool: "symbol_find_references",
            queryId: "ha",
            emptyMessage: "none",
            completeMessage: "done");

        var (_, error) = SoftBudgetPage.PageFindRefs(
            new[] { "r1", "r2", "r3" },
            epoch: 1,
            entireSolution: false,
            budgetHit: false,
            cursor: page!.NextCursor,
            pageLimit: 1,
            tool: "symbol_find_references",
            queryId: "hb",
            emptyMessage: "none",
            completeMessage: "done");
        Assert.IsType<StaleCursorError>(error);
    }

    [Fact]
    public void find_refs_v1_cursor_is_rejected_after_dependent_scope_flip()
    {
        var json = JsonSerializer.Serialize(new
        {
            V = "v1",
            Epoch = 1L,
            EntireSolution = false,
            DocIndex = 0,
            LocOffset = 0,
            IssuedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        Assert.False(FindRefsPageCursor.TryDecode(
            cursor, out _, out _, out _, out _, out _, out _, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void generated_cursor_keeps_generator_identity_payload()
    {
        var items = new[] { "s1", "s2", "s3" };

        var (page, error) = SoftBudgetPage.PageGenerated(
            items,
            epoch: 4,
            projectId: "project-a",
            assemblyName: "Gen",
            typeFullName: "G.T",
            cursor: null,
            pageLimit: 2,
            tool: "project_list_generated_sources",
            emptyMessage: "none",
            completeMessage: "Page complete.");

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.True(page!.Truncated);
        Assert.Equal(new[] { "s1", "s2" }, page.Items);
        Assert.True(GeneratedSourcesPageCursor.TryDecode(
            page.NextCursor,
            out var epoch,
            out var projectId,
            out var assembly,
            out var type,
            out var offset,
            out var cursorTool,
            out var cursorError));
        Assert.Null(cursorError);
        Assert.Equal(4, epoch);
        Assert.Equal("project-a", projectId);
        Assert.Equal("Gen", assembly);
        Assert.Equal("G.T", type);
        Assert.Equal(2, offset);
        Assert.Equal("project_list_generated_sources", cursorTool);
        Assert.DoesNotContain("Page complete.", page.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void generated_cursor_wrong_identity_is_stale()
    {
        var cursor = GeneratedSourcesPageCursor.Encode(4, "project-a", "Gen", "G.T", 0, "project_list_generated_sources");

        var (_, error) = SoftBudgetPage.PageGenerated(
            new[] { "s1" },
            epoch: 4,
            projectId: "project-a",
            assemblyName: "Other",
            typeFullName: "G.T",
            cursor: cursor,
            pageLimit: 10,
            tool: "project_list_generated_sources",
            emptyMessage: "none",
            completeMessage: "done");

        Assert.IsType<StaleCursorError>(error);
        Assert.Contains("identity", error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void generated_cursor_from_other_tool_is_stale()
    {
        var cursor = GeneratedSourcesPageCursor.Encode(
            4, "project-a", "Gen", "G.T", 0, "project_list_generated_sources");

        var (_, error) = SoftBudgetPage.PageGenerated(
            new[] { "s1", "s2" },
            epoch: 4,
            projectId: "project-a",
            assemblyName: "Gen",
            typeFullName: "G.T",
            cursor: cursor,
            pageLimit: 10,
            tool: "project_list_generator_diagnostics",
            emptyMessage: "none",
            completeMessage: "done");

        Assert.IsType<StaleCursorError>(error);
        Assert.Contains("different tool", error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("project_list_generated_sources")]
    [InlineData("project_list_generator_diagnostics")]
    public void generated_cursor_from_other_project_is_stale(string tool)
    {
        var cursor = GeneratedSourcesPageCursor.Encode(4, "left", "Gen", "G.T", 1, tool);
        var (_, error) = SoftBudgetPage.PageGenerated(
            new[] { "s1", "s2" }, 4, "right", "Gen", "G.T", cursor, 1, tool, "none", "done");
        Assert.IsType<StaleCursorError>(error);
        Assert.Contains("projectId", error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void generated_cursor_rejects_expired_or_projectless_payload()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = GeneratedSourcesPageCursor.Encode(4, "left", "Gen", "G.T", 1,
            "project_list_generated_sources", now - TimeSpan.FromMinutes(31));
        Assert.False(GeneratedSourcesPageCursor.TryDecode(expired, out _, out _, out _, out _, out _, out _,
            out var error, now));
        Assert.Contains("expired", error, StringComparison.OrdinalIgnoreCase);
        var missing = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $$"""{"V":"v3","Epoch":4,"AssemblyName":"Gen","TypeFullName":"G.T","Offset":1,"IssuedAtUnixMs":{{now.ToUnixTimeMilliseconds()}},"Tool":"project_list_generated_sources"}"""));
        Assert.False(GeneratedSourcesPageCursor.TryDecode(missing, out _, out _, out _, out _, out _, out _,
            out _, now));
    }

    [Fact]
    public void generated_cursor_same_tool_continues()
    {
        var (first, firstError) = SoftBudgetPage.PageGenerated(
            new[] { "s1", "s2", "s3" },
            epoch: 4,
            projectId: "project-a",
            assemblyName: "Gen",
            typeFullName: "G.T",
            cursor: null,
            pageLimit: 2,
            tool: "project_list_generated_sources",
            emptyMessage: "none",
            completeMessage: "done");

        Assert.Null(firstError);
        Assert.NotNull(first);
        Assert.True(first!.Truncated);

        var (second, secondError) = SoftBudgetPage.PageGenerated(
            new[] { "s1", "s2", "s3" },
            epoch: 4,
            projectId: "project-a",
            assemblyName: "Gen",
            typeFullName: "G.T",
            cursor: first.NextCursor,
            pageLimit: 2,
            tool: "project_list_generated_sources",
            emptyMessage: "none",
            completeMessage: "done");

        Assert.Null(secondError);
        Assert.Equal(new[] { "s3" }, second!.Items);
        Assert.False(second.Truncated);
    }

    [Fact]
    public void list_query_modules_do_not_hand_decode_cursors()

    {
        var coreDir = FindCoreDir();
        foreach (var name in new[] { "DynamicInvocationQueryService.cs", "GeneratorQueryService.cs" })
        {
            var text = File.ReadAllText(Path.Combine(coreDir, name));
            Assert.DoesNotContain("MemberPageCursor.TryDecode", text, StringComparison.Ordinal);
            Assert.DoesNotContain("GeneratedSourcesPageCursor.TryDecode", text, StringComparison.Ordinal);
            Assert.Contains("SoftBudgetPage.", text, StringComparison.Ordinal);
        }
    }

    private static string FindCoreDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "DotNetMcp.Core");
            if (File.Exists(Path.Combine(candidate, "SoftBudgetPage.cs")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate src/DotNetMcp.Core from the test assembly.");
    }
}