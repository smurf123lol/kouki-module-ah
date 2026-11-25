using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Kouki.Kagedama.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// HTTP-эндпоинты wake-телеметрии в модуле (T145 П2): приём батчей со станции
/// (<c>POST /api/v1/telemetry/wake-samples/batch</c>), очередь аудита, стриминг аудио,
/// классификация/отмена/статистика и страница <c>/telemetry/review</c> с ассетами.
/// Маршруты и коды — 1:1 с ядром (спека §2.1).
/// </summary>
public sealed class WakeTelemetryWebEndpointTests : IAsyncLifetime
{
    private string _directory = null!;
    private TelemetryOptions _options = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _directory = TestPaths.CreateTempDirectory("wake-endpoints");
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
    public async Task Batch_upload_accepts_samples_and_wraps_pcm_into_wav()
    {
        byte[] pcm = Enumerable.Range(0, 320).Select(index => (byte)(index % 251)).ToArray();

        HttpResponseMessage response = await _client.PostAsync(
            "/api/v1/telemetry/wake-samples/batch",
            BatchContent("batch-1", "L1_TRIGGER", ("sample-1", pcm)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("batch-1", body["batch_id"]!.GetValue<string>());
        Assert.Equal("sample-1", body["accepted_ids"]![0]!.GetValue<string>());
        Assert.Empty(body["rejected_ids"]!.AsArray());
        Assert.True(body["server_time_unix_ms"]!.GetValue<long>() > 0);

        WakeTelemetryStore store = _app.Services.GetRequiredService<WakeTelemetryStore>();
        WakeSampleRecord? sample = await store.GetSampleAsync("sample-1");
        Assert.NotNull(sample);
        Assert.Equal(WakeTelemetryStatus.Incoming, sample!.Status);
        Assert.Equal("L1_TRIGGER", sample.TriggerType);
        Assert.Equal(pcm.Length, sample.PcmByteLength);
        Assert.True(Path.IsPathRooted(sample.AudioPath));
        byte[] saved = await File.ReadAllBytesAsync(sample.AudioPath);
        Assert.Equal(pcm.Length + WavHelper.WavHeaderBytes, saved.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(saved, 0, 4));

        WakeTelemetryStats stats = await store.GetStatsAsync();
        Assert.Equal(1, stats.TotalSamples);
        Assert.Equal(1, stats.IncomingCount);

        // Сэмпл без L2-триггера отправлен в VAD-канал модуля.
        Channel<string> vad = _app.Services.GetRequiredService<Channel<string>>();
        Assert.True(vad.Reader.TryRead(out string? queuedId));
        Assert.Equal("sample-1", queuedId);
    }

    [Fact]
    public async Task Batch_upload_with_l2_trigger_stores_sample_in_review_queue()
    {
        byte[] pcm = new byte[64];

        HttpResponseMessage response = await _client.PostAsync(
            "/api/v1/telemetry/wake-samples/batch",
            BatchContent("batch-l2", "L2_TRIGGER", ("sample-l2", pcm)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        WakeTelemetryStore store = _app.Services.GetRequiredService<WakeTelemetryStore>();
        WakeSampleRecord? sample = await store.GetSampleAsync("sample-l2");
        Assert.NotNull(sample);
        Assert.Equal(WakeTelemetryStatus.ReviewQueue, sample!.Status);
        Assert.Contains("review_queue", sample.AudioPath);

        HttpResponseMessage queue = await _client.GetAsync("/api/v1/telemetry/review-queue?limit=10");
        Assert.Equal(HttpStatusCode.OK, queue.StatusCode);
        JsonNode queueBody = JsonNode.Parse(await queue.Content.ReadAsStringAsync())!;
        Assert.Equal("sample-l2", queueBody[0]!["sampleId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Batch_upload_rejects_malformed_requests_with_400_and_core_messages()
    {
        HttpResponseMessage notMultipart = await _client.PostAsJsonAsync(
            "/api/v1/telemetry/wake-samples/batch",
            new { batch_id = "x" });
        await AssertBadRequestAsync(notMultipart, "Ожидается multipart/form-data");

        MultipartFormDataContent noManifest = new();
        noManifest.Add(new ByteArrayContent(new byte[] { 1 }), "audio");
        HttpResponseMessage missing = await _client.PostAsync("/api/v1/telemetry/wake-samples/batch", noManifest);
        await AssertBadRequestAsync(missing, "Отсутствует часть 'manifest'");

        MultipartFormDataContent brokenManifest = new();
        brokenManifest.Add(new StringContent("{not-json"), "manifest");
        HttpResponseMessage broken = await _client.PostAsync("/api/v1/telemetry/wake-samples/batch", brokenManifest);
        await AssertBadRequestAsync(broken, "Невалидный JSON манифеста");

        MultipartFormDataContent noBatchId = new();
        noBatchId.Add(new StringContent("""{"station_id":"st-1","samples":[]}"""), "manifest");
        HttpResponseMessage emptyBatch = await _client.PostAsync("/api/v1/telemetry/wake-samples/batch", noBatchId);
        await AssertBadRequestAsync(emptyBatch, "Манифест пуст или отсутствует batch_id");
    }

    [Fact]
    public async Task Audio_endpoint_streams_wav_and_returns_404_for_unknown_sample()
    {
        await _client.PostAsync(
            "/api/v1/telemetry/wake-samples/batch",
            BatchContent("batch-audio", "L2_TRIGGER", ("sample-audio", new byte[96])));

        HttpResponseMessage found = await _client.GetAsync("/api/v1/telemetry/audio/sample-audio");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal("audio/wav", found.Content.Headers.ContentType!.MediaType);
        byte[] audio = await found.Content.ReadAsByteArrayAsync();
        Assert.Equal(96 + WavHelper.WavHeaderBytes, audio.Length);

        HttpResponseMessage missing = await _client.GetAsync("/api/v1/telemetry/audio/nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        JsonNode body = JsonNode.Parse(await missing.Content.ReadAsStringAsync())!;
        Assert.Equal("Сэмпл не найден", body["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Classify_moves_audio_and_updates_stats_then_undo_returns_to_review_queue()
    {
        await _client.PostAsync(
            "/api/v1/telemetry/wake-samples/batch",
            BatchContent("batch-classify", "L2_TRIGGER", ("sample-classify", new byte[128])));

        HttpResponseMessage classified = await _client.PostAsJsonAsync(
            "/api/v1/telemetry/classify/sample-classify",
            new { label = "tp" });
        Assert.Equal(HttpStatusCode.OK, classified.StatusCode);
        JsonNode classifiedBody = JsonNode.Parse(await classified.Content.ReadAsStringAsync())!;
        Assert.Equal("ok", classifiedBody["status"]!.GetValue<string>());
        Assert.Equal("TP", classifiedBody["label"]!.GetValue<string>());
        Assert.Equal(WakeTelemetryStatus.Labeled, classifiedBody["new_status"]!.GetValue<string>());

        WakeTelemetryStore store = _app.Services.GetRequiredService<WakeTelemetryStore>();
        WakeSampleRecord? labeled = await store.GetSampleAsync("sample-classify");
        Assert.NotNull(labeled);
        Assert.Equal(WakeTelemetryStatus.Labeled, labeled!.Status);
        Assert.Equal("TP", labeled.ManualLabel);
        Assert.Equal("auditor", labeled.LabeledBy);
        Assert.Contains(Path.Combine("labeled", "tp"), labeled.AudioPath);
        Assert.True(File.Exists(labeled.AudioPath));

        WakeTelemetryStats afterClassify = await store.GetStatsAsync();
        Assert.Equal(1, afterClassify.LabeledCount);
        Assert.Equal(0, afterClassify.ReviewQueueCount);

        HttpResponseMessage undone = await _client.PostAsync("/api/v1/telemetry/undo/sample-classify", null);
        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);

        WakeSampleRecord? restored = await store.GetSampleAsync("sample-classify");
        Assert.NotNull(restored);
        Assert.Equal(WakeTelemetryStatus.ReviewQueue, restored!.Status);
        Assert.Null(restored.ManualLabel);
        Assert.Contains("review_queue", restored.AudioPath);
        Assert.True(File.Exists(restored.AudioPath));
    }

    [Fact]
    public async Task Classify_rejects_unknown_label_and_unknown_sample()
    {
        await _client.PostAsync(
            "/api/v1/telemetry/wake-samples/batch",
            BatchContent("batch-errors", "L2_TRIGGER", ("sample-errors", new byte[64])));

        HttpResponseMessage badLabel = await _client.PostAsJsonAsync(
            "/api/v1/telemetry/classify/sample-errors",
            new { label = "ALIEN" });
        await AssertBadRequestAsync(badLabel, "Неизвестная метка: ALIEN");

        HttpResponseMessage noLabel = await _client.PostAsJsonAsync(
            "/api/v1/telemetry/classify/sample-errors",
            new { });
        await AssertBadRequestAsync(noLabel, "Поле 'label' обязательно (TP, CONFUSER, SPEECH_NEG, NOISE, DISCARD)");

        HttpResponseMessage missing = await _client.PostAsJsonAsync(
            "/api/v1/telemetry/classify/nope",
            new { label = "TP" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        HttpResponseMessage undoMissing = await _client.PostAsync("/api/v1/telemetry/undo/nope", null);
        Assert.Equal(HttpStatusCode.NotFound, undoMissing.StatusCode);
    }

    [Fact]
    public async Task Stats_endpoint_returns_counts_by_status()
    {
        await _client.PostAsync(
            "/api/v1/telemetry/wake-samples/batch",
            BatchContent("batch-stats", "L2_TRIGGER", ("sample-stats", new byte[32])));

        HttpResponseMessage response = await _client.GetAsync("/api/v1/telemetry/stats");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(1, body["totalSamples"]!.GetValue<int>());
        Assert.Equal(1, body["reviewQueueCount"]!.GetValue<int>());
        Assert.Equal(0, body["incomingCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task Review_page_and_assets_are_served_by_the_module()
    {
        HttpResponseMessage page = await _client.GetAsync("/telemetry/review");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        string html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Kouki Wake Telemetry Audit", html);
        Assert.Contains("/telemetry/review.css", html);
        Assert.Contains("/telemetry/review.js", html);

        HttpResponseMessage css = await _client.GetAsync("/telemetry/review.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
        Assert.False(string.IsNullOrWhiteSpace(await css.Content.ReadAsStringAsync()));

        HttpResponseMessage js = await _client.GetAsync("/telemetry/review.js");
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);
        Assert.Equal("application/javascript", js.Content.Headers.ContentType!.MediaType);
        string script = await js.Content.ReadAsStringAsync();
        Assert.Contains("/api/v1/telemetry/review-queue", script);
        Assert.Contains("/api/v1/telemetry/stats", script);
    }

    [Fact]
    public async Task Labeled_endpoint_requires_known_category_and_non_negative_offset()
    {
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await _client.GetAsync("/api/v1/telemetry/labeled")).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await _client.GetAsync("/api/v1/telemetry/labeled?category=BAD")).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await _client.GetAsync("/api/v1/telemetry/labeled?category=TP&offset=-1")).StatusCode);
    }

    [Fact]
    public async Task Labeled_endpoint_returns_only_requested_category_and_stats_have_by_label()
    {
        WakeTelemetryStore store = _app.Services.GetRequiredService<WakeTelemetryStore>();
        await store.InitializeAsync();
        await store.RecordBatchAsync(
            new WakeBatchRecord("batch-labeled", "station-1", "flush", 0, 3, DateTimeOffset.UtcNow),
            [
                EndpointSample("endpoint-tp-1", WakeTelemetryLabel.Tp, WakeTelemetryStatus.Labeled),
                EndpointSample("endpoint-tp-2", WakeTelemetryLabel.Tp, WakeTelemetryStatus.Labeled),
                EndpointSample("endpoint-confuser", WakeTelemetryLabel.Confuser, WakeTelemetryStatus.Labeled),
            ]);

        JsonNode tp = JsonNode.Parse(
            await _client.GetStringAsync("/api/v1/telemetry/labeled?category=TP&limit=10"))!;
        Assert.Equal(2, tp.AsArray().Count);
        Assert.All(tp.AsArray(), item => Assert.Equal(WakeTelemetryLabel.Tp, item!["manualLabel"]!.GetValue<string>()));

        JsonNode confusers = JsonNode.Parse(
            await _client.GetStringAsync("/api/v1/telemetry/labeled?category=CONFUSER&limit=10"))!;
        Assert.Single(confusers.AsArray());

        JsonNode none = JsonNode.Parse(
            await _client.GetStringAsync("/api/v1/telemetry/labeled?category=NOISE&limit=10"))!;
        Assert.Empty(none.AsArray());

        JsonNode stats = JsonNode.Parse(await _client.GetStringAsync("/api/v1/telemetry/stats"))!;
        Assert.Equal(2, stats["byLabel"]![WakeTelemetryLabel.Tp]!.GetValue<int>());
        Assert.Equal(1, stats["byLabel"]![WakeTelemetryLabel.Confuser]!.GetValue<int>());
        Assert.Equal(0, stats["byLabel"]![WakeTelemetryLabel.Noise]!.GetValue<int>());
        Assert.Equal(0, stats["byLabel"]![WakeTelemetryLabel.Discard]!.GetValue<int>());
        Assert.Equal(0, stats["byLabel"]![WakeTelemetryLabel.SpeechNeg]!.GetValue<int>());
    }

    private static WakeSampleRecord EndpointSample(string sampleId, string label, string status)
        => new(
            SampleId: sampleId,
            BatchId: "batch-labeled",
            StationId: "station-1",
            TriggerType: "wake",
            L1Score: 0.9f,
            L2Score: 0.8f,
            L1Threshold: 0.5f,
            L2Threshold: 0.5f,
            AgcGainDb: 1.0f,
            SnrEstDb: 12.5f,
            CapturedAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReceivedAtUtc: DateTimeOffset.UtcNow,
            SampleRate: 16000,
            PcmByteLength: 48000,
            AudioPath: $"labeled/{sampleId}.wav",
            Sha256: "deadbeef",
            Status: status,
            ManualLabel: label,
            LabeledAt: DateTimeOffset.UtcNow,
            LabeledBy: "test");

    private static MultipartFormDataContent BatchContent(
        string batchId,
        string trigger,
        params (string SampleId, byte[] Pcm)[] samples)
    {
        MultipartFormDataContent content = new();
        var manifest = new
        {
            batch_id = batchId,
            station_id = "station-1",
            flush_reason = "wake_flush",
            dropped_since_last_batch = 0,
            samples = samples.Select(sample => new
            {
                sample_id = sample.SampleId,
                part_name = sample.SampleId,
                trigger,
                l1_score = 0.91f,
                l2_score = 0.42f,
                l1_threshold = 0.60f,
                l2_threshold = 0.80f,
                captured_at_unix_ms = 1_760_000_000_000L,
                sample_rate = 16000,
                bits_per_sample = 16,
                channels = 1,
            }).ToArray(),
        };

        content.Add(new StringContent(JsonSerializer.Serialize(manifest)), "manifest");
        foreach ((string sampleId, byte[] pcm) in samples)
        {
            ByteArrayContent audio = new(pcm);
            audio.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Add(audio, sampleId, sampleId + ".wav");
        }

        return content;
    }

    private static async Task AssertBadRequestAsync(HttpResponseMessage response, string expectedError)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(expectedError, body["error"]!.GetValue<string>());
    }
}
