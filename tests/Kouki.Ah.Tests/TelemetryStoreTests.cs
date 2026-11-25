using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Ah.Tests;

public sealed class TelemetryStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly TelemetryOptions _options;
    private readonly TelemetryStore _store;

    public TelemetryStoreTests()
    {
        _directory = TestPaths.CreateTempDirectory("store");
        _options = TestPaths.Options(_directory);
        _store = new TelemetryStore(_options);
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
    public async Task Initialize_creates_schema_in_wal_and_stamps_user_version()
    {
        await _store.InitializeAsync();

        Assert.True(File.Exists(_store.DatabasePath));

        await using SqliteConnection connection = new($"Data Source={_store.DatabasePath};Pooling=false");
        await connection.OpenAsync();

        Assert.Equal("wal", await ScalarAsync(connection, "PRAGMA journal_mode;"));
        Assert.Equal("1", await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal("0", await ScalarAsync(connection, "SELECT COUNT(*) FROM frames;"));
        Assert.Equal("0", await ScalarAsync(connection, "SELECT COUNT(*) FROM wake_sessions;"));
    }

    [Fact]
    public async Task Insert_and_query_return_frames_by_kind_after_cursor()
    {
        await _store.InitializeAsync();
        long first = await _store.InsertAsync("wake", "2026-11-18T10:00:00+00:00", TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow), 1, """{"score":0.5}""");
        long second = await _store.InsertAsync("wake", "2026-11-18T10:01:00+00:00", TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow), 2, """{"score":0.8}""");
        await _store.InsertAsync("audio", "2026-11-18T10:02:00+00:00", TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow), null, """{"ms":120}""");

        IReadOnlyList<TelemetryFrame> wake = await _store.QueryAsync("wake", 0, 10);
        Assert.Equal(2, wake.Count);
        Assert.Equal(first, wake[0].Id);
        Assert.Equal(second, wake[1].Id);
        Assert.Equal(1, wake[0].Seq);
        Assert.Equal(0.5, wake[0].Payload["score"]!.GetValue<double>());

        IReadOnlyList<TelemetryFrame> afterCursor = await _store.QueryAsync("wake", first, 10);
        Assert.Single(afterCursor);
        Assert.Equal(second, afterCursor[0].Id);

        IReadOnlyList<TelemetryFrame> one = await _store.QueryAsync("wake", 0, 1);
        Assert.Single(one);
        Assert.Equal(3, await _store.CountFramesAsync());
    }

    [Fact]
    public async Task Prune_removes_only_frames_older_than_cutoff()
    {
        await _store.InitializeAsync();
        await _store.InsertAsync("wake", "2026-11-01T00:00:00+00:00", "2026-11-01T00:00:00.0000000+00:00", null, "{}");
        await _store.InsertAsync("wake", "2026-11-18T00:00:00+00:00", TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow), null, "{}");

        int removed = await _store.PruneAsync(DateTimeOffset.UtcNow.AddDays(-7));

        Assert.Equal(1, removed);
        Assert.Equal(1, await _store.CountFramesAsync());
    }

    [Fact]
    public async Task Wake_sessions_are_inserted_updated_and_listed()
    {
        await _store.InitializeAsync();
        long id = await _store.InsertWakeSessionAsync(
            DateTimeOffset.Parse("2026-11-18T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-11-18T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture),
            0.6,
            1);
        await _store.UpdateWakeSessionAsync(
            id,
            DateTimeOffset.Parse("2026-11-18T10:03:00+00:00", System.Globalization.CultureInfo.InvariantCulture),
            0.9,
            2);

        WakeSession? latest = await _store.GetLatestWakeSessionAsync();
        Assert.NotNull(latest);
        Assert.Equal(0.9, latest!.BestScore);
        Assert.Equal(2, latest.FramesCount);

        IReadOnlyList<WakeSession> all = await _store.ListWakeSessionsAsync();
        Assert.Single(all);
        Assert.Equal(DateTimeOffset.Parse("2026-11-18T10:03:00+00:00", System.Globalization.CultureInfo.InvariantCulture), all[0].EndedAt);
    }

    [Fact]
    public async Task Startup_service_prunes_frames_older_than_retention_without_requests()
    {
        await _store.InitializeAsync();
        long frameId = await _store.InsertAsync(
            "wake",
            "2026-11-10T10:00:00+00:00",
            TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow),
            1,
            """{"score":0.5}""");

        // Кадр старше ретенции: received_at сдвигаем на 8 дней назад, как будто он лежит
        // в БД с прошлого запуска.
        await using (SqliteConnection connection = new($"Data Source={_store.DatabasePath};Pooling=false"))
        {
            await connection.OpenAsync();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE frames SET received_at = $old WHERE id = $id;";
            command.Parameters.AddWithValue("$old", TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow.AddDays(-8)));
            command.Parameters.AddWithValue("$id", frameId);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(1, await _store.CountFramesAsync());

        // Стартуем хост модуля: MapEndpoints вызывается при запуске и делает prune до запросов.
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        new AhModule(_options).ConfigureServices(builder.Services);
        await using WebApplication app = builder.Build();
        new AhModule(_options).MapEndpoints(app);

        Assert.Equal(0, await app.Services.GetRequiredService<TelemetryStore>().CountFramesAsync());
    }

    private static async Task<string> ScalarAsync(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = await command.ExecuteScalarAsync();
        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
