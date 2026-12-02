namespace DotNetMcp.Xaml;

internal static class XamlMarkup
{
    internal readonly record struct Binding(string Path, int PathOffset, bool HasExplicitSource);
    internal readonly record struct TypeToken(string Value, int Offset);

    internal static bool TryReadBinding(string raw, out Binding binding)
    {
        binding = default;
        if (!TryReadEnvelope(raw, out var nameStart, out var nameEnd, out var end) ||
            raw[nameStart..nameEnd] is not ("Binding" or "CompiledBinding"))
        {
            return false;
        }

        var path = "";
        var pathOffset = nameEnd;
        var hasPath = false;
        var explicitSource = false;
        foreach (var (start, length) in Arguments(raw, nameEnd, end))
        {
            var (argumentStart, argumentEnd) = Trim(raw, start, start + length);
            if (argumentStart == argumentEnd) continue;
            var equals = FindTopLevelEquals(raw, argumentStart, argumentEnd);
            if (equals < 0)
            {
                if (!hasPath)
                {
                    (path, pathOffset) = ReadValue(raw, argumentStart, argumentEnd);
                    hasPath = true;
                }
            }
            else
            {
                var (keyStart, keyEnd) = Trim(raw, argumentStart, equals);
                var key = raw[keyStart..keyEnd];
                if (key is "Source" or "ElementName" or "RelativeSource")
                {
                    explicitSource = true;
                }
                if (key == "Path")
                {
                    (path, pathOffset) = ReadValue(raw, equals + 1, argumentEnd);
                    hasPath = true;
                }
            }
            if (raw[argumentStart..argumentEnd].Contains("$parent", StringComparison.Ordinal))
            {
                explicitSource = true;
            }
        }

        binding = new Binding(path, pathOffset, explicitSource);
        return true;
    }

    internal static bool TryReadTypeToken(
        string raw, Func<string, string?> lookupNamespace, out TypeToken token)
    {
        var (start, end) = Trim(raw, 0, raw.Length);
        if (start == end)
        {
            token = default;
            return false;
        }
        if (raw[start] == '{')
        {
            return TryReadMarkupToken(raw, "Type", lookupNamespace, out token);
        }
        token = new TypeToken(raw[start..end], start);
        return true;
    }

    internal static bool TryReadMarkupToken(
        string raw, string directive, Func<string, string?> lookupNamespace, out TypeToken token)
    {
        token = default;
        if (!TryReadEnvelope(raw, out var nameStart, out var nameEnd, out var end))
        {
            return false;
        }
        var name = raw[nameStart..nameEnd];
        var colon = name.IndexOf(':');
        if (colon <= 0 || !string.Equals(name[(colon + 1)..], directive, StringComparison.Ordinal) ||
            lookupNamespace(name[..colon]) is not { } ns || !XamlDocumentService.IsXamlNamespace(ns))
        {
            return false;
        }
        var (start, stop) = Trim(raw, nameEnd, end);
        if (start == stop) return false;
        token = new TypeToken(raw[start..stop], start);
        return true;
    }

    private static bool TryReadEnvelope(string raw, out int nameStart, out int nameEnd, out int end)
    {
        nameStart = nameEnd = end = 0;
        var (start, stop) = Trim(raw, 0, raw.Length);
        if (start == stop || raw[start] != '{') return false;
        var i = start + 1;
        while (i < stop && char.IsWhiteSpace(raw[i])) i++;
        nameStart = i;
        while (i < stop && !char.IsWhiteSpace(raw[i]) && raw[i] is not ('}' or ',')) i++;
        nameEnd = i;
        if (nameStart == nameEnd) return false;
        var depth = 0;
        var quote = '\0';
        for (; i < stop; i++)
        {
            var c = raw[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < stop) i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '\'' or '"') quote = c;
            else if (c == '{') depth++;
            else if (c == '}')
            {
                if (depth > 0) depth--;
                else
                {
                    end = i;
                    return raw[(i + 1)..stop].All(char.IsWhiteSpace);
                }
            }
        }
        return false;
    }

    private static IEnumerable<(int Start, int Length)> Arguments(string raw, int start, int end)
    {
        var depth = 0;
        var quote = '\0';
        var argumentStart = start;
        for (var i = start; i < end; i++)
        {
            var c = raw[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < end) i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '\'' or '"') quote = c;
            else if (c == '{') depth++;
            else if (c == '}') depth--;
            else if (c == ',' && depth == 0)
            {
                yield return (argumentStart, i - argumentStart);
                argumentStart = i + 1;
            }
        }
        yield return (argumentStart, end - argumentStart);
    }

    private static int FindTopLevelEquals(string raw, int start, int end)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = start; i < end; i++)
        {
            var c = raw[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < end) i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '\'' or '"') quote = c;
            else if (c == '{') depth++;
            else if (c == '}') depth--;
            else if (c == '=' && depth == 0) return i;
        }
        return -1;
    }

    private static (string Value, int Offset) ReadValue(string raw, int start, int end)
    {
        (start, end) = Trim(raw, start, end);
        if (end - start >= 2 && (raw[start] is '\'' or '"') && raw[end - 1] == raw[start])
        {
            start++;
            end--;
        }
        return (raw[start..end], start);
    }

    private static (int Start, int End) Trim(string raw, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(raw[start])) start++;
        while (end > start && char.IsWhiteSpace(raw[end - 1])) end--;
        return (start, end);
    }
}
