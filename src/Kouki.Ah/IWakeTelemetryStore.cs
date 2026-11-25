namespace Kouki.Ah;

/// <summary>
/// Хранилище wake-телеметрии: батчи и аудиосэмплы станции (своя БД модуля
/// <c>wake-telemetry.sqlite</c>).
/// </summary>
/// <remarks>
/// <para>
/// Интерфейс — собственный контракт модуля (T145): хранилище, его БД и DTO
/// (<see cref="WakeBatchRecord"/>, <see cref="WakeSampleRecord"/>, <see cref="WakeTelemetryStats"/>)
/// принадлежат модулю (DTO переехали из ядра в T147). Потребители — эндпоинты, VAD-воркер и
/// review-страница (пакеты П2–П3), DI-регистрация — <see cref="WakeTelemetryStore"/>.
/// </para>
/// <para>
/// Набор методов повторяет прежний контракт ядра 1:1, чтобы перенос не менял поведение
/// (до T145 — <c>Kouki.Kagedama.Contracts.IWakeTelemetryStore</c>).
/// </para>
/// </remarks>
public interface IWakeTelemetryStore
{
    /// <summary>Сохраняет батч и его сэмплы.</summary>
    /// <param name="batch">Метаданные батча.</param>
    /// <param name="samples">Сэмплы батча.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task RecordBatchAsync(WakeBatchRecord batch, IReadOnlyList<WakeSampleRecord> samples, CancellationToken cancellationToken = default);

    /// <summary>Читает сэмпл по идентификатору.</summary>
    /// <param name="sampleId">Идентификатор сэмпла.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сэмпл или <c>null</c>.</returns>
    Task<WakeSampleRecord?> GetSampleAsync(string sampleId, CancellationToken cancellationToken = default);

    /// <summary>Очередь ручной разметки.</summary>
    /// <param name="limit">Сколько вернуть (1..200).</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сэмплы по убыванию времени записи.</returns>
    Task<IReadOnlyList<WakeSampleRecord>> GetReviewQueueAsync(int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Сэмплы, размеченные указанной ручной меткой (T159 П4: данные для тренера wake-word).
    /// </summary>
    /// <param name="label">Метка из <see cref="WakeTelemetryLabel"/> (TP/CONFUSER/SPEECH_NEG/NOISE).</param>
    /// <param name="limit">Сколько вернуть (1..200).</param>
    /// <param name="offset">Сколько записей пропустить (≥ 0).</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сэмплы по убыванию времени разметки, затем по идентификатору.</returns>
    Task<IReadOnlyList<WakeSampleRecord>> GetLabeledSamplesAsync(
        string label,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default);

    /// <summary>Сэмплы, ожидающие VAD.</summary>
    /// <param name="limit">Сколько вернуть (1..200).</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сэмплы по возрастанию времени записи.</returns>
    Task<IReadOnlyList<WakeSampleRecord>> GetPendingVadSamplesAsync(int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>Записывает результат VAD.</summary>
    /// <param name="sampleId">Идентификатор сэмпла.</param>
    /// <param name="speechProb">Вероятность речи.</param>
    /// <param name="newStatus">Новый статус.</param>
    /// <param name="newAudioPath">Новый путь аудио (файл перенесён).</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task UpdateVadResultAsync(
        string sampleId,
        float speechProb,
        string newStatus,
        string newAudioPath,
        CancellationToken cancellationToken = default);

    /// <summary>Записывает ручную классификацию.</summary>
    /// <param name="sampleId">Идентификатор сэмпла.</param>
    /// <param name="label">Метка.</param>
    /// <param name="newStatus">Новый статус.</param>
    /// <param name="newAudioPath">Новый путь аудио.</param>
    /// <param name="labeledBy">Кто разметил.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task ClassifySampleAsync(
        string sampleId,
        string label,
        string newStatus,
        string newAudioPath,
        string? labeledBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>Отменяет классификацию и возвращает сэмпл в очередь разметки.</summary>
    /// <param name="sampleId">Идентификатор сэмпла.</param>
    /// <param name="newAudioPath">Новый путь аудио.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task UndoClassificationAsync(string sampleId, string newAudioPath, CancellationToken cancellationToken = default);

    /// <summary>Сводная статистика по сэмплам.</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Счётчики по статусам.</returns>
    Task<WakeTelemetryStats> GetStatsAsync(CancellationToken cancellationToken = default);
}
