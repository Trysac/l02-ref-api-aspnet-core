using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aforo.Domain;

/// <summary>Wire timestamps: UTC RFC 3339 ending in Z (spec §3.8).</summary>
public static partial class Timestamps
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2}(\.\d+)?([Zz]|[+-]\d{2}:\d{2})$")]
    private static partial Regex Rfc3339();

    /// <summary>Milliseconds only when present, like the oracle.</summary>
    public static string Format(DateTime t)
    {
        var utc = DateTime.SpecifyKind(t.ToUniversalTime(), DateTimeKind.Utc);
        return utc.Ticks % TimeSpan.TicksPerSecond / 10 != 0
            ? utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
            : utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static string? FormatNullable(DateTime? t) => t is null ? null : Format(t.Value);

    /// <summary>Parses a full RFC 3339 date-time with an offset into UTC.</summary>
    public static bool TryParse(string? s, out DateTime utc)
    {
        utc = default;
        if (s is null || !Rfc3339().IsMatch(s))
        {
            return false;
        }
        if (!DateTimeOffset.TryParse(s.ToUpperInvariant(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            return false;
        }
        utc = DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Utc);
        return true;
    }

    public static DateTime Parse(string s) =>
        TryParse(s, out var t) ? t : throw new FormatException($"not an RFC 3339 timestamp: {s}");
}

/// <summary>RFC 6902 JSON Patch between two representations (RN-12).</summary>
public static class JsonPatch
{
    public static JsonArray Creation(JsonObject doc) =>
        [new JsonObject { ["op"] = "add", ["path"] = "", ["value"] = doc.DeepClone() }];

    public static JsonArray Removal() => [new JsonObject { ["op"] = "remove", ["path"] = "" }];

    private static string Escape(string token) => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>Minimal patch turning old into new: objects recursively, anything else replaced.</summary>
    public static JsonArray Diff(JsonNode? before, JsonNode? after, string path = "")
    {
        var ops = new JsonArray();
        if (before is JsonObject o && after is JsonObject n)
        {
            foreach (var (key, _) in o)
            {
                if (!n.ContainsKey(key))
                {
                    ops.Add(new JsonObject { ["op"] = "remove", ["path"] = $"{path}/{Escape(key)}" });
                }
            }
            foreach (var (key, value) in n)
            {
                var child = $"{path}/{Escape(key)}";
                if (!o.TryGetPropertyValue(key, out var old))
                {
                    ops.Add(new JsonObject { ["op"] = "add", ["path"] = child, ["value"] = value?.DeepClone() });
                }
                else
                {
                    foreach (var op in Diff(old, value, child))
                    {
                        ops.Add(op!.DeepClone());
                    }
                }
            }
            return ops;
        }
        if (JsonNode.DeepEquals(before, after))
        {
            return ops;
        }
        ops.Add(new JsonObject { ["op"] = "replace", ["path"] = path, ["value"] = after?.DeepClone() });
        return ops;
    }
}

/// <summary>RFC 4180 attendee export with CSV-injection escaping (RN-13).</summary>
public static class Csv
{
    public const string Header = "bookingId,displayName,email,seats,status,createdAt,checkedInAt";

    public static string EscapeCell(string v) => v.Length > 0 && "=+-@\t\r".Contains(v[0], StringComparison.Ordinal) ? "'" + v : v;

    public static string QuoteCell(string v) =>
        v.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;

    public static string Render(IEnumerable<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var b = new StringBuilder(Header).Append("\r\n");
        foreach (var row in rows)
        {
            b.AppendJoin(',', row.Select(c => QuoteCell(EscapeCell(c)))).Append("\r\n");
        }
        return b.ToString();
    }
}
