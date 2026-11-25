using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.PluginHost;
using Kouki.Ah.Commands;
using Xunit;

namespace Kouki.Ah.Tests;

public sealed class TelemetryHookTests : IDisposable
{
    private readonly string _directory;
    private readonly TelemetryOptions _options;
    private readonly TelemetryStore _store;
    private readonly AhModule _module;

    public TelemetryHookTests()
    {
        _directory = TestPaths.CreateTempDirectory("hooks");
        _options = TestPaths.Options(_directory);
        _store = new TelemetryStore(_options);
        _module = new AhModule(_options);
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
    public void Module_declares_append_hooks_for_configured_kinds()
    {
        HookDescriptor[] hooks = _module.Hooks.Where(hook => hook.Mode == HookMode.Append).ToArray();

        Assert.Equal(3, hooks.Length);
        Assert.Equal(
            ["ah.audio", "ah.health", "ah.wake"],
            hooks.Select(hook => hook.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.All(hooks, hook =>
        {
            Assert.Equal(AhModule.ModuleId, hook.Owner);
            Assert.Equal(AhModule.HookTtlMs, hook.TtlMs);
            Assert.Equal(HookAuth.Host, hook.Auth);
            Assert.Equal(new[] { HookCallers.Host }, hook.Readers);
            Assert.Equal(AhModule.HookMaxLimit, hook.MaxLimit);
        });
    }

    [Fact]
    public void Module_declares_wake_dataset_snapshot_hook_next_to_frames_hook()
    {
        HookDescriptor dataset = _module.Hooks.Single(hook => hook.Name == "ah.wake.dataset");

        Assert.Equal(AhModule.ModuleId, dataset.Owner);
        Assert.Equal(HookMode.Snapshot, dataset.Mode);
        Assert.Equal(10_000, dataset.TtlMs);
        Assert.Equal(HookAuth.Host, dataset.Auth);
        Assert.Equal(new[] { HookCallers.Host }, dataset.Readers);
        Assert.Equal(AhModule.HookMaxLimit, dataset.MaxLimit);
        Assert.Equal("hooks/ah.wake.dataset.md", dataset.DocsPath);
        Assert.NotNull(dataset.InitContext);
        Assert.Equal("dashboard", dataset.InitContext["target"]!.GetValue<string>());
        Assert.True(dataset.InitContext["poll"]!.GetValue<bool>());
        Assert.Equal("AdaptiveCard", dataset.InitContext["card"]!["type"]!.GetValue<string>());
        Assert.Equal("1.5", dataset.InitContext["card"]!["version"]!.GetValue<string>());

        // Append-лента кадров остаётся отдельным хуком с прежним именем.
        Assert.Contains(_module.Hooks, hook => hook.Name == "ah.wake" && hook.Mode == HookMode.Append);
    }

    [Fact]
    public async Task Wake_dataset_snapshot_reports_stats_by_label_and_queue_head()
    {
        WakeTelemetryStore wakeStore = new(_options);
        await wakeStore.InitializeAsync();
        await wakeStore.RecordBatchAsync(
            new WakeBatchRecord("batch-dataset", "station-1", "flush", 0, 3, DateTimeOffset.UtcNow),
            [
                LabeledSample("dataset-tp", WakeTelemetryLabel.Tp, WakeTelemetryStatus.Labeled, DateTimeOffset.UtcNow.AddMinutes(-3)),
                LabeledSample("dataset-confuser", WakeTelemetryLabel.Confuser, WakeTelemetryStatus.Labeled, DateTimeOffset.UtcNow.AddMinutes(-2)),
                LabeledSample("dataset-review", label: null, WakeTelemetryStatus.ReviewQueue, labeledAt: null),
            ]);

        WakeDatasetHookProvider provider = new(wakeStore, _options, TimeProvider.System);
        HookEnvelope envelope = await provider.ReadAsync(new HookQuery(), CancellationToken.None);

        Assert.Equal("ah.wake.dataset", envelope.Hook);
        Assert.Equal(HookMode.Snapshot, envelope.Mode);
        Assert.Equal(10_000, envelope.TtlMs);
        Assert.NotNull(envelope.Seq);

        JsonObject data = envelope.Data;
        Assert.Equal(3, data["stats"]!["totalSamples"]!.GetValue<int>());
        Assert.Equal(2, data["stats"]!["labeledCount"]!.GetValue<int>());
        Assert.Equal(1, data["stats"]!["reviewQueueCount"]!.GetValue<int>());
        Assert.Equal(1, data["byLabel"]![WakeTelemetryLabel.Tp]!.GetValue<int>());
        Assert.Equal(1, data["byLabel"]![WakeTelemetryLabel.Confuser]!.GetValue<int>());
        Assert.Equal(0, data["byLabel"]![WakeTelemetryLabel.SpeechNeg]!.GetValue<int>());
        Assert.Equal(0, data["byLabel"]![WakeTelemetryLabel.Noise]!.GetValue<int>());
        Assert.Equal(0, data["byLabel"]![WakeTelemetryLabel.Discard]!.GetValue<int>());
        Assert.Equal("dataset-review", data["reviewQueueFirstId"]!.GetValue<string>());
        Assert.NotNull(data["lastLabeledAt"]!.GetValue<string>());

        // Снимок обязан менять seq при изменении данных (T144): новая разметка = новый seq.
        await wakeStore.ClassifySampleAsync(
            "dataset-review",
            WakeTelemetryLabel.Noise,
            WakeTelemetryStatus.Labeled,
            "labeled/noise/dataset-review.wav",
            labeledBy: "reviewer");
        HookEnvelope afterLabel = await provider.ReadAsync(new HookQuery(), CancellationToken.None);
        Assert.NotEqual(envelope.Seq, afterLabel.Seq);
        Assert.Equal(1, afterLabel.Data["byLabel"]![WakeTelemetryLabel.Noise]!.GetValue<int>());
    }

    private WakeSampleRecord LabeledSample(
        string sampleId,
        string? label,
        string status,
        DateTimeOffset? labeledAt) =>
        new(
            SampleId: sampleId,
            BatchId: "batch-dataset",
            StationId: "station-1",
            TriggerType: "wake",
            L1Score: 0.9f,
            L2Score: 0.8f,
            L1Threshold: 0.5f,
            L2Threshold: 0.5f,
            AgcGainDb: 1.0f,
            SnrEstDb: 12.5f,
            CapturedAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReceivedAtUtc: DateTimeOffset.UtcNow,
            SampleRate: 16000,
            PcmByteLength: 48000,
            AudioPath: $"review_queue/{sampleId}.wav",
            Sha256: "deadbeef",
            Status: status,
            ManualLabel: label,
            LabeledAt: labeledAt,
            LabeledBy: label is null ? null : "test");

    [Fact]
    public async Task Provider_returns_append_envelope_with_cursor_and_passes_core_validation()
    {
        await _store.InitializeAsync();
        string now = TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow);
        long first = await _store.InsertAsync("wake", now, now, 1, """{"best_score":0.5}""");
        long second = await _store.InsertAsync("wake", now, now, 2, """{"best_score":0.8}""");

        HookDescriptor descriptor = _module.Hooks.Single(hook => hook.Name == "ah.wake");
        TelemetryHookProvider provider = new(_store, _options, "wake");

        HookEnvelope page = await provider.ReadAsync(new HookQuery(Since: null, Cursor: null, Limit: 1), CancellationToken.None);
        Assert.Equal("ah.wake", page.Hook);
        Assert.Equal(AhModule.ModuleId, page.Owner);
        Assert.Equal(HookMode.Append, page.Mode);
        Assert.True(page.HasMore);
        Assert.Equal(first.ToString(System.Globalization.CultureInfo.InvariantCulture), page.NextCursor);
        Assert.Equal(1, page.Data["count"]!.GetValue<int>());
        HookEnvelopes.Validate(descriptor, page);

        HookEnvelope next = await provider.ReadAsync(
            new HookQuery(Since: null, Cursor: page.NextCursor, Limit: 10),
            CancellationToken.None);
        Assert.False(next.HasMore);
        Assert.Equal(second.ToString(System.Globalization.CultureInfo.InvariantCulture), next.NextCursor);
        Assert.Equal(2, next.Data["items"]!.AsArray()[0]!["id"]!.GetValue<long>());
        HookEnvelopes.Validate(descriptor, next);
    }

    [Fact]
    public async Task Provider_rejects_bad_cursor()
    {
        await _store.InitializeAsync();
        TelemetryHookProvider provider = new(_store, _options, "wake");

        HookException exception = await Assert.ThrowsAsync<HookException>(
            async () => await provider.ReadAsync(new HookQuery(Since: null, Cursor: "abc", Limit: null), CancellationToken.None));

        Assert.Equal(HookErrorCodes.BadCursor, exception.Code);
    }

    [Fact]
    public async Task Wake_resolver_merges_near_frames_and_starts_new_session_after_gap()
    {
        await _store.InitializeAsync();
        TelemetryFrame first = await InsertWakeAsync("2026-11-18T10:00:00+00:00", 0.5);
        TelemetryFrame second = await InsertWakeAsync("2026-11-18T10:02:00+00:00", 0.9);
        WakeSessionResolver resolver = new(_store);

        int touched = await resolver.ResolveAsync([first], CancellationToken.None);
        touched += await resolver.ResolveAsync([second], CancellationToken.None);

        Assert.Equal(2, touched);
        IReadOnlyList<WakeSession> merged = await _store.ListWakeSessionsAsync();
        Assert.Single(merged);
        Assert.Equal(2, merged[0].FramesCount);
        Assert.Equal(0.9, merged[0].BestScore);

        TelemetryFrame later = await InsertWakeAsync("2026-11-18T11:30:00+00:00", 0.4);
        await resolver.ResolveAsync([later], CancellationToken.None);

        IReadOnlyList<WakeSession> sessions = await _store.ListWakeSessionsAsync();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(0.4, sessions[1].BestScore);
    }

    [Fact]
    public async Task Command_returns_frames_and_rejects_unknown_kind()
    {
        await _store.InitializeAsync();
        string now = TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow);
        await _store.InsertAsync("wake", now, now, 1, """{"best_score":0.7}""");
        TelemetryListHandler handler = new(_store, _options);

        JsonNode result = await handler.HandleAsync(new TelemetryListCommand(Kind: "wake"));
        Assert.Equal("wake", result["kind"]!.GetValue<string>());
        Assert.Equal(1, result["count"]!.GetValue<int>());
        Assert.Equal(0.7, result["items"]!.AsArray()[0]!["payload"]!["best_score"]!.GetValue<double>());

        JsonNode unknown = await handler.HandleAsync(new TelemetryListCommand(Kind: "alien"));
        Assert.Contains("неизвестный kind", unknown["error"]!.GetValue<string>());
    }

    [Fact]
    public void Module_uses_configured_hook_ttl_and_max_limit()
    {
        TelemetryOptions options = new()
        {
            DatabasePath = Path.Combine(_directory, "configured.sqlite"),
            HookTtlMs = 7000,
            HookMaxLimit = 50,
        };
        AhModule module = new(options);

        IReadOnlyList<HookDescriptor> hooks = module.Hooks.Where(hook => hook.Mode == HookMode.Append).ToArray();
        Assert.Equal(3, hooks.Count);
        Assert.All(hooks, hook =>
        {
            Assert.Equal(7000, hook.TtlMs);
            Assert.Equal(50, hook.MaxLimit);
        });

        // Снимок wake-word живёт по собственному ttl, но limit у него тоже из настроек.
        HookDescriptor dataset = module.Hooks.Single(hook => hook.Name == WakeDatasetHookProvider.HookNameValue);
        Assert.Equal(WakeDatasetHookProvider.HookTtlMsValue, dataset.TtlMs);
        Assert.Equal(50, dataset.MaxLimit);

        ModuleToolDescriptor telemetryTool = module.McpTools.Single(tool => tool.Name == "kouki_telemetry");
        Assert.Contains("1..50", telemetryTool.InputSchema["properties"]!["limit"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task Hook_has_more_is_false_at_exact_limit_and_true_when_more()
    {
        await _store.InitializeAsync();
        string now = TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow);
        for (int index = 0; index < 3; index++)
        {
            await _store.InsertAsync("wake", now, now, index, """{"best_score":0.5}""");
        }

        TelemetryHookProvider provider = new(_store, _options, "wake");

        // Ровно limit кадров в БД — следующей страницы нет.
        HookEnvelope exact = await provider.ReadAsync(new HookQuery(Since: null, Cursor: null, Limit: 3), CancellationToken.None);
        Assert.Equal(3, exact.Data["count"]!.GetValue<int>());
        Assert.False(exact.HasMore);

        // Кадров больше limit — следующая страница есть.
        HookEnvelope page = await provider.ReadAsync(new HookQuery(Since: null, Cursor: null, Limit: 2), CancellationToken.None);
        Assert.Equal(2, page.Data["count"]!.GetValue<int>());
        Assert.True(page.HasMore);
    }

    [Fact]
    public void Mcp_tool_points_to_telemetry_list_command()
    {
        ModuleToolDescriptor tool = _module.McpTools.Single(item => item.Name == "kouki_telemetry");

        Assert.Equal("kouki_telemetry", tool.Name);
        Assert.Equal("telemetry_list", tool.Command);
        Assert.Equal("object", tool.InputSchema["type"]!.GetValue<string>());
        Assert.True(tool.InputSchema["properties"]!.AsObject().ContainsKey("kind"));
    }

    private async Task<TelemetryFrame> InsertWakeAsync(string at, double score)
    {
        string received = TelemetryFrame.FormatTimestamp(DateTimeOffset.UtcNow);
        long id = await _store.InsertAsync("wake", at, received, null, $$"""{"best_score":{{score.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""");
        return new TelemetryFrame(id, "wake", at, received, null, new JsonObject { ["best_score"] = score });
    }
}
