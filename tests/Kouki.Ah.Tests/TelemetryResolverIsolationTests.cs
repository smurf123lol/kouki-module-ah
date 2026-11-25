using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Kouki.Kagedama.Contracts.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// Изоляция резолверов при приёме кадра (дефект D3 ревью П3): исключение резолвера
/// не превращает уже сохранённый кадр в 500.
/// </summary>
public sealed class TelemetryResolverIsolationTests : IAsyncLifetime
{
    private string _directory = null!;
    private TelemetryOptions _options = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _directory = TestPaths.CreateTempDirectory("resolver-isolation");
        _options = TestPaths.Options(_directory);

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRateLimiter(rateLimiter => rateLimiter.AddFixedWindowLimiter("api", limiter =>
        {
            limiter.Window = TimeSpan.FromSeconds(10);
            limiter.PermitLimit = 1000;
            limiter.QueueLimit = 0;
        }));

        new AhModule(_options).ConfigureServices(builder.Services);
        // Падающий резолвер рядом со встроенным: приём должен остаться успешным.
        builder.Services.AddSingleton<IFrameResolver>(new ThrowingResolver());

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
    public async Task Ingest_survives_failing_resolver_and_returns_201()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/telemetry/frames", new
        {
            kind = "wake",
            payload = new { best_score = 0.8 },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(1, body["resolved"]!.GetValue<int>());

        TelemetryStore store = _app.Services.GetRequiredService<TelemetryStore>();
        Assert.Equal(1, await store.CountFramesAsync());
        IReadOnlyList<TelemetryFrame> frames = await store.QueryAsync("wake", 0, 10);
        Assert.Single(frames);
    }

    private sealed class ThrowingResolver : IFrameResolver
    {
        public string Name => "throwing";

        public ValueTask<int> ResolveAsync(IReadOnlyList<TelemetryFrame> frames, CancellationToken cancellationToken)
            => throw new InvalidOperationException("резолвер сломан намеренно");
    }
}
