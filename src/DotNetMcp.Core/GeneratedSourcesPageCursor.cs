using System.Text;
using System.Text.Json;

namespace DotNetMcp.Core;

/// <summary>
/// Opaque page cursor for generated-source lists. Keys include generator identity because HintName
/// is not unique across generators (ADR-0001 §6 / Spike S1 Q4), plus the issuing tool so list
/// and diagnostics pages cannot be chained.
/// </summary>
public static class GeneratedSourcesPageCursor
{
    private const string Version = "v3";
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);

    private sealed record Payload(
        string V,
        long Epoch,
        string ProjectId,
        string AssemblyName,
        string TypeFullName,
        int Offset,
        long IssuedAtUnixMs,
        string Tool);

    public static string Encode(
        long epoch,
        string projectId,
        string assemblyName,
        string typeFullName,
        int offset,
        string tool,
        DateTimeOffset? issuedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var issued = (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        var json = JsonSerializer.Serialize(new Payload(
            Version,
            epoch,
            projectId,
            assemblyName,
            typeFullName,
            offset,
            issued,
            tool));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    public static bool TryDecode(
        string? cursor,
        out long epoch,
        out string projectId,
        out string assemblyName,
        out string typeFullName,
        out int offset,
        out string tool,
        out string? error,
        DateTimeOffset? now = null,
        TimeSpan? ttl = null)
    {
        epoch = 0;
        projectId = string.Empty;
        assemblyName = string.Empty;
        typeFullName = string.Empty;
        offset = 0;
        tool = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(cursor))
        {
            error = "Cursor is empty.";
            return false;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var payload = JsonSerializer.Deserialize<Payload>(json);
            if (payload is null ||
                !string.Equals(payload.V, Version, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(payload.ProjectId) ||
                string.IsNullOrWhiteSpace(payload.AssemblyName) ||
                string.IsNullOrWhiteSpace(payload.TypeFullName) ||
                string.IsNullOrWhiteSpace(payload.Tool) ||
                payload.Offset < 0 ||
                payload.IssuedAtUnixMs <= 0)
            {
                error = "Cursor payload is invalid.";
                return false;
            }

            var clock = now ?? DateTimeOffset.UtcNow;
            var maxAge = ttl ?? DefaultTtl;
            var issuedAt = DateTimeOffset.FromUnixTimeMilliseconds(payload.IssuedAtUnixMs);
            if (clock - issuedAt > maxAge)
            {
                error = "Cursor has expired (TTL exceeded).";
                return false;
            }

            epoch = payload.Epoch;
            projectId = payload.ProjectId;
            assemblyName = payload.AssemblyName;
            typeFullName = payload.TypeFullName;
            offset = payload.Offset;
            tool = payload.Tool;
            return true;
        }
        catch (Exception)
        {
            error = "Cursor could not be decoded.";
            return false;
        }
    }
}
