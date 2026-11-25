using Kouki.Kagedama.Contracts.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// Приоритеты резолва каталога данных модуля (task-95, N5): новое env-имя модуля →
/// legacy <c>Kouki__TelemetryDirectory</c> (так его задаёт ядро) → <c>Kouki__DataRoot</c> →
/// каталог рядом с хостом.
/// </summary>
public sealed class TelemetryDirectoryResolutionTests : IDisposable
{
    private const string NewKey = TelemetryOptions.EnvironmentPrefix + "Directory";
    private const string LegacyKey = TelemetryOptions.LegacyDirectoryEnvironmentVariable;
    private const string DataRootKey = "Kouki__DataRoot";

    private readonly Dictionary<string, string?> _original = new(StringComparer.Ordinal);
    private readonly string _tempDirectory = TestPaths.CreateTempDirectory("dir-resolution");

    /// <summary>Новое имя модуля выигрывает у legacy и у <c>Kouki__DataRoot</c>.</summary>
    [Fact]
    public void New_module_setting_wins_over_legacy_and_data_root()
    {
        string newDirectory = Path.Combine(_tempDirectory, "new");
        string legacyDirectory = Path.Combine(_tempDirectory, "legacy");
        string dataRoot = Path.Combine(_tempDirectory, "root");
        SetEnvironment(newDirectory, legacyDirectory, dataRoot);

        TelemetryDirectoryResolution resolution = TelemetryOptions.ResolveDirectoryWithSource();

        Assert.Equal(Path.GetFullPath(newDirectory), resolution.Path);
        Assert.Equal(NewKey, resolution.Source);
    }

    /// <summary>Если новое имя пусто — берётся legacy-имя ядра.</summary>
    [Fact]
    public void Legacy_core_setting_is_used_when_module_setting_is_absent()
    {
        string legacyDirectory = Path.Combine(_tempDirectory, "legacy");
        SetEnvironment(null, legacyDirectory, Path.Combine(_tempDirectory, "root"));

        TelemetryDirectoryResolution resolution = TelemetryOptions.ResolveDirectoryWithSource();

        Assert.Equal(Path.GetFullPath(legacyDirectory), resolution.Path);
        Assert.Contains(LegacyKey, resolution.Source, StringComparison.Ordinal);
        Assert.Contains("legacy", resolution.Source, StringComparison.Ordinal);
    }

    /// <summary>Legacy-путь боевого вида (<c>/var/lib/kouki/telemetry</c>) принимается как есть.</summary>
    [Fact]
    public void Legacy_production_like_absolute_path_is_accepted()
    {
        string productionLike = Path.Combine(_tempDirectory, "var", "lib", "kouki", "telemetry");
        SetEnvironment(null, productionLike, null);

        TelemetryOptions options = TelemetryOptions.FromEnvironment();
        TelemetryDirectoryResolution resolution = TelemetryOptions.ResolveDirectoryWithSource();

        Assert.Equal(Path.GetFullPath(productionLike), options.Directory);
        Assert.Equal(Path.GetFullPath(productionLike), resolution.Path);
        Assert.Contains(LegacyKey, resolution.Source, StringComparison.Ordinal);
    }

    /// <summary>Ни одного имени каталога — фолбэк на <c>&lt;Kouki__DataRoot&gt;/telemetry</c>.</summary>
    [Fact]
    public void Data_root_fallback_is_used_when_no_directory_setting_exists()
    {
        string dataRoot = Path.Combine(_tempDirectory, "data-root");
        SetEnvironment(null, null, dataRoot);

        TelemetryDirectoryResolution resolution = TelemetryOptions.ResolveDirectoryWithSource();

        Assert.Equal(Path.GetFullPath(Path.Combine(dataRoot, "telemetry")), resolution.Path);
        Assert.Contains(DataRootKey, resolution.Source, StringComparison.Ordinal);
    }

    /// <summary>
    /// Совсем без окружения — каталог рядом с хостом
    /// (<c>AppContext.BaseDirectory/../data/telemetry</c>).
    /// </summary>
    [Fact]
    public void Host_directory_fallback_is_used_without_any_environment()
    {
        SetEnvironment(null, null, null);

        TelemetryDirectoryResolution resolution = TelemetryOptions.ResolveDirectoryWithSource();

        Assert.Equal(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data", "telemetry")),
            resolution.Path);
        Assert.Contains("AppContext.BaseDirectory", resolution.Source, StringComparison.Ordinal);
    }

    /// <summary><see cref="TelemetryOptions.FromEnvironment"/> берёт каталог из той же цепочки.</summary>
    [Fact]
    public void From_environment_uses_the_same_chain()
    {
        string newDirectory = Path.Combine(_tempDirectory, "new");
        SetEnvironment(newDirectory, Path.Combine(_tempDirectory, "legacy"), Path.Combine(_tempDirectory, "root"));

        TelemetryOptions options = TelemetryOptions.FromEnvironment();

        Assert.Equal(Path.GetFullPath(newDirectory), options.Directory);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(newDirectory, "wake-telemetry.sqlite")),
            options.ResolveWakeDatabasePath());
    }

    /// <summary>Старт модуля пишет в лог выбранный каталог и источник значения.</summary>
    [Fact]
    public async Task Startup_logs_directory_and_source()
    {
        string directory = Path.Combine(_tempDirectory, "logged");
        SetEnvironment(null, null, null);
        TelemetryOptions options = TestPaths.Options(directory);
        CapturingLoggerProvider provider = new();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.Logging.AddProvider(provider);
        AhModule module = new(options);
        module.ConfigureServices(builder.Services);
        await using WebApplication app = builder.Build();

        // Хост (T146 П2) стартует IModuleLifecycle до маппинга маршрутов — повторяем этот порядок.
        foreach (IModuleLifecycle lifecycle in app.Services.GetServices<IModuleLifecycle>())
        {
            await lifecycle.StartAsync(CancellationToken.None);
        }

        module.MapEndpoints(app);

        string message = Assert.Single(provider.Messages.Where(m => m.Contains("каталог данных:", StringComparison.Ordinal)));
        Assert.Contains("каталог данных:", message, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(directory), message, StringComparison.Ordinal);
        Assert.Contains("источник:", message, StringComparison.Ordinal);

        foreach (IModuleLifecycle lifecycle in app.Services.GetServices<IModuleLifecycle>())
        {
            await lifecycle.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Восстанавливает переменные окружения и удаляет временный каталог.</summary>
    public void Dispose()
    {
        foreach ((string name, string? value) in _original)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // временный каталог мог остаться занятым — не валим тест из-за уборки
        }
    }

    private void SetEnvironment(string? newDirectory, string? legacyDirectory, string? dataRoot)
    {
        SetVariable(NewKey, newDirectory);
        SetVariable(LegacyKey, legacyDirectory);
        SetVariable(DataRootKey, dataRoot);
    }

    private void SetVariable(string name, string? value)
    {
        if (!_original.ContainsKey(name))
        {
            _original[name] = Environment.GetEnvironmentVariable(name);
        }

        Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                string message = formatter(state, exception);
                if (!message.Contains("каталог данных", StringComparison.Ordinal))
                {
                    return;
                }

                lock (owner._messages)
                {
                    owner._messages.Add(message);
                }
            }
        }
    }
}
