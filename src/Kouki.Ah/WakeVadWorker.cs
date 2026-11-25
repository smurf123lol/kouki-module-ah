using System.Threading.Channels;
using Kouki.Kagedama.Contracts;
using Kouki.Kagedama.Contracts.Modules;
using Microsoft.Extensions.Logging;

namespace Kouki.Ah;

/// <summary>
/// VAD-сортировщик wake-сэмплов модуля (T145 П2, перенос из ядра): читает id сэмплов из канала,
/// оценивает «речевость» аудио и раскладывает файлы по каталогам
/// <c>review_queue/</c> (речь) и <c>noise_auto/&lt;yyyy-MM-dd&gt;/</c> (шум).
/// </summary>
/// <remarks>
/// Модульный воркер — <see cref="IModuleLifecycle"/> (T146): загрузчик переносит реализацию в DI
/// хоста с ключом = id модуля, стартует после загрузки и останавливает в обратном порядке.
/// <see cref="Microsoft.Extensions.Hosting.IHostedService"/>/<c>BackgroundService</c> в модулях
/// запрещены (модуль уходит в failed с <c>hosted_service_forbidden</c>).
/// </remarks>
public sealed class WakeVadWorker : IModuleLifecycle
{
    /// <summary>Порог вероятности речи: выше — <c>REVIEW_QUEUE</c>, ниже — <c>AUTO_NOISE</c>.</summary>
    public const float SpeechThreshold = 0.35f;

    /// <summary>Сколько ждать нового id в канале, прежде чем разобрать накопившиеся <c>INCOMING</c>.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Сколько сэмплов подбирать при таймауте простоя канала.</summary>
    private const int PendingBatchLimit = 50;

    private readonly WakeTelemetryStore _store;
    private readonly Channel<string> _channel;
    private readonly ILogger<WakeVadWorker> _logger;
    private readonly string _baseStoragePath;
    private readonly object _gate = new();
    private CancellationTokenSource? _cancellation;
    private Task? _loop;

    /// <summary>Создаёт воркер VAD-сортировки.</summary>
    /// <param name="store">Хранилище wake-телеметрии модуля.</param>
    /// <param name="channel">Канал id сэмплов, ожидающих VAD (singleton модуля).</param>
    /// <param name="logger">Логгер модуля.</param>
    public WakeVadWorker(
        WakeTelemetryStore store,
        Channel<string> channel,
        ILogger<WakeVadWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _channel = channel;
        _logger = logger;
        _baseStoragePath = store.TelemetryDirectory;
    }

    /// <summary>Писатель канала: приём батчей кладёт сюда id сэмплов для VAD.</summary>
    public ChannelWriter<string> Writer => _channel.Writer;

    /// <summary>Запущен ли цикл воркера.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _loop is not null;
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_loop is not null)
            {
                return Task.CompletedTask;
            }

            _cancellation = new CancellationTokenSource();
            CancellationToken stoppingToken = _cancellation.Token;
            _loop = Task.Run(() => RunAsync(stoppingToken), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? loop;
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            loop = _loop;
            cancellation = _cancellation;
            _loop = null;
            _cancellation = null;
        }

        if (loop is null || cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            await loop.WaitAsync(cancellationToken);
            cancellation.Dispose();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Хост не дал времени на остановку: цикл доберёт отмену и освободит CTS сам.
            _ = loop.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "telemetry: цикл VAD-воркера завершился с ошибкой.");
            cancellation.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "telemetry: WakeVadWorker запущен (порог речи: {Threshold}).",
            SpeechThreshold);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using CancellationTokenSource readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    readTimeout.CancelAfter(IdleTimeout);
                    string sampleId = await _channel.Reader.ReadAsync(readTimeout.Token);
                    await ProcessSampleAsync(sampleId, stoppingToken);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Канал простаивает: подбираем сэмплы, оставшиеся в INCOMING после рестарта.
                    await ProcessPendingAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "telemetry: ошибка в цикле VAD-воркера.");
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
            }
        }
        finally
        {
            _logger.LogInformation("telemetry: WakeVadWorker остановлен.");
        }
    }

    private async Task ProcessPendingAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<WakeSampleRecord> pending =
            await _store.GetPendingVadSamplesAsync(PendingBatchLimit, cancellationToken);
        foreach (WakeSampleRecord sample in pending)
        {
            await ProcessSampleAsync(sample.SampleId, cancellationToken);
        }
    }

    private async Task ProcessSampleAsync(string sampleId, CancellationToken cancellationToken)
    {
        WakeSampleRecord? sample = await _store.GetSampleAsync(sampleId, cancellationToken);
        if (sample is null || sample.Status != WakeTelemetryStatus.Incoming)
        {
            return;
        }

        if (!File.Exists(sample.AudioPath))
        {
            _logger.LogWarning(
                "telemetry: аудиофайл сэмпла {SampleId} не найден по пути {Path}.",
                sample.SampleId,
                sample.AudioPath);
            return;
        }

        float speechProb = EvaluateSpeechProbability(sample.AudioPath);
        bool isSpeech = speechProb >= SpeechThreshold;
        string targetDir = isSpeech
            ? Path.Combine(_baseStoragePath, "review_queue")
            : Path.Combine(_baseStoragePath, "noise_auto", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"));
        string newStatus = isSpeech ? WakeTelemetryStatus.ReviewQueue : WakeTelemetryStatus.AutoNoise;

        Directory.CreateDirectory(targetDir);
        string newAudioPath = Path.Combine(targetDir, Path.GetFileName(sample.AudioPath));
        if (!string.Equals(sample.AudioPath, newAudioPath, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(sample.AudioPath, newAudioPath, overwrite: true);
        }

        await _store.UpdateVadResultAsync(sampleId, speechProb, newStatus, newAudioPath, cancellationToken);

        _logger.LogDebug(
            "telemetry: VAD-сортировка сэмпла {SampleId}: вероятность речи {Probability:F2} → {Status}.",
            sampleId,
            speechProb,
            newStatus);
    }

    /// <summary>
    /// Оценивает «речевость» WAV-файла (перенос из ядра без изменения поведения):
    /// RMS/пик/частота переходов через ноль, возвращает вероятность речи 0..1.
    /// </summary>
    /// <param name="wavFilePath">Путь к WAV-файлу (16 кГц, 16 бит, моно).</param>
    /// <returns>Вероятность речи: 0.05 — тишина, 0.85 — громкая речь, 0.50 — неопределённо.</returns>
    public float EvaluateSpeechProbability(string wavFilePath)
    {
        try
        {
            byte[] data = File.ReadAllBytes(wavFilePath);
            if (data.Length <= WavHelper.WavHeaderBytes)
            {
                return 0.0f;
            }

            int numSamples = (data.Length - WavHelper.WavHeaderBytes) / 2;
            if (numSamples == 0)
            {
                return 0.0f;
            }

            double sumSquares = 0;
            int peak = 0;
            int zeroCrossings = 0;
            int previous = 0;
            for (int i = 0; i < numSamples; i++)
            {
                int offset = WavHelper.WavHeaderBytes + (i * 2);
                short sample = (short)(data[offset] | (data[offset + 1] << 8));
                sumSquares += (double)sample * sample;
                int magnitude = Math.Abs((int)sample);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }

                if (i > 0 && ((previous >= 0 && sample < 0) || (previous < 0 && sample >= 0)))
                {
                    zeroCrossings++;
                }

                previous = sample;
            }

            double rms = Math.Sqrt(sumSquares / numSamples);
            if (peak < 400 || rms < 80)
            {
                return 0.05f;
            }

            double zcrRate = (double)zeroCrossings / numSamples;
            if (zcrRate > 0.45 && rms < 300)
            {
                return 0.15f;
            }

            if (rms >= 500 || peak >= 3000)
            {
                return 0.85f;
            }

            return 0.50f;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "telemetry: не удалось оценить речь в файле {Path}.", wavFilePath);
            return 0.50f;
        }
    }
}
