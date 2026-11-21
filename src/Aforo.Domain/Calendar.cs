using System.Globalization;
using System.Text;

namespace Aforo.Domain;

/// <summary>One VEVENT of the organization feed (RN-13).</summary>
public sealed record FeedEvent(string Id, string Title, string? Description, DateTime Start, DateTime End,
    string VenueName, DateTime UpdatedAt);

/// <summary>RFC 5545 feed of an organization's published events. Spec 1.1.0 (#15): DTSTART and DTEND
/// are UTC, with no TZID and no VTIMEZONE, so the times stay right across daylight-saving changes.</summary>
public static class Calendar
{
    public static string EscapeText(string v) =>
        v.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(";", "\\;", StringComparison.Ordinal)
         .Replace(",", "\\,", StringComparison.Ordinal).Replace("\r\n", "\\n", StringComparison.Ordinal)
         .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\n", StringComparison.Ordinal);

    /// <summary>Folds a content line at 75 octets without splitting a UTF-8 sequence.</summary>
    public static IEnumerable<string> Fold(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var current = new StringBuilder();
        var size = 0;
        var e = StringInfo.GetTextElementEnumerator(line);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            var width = Encoding.UTF8.GetByteCount(element);
            if (size + width > 75)
            {
                yield return current.ToString();
                current.Clear().Append(' ');
                size = 1;
            }
            current.Append(element);
            size += width;
        }
        yield return current.ToString();
    }

    private static string Utc(DateTime t) => t.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    public static string Render(string orgName, IReadOnlyList<FeedEvent> events, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(events);
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Aforo//L02 ASP.NET Core 1.0//EN",
            "CALSCALE:GREGORIAN", "X-WR-CALNAME:" + EscapeText(orgName),
        };
        foreach (var e in events)
        {
            lines.AddRange([
                "BEGIN:VEVENT", $"UID:{e.Id}@aforo", "DTSTAMP:" + Utc(now),
                "DTSTART:" + Utc(e.Start), "DTEND:" + Utc(e.End),
                "SUMMARY:" + EscapeText(e.Title), "LOCATION:" + EscapeText(e.VenueName),
                "LAST-MODIFIED:" + Utc(e.UpdatedAt),
            ]);
            if (!string.IsNullOrEmpty(e.Description))
            {
                lines.Add("DESCRIPTION:" + EscapeText(e.Description));
            }
            lines.Add("END:VEVENT");
        }
        lines.Add("END:VCALENDAR");
        var b = new StringBuilder();
        foreach (var l in lines)
        {
            foreach (var f in Fold(l))
            {
                b.Append(f).Append("\r\n");
            }
        }
        return b.ToString();
    }
}
