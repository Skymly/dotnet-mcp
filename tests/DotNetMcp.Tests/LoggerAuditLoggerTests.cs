using DotNetMcp.Server;
using Microsoft.Extensions.Logging;

namespace DotNetMcp.Tests;

public class LoggerAuditLoggerTests
{
    [Fact]
    public void tool_failed_logs_only_kind_and_tool_not_exception_details()
    {
        var logger = new CaptureLogger();
        var audit = new LoggerAuditLogger(new SingleLoggerFactory(logger), AuditOptions.Default);
        Exception error;
        try
        {
            throw new InvalidOperationException("benign diagnostic marker");
        }
        catch (InvalidOperationException ex)
        {
            error = ex;
        }

        Assert.NotNull(error.StackTrace);
        audit.ToolFailed("workspace_open", error);

        var entry = Assert.Single(logger.Entries);
        Assert.Null(entry.Exception);
        Assert.Contains("tool_failed", entry.Message, StringComparison.Ordinal);
        Assert.Contains("workspace_open", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("benign diagnostic marker", entry.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "ToolName", "{OriginalFormat}" }, entry.Fields.Select(field => field.Key));
        Assert.DoesNotContain(entry.Fields, field =>
            field.Value?.ToString()?.Contains("benign diagnostic marker", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void path_control_characters_are_escaped_before_they_reach_the_log()
    {
        var logger = new CaptureLogger();
        var audit = new LoggerAuditLogger(new SingleLoggerFactory(logger), AuditOptions.Default);

        audit.ToolInvoked("workspace_open", "C:\\repo\\file.cs\r\n audit forged \u001b[31mred");

        var message = Assert.Single(logger.Messages);
        Assert.Contains("workspace_open", message, StringComparison.Ordinal);
        Assert.Contains("file.cs", message, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", message, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", message, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", message, StringComparison.Ordinal);
        Assert.Contains("\\u000D", message, StringComparison.Ordinal);
        Assert.Contains("\\u000A", message, StringComparison.Ordinal);
        Assert.Contains("\\u001B", message, StringComparison.Ordinal);
    }

    [Fact]
    public void long_audit_path_is_truncated()
    {
        var logger = new CaptureLogger();
        var audit = new LoggerAuditLogger(new SingleLoggerFactory(logger), AuditOptions.Default);
        var path = new string('a', 2000) + "\n";

        audit.PathPolicyDenied("xaml_diagnostics", path);

        var message = Assert.Single(logger.Messages);
        Assert.DoesNotContain("\n", message, StringComparison.Ordinal);
        Assert.Contains("...", message, StringComparison.Ordinal);
        Assert.True(message.Length < 800, message.Length.ToString());
    }

    [Fact]
    public void disabled_audit_writes_nothing()
    {
        var logger = new CaptureLogger();
        var audit = new LoggerAuditLogger(new SingleLoggerFactory(logger), new AuditOptions { Enabled = false });

        audit.ToolInvoked("workspace_open", "secret.cs");
        audit.PathPolicyDenied("workspace_open", "secret.cs");
        audit.ToolFailed("workspace_open", new InvalidOperationException("benign diagnostic marker"));

        Assert.Empty(logger.Messages);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void log_line_records_path_metadata_not_file_contents()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-audit-sink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "Secret.cs");
        const string source = "TOP_SECRET_CONTENT class Secret {}";
        File.WriteAllText(path, source);
        var logger = new CaptureLogger();
        var audit = new LoggerAuditLogger(new SingleLoggerFactory(logger), AuditOptions.Default);

        try
        {
            audit.ToolInvoked("workspace_open", path);
            audit.PathPolicyDenied("xaml_diagnostics", path);

            var joined = string.Join('\n', logger.Messages);
            Assert.Contains("tool_invoked", joined, StringComparison.Ordinal);
            Assert.Contains("path_policy_denied", joined, StringComparison.Ordinal);
            Assert.Contains("Secret.cs", joined, StringComparison.Ordinal);
            Assert.DoesNotContain("TOP_SECRET_CONTENT", joined, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }
    private sealed class SingleLoggerFactory : ILoggerFactory
    {
        private readonly ILogger _logger;

        public SingleLoggerFactory(ILogger logger) => _logger = logger;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => _logger;

        public void Dispose()
        {
        }
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<string> Messages { get; } = new();
        public List<(string Message, Exception? Exception, IReadOnlyList<KeyValuePair<string, object?>> Fields)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Add(message);
            var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.ToArray() : [];
            Entries.Add((message, exception, fields));
        }
    }
}