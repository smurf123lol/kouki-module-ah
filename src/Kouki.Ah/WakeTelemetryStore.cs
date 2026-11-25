using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Kouki.Ah;

/// <summary>
/// Хранилище wake-телеметрии в отдельной БД модуля <c>wake-telemetry.sqlite</c> (WAL,
/// <c>PRAGMA user_version = 1</c>).
/// </summary>
/// <remarks>
/// <para>
/// Схема — копия 1:1 прежней БД ядра (<c>Kouki.Kagedama.Data.SqliteWakeTelemetryStore</c>):
/// таблицы <c>wake_batches</c>/<c>wake_samples</c> и индексы
/// <c>ix_wake_samples_status</c>, <c>ix_wake_samples_captured</c>, <c>ix_wake_samples_station</c>.
/// Служебная таблица <c>meta(key, value)</c> хранит версию схемы и маркер однократного импорта.
/// </para>
/// <para>
/// T145 П1: однократный импорт из <c>kouki.sqlite</c> (read-only источник, одна транзакция,
/// маркер в <c>meta</c>) и ретенция <see cref="TelemetryOptions.WakeRetentionDays"/>:
/// старые батчи и размеченные/отброшенные сэмплы удаляются вместе с аудиофайлами;
/// <c>INCOMING</c>/<c>REVIEW_QUEUE</c> ретенция не трогает — это рабочий материал разметки.
/// </para>
/// <para>
/// Dapper в модуль не тянем: операции — на сыром <c>Microsoft.Data.Sqlite</c> (как
/// <see cref="TelemetryStore"/>), соединение на операцию, WAL даёт параллельные чтения.
/// </para>
/// </remarks>
public sealed class WakeTelemetryStore : IWakeTelemetryStore
{
    /// <summary>Версия схемы БД (<c>PRAGMA user_version</c>).</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Ключ маркера однократного импорта в таблице <c>meta</c>.</summary>
    public const string ImportMarkerKey = "import:kouki-sqlite";

    /// <summary>Ключ маркера последнего прохода ретенции в таблице <c>meta</c>.</summary>
    public const string RetentionMarkerKey = "retention:last_run";

    /// <summary>Ключ версии схемы в таблице <c>meta</c>.</summary>
    public const string SchemaVersionKey = "schema_version";

    /// <summary>Размер страницы чтения при импорте (батчами, чтобы не держать всё в памяти).</summary>
    private const int ImportPageSize = 5_000;

    /// <summary>Писать прогресс импорта каждые N страниц (N * 5000 строк) — N1 из ревью T145 П1.</summary>
    private const int ImportProgressPageStep = 20;

    private const string SelectColumns =
        "sample_id, batch_id, station_id, trigger_type, l1_score, l2_score, " +
        "l1_threshold, l2_threshold, agc_gain_db, snr_est_db, captured_at_unix_ms, " +
        "received_at_utc, sample_rate, pcm_byte_length, audio_path, sha256, " +
        "status, vad_speech_prob, vad_processed_at, manual_label, labeled_at, labeled_by";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS wake_batches (
            batch_id        TEXT PRIMARY KEY,
            station_id      TEXT NOT NULL,
            flush_reason    TEXT NOT NULL,
            dropped_count   INTEGER NOT NULL DEFAULT 0,
            sample_count    INTEGER NOT NULL,
            received_at_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS wake_samples (
            sample_id           TEXT PRIMARY KEY,
            batch_id            TEXT NOT NULL,
            station_id          TEXT NOT NULL,
            trigger_type        TEXT NOT NULL,
            l1_score            REAL NOT NULL,
            l2_score            REAL NOT NULL,
            l1_threshold        REAL NOT NULL,
            l2_threshold        REAL NOT NULL,
            agc_gain_db         REAL NULL,
            snr_est_db          REAL NULL,
            captured_at_unix_ms INTEGER NOT NULL,
            received_at_utc     TEXT NOT NULL,
            sample_rate         INTEGER NOT NULL,
            pcm_byte_length     INTEGER NOT NULL,
            audio_path          TEXT NOT NULL,
            sha256              TEXT NOT NULL,
            status              TEXT NOT NULL,
            vad_speech_prob     REAL NULL,
            vad_processed_at    TEXT NULL,
            manual_label        TEXT NULL,
            labeled_at          TEXT NULL,
            labeled_by          TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_wake_samples_status ON wake_samples (status);
        CREATE INDEX IF NOT EXISTS ix_wake_samples_captured ON wake_samples (captured_at_unix_ms DESC);
        CREATE INDEX IF NOT EXISTS ix_wake_samples_station ON wake_samples (station_id);

        CREATE TABLE IF NOT EXISTS meta (
            key   TEXT PRIMARY KEY,
            value TEXT NULL
        );
        """;

    private const string InsertBatchSql = """
        INSERT INTO wake_batches (batch_id, station_id, flush_reason, dropped_count, sample_count, received_at_utc)
        VALUES (@BatchId, @StationId, @FlushReason, @DroppedCount, @SampleCount, @ReceivedAtUtc)
        ON CONFLICT(batch_id) DO UPDATE SET
            dropped_count = excluded.dropped_count,
            sample_count = excluded.sample_count;
        """;

    private const string InsertSampleSql = """
        INSERT INTO wake_samples (
            sample_id, batch_id, station_id, trigger_type, l1_score, l2_score,
            l1_threshold, l2_threshold, agc_gain_db, snr_est_db, captured_at_unix_ms,
            received_at_utc, sample_rate, pcm_byte_length, audio_path, sha256,
            status, vad_speech_prob, vad_processed_at, manual_label, labeled_at, labeled_by
        )
        VALUES (
            @SampleId, @BatchId, @StationId, @TriggerType, @L1Score, @L2Score,
            @L1Threshold, @L2Threshold, @AgcGainDb, @SnrEstDb, @CapturedAtUnixMs,
            @ReceivedAtUtc, @SampleRate, @PcmByteLength, @AudioPath, @Sha256,
            @Status, @VadSpeechProb, @VadProcessedAt, @ManualLabel, @LabeledAt, @LabeledBy
        )
        ON CONFLICT(sample_id) DO NOTHING;
        """;

    private readonly string _connectionString;
    private readonly string _directory;
    private readonly int _wakeRetentionDays;
    private readonly ILogger? _logger;
    private readonly int _importProgressPageStep;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;

    /// <summary>Создаёт хранилище по настройкам модуля.</summary>
    /// <param name="options">Настройки модуля: каталог телеметрии, путь к БД, ретенция.</param>
    /// <param name="logger">Логгер модуля: прогресс импорта и предупреждения.</param>
    public WakeTelemetryStore(TelemetryOptions options, ILogger<WakeTelemetryStore>? logger = null)
        : this(
            options?.ResolveWakeDatabasePath() ?? throw new ArgumentNullException(nameof(options)),
            options.Directory,
            options.WakeRetentionDays,
            logger)
    {
    }

    /// <summary>Создаёт хранилище с явными путями (стенды и тесты).</summary>
    /// <param name="databasePath">Путь к <c>wake-telemetry.sqlite</c>.</param>
    /// <param name="telemetryDirectory">Каталог телеметрии: внутри него живут аудиофайлы.</param>
    /// <param name="wakeRetentionDays">Ретенция wake-данных в днях.</param>
    /// <param name="logger">Логгер модуля: прогресс импорта и предупреждения.</param>
    /// <param name="importProgressPageStep">
    /// Через сколько страниц писать прогресс импорта (по умолчанию 20 страниц = 100 000 строк);
    /// меньшее значение — для стендов и тестов прогресс-лога.
    /// </param>
    public WakeTelemetryStore(
        string databasePath,
        string telemetryDirectory,
        int wakeRetentionDays = 30,
        ILogger<WakeTelemetryStore>? logger = null,
        int importProgressPageStep = ImportProgressPageStep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(telemetryDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wakeRetentionDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(importProgressPageStep);

        WakeDatabasePath = ResolvePath(databasePath, "WakeDatabasePath");
        _directory = ResolvePath(telemetryDirectory, "Directory");
        _wakeRetentionDays = wakeRetentionDays;
        _logger = logger;
        _importProgressPageStep = importProgressPageStep;

        string? databaseDirectory = Path.GetDirectoryName(WakeDatabasePath);
        if (!string.IsNullOrEmpty(databaseDirectory))
        {
            EnsureDirectory(databaseDirectory, "WakeDatabasePath");
        }

        EnsureDirectory(_directory, "Directory");

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = WakeDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
    }

    /// <summary>Абсолютный путь к БД модуля.</summary>
    public string WakeDatabasePath { get; }

    /// <summary>Каталог телеметрии (корень аудиофайлов).</summary>
    public string TelemetryDirectory => _directory;

    /// <summary>Ретенция wake-данных в днях.</summary>
    public int WakeRetentionDays => _wakeRetentionDays;

    /// <summary>Создаёт схему (идемпотентно), включает WAL и ставит версию схемы.</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using SqliteConnection connection = new(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await ExecuteAsync(connection, null, "PRAGMA journal_mode=WAL;", cancellationToken);

            long version = Convert.ToInt64(
                await ScalarAsync(connection, null, "PRAGMA user_version;", cancellationToken),
                CultureInfo.InvariantCulture);

            if (version > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"БД wake-телеметрии новее модуля: user_version={version}, поддерживается {CurrentSchemaVersion}.");
            }

            if (version < CurrentSchemaVersion)
            {
                await ExecuteAsync(connection, null, Schema, cancellationToken);
                await ExecuteAsync(
                    connection,
                    null,
                    $"PRAGMA user_version = {CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)};",
                    cancellationToken);
            }

            await ExecuteAsync(
                connection,
                null,
                """
                INSERT INTO meta (key, value) VALUES (@key, @value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """,
                cancellationToken,
                ("@key", SchemaVersionKey),
                ("@value", CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)));

            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RecordBatchAsync(
        WakeBatchRecord batch,
        IReadOnlyList<WakeSampleRecord> samples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(samples);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (SqliteCommand command = CreateCommand(connection, transaction, InsertBatchSql))
        {
            command.Parameters.AddWithValue("@BatchId", batch.BatchId);
            command.Parameters.AddWithValue("@StationId", batch.StationId);
            command.Parameters.AddWithValue("@FlushReason", batch.FlushReason);
            command.Parameters.AddWithValue("@DroppedCount", batch.DroppedCount);
            command.Parameters.AddWithValue("@SampleCount", batch.SampleCount);
            command.Parameters.AddWithValue("@ReceivedAtUtc", FormatTimestamp(batch.ReceivedAtUtc));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (WakeSampleRecord sample in samples)
        {
            await using SqliteCommand command = CreateSampleCommand(connection, transaction, InsertSampleSql, sample);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WakeSampleRecord?> GetSampleAsync(string sampleId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = CreateCommand(
            connection,
            null,
            $"SELECT {SelectColumns} FROM wake_samples WHERE sample_id = @SampleId LIMIT 1;");
        command.Parameters.AddWithValue("@SampleId", sampleId);

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSample(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WakeSampleRecord>> GetReviewQueueAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        int take = Math.Clamp(limit, 1, 200);
        return await QuerySamplesAsync(
            $"SELECT {SelectColumns} FROM wake_samples WHERE status = @Status ORDER BY captured_at_unix_ms DESC LIMIT @Limit;",
            cancellationToken,
            ("@Status", WakeTelemetryStatus.ReviewQueue),
            ("@Limit", take));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WakeSampleRecord>> GetLabeledSamplesAsync(
        string label,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        int take = Math.Clamp(limit, 1, 200);
        int skip = Math.Max(offset, 0);
        return await QuerySamplesAsync(
            $"SELECT {SelectColumns} FROM wake_samples WHERE manual_label = @Label ORDER BY labeled_at DESC, sample_id DESC LIMIT @Limit OFFSET @Offset;",
            cancellationToken,
            ("@Label", label),
            ("@Limit", take),
            ("@Offset", skip));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WakeSampleRecord>> GetPendingVadSamplesAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        int take = Math.Clamp(limit, 1, 200);
        return await QuerySamplesAsync(
            $"SELECT {SelectColumns} FROM wake_samples WHERE status = @Status ORDER BY captured_at_unix_ms ASC LIMIT @Limit;",
            cancellationToken,
            ("@Status", WakeTelemetryStatus.Incoming),
            ("@Limit", take));
    }

    /// <inheritdoc />
    public async Task UpdateVadResultAsync(
        string sampleId,
        float speechProb,
        string newStatus,
        string newAudioPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(
            connection,
            null,
            """
            UPDATE wake_samples
            SET vad_speech_prob = @SpeechProb,
                vad_processed_at = @ProcessedAt,
                status = @NewStatus,
                audio_path = @NewAudioPath
            WHERE sample_id = @SampleId;
            """,
            cancellationToken,
            ("@SampleId", sampleId),
            ("@SpeechProb", speechProb),
            ("@ProcessedAt", FormatTimestamp(DateTimeOffset.UtcNow)),
            ("@NewStatus", newStatus),
            ("@NewAudioPath", newAudioPath));
    }

    /// <inheritdoc />
    public async Task ClassifySampleAsync(
        string sampleId,
        string label,
        string newStatus,
        string newAudioPath,
        string? labeledBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(
            connection,
            null,
            """
            UPDATE wake_samples
            SET manual_label = @Label,
                status = @NewStatus,
                audio_path = @NewAudioPath,
                labeled_at = @LabeledAt,
                labeled_by = @LabeledBy
            WHERE sample_id = @SampleId;
            """,
            cancellationToken,
            ("@SampleId", sampleId),
            ("@Label", label),
            ("@NewStatus", newStatus),
            ("@NewAudioPath", newAudioPath),
            ("@LabeledAt", FormatTimestamp(DateTimeOffset.UtcNow)),
            ("@LabeledBy", labeledBy));
    }

    /// <inheritdoc />
    public async Task UndoClassificationAsync(
        string sampleId,
        string newAudioPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(
            connection,
            null,
            """
            UPDATE wake_samples
            SET manual_label = NULL,
                status = @Status,
                audio_path = @NewAudioPath,
                labeled_at = NULL,
                labeled_by = NULL
            WHERE sample_id = @SampleId;
            """,
            cancellationToken,
            ("@SampleId", sampleId),
            ("@Status", WakeTelemetryStatus.ReviewQueue),
            ("@NewAudioPath", newAudioPath));
    }

    /// <inheritdoc />
    public async Task<WakeTelemetryStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = CreateCommand(
            connection,
            null,
            """
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN status = 'INCOMING' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN status = 'AUTO_NOISE' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN status = 'REVIEW_QUEUE' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN status = 'LABELED' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN status = 'DISCARDED' THEN 1 ELSE 0 END), 0)
            FROM wake_samples;
            """);

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        WakeTelemetryStats stats = new(
            (int)reader.GetInt64(0),
            (int)reader.GetInt64(1),
            (int)reader.GetInt64(2),
            (int)reader.GetInt64(3),
            (int)reader.GetInt64(4),
            (int)reader.GetInt64(5));

        stats.ByLabel = await CountByLabelAsync(connection, cancellationToken);
        return stats;
    }

    /// <summary>Идентификатор верхнего сэмпла очереди ревью (T159 П4, снимок для хука).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Идентификатор сэмпла или <c>null</c>, если очередь пуста.</returns>
    public async Task<string?> GetReviewQueueFirstIdAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        object? value = await ScalarAsync(
            connection,
            null,
            "SELECT sample_id FROM wake_samples WHERE status = @Status ORDER BY captured_at_unix_ms DESC, sample_id DESC LIMIT 1;",
            cancellationToken,
            ("@Status", WakeTelemetryStatus.ReviewQueue));
        return value as string;
    }

    /// <summary>Время последней ручной разметки (T159 П4, снимок для хука).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Время последней разметки или <c>null</c>, если разметки не было.</returns>
    public async Task<DateTimeOffset?> GetLastLabeledAtAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        object? value = await ScalarAsync(
            connection,
            null,
            "SELECT MAX(labeled_at) FROM wake_samples;",
            cancellationToken);
        return value is string text && !string.IsNullOrWhiteSpace(text) ? ParseTimestamp(text) : null;
    }

    private static async Task<IReadOnlyDictionary<string, int>> CountByLabelAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        Dictionary<string, int> byLabel = new(StringComparer.Ordinal)
        {
            [WakeTelemetryLabel.Tp] = 0,
            [WakeTelemetryLabel.Confuser] = 0,
            [WakeTelemetryLabel.SpeechNeg] = 0,
            [WakeTelemetryLabel.Noise] = 0,
            [WakeTelemetryLabel.Discard] = 0,
        };

        await using SqliteCommand command = CreateCommand(
            connection,
            null,
            "SELECT manual_label, COUNT(*) FROM wake_samples WHERE manual_label IS NOT NULL GROUP BY manual_label;");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string label = reader.GetString(0);
            if (byLabel.ContainsKey(label))
            {
                byLabel[label] = (int)reader.GetInt64(1);
            }
        }

        return byLabel;
    }

    /// <summary>Сколько батчей хранится (тесты и здоровье).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Число батчей.</returns>
    public async Task<int> CountBatchesAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        object? count = await ScalarAsync(connection, null, "SELECT COUNT(*) FROM wake_batches;", cancellationToken);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    /// <summary>Сколько сэмплов хранится (тесты и здоровье).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Число сэмплов.</returns>
    public async Task<int> CountSamplesAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        object? count = await ScalarAsync(connection, null, "SELECT COUNT(*) FROM wake_samples;", cancellationToken);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    /// <summary>Признак, что однократный импорт из <c>kouki.sqlite</c> уже выполнялся.</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><c>true</c>, если маркер импорта стоит.</returns>
    public async Task<bool> IsImportCompletedAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        object? value = await ScalarAsync(
            connection,
            null,
            "SELECT value FROM meta WHERE key = @key LIMIT 1;",
            cancellationToken,
            ("@key", ImportMarkerKey));
        return value is not null and not DBNull;
    }

    /// <summary>Читает значение из служебной таблицы <c>meta</c> (маркеры импорта и ретенции).</summary>
    /// <param name="key">Ключ маркера.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Значение маркера или <c>null</c>, если маркера нет.</returns>
    public async Task<string?> TryGetMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await InitializeAsync(cancellationToken);
        await using SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        object? value = await ScalarAsync(
            connection,
            null,
            "SELECT value FROM meta WHERE key = @key LIMIT 1;",
            cancellationToken,
            ("@key", key));
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Однократно переносит wake-данные из <c>kouki.sqlite</c> ядра: батчи и сэмплы копируются
    /// в одной транзакции, маркер ставится в той же транзакции; повторный старт не дублирует.
    /// </summary>
    /// <param name="sourceDatabasePath">Путь к <c>kouki.sqlite</c>; <c>null</c>/пусто — импорт пропускается.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Итог: сколько перенесено или почему пропущено.</returns>
    public async Task<WakeImportResult> ImportFromAsync(
        string? sourceDatabasePath,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);

        if (await IsImportCompletedAsync(cancellationToken))
        {
            return WakeImportResult.Skip("импорт уже выполнялся (маркер в meta)");
        }

        if (string.IsNullOrWhiteSpace(sourceDatabasePath))
        {
            return WakeImportResult.Skip("путь к kouki.sqlite не задан — импорт пропущен");
        }

        string sourcePath = Path.GetFullPath(sourceDatabasePath);
        if (!File.Exists(sourcePath))
        {
            return WakeImportResult.Skip($"kouki.sqlite не найден: {sourcePath}");
        }

        if (await CountSamplesAsync(cancellationToken) > 0)
        {
            await SetMetaAsync(ImportMarkerKey, FormatImportMarker(batches: 0, samples: 0), cancellationToken);
            return WakeImportResult.Skip("целевая БД непуста — импорт не нужен, маркер поставлен");
        }

        // Источник только на чтение: копирование файла kouki.sqlite без -wal запрещено спецификацией
        // (в WAL-режиме несброшенные данные живут в -wal), поэтому берём закоммиченный снимок через
        // read-only соединение. Cache=Shared нужен, чтобы read-only открытие WAL-БД с готовым -shm
        // работало, а при отсутствии -wal не создавало файлов рядом с источником.
        SqliteConnectionStringBuilder sourceBuilder = new()
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        };

        await using SqliteConnection source = new(sourceBuilder.ToString());
        try
        {
            await source.OpenAsync(cancellationToken);

            if (!await TableExistsAsync(source, "wake_samples", cancellationToken))
            {
                return WakeImportResult.Skip("в kouki.sqlite нет таблицы wake_samples — импорт пропущен");
            }

            int sourceSamples = await CountRowsAsync(source, "wake_samples", cancellationToken);
            if (sourceSamples == 0)
            {
                return WakeImportResult.Skip("в kouki.sqlite нет wake-сэмплов — импорт пропущен");
            }

            bool hasBatches = await TableExistsAsync(source, "wake_batches", cancellationToken);
            int sourceBatches = hasBatches
                ? await CountRowsAsync(source, "wake_batches", cancellationToken)
                : 0;

            // N1 из ревью T145 П1: большие базы идут страницами — каждые N страниц пишем прогресс,
            // чтобы импорт в 100+ тысяч строк не выглядел как зависание старта.
            ImportProgress progress = new(sourceBatches, sourceSamples, _importProgressPageStep);
            _logger?.LogInformation(
                "telemetry: import: старт — в kouki.sqlite {Batches} батчей, {Samples} сэмплов.",
                sourceBatches,
                sourceSamples);

            await using SqliteConnection target = new(_connectionString);
            await target.OpenAsync(cancellationToken);
            await using SqliteTransaction transaction = (SqliteTransaction)await target.BeginTransactionAsync(cancellationToken);

            int batches = hasBatches
                ? await CopyBatchesAsync(source, target, transaction, progress, cancellationToken)
                : 0;
            int samples = await CopySamplesAsync(source, target, transaction, progress, cancellationToken);

            await ExecuteAsync(
                target,
                transaction,
                """
                INSERT INTO meta (key, value) VALUES (@key, @value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """,
                cancellationToken,
                ("@key", ImportMarkerKey),
                ("@value", FormatImportMarker(batches, samples)));

            await transaction.CommitAsync(cancellationToken);

            return WakeImportResult.Done(batches, samples);
        }
        catch (SqliteException exception)
        {
            // Занята/нечитаемая (например, WAL-БД без доступного -shm на read-only открытии) —
            // не ошибка старта: пропускаем, попробуем в следующий раз.
            return WakeImportResult.Skip($"kouki.sqlite недоступен для чтения: {exception.Message}");
        }
    }

    /// <summary>Применяет ретенцию: cutoff считается от текущего момента и <see cref="WakeRetentionDays"/>.</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Итог: сколько данных и файлов удалено.</returns>
    public Task<WakePruneResult> PruneAsync(CancellationToken cancellationToken = default)
        => PruneAsync(DateTimeOffset.UtcNow.AddDays(-_wakeRetentionDays), cancellationToken);

    /// <summary>
    /// Удаляет батчи старше cutoff и сэмплы в статусах <c>DISCARDED</c>/<c>LABELED</c> старше cutoff
    /// вместе с их аудиофайлами; <c>INCOMING</c>/<c>REVIEW_QUEUE</c> не трогает.
    /// </summary>
    /// <param name="cutoff">Граница ретенции.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Итог: сколько данных и файлов удалено.</returns>
    public async Task<WakePruneResult> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);

        long cutoffUnixMs = cutoff.ToUnixTimeMilliseconds();
        string cutoffIso = FormatTimestamp(cutoff);

        List<(string SampleId, string AudioPath)> candidates = [];
        await using (SqliteConnection connection = await OpenAsync(cancellationToken))
        {
            await using SqliteCommand command = CreateCommand(
                connection,
                null,
                """
                SELECT sample_id, audio_path
                FROM wake_samples
                WHERE status IN (@Discarded, @Labeled) AND captured_at_unix_ms < @CutoffMs;
                """);
            command.Parameters.AddWithValue("@Discarded", WakeTelemetryStatus.Discarded);
            command.Parameters.AddWithValue("@Labeled", WakeTelemetryStatus.Labeled);
            command.Parameters.AddWithValue("@CutoffMs", cutoffUnixMs);

            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        int audioFiles = 0;
        int skippedAudioFiles = 0;
        foreach ((_, string audioPath) in candidates)
        {
            switch (DeleteAudioFile(audioPath))
            {
                case AudioDeleteResult.Deleted:
                    audioFiles++;
                    break;
                case AudioDeleteResult.OutsideDirectory when !string.IsNullOrWhiteSpace(audioPath):
                    skippedAudioFiles++;
                    break;
            }
        }

        await using SqliteConnection target = await OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await target.BeginTransactionAsync(cancellationToken);

        foreach ((string sampleId, _) in candidates)
        {
            await ExecuteAsync(
                target,
                transaction,
                "DELETE FROM wake_samples WHERE sample_id = @SampleId;",
                cancellationToken,
                ("@SampleId", sampleId));
        }

        int batches = await DeleteBatchesAsync(target, transaction, cutoffIso, cancellationToken);

        // Маркер последнего прохода ретенции: ISO-время запуска и счётчики (наблюдаемость, тесты).
        await ExecuteAsync(
            target,
            transaction,
            """
            INSERT INTO meta (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """,
            cancellationToken,
            ("@key", RetentionMarkerKey),
            ("@value", FormatRetentionMarker(batches, candidates.Count, audioFiles, skippedAudioFiles)));

        await transaction.CommitAsync(cancellationToken);

        return new WakePruneResult(batches, candidates.Count, audioFiles, skippedAudioFiles);
    }

    private static string FormatRetentionMarker(int batches, int samples, int audioFiles, int skippedAudioFiles)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{FormatTimestamp(DateTimeOffset.UtcNow)} batches={batches} samples={samples} files={audioFiles} skipped={skippedAudioFiles}");

    /// <summary>Счётчики прогресса импорта: страницы читаются keyset-пачками <see cref="ImportPageSize"/>.</summary>
    private sealed class ImportProgress(int totalBatches, int totalSamples, int pageStep)
    {
        private readonly int _pageStep = pageStep;
        private int _pages;

        public int TotalBatches { get; } = totalBatches;

        public int TotalSamples { get; } = totalSamples;

        public int Batches { get; set; }

        public int Samples { get; set; }

        public void PageDone(ILogger? logger)
        {
            _pages++;
            if (logger is null || _pages % _pageStep != 0)
            {
                return;
            }

            logger.LogInformation(
                "telemetry: import: {Batches}/{TotalBatches} батчей, {Samples}/{TotalSamples} сэмплов.",
                Batches,
                TotalBatches,
                Samples,
                TotalSamples);
        }
    }

    private enum AudioDeleteResult
    {
        /// <summary>Файл удалён.</summary>
        Deleted,

        /// <summary>Файла нет или путь пуст — удалять нечего.</summary>
        Absent,

        /// <summary>Путь вне каталога телеметрии — не трогаем.</summary>
        OutsideDirectory,
    }

    /// <summary>Значение маркера импорта: ISO-время и счётчики переноса.</summary>
    private static string FormatImportMarker(int batches, int samples)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{FormatTimestamp(DateTimeOffset.UtcNow)} batches={batches} samples={samples}");

    private AudioDeleteResult DeleteAudioFile(string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
        {
            return AudioDeleteResult.Absent;
        }

        string fullPath = Path.IsPathRooted(audioPath)
            ? Path.GetFullPath(audioPath)
            : Path.GetFullPath(Path.Combine(_directory, audioPath));

        if (!IsInsideTelemetryDirectory(fullPath))
        {
            return AudioDeleteResult.OutsideDirectory;
        }

        if (!File.Exists(fullPath))
        {
            return AudioDeleteResult.Absent;
        }

        File.Delete(fullPath);
        return AudioDeleteResult.Deleted;
    }

    private bool IsInsideTelemetryDirectory(string fullPath)
        => fullPath.StartsWith(_directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || string.Equals(fullPath, _directory, StringComparison.Ordinal);

    private static async Task<int> DeleteBatchesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string cutoffIso,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = CreateCommand(
            connection,
            transaction,
            "DELETE FROM wake_batches WHERE datetime(received_at_utc) < datetime(@Cutoff);");
        command.Parameters.AddWithValue("@Cutoff", cutoffIso);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<int> CopyBatchesAsync(
        SqliteConnection source,
        SqliteConnection target,
        SqliteTransaction transaction,
        ImportProgress progress,
        CancellationToken cancellationToken)
    {
        int copied = 0;
        long lastRowId = long.MinValue;
        while (true)
        {
            List<WakeBatchRecord> page = [];
            await using (SqliteCommand read = source.CreateCommand())
            {
                read.CommandText = """
                    SELECT rowid, batch_id, station_id, flush_reason, dropped_count, sample_count, received_at_utc
                    FROM wake_batches
                    WHERE rowid > @Last
                    ORDER BY rowid
                    LIMIT @Limit;
                    """;
                read.Parameters.AddWithValue("@Last", lastRowId);
                read.Parameters.AddWithValue("@Limit", ImportPageSize);

                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    lastRowId = reader.GetInt64(0);
                    page.Add(new WakeBatchRecord(
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetInt64(4),
                        reader.GetInt32(5),
                        ParseTimestamp(reader.GetString(6))));
                }
            }

            if (page.Count == 0)
            {
                return copied;
            }

            foreach (WakeBatchRecord batch in page)
            {
                await using SqliteCommand insert = CreateCommand(target, transaction, InsertBatchSql);
                insert.Parameters.AddWithValue("@BatchId", batch.BatchId);
                insert.Parameters.AddWithValue("@StationId", batch.StationId);
                insert.Parameters.AddWithValue("@FlushReason", batch.FlushReason);
                insert.Parameters.AddWithValue("@DroppedCount", batch.DroppedCount);
                insert.Parameters.AddWithValue("@SampleCount", batch.SampleCount);
                insert.Parameters.AddWithValue("@ReceivedAtUtc", FormatTimestamp(batch.ReceivedAtUtc));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            copied += page.Count;
            progress.Batches = copied;
            progress.PageDone(_logger);
        }
    }

    private async Task<int> CopySamplesAsync(
        SqliteConnection source,
        SqliteConnection target,
        SqliteTransaction transaction,
        ImportProgress progress,
        CancellationToken cancellationToken)
    {
        int copied = 0;
        long lastRowId = long.MinValue;
        while (true)
        {
            List<WakeSampleRecord> page = [];
            await using (SqliteCommand read = source.CreateCommand())
            {
                read.CommandText = $"""
                    SELECT rowid, {SelectColumns}
                    FROM wake_samples
                    WHERE rowid > @Last
                    ORDER BY rowid
                    LIMIT @Limit;
                    """;
                read.Parameters.AddWithValue("@Last", lastRowId);
                read.Parameters.AddWithValue("@Limit", ImportPageSize);

                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    lastRowId = reader.GetInt64(0);
                    page.Add(ReadSample(reader, offset: 1));
                }
            }

            if (page.Count == 0)
            {
                return copied;
            }

            foreach (WakeSampleRecord sample in page)
            {
                await using SqliteCommand insert = CreateSampleCommand(target, transaction, InsertSampleSql, sample);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            copied += page.Count;
            progress.Samples = copied;
            progress.PageDone(_logger);
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task<IReadOnlyList<WakeSampleRecord>> QuerySamplesAsync(
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = CreateCommand(connection, null, sql);
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        List<WakeSampleRecord> samples = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            samples.Add(ReadSample(reader));
        }

        return samples;
    }

    private async Task SetMetaAsync(string key, string value, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(
            connection,
            null,
            """
            INSERT INTO meta (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """,
            cancellationToken,
            ("@key", key),
            ("@value", value));
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        object? count = await ScalarAsync(
            connection,
            null,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name;",
            cancellationToken,
            ("@name", table));
        return Convert.ToInt32(count, CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<int> CountRowsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        object? count = await ScalarAsync(connection, null, $"SELECT COUNT(*) FROM {table};", cancellationToken);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    private static string ResolvePath(string path, string settingName)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException(
                $"telemetry: не удалось разобрать путь {settingName} = '{path}': {exception.Message}",
                exception);
        }
    }

    private static void EnsureDirectory(string directory, string settingName)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"telemetry: не удалось создать каталог {settingName} = '{directory}': {exception.Message}",
                exception);
        }
    }

    private static SqliteCommand CreateCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static SqliteCommand CreateSampleCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        WakeSampleRecord sample)
    {
        SqliteCommand command = CreateCommand(connection, transaction, sql);
        command.Parameters.AddWithValue("@SampleId", sample.SampleId);
        command.Parameters.AddWithValue("@BatchId", sample.BatchId);
        command.Parameters.AddWithValue("@StationId", sample.StationId);
        command.Parameters.AddWithValue("@TriggerType", sample.TriggerType);
        command.Parameters.AddWithValue("@L1Score", sample.L1Score);
        command.Parameters.AddWithValue("@L2Score", sample.L2Score);
        command.Parameters.AddWithValue("@L1Threshold", sample.L1Threshold);
        command.Parameters.AddWithValue("@L2Threshold", sample.L2Threshold);
        command.Parameters.AddWithValue("@AgcGainDb", (object?)sample.AgcGainDb ?? DBNull.Value);
        command.Parameters.AddWithValue("@SnrEstDb", (object?)sample.SnrEstDb ?? DBNull.Value);
        command.Parameters.AddWithValue("@CapturedAtUnixMs", sample.CapturedAtUnixMs);
        command.Parameters.AddWithValue("@ReceivedAtUtc", FormatTimestamp(sample.ReceivedAtUtc));
        command.Parameters.AddWithValue("@SampleRate", sample.SampleRate);
        command.Parameters.AddWithValue("@PcmByteLength", sample.PcmByteLength);
        command.Parameters.AddWithValue("@AudioPath", sample.AudioPath);
        command.Parameters.AddWithValue("@Sha256", sample.Sha256);
        command.Parameters.AddWithValue("@Status", sample.Status);
        command.Parameters.AddWithValue("@VadSpeechProb", (object?)sample.VadSpeechProb ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "@VadProcessedAt",
            sample.VadProcessedAt is { } processedAt ? FormatTimestamp(processedAt) : DBNull.Value);
        command.Parameters.AddWithValue("@ManualLabel", (object?)sample.ManualLabel ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "@LabeledAt",
            sample.LabeledAt is { } labeledAt ? FormatTimestamp(labeledAt) : DBNull.Value);
        command.Parameters.AddWithValue("@LabeledBy", (object?)sample.LabeledBy ?? DBNull.Value);
        return command;
    }

    private static WakeSampleRecord ReadSample(SqliteDataReader reader, int offset = 0)
        => new(
            reader.GetString(offset + 0),
            reader.GetString(offset + 1),
            reader.GetString(offset + 2),
            reader.GetString(offset + 3),
            (float)reader.GetDouble(offset + 4),
            (float)reader.GetDouble(offset + 5),
            (float)reader.GetDouble(offset + 6),
            (float)reader.GetDouble(offset + 7),
            reader.IsDBNull(offset + 8) ? null : (float)reader.GetDouble(offset + 8),
            reader.IsDBNull(offset + 9) ? null : (float)reader.GetDouble(offset + 9),
            reader.GetInt64(offset + 10),
            ParseTimestamp(reader.GetString(offset + 11)),
            reader.GetInt32(offset + 12),
            reader.GetInt32(offset + 13),
            reader.GetString(offset + 14),
            reader.GetString(offset + 15),
            reader.GetString(offset + 16),
            reader.IsDBNull(offset + 17) ? null : (float)reader.GetDouble(offset + 17),
            reader.IsDBNull(offset + 18) ? null : ParseTimestamp(reader.GetString(offset + 18)),
            reader.IsDBNull(offset + 19) ? null : reader.GetString(offset + 19),
            reader.IsDBNull(offset + 20) ? null : ParseTimestamp(reader.GetString(offset + 20)),
            reader.IsDBNull(offset + 21) ? null : reader.GetString(offset + 21));

    private static string FormatTimestamp(DateTimeOffset value)
        => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = CreateCommand(connection, transaction, sql);
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = CreateCommand(connection, transaction, sql);
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return await command.ExecuteScalarAsync(cancellationToken);
    }
}
