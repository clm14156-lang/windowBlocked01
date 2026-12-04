using FocusApp.Contracts;
using FocusApp.Desktop.ViewModels;
using Xunit;

namespace FocusApp.Tests.Desktop;

public sealed class MainWindowViewModelTests
{
    [Fact]
    public void InvalidWebsiteAddressUsesTheExistingCenteredRuleFailureToast()
    {
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25)]);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var settings = new SettingsPageViewModel([], []);
        var blocking = new BlockingPageViewModel([], [], "Websites {0}", "Applications {0}");
        _ = CreateMainWindow([home], account, homePage, settings, blocking);
        blocking.WebsiteModal.Open();
        blocking.WebsiteModal.WebsiteAddress = "abc";

        blocking.WebsiteModal.SaveCommand.Execute(null);

        Assert.True(settings.IsRuleLimitToastVisible);
        Assert.Equal("网站地址格式不正确", settings.RuleLimitToastTitle);
        Assert.Equal("请输入有效的网站地址，例如 youtube.com", settings.RuleLimitToastMessage);
        Assert.True(blocking.WebsiteModal.IsOpen);
        Assert.Empty(blocking.Websites);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("123", "123")]
    [InlineData("456", "456")]
    [InlineData("789", "789")]
    public async Task ForcedMode_StartsOnlyForAnActiveMembership(string? loginAccount, string? password)
    {
        var duration = new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25);
        var homePage = new HomePageViewModel([duration]);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var forcedMode = new SettingsToggleItemViewModel("ForcedMode", "Forced", "Description", "Icon", false);
        var settings = new SettingsPageViewModel([forcedMode], []);
        var viewModel = CreateMainWindow([home], account, homePage, settings,
            browserExtensionModal: new BrowserExtensionModalViewModel(new StubChromeExtensionService(), new StubChromeExtensionService()));

        if (loginAccount is not null)
        {
            viewModel.AuthModal.LoginAccount = FakeAccountClient.Email(loginAccount);
            viewModel.AuthModal.LoginPassword = password!;
            await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        }
        forcedMode.IsEnabled = true;
        if (loginAccount is null or "123")
        {
            Assert.False(homePage.IsForcedModeRequested);
            Assert.False(viewModel.SettingsPage.CanUseForcedMode);
            return;
        }
        Assert.True(homePage.IsForcedModeRequested);
        homePage.StartFocusCommand.Execute(null);
        Assert.True(viewModel.BrowserExtensionModal.IsOpen);
        viewModel.BrowserExtensionModal.SkipCommand.Execute(null);

        Assert.Equal(FocusApp.Core.FocusStartModeDecision.Forced, homePage.LastFocusStartDecision);
        Assert.True(homePage.FocusSession.IsForcedModeActive);
        homePage.FocusSession.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        Assert.Equal(FocusFlowStage.Focusing, homePage.FocusSession.Stage);
        Assert.False(homePage.FocusSession.ShowEndFocus);
        viewModel.LogoutCommand.Execute(null);
        Assert.True(forcedMode.IsEnabled);
        Assert.True(homePage.FocusSession.IsForcedModeActive);
    }

    [Fact]
    public async Task CompletedFocusSession_IsAddedToTheInMemoryStatisticsSource()
    {
        var now = new DateTime(2026, 8, 27, 10, 0, 0);
        var session = new FocusSessionViewModel(() => now, false);
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("1 minute", string.Empty, true, 1)],
            focusSession: session);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var statistics = new NavigationItemViewModel(NavigationPage.Statistics, "Statistics", "S");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var viewModel = CreateMainWindow([home, statistics], account, homePage,
            statisticsPage: new StatisticsOverviewViewModel(false, localNowProvider: () => now));
        viewModel.AuthModal.LoginAccount=FakeAccountClient.Email("123");viewModel.AuthModal.LoginPassword="123";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        var recordCount = viewModel.StatisticsPage.FocusSessionRecords.Count;

        session.Start(1);
        session.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        now = now.AddMinutes(1).AddSeconds(5);
        for (var index = 0; index < 60; index++)
        {
            session.AdvanceOneSecond();
        }

        var added = Assert.Single(viewModel.StatisticsPage.FocusSessionRecords.Skip(recordCount));
        Assert.Equal(1, added.DurationMinutes);
        Assert.Equal(1, viewModel.StatisticsPage.Overview.FocusDayCount);
        Assert.Equal(1, viewModel.StatisticsPage.Overview.TotalMinutes);
        Assert.Equal(new DateTime(2026, 8, 24), viewModel.StatisticsPage.Overview.PeriodStart);
        Assert.False(viewModel.IsFocusResultToastVisible);
        Assert.NotNull(session.LastCompletion);

        session.ReturnHomeCommand.Execute(null);

        Assert.False(viewModel.IsFocusResultToastVisible);
        Assert.Equal(NavigationPage.Home, viewModel.CurrentPage);
        Assert.Equal(FocusFlowStage.Idle, session.Stage);
        Assert.Contains(added, viewModel.StatisticsPage.FocusSessionRecords);
    }

    [Fact]
    public void CompletionReminderTest_UsesTheCurrentDurationInsteadOfHardcodedContent()
    {
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25)]);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var viewModel = CreateMainWindow([home], account, homePage);

        viewModel.ShowCompletionReminderTest();

        Assert.True(viewModel.IsFocusResultToastVisible);
        Assert.Equal("专注已完成", viewModel.FocusResultToastTitle);
        Assert.Equal("本次专注 25 分钟", viewModel.FocusResultToastSubtitle);
    }

    [Fact]
    public void EarlySavedFocus_ReturnsHomeWithoutToast()
    {
        var session = new FocusSessionViewModel(runTimer: false);
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("30 minutes", string.Empty, true, 30)],
            focusSession: session);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var viewModel = CreateMainWindow([home], account, homePage);
        session.Start(30);
        session.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        for (var index = 0; index < 12 * 60; index++) session.AdvanceOneSecond();
        session.RequestEndCommand.Execute(null);

        session.ConfirmEndAndReturnHomeCommand.Execute(null);

        Assert.Equal(FocusFlowStage.Idle, session.Stage);
        Assert.False(viewModel.IsFocusResultToastVisible);
        Assert.Equal(NavigationPage.Home, viewModel.CurrentPage);
        Assert.Equal(12, session.LastCompletion!.ActualDuration.TotalMinutes);
    }

    [Fact]
    public async Task NaturalFocus_ReturnsHomeWithoutToastAndPreservesCompletedTasks()
    {
        var session = new FocusSessionViewModel(runTimer: false);
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("1 minute", string.Empty, true, 1)],
            focusSession: session);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var viewModel = CreateMainWindow([home], account, homePage);
        var recordCount = viewModel.StatisticsPage.FocusSessionRecords.Count;
        viewModel.AuthModal.LoginAccount=FakeAccountClient.Email("123");viewModel.AuthModal.LoginPassword="123";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        var target = new FocusTargetViewModel("学习", ["任务一", "任务二"]);
        session.Start(1, target);
        session.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        session.ToggleTaskCompletedCommand.Execute(session.PendingTasks[0]);
        session.ToggleTaskCompletedCommand.Execute(session.PendingTasks[0]);
        for (var index = 0; index < 60; index++) session.AdvanceOneSecond();

        session.ReturnHomeCommand.Execute(null);

        Assert.False(viewModel.IsFocusResultToastVisible);
        Assert.Equal(NavigationPage.Home, viewModel.CurrentPage);
        Assert.Equal(2, Assert.Single(viewModel.StatisticsPage.FocusSessionRecords.Skip(recordCount)).CompletedTaskCount);
    }

    [Fact]
    public void ShortDiscardedFocus_ReturnsHomeWithoutToastOrRecord()
    {
        var session = new FocusSessionViewModel(runTimer: false);
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("30 minutes", string.Empty, true, 30)],
            focusSession: session);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var viewModel = CreateMainWindow([home], account, homePage);
        session.Start(30);
        session.AdvancePreparationBy(TimeSpan.FromSeconds(5));
        session.AdvanceOneSecond();
        session.RequestEndCommand.Execute(null);

        session.DiscardEndCommand.Execute(null);

        Assert.Equal(FocusFlowStage.Idle, session.Stage);
        Assert.False(viewModel.IsFocusResultToastVisible);
        Assert.Equal(NavigationPage.Home, viewModel.CurrentPage);
        Assert.Null(session.LastCompletion);
    }

    [Fact]
    public void NavigateCommand_SelectsDestinationAndUpdatesTitle()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var settings = new NavigationItemViewModel(NavigationPage.Settings, "Settings", "S");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home, settings], account, homePage);

        viewModel.NavigateCommand.Execute(settings);

        Assert.False(home.IsSelected);
        Assert.True(settings.IsSelected);
        Assert.Equal("Settings", viewModel.CurrentPageTitle);
        Assert.Equal(NavigationPage.Settings, viewModel.CurrentPage);
    }

    [Fact]
    public void EmptyHomeTargetAction_ClosesPickerAndOpensSharedGoalCreationFlow()
    {
        var targetModal = new FocusTargetModalViewModel(useSampleData: false);
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25)],
            focusTargetModal: targetModal);
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var statistics = new NavigationItemViewModel(NavigationPage.Statistics, "Statistics", "S");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var statisticsPage = new StatisticsOverviewViewModel(useSampleData: false, deferInitialization: true);
        var viewModel = CreateMainWindow(
            [home, statistics], account, homePage, statisticsPage: statisticsPage);
        targetModal.Open();

        targetModal.CreateNewTargetCommand.Execute(null);

        Assert.False(targetModal.IsOpen);
        Assert.Equal(NavigationPage.Statistics, viewModel.CurrentPage);
        Assert.True(statistics.IsSelected);
        Assert.True(statisticsPage.IsGoalsSelected);
        Assert.True(statisticsPage.IsCreateGoalDialogOpen);
        Assert.Empty(targetModal.Targets);
        Assert.Empty(statisticsPage.Goals);

        statisticsPage.NewGoalName = "统一入口创建";
        statisticsPage.ConfirmCreateGoalCommand.Execute(null);

        Assert.Equal("统一入口创建", Assert.Single(statisticsPage.Goals).Name);
        Assert.False(statisticsPage.IsCreateGoalDialogOpen);
    }

    [Fact]
    public void AddBlockingRuleFromEmptyHomeCard_NavigatesThroughMainWindowBlockingNavigation()
    {
        var homeNavigation = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var blockingNavigation = new NavigationItemViewModel(NavigationPage.Blocking, "Blocking", "B");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25)]);
        var viewModel = CreateMainWindow(
            [homeNavigation, blockingNavigation], account, homePage);

        homePage.OpenBlockedContentCommand.Execute(null);

        Assert.Equal(NavigationPage.Blocking, viewModel.CurrentPage);
        Assert.False(homeNavigation.IsSelected);
        Assert.True(blockingNavigation.IsSelected);
        Assert.False(homePage.BlockedContentModal.IsOpen);
        Assert.True(viewModel.BlockingPage.IsWebsitesSelected);
    }

    [Fact]
    public void ManageNextAutomaticRule_NavigatesToSettingsAndHighlightsTheExactRuleId()
    {
        var homeNavigation = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var settingsNavigation = new NavigationItemViewModel(NavigationPage.Settings, "Settings", "S");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel(
            [new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25)]);
        var settingsPage = new SettingsPageViewModel([], []);
        var laterRule = new AutomaticRuleItemViewModel(
            Guid.NewGuid(), "Daily", "11:00 – 12:00",
            Enum.GetNames<DayOfWeek>(), 660, 720);
        var nextRule = new AutomaticRuleItemViewModel(
            Guid.NewGuid(), "Daily", "09:00 – 10:00",
            Enum.GetNames<DayOfWeek>(), 540, 600);
        settingsPage.AutomaticRules.Add(laterRule);
        settingsPage.AutomaticRules.Add(nextRule);
        var viewModel = CreateMainWindow(
            [homeNavigation, settingsNavigation], account, homePage, settingsPage);
        homePage.UpdateAutomaticRules(
            settingsPage.AutomaticRules,
            new DateTime(2026, 8, 17, 8, 0, 0));

        homePage.ManageNextAutomaticRuleCommand.Execute(null);

        Assert.Equal(NavigationPage.Settings, viewModel.CurrentPage);
        Assert.True(settingsNavigation.IsSelected);
        Assert.True(nextRule.IsNavigationHighlighted);
        Assert.False(laterRule.IsNavigationHighlighted);
    }

    [Fact]
    public void SelectDurationCommand_SelectsOnlyRequestedDuration()
    {
        var first = new HomeDurationOptionViewModel("25 minutes", string.Empty, true);
        var second = new HomeDurationOptionViewModel("50 minutes", string.Empty);
        var viewModel = new HomePageViewModel([first, second]);

        viewModel.SelectDurationCommand.Execute(second);

        Assert.True(first.IsSelected);
        Assert.False(second.IsSelected);
        Assert.False(first.IsCurrent);
        Assert.True(second.IsCurrent);
        Assert.Same(second, viewModel.CurrentDurationOption);
        Assert.Single(viewModel.DurationOptions.Where(option => option.IsCurrent));

        viewModel.StartFocusCommand.Execute(null);

        Assert.Equal(second.Minutes * 60, viewModel.FocusSession.TotalFocusSeconds);
    }

    [Fact]
    public void SelectDurationCommand_PublishesOnlyTheCompletedSelection()
    {
        var first = new HomeDurationOptionViewModel("30", string.Empty, true, 30);
        var second = new HomeDurationOptionViewModel("60", string.Empty, true, 60);
        var viewModel = new HomePageViewModel([first, second]);
        var changeCount = 0;
        HomeDurationOptionViewModel? currentAtNotification = null;
        viewModel.DurationOptionsChanged += (_, _) =>
        {
            changeCount++;
            currentAtNotification = viewModel.CurrentDurationOption;
        };

        viewModel.SelectDurationCommand.Execute(second);

        Assert.Equal(1, changeCount);
        Assert.Same(second, currentAtNotification);
        Assert.Equal(60, viewModel.CurrentDurationOption.Minutes);
    }

    [Fact]
    public void CustomDuration_OpensModalAndAddsCommonDuration()
    {
        var first = new HomeDurationOptionViewModel("25 minutes", string.Empty, true);
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel([first, custom]);

        viewModel.SelectDurationCommand.Execute(custom);

        Assert.True(viewModel.CustomTimeModal.IsOpen);

        var changeCount = 0;
        viewModel.DurationOptionsChanged += (_, _) => changeCount++;
        viewModel.CustomTimeModal.Minutes = 90;
        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.True(viewModel.CustomTimeModal.IsOpen);
        Assert.True(first.IsSelected);
        Assert.False(custom.IsSelected);
        var added = Assert.Single(viewModel.DurationOptions.Where(option => option.Minutes == 90));
        Assert.Equal("90 分钟", added.Label);
        Assert.False(added.IsSelected);
        Assert.False(added.IsCurrent);
        Assert.Same(first, viewModel.CurrentDurationOption);
        Assert.Single(viewModel.DurationOptions.Where(option => option.IsCurrent));
        Assert.Equal(1, changeCount);

        viewModel.CustomTimeModal.CancelCommand.Execute(null);
        Assert.False(viewModel.CustomTimeModal.IsOpen);
    }

    [Fact]
    public void CustomDuration_OpensEmptyAndClampsTheUpperBoundaryInRealTime()
    {
        var viewModel = new HomePageViewModel(
            [
                new HomeDurationOptionViewModel("30", string.Empty, true, 30),
                new HomeDurationOptionViewModel("Custom", "clock")
            ]);

        viewModel.CustomTimeModal.Open();

        Assert.Equal(string.Empty, viewModel.CustomTimeModal.MinutesInput);
        Assert.False(viewModel.CustomTimeModal.IsDurationValid);
        Assert.False(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));

        viewModel.CustomTimeModal.MinutesInput = string.Empty;
        Assert.False(viewModel.CustomTimeModal.IsDurationValid);
        Assert.False(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));

        viewModel.CustomTimeModal.MinutesInput = "4";
        Assert.False(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));

        viewModel.CustomTimeModal.MinutesInput = "5";
        Assert.True(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));

        viewModel.CustomTimeModal.MinutesInput = "480";
        Assert.True(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));

        viewModel.CustomTimeModal.MinutesInput = "481";
        Assert.Equal("480", viewModel.CustomTimeModal.MinutesInput);
        Assert.True(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public void CustomDuration_AboveMaximumAddsOnlyTheCorrectedOption()
    {
        var common = new HomeDurationOptionViewModel("30", string.Empty, true, 30);
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel([common, custom]);
        viewModel.CustomTimeModal.Open();
        viewModel.CustomTimeModal.MinutesInput = "481";

        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.DoesNotContain(viewModel.DurationOptions, option => option.Minutes == 481);
        Assert.Contains(viewModel.DurationOptions, option => option.Minutes == 480);
        Assert.Equal(string.Empty, viewModel.CustomTimeModal.MinutesInput);
    }

    [Fact]
    public void CustomDuration_SelectingCommonTimeLeavesTheInputUnchanged()
    {
        var common = new HomeDurationOptionViewModel("60", string.Empty, false, 60);
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel([common, custom]);
        viewModel.CustomTimeModal.Open();

        viewModel.CustomTimeModal.SelectTimeCommand.Execute(common);

        Assert.Equal(string.Empty, viewModel.CustomTimeModal.MinutesInput);
        Assert.False(viewModel.CustomTimeModal.ConfirmCommand.CanExecute(null));
        Assert.False(common.IsSelected);
    }

    [Fact]
    public void HomeShowsSelectedCommonDurationsAndAlwaysKeepsCustomEntry()
    {
        var first = new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25);
        var second = new HomeDurationOptionViewModel("50 minutes", string.Empty, false, 50);
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel([first, second, custom]);

        Assert.Equal(["25 minutes", "Custom"], viewModel.VisibleDurationOptions.Select(option => option.Label));

        viewModel.CustomTimeModal.SelectTimeCommand.Execute(viewModel.CustomTimeModal.CommonTimes.Single(option => option.Minutes == 50));
        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.Equal(["25 minutes", "50 minutes", "Custom"], viewModel.VisibleDurationOptions.Select(option => option.Label));
    }

    [Fact]
    public void HomeAppendsSmallerCustomTimeInSelectionOrder()
    {
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel(
        [
            new HomeDurationOptionViewModel("60", string.Empty, true, 60),
            new HomeDurationOptionViewModel("90", string.Empty, true, 90),
            new HomeDurationOptionViewModel("180", string.Empty, true, 180),
            custom
        ]);

        viewModel.CustomTimeModal.Open();
        viewModel.CustomTimeModal.Minutes = 5;
        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);
        Assert.Equal([60, 90, 180], viewModel.VisibleDurationOptions.Where(option => option.Icon.Length == 0).Select(option => option.Minutes));
        viewModel.CustomTimeModal.SelectTimeCommand.Execute(viewModel.CustomTimeModal.CommonTimes.Single(option => option.Minutes == 5));
        Assert.Equal([5, 60, 90, 180], viewModel.VisibleDurationOptions.Take(4).Select(option => option.Minutes));
        Assert.Same(custom, viewModel.VisibleDurationOptions[^1]);
    }

    [Fact]
    public void HomeDisplaysNumericOrderWhileRestoringSavedSelectionAge()
    {
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel(
        [
            new HomeDurationOptionViewModel("30", string.Empty, true, 30),
            custom
        ]);

        viewModel.ApplyDurationPresets(
        [
            new LocalDurationPresetDto(Guid.NewGuid(), 60, true, false, 0),
            new LocalDurationPresetDto(Guid.NewGuid(), 90, true, false, 1),
            new LocalDurationPresetDto(Guid.NewGuid(), 180, true, false, 2),
            new LocalDurationPresetDto(Guid.NewGuid(), 5, true, true, 3)
        ]);

        Assert.Equal([5, 60, 90, 180], viewModel.VisibleDurationOptions.Take(4).Select(option => option.Minutes));
        viewModel.CustomTimeModal.Open();
        Assert.Equal([60, 90, 180, 5], viewModel.CustomTimeModal.SelectedMinutes);
        Assert.Equal(5, viewModel.CurrentDurationOption.Minutes);
        Assert.Single(viewModel.DurationOptions.Where(option => option.IsCurrent));
        Assert.Same(custom, viewModel.VisibleDurationOptions[^1]);
    }

    [Fact]
    public void DeletingCommonDurationRemovesItFromHomeAndModal()
    {
        var first = new HomeDurationOptionViewModel("25 minutes", string.Empty, true, 25);
        var viewModel = new HomePageViewModel([first]);
        var common = viewModel.CustomTimeModal.CommonTimes.Single();

        viewModel.CustomTimeModal.DeleteTimeCommand.Execute(common);

        Assert.Empty(viewModel.CustomTimeModal.CommonTimes);
        Assert.Equal(["自定义"], viewModel.VisibleDurationOptions.Select(option => option.Label));
    }

    [Fact]
    public void SelectingFifthCommonDurationRotatesOutOldestSelectedDuration()
    {
        var options = new[]
        {
            new HomeDurationOptionViewModel("25", string.Empty, true, 25),
            new HomeDurationOptionViewModel("50", string.Empty, true, 50),
            new HomeDurationOptionViewModel("90", string.Empty, true, 90),
            new HomeDurationOptionViewModel("180", string.Empty, true, 180),
            new HomeDurationOptionViewModel("360", string.Empty, false, 360),
            new HomeDurationOptionViewModel("Custom", "clock")
        };
        var viewModel = new HomePageViewModel(options);
        var newTime = viewModel.CustomTimeModal.CommonTimes.Single(option => option.Minutes == 360);

        viewModel.CustomTimeModal.SelectTimeCommand.Execute(newTime);
        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.Equal(["50", "90", "180", "360", "Custom"], viewModel.VisibleDurationOptions.Select(option => option.Label));
        Assert.True(newTime.IsSelected);
        Assert.True(newTime.IsCurrent);
        Assert.False(options[0].IsSelected);
    }

    [Fact]
    public void AddingTenthCommonDurationFailsWithoutResettingInput()
    {
        var options = Enumerable.Range(1, 9)
            .Select(minutes => new HomeDurationOptionViewModel(minutes.ToString(), string.Empty, minutes == 1, minutes))
            .ToList();
        options.Add(new HomeDurationOptionViewModel("Custom", "clock"));
        var viewModel = new HomePageViewModel(options);
        viewModel.CustomTimeModal.Open();
        viewModel.CustomTimeModal.Minutes = 999;

        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.Equal(480, viewModel.CustomTimeModal.Minutes);
        Assert.Equal("已达到上限（9/9）", viewModel.CustomTimeModal.InputMessage);
        Assert.True(viewModel.CustomTimeModal.IsOpen);
        Assert.Equal(9, viewModel.CustomTimeModal.CommonTimes.Count);
    }

    [Fact]
    public void ClickingDisplayedCommonDurationTogglesHomeVisibilityWithoutDeletingIt()
    {
        var first = new HomeDurationOptionViewModel("25", string.Empty, true, 25);
        var second = new HomeDurationOptionViewModel("50", string.Empty, true, 50);
        var custom = new HomeDurationOptionViewModel("Custom", "clock");
        var viewModel = new HomePageViewModel([first, second, custom]);

        viewModel.CustomTimeModal.SelectTimeCommand.Execute(first);
        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.False(first.IsSelected);
        Assert.Contains(first, viewModel.CustomTimeModal.CommonTimes);
        Assert.Equal(["50", "Custom"], viewModel.VisibleDurationOptions.Select(option => option.Label));
        Assert.True(second.IsCurrent);
        Assert.Same(second, viewModel.CurrentDurationOption);
        Assert.Single(viewModel.DurationOptions.Where(option => option.IsCurrent));

        viewModel.CustomTimeModal.SelectTimeCommand.Execute(first);
        viewModel.CustomTimeModal.ConfirmCommand.Execute(null);

        Assert.True(first.IsSelected);
        Assert.Equal(["25", "50", "Custom"], viewModel.VisibleDurationOptions.Select(option => option.Label));
    }

    [Fact]
    public async Task SuccessfulLogin_UpdatesAccountStateAndOpensAccountPanelInsteadOfModal()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home], account, homePage);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email("123");
        viewModel.AuthModal.LoginPassword = "123";

        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();

        Assert.True(viewModel.IsLoggedIn);
        Assert.False(viewModel.AuthModal.IsOpen);

        viewModel.OpenAuthCommand.Execute(null);

        Assert.False(viewModel.AuthModal.IsOpen);
        Assert.True(viewModel.IsAccountPanelOpen);
        Assert.Equal("123@focusapp.local", viewModel.CurrentUserEmail);
    }

    [Fact]
    public async Task Logout_ClosesAccountPanelAndRestoresGuestLoginFlow()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home], account, homePage);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email("123");
        viewModel.AuthModal.LoginPassword = "123";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        viewModel.OpenAuthCommand.Execute(null);

        viewModel.LogoutCommand.Execute(null);

        Assert.False(viewModel.IsLoggedIn);
        Assert.False(viewModel.IsAccountPanelOpen);

        viewModel.OpenAuthCommand.Execute(null);

        Assert.True(viewModel.AuthModal.IsOpen);
    }

    [Fact]
    public async Task OpenVip_ClosesAccountPanelWithoutOpeningAnIntermediateModal()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home], account, homePage);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email("123");
        viewModel.AuthModal.LoginPassword = "123";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        viewModel.OpenAuthCommand.Execute(null);

        viewModel.OpenVipCommand.Execute(null);
        viewModel.OpenVipCommand.Execute(null);

        Assert.False(viewModel.IsAccountPanelOpen);
        Assert.False(viewModel.VipModal.IsOpen);
    }

    [Fact]
    public async Task OpenAccountSync_ClosesAccountPanelAndOpensModal()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var account = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home], account, homePage);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email("123");
        viewModel.AuthModal.LoginPassword = "123";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        viewModel.OpenAuthCommand.Execute(null);

        viewModel.OpenAccountSyncCommand.Execute(null);

        Assert.False(viewModel.IsAccountPanelOpen);
        Assert.True(viewModel.AccountSyncModal.IsOpen);
        Assert.Equal("1***@focusapp.local", viewModel.AccountSyncModal.MaskedEmail);
    }

    [Theory]
    [InlineData("123", "123", MembershipType.Normal, false)]
    [InlineData("456", "456", MembershipType.Annual, true)]
    [InlineData("789", "789", MembershipType.Lifetime, true)]
    public async Task Login_UpdatesMembershipStateAndRoutesMembershipEntry(
        string account,
        string password,
        MembershipType expectedMembership,
        bool expectedVip)
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var accountNavigation = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home], accountNavigation, homePage);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email(account);
        viewModel.AuthModal.LoginPassword = password;
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();

        Assert.Equal(expectedMembership, viewModel.MembershipType);
        Assert.Equal(expectedVip, viewModel.IsVipMember);
        Assert.Equal(expectedVip, viewModel.StatisticsPage.CanViewDailyFocusRecord);
        Assert.Equal(expectedVip, viewModel.StatisticsPage.CanViewGoalInvestmentDetails);
        Assert.Equal(expectedVip, viewModel.SettingsPage.CanUseForcedMode);

        viewModel.OpenAuthCommand.Execute(null);
        viewModel.OpenVipCommand.Execute(null);

        // The account menu always opens the website directly, for every tier.
        Assert.False(viewModel.VipModal.IsOpen);
        Assert.False(viewModel.IsAccountPanelOpen);
    }

    [Fact]
    public async Task Logout_ResetsMembershipToNormal()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var accountNavigation = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home], accountNavigation, homePage);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email("789");
        viewModel.AuthModal.LoginPassword = "789";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        viewModel.LogoutCommand.Execute(null);

        Assert.False(viewModel.IsLoggedIn);
        Assert.Equal(MembershipType.Normal, viewModel.MembershipType);
        Assert.False(viewModel.IsVipMember);
        Assert.False(viewModel.StatisticsPage.CanViewDailyFocusRecord);
        Assert.False(viewModel.StatisticsPage.CanViewGoalInvestmentDetails);
        Assert.False(viewModel.SettingsPage.CanUseForcedMode);
    }

    [Fact]
    public async Task AccountDeletionWebsiteEntry_KeepsTheActiveAccountAndPage()
    {
        var home = new NavigationItemViewModel(NavigationPage.Home, "Home", "H");
        var settings = new NavigationItemViewModel(NavigationPage.Settings, "Settings", "S");
        var accountNavigation = new NavigationItemViewModel(NavigationPage.Account, "Account", "A");
        var homePage = new HomePageViewModel([new HomeDurationOptionViewModel("25 minutes", string.Empty)]);
        var viewModel = CreateMainWindow([home, settings], accountNavigation, homePage);
        viewModel.NavigateCommand.Execute(settings);
        viewModel.OpenAuthCommand.Execute(null);
        viewModel.AuthModal.LoginAccount = FakeAccountClient.Email("789");
        viewModel.AuthModal.LoginPassword = "789";
        await ((AsyncCommand)viewModel.AuthModal.LoginCommand).ExecuteAsync();
        viewModel.OpenAccountSyncCommand.Execute(null);
        viewModel.AccountSyncModal.OpenAccountWebsiteCommand.Execute("DeleteAccount");

        Assert.True(viewModel.IsLoggedIn);
        Assert.True(viewModel.AccountSyncModal.IsOpen);
        Assert.Equal("该功能将在官网开放，敬请期待", viewModel.AccountSyncModal.WebsiteStatus);
        Assert.Equal(NavigationPage.Settings, viewModel.CurrentPage);
        Assert.Equal("789@focusapp.local", viewModel.CurrentUserEmail);
        Assert.Equal(MembershipType.Lifetime, viewModel.MembershipType);
    }
    private static MainWindowViewModel CreateMainWindow(
        IEnumerable<NavigationItemViewModel> primaryNavigationItems,
        NavigationItemViewModel accountNavigationItem, HomePageViewModel homePage,
        SettingsPageViewModel? settingsPage = null, BlockingPageViewModel? blockingPage = null,
        StatisticsOverviewViewModel? statisticsPage = null,
        FocusApp.Desktop.Services.DesktopServiceConnection? serviceConnection = null,
        FocusApp.Desktop.Services.IAudioService? audioService = null,
        BrowserExtensionModalViewModel? browserExtensionModal = null) =>
        new(primaryNavigationItems, accountNavigationItem, homePage, settingsPage, blockingPage,
            statisticsPage, serviceConnection, audioService, browserExtensionModal, new FakeAccountClient());
}
