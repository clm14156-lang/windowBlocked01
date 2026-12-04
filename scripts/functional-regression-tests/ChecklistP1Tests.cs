using ClosedXML.Excel;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.Services.Cloud;
using FocusApp.Desktop.ViewModels;
using Xunit;

namespace FocusApp.Tests.Functional;

public sealed class ChecklistP1Tests
{
    [Theory]
    [InlineData(254, true)]
    [InlineData(255, false)]
    public async Task TC_12_002_EmailLengthBoundaryControlsRequests(int length, bool accepted)
    {
        var email = new string('a', 64) + "@" + new string('b', 63) + "." + new string('c', 63) + "." + new string('d', length - 197) + ".com";
        Assert.Equal(length, email.Length);
        var client = new LoginClient();
        var model = new AuthModalViewModel(client) { LoginAccount = email, LoginPassword = "TestOnlyPassword" };
        model.OpenLogin();
        await ((AsyncCommand)model.LoginCommand).ExecuteAsync();
        Assert.Equal(accepted ? 1 : 0, client.Calls);
        Assert.False(model.IsBusy);
        Assert.False(model.IsLoggingIn);
        if (!accepted) Assert.False(string.IsNullOrEmpty(model.LoginEmailError));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TC_15_006_RSampleWorkbookContainsExactSelectedSheetsAndSummary(bool focus, bool tasks)
    {
        var path = Path.Combine(Path.GetTempPath(), "Checklist-export-" + Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            var data = new FocusExportDataService().Build(ChecklistP0Tests.RSample(), FocusExportTimeRange.CurrentMonth,
                new DateTime(2026, 11, 10));
            new ExcelExportService().Save(path, data, new(FocusExportTimeRange.CurrentMonth, focus, tasks));
            using var workbook = new XLWorkbook(path);
            Assert.Equal(1 + (focus ? 1 : 0) + (tasks ? 1 : 0), workbook.Worksheets.Count);
            Assert.Equal(focus, workbook.Worksheets.Any(sheet => sheet.Name == "专注记录"));
            Assert.Equal(tasks, workbook.Worksheets.Any(sheet => sheet.Name == "任务明细"));
            var summary = workbook.Worksheet("每日汇总");
            Assert.Equal(2, summary.LastRowUsed()!.RowNumber());
            Assert.Equal(25, summary.Cell(2, 2).GetValue<int>());
            Assert.Equal(2, summary.Cell(2, 3).GetValue<int>());
            Assert.Equal(2, summary.Cell(2, 4).GetValue<int>());
            if (focus)
            {
                var sheet = workbook.Worksheet("专注记录");
                Assert.Equal(3, sheet.LastRowUsed()!.RowNumber());
                Assert.Equal(data.FocusRecords.Select(record => record.SessionId.ToString()).ToArray(),
                    new[] { sheet.Cell(2, 1).GetString(), sheet.Cell(3, 1).GetString() });
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task TC_15_006_ConcurrentExportClicksSendOnlyOneRequest()
    {
        var exporter = new DelayedExporter();
        var model = new ExportRecordsModalViewModel(exporter);
        model.Open();
        var command = model.ExportCommand;
        command.Execute(null);
        await exporter.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(model.IsExporting);
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        Assert.Equal(1, exporter.Calls);
        exporter.Completed.SetResult(new(FocusExportResultKind.Success));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (model.IsOpen || model.IsExporting) await Task.Delay(10, deadline.Token);
        Assert.Equal(ExportNotificationKind.Success, model.NotificationKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TC_09_009_AuthorizedRuleStartsAtBoundaryOnceAndKeepsRuleAndTarget(bool forced)
    {
        var now = new DateTime(2026, 11, 10, 8, 59, 59);
        var session = new FocusSessionViewModel(() => now, runTimer: false);
        var home = new HomePageViewModel([new("30", "", true, 30)], focusSession: session);
        home.SetUserAccess(true, true);
        home.SetForcedModeEnabled(forced);
        var target = home.FocusTargetModal.Targets[0];
        var rule = new AutomaticRuleItemViewModel(Guid.NewGuid(), "每天", "09:00 – 10:00",
            ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"], 540, 600)
        { IsEnabled = true, TargetId = target.TargetId };
        home.EvaluateAutomaticBlocking([rule], true, now);
        Assert.False(session.IsActive);
        now = now.AddSeconds(1);
        home.EvaluateAutomaticBlocking([rule], true, now);
        Assert.True(session.IsPreparing);
        Assert.Equal(rule.Id, session.AutomaticRuleId);
        Assert.Equal(target.TargetId, session.ActiveTargetId);
        Assert.Equal(forced, session.IsForcedModeActive);
        var starts = 0;
        session.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(session.Stage)) starts++; };
        home.EvaluateAutomaticBlocking([rule], true, now.AddSeconds(1));
        Assert.Equal(0, starts);
        session.CancelPreparationCommand.Execute(null);
        home.EvaluateAutomaticBlocking([rule], true, now.AddSeconds(2));
        Assert.False(session.IsActive);
        home.EvaluateAutomaticBlocking([rule], true, now.AddHours(1));
        Assert.False(session.IsActive);
    }

    [Fact]
    public async Task TC_02_012_SkipLastsForOneModalLifetimeAndClosingNeverStarts()
    {
        var chrome = new FocusApp.Tests.Desktop.StubChromeExtensionService();
        var edge = new FocusApp.Tests.Desktop.StubChromeExtensionService();
        var modal = new BrowserExtensionModalViewModel(chrome, edge);
        var starts = 0;
        await modal.OpenForFocusAsync(() => starts++);
        Assert.True(modal.IsOpen);
        modal.CloseCommand.Execute(null);
        Assert.Equal(0, starts);
        await modal.OpenForFocusAsync(() => starts++);
        modal.SkipCommand.Execute(null);
        modal.SkipCommand.Execute(null);
        Assert.Equal(1, starts);
        await modal.OpenForFocusAsync(() => starts++);
        Assert.Equal(2, starts);
        Assert.False(modal.IsOpen);
        var recreated = new BrowserExtensionModalViewModel(chrome, edge);
        await recreated.OpenForFocusAsync(() => starts++);
        Assert.True(recreated.IsOpen);
        Assert.Equal(2, starts);
        recreated.CloseCommand.Execute(null);
    }

    private sealed class LoginClient : IAccountClient
    {
        public int Calls { get; private set; }
        public Task<CloudAccount> LoginAsync(string email, string password)
        { Calls++; return Task.FromResult(new CloudAccount(Guid.NewGuid(), email)); }
        public Task<CloudAccount?> RestoreAsync() => Task.FromResult<CloudAccount?>(null);
        public Task LogoutAsync() => Task.CompletedTask;
    }

    private sealed class DelayedExporter : IFocusRecordsExporter
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<FocusExportResult> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<FocusExportResult> ExportAsync(FocusExportOptions options, CancellationToken ct = default)
        { Calls++; Started.TrySetResult(true); return Completed.Task; }
    }
}
