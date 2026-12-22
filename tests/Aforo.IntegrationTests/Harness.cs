using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace Aforo.IntegrationTests;

/// <summary>Seed identifiers (contract/seed/seed-v1.json fixtures).</summary>
internal static class Seed
{
    public const string Northwind = "a35371ea-7ea7-5fdc-8683-300fcba5912f";
    public const string Ateneo = "f1b7778d-b94c-573d-8750-605d007ae647";
    public const string NwHall = "5c5980fc-f034-5033-8192-55b686085fc5";
    public const string Open = "9cf1602c-0b2c-5d8e-850c-e56e465f0a54";
    public const string OpenWaitlist = "81f30e58-7d5e-5531-a45d-a22a89c7f404";
    public const string Full = "9cb307b4-46ce-5774-99f6-76b50b4d199d";
    public const string Waitlist = "088ea97d-5e69-5d85-84ee-8638fce45e52";
    public const string Draft = "6ab45d5f-31fd-505b-9344-c16bcb85b49b";
    public const string Finished = "fee44893-67be-570b-8bf2-8bfa6ae801a2";
    public const string AteneoOpen = "13ef995a-3d5f-5aa3-82e5-4455230e9bca";
    public const string NwWebhook = "02cf46f5-8079-5904-aa93-ed83a3ead708";
    public const string EveTwoSeatsOnWaitlistEvent = "a2367b3a-5910-5846-a94a-f418aa1ed578";
    public const string Password = "Aforo-Demo-2027!";
    public const string Ava = "ava@aforo.example"; // northwind owner
    public const string Noah = "noah@aforo.example"; // northwind staff
    public const string Emma = "emma@aforo.example"; // northwind member
    public const string Lucia = "lucia@aforo.example"; // not in northwind
    public const string EmmaId = "007cb68e-f694-53c2-be80-0f28877de9d1";
    public const string Org = "/api/v1/orgs/" + Northwind;
}

/// <summary>
/// The app in test mode, served in memory, on a private SQLite file; with AFORO_IT_SQLSERVER=1 on
/// SQL Server 2022 in a Testcontainers.MsSql container instead (docker phase D1, `make test-sqlserver`).
/// </summary>
public sealed class AforoFactory : WebApplicationFactory<Program>
{
    public static readonly string DbPath = SqlServerContainer.ConnectionString
        ?? Path.Combine(Path.GetTempPath(), $"aforo-it-{Guid.NewGuid():N}.db");

    public AforoFactory()
    {
        Environment.SetEnvironmentVariable("AFORO_TEST_MODE", "true");
        Environment.SetEnvironmentVariable("AFORO_ADDR", "127.0.0.1");
        Environment.SetEnvironmentVariable("AFORO_DB_URL", DbPath);
        Environment.SetEnvironmentVariable("AFORO_CLOCK_FIXED", "2027-03-01T12:00:00Z");
        Environment.SetEnvironmentVariable("AFORO_WARMUP", "false"); // no Kestrel socket in memory; Warmup has its own tests
    }
}

/// <summary>One SQL Server 2022 container for the whole run, removed when the process exits.</summary>
internal static class SqlServerContainer
{
    // The official 2022-CU28-GDR1 image (pinned by digest in docker/mssql/Dockerfile) with its Ubuntu
    // packages upgraded; `make test-sqlserver` builds it first (ADR 0009).
    public const string Image = "aforo-l02-mssql:2022-cu28-gdr1-patched";

    public static readonly string? ConnectionString = Start();

    private static string? Start()
    {
        if ((Environment.GetEnvironmentVariable("AFORO_IT_SQLSERVER") ?? "") is not ("1" or "true"))
        {
            return null;
        }
        // 2 GiB, as in compose: every container on the shared laptop has a memory limit (BRIEF, RAM).
        var container = new MsSqlBuilder(Image).WithCreateParameterModifier(p => p.HostConfig!.Memory = 2L * 1024 * 1024 * 1024).Build();
        container.StartAsync().GetAwaiter().GetResult();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => container.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return new SqlConnectionStringBuilder(container.GetConnectionString()) { InitialCatalog = "aforo_it" }.ConnectionString;
    }
}

[CollectionDefinition(Name)]
public sealed class AppGroup : ICollectionFixture<AforoFactory>
{
    public const string Name = "app";
}

internal sealed record Resp(int Status, string Text, HttpResponseMessage Message)
{
    public JsonNode Json => JsonNode.Parse(Text)!;

    public string? Header(string name) =>
        Message.Headers.TryGetValues(name, out var v) ? string.Join(", ", v)
        : Message.Content.Headers.TryGetValues(name, out var c) ? string.Join(", ", c) : null;
}

/// <summary>A small client over the in-memory server.</summary>
internal sealed class Api(HttpClient http)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<Resp> Send(string method, string path, string? token = null, object? json = null,
        IDictionary<string, string>? headers = null, string? raw = null)
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (raw is not null)
        {
            req.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        }
        else if (json is not null)
        {
            req.Content = new StringContent(json is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        }
        foreach (var (k, v) in headers ?? new Dictionary<string, string>())
        {
            req.Headers.TryAddWithoutValidation(k, v);
        }
        var res = await http.SendAsync(req, Ct);
        return new Resp((int)res.StatusCode, await res.Content.ReadAsStringAsync(Ct), res);
    }

    public Task<Resp> Get(string path, string? token = null, IDictionary<string, string>? headers = null) => Send("GET", path, token, headers: headers);

    public Task<Resp> Post(string path, string? token = null, object? json = null, IDictionary<string, string>? headers = null) =>
        Send("POST", path, token, json, headers);

    public async Task Reset() => Assert.Equal(204, (await Post("/__test__/reset")).Status);

    public async Task<string> Login(string email)
    {
        var r = await Post("/api/v1/auth/login", json: new { email, password = Seed.Password });
        Assert.Equal(200, r.Status);
        return r.Json["accessToken"]!.GetValue<string>();
    }

    public static Dictionary<string, string> Key(string? key = null) => new() { ["Idempotency-Key"] = key ?? Guid.NewGuid().ToString() };

    public static Dictionary<string, string> IfMatch(string etag) => new() { ["If-Match"] = etag };
}

/// <summary>A one-shot HTTP receiver on loopback that answers every request with a fixed status.</summary>
internal sealed class Receiver : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    public List<string> Requests { get; } = [];

    public Receiver(int status)
    {
        listener.Start();
        loop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[65536];
                    var n = await stream.ReadAsync(buffer, stop.Token);
                    lock (Requests)
                    {
                        Requests.Add(Encoding.UTF8.GetString(buffer, 0, n));
                    }
                    var reply = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(reply, stop.Token);
                }
            }
        });
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/hook";

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
        }
        stop.Dispose();
    }
}
