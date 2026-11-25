using System.Globalization;
using System.Text.RegularExpressions;

namespace Kouki.Ah;

/// <summary>
/// Настройки модуля телеметрии.
/// </summary>
/// <remarks>
/// <para>
/// Читаются из окружения с префиксом <c>Kouki__Telemetry__</c> (тот же механизм, что у
/// остальных модулей): <c>DatabasePath</c>, <c>Directory</c>, <c>WakeDatabasePath</c>,
/// <c>RetentionDays</c>, <c>WakeRetentionDays</c>, <c>SourceDatabasePath</c>, <c>Kinds</c>,
/// <c>HookTtlMs</c>, <c>HookMaxLimit</c>.
/// </para>
/// <para>
/// Каталог данных (<c>Directory</c>) дополнительно читается из legacy-имени
/// <c>Kouki__TelemetryDirectory</c>, которое задаёт ядро
/// (<c>deploy/kouki.env.example</c>): приоритет — новое имя модуля, затем legacy,
/// затем <c>&lt;Kouki__DataRoot&gt;/telemetry</c>, затем
/// <c>AppContext.BaseDirectory/../data/telemetry</c>. Выбранный путь и его источник
/// пишутся в лог один раз при старте модуля.
/// </para>
/// <para>
/// Список <see cref="Kinds"/> обязан совпадать с <c>capabilities.hooks.provide</c>
/// в <c>module.json</c>: ядро сверяет дескрипторы с объявленными провайдерами и помечает
/// модуль <c>failed</c> при расхождении. Новый вид = строка в настройках окружения и
/// строка в <c>capabilities.hooks.provide</c>; код модуля не меняется.
/// </para>
/// </remarks>
public sealed class TelemetryOptions
{
    /// <summary>Префикс переменных окружения модуля.</summary>
    public const string EnvironmentPrefix = "Kouki__Telemetry__";

    /// <summary>
    /// Legacy-имя каталога данных телеметрии, которое задаёт ядро
    /// (<c>deploy/kouki.env.example</c> → <c>Kouki__TelemetryDirectory=/var/lib/kouki/telemetry</c>):
    /// читается вторым по приоритету после <c>Kouki__Telemetry__Directory</c>.
    /// </summary>
    public const string LegacyDirectoryEnvironmentVariable = "Kouki__TelemetryDirectory";

    private static readonly Regex KindPattern = new("^[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant);

    /// <summary>Путь к собственной БД модуля <c>telemetry.sqlite</c>.</summary>
    public string DatabasePath { get; init; } = DefaultDatabasePath;

    /// <summary>
    /// Каталог данных телеметрии: БД wake-телеметрии и аудиофайлы.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Задаётся окружением <c>Kouki__Telemetry__Directory</c>; если оно пусто — legacy-именем
    /// <c>Kouki__TelemetryDirectory</c> (так каталог задаёт ядро в <c>deploy/kouki.env.example</c>);
    /// если пусто и оно — <c>&lt;Kouki__DataRoot&gt;/telemetry</c>, а если <c>Kouki__DataRoot</c>
    /// не задан — <c>AppContext.BaseDirectory/../data/telemetry</c>.
    /// </para>
    /// <para>
    /// Каталог создаётся хранилищем при старте модуля; если его нельзя создать, модуль
    /// уходит в <c>failed</c> с понятной ошибкой.
    /// </para>
    /// </remarks>
    public string Directory { get; init; } = DefaultDirectory;

    /// <summary>
    /// Путь к БД wake-телеметрии <c>wake-telemetry.sqlite</c>; <c>null</c>/пусто —
    /// <c>&lt;Directory&gt;/wake-telemetry.sqlite</c>.
    /// </summary>
    public string? WakeDatabasePath { get; init; }

    /// <summary>Ретенция кадров в днях: кадры старше удаляются при старте и после вставки.</summary>
    public int RetentionDays { get; init; } = 7;

    /// <summary>
    /// Ретенция wake-телеметрии в днях (<c>Kouki__Telemetry__WakeRetentionDays</c>, по умолчанию 30):
    /// батчи старше срока и размеченные/отброшенные сэмплы старше срока удаляются вместе с аудиофайлами.
    /// </summary>
    public int WakeRetentionDays { get; init; } = 30;

    /// <summary>Значение по умолчанию для <see cref="RetentionIntervalHours"/> (раз в сутки).</summary>
    public const int DefaultRetentionIntervalHours = 24;

    /// <summary>
    /// Интервал периодической ретенции wake-данных в часах
    /// (<c>Kouki__Telemetry__RetentionIntervalHours</c>, по умолчанию 24 — раз в сутки).
    /// </summary>
    /// <remarks>
    /// Первый прогон ретенции выполняется при старте модуля (инициализация store); дальше её
    /// повторяет <c>TelemetryLifecycle</c> (T145 П3) через
    /// <see cref="Kouki.Kagedama.Contracts.Modules.IModuleLifecycle"/>.
    /// </remarks>
    public int RetentionIntervalHours { get; init; } = DefaultRetentionIntervalHours;

    /// <summary>
    /// Путь к <c>kouki.sqlite</c> ядра — источник однократного импорта wake-таблиц.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Задаётся окружением <c>Kouki__Telemetry__SourceDatabasePath</c>; по умолчанию —
    /// <c>Kouki__DatabasePath</c> (путь БД ядра, если он задан), иначе
    /// <c>&lt;Kouki__DataRoot&gt;/kouki.sqlite</c>. Относительный путь резолвится от каталога
    /// сборки хоста — так же, как ядро резолвит <c>Kouki:DatabasePath</c> через
    /// <c>KoukiPaths</c> (на сервере это <c>&lt;app&gt;/kouki.sqlite</c>).
    /// </para>
    /// <para>
    /// Источник открывается только на чтение; отсутствие файла или недоступность — не ошибка
    /// старта: импорт пропускается с warning и повторяется при следующем запуске.
    /// </para>
    /// </remarks>
    public string SourceDatabasePath { get; init; } = DefaultSourceDatabasePath;

    /// <summary>Виды кадров, для которых модуль принимает данные и объявляет хуки.</summary>
    public IReadOnlyList<string> Kinds { get; init; } = DefaultKinds;

    /// <summary>TTL кэша хуков <c>telemetry.&lt;kind&gt;</c>.</summary>
    public int HookTtlMs { get; init; } = AhModule.HookTtlMs;

    /// <summary>Максимальный <c>limit</c> чтения хука/команды.</summary>
    public int HookMaxLimit { get; init; } = AhModule.HookMaxLimit;

    /// <summary>Виды кадров по умолчанию.</summary>
    public static IReadOnlyList<string> DefaultKinds { get; } = new[] { "wake", "audio", "health" };

    /// <summary>Путь БД по умолчанию: временный каталог (в продакшене задаётся окружением).</summary>
    public static string DefaultDatabasePath
        => Path.Combine(Path.GetTempPath(), "kouki-telemetry", "telemetry.sqlite");

    /// <summary>Каталог данных телеметрии по умолчанию: <c>&lt;DataRoot&gt;/telemetry</c>.</summary>
    public static string DefaultDirectory => ResolveDirectoryWithSource().Path;

    /// <summary>
    /// Резолвит каталог данных по цепочке приоритетов:
    /// <c>Kouki__Telemetry__Directory</c> → legacy <c>Kouki__TelemetryDirectory</c> →
    /// <c>&lt;Kouki__DataRoot&gt;/telemetry</c> → <c>AppContext.BaseDirectory/../data/telemetry</c>.
    /// </summary>
    /// <returns>Абсолютный путь каталога и имя настройки/фолбэка, откуда он взят.</returns>
    public static TelemetryDirectoryResolution ResolveDirectoryWithSource()
    {
        string? configured = Read("Directory");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return new(ResolveConfiguredPath(configured), EnvironmentPrefix + "Directory");
        }

        string? legacy = Environment.GetEnvironmentVariable(LegacyDirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            return new(ResolveConfiguredPath(legacy), LegacyDirectoryEnvironmentVariable + " (legacy)");
        }

        string? dataRoot = Environment.GetEnvironmentVariable("Kouki__DataRoot");
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            return new(
                Path.GetFullPath(Path.Combine(ResolveDataRoot(), "telemetry")),
                "Kouki__DataRoot/telemetry");
        }

        return new(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data", "telemetry")),
            "AppContext.BaseDirectory/../data/telemetry");
    }

    /// <summary>
    /// Путь к <c>kouki.sqlite</c> по умолчанию: <c>Kouki__DatabasePath</c>, иначе
    /// <c>&lt;DataRoot&gt;/kouki.sqlite</c>.
    /// </summary>
    public static string DefaultSourceDatabasePath
    {
        get
        {
            string? coreDatabasePath = Environment.GetEnvironmentVariable("Kouki__DatabasePath");
            return string.IsNullOrWhiteSpace(coreDatabasePath)
                ? Path.Combine(ResolveDataRoot(), "kouki.sqlite")
                : ResolveConfiguredPath(coreDatabasePath);
        }
    }

    /// <summary>
    /// Резолвит путь из настроек так же, как <c>KoukiPaths.Resolve</c> ядра: абсолютный —
    /// как есть, относительный — от каталога сборки хоста (<see cref="AppContext.BaseDirectory"/>).
    /// </summary>
    /// <param name="configured">Значение настройки.</param>
    /// <returns>Абсолютный путь.</returns>
    public static string ResolveConfiguredPath(string configured)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configured);
        string trimmed = configured.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, trimmed));
    }

    /// <summary>
    /// Корень данных ядра: <c>Kouki__DataRoot</c>, иначе <c>AppContext.BaseDirectory/../data</c>
    /// (раскладка сервера и стенда).
    /// </summary>
    /// <returns>Абсолютный путь к каталогу данных.</returns>
    public static string ResolveDataRoot()
    {
        string? dataRoot = Environment.GetEnvironmentVariable("Kouki__DataRoot");
        return string.IsNullOrWhiteSpace(dataRoot)
            ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data"))
            : Path.GetFullPath(dataRoot.Trim());
    }

    /// <summary>Абсолютный путь к БД wake-телеметрии (из <see cref="WakeDatabasePath"/> или каталога).</summary>
    /// <returns>Путь к <c>wake-telemetry.sqlite</c>.</returns>
    public string ResolveWakeDatabasePath()
        => Path.GetFullPath(string.IsNullOrWhiteSpace(WakeDatabasePath)
            ? Path.Combine(Directory, "wake-telemetry.sqlite")
            : WakeDatabasePath);

    /// <summary>Читает настройки модуля из окружения.</summary>
    /// <returns>Настройки; незаданные значения берутся по умолчанию.</returns>
    /// <exception cref="InvalidOperationException">Настройка задана, но не разбирается.</exception>
    public static TelemetryOptions FromEnvironment()
    {
        string? databasePath = Read("DatabasePath");
        string? wakeDatabasePath = Read("WakeDatabasePath");
        string? retentionRaw = Read("RetentionDays");
        string? wakeRetentionRaw = Read("WakeRetentionDays");
        string? retentionIntervalRaw = Read("RetentionIntervalHours");
        string? kindsRaw = Read("Kinds");
        string? ttlRaw = Read("HookTtlMs");
        string? maxLimitRaw = Read("HookMaxLimit");
        string? koukiDatabasePath = Read("SourceDatabasePath");

        int retentionDays = 7;
        if (!string.IsNullOrWhiteSpace(retentionRaw))
        {
            if (!int.TryParse(retentionRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out retentionDays) || retentionDays < 1)
            {
                throw new InvalidOperationException(
                    $"Некорректное значение {EnvironmentPrefix}RetentionDays = '{retentionRaw}': ожидается целое число дней >= 1.");
            }
        }

        int wakeRetentionDays = 30;
        if (!string.IsNullOrWhiteSpace(wakeRetentionRaw))
        {
            if (!int.TryParse(wakeRetentionRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out wakeRetentionDays) || wakeRetentionDays < 1)
            {
                throw new InvalidOperationException(
                    $"Некорректное значение {EnvironmentPrefix}WakeRetentionDays = '{wakeRetentionRaw}': ожидается целое число дней >= 1.");
            }
        }

        int retentionIntervalHours = 24;
        if (!string.IsNullOrWhiteSpace(retentionIntervalRaw))
        {
            if (!int.TryParse(retentionIntervalRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out retentionIntervalHours) || retentionIntervalHours < 1)
            {
                throw new InvalidOperationException(
                    $"Некорректное значение {EnvironmentPrefix}RetentionIntervalHours = '{retentionIntervalRaw}': ожидается целое число часов >= 1.");
            }
        }

        int ttlMs = AhModule.HookTtlMs;
        if (!string.IsNullOrWhiteSpace(ttlRaw))
        {
            if (!int.TryParse(ttlRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ttlMs) || ttlMs < 0)
            {
                throw new InvalidOperationException(
                    $"Некорректное значение {EnvironmentPrefix}HookTtlMs = '{ttlRaw}': ожидается целое число миллисекунд >= 0.");
            }
        }

        int maxLimit = AhModule.HookMaxLimit;
        if (!string.IsNullOrWhiteSpace(maxLimitRaw))
        {
            if (!int.TryParse(maxLimitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxLimit) || maxLimit < 1)
            {
                throw new InvalidOperationException(
                    $"Некорректное значение {EnvironmentPrefix}HookMaxLimit = '{maxLimitRaw}': ожидается целое число > 0.");
            }
        }

        return new TelemetryOptions
        {
            DatabasePath = string.IsNullOrWhiteSpace(databasePath) ? DefaultDatabasePath : databasePath.Trim(),
            Directory = ResolveDirectoryWithSource().Path,
            WakeDatabasePath = string.IsNullOrWhiteSpace(wakeDatabasePath) ? null : wakeDatabasePath.Trim(),
            RetentionDays = retentionDays,
            WakeRetentionDays = wakeRetentionDays,
            RetentionIntervalHours = retentionIntervalHours,
            SourceDatabasePath = string.IsNullOrWhiteSpace(koukiDatabasePath)
                ? DefaultSourceDatabasePath
                : ResolveConfiguredPath(koukiDatabasePath),
            Kinds = ParseKinds(kindsRaw),
            HookTtlMs = ttlMs,
            HookMaxLimit = maxLimit,
        };
    }

    /// <summary>Разбирает список видов кадров: через запятую, точку с запятой или пробел.</summary>
    /// <param name="raw">Строка настройки; <c>null</c>/пусто — значения по умолчанию.</param>
    /// <returns>Список видов.</returns>
    /// <exception cref="InvalidOperationException">Список пуст или содержит недопустимый вид.</exception>
    internal static IReadOnlyList<string> ParseKinds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultKinds;
        }

        string[] parts = raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> kinds = new(parts.Length);
        foreach (string part in parts)
        {
            if (!KindPattern.IsMatch(part))
            {
                throw new InvalidOperationException(
                    $"Некорректный вид кадра '{part}' в {EnvironmentPrefix}Kinds: допустимы строчные латинские буквы, цифры и дефис, первый символ — буква.");
            }

            if (!kinds.Contains(part, StringComparer.Ordinal))
            {
                kinds.Add(part);
            }
        }

        if (kinds.Count == 0)
        {
            throw new InvalidOperationException($"{EnvironmentPrefix}Kinds задан, но не содержит ни одного вида кадра.");
        }

        return kinds;
    }

    private static string? Read(string name)
        => Environment.GetEnvironmentVariable(EnvironmentPrefix + name);
}

/// <summary>Результат резолва каталога данных модуля.</summary>
/// <param name="Path">Абсолютный путь каталога.</param>
/// <param name="Source">Имя настройки окружения или фолбэка, откуда взят путь.</param>
public sealed record TelemetryDirectoryResolution(string Path, string Source);
