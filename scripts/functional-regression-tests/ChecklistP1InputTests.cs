using FocusApp.Core;
using FocusApp.Desktop.ViewModels;
using FocusApp.Infrastructure.Persistence;
using Xunit;

namespace FocusApp.Tests.Functional;

public sealed class ChecklistP1InputTests
{
    [Fact]
    public void TC_02_005_DeletingOnePresetReleasesTheNinthSlot()
    {
        var home = new HomePageViewModel(Enumerable.Range(1, 8)
            .Select(index => new HomeDurationOptionViewModel("", "", false, index * 30)));
        var modal = home.CustomTimeModal;
        modal.Open();
        modal.Minutes = 240;
        modal.ConfirmCommand.Execute(null);
        Assert.Equal(8, modal.CommonTimes.Count);
        modal.Minutes = 270;
        modal.ConfirmCommand.Execute(null);
        Assert.Equal(9, modal.CommonTimes.Count);
        modal.Minutes = 300;
        modal.ConfirmCommand.Execute(null);
        Assert.Equal(9, modal.CommonTimes.Count);
        Assert.DoesNotContain(modal.CommonTimes, option => option.Minutes == 300);
        modal.DeleteTimeCommand.Execute(modal.CommonTimes.Single(option => option.Minutes == 30));
        Assert.Equal(8, modal.CommonTimes.Count);
        modal.Minutes = 300;
        modal.ConfirmCommand.Execute(null);
        Assert.Equal(9, modal.CommonTimes.Count);
        Assert.Single(modal.CommonTimes.Where(option => option.Minutes == 300));
    }

    [Fact]
    public async Task TC_07_010_ApplicationToggleDeleteAndExactPathSurviveReopen()
    {
        var root = Path.Combine(Path.GetTempPath(), "Checklist-program-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "data.db");
        try
        {
            var rule = new LocalApplicationRule(Guid.NewGuid(), "Test", @"C:\TestA\owned.exe", true, 0);
            var store = new SqliteLocalDataStore(path);
            await store.ReplaceApplicationRulesAsync([rule]);
            Assert.Equal(rule.Id, Assert.Single((await new SqliteLocalDataStore(path).LoadAsync()).ApplicationRules).Id);
            await store.ReplaceApplicationRulesAsync([rule with { IsEnabled = false }]);
            Assert.False(Assert.Single((await new SqliteLocalDataStore(path).LoadAsync()).ApplicationRules).IsEnabled);
            var matcher = new AccessControlService();
            var accessRule = new ApplicationAccessRule(rule.Id, rule.Name, @"C:\TestA\owned.exe");
            Assert.True(matcher.EvaluateApplication(@"C:\TestA\owned.exe", [accessRule]).IsBlocked);
            Assert.False(matcher.EvaluateApplication(@"C:\TestB\owned.exe", [accessRule]).IsBlocked);
            await store.ReplaceApplicationRulesAsync([]);
            Assert.Empty((await new SqliteLocalDataStore(path).LoadAsync()).ApplicationRules);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsafe test directory.");
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(50, 150)] [InlineData(50, 151)]
    [InlineData(51, 150)] [InlineData(51, 151)]
    public void TC_05_002_GoalInputLimitsAndBlankNames(int nameLength, int remarkLength)
    {
        var model = new StatisticsOverviewViewModel(useSampleData: false);
        model.AddGoalCommand.Execute(null);
        foreach (var name in new[] { "", "   " })
        {
            model.NewGoalName = name;
            Assert.False(model.CanCreateGoal);
            model.ConfirmCreateGoalCommand.Execute(null);
            Assert.Empty(model.Goals);
        }
        model.NewGoalName = new string('名', nameLength);
        model.NewGoalRemark = new string('注', remarkLength);
        model.ConfirmCreateGoalCommand.Execute(null);
        var goal = Assert.Single(model.Goals);
        Assert.Equal(50, goal.Name.Length);
        Assert.NotNull(goal.Remark);
        Assert.Equal(150, goal.Remark.Length);
        model.EditGoalCommand.Execute(goal);
        Assert.Equal(goal.Name, model.NewGoalName);
        Assert.Equal(goal.Remark, model.NewGoalRemark);
    }

    [Theory]
    [InlineData(199)] [InlineData(200)] [InlineData(201)]
    public void TC_06_003_TaskDraftLimitsAndCancellation(int descriptionLength)
    {
        var target = new FocusTargetViewModel("目标", []);
        var session = new FocusSessionViewModel(runTimer: false);
        session.Start(30, target);
        session.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        var drawer = session.TaskDrawer;
        drawer.AddTaskCommand.Execute(null);
        foreach (var name in new[] { "", "   " })
        {
            drawer.DraftTitle = name;
            Assert.False(drawer.CreateTaskCommand.CanExecute(null));
            drawer.CreateTaskCommand.Execute(null);
            Assert.Empty(target.Tasks);
        }
        drawer.DraftTitle = "原任务";
        drawer.DraftDescription = new string('注', descriptionLength);
        drawer.CreateTaskCommand.Execute(null);
        var task = Assert.Single(target.Tasks);
        Assert.Equal(Math.Min(descriptionLength, 200), task.Description.Length);
        drawer.EditTaskCommand.Execute(task);
        drawer.DraftTitle = "   ";
        drawer.DraftDescription = "取消的修改";
        drawer.CancelCreationCommand.Execute(null);
        Assert.Equal("原任务", task.Name);
        Assert.Equal(Math.Min(descriptionLength, 200), task.Description.Length);
        drawer.AddTaskCommand.Execute(null);
        drawer.DraftTitle = " ";
        drawer.CancelCreationCommand.Execute(null);
        Assert.Single(target.Tasks);
    }

    [Theory]
    [InlineData("example.test", true)]
    [InlineData("a.example.test", true)]
    [InlineData("notexample.test", false)]
    [InlineData("example.test.evil.test", false)]
    [InlineData("HTTPS://EXAMPLE.TEST/path?q=1", true)]
    public void TC_08_002_ExactAndDotSeparatedSubdomainMatching(string input, bool blocked)
    {
        var service = new AccessControlService();
        var rule = new WebsiteAccessRule(Guid.NewGuid(), "parent", "example.test");
        Assert.Equal(blocked, service.EvaluateWebsite(input, [rule]).IsBlocked);
        Assert.False(service.EvaluateWebsite(input, [rule with { IsEnabled = false }]).IsBlocked);
        var specific = new WebsiteAccessRule(Guid.NewGuid(), "child", "a.example.test");
        Assert.Equal(specific.Id, service.EvaluateWebsite("a.example.test", [rule, specific]).RuleId);
    }
}
