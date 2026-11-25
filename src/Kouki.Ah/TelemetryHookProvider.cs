using System.Globalization;
using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;

namespace Kouki.Ah;

/// <summary>
/// Провайдер хука <c>telemetry.&lt;kind&gt;</c>: отдаёт кадры вида лентой (append) по курсору.
/// </summary>
/// <remarks>
/// Дескрипторы объявляет модуль (<see cref="AhModule.Hooks"/>), провайдеры
/// регистрируются в DI по одному на вид. Тело конверта: <c>{kind, count, items}</c>,
/// где <c>items</c> — кадры <c>{id, kind, at, seq, payload}</c>; <c>nextCursor</c> — id
/// последнего кадра, по нему читатель двигается дальше.
/// </remarks>
public sealed class TelemetryHookProvider : IHookProvider
{
    /// <summary>Сколько кадров отдавать, если читатель не задал limit.</summary>
    public const int DefaultLimit = 50;

    private readonly TelemetryStore _store;
    private readonly TelemetryOptions _options;
    private readonly string _kind;

    /// <summary>Создаёт провайдер хука для одного вида кадров.</summary>
    /// <param name="store">Хранилище модуля.</param>
    /// <param name="options">Настройки модуля: TTL и максимальный <c>limit</c> хука.</param>
    /// <param name="kind">Вид кадра.</param>
    public TelemetryHookProvider(TelemetryStore store, TelemetryOptions options, string kind)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        _store = store;
        _options = options;
        _kind = kind;
    }

    /// <inheritdoc />
    public string HookName => $"ah.{_kind}";

    /// <inheritdoc />
    public async ValueTask<HookEnvelope> ReadAsync(HookQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        long since = ParseCursor(query.Cursor) ?? ParseCursor(query.Since) ?? 0L;
        int limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, _options.HookMaxLimit);

        // Читаем на кадр больше лимита: так HasMore честно означает «есть следующий кадр»,
        // а не «страница заполнена ровно под лимит».
        IReadOnlyList<TelemetryFrame> fetched = await _store.QueryAsync(_kind, since, limit + 1, cancellationToken);
        bool hasMore = fetched.Count > limit;
        IReadOnlyList<TelemetryFrame> frames = hasMore ? fetched.Take(limit).ToArray() : fetched;

        JsonArray items = new();
        foreach (TelemetryFrame frame in frames)
        {
            items.Add(new JsonObject
            {
                ["id"] = frame.Id,
                ["kind"] = frame.Kind,
                ["at"] = frame.At,
                ["seq"] = frame.Seq,
                ["payload"] = frame.Payload.DeepClone(),
            });
        }

        string? nextCursor = frames.Count > 0
            ? frames[^1].Id.ToString(CultureInfo.InvariantCulture)
            : query.Cursor ?? query.Since;

        JsonObject data = new()
        {
            ["kind"] = _kind,
            ["count"] = frames.Count,
            ["items"] = items,
        };

        return new HookEnvelope(
            HookName,
            AhModule.ModuleId,
            AhModule.HookVersion,
            HookMode.Append,
            DateTimeOffset.UtcNow,
            Seq: null,
            NextCursor: nextCursor,
            HasMore: hasMore,
            TtlMs: _options.HookTtlMs,
            Data: data);
    }

    private static long? ParseCursor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long cursor) || cursor < 0)
        {
            throw new HookException(
                HookErrorCodes.BadCursor,
                $"{nameof(TelemetryHookProvider)}: курсор '{value}' не разбирается как неотрицательное целое.");
        }

        return cursor;
    }
}
