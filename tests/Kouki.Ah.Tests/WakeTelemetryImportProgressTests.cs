using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// N1/N5 из ревью T145 П1: прогресс-лог импорта каждые N страниц и резолв пути источника
/// так же, как ядро резолвит <c>Kouki:DatabasePath</c> (от каталога сборки хоста).
/// </summary>
public sealed class WakeTelemetryImportProgressTests : IDisposable
{
    private readonly string _directory;

    public WakeTelemetryImportProgressTests()
    {
        _directory = TestPaths.CreateTempDirectory("wake-import-progress");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Import_logs_start_and_progress_every_n_pages()
    {
        string sourcePath = Path.Combine(_directory, "kouki.sqlite");
        await CreateSourceAsync(sourcePath, sampleCount: 5_000);
        string targetPath = Path.Combine(_directory, "wake-telemetry.sqlite");
        CapturingLogger<WakeTelemetryStore> logger = new();

        WakeTelemetryStore store = new(
            targetPath,
            _directory,
            wakeRetentionDays: 30,
            logger,
            importProgressPageStep: 1);

        WakeImportResult result = await store.ImportFromAsync(sourcePath);

        Assert.False(result.Skipped);
        Assert.Equal(5_000, result.Samples);

        List<string> messages = logger.Messages;
        Assert.Contains(messages, message => message.Contains("import: старт", StringComparison.Ordinal));
        Assert.Contains(
            messages,
            message => message.Contains("5000/5000", StringComparison.Ordinal)
                && message.Contains("сэмплов", StringComparison.Ordinal));
        Assert.True(
            messages.Count(message => message.Contains("import:", StringComparison.Ordinal)) >= 3,
            "ожидались старт и хотя бы два прогресс-сообщения импорта");
    }

    [Fact]
    public async Task Import_without_progress_step_set_logs_only_start_and_skips_progress_for_small_batches()
    {
        string sourcePath = Path.Combine(_directory, "kouki-small.sqlite");
        await CreateSourceAsync(sourcePath, sampleCount: 10);
        CapturingLogger<WakeTelemetryStore> logger = new();
        WakeTelemetryStore store = new(Path.Combine(_directory, "wake-small.sqlite"), _directory, 30, logger);

        WakeImportResult result = await store.ImportFromAsync(sourcePath);

        Assert.False(result.Skipped);
        Assert.Equal(10, result.Samples);
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains("5000/5000", StringComparison.Ordinal));
    }

    [Fact]
    public void ResolveConfiguredPath_resolves_relative_path_from_host_base_directory()
    {
        string resolved = TelemetryOptions.ResolveConfiguredPath("kouki.sqlite");
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "kouki.sqlite"), resolved);
        Assert.True(Path.IsPathRooted(resolved));

        string absolute = Path.Combine(_directory, "core.sqlite");
        Assert.Equal(Path.GetFullPath(absolute), TelemetryOptions.ResolveConfiguredPath(absolute));
    }

    [Fact]
    public void Default_source_path_uses_core_database_path_env_resolved_from_base_directory()
    {
        string? previous = Environment.GetEnvironmentVariable("Kouki__DatabasePath");
        try
        {
            Environment.SetEnvironmentVariable("Kouki__DatabasePath", "kouki.sqlite");
            string expected = Path.Combine(AppContext.BaseDirectory, "kouki.sqlite");
            Assert.Equal(Path.GetFullPath(expected), TelemetryOptions.DefaultSourceDatabasePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Kouki__DatabasePath", previous);
        }
    }

    private static async Task CreateSourceAsync(string sourcePath, int sampleCount)
    {
        WakeTelemetryStore source = new(sourcePath, Path.GetDirectoryName(sourcePath)!);
        await source.InitializeAsync();

        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        await using SqliteConnection connection = new(builder.ToString());
        await connection.OpenAsync();
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        await using (SqliteCommand batch = connection.CreateCommand())
        {
            batch.Transaction = transaction;
            batch.CommandText = """
                INSERT INTO wake_batches (batch_id, station_id, flush_reason, dropped_count, sample_count, received_at_utc)
                VALUES (@BatchId, 'station-1', 'wake_flush', 0, @SampleCount, @ReceivedAt);
                """;
            batch.Parameters.AddWithValue("@BatchId", "batch-1");
            batch.Parameters.AddWithValue("@SampleCount", sampleCount);
            batch.Parameters.AddWithValue("@ReceivedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await batch.ExecuteNonQueryAsync();
        }

        await using (SqliteCommand sample = connection.CreateCommand())
        {
            sample.Transaction = transaction;
            sample.CommandText = """
                INSERT INTO wake_samples (
                    sample_id, batch_id, station_id, trigger_type, l1_score, l2_score,
                    l1_threshold, l2_threshold, agc_gain_db, snr_est_db, captured_at_unix_ms,
                    received_at_utc, sample_rate, pcm_byte_length, audio_path, sha256, status,
                    vad_speech_prob, vad_processed_at, manual_label, labeled_at, labeled_by)
                VALUES (
                    @SampleId, 'batch-1', 'station-1', 'L1_TRIGGER', 0.91, 0.42,
                    0.6, 0.8, NULL, NULL, @Captured,
                    @Received, 16000, 3200, @AudioPath, '00', 'INCOMING',
                    NULL, NULL, NULL, NULL, NULL);
                """;
            SqliteParameter sampleId = sample.Parameters.Add("@SampleId", SqliteType.Text);
            sample.Parameters.AddWithValue("@Captured", 1_760_000_000_000L);
            sample.Parameters.AddWithValue("@Received", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            sample.Parameters.AddWithValue("@AudioPath", Path.Combine(Path.GetDirectoryName(sourcePath)!, "incoming", "sample.wav"));
            await sample.PrepareAsync();

            for (int index = 0; index < sampleCount; index++)
            {
                sampleId.Value = "sample-" + index.ToString("D8", CultureInfo.InvariantCulture);
                await sample.ExecuteNonQueryAsync();
            }
        }

        await transaction.CommitAsync();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];

        public List<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            if (message.Contains("import:", StringComparison.Ordinal))
            {
                lock (_messages)
                {
                    _messages.Add(message);
                }
            }
        }
    }
}
