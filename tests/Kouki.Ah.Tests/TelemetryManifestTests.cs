using System.Reflection;
using System.Text.Json;
using Kouki.Kagedama.Contracts.Modules;
using Xunit;

namespace Kouki.Ah.Tests;

public sealed class TelemetryManifestTests
{
    [Fact]
    public void Manifest_matches_module_contract_and_declares_hook_providers()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "module.json");
        Assert.True(File.Exists(path), $"module.json не скопирован в output: {path}");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = document.RootElement;

        Assert.Equal(AhModule.ModuleId, root.GetProperty("id").GetString());
        Assert.Equal(AhModule.ModuleVersion.ToString(), root.GetProperty("version").GetString());
        Assert.Equal(KoukiModuleContract.Version, root.GetProperty("apiVersion").GetInt32());
        Assert.Equal("Kouki.Ah.dll", root.GetProperty("entryAssembly").GetString());

        string entryType = root.GetProperty("entryType").GetString()!;
        Type? type = Assembly.Load("Kouki.Ah").GetType(entryType);
        Assert.NotNull(type);
        Assert.True(typeof(IKoukiModule).IsAssignableFrom(type));

        JsonElement capabilities = root.GetProperty("capabilities");
        Assert.Equal("own", capabilities.GetProperty("db").GetString());
        Assert.Equal("host", capabilities.GetProperty("auth").GetString());
        string[] provide = capabilities.GetProperty("hooks").GetProperty("provide")
            .EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Equal(
            new AhModule(new TelemetryOptions()).Hooks.Select(hook => hook.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray(),
            provide.OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }
}
