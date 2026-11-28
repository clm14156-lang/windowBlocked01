using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Interop;
using FocusApp.Contracts;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.ViewModels;
using FocusApp.Desktop.Views;

namespace FocusApp.Desktop;

public partial class MainWindow : Window
{
    private const int ToastHotKeyId = 0x5241;
    private const uint ModControl = 0x0002;
    private const uint VirtualKeyQ = 0x51;
#if DEBUG
    private const int DebugForcedExitHotKeyId = 0x5243;
    private const uint ModShift = 0x0004;
#endif
    private HwndSource? _hotKeySource;
    private FocusFloatingWindow? _focusFloatingWindow;
    private FocusFloatingWindowViewModel? _focusFloatingViewModel;
    private readonly FocusFloatingPositionStore _floatingPositionStore;
    private FocusFloatingPosition? _lastFloatingPosition;
    private CompletionReminderWindow? _completionReminderWindow;
    private HomePage? _homePageView;
    private SettingsPage? _settingsPageView;
    private BlockingPage? _blockingPageView;
    private StatisticsPage? _statisticsPageView;
    private bool _isClosing;
    private bool _waitingForLocalRules;
    private bool _finishedLocalRules;
    private bool _exitRequested;
    internal Func<Task>? FinishLocalRuleWritesAsync { get; set; }
    internal Func<bool>? KeepInTrayOnClose { get; set; }
    private bool _ruleScrimPressed;
    private FocusFlowStage _lastFocusStage;
    private bool _entranceFromHome;
#if DEBUG
    private bool _debugForcedExitInProgress;
#endif
    private readonly DispatcherTimer _guestLoginHintCloseTimer;
    private readonly DispatcherTimer _homeUpdateCloseTimer;

    public MainWindow() : this(new FocusFloatingPositionStore()) { }

    public MainWindow(FocusFloatingPositionStore floatingPositionStore)
    {
        _floatingPositionStore = floatingPositionStore;
        InitializeComponent();
        GuestLoginHintPopup.CustomPopupPlacementCallback = PlaceGuestLoginHintPopup;
        _guestLoginHintCloseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(280)
        };
        _guestLoginHintCloseTimer.Tick += GuestLoginHintCloseTimer_Tick;
        _homeUpdateCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _homeUpdateCloseTimer.Tick += (_, _) =>
        {
            _homeUpdateCloseTimer.Stop();
            if (!HomeDownloadButton.IsMouseOver && !HomeUpdatePoptip.IsMouseOver && !HomeUpdatePoptip.IsKeyboardFocusWithin)
                CloseHomeUpdatePoptip();
        };
        HomeDownloadButton.IsVisibleChanged += (_, _) =>
        {
            if (!HomeDownloadButton.IsVisible) CloseHomeUpdatePoptip();
        };
        Deactivated += (_, _) => CloseHomeUpdatePoptip();
        DataContextChanged += MainWindow_DataContextChanged;
        Closed += MainWindow_Closed;
        SizeChanged += MainWindow_SizeChanged;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) FocusScene.FinishEntrance(); };
        PreviewKeyDown += FocusTaskCreation_PreviewKeyDown;
#if DEBUG
        PreviewKeyDown += MeteorDebug_PreviewKeyDown;
        var completeFocusForDebug = new RoutedCommand(nameof(MainWindowViewModel.CompleteFocusForDebugAsync), typeof(MainWindow));
        InputBindings.Add(new KeyBinding(completeFocusForDebug, Key.W, ModifierKeys.Control));
        CommandBindings.Add(new CommandBinding(completeFocusForDebug, DebugCompleteFocus_Executed,
            (_, args) =>
            {
                args.CanExecute = DataContext is MainWindowViewModel { CurrentPage: NavigationPage.Home } model &&
                    model.HomePage.FocusSession.IsFocusing;
                args.Handled = true;
            }));
#endif
    }

#if DEBUG
    private async void DebugCompleteFocus_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MainWindowViewModel model) await model.CompleteFocusForDebugAsync();
    }
#endif

    private void FocusTaskCreation_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsActive || e.Key != Key.Tab ||
            DataContext is not MainWindowViewModel { CurrentPage: NavigationPage.Home } model ||
            !model.HomePage.FocusSession.IsFocusing || model.HomePage.FocusSession.IsEndConfirmationOpen)
            return;

        // Only the focus surface, drawer, or window itself participates; modal and popup routes do not.
        var source = e.OriginalSource as DependencyObject;
        if (!ReferenceEquals(source, this) && FindVisualAncestor<FocusFlowView>(source) is null &&
            !ReferenceEquals(FindVisualAncestor<FocusTaskDrawer>(source), FocusTaskDrawerPanel))
            return;

        FocusTaskDrawerPanel.TryHandleCreationKey(e, allowOpening: true);
    }

#if DEBUG
    private void MeteorDebug_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.IsRepeat || e.Key != Key.X || Keyboard.Modifiers != ModifierKeys.Control ||
            DataContext is not MainWindowViewModel { CurrentPage: NavigationPage.Home }) return;

        var source = Keyboard.FocusedElement as DependencyObject;
        if (FindVisualAncestor<TextBoxBase>(source) is not null || FindVisualAncestor<PasswordBox>(source) is not null ||
            FindVisualAncestor<ComboBox>(source) is { IsEditable: true }) return;

        e.Handled = FocusScene.TryPlayMeteorForDebug();
    }
#endif

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || !e.WidthChanged || DataContext is not MainWindowViewModel viewModel ||
            !viewModel.HomePage.FocusSession.TaskDrawer.IsOpen) return;
        var area = MonitorWorkAreaProvider.GetForWindow(this).WorkArea;
        Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - ActualWidth));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hotKeySource = (HwndSource)PresentationSource.FromVisual(this)!;
        _hotKeySource.AddHook(MainWindowHook);
        if (KeepInTrayOnClose is not null && !DesktopWindowCommands.Register(_hotKeySource.Handle))
            KeepInTrayOnClose = null;
        NativeMethods.RegisterHotKey(_hotKeySource.Handle, ToastHotKeyId, ModControl, VirtualKeyQ);
#if DEBUG
        NativeMethods.RegisterHotKey(_hotKeySource.Handle, DebugForcedExitHotKeyId, ModShift, VirtualKeyQ);
#endif
    }

    private IntPtr MainWindowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (KeepInTrayOnClose is not null && msg == DesktopWindowCommands.Message)
        {
            handled = true;
            if (wParam == DesktopWindowCommands.Activate) RestoreFromFocusFloatingWindow();
            else if (wParam == DesktopWindowCommands.Exit && !IsForcedExitBlocked())
            {
                _exitRequested = true;
                Dispatcher.BeginInvoke(RequestExit);
                return 1;
            }
            return IntPtr.Zero;
        }

        if (msg == NativeMethods.WmHotKey && wParam.ToInt32() == ToastHotKeyId)
        {
            AutomaticBlockingToastService.Show();
            handled = true;
        }
#if DEBUG
        else if (msg == NativeMethods.WmHotKey && wParam.ToInt32() == DebugForcedExitHotKeyId)
        {
            handled = true;
            if (!_debugForcedExitInProgress && DataContext is MainWindowViewModel viewModel)
            {
                _debugForcedExitInProgress = true;
                _ = EndForcedFocusForDebugAsync(viewModel);
            }
        }
#endif

        return IntPtr.Zero;
    }

    private void MainWindow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        FocusScene.FinishEntrance();
        if (e.OldValue is MainWindowViewModel oldViewModel)
        {
            oldViewModel.HomePage.FocusSession.PropertyChanged -= FocusSession_PropertyChanged;
            oldViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
            oldViewModel.SoftwareUpdates.PropertyChanged -= UpdateState_PropertyChanged;
        }

        if (e.NewValue is MainWindowViewModel newViewModel)
        {
            _lastFocusStage = newViewModel.HomePage.FocusSession.Stage;
            _entranceFromHome = newViewModel.HomePage.FocusSession.IsPreparing;
            newViewModel.HomePage.FocusSession.PropertyChanged += FocusSession_PropertyChanged;
            newViewModel.PropertyChanged += MainViewModel_PropertyChanged;
            newViewModel.SoftwareUpdates.PropertyChanged += UpdateState_PropertyChanged;
            ShowCurrentPage(newViewModel);
            if (newViewModel.HomePage.FocusSession.IsPreparing) FocusScene.PrepareEntranceResources();
        }
    }

    private void UpdateState_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SoftwareUpdateViewModel.HasUpdate) &&
            DataContext is MainWindowViewModel { SoftwareUpdates.HasUpdate: false }) CloseHomeUpdatePoptip();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsWithinButton(e.OriginalSource as DependencyObject) &&
            e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private static bool IsWithinButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    private void HomeDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { SoftwareUpdates.HasUpdate: true }) return;
        _homeUpdateCloseTimer.Stop();
        if (HomeUpdatePoptip.IsVisible) { CloseHomeUpdatePoptip(); return; }
        HomeUpdatePoptip.Visibility = Visibility.Visible;
        if (!HomeDownloadButton.IsMouseOver) HomeUpdateLaterButton.Focus();
    }

    private void UpdatePoptip_MouseEnter(object sender, MouseEventArgs e) => _homeUpdateCloseTimer.Stop();

    private void UpdatePoptip_MouseLeave(object sender, MouseEventArgs e)
    {
        if (HomeUpdatePoptip.IsVisible) _homeUpdateCloseTimer.Start();
    }

    private void UpdatePoptip_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !HomeUpdatePoptip.IsVisible) return;
        CloseHomeUpdatePoptip(restoreFocus: true);
        e.Handled = true;
    }

    private void UpdateAction_Click(object sender, RoutedEventArgs e) => CloseHomeUpdatePoptip(restoreFocus: true);

    private void CloseHomeUpdatePoptip(bool restoreFocus = false)
    {
        _homeUpdateCloseTimer.Stop();
        if (restoreFocus && HomeUpdatePoptip.IsKeyboardFocusWithin) HomeDownloadButton.Focus();
        HomeUpdatePoptip.Visibility = Visibility.Collapsed;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        HandleMinimizeRequest();
    }

    private void FocusFlowView_MinimizeRequested(object? sender, EventArgs e)
    {
        HandleMinimizeRequest();
    }

    private void HandleMinimizeRequest()
    {
        if (DataContext is MainWindowViewModel viewModel &&
            viewModel.HomePage.FocusSession.IsFocusing &&
            viewModel.SettingsPage.IsFloatingWindowEnabled)
        {
            ShowFocusFloatingWindow(viewModel.HomePage.FocusSession);
            return;
        }

        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void RequestExit()
    {
        if (IsForcedExitBlocked())
        {
            _exitRequested = false;
            return;
        }
        _exitRequested = true;
        Close();
    }

    private bool IsForcedExitBlocked() => DataContext is MainWindowViewModel model &&
        model.HomePage.FocusSession is { IsForcedModeActive: true } session && (session.IsFocusing || session.IsPreparing);

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && !_exitRequested && KeepInTrayOnClose?.Invoke() == true)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (IsForcedExitBlocked())
        {
            _exitRequested = false;
            e.Cancel = true;
        }
        if (!e.Cancel && !_finishedLocalRules && FinishLocalRuleWritesAsync is { } finish)
        {
            e.Cancel = true;
            if (!_waitingForLocalRules) _ = CloseAfterLocalRulesAsync(finish);
        }
        _isClosing = !e.Cancel;
    }

    private async Task CloseAfterLocalRulesAsync(Func<Task> finish)
    {
        _waitingForLocalRules = true;
        try
        {
            await finish();
            // Keep the exit intent during asynchronous saves and the final Closing event.
            await System.Windows.Threading.Dispatcher.Yield();
            _finishedLocalRules = true;
            RequestExit();
        }
        catch (Exception error)
        {
            _exitRequested = false;
            DesktopDiagnostics.RecordException("Application.ExitSave", error);
            MessageBox.Show(this, "退出前保存失败，请重试。\n" + error.Message,
                "专注时光", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _waitingForLocalRules = _finishedLocalRules = false; }
    }

    private void ShowFocusFloatingWindow(FocusSessionViewModel session)
    {
        if (_focusFloatingWindow is not null)
        {
            Hide();
            return;
        }

        _focusFloatingViewModel = new FocusFloatingWindowViewModel(session);
        _focusFloatingViewModel.MembershipRequested += FloatingSubTaskMembershipRequested;
        _focusFloatingWindow = new FocusFloatingWindow
        {
            DataContext = _focusFloatingViewModel
        };
        var savedPosition = _lastFloatingPosition ?? _floatingPositionStore.Load();
        MonitorWorkAreaProvider.RestorePosition(_focusFloatingWindow, this, savedPosition);
        _focusFloatingWindow.RestoreDockedState(savedPosition?.DockedPosition);
        _focusFloatingWindow.ExpandRequested += FocusFloatingWindow_ExpandRequested;
        _focusFloatingWindow.UserPositionChanged += FocusFloatingWindow_UserPositionChanged;
        _focusFloatingWindow.Closed += FocusFloatingWindow_Closed;
        Hide();
        _focusFloatingWindow.Show();
    }

    private void FocusFloatingWindow_UserPositionChanged(object? sender, EventArgs e)
    {
        if (sender is not FocusFloatingWindow window) return;
        RememberFloatingPosition(window);
    }

    private void RememberFloatingPosition(FocusFloatingWindow window)
    {
        _lastFloatingPosition = window.GetPositionForMemory();
        _floatingPositionStore.Save(_lastFloatingPosition);
    }

    private void FocusFloatingWindow_ExpandRequested(object? sender, EventArgs e)
    {
        RestoreFromFocusFloatingWindow();
    }

    private void FloatingSubTaskMembershipRequested(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _focusFloatingViewModel) || DataContext is not MainWindowViewModel model) return;
        RestoreFromFocusFloatingWindow();
        model.OpenVipCommand.Execute(null);
    }

    private void FocusFloatingWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is FocusFloatingWindow closedWindow)
            closedWindow.UserPositionChanged -= FocusFloatingWindow_UserPositionChanged;
        if (!ReferenceEquals(sender, _focusFloatingWindow))
        {
            return;
        }

        _focusFloatingWindow = null;
        _focusFloatingViewModel?.Dispose();
        _focusFloatingViewModel = null;

        if (!_isClosing && !IsVisible)
        {
            Show();
            Activate();
        }
    }

    private void RestoreFromFocusFloatingWindow()
    {
        var floatingWindow = _focusFloatingWindow;
        if (floatingWindow is not null) RememberFloatingPosition(floatingWindow);
        _focusFloatingWindow = null;
        _focusFloatingViewModel?.Dispose();
        _focusFloatingViewModel = null;

        if (floatingWindow is not null)
        {
            floatingWindow.ExpandRequested -= FocusFloatingWindow_ExpandRequested;
            floatingWindow.Close();
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void FocusSession_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not FocusSessionViewModel session) return;
        if (e.PropertyName == nameof(FocusSessionViewModel.PreparationProgress) &&
            session.IsPreparing && session.PreparationProgress is >= 0.98 and < 1 && _entranceFromHome &&
            IsLoaded && IsVisible && WindowState != WindowState.Minimized)
            FocusScene.PrepareEntranceSnapshot(HomeSurface);

        if (e.PropertyName != nameof(FocusSessionViewModel.Stage))
        {
            return;
        }

        var previousStage = _lastFocusStage;
        _lastFocusStage = session.Stage;
        if (session.IsPreparing)
        {
            FocusScene.FinishEntrance();
            // "Focus again" skips the preparation page; do not flash a home snapshot
            // when returning directly from the completion scene.
            _entranceFromHome = previousStage == FocusFlowStage.Idle;
            FocusScene.PrepareEntranceResources();
        }
        else if (session.IsFocusing && previousStage == FocusFlowStage.Preparing &&
                 _entranceFromHome && IsLoaded && IsVisible && WindowState != WindowState.Minimized)
            FocusScene.BeginEntrance(HomeSurface, FocusHomeExitSnapshot);
        else
            FocusScene.FinishEntrance();

        if (!session.IsFocusing && _focusFloatingWindow is not null)
        {
            RestoreFromFocusFloatingWindow();
        }

        if (session.IsCompleted)
        {
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();
        }
        else if (session.IsPreparing || session.IsFocusing)
        {
            if (DataContext is MainWindowViewModel viewModel)
            {
                viewModel.CloseCompletionReminderCommand.Execute(null);
                viewModel.CloseFocusResultToastCommand.Execute(null);
            }
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel model) model.SoftwareUpdates.PropertyChanged -= UpdateState_PropertyChanged;
        FocusScene.FinishEntrance();
        if (_hotKeySource is not null)
        {
            if (KeepInTrayOnClose is not null) DesktopWindowCommands.Unregister(_hotKeySource.Handle);
            NativeMethods.UnregisterHotKey(_hotKeySource.Handle, ToastHotKeyId);
#if DEBUG
            NativeMethods.UnregisterHotKey(_hotKeySource.Handle, DebugForcedExitHotKeyId);
#endif
            _hotKeySource.RemoveHook(MainWindowHook);
            _hotKeySource = null;
        }
        _isClosing = true;
        _guestLoginHintCloseTimer.Stop();
        CloseHomeUpdatePoptip();
        var floatingWindow = _focusFloatingWindow;
        _focusFloatingWindow = null;
        _focusFloatingViewModel?.Dispose();
        _focusFloatingViewModel = null;
        floatingWindow?.Close();
        _completionReminderWindow?.Close();
        _completionReminderWindow = null;
    }

#if DEBUG
    private async Task EndForcedFocusForDebugAsync(MainWindowViewModel viewModel)
    {
        try
        {
            await viewModel.EndForcedFocusForDebugAsync();
        }
        finally
        {
            _debugForcedExitInProgress = false;
        }
    }
#endif

    private void MainViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.CurrentPage) && sender is MainWindowViewModel pageViewModel)
        {
            ShowCurrentPage(pageViewModel);
            return;
        }

        if (e.PropertyName != nameof(MainWindowViewModel.IsCompletionReminderVisible) || sender is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (viewModel.IsCompletionReminderVisible)
        {
            ShowCompletionReminderWindow(viewModel);
        }
        else
        {
            _completionReminderWindow?.Hide();
        }
    }

    private void ShowCurrentPage(MainWindowViewModel viewModel)
    {
        UIElement page = viewModel.CurrentPage switch
        {
            NavigationPage.Home => _homePageView ??= new HomePage { DataContext = viewModel.HomePage },
            NavigationPage.Settings => _settingsPageView ??= new SettingsPage { DataContext = viewModel.SettingsPage },
            NavigationPage.Blocking => _blockingPageView ??= new BlockingPage { DataContext = viewModel.BlockingPage },
            NavigationPage.Statistics => _statisticsPageView ??= CreateStatisticsPage(viewModel),
            _ => _homePageView ??= new HomePage { DataContext = viewModel.HomePage }
        };

        PageHost.Content = page;
        if (viewModel.CurrentPage == NavigationPage.Statistics)
        {
            viewModel.FocusUploads?.ObserveStatisticsOpened();
            // Let the navigation and first layout complete before building
            // the chart/calendar collections for the first time.
            Dispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new Action(viewModel.StatisticsPage.EnsureInitialized));
        }
    }

    private static StatisticsPage CreateStatisticsPage(MainWindowViewModel viewModel)
    {
        return new StatisticsPage
        {
            Margin = new Thickness(0, -16, 0, 0),
            DataContext = viewModel.StatisticsPage
        };
    }

    private void ShowCompletionReminderWindow(MainWindowViewModel viewModel)
    {
        if (_completionReminderWindow is null)
        {
            _completionReminderWindow = new CompletionReminderWindow();
            _completionReminderWindow.Closed += (_, _) => _completionReminderWindow = null;
        }
        _completionReminderWindow.DataContext = viewModel;
        var workArea = MonitorWorkAreaProvider.GetForWindow(this).WorkArea;
        _completionReminderWindow.WindowStartupLocation = WindowStartupLocation.Manual;
        _completionReminderWindow.Left = workArea.Right - _completionReminderWindow.Width - 10;
        _completionReminderWindow.Top = workArea.Bottom - _completionReminderWindow.Height - 10;

        if (!_completionReminderWindow.IsVisible) _completionReminderWindow.Show();
        else _completionReminderWindow.Activate();
    }

    private static class NativeMethods
    {
        public const int WmHotKey = 0x0312;

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    }

    private void GuestAccountHint_MouseEnter(object sender, MouseEventArgs e)
    {
        _guestLoginHintCloseTimer.Stop();
        if (DataContext is MainWindowViewModel viewModel && !viewModel.IsLoggedIn)
        {
            GuestLoginHintPopup.IsOpen = true;
        }
    }

    private static CustomPopupPlacement[] PlaceGuestLoginHintPopup(
        Size popupSize,
        Size targetSize,
        Point offset)
    {
        // Popup coordinates are WPF device-independent units relative to the
        // avatar itself. WPF owns the screen and per-monitor DPI conversion.
        return
        [
            new CustomPopupPlacement(
                new Point(targetSize.Width, (targetSize.Height - popupSize.Height) / 2),
                PopupPrimaryAxis.None)
        ];
    }

    private void GuestAccountHint_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!GuestLoginHintPopup.IsOpen)
        {
            return;
        }

        _guestLoginHintCloseTimer.Stop();
        _guestLoginHintCloseTimer.Start();
    }

    private void AccountButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CloseGuestLoginHint();
    }

    private void GuestLoginHintCloseTimer_Tick(object? sender, EventArgs e)
    {
        if (!AccountButton.IsMouseOver && !GuestLoginHintRoot.IsMouseOver)
        {
            CloseGuestLoginHint();
            return;
        }

        _guestLoginHintCloseTimer.Stop();
    }

    private void CloseGuestLoginHint()
    {
        _guestLoginHintCloseTimer.Stop();
        GuestLoginHintPopup.IsOpen = false;
    }

    private void AuthScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            if (DataContext is ViewModels.MainWindowViewModel viewModel)
            {
                viewModel.AuthModal.CloseCommand.Execute(null);
            }
        }
    }

    private void RuleScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !ReferenceEquals(e.OriginalSource, sender)) return;
        e.Handled = true;
        _ruleScrimPressed = true;
        ((UIElement)sender).CaptureMouse();
    }

    private void RuleScrim_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_ruleScrimPressed || e.ChangedButton != MouseButton.Left) return;
        e.Handled = true;
        _ruleScrimPressed = false;
        if (DataContext is MainWindowViewModel viewModel)
        {
            if (viewModel.SettingsPage.RuleModal.IsEditorOpen) viewModel.SettingsPage.RuleModal.CancelEditor();
            else viewModel.SettingsPage.RuleModal.CloseCommand.Execute(null);
        }
        ((UIElement)sender).ReleaseMouseCapture();
    }

    private void RuleScrim_LostMouseCapture(object sender, MouseEventArgs e) => _ruleScrimPressed = false;

    private void RuleActivationScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.SettingsPage.RuleActivationModal.CloseCommand.Execute(null);
        }
    }

    private void WebsiteScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.BlockingPage.WebsiteModal.CloseCommand.Execute(null);
        }
    }

    private void ProgramScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.BlockingPage.ProgramModal.CloseCommand.Execute(null);
        }
    }

    private void BlockedContentScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.HomePage.BlockedContentModal.CloseCommand.Execute(null);
        }
    }

    private void FocusTargetScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.HomePage.FocusTargetModal.CloseCommand.Execute(null);
            Keyboard.ClearFocus();
        }
    }

    private void VipScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.VipModal.CloseCommand.Execute(null);
        }
    }

    private void AccountSyncScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.AccountSyncModal.CloseCommand.Execute(null);
        }
    }

    private void ExportRecordsScrim_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.SettingsPage.ExportRecordsModal.CloseCommand.Execute(null);
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (HomeUpdatePoptip.IsVisible && !HomeUpdatePoptip.IsMouseOver && !HomeDownloadButton.IsMouseOver)
            CloseHomeUpdatePoptip();

        if (DataContext is not ViewModels.MainWindowViewModel viewModel)
        {
            return;
        }

        if (viewModel.StatisticsPage.IsCreateGoalDialogOpen)
        {
            return;
        }

        var editingTask = viewModel.HomePage.FocusSession.PendingTasks.FirstOrDefault(task => task.IsEditing);
        var clickedTextBox = FindVisualAncestor<TextBox>(e.OriginalSource as DependencyObject);
        if (editingTask is not null && !ReferenceEquals(clickedTextBox?.DataContext, editingTask))
        {
            viewModel.HomePage.FocusSession.ConfirmEditTaskCommand.Execute(editingTask);
        }

        if (viewModel.HomePage.CustomTimeModal.IsOpen && !CustomTimeModalControl.IsMouseOver)
        {
            viewModel.HomePage.CustomTimeModal.CancelCommand.Execute(null);
        }

        if (viewModel.IsAccountPanelOpen &&
            !AccountPanelControl.IsMouseOver &&
            !AccountButton.IsMouseOver)
        {
            viewModel.CloseAccountPanel();
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }
}
