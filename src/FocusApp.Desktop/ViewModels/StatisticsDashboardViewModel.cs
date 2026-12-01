using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using FocusApp.Core;

namespace FocusApp.Desktop.ViewModels;

public enum StatisticsPeriod { Week, Month, Year }
public enum AnnualChartGrouping { Month, Week }

/// <summary>One calendar period and one source of truth for every overview metric.</summary>
public sealed class StatisticsDashboardViewModel : INotifyPropertyChanged
{
    // Soft categorical colors, followed by dynamically generated colors instead of cycling.
    private static readonly string[] Palette =
    [
        "#759AD8", "#76BEA2", "#E5A16B", "#A78BCB", "#DE8FAB",
        "#73BBCB", "#C8B361", "#579C94", "#D57774", "#8391AD"
    ];
    private readonly Dictionary<string, Brush> _colors = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _localNowProvider;
    private FocusSessionRecordViewModel[] _records = [];
    private GoalOverviewItemViewModel[] _goals = [];
    private DateTime _anchor;
    private StatisticsPeriod _period;
    private AnnualChartGrouping _annualGrouping;
    private IReadOnlyList<FocusStatisticsSlice> _allSlices = [];
    private bool _isPeriodPickerOpen;
    private DateTime _displayDate;
    private FocusDistributionItemViewModel? _hoveredDistribution;
    private FocusDistributionItemViewModel? _selectedDistribution;

    public StatisticsDashboardViewModel(Func<DateTime>? localNowProvider = null)
    {
        _localNowProvider = localNowProvider ?? (() => DateTime.Now);
        _anchor = _localNowProvider().Date;
        SelectWeekCommand = new RelayCommand<object>(_ => Period = StatisticsPeriod.Week);
        SelectMonthCommand = new RelayCommand<object>(_ => Period = StatisticsPeriod.Month);
        SelectYearCommand = new RelayCommand<object>(_ => Period = StatisticsPeriod.Year);
        PreviousPeriodCommand = new RelayCommand<object>(_ => MovePeriod(-1), _ => PeriodStart.Year > 1);
        NextPeriodCommand = new RelayCommand<object>(_ => MovePeriod(1), _ => PeriodEndExclusive.Year < 9999);
        TogglePeriodPickerCommand = new RelayCommand<object>(_ => IsPeriodPickerOpen = !IsPeriodPickerOpen);
        SelectAvailablePeriodCommand = new RelayCommand<OverviewPeriodOption>(SelectAvailablePeriod);
        ToggleDistributionCommand = new RelayCommand<FocusDistributionItemViewModel>(ToggleDistribution);
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ICommand SelectWeekCommand { get; }
    public ICommand SelectMonthCommand { get; }
    public ICommand SelectYearCommand { get; }
    public ICommand PreviousPeriodCommand { get; }
    public ICommand NextPeriodCommand { get; }
    public ICommand TogglePeriodPickerCommand { get; }
    public ICommand SelectAvailablePeriodCommand { get; }
    public IReadOnlyList<OverviewPeriodOption> AvailablePeriods { get; private set; } = [];
    public bool HasAvailablePeriods => AvailablePeriods.Count > 0;
    public bool IsPeriodPickerOpen
    {
        get => _isPeriodPickerOpen;
        set { if (_isPeriodPickerOpen == value) return; _isPeriodPickerOpen = value; OnPropertyChanged(); }
    }
    public ICommand ToggleDistributionCommand { get; }
    public StatisticsPeriod Period
    {
        get => _period;
        set
        {
            if (_period == value || !Enum.IsDefined(value)) return;
            _period = value;
            IsPeriodPickerOpen = false;
            Refresh();
        }
    }
    public bool IsWeek { get => Period == StatisticsPeriod.Week; set { if (value) Period = StatisticsPeriod.Week; } }
    public bool IsMonth { get => Period == StatisticsPeriod.Month; set { if (value) Period = StatisticsPeriod.Month; } }
    public bool IsYear { get => Period == StatisticsPeriod.Year; set { if (value) Period = StatisticsPeriod.Year; } }
    public AnnualChartGrouping AnnualGrouping
    {
        get => _annualGrouping;
        set
        {
            if (_annualGrouping == value || !Enum.IsDefined(value)) return;
            _annualGrouping = value;
            RefreshChart();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAnnualMonthly));
            OnPropertyChanged(nameof(IsAnnualWeekly));
            OnPropertyChanged(nameof(IsAnnualWeeklyChart));
            OnPropertyChanged(nameof(ChartTitle));
            OnPropertyChanged(nameof(AxisTicks));
            OnPropertyChanged(nameof(AxisMaximumMinutes));
            OnPropertyChanged(nameof(Bars));
        }
    }
    public bool IsAnnualMonthly { get => AnnualGrouping == AnnualChartGrouping.Month; set { if (value) AnnualGrouping = AnnualChartGrouping.Month; } }
    public bool IsAnnualWeekly { get => AnnualGrouping == AnnualChartGrouping.Week; set { if (value) AnnualGrouping = AnnualChartGrouping.Week; } }
    public bool IsAnnualWeeklyChart => IsYear && IsAnnualWeekly;
    public DateTime PeriodStart { get; private set; }
    public DateTime PeriodEndExclusive { get; private set; }
    public string DateRangeDisplay => IsYear ? $"{PeriodStart:yyyy年}"
        : IsMonth ? $"{PeriodStart:yyyy年M月}"
        : PeriodStart.Year == PeriodEndExclusive.AddDays(-1).Year
            ? $"{PeriodStart:yyyy年M月d日} - {PeriodEndExclusive.AddDays(-1):M月d日}"
            : $"{PeriodStart:yyyy年M月d日} - {PeriodEndExclusive.AddDays(-1):yyyy年M月d日}";
    public string ChartTitle => IsYear ? IsAnnualWeekly ? "每周专注时长" : "每月专注时长" : "每日专注时长";
    public TimeSpan TotalDuration { get; private set; }
    public bool IsLoggedIn { get; private set; } = true;
    public bool IsGuest => !IsLoggedIn;
    internal void SetUserAccess(bool isLoggedIn)
    {
        if (IsLoggedIn == isLoggedIn) return;
        IsLoggedIn = isLoggedIn;
        Refresh();
    }
    public string CompletedTaskCountDisplay => IsGuest ? "--" : CompletedTaskCount.ToString(CultureInfo.InvariantCulture);
    public string FocusDayCountDisplay => IsGuest ? "--" : FocusDayCount.ToString(CultureInfo.InvariantCulture);
    public int CompletedTaskCount { get; private set; }
    public int FocusDayCount { get; private set; }
    public long TotalMinutes => (long)TotalDuration.TotalMinutes;
    public bool HasHours => TotalMinutes >= 60;
    public bool HasDonutRemainder => TotalMinutes >= 60 && TotalMinutes % 60 > 0;
    public string TotalHoursValue => TotalMinutes >= 60 ? (TotalMinutes / 60).ToString(CultureInfo.InvariantCulture) : string.Empty;
    public string TotalHoursUnit => TotalMinutes >= 60 ? "小时" : string.Empty;
    public string TotalMinutesValue => IsGuest ? "--" : TotalDuration > TimeSpan.Zero && TotalMinutes == 0 ? "<1" : (TotalMinutes % 60).ToString(CultureInfo.InvariantCulture);
    public string TotalDurationDisplay => OverviewDuration.Format(TotalDuration);
    public string DonutValue => TotalMinutes >= 60 ? (TotalMinutes / 60).ToString(CultureInfo.InvariantCulture) : TotalMinutesValue;
    public string DonutUnit => TotalMinutes >= 60 ? "小时" : "分钟";
    public string DonutRemainder => TotalMinutes >= 60 && TotalMinutes % 60 > 0 ? $"{TotalMinutes % 60}分钟" : string.Empty;
    public IReadOnlyList<OverviewFocusBar> Bars { get; private set; } = [];
    public IReadOnlyList<OverviewAxisTick> AxisTicks { get; private set; } = [];
    public double AxisMaximumMinutes { get; private set; }
    public IReadOnlyList<FocusDistributionItemViewModel> Distribution { get; private set; } = [];
    public bool HasDistribution => Distribution.Count > 0;
    public FocusDistributionItemViewModel? ActiveDistribution => _hoveredDistribution ?? _selectedDistribution;
    public FocusDistributionItemViewModel? SelectedDistribution => _selectedDistribution;

    internal void ApplyData(IEnumerable<FocusSessionRecordViewModel> records, IEnumerable<GoalOverviewItemViewModel> goals)
    {
        _records = records.ToArray();
        _goals = goals.ToArray();
        foreach (var key in _goals.Select(goal => goal.GoalId).Concat(_records.Select(record => NormalizeGoalId(record.GoalId)))
                     .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (_colors.ContainsKey(key)) continue;
            var brush = new SolidColorBrush(NextDistributionColor());
            brush.Freeze();
            _colors.Add(key, brush);
        }
        Refresh(resetInteraction: false);
    }

    public void HoverDistribution(FocusDistributionItemViewModel? item)
    {
        if (item is not null && !Distribution.Contains(item)) return;
        if (ReferenceEquals(_hoveredDistribution, item)) return;
        _hoveredDistribution = item;
        RefreshActiveDistribution();
    }

    public void ToggleDistribution(FocusDistributionItemViewModel? item)
    {
        if (item is null || !Distribution.Contains(item)) return;
        _selectedDistribution = ReferenceEquals(_selectedDistribution, item) ? null : item;
        // A click on the selected row/sector must visibly cancel even while hovered.
        _hoveredDistribution = null;
        RefreshActiveDistribution();
    }

    public void ClearDistributionSelection()
    {
        _hoveredDistribution = null;
        _selectedDistribution = null;
        RefreshActiveDistribution();
    }

    private void RefreshActiveDistribution()
    {
        foreach (var item in Distribution)
        {
            item.IsActive = ReferenceEquals(item, ActiveDistribution);
            item.IsSelected = ReferenceEquals(item, _selectedDistribution);
        }
        OnPropertyChanged(nameof(ActiveDistribution));
        OnPropertyChanged(nameof(SelectedDistribution));
    }

    private void MovePeriod(int offset)
    {
        _anchor = Period switch
        {
            StatisticsPeriod.Week => PeriodStart.AddDays(offset * 7 + 3),
            StatisticsPeriod.Month => PeriodStart.AddMonths(offset),
            _ => PeriodStart.AddYears(offset)
        };
        IsPeriodPickerOpen = false;
        Refresh();
    }

    private void SelectAvailablePeriod(OverviewPeriodOption? option)
    {
        if (option is null || option.Period != Period || !AvailablePeriods.Contains(option)) return;
        // Keep a cross-year week's Thursday as its anchor when switching dimensions.
        _anchor = IsWeek ? option.Start.AddDays(3) : option.Start;
        IsPeriodPickerOpen = false;
        Refresh();
    }

    private static DateTime StartOfPeriod(DateTime date, StatisticsPeriod period) => period switch
    {
        StatisticsPeriod.Week => StartOfWeek(date),
        StatisticsPeriod.Month => new DateTime(date.Year, date.Month, 1),
        _ => new DateTime(date.Year, 1, 1)
    };

    private static DateTime StartOfWeek(DateTime date) => date.Date.AddDays(-((int)date.DayOfWeek + 6) % 7);

    internal void RefreshCurrentDate()
    {
        if (_displayDate != _localNowProvider().Date) Refresh(resetInteraction: false);
    }

    private void Refresh(bool resetInteraction = true)
    {
        _displayDate = _localNowProvider().Date;
        var selectedId = resetInteraction ? null : _selectedDistribution?.TargetId;
        PeriodStart = StartOfPeriod(_anchor, Period);
        PeriodEndExclusive = Period switch
        {
            StatisticsPeriod.Week => PeriodStart.AddDays(7),
            StatisticsPeriod.Month => PeriodStart.AddMonths(1),
            _ => PeriodStart.AddYears(1)
        };

        // Recorded actual focus excludes preparation; the shared calculator splits
        // crossing-midnight/month/year sessions before clipping to this period.
        var coreRecords = _records.Where(_ => IsLoggedIn).Select(record => new FocusSessionRecord(
            record.EndTime - record.StartTime, record.FocusDuration, record.StartTime, record.EndTime,
            FocusCompletionKind.Natural, false) { TargetId = NormalizeGoalId(record.GoalId), TargetName = record.GoalName }).ToArray();
        var allSlices = _allSlices = FocusStatisticsCalculator.GetSlices(coreRecords);
        AvailablePeriods = allSlices.Select(slice => StartOfPeriod(slice.StartsAt, Period)).Distinct()
            .OrderByDescending(date => date)
            .Select(date => new OverviewPeriodOption(date, Period, Period switch
            {
                StatisticsPeriod.Week => $"{ISOWeek.GetYear(date)} 第{ISOWeek.GetWeekOfYear(date)}周",
                StatisticsPeriod.Month => $"{date:yyyy年M月}",
                _ => $"{date:yyyy年}"
            }, date == PeriodStart)).ToArray();
        var slices = allSlices
            .Where(slice => slice.StartsAt >= PeriodStart && slice.StartsAt < PeriodEndExclusive).ToArray();
        TotalDuration = TimeSpan.FromTicks(slices.Sum(slice => slice.Duration.Ticks));
        FocusDayCount = slices.Select(slice => slice.StartsAt.Date).Distinct().Count();
        CompletedTaskCount = CountCompletedTasks();

        RefreshChart();

        _hoveredDistribution = null;
        _selectedDistribution = null;
        Distribution = slices.GroupBy(slice => slice.Record.TargetId!)
            .OrderByDescending(group => group.Sum(slice => slice.Duration.Ticks)).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var goal = _goals.FirstOrDefault(item => item.GoalId == group.Key);
                var name = group.Key == "goal-unassigned" ? "自由专注" : goal?.Name ?? group.First().Record.TargetName;
                var duration = TimeSpan.FromTicks(group.Sum(slice => slice.Duration.Ticks));
                return new FocusDistributionItemViewModel(group.Key, string.IsNullOrWhiteSpace(name) ? "未命名目标" : name,
                    duration, duration.Ticks / (double)TotalDuration.Ticks, _colors[group.Key]);
            }).ToArray();
        _selectedDistribution = Distribution.FirstOrDefault(item => item.TargetId == selectedId);
        if (_selectedDistribution is { } selected)
        {
            selected.IsActive = true;
            selected.IsSelected = true;
        }
        // Publish complete immutable projections, so cards and both charts cannot
        // show different intermediate periods during an input or snapshot update.
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    private void RefreshChart()
    {
        // Only the annual weekly chart uses complete ISO weeks. Existing summary cards,
        // distribution and monthly columns retain their calendar-year boundaries.
        var weekly = IsAnnualWeeklyChart;
        var count = weekly ? ISOWeek.GetWeeksInYear(PeriodStart.Year) : IsYear ? 12 : (PeriodEndExclusive - PeriodStart).Days;
        var start = weekly ? ISOWeek.ToDateTime(PeriodStart.Year, 1, DayOfWeek.Monday) : PeriodStart;
        var end = weekly ? start.AddDays(count * 7) : PeriodEndExclusive;
        var buckets = _allSlices.Where(slice => slice.StartsAt >= start && slice.StartsAt < end)
            .GroupBy(slice => weekly ? StartOfWeek(slice.StartsAt)
                : IsYear ? new DateTime(slice.StartsAt.Year, slice.StartsAt.Month, 1) : slice.StartsAt.Date)
            .ToDictionary(group => group.Key, group => TimeSpan.FromTicks(group.Sum(slice => slice.Duration.Ticks)));
        Bars = Enumerable.Range(0, count).Select(index =>
        {
            var date = weekly ? start.AddDays(index * 7) : IsYear ? start.AddMonths(index) : start.AddDays(index);
            return new OverviewFocusBar(date, buckets.GetValueOrDefault(date), Period)
            { IsWeekBucket = weekly, IsToday = !IsYear && date == _displayDate };
        }).ToArray();
        var maximum = Math.Max(1, Bars.Max(bar => bar.Duration.TotalMinutes));
        var target = maximum / 4;
        double[] intervals = [1, 2, 5, 10, 15, 30, 60, 120, 180, 240, 360, 720, 1440, 2880, 7200, 14400, 28800, 72000];
        var interval = buckets.Count == 0 ? 15 : intervals.FirstOrDefault(value => value >= target);
        if (interval == 0) interval = Math.Ceiling(target / 1440) * 1440;
        AxisMaximumMinutes = Math.Max(interval * 4, Math.Ceiling(maximum / interval) * interval);
        AxisTicks = Enumerable.Range(0, (int)Math.Round(AxisMaximumMinutes / interval) + 1)
            .Select(index => new OverviewAxisTick(index * interval, AxisMaximumMinutes >= 120)).ToArray();
    }

    private int CountCompletedTasks()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var legacyCount = 0;
        foreach (var record in _records.Where(record => record.FocusDuration >= TimeSpan.FromMinutes(5)))
        {
            if (record.CompletedTaskSnapshots.Count > 0)
            {
                foreach (var task in record.CompletedTaskSnapshots)
                    Add(task.TaskId, task.CompletedAtUtc?.LocalDateTime ?? record.EndTime);
            }
            else
            {
                var count = Math.Max(record.CompletedTaskIds.Count, record.CompletedTaskNames.Count);
                for (var index = 0; index < count; index++)
                    Add(record.CompletedTaskIds.ElementAtOrDefault(index), record.CompletedTaskTimes.ElementAtOrDefault(index) ?? record.EndTime);
            }
        }
        return ids.Count + legacyCount;

        void Add(string? id, DateTime date)
        {
            if (date < PeriodStart || date >= PeriodEndExclusive) return;
            if (string.IsNullOrWhiteSpace(id)) legacyCount++;
            else ids.Add(id);
        }
    }

    private static string NormalizeGoalId(string? id) => string.IsNullOrWhiteSpace(id) ? "goal-unassigned" : id;
    private Color NextDistributionColor()
    {
        if (_colors.Count < Palette.Length)
            return (Color)ColorConverter.ConvertFromString(Palette[_colors.Count]);

        var used = _colors.Values.Cast<SolidColorBrush>().Select(brush => brush.Color).ToArray();
        var best = default(Color);
        var bestDistance = 0d;
        const int candidateCount = 96;
        var offset = (_colors.Count - Palette.Length) * candidateCount;
        // Spread hue with the golden angle and vary lightness/saturation in a soft range.
        // Choose the candidate furthest from its nearest used color; compare the rounded
        // RGB values so generated colors cannot collide after conversion to a brush.
        for (var attempt = 0; attempt < candidateCount || bestDistance == 0; attempt++)
        {
            var index = offset + attempt;
            var candidate = DistributionHslColor((210 + index * 137.507764) % 360,
                .48 + index % 3 * .07, .56 + index / 3 % 3 * .07);
            var distance = used.Min(color => DistributionColorDistance(candidate, color));
            if (distance <= bestDistance) continue;
            best = candidate;
            bestDistance = distance;
        }
        return best;
    }

    private static double DistributionColorDistance(Color first, Color second)
    {
        // Weight channel differences to approximate their perceived contribution.
        var redMean = (first.R + second.R) / 2d;
        var red = first.R - second.R;
        var green = first.G - second.G;
        var blue = first.B - second.B;
        return (2 + redMean / 256) * red * red + 4 * green * green + (2 + (255 - redMean) / 256) * blue * blue;
    }

    private static Color DistributionHslColor(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var secondary = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var offset = lightness - chroma / 2;
        var (red, green, blue) = hue switch
        {
            < 60 => (chroma, secondary, 0d),
            < 120 => (secondary, chroma, 0d),
            < 180 => (0d, chroma, secondary),
            < 240 => (0d, secondary, chroma),
            < 300 => (secondary, 0d, chroma),
            _ => (chroma, 0d, secondary)
        };
        return Color.FromRgb((byte)Math.Round((red + offset) * 255),
            (byte)Math.Round((green + offset) * 255), (byte)Math.Round((blue + offset) * 255));
    }
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record OverviewPeriodOption(DateTime Start, StatisticsPeriod Period, string Label, bool IsSelected);

public sealed record OverviewFocusBar(DateTime Date, TimeSpan Duration, StatisticsPeriod Period)
{
    public bool IsToday { get; init; }
    public bool IsWeekBucket { get; init; }
    public bool IsMonthBucket => Period == StatisticsPeriod.Year && !IsWeekBucket;
    public string AxisLabel => IsWeekBucket ? $"第{ISOWeek.GetWeekOfYear(Date)}周" : IsMonthBucket ? $"{Date.Month}月" : Period == StatisticsPeriod.Month ? Date.Day.ToString(CultureInfo.InvariantCulture) : Date.ToString("M/d", CultureInfo.InvariantCulture);
    public string Weekday => IsToday ? "今天" : Period == StatisticsPeriod.Week
        ? new[] { "周日", "周一", "周二", "周三", "周四", "周五", "周六" }[(int)Date.DayOfWeek] : string.Empty;
    public string TooltipDate => IsWeekBucket ? $"{ISOWeek.GetYear(Date)}年 第{ISOWeek.GetWeekOfYear(Date)}周"
        : Date.ToString(IsMonthBucket ? "yyyy年M月" : "yyyy年M月d日", CultureInfo.InvariantCulture);
    public string TooltipDateRange => !IsWeekBucket ? string.Empty : Date.Year == Date.AddDays(6).Year
        ? $"{Date:MM.dd} - {Date.AddDays(6):MM.dd}" : $"{Date:yyyy.MM.dd} - {Date.AddDays(6):yyyy.MM.dd}";
    public string DurationDisplay => OverviewDuration.Format(Duration);
}

public sealed record OverviewAxisTick(double Minutes, bool UseHours)
{
    public string Label => UseHours ? $"{Minutes / 60:0.#}h" : $"{Minutes:0}m";
}

public sealed class FocusDistributionItemViewModel(string id, string name, TimeSpan duration, double ratio, Brush color) : INotifyPropertyChanged
{
    private bool _isActive;
    private bool _isSelected;
    public string TargetId { get; } = id;
    public string TargetName { get; } = name;
    public TimeSpan Duration { get; } = duration;
    public double Ratio { get; } = ratio;
    public Brush Color { get; } = color;
    public string DurationDisplay => OverviewDuration.Format(Duration);
    public string ExactDurationDisplay => OverviewDuration.Format(Duration, includeSeconds: true);
    public string PercentageDisplay => Ratio > 0 && Ratio < .01 ? "<1%" : $"{Ratio * 100:0}%";
    public bool IsActive { get => _isActive; internal set { if (_isActive == value) return; _isActive = value; PropertyChanged?.Invoke(this, new(nameof(IsActive))); } }
    public bool IsSelected { get => _isSelected; internal set { if (_isSelected == value) return; _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal static class OverviewDuration
{
    internal static string Format(TimeSpan duration, bool includeSeconds = false)
    {
        var totalSeconds = Math.Max(0, (long)duration.TotalSeconds);
        var minutes = totalSeconds / 60;
        if (duration <= TimeSpan.Zero) return "0分钟";
        if (totalSeconds == 0) return includeSeconds ? "不足1秒" : "不足1分钟";
        if (minutes == 0) return includeSeconds ? $"{totalSeconds}秒" : "不足1分钟";
        var text = minutes >= 60 ? $"{minutes / 60}小时" : string.Empty;
        if (minutes % 60 > 0) text += $"{minutes % 60}分钟";
        if (includeSeconds && totalSeconds % 60 > 0) text += $"{totalSeconds % 60}秒";
        return text;
    }
}
