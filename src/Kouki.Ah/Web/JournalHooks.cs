using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Kagedama.Transport;

namespace Kouki.Ah.Web;

/// <summary>
/// Хуки журнала (T144 П4): сводка разбора и последних действий для дашборда без предметных эндпоинтов.
/// </summary>
public static class JournalHooks
{
    /// <summary>Сводка журнала: неразмеченные записи и последние действия.</summary>
    public const string Audit = "ah.journal.audit";

    /// <summary>Дескрипторы хуков модуля.</summary>
    public static readonly IReadOnlyList<HookDescriptor> Descriptors = new[]
    {
        new HookDescriptor(
            Audit,
            "ah",
            1,
            HookMode.Snapshot,
            TtlMs: 10_000,
            HookAuth.Host,
            new[] { HookCallers.Host },
            DocsPath: "hooks/ah.journal.audit.md",
            MaxLimit: 200),
    };
}

/// <summary>
/// Отдаёт неразмеченные записи разбора и последние действия.
/// </summary>
public sealed class JournalAuditHookProvider(
    IClassificationJournal classifications,
    IActionLog actions) : IHookProvider
{
    /// <inheritdoc />
    public string HookName => JournalHooks.Audit;

    /// <inheritdoc />
    public async ValueTask<HookEnvelope> ReadAsync(HookQuery query, CancellationToken ct = default)
    {
        int limit = Math.Clamp(query.Limit ?? 50, 1, 200);

        IReadOnlyList<ClassificationEntry> unresolved = await classifications
            .ListAsync(limit, onlyUnresolved: true, taskId: null, ct)
            .ConfigureAwait(false);
        IReadOnlyList<ActionRecord> recentActions = await actions
            .ListAsync(limit)
            .ConfigureAwait(false);

        var unresolvedJson = new JsonArray();
        long seq = unresolved.Count;

        foreach (ClassificationEntry entry in unresolved)
        {
            unresolvedJson.Add(ApiMapping.ToJson(ApiMapping.ToDto(entry)));
            seq = unchecked((seq * 31) + entry.Id.GetHashCode());
        }

        var actionsJson = new JsonArray();
        foreach (ActionRecord record in recentActions)
        {
            actionsJson.Add(ApiMapping.ToJson(ApiMapping.ToDto(record)));
            seq = unchecked((seq * 31) + record.Id.GetHashCode());
        }

        var data = new JsonObject
        {
            ["unresolvedCount"] = unresolved.Count,
            ["actionsCount"] = recentActions.Count,
            ["unresolved"] = unresolvedJson,
            ["actions"] = actionsJson,
        };

        return new HookEnvelope(
            JournalHooks.Audit,
            "ah",
            1,
            HookMode.Snapshot,
            DateTimeOffset.UtcNow,
            Seq: seq,
            NextCursor: null,
            HasMore: false,
            TtlMs: 10_000,
            data);
    }
}
