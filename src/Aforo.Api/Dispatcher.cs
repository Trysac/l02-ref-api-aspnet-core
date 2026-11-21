using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>
/// Outbox dispatcher (spec §3.6) as a BackgroundService: polls every 250 ms, leases the head of
/// each (subscription, resource) queue, runs at most four attempts at a time (fair across
/// organizations) and retries after 1, 2, 4, 8, 16 and 32 minutes of real time.
/// </summary>
public sealed class Dispatcher : BackgroundService
{
    private static readonly int[] RetryMinutes = [1, 2, 4, 8, 16, 32];
    public const int MaxAttempts = 7;
    private const int Slots = 4;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly AforoApp app;
    private readonly SemaphoreSlim slots = new(Slots, Slots);
    private readonly SemaphoreSlim wake = new(0, 1);
    private volatile bool alive;

    public Dispatcher(AforoApp app)
    {
        this.app = app;
        app.Wake = Wake;
        app.DispatcherAlive = () => alive;
    }

    /// <summary>
    /// One client per attempt: no pooled connection outlives an attempt (a shared pool reused
    /// close-delimited HTTP/1.0 connections under concurrency and lost deliveries), and the
    /// connect guard below resolves and checks the address every time (DNS rebinding).
    /// </summary>
    private HttpClient NewClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            ConnectCallback = async (ctx, ct) =>
            {
                var addresses = IPAddress.TryParse(ctx.DnsEndPoint.Host, out var literal)
                    ? [literal] : await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
                // Checked before connecting, outside test mode.
                var target = addresses.FirstOrDefault(a => app.Settings.TestMode || Crypto.GlobalIp(a))
                    ?? throw new HttpRequestException("webhook target resolved to a non-global address");
                var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(target, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10), DefaultRequestVersion = HttpVersion.Version11 };
    }

    public void Wake()
    {
        if (wake.CurrentCount == 0)
        {
            try
            {
                wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        alive = true;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await wake.WaitAsync(Poll, stoppingToken).ConfigureAwait(false);
                    await Dispatch(stoppingToken, wait: false).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
#pragma warning disable CA1031 // the worker must survive any single failure
                catch (Exception e)
#pragma warning restore CA1031
                {
                    app.Log.LogError(e, "outbox dispatch failed");
                }
            }
        }
        finally
        {
            alive = false;
        }
    }

    private sealed record Job(WebhookDelivery Delivery, string Url, string? Secret);

    /// <summary>Attempts that are running; shutdown waits for them (review C1).</summary>
    private readonly ConcurrentDictionary<Task, byte> running = new();

    /// <summary>Starts every due attempt that fits in the free slots; wait = true waits for them (tests).</summary>
    public async Task<int> Dispatch(CancellationToken ct, bool wait = true)
    {
        var free = slots.CurrentCount;
        if (free == 0)
        {
            return 0;
        }
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        List<WebhookDelivery> due;
        await using (var db = app.Store.NewContext())
        {
            // Only the queue columns: bodies are read after the lease (review C3).
            var pending = await db.WebhookDeliveries.Where(d => d.Status == "pending").OrderBy(d => d.Seq)
                .Select(d => new WebhookDelivery
                {
                    Id = d.Id,
                    Seq = d.Seq,
                    WebhookId = d.WebhookId,
                    OrgId = d.OrgId,
                    ResourceId = d.ResourceId,
                    DueUnixMs = d.DueUnixMs,
                    LeaseUntilUnixMs = d.LeaseUntilUnixMs,
                    EventType = d.EventType,
                    PayloadId = d.PayloadId,
                    TraceId = d.TraceId,
                    Status = d.Status,
                    Body = Array.Empty<byte>(),
                })
                .ToListAsync(ct).ConfigureAwait(false);
            // Heads of each (subscription, resource) queue keep commit order (issue #14).
            due = [.. pending.GroupBy(d => (d.WebhookId, d.ResourceId)).Select(g => g.First())
                .Where(d => d.DueUnixMs <= nowMs && d.LeaseUntilUnixMs < nowMs).OrderBy(d => d.Seq)];
        }
        var started = new List<Task>();
        foreach (var d in Fair(due, free))
        {
            Job? job;
            try
            {
                job = await LeaseAsync(d, ct).ConfigureAwait(false);
            }
            catch (DbException e)
            {
                app.Log.LogWarning(e, "webhook lease failed for {Delivery}", d.Id);
                continue;
            }
            if (job is null)
            {
                continue;
            }
            await slots.WaitAsync(ct).ConfigureAwait(false);
            var task = Task.Run(() => RunAttempt(job), CancellationToken.None);
            running[task] = 0;
            _ = task.ContinueWith(t => running.TryRemove(t, out _), TaskScheduler.Default);
            started.Add(task);
        }
        if (wait)
        {
            await Task.WhenAll(started).ConfigureAwait(false);
        }
        return started.Count;
    }

    /// <summary>
    /// One attempt. It is not cancelled by shutdown (the HTTP timeout bounds it and StopAsync
    /// waits), and nothing escapes: a send failure is status 0, a failure to record clears the
    /// lease so the delivery is retried instead of being re-sent with no attempt counted (C1, C2).
    /// </summary>
    private async Task RunAttempt(Job job)
    {
        try
        {
            int status;
            try
            {
                status = job.Secret is null ? 0 : await SendAsync(job, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // any failure of one attempt is a failed attempt
            catch (Exception e)
#pragma warning restore CA1031
            {
                app.Log.LogWarning(e, "webhook attempt {Delivery} failed unexpectedly", job.Delivery.Id);
                status = 0;
            }
            try
            {
                await RecordAsync(job.Delivery.Id, status, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception e)
#pragma warning restore CA1031
            {
                app.Log.LogError(e, "webhook attempt {Delivery} could not be recorded", job.Delivery.Id);
            }
        }
        finally
        {
            slots.Release();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(running.Keys).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Round-robin across organizations, so one tenant's dead endpoints cannot take every slot.</summary>
    public static List<WebhookDelivery> Fair(IReadOnlyList<WebhookDelivery> due, int n)
    {
        ArgumentNullException.ThrowIfNull(due);
        var queues = due.GroupBy(d => d.OrgId).Select(g => new Queue<WebhookDelivery>(g)).ToList();
        var result = new List<WebhookDelivery>();
        while (result.Count < n && queues.Any(q => q.Count > 0))
        {
            foreach (var q in queues.Where(q => q.Count > 0))
            {
                if (result.Count < n)
                {
                    result.Add(q.Dequeue());
                }
            }
        }
        return result;
    }

    private async Task<Job?> LeaseAsync(WebhookDelivery d, CancellationToken ct) => await app.Store.WriteAsync(async db =>
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rows = await db.WebhookDeliveries.Where(x => x.Id == d.Id && x.Status == "pending" && x.LeaseUntilUnixMs < nowMs)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntilUnixMs, nowMs + (long)Lease.TotalMilliseconds), ct).ConfigureAwait(false);
        if (rows == 0)
        {
            return null;
        }
        var w = await db.WebhookSubscriptions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == d.WebhookId, ct).ConfigureAwait(false);
        if (w is null || !w.Active)
        {
            // A missing or inactive subscription: the delivery fails now instead of being re-leased forever (C11).
            await db.WebhookDeliveries.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "failed").SetProperty(x => x.LeaseUntilUnixMs, 0L).SetProperty(x => x.NextAttemptAt, (DateTime?)null), ct).ConfigureAwait(false);
            return null;
        }
        var full = await db.WebhookDeliveries.AsNoTracking().FirstAsync(x => x.Id == d.Id, ct).ConfigureAwait(false);
        var secret = app.Box.Open(w.SealedSecret); // null: a failed attempt that backs off, never a stuck queue
        if (secret is null)
        {
            app.Log.LogError("webhook {Webhook} secret cannot be opened (AFORO_WEBHOOK_SECRET_KEY changed?)", w.Id);
        }
        return new Job(full, w.Url, secret);
    }, ct).ConfigureAwait(false);

    private async Task<int> SendAsync(Job job, CancellationToken ct)
    {
        if (!await ExtraEndpoints.UrlAllowed(app, job.Url, ct).ConfigureAwait(false))
        {
            return 0;
        }
        using var req = new HttpRequestMessage(HttpMethod.Post, job.Url) { Content = new ByteArrayContent(job.Delivery.Body) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.ConnectionClose = true;
        req.Headers.Add("Aforo-Event-Type", job.Delivery.EventType);
        req.Headers.Add("Aforo-Delivery-Id", job.Delivery.Id);
        req.Headers.Add("Aforo-Signature", Crypto.WebhookSignature(job.Secret!, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), job.Delivery.Body));
        req.Headers.Add("traceparent", $"00-{job.Delivery.TraceId}-{Crypto.RandomHex(8)}-01");
        try
        {
            using var client = NewClient();
            using var res = await client.SendAsync(req, ct).ConfigureAwait(false);
            return (int)res.StatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            // Scheme, host and path only: a query string may carry the receiver's token (S13).
            app.Log.LogWarning("webhook attempt {Delivery} to {Url} failed: {Error}", job.Delivery.Id,
                Uri.TryCreate(job.Url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) : "(invalid url)", e.GetBaseException().Message);
            return 0;
        }
    }

    /// <summary>2xx succeeded; otherwise back-off, failed after 7. lastAttemptAt/nextAttemptAt follow the business clock (#17).</summary>
    private Task<int> RecordAsync(string id, int status, CancellationToken ct) => app.Store.WriteAsync(async db =>
    {
        var d = await db.WebhookDeliveries.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (d is null)
        {
            return 0; // dropped meanwhile (webhook deleted or state reset)
        }
        d.Attempts++;
        d.ResponseStatus = status == 0 ? null : status;
        d.LastAttemptAt = app.Now;
        d.LeaseUntilUnixMs = 0;
        string outcome;
        if (status is >= 200 and < 300)
        {
            (d.Status, d.NextAttemptAt, outcome) = ("succeeded", null, "succeeded");
        }
        else if (d.Attempts >= MaxAttempts)
        {
            (d.Status, d.NextAttemptAt, outcome) = ("failed", null, "failed");
        }
        else
        {
            var delay = TimeSpan.FromMinutes(RetryMinutes[d.Attempts - 1]);
            (d.Status, d.NextAttemptAt, d.DueUnixMs, outcome) = ("pending", app.Now + delay, DateTimeOffset.UtcNow.Add(delay).ToUnixTimeMilliseconds(), "pending");
        }
        if (d.RedeliverRequested)
        {
            (d.RedeliverRequested, d.Status, d.NextAttemptAt, d.DueUnixMs) = (false, "pending", app.Now, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        app.Metrics.Attempt(outcome);
        return 1;
    }, ct);

    public override void Dispose()
    {
        slots.Dispose();
        wake.Dispose();
        base.Dispose();
    }
}
