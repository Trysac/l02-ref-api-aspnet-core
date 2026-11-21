using System.Text;
using System.Text.Json.Nodes;
using Aforo.Domain;
using Xunit;

namespace Aforo.UnitTests;

/// <summary>Exact outputs and boundaries (mutation testing, sheet section 7: Stryker >= 70 %).</summary>
public sealed class GoldenAndBoundaryTests
{
    private static readonly DateTime Now = new(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private const string Golden = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Aforo//L02 ASP.NET Core 1.0//EN
        CALSCALE:GREGORIAN
        X-WR-CALNAME:Org\, Inc
        BEGIN:VTIMEZONE
        TZID:America/Lima
        BEGIN:STANDARD
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0500
        DTSTART:19700101T000000
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VTIMEZONE
        TZID:America/Toronto
        BEGIN:DAYLIGHT
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0400
        TZNAME:EDT
        DTSTART:19700308T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
        END:DAYLIGHT
        BEGIN:STANDARD
        TZOFFSETFROM:-0400
        TZOFFSETTO:-0500
        TZNAME:EST
        DTSTART:19701101T020000
        RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VTIMEZONE
        TZID:Europe/Madrid
        BEGIN:DAYLIGHT
        TZOFFSETFROM:+0100
        TZOFFSETTO:+0200
        TZNAME:CEST
        DTSTART:19700329T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU
        END:DAYLIGHT
        BEGIN:STANDARD
        TZOFFSETFROM:+0200
        TZOFFSETTO:+0100
        TZNAME:CET
        DTSTART:19701025T030000
        RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:e1@aforo
        DTSTAMP:20270301T120000Z
        DTSTART;TZID=America/Toronto:20270302T070000
        DTEND;TZID=America/Toronto:20270302T090000
        SUMMARY:Toronto\; talk
        LOCATION:Hall
        LAST-MODIFIED:20270301T120000Z
        DESCRIPTION:line1\nline2
        END:VEVENT
        BEGIN:VEVENT
        UID:e2@aforo
        DTSTAMP:20270301T120000Z
        DTSTART;TZID=Europe/Madrid:20270303T130000
        DTEND;TZID=Europe/Madrid:20270303T150000
        SUMMARY:Madrid
        LOCATION:Sala
        LAST-MODIFIED:20270301T120000Z
        END:VEVENT
        BEGIN:VEVENT
        UID:e3@aforo
        DTSTAMP:20270301T120000Z
        DTSTART;TZID=America/Lima:20270304T070000
        DTEND;TZID=America/Lima:20270304T090000
        SUMMARY:Lima
        LOCATION:Sede
        LAST-MODIFIED:20270301T120000Z
        END:VEVENT
        END:VCALENDAR

        """;

    [Fact]
    public void Calendar_feed_matches_the_golden_rendering()
    {
        var ics = Calendar.Render("Org, Inc", [
            new FeedEvent("e1", "Toronto; talk", "line1\nline2", Now.AddDays(1), Now.AddDays(1).AddHours(2), "America/Toronto", "Hall", Now),
            new FeedEvent("e2", "Madrid", null, Now.AddDays(2), Now.AddDays(2).AddHours(2), "Europe/Madrid", "Sala", Now),
            new FeedEvent("e3", "Lima", null, Now.AddDays(3), Now.AddDays(3).AddHours(2), "America/Lima", "Sede", Now),
        ], Now);
        Assert.Equal(Golden.ReplaceLineEndings("\r\n"), ics);
    }

    [Fact]
    public void Calendar_folds_at_75_octets_with_a_leading_space()
    {
        Assert.Equal([new string('a', 75)], Calendar.Fold(new string('a', 75)));
        Assert.Equal([new string('a', 75), " a"], Calendar.Fold(new string('a', 76)).ToList());
        var text = "SUMMARY:" + new string('é', 40); // two-byte characters are never split
        var multi = Calendar.Fold(text).ToList();
        Assert.True(multi.Count > 1);
        Assert.All(multi, l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75));
        Assert.All(multi.Skip(1), l => Assert.StartsWith(" ", l, StringComparison.Ordinal));
        Assert.Equal(text, string.Concat(multi.Select((l, i) => i == 0 ? l : l[1..])));
        Assert.Equal("a\\nb\\nc\\nd", Calendar.EscapeText("a\r\nb\nc\rd"));
        Assert.Equal("+0000", Calendar.FormatOffset(TimeSpan.Zero));
        Assert.Throws<ArgumentNullException>(() => Calendar.Fold(null!).ToList());
        Assert.Throws<ArgumentNullException>(() => Calendar.Render("o", null!, Now));
    }

    [Fact]
    public void Json_patch_outputs_are_exact()
    {
        var diff = JsonPatch.Diff(JsonNode.Parse("""{"a~b":1,"c/d":2,"keep":true,"gone":1}"""), JsonNode.Parse("""{"a~b":3,"c/d":2,"keep":true,"new":null}"""));
        Assert.Equal("""[{"op":"remove","path":"/gone"},{"op":"replace","path":"/a~0b","value":3},{"op":"add","path":"/new","value":null}]""", diff.ToJsonString());
        Assert.Equal("""[{"op":"replace","path":"/c~1d","value":5}]""", JsonPatch.Diff(JsonNode.Parse("""{"c/d":2}"""), JsonNode.Parse("""{"c/d":5}""")).ToJsonString());
        Assert.Equal("""[{"op":"add","path":"","value":{"x":1}}]""", JsonPatch.Creation(new JsonObject { ["x"] = 1 }).ToJsonString());
        Assert.Equal("""[{"op":"remove","path":""}]""", JsonPatch.Removal().ToJsonString());
        Assert.Empty(JsonPatch.Diff(JsonNode.Parse("""{"a":[1]}"""), JsonNode.Parse("""{"a":[1]}""")));
    }

    [Fact]
    public void Csv_rendering_is_exact()
    {
        Assert.Equal("bookingId,displayName,email,seats,status,createdAt,checkedInAt\r\n1,'=cmd,\"a,b\",2,confirmed,t,\r\n",
            Csv.Render([["1", "=cmd", "a,b", "2", "confirmed", "t", ""]]));
        Assert.Equal("plain", Csv.EscapeCell("plain"));
        Assert.Equal("", Csv.EscapeCell(""));
        Assert.Equal("'-1", Csv.EscapeCell("-1"));
        Assert.Equal("plain", Csv.QuoteCell("plain"));
        Assert.Equal("\",x\"", Csv.QuoteCell(",x"));
        Assert.Equal("\"line\nbreak\"", Csv.QuoteCell("line\nbreak"));
        Assert.Throws<ArgumentNullException>(() => Csv.Render(null!));
    }

    [Fact]
    public void Timestamps_round_and_reject()
    {
        Assert.Equal("2027-03-01T12:00:00.001Z", Timestamps.Format(Now.AddMilliseconds(1)));
        Assert.Equal("2027-03-01T12:00:00Z", Timestamps.FormatNullable(Now));
        Assert.Equal(Now, Timestamps.Parse("2027-03-01T12:00:00Z"));
        var ex = Assert.Throws<FormatException>(() => Timestamps.Parse("nope"));
        Assert.Contains("nope", ex.Message, StringComparison.Ordinal);
        Assert.False(Timestamps.TryParse("2027-02-30T12:00:00Z", out _));
        Assert.False(Timestamps.TryParse("", out _));
    }

    [Fact]
    public void Rule_boundaries()
    {
        Assert.Equal("finished", Rules.WireStatus(EventStatus.Published, Now, Now)); // end == now
        Assert.Equal("cancelled", Rules.WireStatus(EventStatus.Cancelled, Now.AddDays(-1), Now));
        Assert.False(Rules.Bookable(EventStatus.Published, Now, Now)); // start == now
        Assert.True(Rules.ActiveForUniqueness(BookingStatus.Waitlisted));
        Assert.True(Rules.ActiveForUniqueness(BookingStatus.Confirmed));
        Assert.True(Rules.ActiveForUniqueness(BookingStatus.CheckedIn));
        Assert.True(Rules.Seated(BookingStatus.CheckedIn));
        Assert.False(Rules.Seated(BookingStatus.Waitlisted));
        Assert.False(Rules.CancelledWithEvent(BookingStatus.CheckedIn));
        Assert.Equal("waitlisted", Rules.Decide(10, true, 10, 3, 2)); // 3 + 2 == the queue's capacity of 5
        Assert.Null(Rules.Decide(10, true, 10, 4, 2));
        Assert.Equal("confirmed", Rules.Decide(10, false, 8, 0, 2)); // exactly fills
        Assert.Equal(["a"], Rules.SelectPromotions(2, [new Candidate("a", 2), new Candidate("b", 1)])); // nothing left after a
        Assert.Equal(["a", "c"], Rules.SelectPromotions(3, [new Candidate("a", 2), new Candidate("b", 2), new Candidate("c", 1)]));
        Assert.Throws<ArgumentNullException>(() => Rules.SelectPromotions(1, null!));
        Assert.False(Rules.MemberCancellationOpen(Now, Now.AddMinutes(120), 120)); // now == start - window
        Assert.True(Rules.MemberCancellationOpen(Now, Now.AddMinutes(121), 120));
        Assert.True(Rules.CheckInOpen(Now, Now.AddMinutes(30), Now.AddHours(1))); // opens exactly 30 minutes before
        Assert.True(Rules.CheckInOpen(Now, Now.AddHours(-1), Now)); // closes at the end, inclusive
        Assert.False(Rules.CheckInOpen(Now, Now.AddHours(-2), Now.AddMinutes(-1)));
    }
}
