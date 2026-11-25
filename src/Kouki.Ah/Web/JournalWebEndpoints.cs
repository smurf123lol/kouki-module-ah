using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Kouki.Kagedama.Contracts;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Kagedama.Transport;
using Kouki.Shimi.Context;
using Kouki.Shimi.ServiceAbstractions;
using Kouki.Yasabi;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MuguraRouter = Kouki.Mugura.Dispatcher.IRouter;
using Kouki.Ah.Commands;

namespace Kouki.Ah.Web;

/// <summary>Веб-эндпоинты модуля.</summary>
public static class JournalWebEndpoints
{
    private const string AudioNotFoundError = "Записи нет.";

    private const int AudioCacheSeconds = 3600;

    private const string LogCategory = "Kouki.Kagedama.Api.ApiEndpoints";

    /// <summary>Регистрирует HTTP-эндпоинты модуля.</summary>
    /// <param name="endpoints">Построитель эндпоинтов.</param>
    /// <returns>Тот же построитель.</returns>
    public static IEndpointRouteBuilder MapJournalApi(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder api = endpoints.MapGroup(string.Empty).RequireRateLimiting("api");

        api.MapGet("/api/actions", listActionsHandler);
        api.MapGet("/api/telemetry", telemetryHandler);
        api.MapGet("/api/classifications", listClassificationsHandler);
        api.MapGet("/api/audio/{id:guid}", classificationAudioHandler);
        api.MapPost("/api/classifications/{id:guid}/label", labelClassificationHandler);
        api.MapGet("/api/dataset", exportDatasetHandler);

        return endpoints;
    }

    /// <summary>
    /// Сводка телеметрии запросов к API за выбранное временное окно.
    /// </summary>
    private static async Task<IResult> telemetryHandler(
        HttpRequest request,
        [FromServices] MuguraRouter router,
        [FromServices] IContextRegistry contexts,
        CancellationToken cancellationToken)
    {
        string? rawHours = request.Query["hours"];
        int hours = ListTelemetryHandler.DefaultHours;
        if (!string.IsNullOrWhiteSpace(rawHours))
        {
            if (!int.TryParse(rawHours, out hours) || hours < ListTelemetryHandler.MinHours || hours > ListTelemetryHandler.MaxHours)
            {
                return Results.BadRequest(new { error = "hours: целое число от 1 до 168." });
            }
        }

        JsonNode? result = await router.RouteAsync(
            "list_telemetry",
            new JsonObject { ["hours"] = hours },
            contexts.GetDefaultContext(),
            cancellationToken);

        if (result is JsonObject obj && obj["error"] is JsonNode err && err.GetValueKind() == JsonValueKind.String)
        {
            return Results.BadRequest(new { error = err.GetValue<string>() });
        }

        return Results.Ok(result);
    }

    private static async Task<IResult> listActionsHandler(
        Guid? taskId,
        int? limit,
        string? q,
        [FromServices] MuguraRouter router,
        CancellationToken cancellationToken)
    {
        // Журнал действий читается командой: у HTTP и MCP одна выдача и одна проверка.
        int take = Math.Clamp(limit ?? ListActionsHandler.DefaultLimit, 1, ListActionsHandler.MaxLimit);

        var args = new JsonObject
        {
            ["taskId"] = taskId?.ToString(),
            ["limit"] = take,
        };
        if (!string.IsNullOrWhiteSpace(q))
        {
            args["query"] = q.Trim();
        }

        JsonNode? result = await router.RouteAsync(
            "list_actions",
            args,
            context: null,
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(ApiMapping.ToActionList(result));
    }

    private static async Task<IResult> listClassificationsHandler(
        Guid? taskId,
        int? limit,
        bool? unresolved,
        [FromServices] MuguraRouter router,
        CancellationToken cancellationToken)
    {
        int take = Math.Clamp(
            limit ?? ListClassificationsHandler.DefaultLimit,
            1,
            ListClassificationsHandler.MaxLimit);

        JsonNode? result = await router.RouteAsync(
            "list_classifications",
            new JsonObject
            {
                ["taskId"] = taskId?.ToString(),
                ["limit"] = take,
                ["unresolved"] = unresolved ?? false,
            },
            context: null,
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(ApiMapping.ToClassificationList(result));
    }

    /// <summary>
    /// Отдаёт сохранённую запись разговора (WAV) по идентификатору записи журнала.
    /// </summary>
    /// <remarks>
    /// Чтение мимо команды (инвариант 7): WAV — двоичные байты, через JSON-команды они не
    /// проходят. Путь берётся только из журнала, а не из запроса; файл обязан лежать внутри
    /// <c>AudioDirectory</c>, иначе ответ 404.
    /// </remarks>
    /// <param name="id">Запись журнала.</param>
    /// <param name="journal">Журнал: единственный источник пути к аудио.</param>
    /// <param name="settings">Настройки хоста: корень каталога аудио.</param>
    /// <param name="loggers">Фабрика логов: отказы видны в журнале сервера.</param>
    /// <param name="httpContext">Ответ: заголовок кэширования.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    private static async Task<IResult> classificationAudioHandler(
        Guid id,
        [FromServices] IClassificationJournal journal,
        [FromServices] IModuleHostSettings settings,
        [FromServices] ILoggerFactory loggers,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ClassificationEntry? entry = await journal.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (entry is null
            || string.IsNullOrWhiteSpace(entry.AudioPath)
            || string.IsNullOrWhiteSpace(settings.AudioDirectory))
        {
            return Results.NotFound(new { error = AudioNotFoundError });
        }

        string root = Path.GetFullPath(settings.AudioDirectory);
        string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        // Путь только из базы: сначала нормализуем его (это раскрывает «..») и проверяем,
        // что результат лежит внутри каталога аудио. Относительные пути не принимаем.
        string fullPath;
        try
        {
            if (!Path.IsPathFullyQualified(entry.AudioPath))
            {
                return Results.NotFound(new { error = AudioNotFoundError });
            }

            fullPath = Path.GetFullPath(entry.AudioPath);
        }
        catch (Exception)
        {
            return Results.NotFound(new { error = AudioNotFoundError });
        }

        if (!fullPath.StartsWith(rootPrefix, comparison))
        {
            // В базе мог остаться путь за пределы каталога аудио: не отдаём ни байта.
            ILogger logger = loggers.CreateLogger(LogCategory);
            logger.LogWarning(
                "Аудио записи {Id} не отдано: путь {AudioPath} вне каталога {AudioRoot}.",
                id,
                entry.AudioPath,
                root);

            return Results.NotFound(new { error = AudioNotFoundError });
        }

        // Защита от symlink-обхода: проверяем, куда реально указывает файл
        try
        {
            FileInfo fileInfo = new(fullPath);
            if (!fileInfo.Exists)
            {
                return Results.NotFound(new { error = AudioNotFoundError });
            }

            string finalTarget = fileInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? fullPath;
            string normalizedTarget = Path.GetFullPath(finalTarget);
            if (!normalizedTarget.StartsWith(rootPrefix, comparison))
            {
                ILogger logger = loggers.CreateLogger(LogCategory);
                logger.LogWarning(
                    "Аудио записи {Id} не отдано: symlink {AudioPath} указывает за пределы каталога аудио ({FinalTarget}).",
                    id,
                    entry.AudioPath,
                    normalizedTarget);

                return Results.NotFound(new { error = AudioNotFoundError });
            }
        }
        catch (Exception ex)
        {
            ILogger logger = loggers.CreateLogger(LogCategory);
            logger.LogWarning(ex, "Ошибка проверки пути аудио для записи {Id}.", id);
            return Results.NotFound(new { error = AudioNotFoundError });
        }

        // Защита от TOCTOU: файл мог быть удалён очисткой между проверкой и чтением
        byte[] wav;
        try
        {
            wav = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            ILogger logger = loggers.CreateLogger(LogCategory);
            logger.LogWarning(ex, "Аудио записи {Id} не удалось прочитать ({AudioPath}).", id, fullPath);
            return Results.NotFound(new { error = AudioNotFoundError });
        }

        httpContext.Response.Headers.CacheControl = $"private, max-age={AudioCacheSeconds}";
        return Results.File(wav, "audio/wav");
    }

    private static async Task<IResult> labelClassificationHandler(
        Guid id,
        LabelRequest request,
        [FromServices] MuguraRouter router,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return Results.BadRequest(new { error = "Тело запроса обязательно." });
        }

        JsonNode? result = await router.RouteAsync(
            "label_classification",
            new JsonObject { ["id"] = id.ToString(), ["label"] = request.Label },
            context: null,
            cancellationToken).ConfigureAwait(false);

        if (result is not JsonObject payload)
        {
            return Results.BadRequest(new { error = "Разметка не выполнена." });
        }

        if (payload["labeled"]?.GetValue<bool>() == true)
        {
            return Results.Ok(new { id, label = payload["label"]?.GetValue<string>() });
        }

        string error = payload["error"]?.GetValue<string>() ?? "Запись не найдена.";
        string reason = payload["reason"]?.GetValue<string>() ?? "not-found";

        return reason == "invalid"
            ? Results.BadRequest(new { error })
            : Results.NotFound(new { error });
    }

    /// <summary>
    /// Выгружает размеченные фразы в датасет (JSON Lines) — заготовка для обучения
    /// или для few-shot примеров модели.
    /// </summary>
    /// <param name="limit">Сколько записей брать.</param>
    /// <param name="router">Маршрутизатор команд: журнал читается командой, как и всё остальное.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    private static async Task<IResult> exportDatasetHandler(
        int? limit,
        [FromServices] MuguraRouter router,
        CancellationToken cancellationToken)
    {
        int take = Math.Clamp(limit ?? ExportDatasetHandler.DefaultLimit, 1, DatasetExport.MaxEntries);
        JsonNode? result = await router
            .RouteAsync("export_dataset", new JsonObject { ["limit"] = take }, context: null, cancellationToken)
            .ConfigureAwait(false);

        string jsonl = result?["jsonl"]?.GetValue<string>() ?? string.Empty;
        return Results.Text(jsonl, "application/x-jsonlines");
    }
}
