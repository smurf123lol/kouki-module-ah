using System.Net;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Ah.Tests;

public sealed class TelemetryEndpointTests : IAsyncLifetime
{
    private string _directory = null!;
    private TelemetryOptions _options = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _directory = TestPaths.CreateTempDirectory("endpoints");
        _options = TestPaths.Options(_directory);

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRateLimiter(rateLimiter => rateLimiter.AddFixedWindowLimiter("api", limiter =>
        {
            limiter.Window = TimeSpan.FromSeconds(10);
            limiter.PermitLimit = 1000;
            limiter.QueueLimit = 0;
        }));

        AhModule module = new(_options);
        module.ConfigureServices(builder.Services);
        _app = builder.Build();
        _app.UseRateLimiter();
        new AhModule(_options).MapEndpoints(_app);
        await _app.StartAsync();

        IServer server = _app.Services.GetRequiredService<IServer>();
        string address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Ingest_valid_frame_returns_201_and_persists_it()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/telemetry/frames", new
        {
            kind = "wake",
            seq = 7,
            payload = new { score = 0.91, best_score = 0.93 },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        long id = body["id"]!.GetValue<long>();
        Assert.True(id > 0);
        Assert.Equal("wake", body["kind"]!.GetValue<string>());
        Assert.Equal(1, body["resolved"]!.GetValue<int>());

        TelemetryStore store = _app.Services.GetRequiredService<TelemetryStore>();
        IReadOnlyList<TelemetryFrame> frames = await store.QueryAsync("wake", 0, 10);
        Assert.Single(frames);
        Assert.Equal(0.91, frames[0].Payload["score"]!.GetValue<double>());
        Assert.Equal(7, frames[0].Seq);

        IReadOnlyList<WakeSession> sessions = await store.ListWakeSessionsAsync();
        Assert.Single(sessions);
    }

    [Fact]
    public async Task Ingest_unknown_kind_returns_422_with_allowed_list()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/telemetry/frames", new
        {
            kind = "alien",
            payload = new { value = 1 },
        });

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement error = document.RootElement.GetProperty("error");
        Assert.Equal("unknown_kind", error.GetProperty("code").GetString());
        string[] allowed = error.GetProperty("allowed").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Contains("wake", allowed);
        Assert.Contains("audio", allowed);
        Assert.Contains("health", allowed);
    }

    [Fact]
    public async Task Ingest_without_kind_or_payload_returns_400()
    {
        HttpResponseMessage noKind = await _client.PostAsJsonAsync("/api/telemetry/frames", new { payload = new { value = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, noKind.StatusCode);

        HttpResponseMessage noPayload = await _client.PostAsJsonAsync("/api/telemetry/frames", new { kind = "wake" });
        Assert.Equal(HttpStatusCode.BadRequest, noPayload.StatusCode);

        HttpResponseMessage broken = await _client.PostAsync(
            "/api/telemetry/frames",
            new StringContent("{not-json", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
    }

    [Fact]
    public async Task Ingest_rejects_bad_timestamp()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/telemetry/frames", new
        {
            kind = "audio",
            at = "не-дата",
            payload = new { ms = 10 },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
