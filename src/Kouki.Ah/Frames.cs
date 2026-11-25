using System.Globalization;
using System.Text.Json.Nodes;

namespace Kouki.Ah;

/// <summary>
/// Кадр телеметрии в собственной БД модуля.
/// </summary>
/// <remarks>
/// <c>frames</c> — транзитный буфер на 7 дней, а не место для записи: то, что нужно
/// хранить, резолверы переносят в свои durable-таблицы. <see cref="Payload"/> — свободный
/// JSON, предметные правила модуля; ядро тела хука не знает.
/// </remarks>
/// <param name="Id">Монотонный идентификатор кадра (курсор хука).</param>
/// <param name="Kind">Вид кадра: <c>wake</c>, <c>audio</c>, <c>health</c>…</param>
/// <param name="At">Момент события по данным источника, ISO-8601.</param>
/// <param name="ReceivedAt">Момент приёма модулем, ISO-8601 (по нему идёт ретенция).</param>
/// <param name="Seq">Необязательный порядковый номер от источника.</param>
/// <param name="Payload">Тело кадра (свободный JSON-объект).</param>
public sealed record TelemetryFrame(
    long Id,
    string Kind,
    string At,
    string ReceivedAt,
    long? Seq,
    JsonObject Payload)
{
    /// <summary>Разбирает ISO-8601 время кадра.</summary>
    /// <param name="value">Строка времени.</param>
    /// <returns>Момент времени.</returns>
    /// <exception cref="FormatException">Строка не разбирается как дата-время.</exception>
    public static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : throw new FormatException($"Не разбирается дата-время: '{value}'.");

    /// <summary>Форматирует время для хранения: UTC, ISO-8601 (<c>O</c>).</summary>
    /// <param name="value">Момент времени.</param>
    /// <returns>Строка времени.</returns>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

/// <summary>Агрегированная wake-сессия — durable-данные, которые не prune'ятся.</summary>
/// <param name="Id">Идентификатор сессии.</param>
/// <param name="StartedAt">Начало сессии.</param>
/// <param name="EndedAt">Конец сессии (по последнему кадру).</param>
/// <param name="BestScore">Лучший score среди кадров сессии.</param>
/// <param name="FramesCount">Сколько кадров вошло в сессию.</param>
public sealed record WakeSession(
    long Id,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    double BestScore,
    int FramesCount);

/// <summary>
/// Резолвер кадров: переносит нужные данные из транзитного буфера в собственный durable-стор.
/// </summary>
/// <remarks>
/// Точка расширения модуля: резолвер регистрируется в DI (<c>ConfigureServices</c>) как
/// <see cref="IFrameResolver"/>; модуль вызывает все зарегистрированные резолверы после
/// вставки кадра. Ошибка резолвера не должна ронять приём — кадр уже сохранён.
/// </remarks>
public interface IFrameResolver
{
    /// <summary>Имя резолвера (для логов и тестов).</summary>
    string Name { get; }

    /// <summary>Обрабатывает пачку новых кадров.</summary>
    /// <param name="frames">Кадры, вставленные с прошлого вызова.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сколько сессий/записей обновлено.</returns>
    ValueTask<int> ResolveAsync(IReadOnlyList<TelemetryFrame> frames, CancellationToken cancellationToken);
}
