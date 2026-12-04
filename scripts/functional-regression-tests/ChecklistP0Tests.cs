using System.Buffers.Binary;
using System.Text.Json;
using FocusApp.Contracts;
using FocusApp.Core;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.ViewModels;
using Xunit;

namespace FocusApp.Tests.Functional;

// Runtime assertions for Docs/TEST_CASES.md. No installed service, registry, or live API.
public sealed class ChecklistP0Tests
{
    [Theory]
    [InlineData(4999, false)]
    [InlineData(5000, false)]
    [InlineData(5001, false)]
    [InlineData(4999, true)]
    [InlineData(5000, true)]
    [InlineData(5001, true)]
    public void TC_03_002_PreparationBoundaryAndStaleCancel(int milliseconds, bool split)
    {
        var engine = new FocusSessionEngine(() => new DateTime(2026, 11, 10, 9, 0, 0));
        engine.Start(10);
        if (split)
        {
            engine.AdvancePreparationBy(TimeSpan.FromMilliseconds(milliseconds - 1));
            engine.AdvancePreparationBy(TimeSpan.FromMilliseconds(1));
        }
        else engine.AdvancePreparationBy(TimeSpan.FromMilliseconds(milliseconds));
        if (milliseconds < 5000)
        {
            Assert.Equal(FocusSessionState.Preparing, engine.State);
            Assert.True(engine.CancelPreparation());
            Assert.False(engine.CancelPreparation());
            Assert.False(engine.AdvancePreparationBy(TimeSpan.FromSeconds(5)));
            Assert.Equal(FocusSessionState.Idle, engine.State);
            Assert.Null(engine.Completion);
        }
        else
        {
            Assert.Equal(FocusSessionState.Focusing, engine.State);
            Assert.False(engine.CancelPreparation());
            Assert.False(engine.AdvancePreparationBy(TimeSpan.FromSeconds(5)));
            Assert.Equal(FocusSessionState.Focusing, engine.State);
            Assert.Equal(600, engine.RemainingFocusSeconds);
        }
    }

    [Theory]
    [InlineData(59999, 1)]
    [InlineData(60000, 1)]
    [InlineData(60001, 1)]
    [InlineData(59999, 137)]
    [InlineData(60000, 137)]
    [InlineData(60001, 137)]
    [InlineData(60000, 60000)]
    public void TC_03_003_DeadlineIsClampedAndCompletesOnce(int milliseconds, int step)
    {
        var engine = new FocusSessionEngine(() => new DateTime(2026, 11, 10, 9, 0, 0));
        engine.Start(1);
        engine.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        for (var elapsed = 0; elapsed < milliseconds; elapsed += step)
            engine.AdvanceFocusBy(TimeSpan.FromMilliseconds(Math.Min(step, milliseconds - elapsed)));
        Assert.InRange(engine.RemainingFocusProgress, 0, 1);
        Assert.InRange(engine.ElapsedFocusSeconds, 0, 60);
        if (milliseconds < 60000)
        {
            Assert.Equal(FocusSessionState.Focusing, engine.State);
            Assert.Null(engine.Completion);
            engine.AdvanceFocusBy(TimeSpan.FromMilliseconds(1));
        }
        Assert.True(engine.State == FocusSessionState.Completed,
            $"Input={milliseconds}ms; step={step}ms; State={engine.State}; effective={60 * (1 - engine.RemainingFocusProgress):R}s; remaining={engine.RemainingFocusSeconds}s");
        Assert.Equal(0, engine.RemainingFocusSeconds);
        var completion = engine.Completion;
        Assert.NotNull(completion);
        Assert.Equal(TimeSpan.FromSeconds(60), completion.ActualDuration);
        Assert.Equal(FocusCompletionKind.Natural, completion.CompletionKind);
        Assert.False(engine.AdvanceFocusBy(TimeSpan.FromDays(1)));
        Assert.False(engine.ConfirmEnd());
        Assert.Same(completion, engine.Completion);
    }

    [Theory]
    [InlineData(299)]
    [InlineData(300)]
    [InlineData(301)]
    public void TC_03_005_EarlyEndThresholdAndDuplicateConfirmation(int seconds)
    {
        var now = new DateTime(2026, 11, 10, 9, 0, 0);
        var model = new FocusSessionViewModel(() => now, runTimer: false);
        model.Start(30);
        model.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        for (var index = 0; index < seconds; index++) model.AdvanceOneSecond();
        model.RequestEndCommand.Execute(null);
        Assert.Equal(seconds < 300, model.IsShortEndConfirmation);
        now = now.AddMinutes(10);
        for (var index = 0; index < 600; index++) model.AdvanceOneSecond();
        Assert.Equal(seconds, model.ElapsedFocusSeconds);
        var command = seconds < 300 ? model.DiscardEndCommand : model.ConfirmEndCommand;
        command.Execute(null);
        command.Execute(null);
        if (seconds < 300)
        {
            Assert.Empty(model.CompletionHistory);
            Assert.Null(model.LastCompletion);
            Assert.Equal(FocusFlowStage.Idle, model.Stage);
        }
        else
        {
            var record = Assert.Single(model.CompletionHistory);
            Assert.Equal(seconds, record.ActualDuration.TotalSeconds);
            Assert.Equal(FocusCompletionKind.EarlyEnd, record.CompletionKind);
        }
    }

    [Fact]
    public void TC_11_002_RSampleExcludesActiveSessionsAndKeepsTargetTotals()
    {
        var state = RSample();
        var model = new StatisticsOverviewViewModel(useSampleData: false,
            localNowProvider: () => new DateTime(2026, 11, 10, 12, 0, 0));
        model.ApplyState(state);
        Assert.Equal(2, model.FocusSessionRecords.Count);
        Assert.Equal(25, model.FocusSessionRecords.Sum(record => record.DurationMinutes));
        Assert.Equal(1, model.Overview.FocusDayCount);
        Assert.Equal(10, model.Goals.Single(goal => goal.GoalId == "T1").TotalMinutes);
        Assert.Equal(15, model.Goals.Single(goal => goal.GoalId == "T2").TotalMinutes);
        var data = new FocusExportDataService().Build(state, FocusExportTimeRange.AllRecords,
            new DateTime(2026, 11, 10));
        var day = Assert.Single(data.DailySummaries);
        Assert.Equal(25, day.DurationMinutes);
        Assert.Equal(2, day.FocusCount);
        Assert.Equal(2, day.CompletedTaskCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1048577)]
    public async Task TC_16_002_InvalidFrameLengthIsRejected(int size)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, size);
        await using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<IpcProtocolException>(() => IpcFrameCodec.ReadAsync(stream));
    }

    [Fact]
    public async Task TC_16_002_FragmentedAndConcatenatedFramesPreserveCorrelation()
    {
        await using var buffer = new MemoryStream();
        var first = IpcEnvelope.CreateRequest(Guid.NewGuid(), IpcClientRole.Desktop, IpcOperations.Ping, new EmptyPayload());
        var second = IpcEnvelope.CreateRequest(Guid.NewGuid(), IpcClientRole.Agent, IpcOperations.GetState, new EmptyPayload());
        await IpcFrameCodec.WriteAsync(buffer, first);
        await IpcFrameCodec.WriteAsync(buffer, second);
        buffer.Position = 0;
        await using var fragments = new FragmentedStream(buffer.ToArray());
        Assert.Equal(first.RequestId, (await IpcFrameCodec.ReadAsync(fragments))!.RequestId);
        Assert.Equal(second.RequestId, (await IpcFrameCodec.ReadAsync(fragments))!.RequestId);
        Assert.Null(await IpcFrameCodec.ReadAsync(fragments));
    }

    [Fact]
    public async Task TC_16_002_ExactMaximumJsonFrameIsAcceptedAndMalformedJsonRejected()
    {
        var envelope = IpcEnvelope.CreateRequest(Guid.NewGuid(), IpcClientRole.Desktop, IpcOperations.Ping, new EmptyPayload());
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, IpcProtocol.JsonOptions);
        var frame = Enumerable.Repeat((byte)' ', 4 + IpcProtocol.MaximumFrameBytes).ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(frame, IpcProtocol.MaximumFrameBytes);
        json.CopyTo(frame, 4);
        await using var stream = new MemoryStream(frame);
        Assert.Equal(envelope.RequestId, (await IpcFrameCodec.ReadAsync(stream))!.RequestId);
        await using var malformed = new MemoryStream([1, 0, 0, 0, (byte)'{']);
        await Assert.ThrowsAsync<JsonException>(() => IpcFrameCodec.ReadAsync(malformed));
        await using var truncated = new MemoryStream([8, 0, 0, 0, (byte)'{']);
        await Assert.ThrowsAsync<EndOfStreamException>(() => IpcFrameCodec.ReadAsync(truncated));
    }

    internal static LocalDataSnapshotDto RSample()
    {
        var time = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 10)));
        LocalFocusSessionDto Session(string target, int seconds, int hour) => new(
            Guid.NewGuid(), LocalFocusSessionStatusDto.Completed, false, seconds, seconds,
            time.AddHours(hour).AddSeconds(-5), time.AddHours(hour), time.AddHours(hour).AddSeconds(seconds),
            time.AddHours(hour).AddSeconds(seconds), FocusCompletionKindDto.Natural, target, target,
            false, null, null, [new("task-" + target, "任务" + target, 0)]);
        var first = Session("T1", 600, 0);
        var second = Session("T2", 900, 1);
        return new(1, [first, second,
            Session("T1", 600, 2) with { Status = LocalFocusSessionStatusDto.Preparing, CompletedAtUtc = null },
            Session("T2", 900, 3) with { Status = LocalFocusSessionStatusDto.Focusing, CompletedAtUtc = null }],
            [new("T1", "T1", false, 0, time, time), new("T2", "T2", false, 1, time, time)],
            [], [], [], [], new(false, true, true, true, false, false, "T1", time), [], []);
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }
}
