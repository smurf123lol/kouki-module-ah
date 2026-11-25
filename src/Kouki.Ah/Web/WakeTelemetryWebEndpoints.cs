using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Kouki.Kagedama.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Kouki.Ah.Web;

/// <summary>
/// HTTP-эндпоинты wake-телеметрии модуля (T145 П2): приём батчей со станции, очередь ручного
/// аудита, стриминг аудио, классификация и статистика — маршруты и коды 1:1 с ядром.
/// </summary>
/// <remarks>
/// Страница аудита <c>/telemetry/review</c> и её ассеты (<c>review.css</c>/<c>review.js</c>)
/// упакованы в сборку модуля ресурсами и отдаются эндпоинтами: так они переезжают вместе с
/// модулем и не зависят от того, копирует ли stage <c>wwwroot</c>.
/// </remarks>
public static class WakeTelemetryWebEndpoints
{
    /// <summary>Предел размера multipart-тела запроса батча: 16 МБ.</summary>
    private static readonly FormOptions DefaultFormOptions = new()
    {
        MultipartBodyLengthLimit = 16 * 1024 * 1024,
    };

    /// <summary>CSS страницы аудита из ресурсов сборки.</summary>
    private static readonly Lazy<byte[]> ReviewCss = new(() => ReadAsset("review.css"));

    /// <summary>JS страницы аудита из ресурсов сборки.</summary>
    private static readonly Lazy<byte[]> ReviewJs = new(() => ReadAsset("review.js"));

    /// <summary>
    /// Регистрирует эндпоинты wake-телеметрии: <c>/api/v1/telemetry/*</c> и страницу аудита
    /// <c>/telemetry/review</c> с ассетами.
    /// </summary>
    /// <param name="endpoints">Построитель эндпоинтов.</param>
    /// <returns>Тот же построитель.</returns>
    public static IEndpointRouteBuilder MapWakeTelemetryApi(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder api = endpoints.MapGroup(string.Empty).RequireRateLimiting("api");

        // Приём батчей со станции (multipart/form-data: manifest + WAV/PCM-части).
        api.MapPost("/api/v1/telemetry/wake-samples/batch", BatchUploadAsync);

        // Очередь ручного аудита.
        api.MapGet("/api/v1/telemetry/review-queue", async (
            int? limit,
            IWakeTelemetryStore store,
            CancellationToken ct) =>
        {
            IReadOnlyList<WakeSampleRecord> samples = await store.GetReviewQueueAsync(limit ?? 50, ct);
            return Results.Ok(samples);
        });

        // Размеченные сэмплы по категории (T159 П4: данные для тренера wake-word).
        api.MapGet("/api/v1/telemetry/labeled", async (
            string? category,
            int? limit,
            int? offset,
            IWakeTelemetryStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                return Results.BadRequest(new
                {
                    error = "Поле 'category' обязательно (TP, CONFUSER, SPEECH_NEG, NOISE)",
                });
            }

            string label = category.Trim().ToUpperInvariant();
            if (label is not (WakeTelemetryLabel.Tp
                or WakeTelemetryLabel.Confuser
                or WakeTelemetryLabel.SpeechNeg
                or WakeTelemetryLabel.Noise))
            {
                return Results.BadRequest(new
                {
                    error = $"Неизвестная категория '{category}': допустимо TP, CONFUSER, SPEECH_NEG, NOISE",
                });
            }

            if (offset is < 0)
            {
                return Results.BadRequest(new { error = "Параметр 'offset' не может быть отрицательным" });
            }

            IReadOnlyList<WakeSampleRecord> samples = await store.GetLabeledSamplesAsync(
                label,
                Math.Clamp(limit ?? 50, 1, 200),
                offset ?? 0,
                ct);
            return Results.Ok(samples);
        });

        // Стриминг аудиофайла сэмпла (range-запросы поддерживаются: аудио в браузере).
        api.MapGet("/api/v1/telemetry/audio/{id}", async (
            string id,
            IWakeTelemetryStore store,
            WakeTelemetryStore wakeStore,
            CancellationToken ct) =>
        {
            WakeSampleRecord? sample = await store.GetSampleAsync(id, ct);
            if (sample is null)
            {
                return Results.NotFound(new { error = "Сэмпл не найден" });
            }

            string audioPath = ResolveAudioPath(id, sample.AudioPath, wakeStore.TelemetryDirectory);
            if (!File.Exists(audioPath))
            {
                return Results.NotFound(new { error = "Аудиофайл сэмпла не найден" });
            }

            // Самовосстановление: если файл лежал в другом подкаталоге, а сэмпл в очереди аудита — возвращаем в review_queue
            if (sample.Status == WakeTelemetryStatus.ReviewQueue)
            {
                string reviewQueuePath = Path.Combine(wakeStore.TelemetryDirectory, "review_queue", $"{id}.wav");
                if (!string.Equals(audioPath, reviewQueuePath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Move(audioPath, reviewQueuePath, overwrite: true);
                        audioPath = reviewQueuePath;
                    }
                    catch
                    {
                        // Не удалось переместить — отдаём аудио из текущего найденного расположения
                    }
                }
            }

            return Results.File(audioPath, "audio/wav", enableRangeProcessing: true);
        });

        // Классификация сэмпла (горячие клавиши 1, 2, 3, 4, Del).
        api.MapPost("/api/v1/telemetry/classify/{id}", async (
            string id,
            JsonElement body,
            IWakeTelemetryStore store,
            WakeTelemetryStore wakeStore,
            CancellationToken ct) =>
        {
            if (!body.TryGetProperty("label", out JsonElement labelProp)
                || string.IsNullOrWhiteSpace(labelProp.GetString()))
            {
                return Results.BadRequest(new
                {
                    error = "Поле 'label' обязательно (TP, CONFUSER, SPEECH_NEG, NOISE, DISCARD)",
                });
            }

            string label = labelProp.GetString()!.Trim().ToUpperInvariant();
            WakeSampleRecord? sample = await store.GetSampleAsync(id, ct);
            if (sample is null)
            {
                return Results.NotFound(new { error = "Сэмпл не найден" });
            }

            string subDir = label switch
            {
                WakeTelemetryLabel.Tp => "labeled/tp",
                WakeTelemetryLabel.Confuser => "labeled/confuser",
                WakeTelemetryLabel.SpeechNeg => "labeled/speech_neg",
                WakeTelemetryLabel.Noise => "labeled/noise",
                WakeTelemetryLabel.Discard => "discarded",
                _ => string.Empty,
            };

            if (string.IsNullOrEmpty(subDir))
            {
                return Results.BadRequest(new { error = $"Неизвестная метка: {label}" });
            }

            string targetDir = Path.Combine(wakeStore.TelemetryDirectory, subDir);
            Directory.CreateDirectory(targetDir);
            string targetPath = Path.Combine(targetDir, $"{id}.wav");

            string sourcePath = ResolveAudioPath(id, sample.AudioPath, wakeStore.TelemetryDirectory);
            if (File.Exists(sourcePath)
                && !string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(sourcePath, targetPath, overwrite: true);
            }

            string newStatus = label == WakeTelemetryLabel.Discard
                ? WakeTelemetryStatus.Discarded
                : WakeTelemetryStatus.Labeled;

            await store.ClassifySampleAsync(id, label, newStatus, targetPath, labeledBy: "auditor", ct);

            return Results.Ok(new { status = "ok", sample_id = id, label, new_status = newStatus });
        });

        // Отмена классификации (горячая клавиша Z).
        api.MapPost("/api/v1/telemetry/undo/{id}", async (
            string id,
            IWakeTelemetryStore store,
            WakeTelemetryStore wakeStore,
            CancellationToken ct) =>
        {
            WakeSampleRecord? sample = await store.GetSampleAsync(id, ct);
            if (sample is null)
            {
                return Results.NotFound(new { error = "Сэмпл не найден" });
            }

            string targetDir = Path.Combine(wakeStore.TelemetryDirectory, "review_queue");
            Directory.CreateDirectory(targetDir);
            string targetPath = Path.Combine(targetDir, $"{id}.wav");

            string sourcePath = ResolveAudioPath(id, sample.AudioPath, wakeStore.TelemetryDirectory);
            if (File.Exists(sourcePath)
                && !string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(sourcePath, targetPath, overwrite: true);
            }

            await store.UndoClassificationAsync(id, targetPath, ct);

            return Results.Ok(new { status = "ok", sample_id = id });
        });

        // Сводная статистика телеметрии.
        api.MapGet("/api/v1/telemetry/stats", async (
            IWakeTelemetryStore store,
            CancellationToken ct) =>
        {
            WakeTelemetryStats stats = await store.GetStatsAsync(ct);
            return Results.Ok(stats);
        });

        // Web UI аудита: страница и её ассеты вне /api (открыты без токена, как в ядре).
        endpoints.MapGet("/telemetry/review", () => Results.Content(
            ReviewDashboardHtml,
            "text/html; charset=utf-8"));

        endpoints.MapGet("/telemetry/review.css", (HttpContext context) =>
            StaticAsset(context, ReviewCss.Value, "text/css; charset=utf-8"));

        endpoints.MapGet("/telemetry/review.js", (HttpContext context) =>
            StaticAsset(context, ReviewJs.Value, "application/javascript; charset=utf-8"));

        return endpoints;
    }

    /// <summary>
    /// Принимает батч wake-телеметрии: часть <c>manifest</c> с JSON и WAV/PCM-части с аудио.
    /// </summary>
    private static async Task<IResult> BatchUploadAsync(
        HttpContext context,
        IWakeTelemetryStore store,
        WakeTelemetryStore wakeStore,
        Channel<string> vadChannel,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        ILogger logger = loggers.CreateLogger("Kouki.Ah.Batch");

        if (!context.Request.HasFormContentType)
        {
            return Results.BadRequest(new { error = "Ожидается multipart/form-data" });
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(DefaultFormOptions, ct);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "telemetry: ошибка чтения multipart-формы батча.");
            return Results.BadRequest(new { error = "Некорректный multipart/form-data" });
        }

        string manifestJson = form["manifest"].ToString();
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            return Results.BadRequest(new { error = "Отсутствует часть 'manifest'" });
        }

        WakeBatchManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<WakeBatchManifest>(manifestJson);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "telemetry: ошибка десериализации манифеста батча.");
            return Results.BadRequest(new { error = "Невалидный JSON манифеста" });
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.BatchId))
        {
            return Results.BadRequest(new { error = "Манифест пуст или отсутствует batch_id" });
        }

        string storagePath = wakeStore.TelemetryDirectory;
        string incomingDir = Path.Combine(storagePath, "incoming");
        string reviewDir = Path.Combine(storagePath, "review_queue");
        Directory.CreateDirectory(incomingDir);
        Directory.CreateDirectory(reviewDir);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<string> acceptedIds = [];
        List<string> rejectedIds = [];
        List<WakeSampleRecord> samplesToSave = [];

        foreach (WakeSampleManifestItem item in manifest.Samples)
        {
            if (string.IsNullOrWhiteSpace(item.SampleId) || string.IsNullOrWhiteSpace(item.PartName))
            {
                rejectedIds.Add(item.SampleId ?? "unknown");
                continue;
            }

            IFormFile? audioFile = form.Files[item.PartName];
            if (audioFile is null || audioFile.Length == 0)
            {
                rejectedIds.Add(item.SampleId);
                continue;
            }

            using MemoryStream buffer = new();
            await audioFile.CopyToAsync(buffer, ct);
            byte[] rawBytes = buffer.ToArray();

            // Станция может прислать чистый PCM без RIFF-заголовка — оборачиваем в WAV.
            byte[] wavBytes = rawBytes.Length >= 4
                && rawBytes[0] == 'R' && rawBytes[1] == 'I' && rawBytes[2] == 'F' && rawBytes[3] == 'F'
                    ? rawBytes
                    : WavHelper.WrapPcm16(
                        rawBytes,
                        item.SampleRate,
                        (short)item.Channels,
                        (short)item.BitsPerSample);

            string sha256 = Convert.ToHexStringLower(SHA256.HashData(wavBytes));
            string audioPath;
            string status;
            if (string.Equals(item.Trigger, "L2_TRIGGER", StringComparison.OrdinalIgnoreCase))
            {
                audioPath = Path.Combine(reviewDir, $"{item.SampleId}.wav");
                status = WakeTelemetryStatus.ReviewQueue;
            }
            else
            {
                audioPath = Path.Combine(incomingDir, $"{item.SampleId}.wav");
                status = WakeTelemetryStatus.Incoming;
            }

            await File.WriteAllBytesAsync(audioPath, wavBytes, ct);

            samplesToSave.Add(new WakeSampleRecord(
                SampleId: item.SampleId,
                BatchId: manifest.BatchId,
                StationId: manifest.StationId,
                TriggerType: item.Trigger,
                L1Score: item.L1Score,
                L2Score: item.L2Score,
                L1Threshold: item.L1Threshold,
                L2Threshold: item.L2Threshold,
                AgcGainDb: item.AgcGainDb,
                SnrEstDb: item.SnrEstDb,
                CapturedAtUnixMs: item.CapturedAtUnixMs,
                ReceivedAtUtc: now,
                SampleRate: item.SampleRate,
                PcmByteLength: wavBytes.Length - WavHelper.WavHeaderBytes,
                AudioPath: audioPath,
                Sha256: sha256,
                Status: status));

            acceptedIds.Add(item.SampleId);
        }

        WakeBatchRecord batchRecord = new(
            BatchId: manifest.BatchId,
            StationId: string.IsNullOrWhiteSpace(manifest.StationId) ? "station" : manifest.StationId,
            FlushReason: string.IsNullOrWhiteSpace(manifest.FlushReason) ? "wake_flush" : manifest.FlushReason,
            DroppedCount: manifest.DroppedSinceLastBatch,
            SampleCount: acceptedIds.Count,
            ReceivedAtUtc: now);

        await store.RecordBatchAsync(batchRecord, samplesToSave, ct);

        // Сэмплы, пришедшие не по L2-триггеру, отправляем в VAD-сортировку.
        foreach (WakeSampleRecord sample in samplesToSave)
        {
            if (sample.Status == WakeTelemetryStatus.Incoming)
            {
                vadChannel.Writer.TryWrite(sample.SampleId);
            }
        }

        logger.LogInformation(
            "telemetry: принят батч wake-телеметрии {BatchId} от {Station}: принято {Accepted}, отклонено {Rejected}.",
            batchRecord.BatchId,
            batchRecord.StationId,
            acceptedIds.Count,
            rejectedIds.Count);

        return Results.Ok(new
        {
            batch_id = batchRecord.BatchId,
            accepted_ids = acceptedIds,
            rejected_ids = rejectedIds,
            server_time_unix_ms = now.ToUnixTimeMilliseconds(),
        });
    }

    private static IResult StaticAsset(HttpContext context, byte[] content, string contentType)
    {
        context.Response.Headers.CacheControl = "no-cache";
        return Results.Bytes(content, contentType);
    }

    private static byte[] ReadAsset(string fileName)
    {
        Assembly assembly = typeof(WakeTelemetryWebEndpoints).Assembly;
        string resourceName = $"Kouki.Ah.Web.Assets.{fileName}";
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"telemetry: в сборке модуля нет ресурса '{resourceName}'.");
        }

        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string ResolveAudioPath(string sampleId, string registeredPath, string telemetryDir)
    {
        if (File.Exists(registeredPath))
        {
            return registeredPath;
        }

        string fileName = $"{sampleId}.wav";
        string[] candidates = [
            Path.Combine(telemetryDir, "review_queue", fileName),
            Path.Combine(telemetryDir, "labeled", "noise", fileName),
            Path.Combine(telemetryDir, "labeled", "speech_neg", fileName),
            Path.Combine(telemetryDir, "labeled", "confuser", fileName),
            Path.Combine(telemetryDir, "labeled", "tp", fileName),
            Path.Combine(telemetryDir, "incoming", fileName),
            Path.Combine(telemetryDir, "discarded", fileName),
        ];

        return candidates.FirstOrDefault(File.Exists) ?? registeredPath;
    }

    private const string ReviewDashboardHtml = """
        <!DOCTYPE html>
        <html lang="ru">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>Kouki Wake Telemetry Review</title>
          <link rel="stylesheet" href="/telemetry/review.css">
        </head>
        <body>
          <div class="container">
            <header>
              <h1>Kouki Wake Telemetry Audit</h1>
              <div class="stats" id="stats">Загрузка статистики...</div>
            </header>

            <div id="content">
              <div class="card" id="card">
                <div class="meta-grid">
                  <div class="meta-item"><span class="meta-label">ID Сэмпла:</span><span id="m-id">-</span></div>
                  <div class="meta-item"><span class="meta-label">Станция:</span><span id="m-station">-</span></div>
                  <div class="meta-item"><span class="meta-label">Триггер:</span><span id="m-trigger">-</span></div>
                  <div class="meta-item"><span class="meta-label">Оценки (L1 / L2):</span><span id="m-scores">-</span></div>
                  <div class="meta-item"><span class="meta-label">Пороги (L1 / Combo):</span><span id="m-thresholds">-</span></div>
                  <div class="meta-item"><span class="meta-label">Время детекции:</span><span id="m-time">-</span></div>
                </div>

                <div class="audio-box">
                  <audio id="audio" controls autoplay></audio>
                </div>

                <div class="actions-bar">
                  <button type="button" class="btn-tp" data-action="classify" data-label="TP">[1] True Positive</button>
                  <button type="button" class="btn-confuser" data-action="classify" data-label="CONFUSER">[2] Confuser</button>
                  <button type="button" class="btn-speech" data-action="classify" data-label="SPEECH_NEG">[3] Speech Neg</button>
                  <button type="button" class="btn-noise" data-action="classify" data-label="NOISE">[4] Noise</button>
                  <button type="button" class="btn-del" data-action="classify" data-label="DISCARD">[Del] Discard</button>
                  <button type="button" class="btn-undo" data-action="undo">[Z] Отмена</button>
                </div>

                <div class="keys-hint">
                  <div class="keys-grid">
                    <div class="key-item"><kbd>Space</kbd> Play / Pause</div>
                    <div class="key-item"><kbd>1</kbd> True Positive («эй гин»)</div>
                    <div class="key-item"><kbd>2</kbd> Confuser («агин», «один»)</div>
                    <div class="key-item"><kbd>3</kbd> Speech Neg (разговор)</div>
                    <div class="key-item"><kbd>4</kbd> Noise (стук, хлопок)</div>
                    <div class="key-item"><kbd>Del</kbd> Отбросить сэмпл</div>
                    <div class="key-item"><kbd>Z</kbd> Отменить предыдущее</div>
                  </div>
                </div>
              </div>
            </div>
          </div>
          <script src="/telemetry/review.js" defer></script>
        </body>
        </html>
    """;
}
