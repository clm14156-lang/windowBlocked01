using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace FocusApp.Desktop.ViewModels;

public sealed class CustomTimeModalViewModel : INotifyPropertyChanged
{
    private readonly Func<int, bool> _confirm;
    private readonly Action<IReadOnlyList<int>, int> _saveSelection;
    private readonly Func<IEnumerable<HomeDurationOptionViewModel>> _savedSelection;
    private readonly List<int> _selectedMinutes = [];
    private readonly Action<int> _deleteTime;
    private readonly RelayCommand<object> _confirmCommand;
    private bool _isOpen;
    private bool _isCustomDurationExpanded;
    private string _minutesInput = string.Empty;
    private string _inputMessage = string.Empty;

    public CustomTimeModalViewModel(Func<int, bool> confirm, IEnumerable<HomeDurationOptionViewModel>? commonTimes = null,
        Action<IReadOnlyList<int>, int>? saveSelection = null, Action<int>? deleteTime = null,
        Func<IEnumerable<HomeDurationOptionViewModel>>? savedSelection = null)
    {
        _confirm = confirm;
        CommonTimes = new ObservableCollection<HomeDurationOptionViewModel>(
            (commonTimes ?? []).OrderBy(option => option.Minutes));
        CommonTimes.CollectionChanged += (_, _) => RefreshSelection();
        _saveSelection = saveSelection ?? ((_, _) => { });
        _savedSelection = savedSelection ?? (() => CommonTimes.Where(option => option.IsSelected));
        _deleteTime = deleteTime ?? (_ => { });
        CancelCommand = new RelayCommand<object>(_ => Close());
        _confirmCommand = new RelayCommand<object>(_ => Confirm(), _ => IsDurationValid || CommonTimes.Count >= 9);
        ConfirmCommand = _confirmCommand;
        ToggleEditCommand = new RelayCommand<object>(_ => IsEditing = !IsEditing);
        CompleteEditCommand = new RelayCommand<object>(_ => IsEditing = false);
        DeleteTimeCommand = new RelayCommand<HomeDurationOptionViewModel>(DeleteTime);
        SelectTimeCommand = new RelayCommand<HomeDurationOptionViewModel>(SelectTime);
        ToggleCustomDurationCommand = new RelayCommand<object>(_ =>
        {
            var wasEditing = IsEditing;
            IsEditing = false;
            IsCustomDurationExpanded = wasEditing || !IsCustomDurationExpanded;
        });
        RestoreSelection();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? InputResetRequested;

    public ICommand CancelCommand { get; }

    public ICommand ConfirmCommand { get; }

    public ICommand ToggleEditCommand { get; }
    public ICommand CompleteEditCommand { get; }
    public ICommand DeleteTimeCommand { get; }
    public ICommand SelectTimeCommand { get; }
    public ICommand ToggleCustomDurationCommand { get; }

    public bool IsCustomDurationExpanded
    {
        get => _isCustomDurationExpanded;
        private set
        {
            if (_isCustomDurationExpanded == value) return;
            _isCustomDurationExpanded = value;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<HomeDurationOptionViewModel> CommonTimes { get; }

    internal void AddCommonTime(HomeDurationOptionViewModel option)
    {
        var index = CommonTimes.TakeWhile(item => item.Minutes < option.Minutes).Count();
        CommonTimes.Insert(index, option);
    }

    public IReadOnlyList<int> SelectedMinutes => _selectedMinutes.AsReadOnly();

    public bool IsEditing
    {
        get => _isEditing;
        private set { if (_isEditing == value) return; _isEditing = value; OnPropertyChanged(); }
    }

    private bool _isEditing;

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (_isOpen == value)
            {
                return;
            }

            _isOpen = value;
            OnPropertyChanged();
        }
    }

    public int Minutes
    {
        get => int.TryParse(MinutesInput, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? minutes
            : 0;
        set => MinutesInput = value.ToString(CultureInfo.InvariantCulture);
    }

    public string MinutesInput
    {
        get => _minutesInput;
        set
        {
            value ??= string.Empty;
            if (value.Length > 0 && value.All(char.IsAsciiDigit))
            {
                var digits = value.TrimStart('0');
                if (digits.Length > 3 || (int.TryParse(digits, out var minutes) && minutes > 480)) value = "480";
            }
            if (_minutesInput == value) return;
            _minutesInput = value;
            InputMessage = string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Minutes));
            OnPropertyChanged(nameof(IsDurationValid));
            _confirmCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsDurationValid => !string.IsNullOrEmpty(MinutesInput) &&
        MinutesInput.All(char.IsAsciiDigit) && Minutes is >= 5 and <= 480;

    public string InputMessage
    {
        get => _inputMessage;
        private set { if (_inputMessage == value) return; _inputMessage = value; OnPropertyChanged(); }
    }

    public void Open()
    {
        InputMessage = string.Empty;
        IsEditing = false;
        IsCustomDurationExpanded = false;
        RestoreSelection();
        MinutesInput = string.Empty;
        IsOpen = true;
    }

    private void Close()
    {
        InputMessage = string.Empty;
        IsEditing = false;
        IsCustomDurationExpanded = false;
        RestoreSelection();
        IsOpen = false;
    }

    private void Confirm()
    {
        if (IsDurationValid && CommonTimes.Any(option => option.Minutes == Minutes))
        {
            InputMessage = "该时间已存在，请勿重复添加。";
            return;
        }
        if (CommonTimes.Count >= 9)
        {
            InputMessage = "已达到上限（9/9）";
            return;
        }
        if (!IsDurationValid) return;
        var minutes = Minutes;
        if (!_confirm(minutes)) return;
        MinutesInput = string.Empty;
        InputResetRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SelectTime(HomeDurationOptionViewModel? option)
    {
        if (option is null || IsEditing || !CommonTimes.Contains(option)) return;
        if (!_selectedMinutes.Remove(option.Minutes)) AddSelection(option.Minutes);
        _saveSelection(_selectedMinutes.ToArray(), option.Minutes);
        RefreshSelection();
    }

    private void DeleteTime(HomeDurationOptionViewModel? option)
    {
        if (option is null) return;
        _selectedMinutes.Remove(option.Minutes);
        _deleteTime(option.Minutes);
        CommonTimes.Remove(option);
        InputMessage = string.Empty;
        RefreshSelection();
    }

    private void AddSelection(int minutes)
    {
        if (_selectedMinutes.Contains(minutes)) return;
        if (_selectedMinutes.Count == 4) _selectedMinutes.RemoveAt(0);
        _selectedMinutes.Add(minutes);
    }

    private void RestoreSelection()
    {
        _selectedMinutes.Clear();
        _selectedMinutes.AddRange(_savedSelection().Where(option => CommonTimes.Contains(option))
            .Select(option => option.Minutes).Distinct().Take(4));
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        foreach (var option in CommonTimes)
            option.IsSelectedInCustomTime = _selectedMinutes.Contains(option.Minutes);
        OnPropertyChanged(nameof(SelectedMinutes));
        _confirmCommand.NotifyCanExecuteChanged();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
