using System.Security.Cryptography;
using System.Text.Json;

namespace DotNetMcp.Core;

public static class ScanPageCursor
{
    private static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);
    private static readonly ScanCursorCodec Codec = new(SigningKey);
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);

    internal static ScanCursorCodec SharedCodec => Codec;

    public static string Encode(long epoch, string tool, string queryId, int stage, int unitIndex,
        int itemOffset, string? childCursor = null, string? state = null, DateTimeOffset? issuedAt = null) =>
        Codec.Encode(epoch, tool, queryId, stage, unitIndex, itemOffset, childCursor, state, issuedAt);

    public static bool TryDecode(string? cursor, out long epoch, out string tool, out string queryId,
        out int stage, out int unitIndex, out int itemOffset, out string? childCursor,
        out string? state, out string? error, DateTimeOffset? now = null, TimeSpan? ttl = null) =>
        Codec.TryDecode(cursor, out epoch, out tool, out queryId, out stage, out unitIndex, out itemOffset,
            out childCursor, out state, out error, now, ttl);
}

internal sealed class ScanCursorCodec
{
    private const string Version = "v2";
    private const int MacLength = 32;
    private const int InlineLimit = 4096;
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(30);
    private readonly byte[] _signingKey;
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<StateEntry>> _states = new(StringComparer.Ordinal);
    private readonly LinkedList<StateEntry> _order = new();
    private long _stateBytes;

    private sealed record Payload(
        string V, long Epoch, string Tool, string QueryId, int Stage, int UnitIndex,
        int ItemOffset, string? ChildCursor, string? State, string? StateRef, long IssuedAtUnixMs);

    private sealed record StateEntry(string Id, long Epoch, string? Child, string? State, long Bytes);

    internal ScanCursorCodec(byte[] signingKey, int maxEntries = 128, long maxBytes = 16 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _signingKey = signingKey.ToArray();
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
    }

    internal string Encode(long epoch, string tool, string queryId, int stage, int unitIndex,
        int itemOffset, string? childCursor = null, string? state = null, DateTimeOffset? issuedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        var payload = new Payload(Version, epoch, tool, queryId, stage, unitIndex, itemOffset,
            childCursor, state, null, (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (json.Length > InlineLimit && (state is not null || childCursor is not null))
        {
            var stateRef = Store(epoch, childCursor, state);
            payload = payload with { ChildCursor = null, State = null, StateRef = stateRef };
            json = JsonSerializer.SerializeToUtf8Bytes(payload);
        }
        var wire = new byte[MacLength + json.Length];
        HMACSHA256.HashData(_signingKey, json).CopyTo(wire, 0);
        json.CopyTo(wire, MacLength);
        return Convert.ToBase64String(wire);
    }

    internal bool TryDecode(string? cursor, out long epoch, out string tool, out string queryId,
        out int stage, out int unitIndex, out int itemOffset, out string? childCursor,
        out string? state, out string? error, DateTimeOffset? now = null, TimeSpan? ttl = null)
    {
        epoch = 0;
        tool = queryId = string.Empty;
        stage = unitIndex = itemOffset = 0;
        childCursor = state = error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(cursor)) throw new FormatException();
            var wire = Convert.FromBase64String(cursor);
            if (wire.Length <= MacLength) throw new FormatException();
            var json = wire.AsSpan(MacLength);
            var actual = HMACSHA256.HashData(_signingKey, json);
            if (!CryptographicOperations.FixedTimeEquals(wire.AsSpan(0, MacLength), actual))
                throw new FormatException();
            var payload = JsonSerializer.Deserialize<Payload>(json);
            if (payload is null || payload.V != Version || string.IsNullOrWhiteSpace(payload.Tool) ||
                string.IsNullOrWhiteSpace(payload.QueryId) || payload.Stage < 0 || payload.UnitIndex < 0 ||
                payload.ItemOffset < 0 || payload.IssuedAtUnixMs <= 0 ||
                (payload.StateRef is not null && (payload.State is not null || payload.ChildCursor is not null)))
                throw new FormatException();
            var issued = DateTimeOffset.FromUnixTimeMilliseconds(payload.IssuedAtUnixMs);
            var clock = now ?? DateTimeOffset.UtcNow;
            if (issued - clock > FutureTolerance)
            {
                error = "Cursor issue time is in the future.";
                return false;
            }
            if (clock - issued > (ttl ?? ScanPageCursor.DefaultTtl))
            {
                error = "Cursor has expired (TTL exceeded).";
                return false;
            }
            if (payload.StateRef is not null && !TryGet(payload.StateRef, payload.Epoch, out childCursor, out state))
            {
                error = "Cursor state is no longer available.";
                return false;
            }
            epoch = payload.Epoch;
            tool = payload.Tool;
            queryId = payload.QueryId;
            stage = payload.Stage;
            unitIndex = payload.UnitIndex;
            itemOffset = payload.ItemOffset;
            if (payload.StateRef is null)
            {
                childCursor = payload.ChildCursor;
                state = payload.State;
            }
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            error = "Cursor payload is invalid.";
            return false;
        }
    }

    private string Store(long epoch, string? child, string? state)
    {
        var size = 128L + 2L * ((child?.Length ?? 0L) + (state?.Length ?? 0L));
        if (size > _maxBytes) throw new ScanStateCapacityException();
        lock (_gate)
        {
            string id;
            do { id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)); }
            while (_states.ContainsKey(id));
            while (_order.Count >= _maxEntries || _stateBytes + size > _maxBytes)
            {
                var oldest = _order.Last!;
                _order.RemoveLast();
                _states.Remove(oldest.Value.Id);
                _stateBytes -= oldest.Value.Bytes;
            }
            var entry = new StateEntry(id, epoch, child, state, size);
            _states.Add(id, _order.AddFirst(entry));
            _stateBytes += size;
            return id;
        }
    }

    private bool TryGet(string id, long epoch, out string? child, out string? state)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(id, out var node) && node.Value.Epoch == epoch)
            {
                _order.Remove(node);
                _order.AddFirst(node);
                child = node.Value.Child;
                state = node.Value.State;
                return true;
            }
        }
        child = state = null;
        return false;
    }
}

internal sealed class ScanStateCapacityException : Exception
{
}
