using System.Globalization;
using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;

namespace Kouki.Ah;

/// <summary>
/// Провайдер хука <c>telemetry.wake.dataset</c> (T159 П4): снимок данных для тренировки wake-word.
/// </summary>
/// <remarks>
/// <para>
/// Append-лента кадров wake-телеметрии остаётся хуком <c>telemetry.wake</c> (T144/П3),
/// а этот хук — отдельный <see cref="HookMode.Snapshot"/>: имена не пересекаются.
/// </para>
/// <para>
/// Тело конверта: <c>{stats, byLabel, reviewQueueFirstId, lastLabeledAt}</c>, где
/// <c>stats</c> — счётчики по статусам, <c>byLabel</c> — счётчики по пяти ручным меткам
/// (нули включены), <c>reviewQueueFirstId</c> — верхний сэмпл очереди ревью,
/// <c>lastLabeledAt</c> — время последней ручной разметки (ISO 8601 или <c>null</c>).
/// <see cref="HookEnvelope.Seq"/> — хеш тела: снимок обязан менять seq при изменении данных
/// (правило T144).
/// </para>
/// </remarks>
public sealed class WakeDatasetHookProvider : IHookProvider
{
    /// <summary>Имя хука-снимка.</summary>
    public const string HookNameValue = "ah.wake.dataset";

    /// <summary>Время жизни снимка: данные меняются после разметки, 10 секунд достаточно.</summary>
    public const int HookTtlMsValue = 10_000;

    private readonly WakeTelemetryStore _store;
    private readonly TelemetryOptions _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>Создаёт провайдер снимка.</summary>
    /// <param name="store">Хранилище wake-телеметрии модуля.</param>
    /// <param name="options">Настройки модуля (максимальный <c>limit</c> хука).</param>
    /// <param name="timeProvider">Источник времени (для тестов).</param>
    public WakeDatasetHookProvider(
        WakeTelemetryStore store,
        TelemetryOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _store = store;
        _options = options;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public string HookName => HookNameValue;

    /// <inheritdoc />
    public async ValueTask<HookEnvelope> ReadAsync(HookQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        WakeTelemetryStats stats = await _store.GetStatsAsync(cancellationToken);
        string? reviewQueueFirstId = await _store.GetReviewQueueFirstIdAsync(cancellationToken);
        DateTimeOffset? lastLabeledAt = await _store.GetLastLabeledAtAsync(cancellationToken);

        JsonObject byLabel = new();
        foreach ((string label, int count) in stats.ByLabel)
        {
            byLabel[label] = count;
        }

        JsonObject statsJson = new()
        {
            ["totalSamples"] = stats.TotalSamples,
            ["incomingCount"] = stats.IncomingCount,
            ["autoNoiseCount"] = stats.AutoNoiseCount,
            ["reviewQueueCount"] = stats.ReviewQueueCount,
            ["labeledCount"] = stats.LabeledCount,
            ["discardedCount"] = stats.DiscardedCount,
        };

        JsonObject data = new()
        {
            ["stats"] = statsJson,
            ["byLabel"] = byLabel,
            ["reviewQueueFirstId"] = reviewQueueFirstId,
            ["lastLabeledAt"] = lastLabeledAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        };

        return new HookEnvelope(
            HookName,
            AhModule.ModuleId,
            AhModule.HookVersion,
            HookMode.Snapshot,
            _timeProvider.GetUtcNow(),
            Seq: ComputeSeq(data),
            NextCursor: null,
            HasMore: false,
            TtlMs: HookTtlMsValue,
            Data: data);
    }

    /// <summary>FNV-1a по телу снимка: seq меняется при любом изменении данных (T144).</summary>
    private static long ComputeSeq(JsonObject data)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong hash = offsetBasis;
        foreach (byte value in System.Text.Encoding.UTF8.GetBytes(data.ToJsonString()))
        {
            hash ^= value;
            hash *= prime;
        }

        return (long)(hash & 0x7FFF_FFFF_FFFF_FFFFUL);
    }
}
