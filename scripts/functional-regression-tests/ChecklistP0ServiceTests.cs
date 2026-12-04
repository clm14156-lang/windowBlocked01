using FocusApp.Contracts;
using FocusApp.Core;
using FocusApp.Infrastructure.Persistence;
using FocusApp.Service;
using Xunit;

namespace FocusApp.Tests.Functional;

public sealed class ChecklistP0ServiceTests
{
    [Fact]
    public async Task TC_03_008_CheckpointsRequireOwnerAndCurrentSessionAndKeepIntervals()
    {
        await using var fixture = new Fixture();
        var owner = Guid.NewGuid();
        var session = fixture.Session();
        Assert.Null((await fixture.Call(IpcOperations.StartNormalFocus, new StartNormalFocusCommand(session), owner)).Error);
        for (var seconds = 3; seconds <= 9; seconds += 3)
        {
            fixture.Now = session.PreparationStartedAtUtc.AddSeconds(5 + seconds);
            var command = new CheckpointNormalFocusCommand(session.SessionId, seconds,
                session.PreparationStartedAtUtc.AddSeconds(5),
                [new(session.PreparationStartedAtUtc.AddSeconds(5), fixture.Now, false)]);
            Assert.Null((await fixture.Call(IpcOperations.CheckpointNormalFocus, command, owner)).Error);
            Assert.NotNull((await fixture.Call(IpcOperations.CheckpointNormalFocus, command with { ActualSeconds = seconds + 1 }, Guid.NewGuid())).Error);
            Assert.NotNull((await fixture.Call(IpcOperations.CheckpointNormalFocus, command with { SessionId = Guid.NewGuid() }, owner)).Error);
            var persisted = Assert.Single((await fixture.Store.LoadAsync()).FocusSessions);
            Assert.Equal(seconds, persisted.ActualSeconds);
            Assert.Equal(fixture.Now, persisted.RecoveryCheckpointAtUtc);
            Assert.Equal(fixture.Now, Assert.Single(persisted.ActivityIntervals).EndedAtUtc);
        }
        Assert.Null((await fixture.Call(IpcOperations.DiscardNormalFocus, new DiscardNormalFocusCommand(session.SessionId), owner)).Error);
        Assert.NotNull((await fixture.Call(IpcOperations.CheckpointNormalFocus,
            new CheckpointNormalFocusCommand(session.SessionId, 10, fixture.Now, []), owner)).Error);
        Assert.Empty((await fixture.Store.LoadAsync()).FocusSessions);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(119)]
    [InlineData(1800)]
    [InlineData(1801)]
    public async Task TC_03_009_InvalidCheckpointDoesNotOverwriteAndValidRetryWorks(int seconds)
    {
        await using var fixture = new Fixture();
        var owner = Guid.NewGuid();
        var session = fixture.Session();
        Assert.Null((await fixture.Call(IpcOperations.StartNormalFocus, new StartNormalFocusCommand(session), owner)).Error);
        var started = fixture.Now.AddSeconds(5);
        fixture.Now = started.AddSeconds(120);
        var valid = new CheckpointNormalFocusCommand(session.SessionId, 120, started, [new(started, fixture.Now, false)]);
        Assert.Null((await fixture.Call(IpcOperations.CheckpointNormalFocus, valid, owner)).Error);
        var before = Assert.Single((await fixture.Store.LoadAsync()).FocusSessions);
        Assert.NotNull((await fixture.Call(IpcOperations.CheckpointNormalFocus, valid with { ActualSeconds = seconds }, owner)).Error);
        var after = Assert.Single((await fixture.Store.LoadAsync()).FocusSessions);
        Assert.Equal(before.ActualSeconds, after.ActualSeconds);
        Assert.Equal(before.RecoveryCheckpointAtUtc, after.RecoveryCheckpointAtUtc);
        Assert.Equal(before.ActivityIntervals, after.ActivityIntervals);
        fixture.Now = fixture.Now.AddSeconds(1);
        Assert.Null((await fixture.Call(IpcOperations.CheckpointNormalFocus,
            valid with { ActualSeconds = 121, ActivityIntervals = [new(started, fixture.Now, false)] }, owner)).Error);
        Assert.Equal(121, Assert.Single((await fixture.Store.LoadAsync()).FocusSessions).ActualSeconds);
    }

    [Fact]
    public async Task TC_16_002_EmptyRequestIdIsRejectedAndValidRequestStillWorks()
    {
        await using var fixture = new Fixture();
        var invalid = IpcEnvelope.CreateRequest(Guid.Empty, IpcClientRole.Desktop, IpcOperations.GetState, new EmptyPayload());
        Assert.Equal(IpcErrorCode.InvalidRequest, (await fixture.Coordinator.HandleAsync(invalid, CancellationToken.None)).Error!.Code);
        Assert.Null((await fixture.Call(IpcOperations.GetState, new EmptyPayload())).Error);
        Assert.Empty((await fixture.Store.LoadAsync()).FocusSessions);
    }

    [Fact]
    public async Task TC_11_014_UpdatePreservesProtectedFieldsAndActiveDeleteIsIgnored()
    {
        await using var fixture = new Fixture();
        var end = fixture.Now;
        var binding = (await fixture.Store.BindFocusAccountAsync(Guid.NewGuid(), new string('A', 64))).BindingId;
        var record = new LocalFocusSession(Guid.NewGuid(), LocalFocusSessionStatus.Completed, false,
            600, 600, end.AddSeconds(-605), end.AddSeconds(-600), end, end, FocusCompletionKind.Natural,
            null, null, false, null, null, [])
        {
            CloudBindingId = binding, RecoveryCheckpointAtUtc = end,
            ActivityIntervals = [new(end.AddMinutes(-10), end, false)],
            WebsiteRuleSnapshots = [new(Guid.NewGuid(), "snapshot", "example.test", true, 0)]
        };
        await fixture.Store.SaveFocusSessionAsync(record);
        var state = (await fixture.Call(IpcOperations.GetState, new EmptyPayload())).ReadPayload<LocalDataSnapshotDto>();
        var dto = Assert.Single(state.FocusSessions);
        Assert.NotNull((await fixture.Call(IpcOperations.UpdateFocusRecord, new UpdateFocusRecordCommand(dto with { IsForcedMode = true }))).Error);
        var edit = dto with { ActualSeconds = 599, WebsiteRuleSnapshots = [], ActivityIntervals = [], RecoveryCheckpointAtUtc = null, CloudBindingId = Guid.NewGuid() };
        Assert.Null((await fixture.Call(IpcOperations.UpdateFocusRecord, new UpdateFocusRecordCommand(edit))).Error);
        var saved = Assert.Single((await fixture.Store.LoadAsync()).FocusSessions);
        Assert.Equal(binding, saved.CloudBindingId);
        Assert.Equal(record.WebsiteRuleSnapshots, saved.WebsiteRuleSnapshots);
        Assert.Equal(record.ActivityIntervals, saved.ActivityIntervals);
        Assert.Equal(end, saved.RecoveryCheckpointAtUtc);
        Assert.Null((await fixture.Call(IpcOperations.DeleteFocusRecord, new DeleteFocusRecordCommand(record.SessionId))).Error);
        Assert.NotNull((await fixture.Call(IpcOperations.UpdateFocusRecord, new UpdateFocusRecordCommand(dto))).Error);
        var active = fixture.Session();
        Assert.Null((await fixture.Call(IpcOperations.StartNormalFocus, new StartNormalFocusCommand(active), Guid.NewGuid())).Error);
        Assert.Null((await fixture.Call(IpcOperations.DeleteFocusRecord, new DeleteFocusRecordCommand(active.SessionId))).Error);
        Assert.Equal(active.SessionId, Assert.Single((await fixture.Store.LoadAsync()).FocusSessions).SessionId);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        // Files stay beneath the runner-controlled TEMP, with a unique directory per case.
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Checklist", Guid.NewGuid().ToString("N"));
        public DateTimeOffset Now { get; set; } = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
        public SqliteLocalDataStore Store { get; }
        public ServiceStateCoordinator Coordinator { get; }
        public Fixture()
        {
            Store = new(Path.Combine(Root, "focus.db"));
            Coordinator = TestMembership.CreateCoordinator(Store, new NoAccessHost(), utcNowProvider: () => Now);
        }
        public LocalFocusSessionDto Session() => new(Guid.NewGuid(), LocalFocusSessionStatusDto.Preparing, false,
            1800, 0, Now, null, null, null, null, null, null, false, null, null, []);
        public Task<IpcEnvelope> Call(string operation, object payload, Guid? connection = null)
            => Coordinator.HandleAsync(IpcEnvelope.CreateRequest(Guid.NewGuid(), IpcClientRole.Desktop, operation, payload), CancellationToken.None, connection);
        public async ValueTask DisposeAsync()
        {
            await Coordinator.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var root = Path.GetFullPath(Root);
            var allowed = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Checklist")) + Path.DirectorySeparatorChar;
            if (!root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unsafe test directory.");
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class NoAccessHost : IAccessControlExecutionHost
    {
        public bool WebsiteActive => false;
        public bool ApplicationActive => false;
        public int? ProxyPort => null;
        public event EventHandler<AccessBlockedEvent>? AccessBlocked { add { } remove { } }
        public event EventHandler<string>? ExecutionFailed { add { } remove { } }
        public Task<AccessControlHostStartResult> StartAsync(IReadOnlyCollection<WebsiteAccessRule> websites, IReadOnlyCollection<ApplicationAccessRule> apps, CancellationToken ct = default)
            => Task.FromResult(new AccessControlHostStartResult(false, false, null));
        public void UpdateRules(IReadOnlyCollection<WebsiteAccessRule> websites, IReadOnlyCollection<ApplicationAccessRule> apps) { }
        public void ConfigureUpstream(UpstreamProxyConfigurationDto? upstream) { }
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
