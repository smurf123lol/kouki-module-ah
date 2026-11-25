using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Kouki.Ah;

/// <summary>
/// Собственная БД модуля: транзитный буфер кадров (<c>frames</c>) и durable wake-сессии.
/// </summary>
/// <remarks>
/// <para>
/// <c>telemetry.sqlite</c> — Own DB модуля (<c>capabilities.db = own</c>), схема версионируется
/// <c>PRAGMA user_version</c> (текущая — 1) и работает в WAL.
/// </para>
/// <para>
/// Ретенция: кадры старше <see cref="TelemetryOptions.RetentionDays"/> удаляются при
/// инициализации БД и после каждой вставки. <c>wake_sessions</c> — durable-данные,
/// их ретенция не трогает: то, что нужно хранить, живёт вне транзитного буфера.
/// </para>
/// </remarks>
public sealed class TelemetryStore
{
    /// <summary>Версия схемы БД модуля (<c>PRAGMA user_version</c>).</summary>
    public const int CurrentSchemaVersion = 1;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS frames (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            kind         TEXT NOT NULL,
            at           TEXT NOT NULL,
            received_at  TEXT NOT NULL,
            seq          INTEGER NULL,
            payload_json TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_frames_kind_id ON frames (kind, id);

        CREATE TABLE IF NOT EXISTS wake_sessions (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            started_at   TEXT NOT NULL,
            ended_at     TEXT NOT NULL,
            best_score   REAL NOT NULL,
            frames_count INTEGER NOT NULL
        );
        """;

    private readonly TelemetryOptions _options;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;

    /// <summary>Создаёт хранилище модуля; путь к БД берётся из настроек.</summary>
    /// <param name="options">Настройки модуля.</param>
    /// <exception cref="ArgumentException">Не задан путь к БД.</exception>
    public TelemetryStore(TelemetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            throw new ArgumentException(
                "Не задан TelemetryOptions.DatabasePath: модулю телеметрии нужен путь к telemetry.sqlite.",
                nameof(options));
        }

        _options = options;
        DatabasePath = Path.GetFullPath(options.DatabasePath);
        string? directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
    }

    /// <summary>Абсолютный путь к БД модуля.</summary>
    public string DatabasePath { get; }

    /// <summary>Ретенция кадров в днях.</summary>
    public int RetentionDays => _options.RetentionDays;

    /// <summary>Создаёт схему (идемпотентно) и сразу применяет ретенцию.</summary>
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
                    $"БД модуля телеметрии новее модуля: user_version={version}, поддерживается {CurrentSchemaVersion}.");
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

            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }

        await PruneAsync(DateTimeOffset.UtcNow.AddDays(-_options.RetentionDays), cancellationToken);
    }

    /// <summary>Вставляет кадр и возвращает его идентификатор.</summary>
    /// <param name="kind">Вид кадра.</param>
    /// <param name="at">Момент события (ISO-8601).</param>
    /// <param name="receivedAt">Момент приёма (ISO-8601).</param>
    /// <param name="seq">Порядковый номер источника.</param>
    /// <param name="payloadJson">Тело кадра как JSON.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Идентификатор кадра.</returns>
    public async Task<long> InsertAsync(
        string kind,
        string at,
        string receivedAt,
        long? seq,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(at);
        ArgumentException.ThrowIfNullOrWhiteSpace(receivedAt);
        ArgumentNullException.ThrowIfNull(payloadJson);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(connection, null, """
            INSERT INTO frames (kind, at, received_at, seq, payload_json)
            VALUES ($kind, $at, $received, $seq, $payload);
            """, cancellationToken,
            ("$kind", kind), ("$at", at), ("$received", receivedAt),
            ("$seq", seq), ("$payload", payloadJson));

        object? id = await ScalarAsync(connection, null, "SELECT last_insert_rowid();", cancellationToken);
        return Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    /// <summary>Читает кадры одного вида после курсора.</summary>
    /// <param name="kind">Вид кадра.</param>
    /// <param name="sinceId">Курсор: только кадры с <c>id &gt; sinceId</c>.</param>
    /// <param name="limit">Сколько вернуть.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Кадры по возрастанию id.</returns>
    public async Task<IReadOnlyList<TelemetryFrame>> QueryAsync(
        string kind,
        long sinceId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, kind, at, received_at, seq, payload_json
            FROM frames
            WHERE kind = $kind AND id > $since
            ORDER BY id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$since", sinceId);
        command.Parameters.AddWithValue("$limit", limit);

        List<TelemetryFrame> frames = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            long id = reader.GetInt64(0);
            string frameKind = reader.GetString(1);
            string at = reader.GetString(2);
            string receivedAt = reader.GetString(3);
            long? seq = reader.IsDBNull(4) ? null : reader.GetInt64(4);
            JsonObject payload = JsonNode.Parse(reader.GetString(5)) as JsonObject ?? new JsonObject();
            frames.Add(new TelemetryFrame(id, frameKind, at, receivedAt, seq, payload));
        }

        return frames;
    }

    /// <summary>Удаляет кадры, принятые раньше cutoff.</summary>
    /// <param name="cutoff">Граница ретенции.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сколько кадров удалено.</returns>
    public async Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM frames WHERE received_at < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", TelemetryFrame.FormatTimestamp(cutoff));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Сколько кадров хранится (для тестов и здоровья).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Число кадров.</returns>
    public async Task<long> CountFramesAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        object? count = await ScalarAsync(connection, null, "SELECT COUNT(*) FROM frames;", cancellationToken);
        return Convert.ToInt64(count, CultureInfo.InvariantCulture);
    }

    /// <summary>Последняя wake-сессия (для слияния соседних кадров).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сессия или <c>null</c>.</returns>
    public async Task<WakeSession?> GetLatestWakeSessionAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, started_at, ended_at, best_score, frames_count
            FROM wake_sessions
            ORDER BY id DESC
            LIMIT 1;
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new WakeSession(
            reader.GetInt64(0),
            TelemetryFrame.ParseTimestamp(reader.GetString(1)),
            TelemetryFrame.ParseTimestamp(reader.GetString(2)),
            reader.GetDouble(3),
            reader.GetInt32(4));
    }

    /// <summary>Создаёт wake-сессию.</summary>
    /// <param name="startedAt">Начало.</param>
    /// <param name="endedAt">Конец.</param>
    /// <param name="bestScore">Лучший score.</param>
    /// <param name="framesCount">Число кадров.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Идентификатор сессии.</returns>
    public async Task<long> InsertWakeSessionAsync(
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        double bestScore,
        int framesCount,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(connection, null, """
            INSERT INTO wake_sessions (started_at, ended_at, best_score, frames_count)
            VALUES ($started, $ended, $score, $count);
            """, cancellationToken,
            ("$started", TelemetryFrame.FormatTimestamp(startedAt)),
            ("$ended", TelemetryFrame.FormatTimestamp(endedAt)),
            ("$score", bestScore),
            ("$count", framesCount));

        object? id = await ScalarAsync(connection, null, "SELECT last_insert_rowid();", cancellationToken);
        return Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    /// <summary>Обновляет wake-сессию при слиянии кадров.</summary>
    /// <param name="id">Идентификатор сессии.</param>
    /// <param name="endedAt">Новый конец.</param>
    /// <param name="bestScore">Новый лучший score.</param>
    /// <param name="framesCount">Новое число кадров.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    public async Task UpdateWakeSessionAsync(
        long id,
        DateTimeOffset endedAt,
        double bestScore,
        int framesCount,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(connection, null, """
            UPDATE wake_sessions
            SET ended_at = $ended, best_score = $score, frames_count = $count
            WHERE id = $id;
            """, cancellationToken,
            ("$ended", TelemetryFrame.FormatTimestamp(endedAt)),
            ("$score", bestScore),
            ("$count", framesCount),
            ("$id", id));
    }

    /// <summary>Все wake-сессии (для тестов и будущего дашборда).</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сессии по возрастанию id.</returns>
    public async Task<IReadOnlyList<WakeSession>> ListWakeSessionsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, started_at, ended_at, best_score, frames_count
            FROM wake_sessions
            ORDER BY id;
            """;
        List<WakeSession> sessions = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sessions.Add(new WakeSession(
                reader.GetInt64(0),
                TelemetryFrame.ParseTimestamp(reader.GetString(1)),
                TelemetryFrame.ParseTimestamp(reader.GetString(2)),
                reader.GetDouble(3),
                reader.GetInt32(4)));
        }

        return sessions;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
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
        CancellationToken cancellationToken)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}
