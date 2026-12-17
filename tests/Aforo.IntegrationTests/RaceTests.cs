using System.Collections.Concurrent;
using Xunit;

namespace Aforo.IntegrationTests;

/// <summary>Sheet §7: own race with Parallel.ForEachAsync and 300 tasks on one event.</summary>
[Collection(AppGroup.Name)]
public sealed class RaceTests(AforoFactory factory)
{
    private readonly Api api = new(factory.CreateClient());

    [Fact]
    public async Task Three_hundred_concurrent_bookings_never_oversell()
    {
        const int Capacity = 40;
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var ev = await api.Post(Seed.Org + "/events", owner, new
        {
            venueId = Seed.NwHall,
            title = "Stampede",
            start = "2027-03-25T14:00:00Z",
            end = "2027-03-25T16:00:00Z",
            capacity = Capacity,
            waitlistEnabled = true,
        });
        var id = ev.Json["id"]!.GetValue<string>();
        Assert.Equal(200, (await api.Post($"{Seed.Org}/events/{id}/publish", owner)).Status);
        var users = (await api.Post("/__test__/users", json: new { orgId = Seed.Northwind, count = 300, emailPrefix = "race" })).Json["users"]!.AsArray()
            .Select(u => u!["accessToken"]!.GetValue<string>()).ToList();

        var outcomes = new ConcurrentBag<(int Status, string? BookingStatus)>();
        await Parallel.ForEachAsync(users, new ParallelOptions { MaxDegreeOfParallelism = 300, CancellationToken = TestContext.Current.CancellationToken }, async (token, _) =>
        {
            var r = await api.Post($"{Seed.Org}/events/{id}/bookings", token, new { seats = 1 }, Api.Key());
            outcomes.Add((r.Status, r.Status == 201 ? r.Json["status"]!.GetValue<string>() : null));
        });

        Assert.DoesNotContain(outcomes, o => o.Status >= 500);
        var confirmed = outcomes.Count(o => o.BookingStatus == "confirmed");
        var waitlisted = outcomes.Count(o => o.BookingStatus == "waitlisted");
        var full = outcomes.Count(o => o.Status == 409);
        Assert.Equal(Capacity, confirmed);
        Assert.Equal((Capacity + 1) / 2, waitlisted); // RN-03: the waitlist fills to its cap, never past it
        Assert.Equal(300, confirmed + waitlisted + full);
        var availability = (await api.Get($"{Seed.Org}/events/{id}/availability", owner)).Json;
        Assert.Equal(Capacity, availability["seatsTaken"]!.GetValue<int>());
        Assert.Equal(waitlisted, availability["waitlistTaken"]!.GetValue<int>());
        var metrics = await api.Get("/metrics");
        Assert.Contains("aforo_booking_conflict_retries", metrics.Text, StringComparison.Ordinal);
    }
}
