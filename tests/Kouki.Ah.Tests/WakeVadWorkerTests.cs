using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Kouki.Kagedama.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kouki.Ah.Tests;

/// <summary>
/// VAD-воркер модуля (T145 П2): перенос сортировки wake-сэмплов из ядра на
/// <see cref="Kouki.Kagedama.Contracts.Modules.IModuleLifecycle"/> — старт/останов, идемпотентность
/// и раскладка аудио по <c>review_queue/</c>/<c>noise_auto/</c>.
/// </summary>
public sealed class WakeVadWorkerTests : IDisposable
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private readonly string _directory;
    private readonly WakeTelemetryStore _store;
    private readonly Channel<string> _channel;

    public WakeVadWorkerTests()
    {
        _directory = TestPaths.CreateTempDirectory("wake-vad");
        _store = new WakeTelemetryStore(TestPaths.Options(_directory));
        _channel = Channel.CreateUnbounded<string>();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Start_processes_speech_sample_into_review_queue_and_stop_is_clean()
    {
        WakeVadWorker worker = CreateWorker();
        string sampleId = await SeedSampleAsync("speech", BuildPcm(sampleValue: 2000), WakeTelemetryStatus.Incoming);

        await worker.StartAsync(CancellationToken.None);
        Assert.True(worker.IsRunning);
        await _channel.Writer.WriteAsync(sampleId);

        WakeSampleRecord sample = await WaitForStatusAsync(sampleId, WakeTelemetryStatus.ReviewQueue);
        Assert.Contains("review_queue", sample.AudioPath);
        Assert.True(File.Exists(sample.AudioPath));
        Assert.NotNull(sample.VadProcessedAt);
        Assert.True(sample.VadSpeechProb >= WakeVadWorker.SpeechThreshold);

        await worker.StopAsync(CancellationToken.None);
        Assert.False(worker.IsRunning);

        // Повторный StopAsync без старта — no-op (таймаут остановки не держит).
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Start_puts_quiet_sample_into_auto_noise_directory()
    {
        WakeVadWorker worker = CreateWorker();
        string sampleId = await SeedSampleAsync("noise", BuildPcm(sampleValue: 0), WakeTelemetryStatus.Incoming);

        await worker.StartAsync(CancellationToken.None);
        await _channel.Writer.WriteAsync(sampleId);

        WakeSampleRecord sample = await WaitForStatusAsync(sampleId, WakeTelemetryStatus.AutoNoise);
        Assert.Contains("noise_auto", sample.AudioPath);
        Assert.True(File.Exists(sample.AudioPath));
        Assert.True(sample.VadSpeechProb < WakeVadWorker.SpeechThreshold);

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Repeated_start_is_idempotent_and_start_after_stop_starts_new_loop()
    {
        WakeVadWorker worker = CreateWorker();
        string sampleId = await SeedSampleAsync("restart", BuildPcm(sampleValue: 2000), WakeTelemetryStatus.Incoming);

        await worker.StartAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        await _channel.Writer.WriteAsync(sampleId);
        await WaitForStatusAsync(sampleId, WakeTelemetryStatus.ReviewQueue);

        await worker.StopAsync(CancellationToken.None);
        Assert.False(worker.IsRunning);

        await worker.StartAsync(CancellationToken.None);
        Assert.True(worker.IsRunning);
        await worker.StopAsync(CancellationToken.None);
        Assert.False(worker.IsRunning);
    }

    [Fact]
    public void Evaluate_speech_probability_keeps_core_behaviour()
    {
        WakeVadWorker worker = CreateWorker();
        string quiet = Path.Combine(_directory, "quiet.wav");
        string loud = Path.Combine(_directory, "loud.wav");
        File.WriteAllBytes(quiet, WavHelper.WrapPcm16(BuildPcm(sampleValue: 0)));
        File.WriteAllBytes(loud, WavHelper.WrapPcm16(BuildPcm(sampleValue: 2000)));

        Assert.Equal(0.05f, worker.EvaluateSpeechProbability(quiet), precision: 2);
        Assert.Equal(0.85f, worker.EvaluateSpeechProbability(loud), precision: 2);
        string empty = Path.Combine(_directory, "empty.wav");
        File.WriteAllBytes(empty, []);
        Assert.Equal(0.0f, worker.EvaluateSpeechProbability(empty), precision: 2);
    }

    private WakeVadWorker CreateWorker()
        => new(_store, _channel, NullLogger<WakeVadWorker>.Instance);

    private async Task<string> SeedSampleAsync(string prefix, byte[] pcm, string status)
    {
        string sampleId = $"{prefix}-{Guid.NewGuid():N}";
        string audioDirectory = status == WakeTelemetryStatus.Incoming
            ? Path.Combine(_directory, "incoming")
            : Path.Combine(_directory, "review_queue");
        Directory.CreateDirectory(audioDirectory);
        string audioPath = Path.Combine(audioDirectory, $"{sampleId}.wav");
        byte[] wav = WavHelper.WrapPcm16(pcm);
        await File.WriteAllBytesAsync(audioPath, wav);

        WakeSampleRecord sample = new(
            SampleId: sampleId,
            BatchId: "batch-" + prefix,
            StationId: "station-1",
            TriggerType: "L1_TRIGGER",
            L1Score: 0.91f,
            L2Score: 0.42f,
            L1Threshold: 0.60f,
            L2Threshold: 0.80f,
            AgcGainDb: null,
            SnrEstDb: null,
            CapturedAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReceivedAtUtc: DateTimeOffset.UtcNow,
            SampleRate: 16000,
            PcmByteLength: wav.Length - WavHelper.WavHeaderBytes,
            AudioPath: audioPath,
            Sha256: "00",
            Status: status);

        await _store.RecordBatchAsync(
            new WakeBatchRecord(
                BatchId: sample.BatchId,
                StationId: sample.StationId,
                FlushReason: "wake_flush",
                DroppedCount: 0,
                SampleCount: 1,
                ReceivedAtUtc: sample.ReceivedAtUtc),
            [sample]);
        return sampleId;
    }

    private async Task<WakeSampleRecord> WaitForStatusAsync(string sampleId, string expectedStatus)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < WaitTimeout)
        {
            WakeSampleRecord? sample = await _store.GetSampleAsync(sampleId);
            if (sample is not null && sample.Status == expectedStatus)
            {
                return sample;
            }

            await Task.Delay(50);
        }

        WakeSampleRecord? last = await _store.GetSampleAsync(sampleId);
        Assert.Fail(
            $"не дождались статуса {expectedStatus} для {sampleId}; сейчас {last?.Status ?? "нет записи"}");
        return null!;
    }

    private static byte[] BuildPcm(int sampleValue)
    {
        byte[] pcm = new byte[16_000]; // 0.5 с при 16 кГц
        for (int index = 0; index < pcm.Length; index += 2)
        {
            short value = (short)sampleValue;
            pcm[index] = (byte)(value & 0xFF);
            pcm[index + 1] = (byte)((value >> 8) & 0xFF);
        }

        return pcm;
    }
}
