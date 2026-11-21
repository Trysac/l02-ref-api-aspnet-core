using System.Text.Json;
using Aforo.Api;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

if (args.Length > 0 && args[0] == "keygen") // aforo keygen > jwt.pem
{
    Console.Out.Write(TokenIssuer.NewKeyPem());
    return 0;
}

var settings = Settings.FromEnv();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseUrls($"http://{(settings.Addr == "localhost" ? "127.0.0.1" : settings.Addr)}:{settings.Port}");
builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
builder.Logging.ClearProviders().AddSimpleConsole(o => o.SingleLine = true);
builder.Host.ConfigureHostOptions(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));

var store = new Store(settings.DbPath);
await store.InitializeAsync(fresh: settings.TestMode).ConfigureAwait(false); // test mode starts from a fresh seed
var seed = Contract.LoadSeed();
var metrics = new AforoMetrics(() =>
{
    using var db = store.NewContext();
    return db.WebhookDeliveries.LongCount(d => d.Status == "pending");
});

builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter(AforoMetrics.MeterName).AddPrometheusExporter())
    .WithTracing(t =>
    {
        if (!string.IsNullOrEmpty(settings.OtlpEndpoint)) // only when configured (L01 review F1)
        {
            t.AddAspNetCoreInstrumentation().AddOtlpExporter();
        }
    });

var logger = LoggerFactory.Create(l => l.AddSimpleConsole(o => o.SingleLine = true)).CreateLogger("aforo");
var app = new AforoApp
{
    Settings = settings, Store = store, Clock = settings.Clock(), Issuer = new TokenIssuer(settings.JwtKeyFile),
    Signer = new Signer(settings.SigningKey()), Box = new SecretBox(settings.WebhookKey),
    Catalog = new ProblemCatalog(Contract.Problems), Seed = seed,
    SeedHash = PasswordHasher.Hash(seed.Defaults.Password), // once: test users share it
    Limiter = new RateLimiter(), Metrics = metrics, Log = logger,
    OpenApiJson = JsonSerializer.SerializeToUtf8Bytes(Contract.OpenApi),
};
if (settings.TestMode)
{
    await app.ResetAsync(CancellationToken.None).ConfigureAwait(false);
}
var dispatcher = new Dispatcher(app);
builder.Services.AddSingleton(dispatcher);
builder.Services.AddHostedService(sp => sp.GetRequiredService<Dispatcher>());
builder.Services.AddHostedService(_ => new Janitor(store, app.Clock, logger));

var web = builder.Build();
web.Lifetime.ApplicationStopping.Register(app.Drain);
web.Use(async (http, next) =>
{
    // Every response carries both (spec §3.7).
    http.Response.Headers.XContentTypeOptions = "nosniff";
    http.Response.Headers["X-Request-Id"] = HttpPipeline.RequestId(http.Request.Headers["X-Request-Id"].ToString());
    if (http.Request.Path == "/metrics" && !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
    {
        await HttpPipeline.MethodNotAllowed(app, http, "GET").ConfigureAwait(false); // the exporter answers any method
        return;
    }
    await next(http).ConfigureAwait(false);
});
web.UseRouting();
web.MapPrometheusScrapingEndpoint("/metrics");
HttpPipeline.MapContract(web, app, Routes.All);
web.MapFallback((HttpContext http) => HttpPipeline.NotFound(app, http));
logger.LogInformation("aforo listening on {Addr}:{Port} testMode={TestMode} db={Db}", settings.Addr, settings.Port, settings.TestMode, settings.DbPath);
await web.RunAsync().ConfigureAwait(false);
await store.DisposeAsync().ConfigureAwait(false);
metrics.Dispose();
return 0;

/// <summary>The route table: one row per contract operation (contract/openapi.yaml).</summary>
internal static class Routes
{
    private const string Org = "/api/v1/orgs/{orgId}";

    private static ContractRoute A(string m, string p, Func<AforoApp, Req, Task<Reply>> h) => new(m, p, h);

    private static ContractRoute P(string m, string p, Func<AforoApp, Req, Task<Reply>> h, string? ip = null) => new(m, p, h, Auth: false, IpLimit: ip);

    private static ContractRoute T(string m, string p, Func<AforoApp, Req, Task<Reply>> h) => new(m, p, h, Auth: false, TestOnly: true);

    public static readonly IReadOnlyList<ContractRoute> All =
    [
        P("POST", "/api/v1/auth/register", AuthEndpoints.Register, "register"),
        P("POST", "/api/v1/auth/login", AuthEndpoints.Login, "login"),
        P("POST", "/api/v1/auth/refresh", AuthEndpoints.Refresh, "refresh"),
        A("POST", "/api/v1/auth/logout", AuthEndpoints.Logout),
        A("GET", "/api/v1/me", AuthEndpoints.Me),
        A("GET", "/api/v1/orgs", TenancyEndpoints.ListOrgs),
        A("POST", "/api/v1/orgs", TenancyEndpoints.CreateOrg),
        A("GET", Org, TenancyEndpoints.GetOrg),
        A("GET", Org + "/members", TenancyEndpoints.ListMembers),
        A("POST", Org + "/members", TenancyEndpoints.AddMember),
        A("GET", Org + "/members/{userId}", TenancyEndpoints.GetMember),
        A("PATCH", Org + "/members/{userId}", TenancyEndpoints.UpdateMember),
        A("DELETE", Org + "/members/{userId}", TenancyEndpoints.RemoveMember),
        A("GET", Org + "/venues", TenancyEndpoints.ListVenues),
        A("POST", Org + "/venues", TenancyEndpoints.CreateVenue),
        A("GET", Org + "/venues/{venueId}", TenancyEndpoints.GetVenue),
        A("PATCH", Org + "/venues/{venueId}", TenancyEndpoints.UpdateVenue),
        A("GET", Org + "/events", EventEndpoints.List),
        A("POST", Org + "/events", EventEndpoints.Create),
        A("GET", Org + "/events/{eventId}", EventEndpoints.Get),
        A("PATCH", Org + "/events/{eventId}", EventEndpoints.Update),
        A("POST", Org + "/events/{eventId}/publish", EventEndpoints.Publish),
        A("POST", Org + "/events/{eventId}/cancel", EventEndpoints.Cancel),
        A("GET", Org + "/events/{eventId}/availability", EventEndpoints.Availability),
        A("GET", Org + "/events/{eventId}/bookings", BookingEndpoints.ListForEvent),
        A("POST", Org + "/events/{eventId}/bookings", BookingEndpoints.Create),
        A("GET", Org + "/events/{eventId}/bookings.csv", BookingEndpoints.ExportCsv),
        A("GET", Org + "/bookings/{bookingId}", BookingEndpoints.Get),
        A("POST", Org + "/bookings/{bookingId}/cancel", BookingEndpoints.Cancel),
        A("POST", Org + "/bookings/{bookingId}/check-in", BookingEndpoints.CheckIn),
        A("GET", Org + "/me/bookings", BookingEndpoints.ListMine),
        A("POST", Org + "/calendar-tokens", ExtraEndpoints.CreateCalendarToken),
        A("DELETE", Org + "/calendar-tokens/{tokenId}", ExtraEndpoints.RevokeCalendarToken),
        P("GET", Org + "/calendar.ics", ExtraEndpoints.CalendarFeed),
        A("GET", Org + "/webhooks", ExtraEndpoints.ListWebhooks),
        A("POST", Org + "/webhooks", ExtraEndpoints.CreateWebhook),
        A("GET", Org + "/webhooks/{webhookId}", ExtraEndpoints.GetWebhook),
        A("DELETE", Org + "/webhooks/{webhookId}", ExtraEndpoints.DeleteWebhook),
        A("GET", Org + "/webhooks/{webhookId}/deliveries", ExtraEndpoints.ListDeliveries),
        A("POST", Org + "/webhooks/{webhookId}/deliveries/{deliveryId}/redeliver", ExtraEndpoints.Redeliver),
        A("GET", Org + "/audit", ExtraEndpoints.ListAudit),
        T("POST", "/__test__/reset", AuthEndpoints.TestReset),
        T("GET", "/__test__/fingerprint", AuthEndpoints.TestFingerprint),
        T("POST", "/__test__/users", AuthEndpoints.TestUsers),
        P("GET", "/healthz", ExtraEndpoints.Healthz),
        P("GET", "/readyz", ExtraEndpoints.Readyz),
        P("GET", "/openapi.json", ExtraEndpoints.OpenApi),
        P("GET", "/.well-known/jwks.json", ExtraEndpoints.Jwks),
    ];
}

/// <summary>Purges expired idempotency records and refresh tokens every hour.</summary>
internal sealed class Janitor(Store store, IClock clock, ILogger log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await store.WriteAsync(async db =>
                {
                    var now = clock.Now;
                    await db.IdempotencyRecords.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(stoppingToken).ConfigureAwait(false);
                    return await db.RefreshTokens.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(stoppingToken).ConfigureAwait(false);
                }, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "purge failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
