using System.Diagnostics;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>
/// The start-up warm-up behind the readiness gate (ADR 0008). Until it has run, /readyz answers
/// 503, so the compose healthcheck (and a load balancer) keeps traffic away from a cold process.
/// It opens the SQL Server pool to its minimum and sends the hot read routes through the real
/// HTTP pipeline on loopback, as an existing member when there is one (JIT, EF query cache, SQL
/// plan cache). Best effort: a failure is logged and the process still becomes ready, bounded by
/// <see cref="Budget"/>; the store and outbox checks of /readyz still apply.
/// </summary>
public static class Warmup
{
    /// <summary>Upper bound of the whole warm-up; past it the process becomes ready anyway.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    /// <summary>Requests per hot route: 5 routes x 20 = 100, under the 120/min user quota.</summary>
    public const int RoundsPerRoute = 20;

    /// <summary>Requests in flight at once during the warm-up.</summary>
    public const int Concurrency = 20;

    /// <summary>The loopback base URL of this process for the bind address and port.</summary>
    public static Uri SelfUrl(string addr, int port)
    {
        var host = addr is "0.0.0.0" or "::" or "[::]" or "localhost" or "" ? "127.0.0.1" : addr;
        if (System.Net.IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            host = $"[{ip}]";
        }
        return new Uri($"http://{host}:{port}/");
    }

    /// <summary>The GET routes the warm-up sends for one member of one organization.</summary>
    public static IReadOnlyList<string> HotRoutes(string orgId, string? eventId)
    {
        var org = $"{AforoApp.ApiBase}/orgs/{orgId}";
        var ev = eventId ?? Guid.Empty.ToString();
        return [$"{org}/events", $"{org}/events/{ev}/availability", $"{org}/events/{ev}", $"{AforoApp.ApiBase}/me", $"{org}/me/bookings"];
    }

    /// <summary>Runs the warm-up and marks the app warm, whatever happens. Returns the requests sent.</summary>
    public static async Task<int> RunAsync(AforoApp app, HttpClient client, int pool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(client);
        var clock = Stopwatch.StartNew();
        var sent = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        try
        {
            var opened = await app.Store.WarmPoolAsync(pool, budget.Token).ConfigureAwait(false);
            var pooled = clock.ElapsedMilliseconds;
            sent = await SendAsync(app, client, budget.Token).ConfigureAwait(false);
            app.Log.LogInformation("warm-up done in {Ms} ms: {Pool} pooled connections ({PoolMs} ms), {Sent} requests", clock.ElapsedMilliseconds, opened, pooled, sent);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            app.Log.LogWarning(e, "warm-up incomplete after {Ms} ms; ready anyway", clock.ElapsedMilliseconds);
        }
        finally
        {
            app.MarkWarm();
        }
        return sent;
    }

    private static async Task<int> SendAsync(AforoApp app, HttpClient client, CancellationToken ct)
    {
        string? userId = null;
        string orgId;
        string? eventId = null;
        await using (var db = app.Store.NewContext())
        {
            var m = await db.Memberships.OrderBy(x => x.Seq).Select(x => new { x.OrgId, x.UserId }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            orgId = m?.OrgId ?? Guid.Empty.ToString();
            userId = m?.UserId;
            if (m is not null)
            {
                eventId = await db.Events.Where(e => e.OrgId == m.OrgId).OrderBy(e => e.Id).Select(e => e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            }
        }
        // No member yet (a fresh production database): a token for nobody still runs the pipeline,
        // the signature check and the user lookup, and answers 401.
        var token = app.Issuer.Issue(userId ?? Guid.Empty.ToString(), app.Now);
        var routes = HotRoutes(orgId, eventId);
        var work = Enumerable.Range(0, routes.Count * RoundsPerRoute).Select(i => routes[i % routes.Count]).ToList();
        var sent = 0;
        try
        {
            await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, async (path, c) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var res = await client.SendAsync(req, c).ConfigureAwait(false);
                Interlocked.Increment(ref sent);
            }).ConfigureAwait(false);
        }
        finally
        {
            if (userId is not null)
            {
                app.Limiter.Forget("user", userId); // the member's quota is untouched by the warm-up
            }
        }
        return sent;
    }
}

/// <summary>Runs <see cref="Warmup"/> once Kestrel is listening (ADR 0008).</summary>
internal sealed class WarmupService(AforoApp app, IHostApplicationLifetime life) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (life.ApplicationStarted.Register(() => started.TrySetResult()))
        using (stoppingToken.Register(() => started.TrySetCanceled(stoppingToken)))
        {
            await started.Task.ConfigureAwait(false);
        }
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = Warmup.Concurrency })
        {
            BaseAddress = Warmup.SelfUrl(app.Settings.Addr, app.Settings.Port),
            Timeout = TimeSpan.FromSeconds(10),
        };
        await Warmup.RunAsync(app, client, app.Settings.WarmupPool, stoppingToken).ConfigureAwait(false);
    }
}
