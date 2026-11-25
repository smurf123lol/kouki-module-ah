namespace Kouki.Ah;

/// <summary>
/// Встроенный резолвер wake-кадров: агрегирует их в durable-таблицу <c>wake_sessions</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>frames</c> — транзитный буфер на 7 дней; wake-сессии — durable-данные, они не
/// prune'ятся. Кадры, идущие подряд (разрыв не больше <see cref="SessionGapMinutes"/>),
/// сливаются в одну сессию: обновляются конец, лучший score и счётчик кадров.
/// </para>
/// <para>
/// Это пример точки расширения: другой модуль может зарегистрировать свой
/// <see cref="IFrameResolver"/> в DI и переносить кадры в собственный стор, не меняя
/// код модуля телеметрии.
/// </para>
/// </remarks>
public sealed class WakeSessionResolver : IFrameResolver
{
    /// <summary>Разрыв между кадрами, после которого начинается новая сессия, в минутах.</summary>
    public const int SessionGapMinutes = 5;

    private readonly TelemetryStore _store;

    /// <summary>Создаёт резолвер поверх хранилища модуля.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public WakeSessionResolver(TelemetryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public string Name => "wake-session";

    /// <inheritdoc />
    public async ValueTask<int> ResolveAsync(
        IReadOnlyList<TelemetryFrame> frames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);

        int touched = 0;
        foreach (TelemetryFrame frame in frames)
        {
            if (!string.Equals(frame.Kind, "wake", StringComparison.Ordinal))
            {
                continue;
            }

            DateTimeOffset at = TelemetryFrame.ParseTimestamp(frame.At);
            double score = ScoreOf(frame.Payload);
            WakeSession? latest = await _store.GetLatestWakeSessionAsync(cancellationToken);

            bool sameSession = latest is not null
                && at >= latest.StartedAt.AddMinutes(-SessionGapMinutes)
                && at - latest.EndedAt <= TimeSpan.FromMinutes(SessionGapMinutes);

            if (sameSession && latest is not null)
            {
                await _store.UpdateWakeSessionAsync(
                    latest.Id,
                    at > latest.EndedAt ? at : latest.EndedAt,
                    Math.Max(latest.BestScore, score),
                    latest.FramesCount + 1,
                    cancellationToken);
            }
            else
            {
                await _store.InsertWakeSessionAsync(at, at, score, 1, cancellationToken);
            }

            touched++;
        }

        return touched;
    }

    private static double ScoreOf(System.Text.Json.Nodes.JsonObject payload)
    {
        foreach (string name in new[] { "best_score", "score", "l2_score" })
        {
            if (payload[name] is not System.Text.Json.Nodes.JsonValue value)
            {
                continue;
            }

            if (value.TryGetValue(out double number) && !double.IsNaN(number))
            {
                return number;
            }

            if (value.TryGetValue(out long integer))
            {
                return integer;
            }

            if (value.TryGetValue(out int intValue))
            {
                return intValue;
            }
        }

        return 0d;
    }
}
