using Kouki.Kagedama.Contracts.Modules;
using Microsoft.Extensions.Logging;

namespace Kouki.Ah;

/// <summary>
/// Жизненный цикл модуля телеметрии (T145 П3): при старте инициализирует обе БД модуля,
/// выполняет однократный read-only импорт wake-данных из <c>kouki.sqlite</c>, первый прогон
/// ретенции и запускает периодическую ретенцию; при остановке отменяет таймер и ждёт его.
/// </summary>
/// <remarks>
/// <para>
/// Регистрируется первым среди <see cref="IModuleLifecycle"/> модуля: загрузчик стартует
/// реализации в порядке регистрации, поэтому БД гарантированно готовы до <see cref="WakeVadWorker"/>
/// и до первых запросов, а остановка идёт в обратном порядке. В <c>MapEndpoints</c> БД
/// не трогаются: маппинг только объявляет маршруты.
/// </para>
/// <para>
/// Периодичность ретенции — <see cref="TelemetryOptions.RetentionIntervalHours"/> (по умолчанию
/// 24 ч); первый прогон делает <see cref="StartAsync"/>, дальше — таймер. Поведение удаления не
/// меняется: <see cref="WakeTelemetryStore.PruneAsync(CancellationToken)"/> удаляет батчи и
/// <c>DISCARDED</c>/<c>LABELED</c>-сэмплы старше срока с их аудио внутри каталога модуля,
/// <c>INCOMING</c>/<c>REVIEW_QUEUE</c> не трогает, маркер <c>retention:last_run</c> пишет store.
/// </para>
/// </remarks>
public sealed class TelemetryLifecycle : IModuleLifecycle
{
    private readonly TelemetryStore _store;
    private readonly WakeTelemetryStore _wakeStore;
    private readonly TelemetryOptions _options;
    private readonly ILogger<TelemetryLifecycle> _logger;
    private readonly TimeSpan _retentionInterval;
    private readonly object _gate = new();

    private CancellationTokenSource? _retentionCancellation;
    private Task? _retentionLoop;

    /// <summary>Создаёт жизненный цикл модуля.</summary>
    /// <param name="store">БД модуля с транзитными кадрами.</param>
    /// <param name="wakeStore">БД wake-телеметрии.</param>
    /// <param name="options">Настройки модуля.</param>
    /// <param name="logger">Логгер.</param>
    /// <param name="retentionInterval">
    /// Интервал периодической ретенции; <c>null</c> — из
    /// <see cref="TelemetryOptions.RetentionIntervalHours"/>. Параметр нужен тестам.
    /// </param>
    public TelemetryLifecycle(
        TelemetryStore store,
        WakeTelemetryStore wakeStore,
        TelemetryOptions options,
        ILogger<TelemetryLifecycle> logger,
        TimeSpan? retentionInterval = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(wakeStore);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _wakeStore = wakeStore;
        _options = options;
        _logger = logger;
        _retentionInterval = retentionInterval ?? TimeSpan.FromHours(options.RetentionIntervalHours);
        if (_retentionInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retentionInterval),
                "Интервал периодической ретенции wake-данных должен быть больше нуля.");
        }
    }

    /// <summary>Интервал периодической ретенции wake-данных.</summary>
    public TimeSpan RetentionInterval => _retentionInterval;

    /// <summary>Запущен ли таймер периодической ретенции.</summary>
    public bool IsRetentionRunning
    {
        get
        {
            lock (_gate)
            {
                return _retentionLoop is not null;
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_retentionLoop is not null)
            {
                return Task.CompletedTask;
            }
        }

        LogDataDirectory();
        InitializeFramesStore();
        if (!InitializeWakeStore())
        {
            return Task.CompletedTask;
        }

        ImportFromCoreDatabase();
        PruneWakeData("при старте");
        StartRetention();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? loop;
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            (loop, cancellation) = (_retentionLoop, _retentionCancellation);
            _retentionLoop = null;
            _retentionCancellation = null;
        }

        if (loop is null || cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellation.Dispose();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Таймаут остановки хоста: не держим его, цикл доберёт отмену сам.
            _ = loop.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "telemetry: цикл ретенции wake-данных завершился с ошибкой.");
            cancellation.Dispose();
        }
    }

    private void LogDataDirectory()
    {
        TelemetryDirectoryResolution resolution = TelemetryOptions.ResolveDirectoryWithSource();
        string source = string.Equals(
            Path.GetFullPath(_options.Directory),
            resolution.Path,
            StringComparison.Ordinal)
            ? resolution.Source
            : "настройки модуля";
        _logger.LogInformation(
            "telemetry: каталог данных: {Directory} (источник: {Source}).",
            _options.Directory,
            source);
    }

    private void InitializeFramesStore()
    {
        try
        {
            _store.InitializeAsync().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "telemetry: не удалось инициализировать БД модуля при старте.");
        }
    }

    private bool InitializeWakeStore()
    {
        try
        {
            _wakeStore.InitializeAsync().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "telemetry: не удалось инициализировать БД wake-телеметрии при старте.");
            return false;
        }
    }

    private void ImportFromCoreDatabase()
    {
        try
        {
            WakeImportResult import = _wakeStore
                .ImportFromAsync(_options.SourceDatabasePath)
                .GetAwaiter()
                .GetResult();
            if (import.Skipped)
            {
                _logger.LogWarning("telemetry: import: skipped ({Reason})", import.Reason);
            }
            else
            {
                _logger.LogInformation(
                    "telemetry: импортировано {Batches} батчей / {Samples} сэмплов wake-данных из kouki.sqlite.",
                    import.Batches,
                    import.Samples);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "telemetry: импорт wake-данных из kouki.sqlite не удался — повтор при следующем старте.");
        }
    }

    private void PruneWakeData(string scope)
    {
        try
        {
            WakePruneResult prune = _wakeStore.PruneAsync().GetAwaiter().GetResult();
            if (prune.Batches > 0 || prune.Samples > 0 || prune.AudioFiles > 0)
            {
                _logger.LogInformation(
                    "telemetry: ретенция wake-данных ({Scope}): удалено {Batches} батчей, {Samples} сэмплов, {Files} файлов.",
                    scope,
                    prune.Batches,
                    prune.Samples,
                    prune.AudioFiles);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "telemetry: ретенция wake-данных ({Scope}) не удалась — повтор при следующем прогоне.",
                scope);
        }
    }

    private void StartRetention()
    {
        lock (_gate)
        {
            if (_retentionLoop is not null)
            {
                return;
            }

            _retentionCancellation = new CancellationTokenSource();
            _retentionLoop = Task.Run(
                () => RetentionLoopAsync(_retentionCancellation.Token),
                CancellationToken.None);
        }

        _logger.LogInformation(
            "telemetry: периодическая ретенция wake-данных запущена (интервал: {Hours} ч).",
            _retentionInterval.TotalHours);
    }

    private async Task RetentionLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_retentionInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            PruneWakeData("по таймеру");
        }
    }
}
