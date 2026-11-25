using System.Globalization;

namespace Kouki.Ah.Tests;

/// <summary>Общая обвязка тестов модуля: временный каталог, настройки, Kestrel-хост.</summary>
internal static class TestPaths
{
    public static string CreateTempDirectory(string prefix)
    {
        string directory = Path.Combine(Path.GetTempPath(), "kouki-telemetry-tests",
            prefix + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static TelemetryOptions Options(string directory)
        => new()
        {
            DatabasePath = Path.Combine(directory, "telemetry.sqlite"),
            Directory = directory,
            WakeDatabasePath = Path.Combine(directory, "wake-telemetry.sqlite"),
            SourceDatabasePath = Path.Combine(directory, "kouki.sqlite"),
        };
}
