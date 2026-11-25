using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kouki.Ah.Commands;
using Kouki.Ah.Web;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Mugura.DependencyInjection;
using Kouki.PluginHost;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kouki.Ah;

/// <summary>
/// Модуль журналов и телеметрии (Ah): приём и хранение кадров (<c>telemetry.sqlite</c>),
/// wake-телеметрия (<c>wake-telemetry.sqlite</c>), журнал классификаций и действий, аудит,
/// разметка датасета и хуки <c>ah.*</c>.
/// </summary>
public sealed class AhModule : IKoukiWebModule, IHookModule
{
    /// <summary>Идентификатор модуля.</summary>
    public const string ModuleId = "ah";

    /// <summary>Версия модуля.</summary>
    public static readonly Version ModuleVersion = new(0, 1, 0);

    /// <summary>Версия тела хуков модуля.</summary>
    public const int HookVersion = 1;

    /// <summary>TTL кэша хуков модуля.</summary>
    public const int HookTtlMs = 5000;

    /// <summary>Максимальный кламп <c>limit</c> для хуков и MCP-инструмента.</summary>
    public const int HookMaxLimit = 200;

    private readonly TelemetryOptions _options;

    /// <summary>Создаёт модуль с настройками из окружения.</summary>
    public AhModule()
        : this(TelemetryOptions.FromEnvironment())
    {
    }

    /// <summary>Создаёт модуль с явными настройками (для тестов и стендов).</summary>
    /// <param name="options">Настройки модуля.</param>
    public AhModule(TelemetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public string Id => ModuleId;

    /// <inheritdoc />
    public Version Version => ModuleVersion;

    /// <inheritdoc />
    public int ApiVersion => KoukiModuleContract.Version;

    /// <inheritdoc />
    public IReadOnlyCollection<Assembly> CommandAssemblies => [typeof(TelemetryListHandler).Assembly];

    /// <inheritdoc />
    public IReadOnlyCollection<ModuleToolDescriptor> McpTools =>
    [
        new ModuleToolDescriptor(
            "kouki_telemetry",
            "Читает кадры телеметрии модуля (wake/audio/health) с курсором по id.",
            TelemetryInputSchema(),
            Command: "telemetry_list"),
        new ModuleToolDescriptor(
            "kouki_unresolved_classifications",
            "Показывает записи журнала, которые ждут ручного разбора (low confidence и ошибки).",
            ToolSchema(new[] { ("limit", "integer", "Сколько записей вернуть, по умолчанию 20, максимум 200.") }),
            Command: "mcp_unresolved_classifications"),
        new ModuleToolDescriptor(
            "kouki_task_history",
            "История действий по задаче: что распознали, какая команда исполнялась, что вернулось, сколько заняло.",
            ToolSchema(new[]
            {
                ("taskId", "string", "Идентификатор задачи (GUID)."),
                ("limit", "integer", "Сколько действий вернуть, по умолчанию 20, максимум 200."),
            }, required: "taskId"),
            Command: "mcp_task_history"),
        new ModuleToolDescriptor(
            "kouki_label_classification",
            "Помечает запись журнала правильным интентом — из этого набирается датасет для будущей модели.",
            ToolSchema(new[]
            {
                ("id", "string", "Идентификатор записи журнала (GUID)."),
                ("label", "string", "Правильный интент, например add_task."),
            }, required: "id, label"),
            Command: "mcp_label_classification"),
    ];

    /// <inheritdoc />
    public IReadOnlyList<HookDescriptor> Hooks =>
    [
        .. _options.Kinds.Select(kind => new HookDescriptor(
            $"ah.{kind}",
            ModuleId,
            HookVersion,
            HookMode.Append,
            _options.HookTtlMs,
            HookAuth.Host,
            [HookCallers.Host],
            DocsPath: $"hooks/ah.{kind}.md",
            MaxLimit: _options.HookMaxLimit)),
        new HookDescriptor(
            WakeDatasetHookProvider.HookNameValue,
            ModuleId,
            HookVersion,
            HookMode.Snapshot,
            WakeDatasetHookProvider.HookTtlMsValue,
            HookAuth.Host,
            [HookCallers.Host],
            DocsPath: "hooks/ah.wake.dataset.md",
            MaxLimit: _options.HookMaxLimit,
            InitContext: BuildWakeDatasetInitContext()),
        .. JournalHooks.Descriptors,
    ];

    private static JsonObject BuildWakeDatasetInitContext() => new()
    {
        ["title"] = "Датасет Wake-word",
        ["target"] = "dashboard",
        ["poll"] = true,
        ["size"] = "standard",
        ["card"] = new JsonObject
        {
            ["type"] = "AdaptiveCard",
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["version"] = "1.5",
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "TextBlock",
                    ["text"] = "Датасет Wake-word",
                    ["weight"] = "Bolder",
                    ["size"] = "Medium",
                },
                new JsonObject
                {
                    ["type"] = "FactSet",
                    ["facts"] = new JsonArray
                    {
                        new JsonObject { ["title"] = "Всего сэмплов:", ["value"] = "${stats.totalSamples}" },
                        new JsonObject { ["title"] = "Размечено:", ["value"] = "${stats.labeledCount}" },
                        new JsonObject { ["title"] = "В очереди ревью:", ["value"] = "${stats.reviewQueueCount}" },
                        new JsonObject { ["title"] = "Шум (auto):", ["value"] = "${stats.autoNoiseCount}" },
                    },
                },
                new JsonObject
                {
                    ["type"] = "Container",
                    ["$when"] = "${stats.reviewQueueCount > 0}",
                    ["style"] = "warning",
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "TextBlock",
                            ["text"] = "⚠ Ожидают разметки: ${stats.reviewQueueCount}",
                            ["weight"] = "Bolder",
                        },
                    },
                },
            },
            ["actions"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "Action.OpenUrl",
                    ["title"] = "Открыть разметку",
                    ["url"] = "/telemetry/review",
                },
            },
        },
    };

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(_options);
        services.TryAddSingleton<TelemetryStore>();
        services.TryAddSingleton<IFrameResolver, WakeSessionResolver>();

        services.TryAddSingleton(provider => new WakeTelemetryStore(
            _options,
            provider.GetService<ILogger<WakeTelemetryStore>>()));
        services.TryAddSingleton<IWakeTelemetryStore>(
            provider => provider.GetRequiredService<WakeTelemetryStore>());

        services.AddSingleton<IModuleLifecycle, TelemetryLifecycle>();

        services.TryAddSingleton(
            Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true }));
        services.AddSingleton<IModuleLifecycle, WakeVadWorker>();

        services.AddMugura(typeof(ListActionsHandler).Assembly);

        foreach (string kind in _options.Kinds)
        {
            string capturedKind = kind;
            services.AddSingleton<IHookProvider>(
                provider => new TelemetryHookProvider(provider.GetRequiredService<TelemetryStore>(), _options, capturedKind));
        }

        services.AddSingleton<IHookProvider>(
            provider => new WakeDatasetHookProvider(
                provider.GetRequiredService<WakeTelemetryStore>(),
                _options,
                provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IHookProvider, JournalAuditHookProvider>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapTelemetryApi();
        endpoints.MapWakeTelemetryApi();
        endpoints.MapJournalApi();
    }

    private JsonObject TelemetryInputSchema()
    {
        JsonObject properties = new()
        {
            ["kind"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Вид кадра; по умолчанию первый из настроенных (wake).",
            },
            ["since"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Курсор: отдавать кадры с id больше указанного (десятичное число).",
            },
            ["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = $"Сколько кадров вернуть (1..{_options.HookMaxLimit}).",
            },
        };

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
    }

    private static JsonObject ToolSchema((string Name, string Type, string Description)[] properties, string? required = null)
    {
        var props = new JsonObject();
        foreach ((string name, string type, string description) in properties)
        {
            props[name] = new JsonObject { ["type"] = type, ["description"] = description };
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["additionalProperties"] = false,
        };

        if (!string.IsNullOrWhiteSpace(required))
        {
            var names = new JsonArray();
            foreach (string name in required!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                names.Add(name);
            }

            schema["required"] = names;
        }

        return schema;
    }
}
