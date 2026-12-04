using FocusApp.Desktop.Services.Cloud;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using FocusApp.Contracts;
using FocusApp.Core;
using FocusApp.Desktop.Services;

namespace FocusApp.Desktop.ViewModels;

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private NavigationItemViewModel _currentNavigationItem;
    private bool _isLoggedIn;
    private bool _isLoggingOut;
    private bool _pendingLocalSessionEnd;
    private bool _preparingSessionEnd;
    private bool _finishingSessionEnd;
    private ICloudSessionEvents? _sessionEvents;
    private bool _isAccountPanelOpen;
    private string _currentAccount = string.Empty;
    private MembershipType _membershipType = MembershipType.Normal;
    private readonly bool _usesSignedMembership;
    private readonly DispatcherTimer _automaticBlockingTimer;
    private readonly SemaphoreSlim _targetPersistenceGate = new(1, 1);
    private readonly SemaphoreSlim _settingsPersistenceGate = new(1, 1);
    private readonly SemaphoreSlim _normalFocusPersistenceGate = new(1, 1);
    private readonly SemaphoreSlim _automaticRulesPersistenceGate = new(1, 1);
    private readonly DispatcherTimer _focusCheckpointTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private CheckpointNormalFocusCommand? _lastFocusCheckpoint;
    private Guid? _normalFocusSessionId;
    private Guid _normalFocusBindingId;
    public LocalFocusRecordRecovery? RecordRecovery { get; }
    public FocusUploadCoordinator? FocusUploads { get; }
    internal Func<Task>? FinishAccountWritesAsync { get; set; }
    private DateTimeOffset? _normalFocusStartedAtUtc;
    private readonly IAudioService? _audioService;
    private bool _isCompletionReminderVisible;
    private string _completionReminderDuration = string.Empty;
    private string _completionReminderTimeRange = string.Empty;
    private string _completionReminderDetail = string.Empty;
    private readonly DispatcherTimer _focusResultToastTimer;
    private readonly CloudConnectionMonitor? _cloudConnectionMonitor;
    private readonly DispatcherTimer? _accountCheckTimer;
    private long? _lastAccountCheckAt;
    private bool _accountCheckInProgress;
    private bool _isFocusResultToastVisible;
    private string _focusResultToastTitle = string.Empty;
    private string _focusResultToastSubtitle = string.Empty;
    private string _focusResultToastIconSource = string.Empty;
    private FocusResultKind _focusResultToastKind;
    private LocalDataSnapshotDto? _pendingServiceState;
    private bool _serviceStateApplyScheduled;
    private int _pendingFocusTaskWrites;
    private int _pendingAutomaticRuleWrites;
    private int _pendingDurationPresetWrites;
    private int _pendingFocusThemeWrites;
    private int _pendingFocusCharacterWrites;
    private int _pendingFocusFeatureWrites;

    public MainWindowViewModel(
        IEnumerable<NavigationItemViewModel> primaryNavigationItems,
        NavigationItemViewModel accountNavigationItem,
        HomePageViewModel homePage,
        SettingsPageViewModel? settingsPage = null,
        BlockingPageViewModel? blockingPage = null,
        StatisticsOverviewViewModel? statisticsPage = null,
        DesktopServiceConnection? serviceConnection = null,
        IAudioService? audioService = null,
        BrowserExtensionModalViewModel? browserExtensionModal = null,
        IAccountClient? accountClient = null,
        SoftwareUpdateViewModel? softwareUpdates = null)
    {
        PrimaryNavigationItems = new ReadOnlyCollection<NavigationItemViewModel>(
            primaryNavigationItems.ToList());

        if (PrimaryNavigationItems.Count == 0)
        {
            throw new ArgumentException("At least one primary navigation item is required.", nameof(primaryNavigationItems));
        }

        AccountNavigationItem = accountNavigationItem;
        BrowserExtensionModal = browserExtensionModal ?? new BrowserExtensionModalViewModel();
        HomePage = homePage;
        SoftwareUpdates = softwareUpdates ?? new SoftwareUpdateViewModel(() => HomePage.FocusSession.IsFocusing || HomePage.FocusSession.IsPreparing);
        AboutAppModal = new AboutAppModalViewModel();
        HomePage.ResolveInterruptedFocus = ResolveInterruptedFocusAsync;
        _focusCheckpointTimer.Tick += async (_, _) => await SaveFocusCheckpointAsync();
        StatisticsPage = statisticsPage ?? new StatisticsOverviewViewModel();
        StatisticsPage.SetUserAccess(IsLoggedIn, IsVipMember, Membership?.HasResolvedStatus ?? true);
        SettingsPage = settingsPage ?? new SettingsPageViewModel([], []);
        SettingsPage.BrowserExtension = BrowserExtensionModal;
        BlockingPage = blockingPage ?? new BlockingPageViewModel([], [], "Added websites: {0}", "Added applications: {0}");
        ServiceConnection = serviceConnection;
        HomePage.IsRecoveryServiceConnected = ServiceConnection?.IsConnected == true;
        _audioService = audioService;
        if (ServiceConnection is not null)
        {
            ServiceConnection.PropertyChanged += ServiceConnection_PropertyChanged;
            ServiceConnection.StateChanged += ServiceConnection_StateChanged;
            ServiceConnection.AccountScopeChanged += (_, _) => ClearAccountData();
        }
        SettingsPage.LaunchAtStartupChanged += SettingsPage_LaunchAtStartupChanged;
        SettingsPage.WindowsNotificationsChanged += SettingsPage_WindowsNotificationsChanged;
        SettingsPage.FocusSoundChanged += SettingsPage_FocusSoundChanged;
        SettingsPage.FocusThemeChanged += SettingsPage_FocusThemeChanged;
        SettingsPage.FocusCharacterChanged += SettingsPage_FocusCharacterChanged;
        SettingsPage.FocusFeatureChanged += SettingsPage_FocusFeatureChanged;
        SettingsPage.BrowserExtensionRequested += (_, _) => BrowserExtensionModal.OpenFromSettings();
        SettingsPage.AboutAppRequested += (_, _) => AboutAppModal.Open();
        SettingsPage.MembershipRequested += (_, _) => OpenMembershipUpgrade();
        HomePage.SetManualFocusStartPrompt(BrowserExtensionModal.OpenForFocus);
        HomePage.FocusSession.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(FocusSessionViewModel.Stage) &&
                (HomePage.FocusSession.IsPreparing || HomePage.FocusSession.IsFocusing)) BrowserExtensionModal.Close();
        };
        if (ServiceConnection?.State is { } initialState)
        {
            ApplyInterruptedFocusState(initialState);
            SettingsPage.ApplyFocusThemeState(ParseFocusTheme(initialState.Settings.FocusTheme));
            SettingsPage.ApplyFocusCharacterState(initialState.Settings.FocusCharacterId);
            SettingsPage.ApplyFocusFeatureSettings(initialState.Settings);
        }
        HomePage.FocusSession.ApplyFocusTheme(SettingsPage.FocusTheme);
        HomePage.FocusSession.ApplyFocusCharacter(SettingsPage.FocusCharacterId);
        SettingsPage.RulesChanged += SettingsPage_RulesChanged;
        BlockingPage.WebsiteModal.WebsiteAddressValidationFailed += WebsiteModal_WebsiteAddressValidationFailed;
        HomePage.DurationOptionsChanged += HomePage_DurationOptionsChanged;
        HomePage.BlockingPageRequested += HomePage_BlockingPageRequested;
        HomePage.ManageAutomaticRuleRequested += HomePage_ManageAutomaticRuleRequested;
        HomePage.FocusTargetModal.CreateTargetRequested += FocusTargetModal_CreateTargetRequested;
        HomePage.FocusTargetModal.ManageTargetsRequested += FocusTargetModal_ManageTargetsRequested;
        HomePage.FocusTargetModal.Opened += FocusTargetModal_Opened;
        HomePage.FocusTargetModal.LoginRequested += FocusTargetModal_LoginRequested;
        HomePage.FocusSession.CompletionRecorded += FocusSession_CompletionRecorded;
        HomePage.FocusSession.FocusDiscarded += FocusSession_FocusDiscarded;
        HomePage.FocusSession.FocusResultReturnedHome += FocusSession_FocusResultReturnedHome;
        HomePage.FocusSession.TargetTasksChanged += FocusSession_TargetChanged;
        HomePage.FocusSession.TargetTasksChanged += FocusSession_TargetTasksChanged;
        HomePage.FocusSession.PropertyChanged += FocusSession_PropertyChanged;
        StatisticsPage.GoalChanged += StatisticsPage_GoalChanged;
        StatisticsPage.RequestAccountAccess = RequestAccountAccess;
        BlockingPage.RequestAccountAccess = () => !_isLoggingOut && (!IsLoggedIn || RequestAccountAccess());
        BlockingPage.RequestMembership = OpenMembershipUpgrade;
        BlockingPage.WebsiteSaveFailed += message =>
            SettingsPage.ShowRuleCreationFailureToast("网站添加或编辑失败", message);
        HomePage.RequestAccountAccess = () => !_isLoggingOut && (!IsLoggedIn || RequestAccountAccess());
        StatisticsPage.SetGoalDeletionHandler(DeleteStatisticsGoalAsync);
        StatisticsPage.GoalCompletedTasks.MutationHandler = MutateCompletedTaskAsync;
        StateCoordinator = new FocusStateCoordinator(HomePage, SettingsPage, BlockingPage, StatisticsPage);
        SettingsPage.SetUserAccess(IsLoggedIn, IsVipMember);
        HomePage.SetUserAccess(IsLoggedIn, IsVipMember);
        HomePage.FocusSession.TaskDrawer.MembershipRequested += (_, _) => OpenMembershipUpgrade();
        // Automatic rule evaluation is maintenance work; keep it below
        // input and rendering so it cannot steal time from the first frame.
        _automaticBlockingTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _automaticBlockingTimer.Tick += (_, _) =>
        {
            StateCoordinator.EvaluateAutomaticBlocking();
            HomePage.FocusSession.RefreshFocusAppearance();
        };
        _automaticBlockingTimer.Start();
        _focusResultToastTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _focusResultToastTimer.Tick += (_, _) => CloseFocusResultToast();
        var accounts = accountClient ?? CloudAccountClient.CreateDefault();
        _usesSignedMembership = accounts is CloudAccountClient;
        if (ServiceConnection is not null && accounts is CloudAccountClient membershipCloud)
        {
            Membership = new MembershipCoordinator(ServiceConnection, membershipCloud);
            Membership.Changed += (_, status) =>
            {
                MembershipType = status.IsActive ? status.Kind == "lifetime" ? MembershipType.Lifetime : MembershipType.Annual : MembershipType.Normal;
                StatisticsPage.SetUserAccess(IsLoggedIn, IsVipMember, Membership?.HasResolvedStatus ?? false);
                OnPropertyChanged(nameof(AccountMembershipStatus));
                OnPropertyChanged(nameof(AccountMembershipDetails));
                OnPropertyChanged(nameof(AccountMembershipDescription));
            };
        }
        if (accounts is ICloudConnectionProbe probe)
        {
            _cloudConnectionMonitor = new CloudConnectionMonitor(probe);
            _cloudConnectionMonitor.PropertyChanged += CloudConnection_PropertyChanged;
        }
        if (accounts is CloudAccountClient && ServiceConnection is { UsesAccountIsolation: true })
        {
            RecordRecovery=new LocalFocusRecordRecovery(ServiceConnection,completionStatus:HomePage.FocusSession.CompletionRecordStatus);
            if(accounts is IFocusUploadClient uploader)FocusUploads=new FocusUploadCoordinator(ServiceConnection,uploader,localRecovery:RecordRecovery,
                completionStatus:HomePage.FocusSession.CompletionRecordStatus, connectionMonitor:_cloudConnectionMonitor);
        }
        AccountSyncModal = new AccountSyncModalViewModel(FocusUploads);
        _sessionEvents = accounts as ICloudSessionEvents;
        if (_sessionEvents is not null) _sessionEvents.SessionEnding += PrepareCloudSessionEndAsync;
        AuthModal = new AuthModalViewModel(accounts);
        AuthModal.BeforeLoginAsync = PrepareCloudLoginAsync;
        if (accounts is CloudAccountClient guardedLogin) guardedLogin.BeforeLoginAsync = PrepareCloudLoginAsync;
        AuthModal.LoginSucceeded += AuthModal_LoginSucceeded;
        AuthModal.SessionCleared += (_, _) =>
        {
            if (!_pendingLocalSessionEnd) FocusUploads?.CompleteSessionEnd();
            ClearAccountSession();
        };
        // Only the real application owns cloud session maintenance.
        if (accountClient is null && System.Windows.Application.Current is not null)
        {
            _accountCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
            _accountCheckTimer.Tick += async (_, _) => await CheckAccountSessionAsync();
        }
        _currentNavigationItem = PrimaryNavigationItems[0];
        _currentNavigationItem.IsSelected = true;
        NavigateCommand = new RelayCommand<NavigationItemViewModel>(Navigate);
        OpenAuthCommand = new RelayCommand<object>(_ => OpenAuth());
        OpenAccountSyncCommand = new RelayCommand<object>(_ => OpenAccountSync());
        OpenVipCommand = new RelayCommand<object>(_ => OpenVip());
        LogoutCommand = new RelayCommand<object>(_ => Logout());
    }

    public MembershipCoordinator? Membership { get; }
    public bool IsAccountServerConnected => _cloudConnectionMonitor?.IsReachable == true;
    public string AccountServerConnectionDescription => IsAccountServerConnected ? "服务器已连接" : "服务器未连接";
    public MembershipVerification AccountMembershipStatus => Membership?.Status.Verification ??
        (_usesSignedMembership ? MembershipVerification.Pending :
            IsVipMember ? MembershipVerification.Active : MembershipVerification.Normal);
    public string AccountMembershipDetails => AccountMembershipStatus switch
    {
        MembershipVerification.Active when IsLifetimeMember => "永久有效",
        MembershipVerification.Active when Membership?.Status.GrantExpiresAtUtc is { } expiry => $"截止：{expiry.LocalDateTime:yyyy-MM-dd}",
        MembershipVerification.Expired => "会员已到期",
        MembershipVerification.Pending => "请联网验证会员",
        _ => ""
    };
    public string AccountMembershipDescription => Membership?.Status.Error ?? AccountMembershipDetails;
    public void StartCloudConnectionMonitoring()
    {
        if (_accountCheckTimer is { IsEnabled: false } && System.Windows.Application.Current is { } application)
        {
            application.Activated += AccountApplication_Activated;
            _accountCheckTimer.Start();
            _ = CheckAccountSessionAsync();
        }
        _cloudConnectionMonitor?.Start();
        Membership?.Start();
    }

    private async void AccountApplication_Activated(object? sender, EventArgs e)
    {
        if (_lastAccountCheckAt is { } lastCheck && Environment.TickCount64 - lastCheck < TimeSpan.FromMinutes(5).TotalMilliseconds)
            return;

        await CheckAccountSessionAsync();
    }

    private async Task CheckAccountSessionAsync()
    {
        if (_accountCheckTimer is not { IsEnabled: true } || _accountCheckInProgress ||
            _isLoggingOut || AuthModal.IsBusy)
            return;

        _accountCheckInProgress = true;
        _lastAccountCheckAt = Environment.TickCount64;
        // Restart the fallback interval whenever an event already triggered a check.
        _accountCheckTimer.Stop();
        _accountCheckTimer.Start();
        try { await AuthModal.RestoreSessionAsync(); }
        finally { _accountCheckInProgress = false; }
    }

    public void StopCloudConnectionMonitoring()
    {
        if (_accountCheckTimer is not null)
        {
            _accountCheckTimer.Stop();
            if (System.Windows.Application.Current is { } application)
                application.Activated -= AccountApplication_Activated;
        }
        if (_sessionEvents is not null) _sessionEvents.SessionEnding -= PrepareCloudSessionEndAsync;
        if (_sessionEvents is CloudAccountClient cloud) cloud.BeforeLoginAsync = null;
        FocusUploads?.Dispose();
        Membership?.Dispose();
        if (_cloudConnectionMonitor is null) return;
        _cloudConnectionMonitor.PropertyChanged -= CloudConnection_PropertyChanged;
        _cloudConnectionMonitor.Dispose();
    }

    private (bool Automatic, bool Checkpoint)? _exitTimerState;

    internal async Task PrepareForApplicationExitAsync()
    {
        _exitTimerState ??= (_automaticBlockingTimer.IsEnabled, _focusCheckpointTimer.IsEnabled);
        _automaticBlockingTimer.Stop();
        _focusCheckpointTimer.Stop();
        await _normalFocusPersistenceGate.WaitAsync();
        _normalFocusPersistenceGate.Release();
        await SaveFocusCheckpointAsync();
    }

    internal void CancelApplicationExit()
    {
        if (_exitTimerState is not { } state) return;
        _exitTimerState = null;
        if (state.Automatic) _automaticBlockingTimer.Start();
        if (state.Checkpoint) _focusCheckpointTimer.Start();
    }

    internal void CompleteApplicationExit()
    {
        _focusResultToastTimer.Stop();
        HomePage.FocusSession.StopTimerForApplicationExit();
        StopCloudConnectionMonitoring();
        _exitTimerState = null;
    }

    private void CloudConnection_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // IsOffline only changes back to false after a failure, so startup does not trigger a second check.
        if (e.PropertyName == nameof(CloudConnectionMonitor.IsOffline) && _cloudConnectionMonitor?.IsOffline == false)
            _ = CheckAccountSessionAsync();

        if (e.PropertyName == nameof(CloudConnectionMonitor.IsUnavailable) && _cloudConnectionMonitor is not null)
        {
            HomePage.SetCloudConnectionUnavailable(_cloudConnectionMonitor.IsUnavailable);
        }
        if (e.PropertyName == nameof(CloudConnectionMonitor.IsReachable))
        {
            OnPropertyChanged(nameof(IsAccountServerConnected));
            OnPropertyChanged(nameof(AccountServerConnectionDescription));
            Membership?.ObserveCloudConnection(IsAccountServerConnected);
        }
    }

    private void WebsiteModal_WebsiteAddressValidationFailed(object? sender, EventArgs e)
        => SettingsPage.ShowRuleCreationFailureToast(
            "网站地址格式不正确",
            "请输入有效的网站地址，例如 youtube.com");

    public event PropertyChangedEventHandler? PropertyChanged;

    public ReadOnlyCollection<NavigationItemViewModel> PrimaryNavigationItems { get; }

    public NavigationItemViewModel AccountNavigationItem { get; }

    public ICommand NavigateCommand { get; }

    public ICommand OpenAuthCommand { get; }

    public ICommand OpenAccountSyncCommand { get; }

    public ICommand OpenVipCommand { get; }

    public ICommand LogoutCommand { get; }


    public AuthModalViewModel AuthModal { get; }

    public AccountSyncModalViewModel AccountSyncModal { get; }

    public VipModalViewModel VipModal { get; } = new();
    public BrowserExtensionModalViewModel BrowserExtensionModal { get; }
    public AboutAppModalViewModel AboutAppModal { get; }
    public SoftwareUpdateViewModel SoftwareUpdates { get; }



    public bool IsCompletionReminderVisible
    {
        get => _isCompletionReminderVisible;
        private set
        {
            if (_isCompletionReminderVisible == value) return;
            _isCompletionReminderVisible = value;
            OnPropertyChanged();
        }
    }

    public string CompletionReminderDuration
    {
        get => _completionReminderDuration;
        private set { if (_completionReminderDuration != value) { _completionReminderDuration = value; OnPropertyChanged(); } }
    }

    public string CompletionReminderTimeRange
    {
        get => _completionReminderTimeRange;
        private set { if (_completionReminderTimeRange != value) { _completionReminderTimeRange = value; OnPropertyChanged(); } }
    }

    public string CompletionReminderDetail
    {
        get => _completionReminderDetail;
        private set { if (_completionReminderDetail != value) { _completionReminderDetail = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasCompletionReminderDetail)); } }
    }

    public bool HasCompletionReminderDetail => !string.IsNullOrWhiteSpace(CompletionReminderDetail);

    public bool IsFocusResultToastVisible
    {
        get => _isFocusResultToastVisible;
        private set
        {
            if (_isFocusResultToastVisible == value) return;
            _isFocusResultToastVisible = value;
            OnPropertyChanged();
        }
    }

    public string FocusResultToastTitle
    {
        get => _focusResultToastTitle;
        private set { if (_focusResultToastTitle != value) { _focusResultToastTitle = value; OnPropertyChanged(); } }
    }

    public string FocusResultToastSubtitle
    {
        get => _focusResultToastSubtitle;
        private set { if (_focusResultToastSubtitle != value) { _focusResultToastSubtitle = value; OnPropertyChanged(); } }
    }

    public string FocusResultToastIconSource
    {
        get => _focusResultToastIconSource;
        private set { if (_focusResultToastIconSource != value) { _focusResultToastIconSource = value; OnPropertyChanged(); } }
    }

    public FocusResultKind FocusResultToastKind
    {
        get => _focusResultToastKind;
        private set { if (_focusResultToastKind != value) { _focusResultToastKind = value; OnPropertyChanged(); } }
    }

    public void ShowCompletionReminderTest()
    {
        var durationMinutes = Math.Max(1, HomePage.CurrentDurationOption.Minutes);
        ShowFocusResultToast(new FocusResultReturnedHomeEventArgs(
            FocusResultKind.NaturalCompleted,
            TimeSpan.FromMinutes(durationMinutes),
            0));
    }

    public ICommand CloseCompletionReminderCommand => _closeCompletionReminderCommand ??= new RelayCommand<object>(_ => IsCompletionReminderVisible = false);

    private ICommand? _closeCompletionReminderCommand;

    public ICommand CloseFocusResultToastCommand => _closeFocusResultToastCommand ??= new RelayCommand<object>(_ => CloseFocusResultToast());

    private ICommand? _closeFocusResultToastCommand;

    public HomePageViewModel HomePage { get; }

    public StatisticsOverviewViewModel StatisticsPage { get; }

    public SettingsPageViewModel SettingsPage { get; }

    public BlockingPageViewModel BlockingPage { get; }

    public FocusStateCoordinator StateCoordinator { get; }

    public DesktopServiceConnection? ServiceConnection { get; }

    public bool IsBackendAvailable => ServiceConnection?.IsConnected == true;

#if DEBUG
    private bool _debugFocusCompletionInProgress;

    public async Task<bool> CompleteFocusForDebugAsync()
    {
        var session = HomePage.FocusSession;
        if (_debugFocusCompletionInProgress || CurrentPage != NavigationPage.Home || !session.IsFocusing)
            return false;

        _debugFocusCompletionInProgress = true;
        try
        {
            if (!session.IsServiceOwnedForcedSession) return session.CompleteForDebug();
            if (ServiceConnection is not { IsConnected: true }) return false;

            var sessionId = session.AuthoritativeSessionId;
            var target = session.ActiveTarget;
            var result = await ServiceConnection.EndForcedFocusForDebugAsync();
            var completed = result.State.FocusSessions.FirstOrDefault(item =>
                item.SessionId == sessionId && item.Status == LocalFocusSessionStatusDto.Completed);
            if (completed is null) return false;
            session.ApplyAuthoritativeSession(completed, target);
            return session.IsCompleted;
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            return false;
        }
        finally { _debugFocusCompletionInProgress = false; }
    }

    public async Task<bool> EndForcedFocusForDebugAsync()
    {
        if (!HomePage.FocusSession.IsForcedModeActive ||
            HomePage.FocusSession.Stage is not (FocusFlowStage.Preparing or FocusFlowStage.Focusing) ||
            ServiceConnection is null ||
            !ServiceConnection.IsConnected)
        {
            return false;
        }

        try
        {
            await ServiceConnection.EndForcedFocusForDebugAsync();
            HomePage.FocusSession.ReturnHomeCommand.Execute(null);
            return true;
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            return false;
        }
    }
#endif

    public DesktopServiceConnectionStatus BackendStatus =>
        ServiceConnection?.Status ?? DesktopServiceConnectionStatus.Disconnected;

    public string BackendErrorMessage =>
        ServiceConnection?.FocusRuntimeStatus?.LastError ??
        ServiceConnection?.AccessControlStatus?.LastError ??
        ServiceConnection?.LastError?.Message ??
        string.Empty;

    public string CurrentPageTitle => _currentNavigationItem.Title;

    public NavigationPage CurrentPage => _currentNavigationItem.Page;

    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        private set
        {
            if (_isLoggedIn == value)
            {
                return;
            }

            _isLoggedIn = value;
            OnPropertyChanged();
            StatisticsPage.SetUserAccess(IsLoggedIn, IsVipMember, Membership?.HasResolvedStatus ?? true);
            SettingsPage.SetUserAccess(IsLoggedIn, IsVipMember);
            HomePage.SetUserAccess(IsLoggedIn, IsVipMember);
        }
    }

    public bool IsAccountPanelOpen
    {
        get => _isAccountPanelOpen;
        private set
        {
            if (_isAccountPanelOpen == value)
            {
                return;
            }

            _isAccountPanelOpen = value;
            OnPropertyChanged();
        }
    }

    public MembershipType MembershipType
    {
        get => _membershipType;
        private set
        {
            if (_membershipType == value)
            {
                return;
            }

            _membershipType = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsVipMember));
            OnPropertyChanged(nameof(IsAnnualMember));
            OnPropertyChanged(nameof(IsLifetimeMember));
            OnPropertyChanged(nameof(AccountMembershipStatus));
            OnPropertyChanged(nameof(AccountMembershipDetails));
            OnPropertyChanged(nameof(AccountMembershipDescription));
            StatisticsPage.SetUserAccess(IsLoggedIn, IsVipMember, Membership?.HasResolvedStatus ?? true);
            SettingsPage.SetUserAccess(IsLoggedIn, IsVipMember);
            HomePage.SetUserAccess(IsLoggedIn, IsVipMember);
        }
    }

    public bool IsVipMember => MembershipType != MembershipType.Normal;

    public bool IsAnnualMember => MembershipType == MembershipType.Annual;

    public bool IsLifetimeMember => MembershipType == MembershipType.Lifetime;

    public string CurrentUserEmail => string.IsNullOrEmpty(_currentAccount)
        ? string.Empty
        : _currentAccount;

    private void OpenAuth()
    {
        if (IsLoggedIn)
        {
            IsAccountPanelOpen = !IsAccountPanelOpen;
        }
        else
        {
            AuthModal.OpenLogin();
        }
    }

    private void AuthModal_LoginSucceeded(object? sender, LoginSucceededEventArgs e)
    {
        if (_isLoggingOut) return;
        FocusUploads?.ConfirmAccount();
        if (IsLoggedIn && _currentAccount == e.Account && (_usesSignedMembership || MembershipType == e.MembershipType)) return;
        if (_currentAccount != e.Account) AccountSyncModal.CloseCommand.Execute(null);
        _currentAccount = e.Account;
        MembershipType = !_usesSignedMembership ? e.MembershipType : Membership?.Status.IsActive == true
            ? Membership.Status.Kind == "lifetime" ? MembershipType.Lifetime : MembershipType.Annual : MembershipType.Normal;
        if (Membership is not null) _ = Membership.RefreshAsync(forceOnline: false);
        OnPropertyChanged(nameof(CurrentUserEmail));
        IsLoggedIn = true;
        // A saved VIP role cannot be restored until the account has unlocked it.
        if (IsVipMember && _pendingFocusCharacterWrites == 0 && ServiceConnection?.State is { } state)
        {
            SettingsPage.ApplyFocusCharacterState(state.Settings.FocusCharacterId);
            HomePage.FocusSession.ApplyFocusCharacter(SettingsPage.FocusCharacterId);
        }
        IsAccountPanelOpen = false;
    }

    public void CloseAccountPanel()
    {
        IsAccountPanelOpen = false;
    }

    private void OpenVip()
    {
        IsAccountPanelOpen = false;
        if (!AccountWebsiteLinks.OpenMembership())
            SettingsPage.ShowRuleCreationFailureToast("无法打开会员官网", "请检查会员页面地址配置及默认浏览器。");
    }

    private void OpenMembershipUpgrade()
    {
        IsAccountPanelOpen = false;
        VipModal.Open();
    }

    private void OpenAccountSync()
    {
        IsAccountPanelOpen = false;
        AccountSyncModal.Open(CurrentUserEmail);
    }

    private async void Logout()
    {
        await LogoutAccountAsync();
    }

    private void ClearAccountSession()
    {
        IsAccountPanelOpen = false;
        AccountSyncModal.CloseCommand.Execute(null);
        VipModal.CloseCommand.Execute(null);
        _currentAccount = string.Empty;
        MembershipType = MembershipType.Normal;
        OnPropertyChanged(nameof(CurrentUserEmail));
        IsLoggedIn = false;
    }

    private bool RequestAccountAccess()
    {
        if (_isLoggingOut) return false;
        if (ServiceConnection?.UsesAccountIsolation != true) return true;
        if (IsLoggedIn) return ServiceConnection.IsAccountReady;
        OpenAuth();
        return false;
    }

    private bool HasUnfinishedForcedFocus =>
        HomePage.FocusSession is { IsForcedModeActive: true, IsActive: true, IsCompleted: false } ||
        HomePage.InterruptedFocus?.IsForcedMode == true;

    private Task<bool> PrepareCloudLoginAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return dispatcher is not null && !dispatcher.CheckAccess()
            ? dispatcher.InvokeAsync(PrepareAsync).Task.Unwrap() : PrepareAsync();

        async Task<bool> PrepareAsync()
        {
            if (_pendingLocalSessionEnd) await FinishDeferredSessionEndAsync();
            return !_pendingLocalSessionEnd;
        }
    }

    private Task PrepareCloudSessionEndAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return dispatcher is not null && !dispatcher.CheckAccess()
            ? dispatcher.InvokeAsync(PrepareLocalAsync).Task.Unwrap() : PrepareLocalAsync();

        async Task PrepareLocalAsync()
        {
            _preparingSessionEnd = true;
            _pendingLocalSessionEnd = true;
            FocusUploads?.SuspendForSessionEnd();
            try
            {
                await SaveFocusBeforeLogoutAsync();
                _pendingLocalSessionEnd = HasUnfinishedForcedFocus;
            }
            catch (Exception error) when (error is IpcConnectionException or IpcRemoteException or InvalidOperationException or
                System.IO.IOException or UnauthorizedAccessException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
            { HomePage.FocusStartError = "登录已失效，本地专注仍保留，请恢复本地服务后重新登录。"; }
            finally { _preparingSessionEnd = false; }
        }
    }

    private async Task FinishDeferredSessionEndAsync()
    {
        if (!_pendingLocalSessionEnd || _preparingSessionEnd || _finishingSessionEnd || HasUnfinishedForcedFocus) return;
        _finishingSessionEnd = true;
        try
        {
            // Let the completed-focus event finish before changing its scope.
            await Task.Yield();
            await SaveFocusBeforeLogoutAsync();
            _pendingLocalSessionEnd = false;
            FocusUploads?.CompleteSessionEnd();
        }
        catch (Exception error) when (error is IpcConnectionException or IpcRemoteException or InvalidOperationException or
            System.IO.IOException or UnauthorizedAccessException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
        { HomePage.FocusStartError = "本地记录尚未保存完成，请恢复本地服务后重新登录。"; }
        finally { _finishingSessionEnd = false; }
    }

    private async Task SaveFocusBeforeLogoutAsync()
    {
        HomePage.FocusSession.SaveOrdinaryFocusForAccountChange();
        await DrainWritesAsync(_targetPersistenceGate);
        await DrainWritesAsync(_normalFocusPersistenceGate);
        await DrainWritesAsync(_automaticRulesPersistenceGate);
        await DrainWritesAsync(_settingsPersistenceGate);
        if (FinishAccountWritesAsync is not null) await FinishAccountWritesAsync();
    }

    private static async Task DrainWritesAsync(SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        gate.Release();
    }

    private async Task LogoutAccountAsync()
    {
        if (_isLoggingOut || AuthModal.IsBusy) return;
        if (HomePage.FocusSession is { IsForcedModeActive: true, IsActive: true, IsCompleted: false } ||
            HomePage.InterruptedFocus?.IsForcedMode == true)
        {
            HomePage.FocusStartError = "请先完成强制专注。";
            Navigate(PrimaryNavigationItems.FirstOrDefault(item => item.Page == NavigationPage.Home));
            return;
        }
        _isLoggingOut = true;
        try
        {
            await SaveFocusBeforeLogoutAsync();
            FocusUploads?.SuspendForLogout();
            ClearAccountSession();
            await AuthModal.LogoutAsync();
        }
        finally { _isLoggingOut = false; }
    }

    private void ClearAccountData()
    {
        _pendingServiceState = null;
        HomePage.InterruptedFocus = null;
        AccountSyncModal.CloseCommand.Execute(null);
        HomePage.FocusSession.SaveOrdinaryFocusForAccountChange();
        ClearNormalFocusTracking();
        HomePage.FocusSession.ClearAccountData();
        StateCoordinator.ClearAccountData();
        HomePage.FocusTargetModal.CloseCommand.Execute(null);
        HomePage.FocusTargetModal.ApplyState([], [], null, []);
        BrowserExtensionModal.Close();
        CloseFocusResultToast();
        IsCompletionReminderVisible = false;
        SettingsPage.RuleModal.ApplyTargets([]);
        SettingsPage.RuleModal.CloseCommand.Execute(null);
        SettingsPage.ApplyAutomaticRules([]);
        SettingsPage.ApplyFocusFeatureSettings(null);
        StatisticsPage.ClearAccountData();
    }

    private void Navigate(NavigationItemViewModel? destination)
    {
        if (destination is null || ReferenceEquals(destination, _currentNavigationItem))
        {
            return;
        }

        _currentNavigationItem.IsSelected = false;
        _currentNavigationItem = destination;
        _currentNavigationItem.IsSelected = true;
        OnPropertyChanged(nameof(CurrentPageTitle));
        OnPropertyChanged(nameof(CurrentPage));
    }

    private void HomePage_ManageAutomaticRuleRequested(Guid ruleId)
    {
        var settingsNavigationItem = PrimaryNavigationItems.FirstOrDefault(
            item => item.Page == NavigationPage.Settings);
        if (settingsNavigationItem is null)
        {
            return;
        }

        Navigate(settingsNavigationItem);
        SettingsPage.RequestAutomaticRuleFocus(ruleId);
    }

    private void FocusTargetModal_LoginRequested(object? sender, EventArgs e) => OpenAuth();

    private void FocusTargetModal_CreateTargetRequested(object? sender, EventArgs e)
    {
        var statisticsNavigationItem = PrimaryNavigationItems.FirstOrDefault(
            item => item.Page == NavigationPage.Statistics);
        if (statisticsNavigationItem is null)
        {
            return;
        }

        Navigate(statisticsNavigationItem);
        StatisticsPage.EnsureInitialized();
        StatisticsPage.SelectGoalsCommand.Execute(null);
        StatisticsPage.AddGoalCommand.Execute(null);
    }

    private void FocusTargetModal_ManageTargetsRequested(object? sender, EventArgs e)
    {
        var statisticsNavigationItem = PrimaryNavigationItems.FirstOrDefault(
            item => item.Page == NavigationPage.Statistics);
        if (statisticsNavigationItem is null)
        {
            return;
        }

        Navigate(statisticsNavigationItem);
        StatisticsPage.EnsureInitialized();
        StatisticsPage.SelectGoalsCommand.Execute(null);
    }

    private async void FocusTargetModal_Opened(object? sender, EventArgs e)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected)
        {
            return;
        }

        try
        {
            var state = await ServiceConnection.RefreshStateAsync();
            HomePage.FocusTargetModal.ApplyState(state.Targets, state.Tasks, null, state.FocusSessions);
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            // The last published state remains available while the service reconnects.
        }
    }

    private void HomePage_BlockingPageRequested(object? sender, EventArgs e)
    {
        var blockingNavigationItem = PrimaryNavigationItems.FirstOrDefault(
            item => item.Page == NavigationPage.Blocking);
        if (blockingNavigationItem is not null)
        {
            Navigate(blockingNavigationItem);
        }
    }

    private void ServiceConnection_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DesktopServiceConnection.Status) or nameof(DesktopServiceConnection.IsConnected))
        {
            HomePage.IsRecoveryServiceConnected = ServiceConnection?.IsConnected == true;
            OnPropertyChanged(nameof(IsBackendAvailable));
            OnPropertyChanged(nameof(BackendStatus));
        }

        if (e.PropertyName is
            nameof(DesktopServiceConnection.LastError) or
            nameof(DesktopServiceConnection.FocusRuntimeStatus) or
            nameof(DesktopServiceConnection.AccessControlStatus))
        {
            OnPropertyChanged(nameof(BackendErrorMessage));
        }
    }

    private async void SettingsPage_LaunchAtStartupChanged(object? sender, bool enabled)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected)
        {
            SettingsPage.ApplyLaunchAtStartupState(!enabled);
            return;
        }

        var previous = !enabled;
        try
        {
            await ServiceConnection.SetLaunchAtStartupAsync(enabled);
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            SettingsPage.ApplyLaunchAtStartupState(previous);
        }
    }

    private void ServiceConnection_StateChanged(object? sender, LocalDataSnapshotDto state)
    {
        ApplyInterruptedFocusState(state);
        _pendingServiceState = state;
        if (_serviceStateApplyScheduled)
        {
            return;
        }

        _serviceStateApplyScheduled = true;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ApplyPendingServiceState();
            return;
        }

        dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(ApplyPendingServiceState));
    }

    private void ApplyPendingServiceState()
    {
        _serviceStateApplyScheduled = false;
        var state = _pendingServiceState;
        _pendingServiceState = null;
        if (state is null)
        {
            return;
        }
        ApplyServiceSnapshot(state);
    }

    private void ApplyServiceSnapshot(LocalDataSnapshotDto state)
    {
        if (ServiceConnection?.UsesAccountIsolation == true && state.AccountSession != ServiceConnection.AccountSession)
            return;
        SettingsPage.RuleModal.ApplyTargets(state.Targets);
        if (_pendingAutomaticRuleWrites == 0) SettingsPage.ApplyAutomaticRules(state.AutomaticRules);
        SettingsPage.ApplyLaunchAtStartupState(state.Settings.LaunchAtStartup);
        SettingsPage.ApplyWindowsNotificationsState(state.Settings.WindowsNotificationsEnabled);
        SettingsPage.ApplyFocusSoundState(state.Settings.FocusSoundEnabled);
        if (_pendingFocusFeatureWrites == 0) SettingsPage.ApplyFocusFeatureSettings(state.Settings);
        if (_pendingFocusThemeWrites == 0)
        {
            SettingsPage.ApplyFocusThemeState(ParseFocusTheme(state.Settings.FocusTheme));
            HomePage.FocusSession.ApplyFocusTheme(SettingsPage.FocusTheme);
        }
        if (_pendingFocusCharacterWrites == 0)
        {
            SettingsPage.ApplyFocusCharacterState(state.Settings.FocusCharacterId);
            HomePage.FocusSession.ApplyFocusCharacter(SettingsPage.FocusCharacterId);
        }
        if (_pendingDurationPresetWrites == 0) HomePage.ApplyDurationPresets(state.DurationPresets);
        ApplyFocusTaskState(state);
        StatisticsPage.ApplyState(state);
    }

    private void ApplyFocusTaskState(LocalDataSnapshotDto state)
    {
        // A save response may precede a newer local edit. Apply the final response
        // after queued writes finish so an older snapshot cannot replace that edit.
        if (_pendingFocusTaskWrites > 0) return;
        HomePage.FocusSession.ApplyTaskSnapshot(() =>
            HomePage.FocusTargetModal.ApplyState(state.Targets, state.Tasks, state.Settings.SelectedTargetId, state.FocusSessions));
    }

    private async void SettingsPage_RulesChanged(object? sender, EventArgs e)
    {
        if (ServiceConnection is null) return;
        var persistedRules = ServiceConnection.State?.AutomaticRules.ToArray() ?? [];
        if (!ServiceConnection.IsConnected)
        {
            SettingsPage.ApplyAutomaticRules(persistedRules);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var accountSession = ServiceConnection.AccountSession;
        var rules = SettingsPage.AutomaticRules.Select((rule, index) => new LocalAutomaticRuleDto(
            rule.Id,
            rule.IsCustom
                ? rule.DayKeys.Select(ParseDayKey).Where(day => day is not null).Select(day => day!.Value).ToArray()
                : Enum.GetValues<DayOfWeek>(),
            (int)Math.Round(rule.StartMinutes),
            (int)Math.Round(rule.EndMinutes),
            rule.IsEnabled,
            index,
            rule.IsCustom,
            rule.CreatedAtUtc == DateTimeOffset.UnixEpoch ? now : rule.CreatedAtUtc,
            now, rule.TargetId)).ToArray();
        _pendingAutomaticRuleWrites++;
        await _automaticRulesPersistenceGate.WaitAsync();
        try
        {
            if (accountSession != ServiceConnection.AccountSession) return;
            try
            {
                await ServiceConnection.ReplaceAutomaticRulesAsync(new ReplaceAutomaticRulesCommand(rules));
            }
            catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
            {
                if (_pendingAutomaticRuleWrites == 1 && accountSession == ServiceConnection.AccountSession)
                    SettingsPage.ApplyAutomaticRules(persistedRules);
            }
        }
        finally
        {
            _automaticRulesPersistenceGate.Release();
            _pendingAutomaticRuleWrites--;
            if (_pendingAutomaticRuleWrites == 0 && ServiceConnection.State is { } state)
                SettingsPage.ApplyAutomaticRules(state.AutomaticRules);
        }
    }

    private static DayOfWeek? ParseDayKey(string key)
        => Enum.TryParse<DayOfWeek>(key, out var day) ? day : null;

    private async Task<CompletedTaskChangeResult?> MutateCompletedTaskAsync(
        LocalTaskDto source, CompletedTaskChange change, DateTimeOffset? expectedUpdatedAt)
    {
        if (ServiceConnection is null)
        {
            var current = StatisticsPage.FindGoalTask(source.TargetId, source.TaskId);
            if (current is null || !CanChangeCompletedTask(current, change, expectedUpdatedAt)) return null;
            var replacement = ChangeCompletedTask(current, source, change, DateTimeOffset.UtcNow);
            ApplyCompletedTaskToFocus(current, replacement);
            StatisticsPage.ApplyCompletedTaskMutation(current, replacement);
            return new(current, replacement);
        }
        if (!ServiceConnection.IsConnected) return null;
        var accountSession = ServiceConnection.AccountSession;
        _pendingFocusTaskWrites++;
        await _targetPersistenceGate.WaitAsync();
        try
        {
            if (accountSession != ServiceConnection.AccountSession) return null;
            // Read after queued target saves finish; do not replace a newer task edit with the modal's snapshot.
            var state = ServiceConnection.State;
            var target = state?.Targets.FirstOrDefault(item => item.TargetId == source.TargetId);
            var task = state?.Tasks.FirstOrDefault(item => item.TaskId == source.TaskId && item.TargetId == source.TargetId);
            if (state is null || target is null || task is null ||
                !CanChangeCompletedTask(task, change, expectedUpdatedAt)) return null;
            var now = DateTimeOffset.UtcNow;
            var replacement = ChangeCompletedTask(task, source, change, now);
            var tasks = state.Tasks.Where(item => item.TargetId == source.TargetId && item.TaskId != source.TaskId)
                .Concat(replacement is null ? [] : [replacement]).ToArray();
            var result = await ServiceConnection.SaveTargetAsync(new SaveTargetCommand(target with { UpdatedAtUtc = now }, tasks));
            if (accountSession != ServiceConnection.AccountSession) return null;
            StatisticsPage.ApplyTaskState(result.State);
            var saved = result.State.Tasks.FirstOrDefault(item => item.TargetId == source.TargetId && item.TaskId == source.TaskId);
            if (saved?.IsCompleted != replacement?.IsCompleted) return null;
            return new(task, saved);
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        { return null; }
        finally
        {
            _targetPersistenceGate.Release();
            _pendingFocusTaskWrites--;
            if (_pendingFocusTaskWrites == 0 && ServiceConnection.State is { } state)
            {
                ApplyFocusTaskState(state);
                StatisticsPage.ApplyTaskState(state);
            }
        }
    }

    private static bool CanChangeCompletedTask(LocalTaskDto task, CompletedTaskChange change, DateTimeOffset? expectedUpdatedAt) =>
        change == CompletedTaskChange.UndoReopen
            ? !task.IsCompleted && task.UpdatedAtUtc == expectedUpdatedAt && task.SubTasks.All(child => child.IsCompleted)
            : TaskCompletionPolicy.IsCompleted(task.IsCompleted, task.SubTasks.Select(child => child.IsCompleted));

    private static LocalTaskDto? ChangeCompletedTask(LocalTaskDto current, LocalTaskDto original,
        CompletedTaskChange change, DateTimeOffset now) => change switch
    {
        CompletedTaskChange.Delete => null,
        CompletedTaskChange.UndoReopen => current with
        {
            IsCompleted = true, CompletedAtUtc = original.CompletedAtUtc, UpdatedAtUtc = now
        },
        _ => current with { IsCompleted = false, CompletedAtUtc = null, UpdatedAtUtc = now }
    };

    private void ApplyCompletedTaskToFocus(LocalTaskDto source, LocalTaskDto? replacement)
    {
        var session = HomePage.FocusSession;
        var target = session.ActiveTarget?.TargetId == source.TargetId ? session.ActiveTarget
            : HomePage.FocusTargetModal.Targets.FirstOrDefault(item => item.TargetId == source.TargetId);
        var task = target?.Tasks.FirstOrDefault(item => item.TaskId == source.TaskId);
        if (target is null || task is null) return;
        session.ApplyTaskSnapshot(() =>
        {
            if (replacement is not null) task.ApplyCompletion(replacement.IsCompleted, replacement.CompletedAtUtc);
            else if (ReferenceEquals(target, session.ActiveTarget)) session.DeleteTaskCommand.Execute(task);
            else target.RemoveTask(task);
        });
    }

    private async void FocusSession_TargetChanged(object? sender, FocusTargetViewModel target)
    {
        if (ServiceConnection is null)
        {
            StatisticsPage.ApplyTargetTaskState(target);
            return;
        }
        if (!ServiceConnection.IsConnected) return;
        _pendingFocusTaskWrites++;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var existingTarget = ServiceConnection.State?.Targets.FirstOrDefault(item => item.TargetId == target.TargetId);
            var existingTasks = ServiceConnection.State?.Tasks.ToDictionary(item => item.TaskId, StringComparer.Ordinal)
                ?? new Dictionary<string, LocalTaskDto>(StringComparer.Ordinal);
            var targetDto = new LocalTargetDto(
                target.TargetId, target.Name, target.IsArchived,
                existingTarget?.SortOrder ?? ServiceConnection.State?.Targets.Count ?? 0,
                existingTarget?.CreatedAtUtc ?? now, now)
            {
                ArchivedAtUtc = target.IsArchived ? existingTarget?.ArchivedAtUtc ?? now : null,
                IconFileName = target.IconFileName,
                IconColorHex = target.IconColorHex,
                Remark = existingTarget?.Remark,
                TargetDurationMinutes = existingTarget?.TargetDurationMinutes
            };
            var tasks = target.Tasks.Select((task, index) =>
            {
                existingTasks.TryGetValue(task.TaskId, out var existing);
                return new LocalTaskDto(task.TaskId, target.TargetId, task.Name, task.IsCompleted, index, task.CreatedAtUtc, now)
                {
                    CompletedAtUtc = task.IsCompleted ? task.CompletedAtUtc ?? existing?.CompletedAtUtc ?? now : null,
                    Description = task.Description,
                    FlagColor = task.FlagColor,
                    SubTasks = task.ExportSubTasks()
                };
            }).ToArray();
            await PersistTargetAsync(new SaveTargetCommand(targetDto, tasks));
        }
        finally
        {
            _pendingFocusTaskWrites--;
            if (_pendingFocusTaskWrites == 0 && ServiceConnection.State is { } state) ApplyFocusTaskState(state);
        }
    }

    private async void FocusSession_CompletionRecorded(object? sender, FocusSessionCompletedEventArgs e)
    {
        var saveStatus=HomePage.FocusSession.CompletionRecordStatus;
        if (!HomePage.FocusSession.ShouldRecordHistory && !e.Record.IsForcedMode)
        {
            saveStatus.Clear();
            // Only the running checkpoint existed. Discard it without creating a history/outbox row.
            FocusSession_FocusDiscarded(sender, EventArgs.Empty);
        }
        if(e.Record.IsForcedMode)
            saveStatus.Track(HomePage.FocusSession.AuthoritativeSessionId??Guid.NewGuid(),
                HomePage.FocusSession.AuthoritativeSessionId is not null&&ServiceConnection is not null);
        else if(ServiceConnection is null && HomePage.FocusSession.ShouldRecordHistory)saveStatus.Track(Guid.NewGuid());
        if (!e.Record.IsForcedMode && HomePage.FocusSession.ShouldRecordHistory && ServiceConnection is not null)
        {
            var completedSessionId = _normalFocusSessionId ?? Guid.NewGuid();
            saveStatus.Track(completedSessionId);
            var completedStart = _normalFocusStartedAtUtc;
            var completedBinding = _normalFocusBindingId;
            ClearNormalFocusTracking();
            await _normalFocusPersistenceGate.WaitAsync();
            try
            {
                var record = e.Record;
                var completedAt = new DateTimeOffset(record.CompletedAt).ToUniversalTime();
                var focusStartedAt = record.ActivityIntervals.FirstOrDefault()?.StartedAtUtc
                    ?? completedStart ?? completedAt - record.ActualDuration;
                var target = HomePage.FocusTargetModal.Targets.FirstOrDefault(item => item.TargetId == record.TargetId);
                var persistedSnapshots = ServiceConnection.State?.FocusSessions
                    .FirstOrDefault(item => item.SessionId == completedSessionId)?.CompletedTasks
                    .ToDictionary(item => item.TaskId, StringComparer.Ordinal)
                    ?? new Dictionary<string, LocalFocusSessionTaskSnapshotDto>(StringComparer.Ordinal);
                var snapshots = record.CompletedTaskIds.Select((taskId, index) =>
                {
                    var task = target?.Tasks.FirstOrDefault(item => item.TaskId == taskId);
                    var name = task?.Name ?? e.CompletedTaskNames.ElementAtOrDefault(index) ?? string.Empty;
                    persistedSnapshots.TryGetValue(taskId, out var persisted);
                    return new LocalFocusSessionTaskSnapshotDto(taskId, persisted?.TaskNameSnapshot ?? name, index)
                    {
                        CompletedAtUtc = task?.CompletedAtUtc ?? persisted?.CompletedAtUtc ?? completedAt,
                        Details = task?.CaptureHistoryDetails() ?? persisted?.Details
                    };
                }).ToArray();
                var session = new LocalFocusSessionDto(
                    completedSessionId, LocalFocusSessionStatusDto.Completed, false,
                    checked((int)record.ConfiguredDuration.TotalSeconds),
                    checked((int)record.ActualDuration.TotalSeconds),
                    new DateTimeOffset(record.StartedAt).ToUniversalTime(),
                    focusStartedAt,
                    focusStartedAt + record.ConfiguredDuration,
                    completedAt,
                    (FocusCompletionKindDto)record.CompletionKind,
                    record.TargetId,
                    record.TargetName,
                    false,
                    null,
                    null,
                    snapshots)
                {
                    CloudBindingId = completedBinding,
                    ActivityIntervals = record.ActivityIntervals.Select(interval => new FocusActivityIntervalDto(
                        interval.StartedAtUtc, interval.EndedAtUtc, interval.IsPaused)).ToArray()
                };
                try
                {
                    if(RecordRecovery is not null) await RecordRecovery.SaveAsync(session);
                    else
                    {
                        await ServiceConnection.RecordCompletedFocusAsync(session);
                        saveStatus.LocalSaved(completedSessionId);
                    }
                }
                catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException) { }
            }
            finally { _normalFocusPersistenceGate.Release(); }
        }

        if (e.Record.CompletionKind != FocusCompletionKind.Natural)
        {
            return;
        }

        try
        {
            if (SettingsPage.FocusSoundItem?.IsEnabled == true)
            {
                _audioService?.PlayFocusCompletionSound();
            }
        }
        catch (Exception) { }

    }

    private void FocusSession_FocusResultReturnedHome(object? sender, FocusResultReturnedHomeEventArgs e)
    {
        var homeNavigationItem = PrimaryNavigationItems.FirstOrDefault(item => item.Page == NavigationPage.Home);
        if (homeNavigationItem is not null)
        {
            Navigate(homeNavigationItem);
        }

        CloseFocusResultToast();
    }

    private void ShowFocusResultToast(FocusResultReturnedHomeEventArgs result)
    {
        if (result.Kind != FocusResultKind.NaturalCompleted)
        {
            CloseFocusResultToast();
            return;
        }

        var minutes = Math.Max(0, (int)result.Duration.TotalMinutes);
        FocusResultToastKind = result.Kind;
        FocusResultToastTitle = "专注已完成";
        FocusResultToastSubtitle = result.CompletedTaskCount > 0
            ? $"本次专注 {minutes} 分钟 · 完成 {result.CompletedTaskCount} 项任务"
            : $"本次专注 {minutes} 分钟";
        FocusResultToastIconSource = "/FocusApp.Desktop;component/Assets/Themes/Solid/Orange/toast_gouxuan.png";

        _focusResultToastTimer.Stop();
        IsFocusResultToastVisible = true;
        _focusResultToastTimer.Start();
    }

    private void CloseFocusResultToast()
    {
        _focusResultToastTimer.Stop();
        IsFocusResultToastVisible = false;
    }

    private async void FocusSession_FocusDiscarded(object? sender, EventArgs e)
    {
        FocusUploads?.ObserveFocusEnded();
        if (_normalFocusSessionId is not { } sessionId || ServiceConnection is not { } connection) return;
        var account = connection.AccountSession;
        ClearNormalFocusTracking();
        await _normalFocusPersistenceGate.WaitAsync();
        try
        {
            if (connection.IsConnected && connection.AccountSession == account)
                await connection.DiscardNormalFocusAsync(sessionId);
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            // A disconnected session will still be available through recovery.
        }
        finally { _normalFocusPersistenceGate.Release(); }
    }

    private static string FormatCompletionReminderTimeRange(DateTime startedAt, DateTime completedAt)
        => $"{startedAt:HH:mm} – {completedAt:HH:mm}";

    private async void FocusSession_TargetTasksChanged(object? sender, FocusTargetViewModel target)
    {
        if (_normalFocusSessionId is not { } sessionId ||
            HomePage.FocusSession.Stage != FocusFlowStage.Focusing ||
            HomePage.FocusSession.IsForcedModeActive ||
            ServiceConnection is null || !ServiceConnection.IsConnected)
            return;

        var now = DateTimeOffset.UtcNow;
        var persistedSnapshots = ServiceConnection.State?.FocusSessions
            .FirstOrDefault(item => item.SessionId == sessionId)?.CompletedTasks
            .ToDictionary(item => item.TaskId, StringComparer.Ordinal)
            ?? new Dictionary<string, LocalFocusSessionTaskSnapshotDto>(StringComparer.Ordinal);
        var snapshots = HomePage.FocusSession.SessionCompletedTasks.Select((task, index) =>
        {
            persistedSnapshots.TryGetValue(task.TaskId, out var persisted);
            return new LocalFocusSessionTaskSnapshotDto(task.TaskId, persisted?.TaskNameSnapshot ?? task.Name, index)
            {
                CompletedAtUtc = task.CompletedAtUtc ?? persisted?.CompletedAtUtc ?? now,
                Details = task.CaptureHistoryDetails()
            };
        }).ToArray();

        await _normalFocusPersistenceGate.WaitAsync();
        try
        {
            if (_normalFocusSessionId != sessionId) return;
            try
            {
                await ServiceConnection.UpdateFocusTasksAsync(
                    new UpdateFocusTasksCommand(sessionId, snapshots));
            }
            catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException) { }
        }
        finally { _normalFocusPersistenceGate.Release(); }
    }

    private async void FocusSession_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var focus = HomePage.FocusSession;
        if (e.PropertyName == nameof(FocusSessionViewModel.Stage) && focus.IsPreparing)
            focus.ShouldRecordHistory = focus.IsForcedModeActive || IsLoggedIn;
        if (_pendingLocalSessionEnd && !_preparingSessionEnd && (!focus.IsActive || focus.IsCompleted) && !HasUnfinishedForcedFocus)
            await FinishDeferredSessionEndAsync();
        if (ServiceConnection is null || focus.IsForcedModeActive || _pendingLocalSessionEnd) return;

        if ((e.PropertyName == nameof(FocusSessionViewModel.Stage) && focus.IsFocusing) ||
            (e.PropertyName == nameof(FocusSessionViewModel.IsEndConfirmationOpen) && focus.IsEndConfirmationOpen))
        {
            await SaveFocusCheckpointAsync();
            return;
        }

        if (e.PropertyName != nameof(FocusSessionViewModel.Stage) || !focus.IsPreparing ||
            _normalFocusSessionId is not null)
            return;

        var startedAt = focus.FocusPreparationStartedAtUtc ?? DateTimeOffset.UtcNow;
        var startId = Guid.NewGuid();
        var startAccount = ServiceConnection.AccountSession;
        var startBinding = ServiceConnection.CloudBindingId;
        var session = new LocalFocusSessionDto(
            startId, LocalFocusSessionStatusDto.Preparing, false, focus.TotalFocusSeconds, 0,
            startedAt, null, null, null, null, focus.SessionTarget?.TargetId, focus.SessionTarget?.Name,
            false, focus.AutomaticRuleId, focus.AutomaticOccurrenceStartedAtUtc, []) { CloudBindingId = startBinding };
        HomePage.FocusStartError = string.Empty;
        _normalFocusSessionId = startId;
        _normalFocusBindingId = startBinding;
        _focusCheckpointTimer.Start();
        await _normalFocusPersistenceGate.WaitAsync();
        try
        {
            if (startAccount != ServiceConnection.AccountSession || _normalFocusSessionId != startId) return;
            await ServiceConnection.StartNormalFocusAsync(session);
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            if (_normalFocusSessionId == startId)
            {
                ClearNormalFocusTracking();
                // Start() is still projecting its preparation state if the connection failed synchronously.
                await Dispatcher.Yield();
                if (startAccount == ServiceConnection.AccountSession && _normalFocusSessionId is null)
                {
                    focus.ShowInterruptedFocusHome();
                    HomePage.FocusStartError = "本地服务未能保存专注会话，请稍后重试。";
                }
            }
        }
        finally { _normalFocusPersistenceGate.Release(); }
    }

    private async Task SaveFocusCheckpointAsync()
    {
        if (ServiceConnection is not { IsConnected: true } connection ||
            _normalFocusSessionId is not { } sessionId ||
            !HomePage.FocusSession.IsFocusing || !await _normalFocusPersistenceGate.WaitAsync(0))
            return;

        try
        {
            var checkpoint = HomePage.FocusSession.CaptureCheckpoint(sessionId);
            if (checkpoint is null || _lastFocusCheckpoint is { } previous &&
                previous.ActualSeconds == checkpoint.ActualSeconds &&
                previous.ActivityIntervals.SequenceEqual(checkpoint.ActivityIntervals))
                return;
            _normalFocusStartedAtUtc ??= checkpoint.FocusStartedAtUtc;
            await connection.CheckpointNormalFocusAsync(checkpoint);
            if (_normalFocusSessionId == sessionId) _lastFocusCheckpoint = checkpoint;
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            // The next checkpoint can retry while the same connection still owns the session.
        }
        finally { _normalFocusPersistenceGate.Release(); }
    }

    private void ClearNormalFocusTracking()
    {
        _focusCheckpointTimer.Stop();
        _lastFocusCheckpoint = null;
        _normalFocusSessionId = null;
        _normalFocusStartedAtUtc = null;
        _normalFocusBindingId = Guid.Empty;
    }

    private void ApplyInterruptedFocusState(LocalDataSnapshotDto state)
    {
        var interrupted = state.InterruptedFocusSessionId is { } id
            ? state.FocusSessions.FirstOrDefault(session => session.SessionId == id)
            : null;
        HomePage.InterruptedFocus = interrupted;
        if (interrupted is not null && interrupted.SessionId == _normalFocusSessionId)
        {
            ClearNormalFocusTracking();
            HomePage.FocusSession.ShowInterruptedFocusHome();
        }
    }

    private async Task<bool> ResolveInterruptedFocusAsync(bool resume)
    {
        if (HomePage.IsResolvingInterruptedFocus || HomePage.InterruptedFocus is not { } interrupted ||
            !resume && interrupted.IsForcedMode)
            return false;
        if (ServiceConnection is not { IsConnected: true } connection)
        {
            HomePage.FocusStartError = "本地服务正在重连，请稍后重试。";
            return false;
        }

        var account = connection.AccountSession;
        HomePage.IsResolvingInterruptedFocus = true;
        HomePage.FocusStartError = string.Empty;
        try
        {
            var result = await connection.ResolveInterruptedFocusAsync(interrupted.SessionId, resume);
            if (connection.AccountSession != account) return false;
            ApplyInterruptedFocusState(result.State);
            if (!resume) return true;

            Navigate(PrimaryNavigationItems.FirstOrDefault(item => item.Page == NavigationPage.Home));
            if (interrupted.IsForcedMode) return true; // Projected by DesktopFocusSessionBridge.

            var resumed = result.State.FocusSessions.Single(item => item.SessionId == interrupted.SessionId);
            ApplyFocusTaskState(result.State);
            var target = HomePage.FocusTargetModal.Targets.FirstOrDefault(item => item.TargetId == resumed.TargetId);
            _normalFocusSessionId = resumed.SessionId;
            _normalFocusStartedAtUtc = resumed.FocusStartedAtUtc;
            _normalFocusBindingId = connection.CloudBindingId;
            HomePage.FocusSession.ShouldRecordHistory = IsLoggedIn;
            HomePage.FocusSession.ResumeOrdinarySession(resumed, target);
            _focusCheckpointTimer.Start();
            return true;
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            if (connection.AccountSession == account) HomePage.FocusStartError = exception.Message;
            return false;
        }
        finally { HomePage.IsResolvingInterruptedFocus = false; }
    }

    private async void StatisticsPage_GoalChanged(object? sender, GoalOverviewItemViewModel goal)
    {
        if (ServiceConnection?.State is not { } state || !ServiceConnection.IsConnected) return;
        var now = DateTimeOffset.UtcNow;
        var existing = state.Targets.FirstOrDefault(item => item.TargetId == goal.GoalId);
        var target = new LocalTargetDto(
            goal.GoalId, goal.Name, goal.IsArchived,
            existing?.SortOrder ?? state.Targets.Count,
            existing?.CreatedAtUtc ?? now, now)
        {
            ArchivedAtUtc = goal.IsArchived ? goal.ArchivedAtUtc ?? existing?.ArchivedAtUtc ?? now : null,
            IconFileName = goal.IconFileName,
            IconColorHex = goal.IconColorHex,
            Remark = goal.Remark,
            TargetDurationMinutes = existing?.TargetDurationMinutes // Preserve legacy storage without exposing a planned-investment feature.
        };
        var tasks = state.Tasks.Where(item => item.TargetId == goal.GoalId).ToArray();
        var recentIconsJson = TargetIconCatalog.SerializeRecentIconFileNames(StatisticsPage.RecentTargetIconFileNames);
        var shouldSaveRecentIcons = recentIconsJson != state.Settings.RecentTargetIconsJson;
        var persisted = await PersistTargetAsync(new SaveTargetCommand(target, tasks));
        if (persisted && shouldSaveRecentIcons && state.AccountSession == ServiceConnection.AccountSession)
        {
            await PersistSettingsAsync(current => new SaveSettingsCommand(
                current.Settings with
                {
                    RecentTargetIconsJson = recentIconsJson!,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                },
                current.DurationPresets,
                current.MonthlyFocusTargets));
        }
    }

    private async Task DeleteStatisticsGoalAsync(string targetId)
    {
        if (HomePage.FocusSession.IsActive && HomePage.FocusSession.ActiveTarget?.TargetId == targetId)
            throw new InvalidOperationException("该目标正在专注中，请结束专注后再删除。");
        if (ServiceConnection is null)
        {
            HomePage.FocusSession.ApplyTaskSnapshot(() => HomePage.FocusTargetModal.RemoveTarget(targetId));
            foreach (var rule in SettingsPage.AutomaticRules.Where(rule => rule.TargetId == targetId)) rule.SetTarget(null, string.Empty);
            var now = DateTimeOffset.UtcNow;
            SettingsPage.RuleModal.ApplyTargets(StatisticsPage.Goals.Where(goal => goal.GoalId != targetId)
                .Select((goal, index) => new LocalTargetDto(goal.GoalId, goal.Name, goal.IsArchived, index, now, now)));
            return;
        }
        if (!ServiceConnection.IsConnected) throw new InvalidOperationException("本地服务未连接，请稍后重试。");
        var accountSession = ServiceConnection.AccountSession;
        await _targetPersistenceGate.WaitAsync();
        try
        {
            if (accountSession != ServiceConnection.AccountSession)
                throw new InvalidOperationException("账号已切换，请重新操作。");
            var result = await ServiceConnection.DeleteTargetAsync(new DeleteTargetCommand(targetId));
            if (accountSession != ServiceConnection.AccountSession)
                throw new InvalidOperationException("账号已切换，请重新操作。");
            ApplyServiceSnapshot(ServiceConnection.State ?? result.State);
        }
        finally { _targetPersistenceGate.Release(); }
    }

    private async Task<bool> PersistTargetAsync(SaveTargetCommand command)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected) return false;
        var accountSession = ServiceConnection.AccountSession;
        await _targetPersistenceGate.WaitAsync();
        try
        {
            if (accountSession != ServiceConnection.AccountSession) return false;
            try
            {
                await ServiceConnection.SaveTargetAsync(command);
                return accountSession == ServiceConnection.AccountSession;
            }
            catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
            {
                return false;
            }
        }
        finally { _targetPersistenceGate.Release(); }
    }

    private static FocusThemeMode ParseFocusTheme(string value) =>
        Enum.TryParse<FocusThemeMode>(value, out var theme) && Enum.IsDefined(theme) ? theme : FocusThemeMode.System;

    private async void SettingsPage_FocusThemeChanged(object? sender, FocusThemeMode mode)
    {
        HomePage.FocusSession.ApplyFocusTheme(mode);
        _pendingFocusThemeWrites++;
        try
        {
            await PersistSettingsAsync(state => new SaveSettingsCommand(
                state.Settings with { FocusTheme = mode.ToString(), UpdatedAtUtc = DateTimeOffset.UtcNow },
                state.DurationPresets, state.MonthlyFocusTargets));
        }
        finally { _pendingFocusThemeWrites--; }
    }

    private async void SettingsPage_FocusCharacterChanged(object? sender, string id)
    {
        HomePage.FocusSession.ApplyFocusCharacter(id);
        _pendingFocusCharacterWrites++;
        try
        {
            await PersistSettingsAsync(state => new SaveSettingsCommand(
                state.Settings with { FocusCharacterId = id, UpdatedAtUtc = DateTimeOffset.UtcNow },
                state.DurationPresets, state.MonthlyFocusTargets));
        }
        finally { _pendingFocusCharacterWrites--; }
    }

    private async Task PersistSettingsAsync(Func<LocalDataSnapshotDto, SaveSettingsCommand> createCommand)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected) return;
        var accountSession = ServiceConnection.AccountSession;
        await _settingsPersistenceGate.WaitAsync();
        try
        {
            if (ServiceConnection.State is not { } state || !ServiceConnection.IsConnected ||
                accountSession != ServiceConnection.AccountSession) return;
            try { await ServiceConnection.SaveSettingsAsync(createCommand(state) with { PreserveFocusFeatures = true }); }
            catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException) { }
        }
        finally { _settingsPersistenceGate.Release(); }
    }

    private async void HomePage_DurationOptionsChanged(object? sender, EventArgs e)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected)
        {
            return;
        }

        var presets = HomePage.GetDurationPresets();
        var accountSession = ServiceConnection.AccountSession;
        _pendingDurationPresetWrites++;
        await _settingsPersistenceGate.WaitAsync();
        try
        {
            if (accountSession != ServiceConnection.AccountSession) return;
            await ServiceConnection.ReplaceDurationPresetsAsync(new ReplaceDurationPresetsCommand(presets));
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
        }
        finally
        {
            _settingsPersistenceGate.Release();
            if (--_pendingDurationPresetWrites == 0 && ServiceConnection.State is { } state)
                HomePage.ApplyDurationPresets(state.DurationPresets);
        }
    }

    private async void SettingsPage_WindowsNotificationsChanged(object? sender, bool enabled)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected)
        {
            SettingsPage.ApplyWindowsNotificationsState(!enabled);
            return;
        }
        try { await ServiceConnection.SetWindowsNotificationsAsync(enabled); }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        { SettingsPage.ApplyWindowsNotificationsState(!enabled); }
    }

    private async void SettingsPage_FocusSoundChanged(object? sender, bool enabled)
    {
        if (ServiceConnection is null || !ServiceConnection.IsConnected)
        {
            SettingsPage.ApplyFocusSoundState(!enabled);
            return;
        }

        var previous = !enabled;
        await _settingsPersistenceGate.WaitAsync();
        try
        {
            if (ServiceConnection.State is not { } state || !ServiceConnection.IsConnected)
            {
                SettingsPage.ApplyFocusSoundState(previous);
                return;
            }

            await ServiceConnection.SaveSettingsAsync(new SaveSettingsCommand(
                state.Settings with { FocusSoundEnabled = enabled, UpdatedAtUtc = DateTimeOffset.UtcNow },
                state.DurationPresets,
                state.MonthlyFocusTargets) { PreserveFocusFeatures = true });
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException)
        {
            SettingsPage.ApplyFocusSoundState(previous);
        }
        finally { _settingsPersistenceGate.Release(); }
    }

    private async void SettingsPage_FocusFeatureChanged(object? sender, SetFocusFeatureCommand command)
    {
        if (ServiceConnection is not { } connection) return;

        var account = connection.AccountSession;
        LocalDataSnapshotDto? saved = null;
        _pendingFocusFeatureWrites++;
        await _settingsPersistenceGate.WaitAsync();
        try
        {
            if (connection.IsConnected && connection.IsAccountReady && connection.AccountSession == account)
                saved = (await connection.SetFocusFeatureAsync(command)).State;
        }
        catch (Exception exception) when (exception is IpcConnectionException or IpcRemoteException or InvalidOperationException) { }
        finally
        {
            _settingsPersistenceGate.Release();
            if (--_pendingFocusFeatureWrites == 0)
            {
                var current = connection.State;
                if (connection.AccountSession == account && saved is not null &&
                    (current is null || current.Revision < saved.Revision))
                    current = saved;
                SettingsPage.ApplyFocusFeatureSettings(current?.Settings);
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
