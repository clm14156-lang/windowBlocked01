using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using FocusApp.Contracts;
using FocusApp.Core;
using FocusApp.Desktop.Services;

namespace FocusApp.Desktop.ViewModels;

public sealed class FocusSessionViewModel : INotifyPropertyChanged
{
    private const int PreparationDurationSeconds = 5;
    private const int MinimumSavedFocusSeconds = FocusSessionRecord.MinimumSavedSeconds;
    private readonly DispatcherTimer _timer;
    private readonly Func<DateTime> _nowProvider;
    private readonly FocusSessionEngine _engine;
    private readonly Stopwatch _preparationStopwatch = new();
    private readonly Stopwatch _focusStopwatch = new();
    private readonly RelayCommand<object> _toggleTaskPanelCompletedTasksCommand;
    private FocusFlowStage _stage;
    private int _preparationSeconds = PreparationDurationSeconds;
    private double _preparationProgress;
    private TimeSpan _lastPreparationElapsed;
    private TimeSpan _lastFocusElapsed;
    private int _totalFocusSeconds;
    private int _remainingFocusSeconds;
    private double _remainingProgress;
    private int _completedFocusSeconds;
    private int _todayTotalSeconds;
    private DateTime _completedAt;
    private DateTime _completedTasksLocalDate = DateTime.MinValue;
    private bool _isEndConfirmationOpen;
    private bool _isFocusAgainConfirmationOpen;
    private FocusTargetViewModel? _activeTarget;
    private bool _isCompletedTasksExpanded;
    private bool _isForcedModeActive;
    private FocusGreetingState _greetingState;
    private string _greetingSubtitle = string.Empty;
    private string _completionSubtitle = string.Empty;
    private Func<DateTime, FocusSessionRecord?, FocusDailySummary>? _completionStatisticsProvider;
    private readonly FocusGreetingProvider _greetings;
    private int _entryGreetingVersion;
    private bool _isGreetingReady = true;
    public bool IsGreetingReady => _isGreetingReady;
    internal Task EntryGreetingReady { get; private set; } = Task.CompletedTask;
    internal TimeSpan TimerInterval => _timer.Interval;
    private FocusThemeMode _focusTheme = FocusThemeMode.System;
    private bool _isDarkFocusTheme;
    private string _focusCharacterId = FocusCharacters.DefaultId;
    private readonly HashSet<FocusTaskViewModel> _sessionCompletedTaskSet = [];
    private readonly List<FocusSessionRecord> _completionHistory = [];
    private FocusSessionRecord? _lastRecordedCompletion;
    private FocusTargetViewModel? _sessionTarget;
    private Func<bool> _canStartForcedMode = static () => true;
    private Guid? _authoritativeSessionId;
    private LocalFocusSessionDto? _authoritativeSession;
    private DateTimeOffset _authoritativeClockUtc;
    private long _authoritativeClockTimestamp;
    private Guid? _lastAuthoritativeCompletionSessionId;
    private bool _applyingAuthoritativeSession;
    private bool _isExternalStarting;
    private Action? _cancelExternalStarting;
    private bool _isVipMember;

    public bool IsVipMember => _isVipMember;
    public int SubTaskLimit => SubTaskCreationPolicy.GetLimit(IsVipMember);
    public int PendingRootTaskCount => ActiveTarget?.Tasks.Count(task => !task.IsCompleted) ?? 0;
    public int RootTaskLimit => TaskCreationPolicy.GetLimit(IsVipMember);
    public bool IsRootTaskLimitReached => !TaskCreationPolicy.CanCreate(PendingRootTaskCount, IsVipMember);
    public bool CanCreateRootTask => HasTarget && !IsRootTaskLimitReached;

    private void NotifyRootTaskQuotaChanged()
    {
        OnPropertyChanged(nameof(PendingRootTaskCount));
        OnPropertyChanged(nameof(RootTaskLimit));
        OnPropertyChanged(nameof(IsRootTaskLimitReached));
        OnPropertyChanged(nameof(CanCreateRootTask));
        TaskDrawer.RefreshRootTaskQuota();
    }

    public void SetMembership(bool isVipMember)
    {
        if (_isVipMember == isVipMember) return;
        _isVipMember = isVipMember;
        OnPropertyChanged(nameof(IsVipMember));
        OnPropertyChanged(nameof(SubTaskLimit));
        TaskDrawer.RefreshSubTaskQuota();
        NotifyRootTaskQuotaChanged();
    }

    public bool CanAddSubTask(FocusTaskViewModel parent) => SubTaskCreationPolicy.CanAdd(parent.SubTasks.Count, IsVipMember);

    internal bool CanSaveTaskSubTasks(string taskId, IReadOnlyCollection<LocalSubTaskDto> children) =>
        SubTaskCreationPolicy.CanSave(
            ActiveTarget?.Tasks.FirstOrDefault(task => task.TaskId == taskId)?.SubTasks.Select(child => child.Id).ToArray() ?? [],
            children.Select(child => child.Id).ToArray(), IsVipMember);

    public FocusSessionViewModel(Func<DateTime>? nowProvider = null, bool runTimer = true,
        FocusGreetingProvider? greetings = null)
    {
        _nowProvider = nowProvider ?? (() => DateTime.Now);
        _greetings = greetings ?? new FocusGreetingProvider();
        RefreshGreeting();
        _engine = new FocusSessionEngine(_nowProvider);
        _timer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += (_, _) => OnTimerTick();
        RunTimer = runTimer;
        TaskDrawer = new FocusTaskDrawerViewModel(this);

        CancelPreparationCommand = new RelayCommand<object>(_ => CancelPreparation());
        RequestEndCommand = new RelayCommand<object>(_ => OpenEndConfirmation());
        EndConfirmedFocusCommand = new RelayCommand<object>(_ =>
        {
            if (!IsEndConfirmationOpen || Stage != FocusFlowStage.Focusing) return;
            if (IsShortEndConfirmation) DiscardShortFocus();
            else CompleteFocusAndReturnHome();
        });
        ContinueFocusCommand = new RelayCommand<object>(_ => ContinueFocus());
        DiscardEndCommand = new RelayCommand<object>(_ => DiscardShortFocus());
        ConfirmEndCommand = new RelayCommand<object>(_ => CompleteFocus());
        ConfirmEndAndReturnHomeCommand = new RelayCommand<object>(_ => CompleteFocusAndReturnHome());
        RequestFocusAgainCommand = new RelayCommand<object>(_ => OpenFocusAgainConfirmation());
        FocusAgainCommand = new RelayCommand<object>(_ => FocusAgain());
        CancelFocusAgainCommand = new RelayCommand<object>(_ => IsFocusAgainConfirmationOpen = false);
        ReturnHomeCommand = new RelayCommand<object>(_ => ReturnHome());
        AddTaskCommand = new RelayCommand<object>(_ => AddTask());
        ToggleTaskCompletedCommand = new RelayCommand<FocusTaskViewModel>(ToggleTaskCompleted);
        ToggleTaskMenuCommand = new RelayCommand<FocusTaskViewModel>(ToggleTaskMenu);
        BeginEditTaskCommand = new RelayCommand<FocusTaskViewModel>(BeginEditTask);
        ConfirmEditTaskCommand = new RelayCommand<FocusTaskViewModel>(ConfirmEditTask);
        DeleteTaskCommand = new RelayCommand<FocusTaskViewModel>(DeleteTask);
        ToggleCompletedTasksCommand = new RelayCommand<object>(_ =>
        {
            if (SessionCompletedTaskCount > 0)
            {
                IsCompletedTasksExpanded = !IsCompletedTasksExpanded;
            }
        });
        _toggleTaskPanelCompletedTasksCommand = new RelayCommand<object>(
            _ =>
            {
                if (SessionCompletedTaskCount > 0)
                {
                    IsCompletedTasksExpanded = !IsCompletedTasksExpanded;
                }
            },
            _ => SessionCompletedTaskCount > 0);
        ToggleTaskPanelCompletedTasksCommand = _toggleTaskPanelCompletedTasksCommand;
        DismissTaskMenusCommand = new RelayCommand<object>(_ => CloseTaskMenus());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<FocusSessionCompletedEventArgs>? CompletionRecorded;

    public event EventHandler? FocusDiscarded;

    public event EventHandler<FocusResultReturnedHomeEventArgs>? FocusResultReturnedHome;

    public event EventHandler? AuthoritativeTasksChanged;

    public event EventHandler<FocusTargetViewModel>? TargetTasksChanged;

    public ICommand CancelPreparationCommand { get; }

    public ICommand RequestEndCommand { get; }
    public ICommand EndConfirmedFocusCommand { get; }

    public ICommand ContinueFocusCommand { get; }

    public ICommand DiscardEndCommand { get; }

    public ICommand ConfirmEndCommand { get; }

    public ICommand ConfirmEndAndReturnHomeCommand { get; }

    public ICommand RequestFocusAgainCommand { get; }

    public ICommand FocusAgainCommand { get; }

    public ICommand CancelFocusAgainCommand { get; }

    public ICommand ReturnHomeCommand { get; }

    public ICommand AddTaskCommand { get; }
    public ICommand ToggleTaskCompletedCommand { get; }
    public ICommand ToggleTaskMenuCommand { get; }
    public ICommand BeginEditTaskCommand { get; }
    public ICommand ConfirmEditTaskCommand { get; }
    public ICommand DeleteTaskCommand { get; }
    public ICommand ToggleCompletedTasksCommand { get; }
    public ICommand ToggleTaskPanelCompletedTasksCommand { get; }
    public ICommand DismissTaskMenusCommand { get; }
    public FocusTaskDrawerViewModel TaskDrawer { get; }
    public double FocusWindowWidth => TaskDrawer.IsOpen ? 1070 : 800;
    internal void NotifyTaskDrawerChanged() => OnPropertyChanged(nameof(FocusWindowWidth));
    internal void ApplyTaskSnapshot(Action apply)
    {
        var wasApplying = _applyingAuthoritativeSession;
        _applyingAuthoritativeSession = true;
        try { apply(); }
        finally { _applyingAuthoritativeSession = wasApplying; }
        RefreshTaskGroups();
    }

    internal bool AddTaskSubTask(FocusTaskViewModel parent, string title)
    {
        if (!IsFocusing || ActiveTarget is not { } target || !target.Tasks.Contains(parent) ||
            parent.IsCompleted || !CanAddSubTask(parent) || string.IsNullOrWhiteSpace(title)) return false;
        var now = DateTimeOffset.UtcNow;
        var child = new LocalSubTaskDto(Guid.NewGuid().ToString("N"), parent.TaskId,
            title.Trim(), false, parent.SubTasks.Count, now, now);
        return SaveDrawerTask(new LocalTaskDto(parent.TaskId, target.TargetId, parent.Name, parent.IsCompleted,
            target.Tasks.IndexOf(parent), parent.CreatedAtUtc, now)
        {
            Description = parent.Description,
            FlagColor = parent.FlagColor,
            CompletedAtUtc = parent.CompletedAtUtc,
            SubTasks = parent.ExportSubTasks().Append(child).ToArray()
        });
    }

    internal bool SaveDrawerTask(LocalTaskDto source)
    {
        if (!IsFocusing || ActiveTarget is not { } target || source.TargetId != target.TargetId ||
            string.IsNullOrWhiteSpace(source.Name) || !CanSaveTaskSubTasks(source.TaskId, source.SubTasks)) return false;
        if (!source.IsCompleted && !target.Tasks.Any(task => task.TaskId == source.TaskId) && !CanCreateRootTask) return false;
        var wasApplying = _applyingAuthoritativeSession;
        _applyingAuthoritativeSession = true;
        var completionChanged = false;
        try
        {
            var task = target.Tasks.FirstOrDefault(item => item.TaskId == source.TaskId);
            if (task is null)
                task = target.AddTask(source.TaskId, source.Name, false, createdAtUtc: source.CreatedAtUtc);
            else task.ApplyName(source.Name);
            var wasCompleted = task.IsCompleted;
            task.ApplyDetails(source);
            CompleteFromSubTasks(task);
            completionChanged = wasCompleted != task.IsCompleted;
        }
        finally { _applyingAuthoritativeSession = wasApplying; }
        NormalizeFocusTaskOrder();
        RefreshTaskGroups();
        TargetTasksChanged?.Invoke(this, target);
        if (IsServiceOwnedForcedSession && completionChanged)
            AuthoritativeTasksChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public ObservableCollection<FocusTaskViewModel> PendingTasks { get; } = [];
    public ObservableCollection<FocusTaskViewModel> CompletedTasks { get; } = [];

    public ObservableCollection<FocusTaskViewModel> SessionCompletedTasks { get; } = [];

    public IReadOnlyList<FocusSessionRecord> CompletionHistory => _completionHistory;
    public CompletionRecordStatusViewModel CompletionRecordStatus { get; } = new();
    // Captured at session start; a later login must not turn a guest session into history.
    internal bool ShouldRecordHistory { get; set; } = true;

    public bool IsGuest { get; private set; }

    internal void SetUserAccess(bool isLoggedIn)
    {
        if (IsGuest == !isLoggedIn) return;
        IsGuest = !isLoggedIn;
        OnPropertyChanged(nameof(IsGuest));
    }

    public FocusSessionRecord? LastCompletion => !ShouldRecordHistory ? _lastRecordedCompletion : _completionHistory.Count == 0
        ? null
        : _completionHistory[^1];

    public int SessionCompletedTaskCount => SessionCompletedTasks.Count;

    public bool CanExpandCompletedTasks => SessionCompletedTaskCount > 0;

    public string SessionCompletedTaskSummary => $"本次完成 {SessionCompletedTaskCount} 项";

    public FocusTargetViewModel? ActiveTarget
    {
        get => _activeTarget;
        private set
        {
            if (ReferenceEquals(_activeTarget, value))
            {
                return;
            }

            UnsubscribeTarget(_activeTarget);
            _activeTarget = value;
            SubscribeTarget(_activeTarget);
            RefreshTaskGroups();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasTarget));
            NotifyFocusPresentationChanged();
            OnPropertyChanged(nameof(TargetName));
            OnPropertyChanged(nameof(ActiveTargetId));
            OnPropertyChanged(nameof(PendingTaskCount));
            OnPropertyChanged(nameof(PendingTaskSummary));
        }
    }

    public bool HasTarget => ActiveTarget is not null;

    public string TargetName => ActiveTarget?.Name ?? string.Empty;

    public string? ActiveTargetId => ActiveTarget?.TargetId;

    public int PendingTaskCount => PendingTasks.Count;

    public string PendingTaskSummary => $"{PendingTaskCount} 个未完成任务";

    public bool IsCompletedTasksExpanded
    {
        get => _isCompletedTasksExpanded;
        private set
        {
            if (_isCompletedTasksExpanded == value)
            {
                return;
            }

            _isCompletedTasksExpanded = value;
            OnPropertyChanged();
        }
    }

    public FocusFlowStage Stage
    {
        get => _stage;
        private set
        {
            if (_stage == value)
            {
                return;
            }

            _stage = value;
            _timer.Interval = value == FocusFlowStage.Preparing
                ? TimeSpan.FromMilliseconds(16)
                : TimeSpan.FromMilliseconds(250);
            if (value != FocusFlowStage.Focusing) _entryGreetingVersion++;
            // This is page navigation; window restore/float operations never change Stage.
            if (value == FocusFlowStage.Focusing) RefreshGreeting(enteringPage: true);
            if (value == FocusFlowStage.Completed)
            {
                _completionSubtitle = FocusCompletionMessages.Select(_completionSubtitle);
                OnPropertyChanged(nameof(CompletionSubtitle));
                RefreshCompletionStatistics();
            }
            if (value != FocusFlowStage.Focusing) TaskDrawer.Close();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsFullScreenVisible));
            OnPropertyChanged(nameof(IsPreparing));
            OnPropertyChanged(nameof(IsFocusing));
            NotifyFocusPresentationChanged();
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsHomeConfigurationEnabled));
        }
    }

    public bool IsActive => Stage != FocusFlowStage.Idle;

    public bool IsServiceOwnedForcedSession => _authoritativeSessionId is not null;

    public Guid? AuthoritativeSessionId => _authoritativeSessionId;

    public bool IsForcedModeActive
    {
        get => _isForcedModeActive;
        private set
        {
            if (_isForcedModeActive == value) return;
            _isForcedModeActive = value;
            OnPropertyChanged();
            NotifyFocusPresentationChanged();
        }
    }

    public bool IsFullScreenVisible => Stage is FocusFlowStage.Focusing or FocusFlowStage.Completed;

    public bool IsPreparing => Stage == FocusFlowStage.Preparing;

    public bool IsFocusing => Stage == FocusFlowStage.Focusing;

    internal void StopTimerForApplicationExit() => _timer.Stop();

    public bool ShowEndFocus => IsFocusing && !IsForcedModeActive;
    public bool ShowTaskButton => IsFocusing && HasTarget;
    public bool ShowForceNotice => IsFocusing && IsForcedModeActive;
    public bool ShowFocusActions => ShowEndFocus || ShowTaskButton;
    public bool ShowFocusActionDivider => ShowEndFocus && ShowTaskButton;

    public FocusGreetingState GreetingState => _greetingState;
    public FocusThemeMode FocusTheme => _focusTheme;
    public bool IsDarkFocusTheme => _isDarkFocusTheme;
    public string FocusCharacterId => _focusCharacterId;

    public void ApplyFocusCharacter(string? id)
    {
        id = FocusCharacters.Find(id).Id;
        if (_focusCharacterId == id) return;
        _focusCharacterId = id;
        OnPropertyChanged(nameof(FocusCharacterId));
    }

    public void ApplyFocusTheme(FocusThemeMode mode)
    {
        mode = Enum.IsDefined(mode) ? mode : FocusThemeMode.System;
        if (_focusTheme == mode) return;
        _focusTheme = mode;
        OnPropertyChanged(nameof(FocusTheme));
        RefreshFocusTheme();
    }

    public void RefreshFocusAppearance()
    {
        if (IsFocusing) RefreshGreeting();
    }

    private void RefreshFocusTheme()
    {
        // A result keeps the theme that was actually displayed at the end of focus.
        // Updated preferences apply when the next focus page is entered.
        if (IsCompleted) return;
        var dark = FocusTheme == FocusThemeMode.Dark || FocusTheme == FocusThemeMode.System &&
            GreetingState is FocusGreetingState.Evening or FocusGreetingState.LateNight;
        if (_isDarkFocusTheme == dark) return;
        _isDarkFocusTheme = dark;
        OnPropertyChanged(nameof(IsDarkFocusTheme));
    }
    public string GreetingTitle => GreetingState switch
    {
        FocusGreetingState.Morning => "早上好",
        FocusGreetingState.Afternoon => "下午好",
        FocusGreetingState.Evening => "晚上好",
        _ => "夜深了"
    };
    public string GreetingSubtitle => _greetingSubtitle;
    public string GreetingIconSource => "/FocusApp.Desktop;component/Assets/Images/Illustrations/" + (GreetingState switch
    {
        FocusGreetingState.Morning or FocusGreetingState.Afternoon => "focus_sun.png",
        FocusGreetingState.Evening => "focus_yewan.png",
        _ => "focus_yeshenle.png"
    });

    private void RefreshGreeting(bool enteringPage = false)
    {
        var state = CurrentGreetingState();
        if (enteringPage)
        {
            // Theme selection is immediate; file IO finishes before the greeting is revealed.
            _greetingState = state;
            RefreshFocusTheme();
            _isGreetingReady = false;
            OnPropertyChanged(nameof(IsGreetingReady));
            EntryGreetingReady = ReloadEntryGreetingAsync(++_entryGreetingVersion);
            return;
        }
        if (!EntryGreetingReady.IsCompleted)
        {
            if (state != _greetingState)
            {
                _greetingState = state;
                RefreshFocusTheme();
                OnPropertyChanged(nameof(GreetingState));
                OnPropertyChanged(nameof(GreetingTitle));
                OnPropertyChanged(nameof(GreetingIconSource));
            }
            return;
        }
        if (state == _greetingState && _greetingSubtitle.Length > 0) return;
        ApplyGreeting(state);
    }

    private FocusGreetingState CurrentGreetingState() => _nowProvider().Hour switch
    {
        >= 5 and < 12 => FocusGreetingState.Morning,
        >= 12 and < 18 => FocusGreetingState.Afternoon,
        >= 18 and < 23 => FocusGreetingState.Evening,
        _ => FocusGreetingState.LateNight
    };

    private async Task ReloadEntryGreetingAsync(int version)
    {
        await _greetings.ReloadAsync();
        if (version == _entryGreetingVersion && IsFocusing)
        {
            ApplyGreeting(CurrentGreetingState(), enteringPage: true);
            _isGreetingReady = true;
            OnPropertyChanged(nameof(IsGreetingReady));
        }
    }

    private void ApplyGreeting(FocusGreetingState state, bool enteringPage = false)
    {
        _greetingState = state;
        // Initialize off-page bindings without counting this as a displayed selection.
        _greetingSubtitle = !enteringPage && _greetingSubtitle.Length == 0
            ? _greetings.GetGreetings(state)[0]
            : _greetings.Select(state);
        RefreshFocusTheme();
        OnPropertyChanged(nameof(GreetingState));
        OnPropertyChanged(nameof(GreetingTitle));
        OnPropertyChanged(nameof(GreetingSubtitle));
        OnPropertyChanged(nameof(GreetingIconSource));
    }

    private void NotifyFocusPresentationChanged()
    {
        OnPropertyChanged(nameof(ShowEndFocus));
        OnPropertyChanged(nameof(ShowTaskButton));
        OnPropertyChanged(nameof(ShowForceNotice));
        OnPropertyChanged(nameof(ShowFocusActions));
        OnPropertyChanged(nameof(ShowFocusActionDivider));
    }

    public bool IsCompleted => Stage == FocusFlowStage.Completed;

    public string CompletionSubtitle => _completionSubtitle;

    public string CompletionTodayStatistics
    {
        get
        {
            var summary = GetCompletionDailySummary();
            return $"今日累计 {summary.FocusMinutes} 分钟 · {_completedAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}完成";
        }
    }

    public string CompletionTodayDurationDisplay
    {
        get
        {
            var parts = GetCompletionTodayDurationParts();
            return $"{parts.PrimaryValue}{parts.PrimaryUnit}{parts.SecondaryValue}{parts.SecondaryUnit}";
        }
    }

    public string CompletionTodayPrimaryValue => GetCompletionTodayDurationParts().PrimaryValue;
    public string CompletionTodayPrimaryUnit => GetCompletionTodayDurationParts().PrimaryUnit;
    public string CompletionTodaySecondaryValue => GetCompletionTodayDurationParts().SecondaryValue;
    public string CompletionTodaySecondaryUnit => GetCompletionTodayDurationParts().SecondaryUnit;

    private (string PrimaryValue, string PrimaryUnit, string SecondaryValue, string SecondaryUnit) GetCompletionTodayDurationParts()
    {
        var minutes = Math.Max(0, GetCompletionDailySummary().FocusMinutes);
        if (minutes < 60) return ($"{minutes}", "分钟", string.Empty, string.Empty);
        return ($"{minutes / 60}", "小时", minutes % 60 == 0 ? string.Empty : $"{minutes % 60}", minutes % 60 == 0 ? string.Empty : "分钟");
    }

    public string CompletionClockDisplay => _completedAt == default
        ? string.Empty
        : _completedAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private FocusDailySummary GetCompletionDailySummary()
    {
        var date = _completedAt == default ? _nowProvider().Date : _completedAt.Date;
        if (!ShouldRecordHistory) return new FocusDailySummary(date, TimeSpan.Zero, 0, 0);
        return _completionStatisticsProvider?.Invoke(date, LastCompletion)
            ?? FocusCompletionStatistics.Summarize(_completionHistory, date);
    }

    internal void SetCompletionStatisticsProvider(Func<DateTime, FocusSessionRecord?, FocusDailySummary>? provider)
    {
        _completionStatisticsProvider = provider;
        RefreshCompletionStatistics();
    }

    internal void RefreshCompletionStatistics()
    {
        OnPropertyChanged(nameof(CompletionTodayStatistics));
        OnPropertyChanged(nameof(CompletionTodayDurationDisplay));
        OnPropertyChanged(nameof(CompletionTodayPrimaryValue));
        OnPropertyChanged(nameof(CompletionTodayPrimaryUnit));
        OnPropertyChanged(nameof(CompletionTodaySecondaryValue));
        OnPropertyChanged(nameof(CompletionTodaySecondaryUnit));
        OnPropertyChanged(nameof(CompletionClockDisplay));
    }

    public bool IsHomeConfigurationEnabled => !IsPreparing;

    public bool IsEndConfirmationOpen
    {
        get => _isEndConfirmationOpen;
        private set
        {
            if (_isEndConfirmationOpen == value)
            {
                return;
            }

            _isEndConfirmationOpen = value;
            OnPropertyChanged();
        }
    }

    public bool IsFocusAgainConfirmationOpen
    {
        get => _isFocusAgainConfirmationOpen;
        private set
        {
            if (_isFocusAgainConfirmationOpen == value)
            {
                return;
            }

            _isFocusAgainConfirmationOpen = value;
            OnPropertyChanged();
        }
    }

    public string FocusAgainConfirmationTitle => $"是否再次专注 {_totalFocusSeconds / 60} 分钟？";

    public int PreparationSeconds
    {
        get => _preparationSeconds;
        private set
        {
            if (_preparationSeconds == value)
            {
                return;
            }

            _preparationSeconds = value;
            OnPropertyChanged();
        }
    }

    public double PreparationProgress
    {
        get => _preparationProgress;
        private set
        {
            if (Math.Abs(_preparationProgress - value) < 0.0001)
            {
                return;
            }

            _preparationProgress = value;
            OnPropertyChanged();
        }
    }

    public string RemainingTimeDisplay => $"{RemainingFocusSeconds / 60:00}:{RemainingFocusSeconds % 60:00}";

    public double RemainingProgress => _remainingProgress;

    public int ElapsedFocusSeconds => Math.Max(0, TotalFocusSeconds - RemainingFocusSeconds);

    public string ElapsedTimeDisplay => FormatEndConfirmationDuration(ElapsedFocusSeconds);
    public string EndConfirmationElapsedDisplay => ElapsedFocusSeconds < 60
        ? $"{ElapsedFocusSeconds}秒"
        : $"{ElapsedFocusSeconds / 60}分{ElapsedFocusSeconds % 60}秒";
    public string EndConfirmationMinutesDisplay => ElapsedFocusSeconds < 60 ? string.Empty : (ElapsedFocusSeconds / 60).ToString();
    public string EndConfirmationMinutesUnitDisplay => ElapsedFocusSeconds < 60 ? string.Empty : " 分 ";
    public string EndConfirmationSecondsDisplay => (ElapsedFocusSeconds % 60).ToString();
    public double EndConfirmationProgress => Math.Clamp((double)ElapsedFocusSeconds / MinimumSavedFocusSeconds, 0, 1);

    public bool IsShortEndConfirmation => ElapsedFocusSeconds < MinimumSavedFocusSeconds;

    public bool IsNormalEndConfirmation => !IsShortEndConfirmation;

    public string CompletedDurationDisplay => FormatDuration(_completedFocusSeconds);

    public string CompletedTimeDisplay => $"{Math.Max(0, _completedFocusSeconds) / 60:00}:{Math.Max(0, _completedFocusSeconds) % 60:00}";

    public string CompletionTodayTotalDisplay
    {
        get
        {
            var referenceDate = _completedAt == default ? _nowProvider().Date : _completedAt.Date;
            var totalMinutes = (int)(_completionHistory
                .Where(record => record.CompletedAt.Date == referenceDate)
                .Sum(record => record.ActualDuration.TotalSeconds) / 60);
            return totalMinutes >= 60
                ? $"{totalMinutes / 60}h {totalMinutes % 60}m"
                : $"{totalMinutes}m";
        }
    }

    public string CompletedDurationPrimaryValue => GetCompletedDurationParts().PrimaryValue;

    public string CompletedDurationPrimaryUnit => GetCompletedDurationParts().PrimaryUnit;

    public string CompletedDurationSecondaryValue => GetCompletedDurationParts().SecondaryValue;

    public string CompletedDurationSecondaryUnit => GetCompletedDurationParts().SecondaryUnit;

    public int CompletedDurationMinutes => Math.Max(0, _completedFocusSeconds) / 60;

    public string TodayTotalDisplay => FormatDuration(_todayTotalSeconds);

    public int TodayTotalMinutes => Math.Max(0, _todayTotalSeconds) / 60;

    public int TodayFocusCount
    {
        get
        {
            var referenceDate = _completedAt == default ? _nowProvider().Date : _completedAt.Date;
            return _completionHistory.Count(record => record.CompletedAt.Date == referenceDate);
        }
    }

    public string CompletedAtDisplay => _completedAt == default ? string.Empty : _completedAt.ToString("M月d日 HH:mm");

    public int TotalFocusSeconds => _totalFocusSeconds;

    public int RemainingFocusSeconds
    {
        get => _remainingFocusSeconds;
        private set
        {
            if (_remainingFocusSeconds == value)
            {
                return;
            }

            _remainingFocusSeconds = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RemainingTimeDisplay));
            OnPropertyChanged(nameof(ElapsedFocusSeconds));
            OnPropertyChanged(nameof(ElapsedTimeDisplay));
            OnPropertyChanged(nameof(EndConfirmationElapsedDisplay));
            OnPropertyChanged(nameof(EndConfirmationMinutesDisplay));
            OnPropertyChanged(nameof(EndConfirmationMinutesUnitDisplay));
            OnPropertyChanged(nameof(EndConfirmationSecondsDisplay));
            OnPropertyChanged(nameof(EndConfirmationProgress));
            OnPropertyChanged(nameof(IsShortEndConfirmation));
            OnPropertyChanged(nameof(IsNormalEndConfirmation));
        }
    }

    private bool RunTimer { get; }

    public void SetForcedModeStartPermission(Func<bool> canStartForcedMode)
    {
        _canStartForcedMode = canStartForcedMode ?? throw new ArgumentNullException(nameof(canStartForcedMode));
    }

    public void BeginForcedFocusStarting(int minutes, FocusTargetViewModel? target, Action cancel)
    {
        if (Stage is FocusFlowStage.Preparing or FocusFlowStage.Focusing || minutes <= 0)
        {
            return;
        }

        _timer.Stop();
        _authoritativeSessionId = null;
        _authoritativeSession = null;
        _totalFocusSeconds = checked(minutes * 60);
        OnPropertyChanged(nameof(FocusAgainConfirmationTitle));
        _remainingFocusSeconds = _totalFocusSeconds;
        _preparationSeconds = PreparationDurationSeconds;
        _preparationProgress = 0;
        _sessionTarget = target;
        ActiveTarget = target;
        IsForcedModeActive = true;
        _isExternalStarting = true;
        _cancelExternalStarting = cancel;
        IsEndConfirmationOpen = false;
        Stage = FocusFlowStage.Preparing;
        OnPropertyChanged(nameof(PreparationSeconds));
        OnPropertyChanged(nameof(PreparationProgress));
        OnPropertyChanged(nameof(RemainingFocusSeconds));
    }

    public void ClearForcedFocusStarting()
    {
        _isExternalStarting = false;
        _cancelExternalStarting = null;
        ResetToIdleCore();
    }

    internal DateTimeOffset? FocusPreparationStartedAtUtc => ToUtc(_engine.StartedAt);
    internal string? MeteorSessionKey => _authoritativeSessionId is { } id ? $"forced:{id:N}" :
        !_isExternalStarting && FocusPreparationStartedAtUtc is { } started ? $"local:{started.UtcTicks}" : null;
    internal FocusTargetViewModel? SessionTarget => _sessionTarget;

    private static DateTimeOffset? ToUtc(DateTime? time)
        => time is { } value ? new DateTimeOffset(value).ToUniversalTime() : null;

    internal CheckpointNormalFocusCommand? CaptureCheckpoint(Guid sessionId)
        => _engine.FocusStartedAt is { } startedAt
            ? new CheckpointNormalFocusCommand(sessionId, _engine.ElapsedFocusSeconds,
                new DateTimeOffset(startedAt).ToUniversalTime(),
                _engine.CaptureActivityIntervals().Select(interval => new FocusActivityIntervalDto(
                    interval.StartedAtUtc, interval.EndedAtUtc, interval.IsPaused)).ToArray())
            : null;

    internal void ResumeOrdinarySession(LocalFocusSessionDto session, FocusTargetViewModel? target)
    {
        ResetToIdleCore();
        AutomaticRuleId = session.AutomaticRuleId;
        AutomaticOccurrenceStartedAtUtc = session.AutomaticOccurrenceStartedAtUtc;
        _sessionTarget = target;
        ActiveTarget = target;
        _applyingAuthoritativeSession = true;
        try { SynchronizeAuthoritativeCompletedTasks(session); }
        finally { _applyingAuthoritativeSession = false; }
        _engine.Resume(session.ConfiguredSeconds, session.ActualSeconds, session.PreparationStartedAtUtc.LocalDateTime,
            (session.FocusStartedAtUtc ?? session.PreparationStartedAtUtc).LocalDateTime,
            session.TargetId is { } targetId ? new FocusSessionTargetContext(targetId, session.TargetNameSnapshot ?? target?.Name ?? string.Empty) : null,
            session.ActivityIntervals.Select(interval =>
                new FocusActivityInterval(interval.StartedAtUtc, interval.EndedAtUtc, interval.IsPaused)).ToArray());
        if (RunTimer)
        {
            _focusStopwatch.Restart();
            _lastFocusElapsed = TimeSpan.Zero;
        }
        SyncCompletedTaskIdsToEngine();
        SyncFromEngine();
        RefreshGreeting();
        if (RunTimer) _timer.Start();
    }

    internal void ShowInterruptedFocusHome() => ResetToIdleCore();

    public Guid? AutomaticRuleId { get; private set; }
    public DateTimeOffset? AutomaticOccurrenceStartedAtUtc { get; private set; }
    public bool Start(int minutes, FocusTargetViewModel? target = null, bool forcedMode = false,
        Guid? automaticRuleId = null, DateTimeOffset? automaticOccurrenceStartedAtUtc = null)
    {
        if (Stage is FocusFlowStage.Preparing or FocusFlowStage.Focusing)
        {
            return false;
        }

        if (forcedMode && !_canStartForcedMode())
        {
            return false;
        }

        _timer.Stop();
        _isExternalStarting = false;
        _cancelExternalStarting = null;
        _preparationStopwatch.Reset();
        _focusStopwatch.Reset();
        _lastPreparationElapsed = TimeSpan.Zero;
        _lastFocusElapsed = TimeSpan.Zero;
        _sessionTarget = target;
        AutomaticRuleId = automaticRuleId;
        AutomaticOccurrenceStartedAtUtc = automaticOccurrenceStartedAtUtc;
        _engine.Start(
            minutes,
            forcedMode,
            target is null ? null : new FocusSessionTargetContext(target.TargetId, target.Name));
        _lastRecordedCompletion = null;
        SyncFromEngine();
        ActiveTarget = target;
        RefreshTaskGroups();
        _sessionCompletedTaskSet.Clear();
        SessionCompletedTasks.Clear();
        OnPropertyChanged(nameof(SessionCompletedTaskCount));
        OnPropertyChanged(nameof(SessionCompletedTaskSummary));
        OnPropertyChanged(nameof(CanExpandCompletedTasks));
        _toggleTaskPanelCompletedTasksCommand.NotifyCanExecuteChanged();
        IsCompletedTasksExpanded = false;
        CloseTaskMenus();
        Stage = FocusFlowStage.Preparing;
        if (RunTimer)
        {
            _preparationStopwatch.Start();
            _timer.Interval = TimeSpan.FromMilliseconds(16);
            _timer.Start();
        }

        return true;
    }

    public void ApplyAuthoritativeSession(
        LocalFocusSessionDto session,
        FocusTargetViewModel? target = null,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsForcedMode)
        {
            throw new ArgumentException("只能将后台强制会话投影到强制模式界面。", nameof(session));
        }

        var isSameSession = _authoritativeSessionId == session.SessionId;
        if (!isSameSession)
        {
            _timer.Stop();
            _preparationStopwatch.Reset();
            _focusStopwatch.Reset();
        }
        if (session.Status != LocalFocusSessionStatusDto.Preparing)
        {
            _isExternalStarting = false;
            _cancelExternalStarting = null;
        }
        _authoritativeSessionId = session.SessionId;
        _authoritativeSession = session;
        AutomaticRuleId = session.AutomaticRuleId;
        AutomaticOccurrenceStartedAtUtc = session.AutomaticOccurrenceStartedAtUtc;
        OnPropertyChanged(nameof(IsServiceOwnedForcedSession));
        OnPropertyChanged(nameof(AuthoritativeSessionId));
        _totalFocusSeconds = session.ConfiguredSeconds;
        OnPropertyChanged(nameof(TotalFocusSeconds));
        OnPropertyChanged(nameof(FocusAgainConfirmationTitle));
        IsForcedModeActive = true;
        IsEndConfirmationOpen = false;

        var projectedTarget = target;
        if (projectedTarget is null && !string.IsNullOrWhiteSpace(session.TargetNameSnapshot))
        {
            projectedTarget = new FocusTargetViewModel(
                session.TargetNameSnapshot,
                targetId: session.TargetId);
            foreach (var task in session.CompletedTasks.OrderBy(task => task.SortOrder))
            {
                projectedTarget.AddTask(
                    task.TaskId,
                    task.TaskNameSnapshot,
                    true,
                    completedAtUtc: task.CompletedAtUtc);
            }
        }

        _applyingAuthoritativeSession = true;
        try
        {
            _sessionTarget = projectedTarget;
            ActiveTarget = projectedTarget;
            SynchronizeAuthoritativeCompletedTasks(session);
        }
        finally
        {
            _applyingAuthoritativeSession = false;
        }
        _authoritativeClockUtc = nowUtc ?? DateTimeOffset.UtcNow;
        _authoritativeClockTimestamp = Stopwatch.GetTimestamp();
        RefreshAuthoritativeTime(_authoritativeClockUtc);
        if (IsFocusing) RefreshGreeting();

        if (session.Status == LocalFocusSessionStatusDto.Completed)
        {
            RecordAuthoritativeCompletion(session);
            _timer.Stop();
        }
        else if (RunTimer)
        {
            _timer.Start();
        }
    }

    public void AdvanceOneSecond()
    {
        if (IsFocusing) RefreshGreeting();
        RefreshTaskGroupsIfLocalDateChanged();
        if (_authoritativeSession is not null &&
            _authoritativeSession.Status != LocalFocusSessionStatusDto.Completed)
        {
            RefreshAuthoritativeTime(DateTimeOffset.UtcNow.AddSeconds(1));
            return;
        }

        if (Stage == FocusFlowStage.Preparing)
        {
            AdvancePreparationBy(TimeSpan.FromSeconds(1));
            return;
        }

        if (Stage == FocusFlowStage.Focusing)
        {
            SyncCompletedTaskIdsToEngine();
            _engine.AdvanceFocusBy(TimeSpan.FromSeconds(1));
            SyncFromEngine();
        }
    }

    public void AdvancePreparationBy(TimeSpan elapsed)
    {
        if (Stage != FocusFlowStage.Preparing || elapsed <= TimeSpan.Zero)
        {
            return;
        }

        SyncCompletedTaskIdsToEngine();
        _engine.AdvancePreparationBy(elapsed);
        if (_engine.State == FocusSessionState.Focusing)
        {
            _preparationStopwatch.Stop();
            _focusStopwatch.Restart();
        }
        SyncFromEngine();
    }

    public bool MovePendingTask(FocusTaskViewModel task, FocusTaskViewModel target, bool insertAfter)
    {
        if (Stage != FocusFlowStage.Focusing || ActiveTarget is null ||
            task.IsCompleted || target.IsCompleted || ReferenceEquals(task, target))
        {
            return false;
        }

        var tasks = ActiveTarget.Tasks;
        var oldIndex = tasks.IndexOf(task);
        var targetIndex = tasks.IndexOf(target);
        if (oldIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var newIndex = insertAfter
            ? oldIndex < targetIndex ? targetIndex : targetIndex + 1
            : oldIndex < targetIndex ? targetIndex - 1 : targetIndex;
        newIndex = Math.Clamp(newIndex, 0, tasks.Count - 1);
        if (newIndex == oldIndex)
        {
            return false;
        }

        tasks.Move(oldIndex, newIndex);
        return true;
    }

    private void OnTimerTick()
    {
        UpdateCountdown();
        if (IsFocusing) RefreshGreeting();
        RefreshTaskGroupsIfLocalDateChanged();
    }

    private void UpdateCountdown()
    {
        if (_isExternalStarting && _authoritativeSession is null) return;

        // Timer ticks only publish the current state. Delayed or skipped ticks
        // are covered by the next monotonic time sample.
        if (_authoritativeSession is { Status: not LocalFocusSessionStatusDto.Completed })
        {
            RefreshAuthoritativeTime(_authoritativeClockUtc + Stopwatch.GetElapsedTime(_authoritativeClockTimestamp));
            return;
        }

        if (Stage == FocusFlowStage.Preparing)
        {
            var elapsed = _preparationStopwatch.Elapsed;
            var delta = elapsed - _lastPreparationElapsed;
            _lastPreparationElapsed = elapsed;
            AdvancePreparationBy(delta);
            return;
        }

        if (Stage != FocusFlowStage.Focusing) return;

        var focusElapsed = _focusStopwatch.Elapsed;
        var focusDelta = focusElapsed - _lastFocusElapsed;
        _lastFocusElapsed = focusElapsed;
        SyncCompletedTaskIdsToEngine();
        _engine.AdvanceFocusBy(focusDelta);
        SyncFromEngine();
    }

    private void CancelPreparation()
    {
        if (Stage != FocusFlowStage.Preparing)
        {
            return;
        }

        if (_isExternalStarting)
        {
            var cancel = _cancelExternalStarting;
            _cancelExternalStarting = null;
            cancel?.Invoke();
            ResetToIdleCore();
            return;
        }

        _timer.Stop();
        _preparationStopwatch.Reset();
        _focusStopwatch.Reset();
        _engine.CancelPreparation();
        FocusDiscarded?.Invoke(this, EventArgs.Empty);
        SyncFromEngine();
    }

    private void OpenEndConfirmation()
    {
        if (Stage != FocusFlowStage.Focusing || IsEndConfirmationOpen || IsForcedModeActive) return;

        // Commit the time since the last tick before freezing both clocks.
        _focusStopwatch.Stop();
        if (RunTimer) UpdateCountdown();
        if (_engine.RequestEnd())
        {
            OnPropertyChanged(nameof(ElapsedFocusSeconds));
            OnPropertyChanged(nameof(ElapsedTimeDisplay));
            OnPropertyChanged(nameof(EndConfirmationElapsedDisplay));
            OnPropertyChanged(nameof(EndConfirmationMinutesDisplay));
            OnPropertyChanged(nameof(EndConfirmationMinutesUnitDisplay));
            OnPropertyChanged(nameof(EndConfirmationSecondsDisplay));
            OnPropertyChanged(nameof(EndConfirmationProgress));
            OnPropertyChanged(nameof(IsShortEndConfirmation));
            OnPropertyChanged(nameof(IsNormalEndConfirmation));
            _timer.Stop();
            IsEndConfirmationOpen = true;
        }
    }

    private void ContinueFocus()
    {
        if (!_engine.ContinueFocus())
        {
            return;
        }

        if (RunTimer)
        {
            _focusStopwatch.Start();
            _timer.Start();
        }
        IsEndConfirmationOpen = false;
    }

    private void DiscardShortFocus()
    {
        if (!IsEndConfirmationOpen || !IsShortEndConfirmation || Stage != FocusFlowStage.Focusing)
        {
            return;
        }

        var elapsed = TimeSpan.FromSeconds(ElapsedFocusSeconds);
        FocusDiscarded?.Invoke(this, EventArgs.Empty);
        ResetToIdleCore();
        FocusResultReturnedHome?.Invoke(
            this,
            new FocusResultReturnedHomeEventArgs(
                FocusResultKind.EarlyEndedDiscarded,
                elapsed,
                0));
    }

    private void CompleteFocus()
    {
        SyncCompletedTaskIdsToEngine();
        if (!_engine.ConfirmEnd())
        {
            return;
        }

        FinishCompletedFocus();
    }

    internal void SaveOrdinaryFocusForAccountChange()
    {
        if (IsFocusing && !IsForcedModeActive) CompleteFocus();
    }

    internal void ClearAccountData()
    {
        ResetToIdleCore();
        CompletionRecordStatus.Clear();
    }

#if DEBUG
    internal bool CompleteForDebug()
    {
        if (!IsFocusing || IsServiceOwnedForcedSession) return false;
        SyncCompletedTaskIdsToEngine();
        if (!_engine.CompleteForDebug()) return false;
        FinishCompletedFocus();
        return true;
    }
#endif

    private void FinishCompletedFocus()
    {
        _timer.Stop();
        _preparationStopwatch.Reset();
        _focusStopwatch.Stop();
        SyncFromEngine();
        OnPropertyChanged(nameof(CompletedDurationDisplay));
        OnPropertyChanged(nameof(CompletedTimeDisplay));
        OnPropertyChanged(nameof(CompletedDurationPrimaryValue));
        OnPropertyChanged(nameof(CompletedDurationPrimaryUnit));
        OnPropertyChanged(nameof(CompletedDurationSecondaryValue));
        OnPropertyChanged(nameof(CompletedDurationSecondaryUnit));
        OnPropertyChanged(nameof(CompletedDurationMinutes));
        OnPropertyChanged(nameof(TodayTotalDisplay));
        OnPropertyChanged(nameof(TodayTotalMinutes));
        OnPropertyChanged(nameof(TodayFocusCount));
        OnPropertyChanged(nameof(CompletionTodayTotalDisplay));
        RefreshCompletionStatistics();
        OnPropertyChanged(nameof(CompletedAtDisplay));
        Stage = FocusFlowStage.Completed;
    }

    private void CompleteFocusAndReturnHome()
    {
        CompleteFocus();
        if (Stage == FocusFlowStage.Completed)
        {
            ReturnHome();
        }
    }

    private void ReturnHome()
    {
        if (IsForcedModeActive && Stage is (FocusFlowStage.Preparing or FocusFlowStage.Focusing))
        {
            return;
        }

        FocusResultReturnedHomeEventArgs? result = null;
        if (Stage == FocusFlowStage.Completed && LastCompletion is { } completion)
        {
            result = new FocusResultReturnedHomeEventArgs(
                completion.CompletionKind == FocusCompletionKind.Natural
                    ? FocusResultKind.NaturalCompleted
                    : FocusResultKind.EarlyEndedSaved,
                completion.ActualDuration,
                SessionCompletedTaskCount);
        }

        _timer.Stop();
        ResetToIdleCore();
        if (result is not null)
        {
            FocusResultReturnedHome?.Invoke(this, result);
        }
    }

    private void ResetToIdleCore()
    {
        _timer.Stop();
        _isExternalStarting = false;
        _cancelExternalStarting = null;
        _preparationStopwatch.Reset();
        _focusStopwatch.Reset();
        IsEndConfirmationOpen = false;
        IsFocusAgainConfirmationOpen = false;
        IsForcedModeActive = false;
        _engine.ReturnHome();
        _authoritativeSessionId = null;
        _authoritativeSession = null;
        OnPropertyChanged(nameof(IsServiceOwnedForcedSession));
        OnPropertyChanged(nameof(AuthoritativeSessionId));
        _sessionTarget = null;
        SyncFromEngine();
        Stage = FocusFlowStage.Idle;
    }

    private void OpenFocusAgainConfirmation()
    {
        if (Stage == FocusFlowStage.Completed && !IsServiceOwnedForcedSession)
        {
            IsFocusAgainConfirmationOpen = true;
        }
    }

    private void FocusAgain()
    {
        IsFocusAgainConfirmationOpen = false;
        if (Stage != FocusFlowStage.Completed || IsServiceOwnedForcedSession)
        {
            return;
        }

        var configuredMinutes = _totalFocusSeconds / 60;
        Start(configuredMinutes, ActiveTarget, IsForcedModeActive && _canStartForcedMode());
        AdvancePreparationBy(FocusSessionEngine.PreparationDuration);
    }

    private void AddTask()
    {
        if (!HasTarget)
        {
            return;
        }

        // An Enter key can still reach the add button if the editor has not
        // acquired keyboard focus yet. Commit that edit instead of creating
        // a second task for the same interaction.
        var editingTask = ActiveTarget!.Tasks.FirstOrDefault(task => task.IsEditing);
        if (editingTask is not null)
        {
            ConfirmEditTask(editingTask);
            return;
        }

        CloseTaskMenus();
        if (!CanCreateRootTask) { TaskDrawer.ShowRootTaskLimitHint(); return; }
        var task = ActiveTarget!.AddTask("新任务", isNew: true);
        task.BeginEdit();
        RefreshTaskGroups();
    }

    internal void CompleteTaskAndSubTasks(FocusTaskViewModel? task)
    {
        if (!IsFocusing || _applyingAuthoritativeSession || task is null || task.IsCompleted ||
            ActiveTarget is not { } target || !target.Tasks.Contains(task)) return;
        ToggleTaskCompleted(task);
    }

    private void ToggleTaskCompleted(FocusTaskViewModel? task)
    {
        if (task is null)
        {
            return;
        }

        if (!task.IsCompleted && task.HasSubTasks)
            task.CompleteSubTasks(GetCurrentUtc());
        else
            task.ApplyCompletion(!task.IsCompleted, task.IsCompleted ? null : GetCurrentUtc());
        CloseTaskMenus();
        RefreshTaskGroups();
    }

    private void ToggleTaskMenu(FocusTaskViewModel? task)
    {
        if (task is null)
        {
            return;
        }

        foreach (var item in ActiveTarget?.Tasks ?? [])
        {
            item.IsFocusMenuOpen = ReferenceEquals(item, task) && !item.IsFocusMenuOpen;
        }
    }

    private static void BeginEditTask(FocusTaskViewModel? task)
    {
        task?.BeginEdit();
    }

    private void ConfirmEditTask(FocusTaskViewModel? task)
    {
        if (task is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(task.EditName))
        {
            if (task.IsNew)
            {
                ActiveTarget?.RemoveTask(task);
            }
            else
            {
                task.CancelEdit();
            }

            RefreshTaskGroups();
            return;
        }

        task.CommitEdit();
        RefreshTaskGroups();
    }

    private void DeleteTask(FocusTaskViewModel? task)
    {
        if (task is not null)
        {
            ActiveTarget?.RemoveTask(task);
            var removedFromSession = _sessionCompletedTaskSet.Remove(task);
            SessionCompletedTasks.Remove(task);
            OnPropertyChanged(nameof(SessionCompletedTaskCount));
            OnPropertyChanged(nameof(SessionCompletedTaskSummary));
            OnPropertyChanged(nameof(CanExpandCompletedTasks));
            RefreshTaskGroups();
            if (removedFromSession && IsServiceOwnedForcedSession)
            {
                AuthoritativeTasksChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void SubscribeTarget(FocusTargetViewModel? target)
    {
        if (target is null)
        {
            return;
        }

        target.Tasks.CollectionChanged += Tasks_CollectionChanged;
        foreach (var task in target.Tasks)
        {
            task.PropertyChanged += Task_PropertyChanged;
            task.DetailsChanged += Task_DetailsChanged;
        }
    }

    private void UnsubscribeTarget(FocusTargetViewModel? target)
    {
        if (target is null)
        {
            return;
        }

        target.Tasks.CollectionChanged -= Tasks_CollectionChanged;
        foreach (var task in target.Tasks)
        {
            task.PropertyChanged -= Task_PropertyChanged;
            task.DetailsChanged -= Task_DetailsChanged;
        }
    }

    private void Tasks_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (FocusTaskViewModel task in e.OldItems)
            {
                task.PropertyChanged -= Task_PropertyChanged;
                task.DetailsChanged -= Task_DetailsChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (FocusTaskViewModel task in e.NewItems)
            {
                task.PropertyChanged += Task_PropertyChanged;
                task.DetailsChanged += Task_DetailsChanged;
            }
        }

        NormalizeFocusTaskOrder();
        RefreshTaskGroups();
        if (!_applyingAuthoritativeSession && ActiveTarget is not null)
        {
            TargetTasksChanged?.Invoke(this, ActiveTarget);
        }
    }

    private void Task_DetailsChanged(object? sender, EventArgs e)
    {
        if (!_applyingAuthoritativeSession && ActiveTarget is not null)
        {
            if (IsFocusing && sender is FocusTaskViewModel { IsUpdatingDetails: true } changedTask)
                CompleteFromSubTasks(changedTask);
            TaskDrawer.RefreshSubTaskQuota();
            TargetTasksChanged?.Invoke(this, ActiveTarget);
            if (IsServiceOwnedForcedSession && sender is FocusTaskViewModel task &&
                (task.CompletionChangedWithDetails || _sessionCompletedTaskSet.Contains(task)))
                AuthoritativeTasksChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CompleteFromSubTasks(FocusTaskViewModel task)
    {
        // Keep manual completion for plain tasks and preserve the first completion time.
        if (!task.HasSubTasks) return;
        var completed = task.SubTasks.All(child => child.IsCompleted);
        task.ApplyCompletion(completed, completed ? task.CompletedAtUtc ?? GetCurrentUtc() : null);
    }

    private void Task_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var updatingDetails = sender is FocusTaskViewModel { IsUpdatingDetails: true };
        if (e.PropertyName == nameof(FocusTaskViewModel.IsCompleted) && sender is FocusTaskViewModel changedTask)
        {
            NormalizeFocusTaskOrder();
            if (Stage == FocusFlowStage.Focusing && changedTask.IsCompleted)
            {
                if (_sessionCompletedTaskSet.Add(changedTask))
                {
                    SessionCompletedTasks.Add(changedTask);
                    OnPropertyChanged(nameof(SessionCompletedTaskCount));
                    OnPropertyChanged(nameof(SessionCompletedTaskSummary));
                    OnPropertyChanged(nameof(CanExpandCompletedTasks));
                }
            }
            else if (!changedTask.IsCompleted && _sessionCompletedTaskSet.Remove(changedTask))
            {
                SessionCompletedTasks.Remove(changedTask);
                OnPropertyChanged(nameof(SessionCompletedTaskCount));
                OnPropertyChanged(nameof(SessionCompletedTaskSummary));
                OnPropertyChanged(nameof(CanExpandCompletedTasks));
            }
        }

        if (e.PropertyName is nameof(FocusTaskViewModel.IsCompleted) or
            nameof(FocusTaskViewModel.CompletedAtUtc) or
            nameof(FocusTaskViewModel.Name) or
            nameof(FocusTaskViewModel.IsEditing))
        {
            RefreshTaskGroups();
            if (!_applyingAuthoritativeSession && !updatingDetails &&
                (e.PropertyName is nameof(FocusTaskViewModel.IsCompleted) or nameof(FocusTaskViewModel.Name)) &&
                ActiveTarget is not null)
            {
                TargetTasksChanged?.Invoke(this, ActiveTarget);
            }
        }

        if (!_applyingAuthoritativeSession && !updatingDetails && IsServiceOwnedForcedSession &&
            (e.PropertyName == nameof(FocusTaskViewModel.IsCompleted) ||
             e.PropertyName == nameof(FocusTaskViewModel.Name) &&
             sender is FocusTaskViewModel renamedTask &&
             _sessionCompletedTaskSet.Contains(renamedTask)))
        {
            AuthoritativeTasksChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void NormalizeFocusTaskOrder()
    {
        if (_applyingAuthoritativeSession || !IsFocusing || ActiveTarget is not { } target) return;
        var desired = target.Tasks.Where(task => !task.IsCompleted)
            .Concat(target.Tasks.Where(task => task.IsCompleted).OrderBy(task => task.CompletedAtUtc)).ToArray();
        // Publish one final save from the caller, rather than one save per collection move.
        _applyingAuthoritativeSession = true;
        try
        {
            for (var index = 0; index < desired.Length; index++)
            {
                var oldIndex = target.Tasks.IndexOf(desired[index]);
                if (oldIndex != index) target.Tasks.Move(oldIndex, index);
            }
        }
        finally { _applyingAuthoritativeSession = false; }
    }

    private void RefreshTaskGroups()
    {
        SetCompletedTasksLocalDate();
        PendingTasks.Clear();
        CompletedTasks.Clear();
        if (ActiveTarget is not null)
        {
            foreach (var task in ActiveTarget.Tasks)
            {
                if (!task.IsCompleted)
                {
                    PendingTasks.Add(task);
                }
                else if (WasCompletedOnLocalDate(task, _completedTasksLocalDate))
                {
                    CompletedTasks.Add(task);
                }
            }
        }

        TaskDrawer.RefreshTasks();
        NotifyRootTaskQuotaChanged();
        OnPropertyChanged(nameof(PendingTaskCount));
        OnPropertyChanged(nameof(PendingTaskSummary));
        _toggleTaskPanelCompletedTasksCommand.NotifyCanExecuteChanged();
        if (SessionCompletedTaskCount == 0)
        {
            IsCompletedTasksExpanded = false;
        }
    }

    private void RefreshTaskGroupsIfLocalDateChanged()
    {
        if (_completedTasksLocalDate != _nowProvider().Date)
        {
            RefreshTaskGroups();
        }
    }

    private void SetCompletedTasksLocalDate() => _completedTasksLocalDate = _nowProvider().Date;

    private static bool WasCompletedOnLocalDate(FocusTaskViewModel task, DateTime localDate)
    {
        if (task.CompletedAtUtc is not { } completedAtUtc)
        {
            return false;
        }

        var completedAtLocal = completedAtUtc.ToLocalTime().LocalDateTime;
        var tomorrow = localDate.AddDays(1);
        return completedAtLocal >= localDate && completedAtLocal < tomorrow;
    }

    private DateTimeOffset GetCurrentUtc()
    {
        var now = _nowProvider();
        return now.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(now, TimeSpan.Zero)
            : new DateTimeOffset(now).ToUniversalTime();
    }

    private void CloseTaskMenus()
    {
        foreach (var task in ActiveTarget?.Tasks ?? [])
        {
            task.IsFocusMenuOpen = false;
        }
    }

    private void SyncFromEngine()
    {
        if (_totalFocusSeconds != _engine.ConfiguredSeconds)
        {
            _totalFocusSeconds = _engine.ConfiguredSeconds;
            OnPropertyChanged(nameof(TotalFocusSeconds));
            OnPropertyChanged(nameof(FocusAgainConfirmationTitle));
        }
        PreparationSeconds = _engine.PreparationSeconds;
        PreparationProgress = _engine.PreparationProgress;
        RemainingFocusSeconds = _engine.RemainingFocusSeconds;
        UpdateRemainingProgress(_engine.RemainingFocusProgress);
        IsForcedModeActive = _engine.IsForcedMode;
        IsEndConfirmationOpen = _engine.IsEndConfirmationOpen;

        if (_engine.State == FocusSessionState.Completed &&
            _engine.Completion is not null &&
            !ReferenceEquals(_lastRecordedCompletion, _engine.Completion))
        {
            _timer.Stop();
            _preparationStopwatch.Reset();
            _focusStopwatch.Stop();
            _lastRecordedCompletion = _engine.Completion;
            _completedFocusSeconds = _engine.ElapsedFocusSeconds;
            if (ShouldRecordHistory) _todayTotalSeconds += _completedFocusSeconds;
            _completedAt = _engine.CompletedAt ?? _nowProvider();
            if (ShouldRecordHistory)
            {
                _completionHistory.Add(_engine.Completion);
                _sessionTarget?.AddFocusDuration(_engine.Completion.ActualDuration);
            }
            CompletionRecorded?.Invoke(
                this,
                new FocusSessionCompletedEventArgs(
                    _engine.Completion,
                    SessionCompletedTasks.Select(task => task.Name).ToArray()));
            OnPropertyChanged(nameof(CompletedDurationDisplay));
            OnPropertyChanged(nameof(CompletedTimeDisplay));
            OnPropertyChanged(nameof(CompletedDurationPrimaryValue));
            OnPropertyChanged(nameof(CompletedDurationPrimaryUnit));
            OnPropertyChanged(nameof(CompletedDurationSecondaryValue));
            OnPropertyChanged(nameof(CompletedDurationSecondaryUnit));
            OnPropertyChanged(nameof(CompletedDurationMinutes));
            OnPropertyChanged(nameof(TodayTotalDisplay));
            OnPropertyChanged(nameof(TodayTotalMinutes));
            OnPropertyChanged(nameof(TodayFocusCount));
            OnPropertyChanged(nameof(CompletionTodayTotalDisplay));
            RefreshCompletionStatistics();
            OnPropertyChanged(nameof(CompletedAtDisplay));
            OnPropertyChanged(nameof(LastCompletion));
            OnPropertyChanged(nameof(CompletionHistory));
        }

        Stage = _engine.State switch
        {
            FocusSessionState.Preparing => FocusFlowStage.Preparing,
            FocusSessionState.Focusing => FocusFlowStage.Focusing,
            FocusSessionState.Completed => FocusFlowStage.Completed,
            _ => FocusFlowStage.Idle
        };
    }

    private void SyncCompletedTaskIdsToEngine()
    {
        _engine.UpdateCompletedTaskIds(SessionCompletedTasks.Select(task => task.TaskId));
    }

    private void RefreshAuthoritativeTime(DateTimeOffset nowUtc)
    {
        if (_authoritativeSession is not { } session)
        {
            return;
        }

        var current = nowUtc.ToUniversalTime();
        if (session.Status == LocalFocusSessionStatusDto.Completed)
        {
            PreparationSeconds = 0;
            PreparationProgress = 1;
            RemainingFocusSeconds = 0;
            UpdateRemainingProgress(0d);
            Stage = FocusFlowStage.Completed;
            return;
        }

        if (session.Status == LocalFocusSessionStatusDto.Preparing &&
            session.FocusStartedAtUtc is { } focusStartsAt && current < focusStartsAt)
        {
            var preparationRemaining = focusStartsAt - current;
            PreparationSeconds = Math.Clamp((int)Math.Ceiling(preparationRemaining.TotalSeconds), 1, 5);
            PreparationProgress = Math.Clamp(
                1d - preparationRemaining.TotalSeconds / FocusSessionEngine.PreparationDuration.TotalSeconds,
                0d,
                1d);
            RemainingFocusSeconds = session.ConfiguredSeconds;
            UpdateRemainingProgress(1d);
            Stage = FocusFlowStage.Preparing;
            return;
        }

        PreparationSeconds = 0;
        PreparationProgress = 1;
        var remaining = session.PlannedEndAtUtc is { } plannedEnd
            ? (int)Math.Ceiling((plannedEnd - current).TotalSeconds)
            : 0;
        RemainingFocusSeconds = Math.Clamp(remaining, 0, session.ConfiguredSeconds);
        var remainingProgress = session.PlannedEndAtUtc is { } progressEnd && session.ConfiguredSeconds > 0
            ? (progressEnd - current).TotalSeconds / session.ConfiguredSeconds
            : 0d;
        UpdateRemainingProgress(remainingProgress);
        Stage = FocusFlowStage.Focusing;
    }

    private void UpdateRemainingProgress(double value)
    {
        var progress = Math.Clamp(value, 0d, 1d);
        if (Math.Abs(_remainingProgress - progress) < 0.000001)
        {
            return;
        }

        _remainingProgress = progress;
        OnPropertyChanged(nameof(RemainingProgress));
    }

    private void SynchronizeAuthoritativeCompletedTasks(LocalFocusSessionDto session)
    {
        _sessionCompletedTaskSet.Clear();
        SessionCompletedTasks.Clear();
        if (ActiveTarget is not null)
        {
            var completedById = session.CompletedTasks.ToDictionary(task => task.TaskId, StringComparer.Ordinal);
            foreach (var task in ActiveTarget.Tasks)
            {
                var completedTask = completedById.GetValueOrDefault(task.TaskId) ??
                    session.CompletedTasks.FirstOrDefault(item => item.TaskNameSnapshot == task.Name);
                if (completedTask is not null)
                {
                    task.ApplyCompletion(true, completedTask.CompletedAtUtc ?? GetCurrentUtc());
                    if (!task.IsCompleted) continue;
                    _sessionCompletedTaskSet.Add(task);
                    SessionCompletedTasks.Add(task);
                }
            }
        }

        OnPropertyChanged(nameof(SessionCompletedTaskCount));
        OnPropertyChanged(nameof(SessionCompletedTaskSummary));
        OnPropertyChanged(nameof(CanExpandCompletedTasks));
        RefreshTaskGroups();
    }

    private void RecordAuthoritativeCompletion(LocalFocusSessionDto session)
    {
        if (_lastAuthoritativeCompletionSessionId == session.SessionId ||
            session.CompletedAtUtc is null ||
            session.CompletionKind is null)
        {
            return;
        }

        _lastAuthoritativeCompletionSessionId = session.SessionId;
        _completedFocusSeconds = session.ActualSeconds;
        _todayTotalSeconds += _completedFocusSeconds;
        _completedAt = session.CompletedAtUtc.Value.LocalDateTime;
        var record = new FocusSessionRecord(
            TimeSpan.FromSeconds(session.ConfiguredSeconds),
            TimeSpan.FromSeconds(session.ActualSeconds),
            session.PreparationStartedAtUtc.LocalDateTime,
            session.CompletedAtUtc.Value.LocalDateTime,
            (FocusCompletionKind)session.CompletionKind.Value,
            true)
        {
            TargetId = session.TargetId,
            TargetName = session.TargetNameSnapshot,
            CompletedTaskIds = session.CompletedTasks.Select(task => task.TaskId).ToArray()
        };
        // Authoritative forced sessions have already passed the service's account/VIP checks.
        ShouldRecordHistory = true;
        _completionHistory.Add(record);
        _sessionTarget?.AddFocusDuration(record.ActualDuration);
        CompletionRecorded?.Invoke(
            this,
            new FocusSessionCompletedEventArgs(
                record,
                session.CompletedTasks.Select(task => task.TaskNameSnapshot).ToArray()));
        OnPropertyChanged(nameof(CompletedDurationDisplay));
        OnPropertyChanged(nameof(CompletedTimeDisplay));
        OnPropertyChanged(nameof(CompletedDurationPrimaryValue));
        OnPropertyChanged(nameof(CompletedDurationPrimaryUnit));
        OnPropertyChanged(nameof(CompletedDurationSecondaryValue));
        OnPropertyChanged(nameof(CompletedDurationSecondaryUnit));
        OnPropertyChanged(nameof(CompletedDurationMinutes));
        OnPropertyChanged(nameof(TodayTotalDisplay));
        OnPropertyChanged(nameof(TodayTotalMinutes));
        OnPropertyChanged(nameof(TodayFocusCount));
        OnPropertyChanged(nameof(CompletionTodayTotalDisplay));
        RefreshCompletionStatistics();
        OnPropertyChanged(nameof(CompletedAtDisplay));
        OnPropertyChanged(nameof(LastCompletion));
        OnPropertyChanged(nameof(CompletionHistory));
    }

    private static string FormatDuration(int totalSeconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, totalSeconds));
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分钟";
        }

        if (duration.TotalMinutes >= 1 && duration.Seconds == 0)
        {
            return $"{duration.Minutes} 分钟";
        }

        return $"{duration.Minutes} 分 {duration.Seconds:00} 秒";
    }

    private static string FormatEndConfirmationDuration(int totalSeconds)
    {
        var secondsTotal = Math.Max(0, totalSeconds);
        var minutes = secondsTotal / 60;
        var seconds = secondsTotal % 60;
        if (minutes == 0)
        {
            return $"{seconds} 秒";
        }

        return seconds == 0
            ? $"{minutes} 分钟"
            : $"{minutes} 分 {seconds} 秒";
    }

    private (string PrimaryValue, string PrimaryUnit, string SecondaryValue, string SecondaryUnit) GetCompletedDurationParts()
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, _completedFocusSeconds));
        if (duration.TotalHours >= 1)
        {
            return ($"{(int)duration.TotalHours}", "小时", $"{duration.Minutes}", "分钟");
        }

        if (duration.TotalMinutes >= 1 && duration.Seconds == 0)
        {
            return ($"{duration.Minutes}", "分钟", string.Empty, string.Empty);
        }

        return ($"{duration.Minutes}", "分", $"{duration.Seconds:00}", "秒");
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class FocusSessionCompletedEventArgs(
    FocusSessionRecord record,
    IReadOnlyList<string> completedTaskNames) : EventArgs
{
    public FocusSessionRecord Record { get; } = record;

    public IReadOnlyList<string> CompletedTaskNames { get; } = completedTaskNames;
}

public enum FocusResultKind
{
    NaturalCompleted,
    EarlyEndedSaved,
    EarlyEndedDiscarded
}

public sealed class FocusResultReturnedHomeEventArgs(
    FocusResultKind kind,
    TimeSpan duration,
    int completedTaskCount) : EventArgs
{
    public FocusResultKind Kind { get; } = kind;

    public TimeSpan Duration { get; } = duration;

    public int CompletedTaskCount { get; } = completedTaskCount;
}
