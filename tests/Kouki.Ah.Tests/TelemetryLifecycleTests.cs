using System.Globalization;
using System.Threading.RateLimiting;
using Kouki.Kagedama.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// Жизненный цикл модуля (T145 П3): init обеих БД, однократный импорт, первый prune и
/// периодическая ретенция wake-данных на <see cref="Kouki.Kagedama.Contracts.Modules.IModuleLifecycle"/>.
/// </summary>
public sealed class TelemetryLifecycleTests : IDisposable
{
    private readonly string _directory;
    private readonly TelemetryOptions _options;
    private readonly TelemetryStore _store;
    private readonly WakeTelemetryStore _wakeStore;

    public TelemetryLifecycleTests()
    {
        _directory = TestPaths.CreateTempDirectory("lifecycle");
        _options = TestPaths.Options(_directory);
        _store = new TelemetryStore(_options);
        _wakeStore = new WakeTelemetryStore(_options);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // временный каталог — не предмет теста
        }
    }

    [Fact]
    public async Task Start_initializes_stores_imports_from_core_and_prunes_expired_wake_data()
    {
        await CreateSourceAsync();
        TelemetryLifecycle lifecycle = CreateLifecycle();

        await lifecycle.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(File.Exists(_options.DatabasePath));
            Assert.True(File.Exists(_options.ResolveWakeDatabasePath()));

            // Импорт: все 2 сэмпла из kouki.sqlite оказались в БД модуля.
            Assert.NotNull(await _wakeStore.TryGetMetaAsync(WakeTelemetryStore.ImportMarkerKey));

            // Первый prune удалил просроченный DISCARDED-сэмпл, INCOMING остался.
            WakeSampleRecord? discarded = await _wakeStore.GetSampleAsync("import-discarded");
            Assert.Null(discarded);
            WakeSampleRecord? incoming = await _wakeStore.GetSampleAsync("import-incoming");
            Assert.NotNull(incoming);
            Assert.Equal(WakeTelemetryStatus.Incoming, incoming.Status);

            string? retentionMarker = await _wakeStore.TryGetMetaAsync(WakeTelemetryStore.RetentionMarkerKey);
            Assert.NotNull(retentionMarker);
            Assert.Contains("samples=1", retentionMarker, StringComparison.Ordinal);

            // Таймер периодической ретенции запущен — со штатным интервалом из options.
            Assert.True(lifecycle.IsRetentionRunning);
            Assert.Equal(TimeSpan.FromHours(_options.RetentionIntervalHours), lifecycle.RetentionInterval);
        }
        finally
        {
            await lifecycle.StopAsync(CancellationToken.None);
        }

        Assert.False(lifecycle.IsRetentionRunning);
    }

    [Fact]
    public async Task Start_prunes_expired_labeled_and_discarded_with_audio_but_keeps_active_review_queue()
    {
        await _wakeStore.InitializeAsync();
        string oldDiscardedAudio = CreateAudio("discarded/old-discarded.wav");
        string oldLabeledAudio = CreateAudio("labeled/tp/old-labeled.wav");
        string reviewQueueAudio = CreateAudio("review_queue/active-review.wav");
        string incomingAudio = CreateAudio("incoming/active-incoming.wav");
        long expiredMs = DateTimeOffset.UtcNow.AddDays(-40).ToUnixTimeMilliseconds();

        await _wakeStore.RecordBatchAsync(
            Batch("old-batch", DateTimeOffset.UtcNow.AddDays(-40), sampleCount: 2),
            [
                Sample("old-discarded", WakeTelemetryStatus.Discarded, expiredMs, oldDiscardedAudio),
                Sample("old-labeled", WakeTelemetryStatus.Labeled, expiredMs, oldLabeledAudio),
            ]);
        await _wakeStore.RecordBatchAsync(
            Batch("active-batch", DateTimeOffset.UtcNow, sampleCount: 2),
            [
                Sample("active-review", WakeTelemetryStatus.ReviewQueue, expiredMs, reviewQueueAudio),
                Sample("active-incoming", WakeTelemetryStatus.Incoming, expiredMs, incomingAudio),
            ]);

        TelemetryLifecycle lifecycle = CreateLifecycle();
        await lifecycle.StartAsync(CancellationToken.None);
        try
        {
            // Просроченные discarded/labeled удалены вместе с аудио и старым батчем.
            Assert.Null(await _wakeStore.GetSampleAsync("old-discarded"));
            Assert.Null(await _wakeStore.GetSampleAsync("old-labeled"));
            Assert.False(File.Exists(oldDiscardedAudio));
            Assert.False(File.Exists(oldLabeledAudio));
            Assert.Equal(1, await _wakeStore.CountBatchesAsync());

            // Активные статусы не трогаются, даже если сэмпл старше срока ретенции.
            Assert.NotNull(await _wakeStore.GetSampleAsync("active-review"));
            Assert.NotNull(await _wakeStore.GetSampleAsync("active-incoming"));
            Assert.True(File.Exists(reviewQueueAudio));
            Assert.True(File.Exists(incomingAudio));
        }
        finally
        {
            await lifecycle.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Retention_timer_prunes_periodically_and_stops_with_cancellation()
    {
        TelemetryLifecycle lifecycle = CreateLifecycle(TimeSpan.FromMilliseconds(150));
        await lifecycle.StartAsync(CancellationToken.None);
        try
        {
            long expiredMs = DateTimeOffset.UtcNow.AddDays(-40).ToUnixTimeMilliseconds();
            await SeedExpiredSampleAsync("timer-discarded", expiredMs);

            // Первый повторный прогон — по таймеру, без нового Start.
            WakeSampleRecord? remained = await WaitForSampleRemovedAsync("timer-discarded");
            Assert.Null(remained);
        }
        finally
        {
            await lifecycle.StopAsync(CancellationToken.None);
        }

        Assert.False(lifecycle.IsRetentionRunning);

        // После остановки таймер больше не прогоняет ретенцию.
        long secondExpiredMs = DateTimeOffset.UtcNow.AddDays(-40).ToUnixTimeMilliseconds();
        await SeedExpiredSampleAsync("after-stop-discarded", secondExpiredMs);
        await Task.Delay(500);
        Assert.NotNull(await _wakeStore.GetSampleAsync("after-stop-discarded"));
    }

    [Fact]
    public async Task Map_endpoints_does_not_touch_databases()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRateLimiter(rateLimiter => rateLimiter.AddFixedWindowLimiter("api", limiter =>
        {
            limiter.Window = TimeSpan.FromSeconds(10);
            limiter.PermitLimit = 1000;
            limiter.QueueLimit = 0;
        }));

        new AhModule(_options).ConfigureServices(builder.Services);
        WebApplication app = builder.Build();
        app.UseRateLimiter();
        new AhModule(_options).MapEndpoints(app);

        // Жизненный цикл не стартовал — маппинг маршрутов не создаёт ни директорий, ни БД.
        Assert.False(File.Exists(_options.DatabasePath));
        Assert.False(File.Exists(_options.ResolveWakeDatabasePath()));

        await app.DisposeAsync();
    }

    [Fact]
    public async Task Retention_interval_comes_from_options()
    {
        TelemetryOptions options = OptionsWithInterval(2);
        Assert.Equal(TimeSpan.FromHours(2), CreateLifecycle(options: options).RetentionInterval);

        TelemetryLifecycle defaultLifecycle = CreateLifecycle();
        Assert.Equal(TimeSpan.FromHours(TelemetryOptions.DefaultRetentionIntervalHours), defaultLifecycle.RetentionInterval);

        await Task.CompletedTask;
    }

    [Fact]
    public void Retention_interval_must_be_positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateLifecycle(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateLifecycle(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Retention_interval_hours_from_environment_is_validated()
    {
        string? previous = Environment.GetEnvironmentVariable("Kouki__Telemetry__RetentionIntervalHours");
        try
        {
            Environment.SetEnvironmentVariable("Kouki__Telemetry__RetentionIntervalHours", "0");
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(TelemetryOptions.FromEnvironment);
            Assert.Contains("RetentionIntervalHours", error.Message, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable("Kouki__Telemetry__RetentionIntervalHours", "6");
            Assert.Equal(6, TelemetryOptions.FromEnvironment().RetentionIntervalHours);

            Environment.SetEnvironmentVariable("Kouki__Telemetry__RetentionIntervalHours", null);
            Assert.Equal(TelemetryOptions.DefaultRetentionIntervalHours, TelemetryOptions.FromEnvironment().RetentionIntervalHours);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Kouki__Telemetry__RetentionIntervalHours", previous);
        }
    }

    private TelemetryOptions OptionsWithInterval(int hours)
        => new()
        {
            DatabasePath = Path.Combine(_directory, "telemetry.sqlite"),
            Directory = _directory,
            WakeDatabasePath = Path.Combine(_directory, "wake-telemetry.sqlite"),
            SourceDatabasePath = Path.Combine(_directory, "kouki.sqlite"),
            RetentionIntervalHours = hours,
        };

    private TelemetryLifecycle CreateLifecycle(TimeSpan? interval = null, TelemetryOptions? options = null)
    {
        TelemetryOptions effective = options ?? _options;
        TelemetryStore frames = options is null ? _store : new TelemetryStore(effective);
        WakeTelemetryStore wake = options is null ? _wakeStore : new WakeTelemetryStore(effective);
        return new TelemetryLifecycle(
            frames,
            wake,
            effective,
            NullLogger<TelemetryLifecycle>.Instance,
            interval);
    }

    private async Task SeedExpiredSampleAsync(string sampleId, long capturedAtUnixMs)
    {
        await _wakeStore.RecordBatchAsync(
            Batch("seed-batch", DateTimeOffset.UtcNow, sampleCount: 1),
            [Sample(sampleId, WakeTelemetryStatus.Discarded, capturedAtUnixMs)]);
    }

    private async Task<WakeSampleRecord?> WaitForSampleRemovedAsync(string sampleId)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            WakeSampleRecord? sample = await _wakeStore.GetSampleAsync(sampleId);
            if (sample is null)
            {
                return null;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Сэмпл {sampleId} не удалён ретенцией за отведённое время.");
        return null;
    }

    private async Task CreateSourceAsync()
    {
        WakeTelemetryStore source = new(Path.Combine(_directory, "source-wake.sqlite"), _directory);
        await source.InitializeAsync();
        long expiredMs = DateTimeOffset.UtcNow.AddDays(-40).ToUnixTimeMilliseconds();
        await source.RecordBatchAsync(
            Batch("import-batch", DateTimeOffset.UtcNow, sampleCount: 2),
            [
                Sample("import-discarded", WakeTelemetryStatus.Discarded, expiredMs),
                Sample("import-incoming", WakeTelemetryStatus.Incoming, 1_700_000_000_000L),
            ]);
        File.Copy(source.WakeDatabasePath, _options.SourceDatabasePath, overwrite: true);
    }

    private string CreateAudio(string relativePath)
    {
        string fullPath = Path.Combine(_directory, relativePath);
        string? parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllBytes(fullPath, [1, 2, 3, 4]);
        return fullPath;
    }

    private static WakeBatchRecord Batch(string batchId, DateTimeOffset receivedAtUtc, int sampleCount)
        => new(batchId, "station-1", "size", 0, sampleCount, receivedAtUtc);

    private static WakeSampleRecord Sample(
        string sampleId,
        string status,
        long capturedAtUnixMs,
        string audioPath = "",
        string batchId = "seed-batch")
        => new(
            SampleId: sampleId,
            BatchId: batchId,
            StationId: "station-1",
            TriggerType: "wake",
            L1Score: 0.9f,
            L2Score: 0.8f,
            L1Threshold: 0.5f,
            L2Threshold: 0.5f,
            AgcGainDb: 1.0f,
            SnrEstDb: 12.5f,
            CapturedAtUnixMs: capturedAtUnixMs,
            ReceivedAtUtc: DateTimeOffset.UtcNow,
            SampleRate: 16000,
            PcmByteLength: 48000,
            AudioPath: audioPath,
            Sha256: "deadbeef",
            Status: status,
            ManualLabel: status == WakeTelemetryStatus.Labeled ? WakeTelemetryLabel.Tp : null,
            LabeledAt: status == WakeTelemetryStatus.Labeled ? DateTimeOffset.UtcNow : null,
            LabeledBy: status == WakeTelemetryStatus.Labeled ? "test" : null);
}
