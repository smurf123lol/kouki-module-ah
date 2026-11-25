namespace Kouki.Ah;

/// <summary>Итог однократного импорта wake-данных из <c>kouki.sqlite</c>.</summary>
/// <param name="Batches">Сколько батчей перенесено.</param>
/// <param name="Samples">Сколько сэмплов перенесено.</param>
/// <param name="Skipped">Импорт не выполнялся (маркер, нет источника, БД непуста).</param>
/// <param name="Reason">Почему импорт выполнен или пропущен (для лога старта).</param>
public sealed record WakeImportResult(int Batches, int Samples, bool Skipped, string Reason)
{
    /// <summary>Импорт выполнен: перенесено <paramref name="batches"/> батчей и <paramref name="samples"/> сэмплов.</summary>
    /// <param name="batches">Число батчей.</param>
    /// <param name="samples">Число сэмплов.</param>
    /// <returns>Результат импорта.</returns>
    public static WakeImportResult Done(int batches, int samples)
        => new(batches, samples, Skipped: false, "импорт выполнен");

    /// <summary>Импорт пропущен с причиной.</summary>
    /// <param name="reason">Причина пропуска.</param>
    /// <returns>Результат импорта.</returns>
    public static WakeImportResult Skip(string reason)
        => new(0, 0, Skipped: true, reason);
}

/// <summary>Итог ретенции wake-данных.</summary>
/// <param name="Batches">Сколько батчей удалено.</param>
/// <param name="Samples">Сколько сэмплов удалено.</param>
/// <param name="AudioFiles">Сколько аудиофайлов удалено.</param>
/// <param name="SkippedAudioFiles">Сколько путей аудио пропущено (вне каталога телеметрии).</param>
public sealed record WakePruneResult(int Batches, int Samples, int AudioFiles, int SkippedAudioFiles)
{
    /// <summary>Ничего не удалено.</summary>
    public static WakePruneResult Empty { get; } = new(0, 0, 0, 0);
}
