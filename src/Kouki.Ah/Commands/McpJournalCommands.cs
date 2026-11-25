using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Mugura.Attributes;
using Kouki.Mugura.Commands;
using Kouki.Mugura.Dispatcher;
using Kouki.Mugura.Handlers;
using Kouki.Shimi.Context;

namespace Kouki.Ah.Commands;

/// <summary>
/// Служебные команды MCP-инструментов модуля журнала.
/// </summary>
/// <remarks>
/// До T142 инструменты были встроенными в MCP-хост и сами готовили слоты команд:
/// у <c>kouki_unresolved_classifications</c> принудительно ставился <c>unresolved = true</c>,
/// у <c>kouki_task_history</c> проверялся GUID и лимит зажимался в 1…200, а ответ
/// оборачивался в <c>{taskId, count, actions}</c>; у <c>kouki_label_classification</c>
/// проверялся GUID записи. После выноса модуля это поведение живёт здесь, чтобы схемы
/// и ответы инструментов остались прежними.
/// </remarks>
/// <param name="Limit">Сколько записей вернуть, по умолчанию 20, максимум 200.</param>
public sealed record McpUnresolvedCommand(int? Limit = null) : ICommand;

/// <summary>Аргументы инструмента <c>kouki_task_history</c>.</summary>
/// <param name="TaskId">Идентификатор задачи (GUID).</param>
/// <param name="Limit">Сколько действий вернуть, по умолчанию 20, максимум 200.</param>
public sealed record McpTaskHistoryCommand(string? TaskId = null, int? Limit = null) : ICommand;

/// <summary>Аргументы инструмента <c>kouki_label_classification</c>.</summary>
/// <param name="Id">Идентификатор записи журнала (GUID).</param>
/// <param name="Label">Правильный интент.</param>
public sealed record McpLabelClassificationCommand(string? Id = null, string? Label = null) : ICommand;

/// <summary>Записи журнала, ждущие ручного разбора: всегда с <c>unresolved = true</c>.</summary>
[Command(
    "mcp_unresolved_classifications",
    Description = "Служебная команда MCP-инструмента kouki_unresolved_classifications.",
    Category = CommandCategory.Integration,
    RequiresConfirmation = false)]
[CommandSurface(CommandSurfaces.Mcp)]
public sealed class McpUnresolvedHandler(IRouter router, IContextRegistry contexts)
    : ICommandHandler<McpUnresolvedCommand>
{
    /// <inheritdoc />
    public Task<JsonNode> HandleAsync(
        McpUnresolvedCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        int limit = Math.Clamp(command.Limit ?? 20, 1, 200);
        var slots = new JsonObject
        {
            ["limit"] = limit,
            ["unresolved"] = true,
        };

        return router.RouteAsync("list_classifications", slots, contexts.GetDefaultContext(), cancellationToken);
    }
}

/// <summary>История действий по задаче: проверка GUID и форма ответа как у старого инструмента.</summary>
[Command(
    "mcp_task_history",
    Description = "Служебная команда MCP-инструмента kouki_task_history.",
    Category = CommandCategory.Integration,
    RequiresConfirmation = false)]
[CommandSurface(CommandSurfaces.Mcp)]
public sealed class McpTaskHistoryHandler(IRouter router, IContextRegistry contexts)
    : ICommandHandler<McpTaskHistoryCommand>
{
    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        McpTaskHistoryCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        string rawId = command.TaskId ?? string.Empty;
        if (!Guid.TryParse(rawId, out Guid taskId))
        {
            return new JsonObject { ["error"] = $"'{rawId}' — не идентификатор задачи." };
        }

        int limit = Math.Clamp(command.Limit ?? 20, 1, 200);
        JsonNode result = await router.RouteAsync(
            "list_actions",
            new JsonObject { ["taskId"] = taskId.ToString(), ["limit"] = limit },
            contexts.GetDefaultContext(),
            cancellationToken).ConfigureAwait(false);

        if (result is JsonObject payload && payload["actions"] is JsonArray actions)
        {
            return new JsonObject
            {
                ["taskId"] = taskId.ToString(),
                ["count"] = actions.Count,
                ["actions"] = actions.DeepClone(),
            };
        }

        return new JsonObject
        {
            ["taskId"] = taskId.ToString(),
            ["count"] = 0,
            ["actions"] = new JsonArray(),
        };
    }
}

/// <summary>Разметка записи журнала: проверка GUID записи как у старого инструмента.</summary>
[Command(
    "mcp_label_classification",
    Description = "Служебная команда MCP-инструмента kouki_label_classification.",
    Category = CommandCategory.Integration,
    RequiresConfirmation = false)]
[CommandSurface(CommandSurfaces.Mcp)]
public sealed class McpLabelClassificationHandler(IRouter router, IContextRegistry contexts)
    : ICommandHandler<McpLabelClassificationCommand>
{
    /// <inheritdoc />
    public Task<JsonNode> HandleAsync(
        McpLabelClassificationCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        string rawId = command.Id ?? string.Empty;
        string label = command.Label ?? string.Empty;

        if (!Guid.TryParse(rawId, out Guid id))
        {
            return Task.FromResult<JsonNode>(new JsonObject
            {
                ["labeled"] = false,
                ["error"] = $"'{rawId}' — не идентификатор записи.",
            });
        }

        // Пустую метку отбивает команда, а не хост: правило одно для HTTP и MCP.
        return router.RouteAsync(
            "label_classification",
            new JsonObject { ["id"] = id.ToString(), ["label"] = label },
            contexts.GetDefaultContext(),
            cancellationToken);
    }
}
