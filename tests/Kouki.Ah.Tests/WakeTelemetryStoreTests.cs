using System.Globalization;
using System.Security.Cryptography;
using Kouki.Kagedama.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// Хранилище wake-телеметрии в модуле (T145 П1): схема 1:1 с ядром, однократный импорт
/// из <c>kouki.sqlite</c> (read-only) и ретенция размеченных/отброшенных сэмплов с аудио.
/// </summary>
public sealed class WakeTelemetryStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly WakeTelemetryStore _store;

    public WakeTelemetryStoreTests()
    {
        _directory = TestPaths.CreateTempDirectory("wake-store");
        TelemetryOptions options = TestPaths.Options(_directory);
        _store = new WakeTelemetryStore(options);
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
    public async Task Initialize_creates_schema_1to1_in_wal_and_stamps_user_version()
    {
        await _store.InitializeAsync();

        Assert.True(File.Exists(_store.WakeDatabasePath));

        await using SqliteConnection connection = new($"Data Source={_store.WakeDatabasePath};Pooling=false");
        await connection.OpenAsync();

        Assert.Equal("wal", await ScalarAsync(connection, "PRAGMA journal_mode;"));
        Assert.Equal("1", await ScalarAsync(connection, "PRAGMA user_version;"));

        foreach (string table in new[] { "wake_batches", "wake_samples", "meta" })
        {
            Assert.True(await ObjectExistsAsync(connection, "table", table), $"нет таблицы {table}");
        }

        foreach (string index in new[]
        {
            "ix_wake_samples_status",
            "ix_wake_samples_captured",
            "ix_wake_samples_station",
        })
        {
            Assert.True(await ObjectExistsAsync(connection, "index", index), $"нет индекса {index}");
        }

        List<string> sampleColumns = await ColumnsAsync(connection, "wake_samples");
        Assert.Equal(22, sampleColumns.Count);
        foreach (string column in new[]
        {
            "sample_id",
            "batch_id",
            "station_id",
            "trigger_type",
            "l1_score",
            "captured_at_unix_ms",
            "received_at_utc",
            "audio_path",
            "sha256",
            "status",
            "vad_speech_prob",
            "vad_processed_at",
            "manual_label",
            "labeled_at",
            "labeled_by",
        })
        {
            Assert.Contains(column, sampleColumns);
        }

        List<string> batchColumns = await ColumnsAsync(connection, "wake_batches");
        Assert.Equal(
            new[] { "batch_id", "station_id", "flush_reason", "dropped_count", "sample_count", "received_at_utc" },
            batchColumns);

        // Повторная инициализация идемпотентна.
        await _store.InitializeAsync();
        Assert.Equal(0, await _store.CountSamplesAsync());
    }

    [Fact]
    public async Task Record_batch_and_sample_roundtrip_updates_stats_and_queues()
    {
        await _store.InitializeAsync();

        WakeBatchRecord batch = Batch("batch-1", DateTimeOffset.UtcNow, sampleCount: 3);
        WakeSampleRecord incoming = Sample("sample-in", WakeTelemetryStatus.Incoming, NowMs(), "incoming/in.wav");
        WakeSampleRecord review = Sample("sample-review", WakeTelemetryStatus.ReviewQueue, NowMs() - 2, "review_queue/r.wav");
        WakeSampleRecord auto = Sample("sample-auto", WakeTelemetryStatus.AutoNoise, NowMs() - 1, "noise_auto/x.wav");

        await _store.RecordBatchAsync(batch, [incoming, review, auto]);

        WakeSampleRecord? loaded = await _store.GetSampleAsync(incoming.SampleId);
        Assert.NotNull(loaded);
        Assert.Equal(WakeTelemetryStatus.Incoming, loaded.Status);
        Assert.Equal(incoming.CapturedAtUnixMs, loaded.CapturedAtUnixMs);
        Assert.Equal(incoming.Sha256, loaded.Sha256);
        Assert.Null(await _store.GetSampleAsync("no-such-sample"));

        IReadOnlyList<WakeSampleRecord> pendingVad = await _store.GetPendingVadSamplesAsync();
        Assert.Single(pendingVad);
        Assert.Equal(incoming.SampleId, pendingVad[0].SampleId);

        IReadOnlyList<WakeSampleRecord> queue = await _store.GetReviewQueueAsync();
        Assert.Single(queue);
        Assert.Equal(review.SampleId, queue[0].SampleId);

        WakeTelemetryStats stats = await _store.GetStatsAsync();
        Assert.Equal(3, stats.TotalSamples);
        Assert.Equal(1, stats.IncomingCount);
        Assert.Equal(1, stats.ReviewQueueCount);
        Assert.Equal(1, stats.AutoNoiseCount);

        await _store.UpdateVadResultAsync(
            incoming.SampleId,
            0.91f,
            WakeTelemetryStatus.ReviewQueue,
            "review_queue/in-after-vad.wav");
        loaded = await _store.GetSampleAsync(incoming.SampleId);
        Assert.NotNull(loaded);
        Assert.Equal(0.91f, loaded.VadSpeechProb);
        Assert.NotNull(loaded.VadProcessedAt);
        Assert.Equal("review_queue/in-after-vad.wav", loaded.AudioPath);
        Assert.Equal(2, (await _store.GetReviewQueueAsync()).Count);

        await _store.ClassifySampleAsync(
            review.SampleId,
            WakeTelemetryLabel.Tp,
            WakeTelemetryStatus.Labeled,
            "labeled/tp/r.wav",
            labeledBy: "reviewer");
        loaded = await _store.GetSampleAsync(review.SampleId);
        Assert.NotNull(loaded);
        Assert.Equal(WakeTelemetryStatus.Labeled, loaded.Status);
        Assert.Equal(WakeTelemetryLabel.Tp, loaded.ManualLabel);
        Assert.Equal("reviewer", loaded.LabeledBy);
        Assert.NotNull(loaded.LabeledAt);

        await _store.UndoClassificationAsync(review.SampleId, "review_queue/r.wav");
        loaded = await _store.GetSampleAsync(review.SampleId);
        Assert.NotNull(loaded);
        Assert.Equal(WakeTelemetryStatus.ReviewQueue, loaded.Status);
        Assert.Null(loaded.ManualLabel);
        Assert.Null(loaded.LabeledAt);
        Assert.Null(loaded.LabeledBy);

        // Батч записан как upsert: повтор с новыми счётчиками не падает и обновляет строку.
        await _store.RecordBatchAsync(Batch("batch-1", batch.ReceivedAtUtc, sampleCount: 1), []);
        Assert.Equal(1, await _store.CountBatchesAsync());
    }

    [Fact]
    public async Task Labeled_samples_filter_by_label_paginate_and_stats_expose_by_label()
    {
        await _store.InitializeAsync();
        WakeSampleRecord discarded = Sample("sample-discard", WakeTelemetryStatus.Discarded, NowMs() - 5, "discarded/d.wav");
        discarded.ManualLabel = WakeTelemetryLabel.Discard;
        discarded.LabeledAt = DateTimeOffset.UtcNow;
        discarded.LabeledBy = "test";
        await _store.RecordBatchAsync(
            Batch("batch-labeled", DateTimeOffset.UtcNow, sampleCount: 5),
            [
                Sample("sample-tp-1", WakeTelemetryStatus.Labeled, NowMs() - 30, "labeled/tp/1.wav", WakeTelemetryLabel.Tp),
                Sample("sample-tp-2", WakeTelemetryStatus.Labeled, NowMs() - 20, "labeled/tp/2.wav", WakeTelemetryLabel.Tp),
                Sample("sample-confuser", WakeTelemetryStatus.Labeled, NowMs() - 10, "labeled/confuser/c.wav", WakeTelemetryLabel.Confuser),
                discarded,
                Sample("sample-review", WakeTelemetryStatus.ReviewQueue, NowMs() + 100, "review_queue/r.wav"),
            ]);

        // Только TP, порядок labeled_at DESC → при равных метках sample_id DESC.
        IReadOnlyList<WakeSampleRecord> tp = await _store.GetLabeledSamplesAsync(WakeTelemetryLabel.Tp, limit: 50, offset: 0);
        Assert.Equal(["sample-tp-2", "sample-tp-1"], tp.Select(sample => sample.SampleId).ToArray());

        // Постранично: offset=1 limit=1 — второй TP.
        IReadOnlyList<WakeSampleRecord> page = await _store.GetLabeledSamplesAsync(WakeTelemetryLabel.Tp, limit: 1, offset: 1);
        Assert.Equal(["sample-tp-1"], page.Select(sample => sample.SampleId).ToArray());

        IReadOnlyList<WakeSampleRecord> confusers = await _store.GetLabeledSamplesAsync(WakeTelemetryLabel.Confuser);
        Assert.Equal(["sample-confuser"], confusers.Select(sample => sample.SampleId).ToArray());
        Assert.Empty(await _store.GetLabeledSamplesAsync(WakeTelemetryLabel.SpeechNeg));

        WakeTelemetryStats stats = await _store.GetStatsAsync();
        Assert.Equal(2, stats.ByLabel[WakeTelemetryLabel.Tp]);
        Assert.Equal(1, stats.ByLabel[WakeTelemetryLabel.Confuser]);
        Assert.Equal(0, stats.ByLabel[WakeTelemetryLabel.SpeechNeg]);
        Assert.Equal(0, stats.ByLabel[WakeTelemetryLabel.Noise]);
        Assert.Equal(1, stats.ByLabel[WakeTelemetryLabel.Discard]);
        Assert.Equal(5, stats.ByLabel.Count);

        Assert.Equal("sample-review", await _store.GetReviewQueueFirstIdAsync());
        Assert.NotNull(await _store.GetLastLabeledAtAsync());

        // Новая разметка попадает и в выборку, и в счётчики.
        await _store.ClassifySampleAsync(
            "sample-review",
            WakeTelemetryLabel.Tp,
            WakeTelemetryStatus.Labeled,
            "labeled/tp/review.wav",
            labeledBy: "reviewer");
        Assert.Equal(3, (await _store.GetLabeledSamplesAsync(WakeTelemetryLabel.Tp)).Count);
        Assert.Equal(3, (await _store.GetStatsAsync()).ByLabel[WakeTelemetryLabel.Tp]);
        Assert.Null(await _store.GetReviewQueueFirstIdAsync());
    }

    [Fact]
    public async Task Import_copies_rows_and_marks_meta_once()
    {
        string sourcePath = Path.Combine(_directory, "kouki.sqlite");
        await CreateSourceAsync(sourcePath);
        string sourceHashBefore = Hash(sourcePath);

        WakeImportResult first = await _store.ImportFromAsync(sourcePath);

        Assert.False(first.Skipped);
        Assert.Equal(2, first.Batches);
        Assert.Equal(3, first.Samples);
        Assert.Equal(2, await _store.CountBatchesAsync());
        Assert.Equal(3, await _store.CountSamplesAsync());
        Assert.True(await _store.IsImportCompletedAsync());
        string? importMarker = await _store.TryGetMetaAsync(WakeTelemetryStore.ImportMarkerKey);
        Assert.NotNull(importMarker);
        Assert.Contains("batches=2", importMarker, StringComparison.Ordinal);
        Assert.Contains("samples=3", importMarker, StringComparison.Ordinal);

        WakeSampleRecord? imported = await _store.GetSampleAsync("import-sample-1");
        Assert.NotNull(imported);
        Assert.Equal(WakeTelemetryStatus.ReviewQueue, imported.Status);
        Assert.Equal(1_700_000_000_000L, imported.CapturedAtUnixMs);
        Assert.Equal("import-sample-1.wav", imported.AudioPath);

        // Источник не изменён: импорт только читает (main-файл побайтово тот же; WAL-БД при
        // открытии на чтение может получить пустые служебные -wal/-shm, данные не меняются).
        Assert.Equal(sourceHashBefore, Hash(sourcePath));

        WakeImportResult second = await _store.ImportFromAsync(sourcePath);
        Assert.True(second.Skipped);
        Assert.Contains("маркер", second.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, await _store.CountSamplesAsync());
    }

    [Fact]
    public async Task Import_reads_read_only_source_file()
    {
        string sourcePath = Path.Combine(_directory, "kouki-readonly.sqlite");
        await CreateSourceAsync(sourcePath);
        File.SetAttributes(sourcePath, FileAttributes.ReadOnly);
        try
        {
            WakeImportResult result = await _store.ImportFromAsync(sourcePath);

            Assert.False(result.Skipped);
            Assert.Equal(3, result.Samples);
            Assert.Equal(3, await _store.CountSamplesAsync());
            Assert.True(File.Exists(sourcePath));
        }
        finally
        {
            File.SetAttributes(sourcePath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Import_skips_when_source_missing_without_marker()
    {
        WakeImportResult result = await _store.ImportFromAsync(Path.Combine(_directory, "missing-kouki.sqlite"));

        Assert.True(result.Skipped);
        Assert.Contains("не найден", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(await _store.IsImportCompletedAsync());
        Assert.Equal(0, await _store.CountSamplesAsync());
    }

    [Fact]
    public async Task Import_skips_when_source_has_no_wake_tables_without_marker()
    {
        string sourcePath = Path.Combine(_directory, "foreign.sqlite");
        await using (SqliteConnection connection = new($"Data Source={sourcePath};Pooling=false"))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT);");
        }

        WakeImportResult result = await _store.ImportFromAsync(sourcePath);

        Assert.True(result.Skipped);
        Assert.Contains("wake_samples", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(await _store.IsImportCompletedAsync());
    }

    [Fact]
    public async Task Import_skips_and_marks_when_target_not_empty()
    {
        string sourcePath = Path.Combine(_directory, "kouki.sqlite");
        await CreateSourceAsync(sourcePath);
        await _store.InitializeAsync();
        await _store.RecordBatchAsync(
            Batch("local-batch", DateTimeOffset.UtcNow, sampleCount: 1),
            [Sample("local-sample", WakeTelemetryStatus.Incoming, NowMs())]);

        WakeImportResult result = await _store.ImportFromAsync(sourcePath);

        Assert.True(result.Skipped);
        Assert.Contains("непуста", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(await _store.IsImportCompletedAsync());
        string? marker = await _store.TryGetMetaAsync(WakeTelemetryStore.ImportMarkerKey);
        Assert.NotNull(marker);
        Assert.Contains("batches=0", marker, StringComparison.Ordinal);
        Assert.Contains("samples=0", marker, StringComparison.Ordinal);
        Assert.Equal(1, await _store.CountSamplesAsync());
        Assert.Null(await _store.GetSampleAsync("import-sample-1"));
    }

    [Fact]
    public async Task Prune_removes_expired_labeled_and_discarded_with_audio_but_keeps_active_statuses()
    {
        await _store.InitializeAsync();

        long nowMs = NowMs();
        long oldMs = nowMs - (long)TimeSpan.FromDays(40).TotalMilliseconds;
        DateTimeOffset oldUtc = DateTimeOffset.UtcNow.AddDays(-40);

        string labeledAudio = CreateAudio("labeled/tp/old-tp.wav");
        string discardedAudio = CreateAudio("discarded/old-noise.wav");
        string incomingAudio = CreateAudio("incoming/old-incoming.wav");
        string reviewAudio = CreateAudio("review_queue/old-review.wav");

        await _store.RecordBatchAsync(
            Batch("old-batch", oldUtc, sampleCount: 4),
            [
                Sample("old-labeled", WakeTelemetryStatus.Labeled, oldMs, labeledAudio, label: WakeTelemetryLabel.Tp),
                Sample("old-discarded", WakeTelemetryStatus.Discarded, oldMs, discardedAudio),
                Sample("old-incoming", WakeTelemetryStatus.Incoming, oldMs, incomingAudio),
                Sample("old-review", WakeTelemetryStatus.ReviewQueue, oldMs, reviewAudio),
            ]);
        await _store.RecordBatchAsync(
            Batch("fresh-batch", DateTimeOffset.UtcNow, sampleCount: 1),
            [Sample("fresh-discarded", WakeTelemetryStatus.Discarded, nowMs - 1000, CreateAudio("discarded/fresh.wav"))]);

        WakePruneResult result = await _store.PruneAsync(DateTimeOffset.UtcNow.AddDays(-30));

        Assert.Equal(1, result.Batches);
        Assert.Equal(2, result.Samples);
        Assert.Equal(2, result.AudioFiles);
        Assert.Equal(0, result.SkippedAudioFiles);

        Assert.Null(await _store.GetSampleAsync("old-labeled"));
        Assert.Null(await _store.GetSampleAsync("old-discarded"));
        Assert.NotNull(await _store.GetSampleAsync("old-incoming"));
        Assert.NotNull(await _store.GetSampleAsync("old-review"));
        Assert.NotNull(await _store.GetSampleAsync("fresh-discarded"));

        Assert.False(File.Exists(labeledAudio));
        Assert.False(File.Exists(discardedAudio));
        Assert.True(File.Exists(incomingAudio));
        Assert.True(File.Exists(reviewAudio));
        Assert.Equal(1, await _store.CountBatchesAsync());

        string? marker = await _store.TryGetMetaAsync(WakeTelemetryStore.RetentionMarkerKey);
        Assert.NotNull(marker);
        Assert.Contains("batches=1", marker);
        Assert.Contains("samples=2", marker);
        Assert.Contains("files=2", marker);
    }

    [Fact]
    public async Task Prune_never_deletes_audio_outside_telemetry_directory()
    {
        await _store.InitializeAsync();

        string outsideDirectory = TestPaths.CreateTempDirectory("wake-outside");
        string outsideAudioPath = Path.Combine(outsideDirectory, "outside.wav");
        await File.WriteAllBytesAsync(outsideAudioPath, [1, 2, 3]);
        try
        {
            long oldMs = NowMs() - (long)TimeSpan.FromDays(40).TotalMilliseconds;
            await _store.RecordBatchAsync(
                Batch("old-batch", DateTimeOffset.UtcNow.AddDays(-40), sampleCount: 1),
                [Sample("old-labeled", WakeTelemetryStatus.Labeled, oldMs, outsideAudioPath, label: WakeTelemetryLabel.Tp)]);

            WakePruneResult result = await _store.PruneAsync(DateTimeOffset.UtcNow.AddDays(-30));

            Assert.Equal(1, result.Samples);
            Assert.Equal(0, result.AudioFiles);
            Assert.Equal(1, result.SkippedAudioFiles);
            Assert.Null(await _store.GetSampleAsync("old-labeled"));
            Assert.True(File.Exists(outsideAudioPath));
        }
        finally
        {
            Directory.Delete(outsideDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Prune_with_default_cutoff_honours_wake_retention_days()
    {
        WakeTelemetryStore store = new(
            Path.Combine(_directory, "wake-telemetry.sqlite"),
            _directory,
            wakeRetentionDays: 30);
        await store.InitializeAsync();
        await store.RecordBatchAsync(
            Batch("old-batch", DateTimeOffset.UtcNow.AddDays(-31), sampleCount: 1),
            [Sample("old-discarded", WakeTelemetryStatus.Discarded, NowMs() - (long)TimeSpan.FromDays(31).TotalMilliseconds)]);

        WakePruneResult result = await store.PruneAsync();

        Assert.Equal(1, result.Batches);
        Assert.Equal(1, result.Samples);
    }

    [Fact]
    public void ConfigureServices_registers_wake_store_and_creates_data_directory()
    {
        ServiceCollection services = new();
        new AhModule(TestPaths.Options(_directory)).ConfigureServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();

        WakeTelemetryStore store = provider.GetRequiredService<WakeTelemetryStore>();
        Assert.Same(store, provider.GetRequiredService<IWakeTelemetryStore>());
        Assert.Equal(Path.Combine(_directory, "wake-telemetry.sqlite"), store.WakeDatabasePath);
        Assert.Equal(_directory, store.TelemetryDirectory);
        Assert.True(Directory.Exists(_directory));
    }

    [Fact]
    public void Constructor_fails_with_clear_error_when_data_directory_unresolvable()
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            new WakeTelemetryStore(Path.Combine(_directory, "wake-telemetry.sqlite"), "bad\0directory"));

        Assert.Contains("telemetry:", error.Message);
        Assert.Contains("Directory", error.Message);
        Assert.Contains("bad", error.Message);
    }

    private async Task CreateSourceAsync(string sourcePath)
    {
        // Источник — kouki.sqlite ядра: wake-таблицы той же схемы (пишем через то же хранилище).
        WakeTelemetryStore source = new(Path.Combine(_directory, "source-wake.sqlite"), _directory);
        await source.InitializeAsync();
        await source.RecordBatchAsync(
            Batch("import-batch-1", DateTimeOffset.UtcNow, sampleCount: 2),
            [
                Sample("import-sample-1", WakeTelemetryStatus.ReviewQueue, 1_700_000_000_000L, "import-sample-1.wav"),
                Sample("import-sample-2", WakeTelemetryStatus.Incoming, 1_700_000_000_500L, "import-sample-2.wav"),
            ]);
        await source.RecordBatchAsync(
            Batch("import-batch-2", DateTimeOffset.UtcNow, sampleCount: 1),
            [Sample("import-sample-3", WakeTelemetryStatus.AutoNoise, 1_700_000_001_000L, "import-sample-3.wav")]);

        // Переносим готовые wake-таблицы в файл kouki.sqlite (как их видит ядро).
        File.Copy(source.WakeDatabasePath, sourcePath, overwrite: true);
    }

    private static WakeBatchRecord Batch(string batchId, DateTimeOffset receivedAtUtc, int sampleCount)
        => new(batchId, "station-1", "size", 0, sampleCount, receivedAtUtc);

    private static WakeSampleRecord Sample(
        string sampleId,
        string status,
        long capturedAtUnixMs,
        string audioPath = "",
        string label = WakeTelemetryLabel.Noise,
        string batchId = "batch-1")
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
            ManualLabel: status == WakeTelemetryStatus.Labeled ? label : null,
            LabeledAt: status == WakeTelemetryStatus.Labeled ? DateTimeOffset.UtcNow : null,
            LabeledBy: status == WakeTelemetryStatus.Labeled ? "test" : null);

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

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task<string?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ObjectExistsAsync(SqliteConnection connection, string type, string name)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = @type AND name = @name;";
        command.Parameters.AddWithValue("@type", type);
        command.Parameters.AddWithValue("@name", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<List<string>> ColumnsAsync(SqliteConnection connection, string table)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        List<string> columns = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
