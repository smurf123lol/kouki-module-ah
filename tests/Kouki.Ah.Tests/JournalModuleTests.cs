using Kouki.Ah;
using Kouki.Ah.Commands;
using Kouki.Ah.Web;
using Kouki.Mugura.DependencyInjection;
using Kouki.Mugura.Registry;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Tests;

// Модуль журнала: команды обнаруживаются там, где их ищет плагин-хост.
public sealed class JournalModuleTests
{
    [Fact]
    public void Journal_command_assembly_is_scanned_into_registry()
    {
        ServiceCollection services = new();
        services.AddMugura(typeof(ListActionsHandler).Assembly);

        CommandRegistry registry = services.BuildServiceProvider().GetRequiredService<CommandRegistry>();

        Assert.Contains("list_actions", registry.Names);
        Assert.Contains("list_classifications", registry.Names);
        Assert.Contains("label_classification", registry.Names);
        Assert.Contains("export_dataset", registry.Names);
        Assert.Contains("list_telemetry", registry.Names);
        Assert.Contains("telemetry_list", registry.Names);
    }

    [Fact]
    public void Ah_module_exposes_merged_hooks_and_mcp_tools()
    {
        var module = new AhModule(new TelemetryOptions());
        Assert.Equal("ah", module.Id);
        Assert.Contains(module.Hooks, h => h.Name == "ah.journal.audit" && h.Owner == "ah");
        Assert.Contains(module.Hooks, h => h.Name == "ah.wake.dataset" && h.Owner == "ah");
        Assert.Equal(4, module.McpTools.Count);
    }
}
