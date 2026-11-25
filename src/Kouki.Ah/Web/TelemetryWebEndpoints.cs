using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Kouki.Ah.Web;

/// <summary>HTTP-эндпоинты модуля телеметрии.</summary>
public static class TelemetryWebEndpoints
{
    /// <summary>Регистрирует <c>POST /api/telemetry/frames</c> под хостовым токеном.</summary>
    /// <param name="endpoints">Построитель эндпоинтов.</param>
    /// <returns>Тот же построитель.</returns>
    public static IEndpointRouteBuilder MapTelemetryApi(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder api = endpoints.MapGroup(string.Empty).RequireRateLimiting("api");
        api.MapPost("/api/telemetry/frames", IngestAsync);
        return endpoints;
    }

    /// <summary>
    /// Принимает кадр телеметрии: <c>{kind, at?, seq?, payload}</c>.
    /// </summary>
    private static async Task<IResult> IngestAsync(
        HttpContext httpContext,
        TelemetryOptions options,
        TelemetryStore store,
        IEnumerable<IFrameResolver> resolvers,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        TelemetryFrameRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<TelemetryFrameRequest>(
                httpContext.Request.Body,
                TelemetryJson.Options,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            return InvalidFrame($"тело запроса не разбирается как кадр: {exception.Message}");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Kind))
        {
            return InvalidFrame("не задан kind.");
        }

        string kind = request.Kind.Trim();
        if (!options.Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return Results.Json(
                new
                {
                    error = new
                    {
                        code = "unknown_kind",
                        message = $"Неизвестный kind '{kind}': модуль принимает только {string.Join(", ", options.Kinds)}.",
                        allowed = options.Kinds,
                    },
                },
                TelemetryJson.Options,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        if (request.Payload is null)
        {
            return InvalidFrame("не задан payload (ожидается JSON-объект).");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string at = string.IsNullOrWhiteSpace(request.At)
            ? TelemetryFrame.FormatTimestamp(now)
            : request.At.Trim();

        if (!DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            return InvalidFrame($"at не разбирается как дата-время: '{at}'.");
        }

        string receivedAt = TelemetryFrame.FormatTimestamp(now);
        long id = await store.InsertAsync(
            kind,
            at,
            receivedAt,
            request.Seq,
            request.Payload.ToJsonString(TelemetryJson.Options),
            cancellationToken);

        await store.PruneAsync(now.AddDays(-options.RetentionDays), cancellationToken);

        TelemetryFrame frame = new(id, kind, at, receivedAt, request.Seq, request.Payload);
        int resolved = 0;

        // Кадр уже сохранён: упавший резолвер не должен превращать приём в 500 —
        // ошибка изолируется и логируется, остальные резолверы продолжают работу.
        ILogger resolverLogger = loggers.CreateLogger("Kouki.Ah.Resolvers");
        foreach (IFrameResolver resolver in resolvers)
        {
            try
            {
                resolved += await resolver.ResolveAsync([frame], cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                resolverLogger.LogError(
                    exception,
                    "telemetry: резолвер '{Resolver}' упал на кадре {FrameId} (kind '{Kind}'); кадр сохранён.",
                    resolver.Name,
                    id,
                    kind);
            }
        }

        return Results.Json(
            new { id, kind, at, receivedAt, resolved },
            TelemetryJson.Options,
            statusCode: StatusCodes.Status201Created);
    }

    private static IResult InvalidFrame(string message)
        => Results.Json(
            new { error = new { code = "invalid_frame", message } },
            TelemetryJson.Options,
            statusCode: StatusCodes.Status400BadRequest);
}

/// <summary>Тело приёма кадра: <c>{kind, at?, seq?, payload}</c>.</summary>
/// <param name="Kind">Вид кадра.</param>
/// <param name="At">Момент события; по умолчанию — сейчас.</param>
/// <param name="Seq">Порядковый номер источника.</param>
/// <param name="Payload">Тело кадра.</param>
public sealed record TelemetryFrameRequest(string? Kind, string? At, long? Seq, JsonObject? Payload);

/// <summary>Единые настройки JSON модуля: camelCase, как у остальных хостов.</summary>
public static class TelemetryJson
{
    /// <summary>Настройки сериализации.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
