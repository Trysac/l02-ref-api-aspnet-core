using System.Globalization;
using System.Text;

namespace Aforo.Domain;

/// <summary>One VEVENT of the organization feed (RN-13).</summary>
public sealed record FeedEvent(string Id, string Title, string? Description, DateTime Start, DateTime End,
    string TimeZone, string VenueName, DateTime UpdatedAt);

/// <summary>RFC 5545 feed of an organization's published events.</summary>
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

    private static readonly Dictionary<string, string[]> Bodies = new(StringComparer.Ordinal)
    {
        ["America/Toronto"] =
        [
            "BEGIN:DAYLIGHT", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "TZNAME:EDT",
            "DTSTART:19700308T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "END:DAYLIGHT",
            "BEGIN:STANDARD", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "TZNAME:EST",
            "DTSTART:19701101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "END:STANDARD",
        ],
        ["Europe/Madrid"] =
        [
            "BEGIN:DAYLIGHT", "TZOFFSETFROM:+0100", "TZOFFSETTO:+0200", "TZNAME:CEST",
            "DTSTART:19700329T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU", "END:DAYLIGHT",
            "BEGIN:STANDARD", "TZOFFSETFROM:+0200", "TZOFFSETTO:+0100", "TZNAME:CET",
            "DTSTART:19701025T030000", "RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU", "END:STANDARD",
        ],
    };

    public static string FormatOffset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs.Hours:00}{abs.Minutes:00}");
    }

    private static TimeZoneInfo Zone(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    private static string Local(string zone, DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone(zone))
            .ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);

    private static string Utc(DateTime t) => t.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    public static string Render(string orgName, IReadOnlyList<FeedEvent> events, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(events);
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Aforo//L02 ASP.NET Core 1.0//EN",
            "CALSCALE:GREGORIAN", "X-WR-CALNAME:" + EscapeText(orgName),
        };
        var samples = new SortedDictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            samples.TryAdd(e.TimeZone, e.Start);
        }
        foreach (var (zone, sample) in samples)
        {
            lines.Add("BEGIN:VTIMEZONE");
            lines.Add("TZID:" + zone);
            if (Bodies.TryGetValue(zone, out var body))
            {
                lines.AddRange(body);
            }
            else
            {
                var offset = FormatOffset(Zone(zone).GetUtcOffset(DateTime.SpecifyKind(sample, DateTimeKind.Utc)));
                lines.AddRange(["BEGIN:STANDARD", "TZOFFSETFROM:" + offset, "TZOFFSETTO:" + offset, "DTSTART:19700101T000000", "END:STANDARD"]);
            }
            lines.Add("END:VTIMEZONE");
        }
        foreach (var e in events)
        {
            lines.AddRange([
                "BEGIN:VEVENT", $"UID:{e.Id}@aforo", "DTSTAMP:" + Utc(now),
                $"DTSTART;TZID={e.TimeZone}:{Local(e.TimeZone, e.Start)}",
                $"DTEND;TZID={e.TimeZone}:{Local(e.TimeZone, e.End)}",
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
