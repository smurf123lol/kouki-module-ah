using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Mugura.Attributes;
using Kouki.Mugura.Commands;
using Kouki.Mugura.Handlers;
using Kouki.Shimi.Context;

namespace Kouki.Ah.Commands;

/// <summary>
/// Служебная команда MCP-инструмента <c>kouki_telemetry</c>: чтение кадров модуля по курсору.
/// </summary>
/// <remarks>
/// В MCP-поверхности: инструмент <c>kouki_telemetry</c> указывает на эту команду. Аргументы
/// совпадают с прежним встроенным инструментом ядра: <c>kind?</c>, <c>since?</c>, <c>limit?</c>.
/// </remarks>
/// <param name="Kind">Вид кадра; по умолчанию первый из настроенных.</param>
/// <param name="Since">Курсор: отдавать кадры с id больше указанного.</param>
/// <param name="Limit">Сколько кадров вернуть.</param>
public sealed record TelemetryListCommand(string? Kind = null, string? Since = null, int? Limit = null) : ICommand
{
    /// <summary>Неизвестные аргументы — ошибка вызова, а не молчаливое игнорирование.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>Обработчик <c>telemetry_list</c>: <c>{kind,count,items}</c> с курсором по id кадра.</summary>
[Command(
    "telemetry_list",
    Description = "Читает кадры телеметрии модуля (wake/audio/health) по курсору (служебная команда MCP-инструмента kouki_telemetry).",
    Category = CommandCategory.Integration)]
[CommandSurface(CommandSurfaces.Mcp)]
public sealed class TelemetryListHandler(TelemetryStore store, TelemetryOptions options)
    : ICommandHandler<TelemetryListCommand>
{
    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        TelemetryListCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.UnknownArguments is { Count: > 0 })
        {
            return new JsonObject
            {
                ["error"] = $"неизвестный аргумент '{command.UnknownArguments.Keys.First()}': telemetry_list принимает только kind, since, limit.",
            };
        }

        string kind = string.IsNullOrWhiteSpace(command.Kind)
            ? options.Kinds[0]
            : command.Kind.Trim();

        if (!options.Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return new JsonObject
            {
                ["error"] = $"неизвестный kind '{kind}': модуль принимает только {string.Join(", ", options.Kinds)}.",
            };
        }

        long since;
        if (string.IsNullOrWhiteSpace(command.Since))
        {
            since = 0L;
        }
        else if (!long.TryParse(command.Since.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out since) || since < 0)
        {
            return new JsonObject
            {
                ["error"] = $"since '{command.Since}' не разбирается как неотрицательное целое.",
            };
        }

        int limit = Math.Clamp(command.Limit ?? TelemetryHookProvider.DefaultLimit, 1, options.HookMaxLimit);
        IReadOnlyList<TelemetryFrame> frames = await store.QueryAsync(kind, since, limit, cancellationToken);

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

        return new JsonObject
        {
            ["kind"] = kind,
            ["count"] = frames.Count,
            ["items"] = items,
        };
    }
}
