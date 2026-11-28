using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FocusApp.Contracts;
using FocusApp.Desktop.Models;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.ViewModels;

namespace FocusApp.Desktop;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private DesktopServiceConnection? _serviceConnection;
    private DesktopAccessControlBridge? _accessControlBridge;
    private DesktopFocusSessionBridge? _focusSessionBridge;
    private IconService? _iconService;
    private FocusRecordsExporter? _focusRecordsExporter;
    private MainWindowViewModel? _mainViewModel;

    public App()
    {
        DesktopDiagnostics.Initialize();
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += AppDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        DesktopDiagnostics.RecordAction("Application.Start");
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        DesktopDiagnostics.RecordException("DispatcherUnhandledException", e.Exception);
        // Observe only: WPF retains its default unhandled-exception policy.
    }

    private void AppDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            DesktopDiagnostics.RecordException("AppDomain.UnhandledException", exception, e.IsTerminating);
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DesktopDiagnostics.RecordException("TaskScheduler.UnobservedTaskException", e.Exception);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\FocusApp.Desktop", out var acquired);
        _ownsSingleInstanceMutex = acquired;
        if (!acquired)
        {
            Shutdown();
            return;
        }

#if DEBUG
        EventManager.RegisterClassHandler(
            typeof(MainWindow),
            Keyboard.PreviewKeyDownEvent,
            new KeyEventHandler(HandleDebugPreviewKeyDown));
#endif

        var primaryNavigationItems = new[]
        {
            CreateNavigationItem(NavigationPage.Home, "NavigationHome", "NavigationHomeIcon"),
            CreateNavigationItem(NavigationPage.Blocking, "NavigationBlocking", "NavigationBlockingIcon"),
            CreateNavigationItem(NavigationPage.Statistics, "NavigationStatistics", "NavigationStatisticsIcon"),
            CreateNavigationItem(NavigationPage.Settings, "NavigationSettings", "NavigationSettingsIcon")
        };
        var accountNavigationItem = CreateNavigationItem(
            NavigationPage.Account,
            "NavigationAccount",
            "NavigationAccountIcon");

        _serviceConnection = new DesktopServiceConnection();
        _serviceConnection.EnableAccountIsolation();
        _serviceConnection.AccessBlocked += ServiceConnection_AccessBlocked;
        _focusRecordsExporter = new FocusRecordsExporter(
            _serviceConnection,
            new FocusExportDataService(),
            new ExcelExportService());
        _iconService = new IconService();

        var mainViewModel = new MainWindowViewModel(
            primaryNavigationItems,
            accountNavigationItem,
            CreateHomePageViewModel(),
            CreateSettingsPageViewModel(),
            CreateBlockingPageViewModel(),
            new StatisticsOverviewViewModel(useSampleData: false, deferInitialization: true),
            _serviceConnection,
            new AudioService());
        _mainViewModel = mainViewModel;
        BlockedAccessNotificationService.SetFocusSession(mainViewModel.HomePage.FocusSession);
        BlockedAccessNotificationService.ConfigureWebsiteIcons(_iconService, mainViewModel.BlockingPage.Websites);
        _accessControlBridge = new DesktopAccessControlBridge(
            mainViewModel.HomePage.FocusSession,
            mainViewModel.BlockingPage,
            _serviceConnection);
        mainViewModel.BlockingPage.UseLocalWebsiteCreation(() => mainViewModel.IsVipMember,
            _accessControlBridge.PersistNewWebsiteAsync);
        _focusSessionBridge = new DesktopFocusSessionBridge(
            mainViewModel.HomePage,
            _serviceConnection,
            _accessControlBridge);
        mainViewModel.FinishAccountWritesAsync = async () =>
        {
            await _focusSessionBridge.FinishPendingTasksAsync();
            if (!_serviceConnection.IsConnected) return;
            try { await _accessControlBridge.PersistRulesNowAsync(); }
            catch (Exception error) when (error is IpcConnectionException or IpcRemoteException)
            { DesktopDiagnostics.RecordException("Account.FinishRuleWrites", error); }
        };

        MainWindow = new MainWindow
        {
            DataContext = mainViewModel,
            FinishLocalRuleWritesAsync = PrepareExitAsync,
            KeepInTrayOnClose = TrayAgentLauncher.EnsureRunning
        };
        MainWindow.Show();
        TrayAgentLauncher.EnsureRunning();

        // Let WPF render the first frame before opening the pipe and applying
        // the initial snapshot. This keeps cold-start input and animations
        // responsive while the backend connection is established.
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ContextIdle,
            new Action(() =>
            {
                _ = _serviceConnection.StartAsync();
                mainViewModel.StartCloudConnectionMonitoring();
                _ = mainViewModel.SoftwareUpdates.InitializeOnStartupAsync();
            }));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DesktopDiagnostics.RecordAction("Application.Exit", $"ExitCode={e.ApplicationExitCode}");
        _mainViewModel?.StopCloudConnectionMonitoring();
        _mainViewModel?.SoftwareUpdates.Dispose();
        _mainViewModel?.RecordRecovery?.CompletePendingDiskWrite();
        _mainViewModel = null;
        BlockedAccessNotificationService.Shutdown();
        _focusSessionBridge?.Dispose();
        _accessControlBridge?.Dispose();
        if (_serviceConnection is not null)
        {
            // The normal close path drains this while the dispatcher is still running.
            Task.Run(async () => await _serviceConnection.DisposeAsync()).GetAwaiter().GetResult();
        }

        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        _ownsSingleInstanceMutex = false;

        base.OnExit(e);
        DispatcherUnhandledException -= App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= AppDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException -= TaskScheduler_UnobservedTaskException;
    }

    private async Task PrepareExitAsync()
    {
        try
        {
            if (_mainViewModel is not null) await _mainViewModel.PrepareForApplicationExitAsync();
            if (_focusSessionBridge is not null) await _focusSessionBridge.FinishPendingTasksAsync();
            if (_accessControlBridge is not null) await _accessControlBridge.PersistRulesNowAsync();
            _mainViewModel?.RecordRecovery?.CompletePendingDiskWrite();
        }
        catch
        {
            _mainViewModel?.CancelApplicationExit();
            throw;
        }
        _mainViewModel?.CompleteApplicationExit();
        _focusSessionBridge?.Dispose();
        _accessControlBridge?.Dispose();
        if (_serviceConnection is not null) await _serviceConnection.DisposeAsync();
    }

    private void ServiceConnection_AccessBlocked(object? sender, AccessBlockedEvent e)
    {
        BlockedAccessNotificationService.Show(new BlockedAccessNotificationData(
            e.RuleName,
            e.Target,
            e.Kind == BlockedTargetKind.Website ? "Website" : "Application"),
            notificationsEnabled: _serviceConnection?.State?.Settings.WindowsNotificationsEnabled != false);
    }

#if DEBUG
    private static void HandleDebugPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.B || Keyboard.Modifiers != ModifierKeys.Control)
        {
            return;
        }

        BlockedAccessNotificationService.Show(new BlockedAccessNotificationData(
            Name: "百度",
            Address: "www.baidu.com",
            Type: "Website"));
        e.Handled = true;
    }
#endif

    private HomePageViewModel CreateHomePageViewModel()
    {
        return new HomePageViewModel(
        [
            new HomeDurationOptionViewModel("30 分钟", string.Empty, true, 30),
            new HomeDurationOptionViewModel("60 分钟", string.Empty, true, 60),
            new HomeDurationOptionViewModel((string)FindResource("HomeDuration90"), string.Empty, false, 90),
            new HomeDurationOptionViewModel("180 分钟", string.Empty, true, 180),
            new HomeDurationOptionViewModel((string)FindResource("HomeDurationCustom"), "\uE823", false, 0)
        ],
        focusTargetModal: new FocusTargetModalViewModel(useSampleData: false));
    }

    private BlockingPageViewModel CreateBlockingPageViewModel()
    {
        IEnumerable<(string Name, string Address, bool Enabled)> websiteData = [];
        IEnumerable<(string Name, string Path, bool Enabled)> applicationData = [];
        return new BlockingPageViewModel(
            websiteData.Select(item => new BlockingWebsiteItemViewModel(Guid.NewGuid(), item.Item1, item.Item2, item.Item3)),
            applicationData.Select(item => new BlockingApplicationItemViewModel(Guid.NewGuid(), item.Item1, item.Item2, item.Item3)),
            (string)FindResource("BlockingWebsiteCountTemplate"),
            (string)FindResource("BlockingApplicationCountTemplate"),
            recentProgramSource: new WindowsRecentProgramSource(),
            faviconService: _iconService,
            programIconService: _iconService);
    }

    private SettingsPageViewModel CreateSettingsPageViewModel()
    {
        return new SettingsPageViewModel(
        [
            CreateSettingsToggleItem("LaunchAtStartup", "SettingsLaunchAtStartup", "SettingsLaunchAtStartupDescription", "\uE7E8", false),
            CreateSettingsToggleItem("FloatingWindow", "SettingsFloatingWindow", "SettingsFloatingWindowDescription", "\uE737", true),
            CreateSettingsToggleItem("WindowsNotifications", "SettingsWindowsNotifications", "SettingsWindowsNotificationsDescription", "\uE7ED", true),
            CreateSettingsToggleItem("FocusSound", "SettingsFocusSound", "SettingsFocusSoundDescription", "\uE8D6", true),
            CreateSettingsToggleItem("AutomaticBlocking", "SettingsAutomaticBlocking", "SettingsAutomaticBlockingDescription", "\uEA39", false),
            CreateSettingsToggleItem("ForcedMode", "SettingsForcedMode", "SettingsForcedModeDescription", "\uE83D", false, false)
        ],
        [
            CreateSettingsEntryItem("ExportRecords", "SettingsExportRecords", "SettingsExportRecordsDescription", "\uE898"),
            CreateSettingsEntryItem("About", "SettingsAbout", "SettingsAboutDescription", "\uE946", false)
        ],
        CreateAutomaticRuleModalViewModel(),
        (string)FindResource("AutomaticRuleDaily"),
        exportRecordsModal: _focusRecordsExporter is null
            ? null
            : new ExportRecordsModalViewModel(_focusRecordsExporter));
    }

    private AutomaticRuleModalViewModel CreateAutomaticRuleModalViewModel()
    {
        return new AutomaticRuleModalViewModel(
        [
            CreateWeekday("Monday", "AutomaticRuleMonday", "AutomaticRuleMondayShort", true),
            CreateWeekday("Tuesday", "AutomaticRuleTuesday", "AutomaticRuleTuesdayShort", false),
            CreateWeekday("Wednesday", "AutomaticRuleWednesday", "AutomaticRuleWednesdayShort", true),
            CreateWeekday("Thursday", "AutomaticRuleThursday", "AutomaticRuleThursdayShort", false),
            CreateWeekday("Friday", "AutomaticRuleFriday", "AutomaticRuleFridayShort", true),
            CreateWeekday("Saturday", "AutomaticRuleSaturday", "AutomaticRuleSaturdayShort", false),
            CreateWeekday("Sunday", "AutomaticRuleSunday", "AutomaticRuleSundayShort", false)
        ]);
    }

    private WeekdayOptionViewModel CreateWeekday(
        string key,
        string displayNameResourceKey,
        string shortNameResourceKey,
        bool isSelected)
    {
        return new WeekdayOptionViewModel(
            key,
            (string)FindResource(displayNameResourceKey),
            (string)FindResource(shortNameResourceKey),
            isSelected);
    }

    private SettingsToggleItemViewModel CreateSettingsToggleItem(
        string key,
        string titleResourceKey,
        string descriptionResourceKey,
        string icon,
        bool isEnabled,
        bool hasSeparator = true)
    {
        return new SettingsToggleItemViewModel(
            key,
            (string)FindResource(titleResourceKey),
            (string)FindResource(descriptionResourceKey),
            icon,
            isEnabled,
            hasSeparator);
    }

    private SettingsEntryItemViewModel CreateSettingsEntryItem(
        string key,
        string titleResourceKey,
        string descriptionResourceKey,
        string icon,
        bool hasSeparator = true)
    {
        return new SettingsEntryItemViewModel(
            key,
            (string)FindResource(titleResourceKey),
            (string)FindResource(descriptionResourceKey),
            icon,
            hasSeparator);
    }

    private NavigationItemViewModel CreateNavigationItem(
        NavigationPage page,
        string titleResourceKey,
        string iconResourceKey)
    {
        return new NavigationItemViewModel(
            page,
            (string)FindResource(titleResourceKey),
            (string)FindResource(iconResourceKey));
    }
}
