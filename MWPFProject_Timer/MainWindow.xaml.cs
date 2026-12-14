using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MTimer.Sync.Contracts;
using MWPFProject_Timer.Sync;

namespace MWPFProject_Timer;

public sealed class TaskOrderArrowVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not int index || values[1] is not int count || index < 0 || index >= count)
        {
            return Visibility.Collapsed;
        }

        bool canMove = Equals(parameter, "Up") ? index > 0 : index < count - 1;
        return canMove ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private const int INTERVAL_TIME = 1;
    private const double COMPACT_WIDTH = 256;
    private const double COMPACT_HEIGHT = 118;
    private const double EXPANDED_WIDTH = 950;
    private const double EXPANDED_HEIGHT = 650;
    private const string COUNT_FILE = "minute_count.txt";
    private const string PLAN_FILE = "daily_plans.json";
    private const string LONG_TASK_FILE = "long_tasks.json";
    internal const string FREE_STUDY_TASK_NAME = "自由学习";
    private const string UNNAMED_TASK_PREFIX = "未命名任务";
    private const int MONITOR_DEFAULTTONEAREST = 2;
    private const int MAX_CONSECUTIVE_SYNC_FAILURES = 5;

    private static readonly CultureInfo ZhCn = new("zh-CN");
    private static readonly TimeSpan DailyRefreshTime = TimeSpan.FromHours(4);
    private static readonly TimeSpan SyncHeartbeatInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SyncRetryCooldown = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> NoDeletionAuthoritativeEntityTypes = new(StringComparer.Ordinal);
    private static readonly HashSet<string> DailyEntryDeletionAuthoritativeEntityTypes = new(StringComparer.Ordinal)
    {
        "daily-entry"
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Brush CompactRootBackground = CreateBrush("#40FFFFFF");
    private static readonly Brush ExpandedRootBackground = CreateBrush("#20262C");
    private static readonly Brush RunningBrush = CreateBrush("#2FB344");
    private static readonly Brush StoppedBrush = CreateBrush("#D84C4C");
    private static readonly Brush IdleBrush = Brushes.White;
    private static readonly Brush RemainingBrush = CreateBrush("#D84C4C");
    private static readonly Brush CompletedBrush = CreateBrush("#2FB344");

    private static readonly Brush CalendarNormalBackground = CreateBrush("#2B343C");
    private static readonly Brush CalendarMutedBackground = CreateBrush("#222A31");
    private static readonly Brush CalendarTodayBackground = CreateBrush("#303A43");
    private static readonly Brush CalendarSelectedBackground = CreateBrush("#FF7A1A");
    private static readonly Brush CalendarNormalBorder = CreateBrush("#34404A");
    private static readonly Brush CalendarMutedBorder = CreateBrush("#2B333B");
    private static readonly Brush CalendarAccentBorder = CreateBrush("#FF7A1A");
    private static readonly Brush CalendarSelectedBorder = CreateBrush("#FFB066");
    private static readonly Brush CalendarNormalText = CreateBrush("#E9EEF2");
    private static readonly Brush CalendarMutedText = CreateBrush("#697580");
    private static readonly Brush CalendarSelectedText = CreateBrush("#1A1E22");
    private static readonly Brush CalendarEntryText = CreateBrush("#FF7A1A");
    private static readonly Brush CalendarEntryDot = CreateBrush("#FF9D45");
    private static readonly Brush CalendarSelectedDot = CreateBrush("#1A1E22");

    private readonly Dictionary<string, DailyEntry> _dailyEntries = new(StringComparer.Ordinal);
    private readonly ObservableCollection<PlanTask> _selectedTasks = new();
    private readonly ObservableCollection<LongTermTask> _longTermTasks = new();
    private readonly ObservableCollection<StatisticsBar> _statisticsBars = new();
    private readonly ObservableCollection<ProblemRecordStatistic> _problemRecordStatistics = new();
    private readonly TimerDataPaths _dataPaths;
    private readonly TimerSyncConfigurationStore _syncConfigurationStore;
    private readonly TimerSyncFailureLog _syncFailureLog;
    private readonly CancellationTokenSource _syncCancellation = new();
    private readonly SemaphoreSlim _syncCycleGate = new(1, 1);
    private readonly TimerSyncCoordinator? _syncCoordinator;
    private readonly DispatcherTimer? _syncTimer;

    private TimerSyncOptions _syncOptions;
    private TimerDeviceIdentity? _deviceIdentity;
    private DispatcherTimer? _minuteTimer;
    private int _minuteCount;
    private double _speedFactor = 1.0;
    private DateTime _currentBusinessDate;
    private DateTime _displayMonth;
    private DateTime _selectedDate;
    private int _currentTaskIndex;
    private bool _isLoadingEntry = true;
    private bool _isLoadingLongTermTasks;
    private bool _hasLongTermTaskSnapshot;
    private long _longTaskLocalRevision;
    private bool _isUpdatingTotalPlan;
    private bool _isApplyingRemoteSync;
    private bool _isWindowLoaded;
    private bool _isSyncCooldown;
    private bool _canInferDailyEntryDeletions;
    private int _consecutiveSyncFailures;
    private string? _syncConfigurationError;
    private LeftPaneMode _leftPaneMode = LeftPaneMode.Calendar;

    private sealed record FreeTaskTransfer(PlanTask FreeTask, PlanTask TargetTask);

    private delegate Task<TimerSynchronizationResult> FetchSyncResult(
        IReadOnlyList<TimerSyncSnapshot> snapshots,
        IReadOnlySet<string> deletionAuthoritativeEntityTypes,
        bool waitForActiveSync,
        CancellationToken cancellationToken);

    private enum LeftPaneMode
    {
        Calendar,
        LongTermTasks,
        Statistics
    }

    public MainWindow()
        : this(
            new TimerDataPaths(Directory.GetCurrentDirectory()),
            DateTime.Now,
            startTimer: true)
    {
    }

    internal MainWindow(TimerDataPaths dataPaths, DateTime businessDate, bool startTimer)
    {
        _dataPaths = dataPaths;
        _syncConfigurationStore = new TimerSyncConfigurationStore(_dataPaths.SyncConfigFilePath);
        _syncFailureLog = new TimerSyncFailureLog(_dataPaths.SyncFailureLogPath);
        _syncOptions = TimerSyncOptions.CreateForVerification("PC");
        _currentBusinessDate = GetBusinessDate(businessDate);
        _displayMonth = new DateTime(_currentBusinessDate.Year, _currentBusinessDate.Month, 1);
        _selectedDate = _currentBusinessDate;

        InitializeComponent();
        PositionAtPrimaryBottomRight(SystemParameters.WorkArea);
        PlanTaskItems.ItemsSource = _selectedTasks;
        LongTaskItems.ItemsSource = _longTermTasks;
        LongTaskFocusItems.ItemsSource = _longTermTasks;
        StatisticsBarItems.ItemsSource = _statisticsBars;
        StatisticsProblemItems.ItemsSource = _problemRecordStatistics;
        if (startTimer)
        {
            InitializeTimer();
            try
            {
                TimerSyncConfigurationLoadResult configurationResult = _syncConfigurationStore.Load();
                _syncOptions = configurationResult.Options;
                _syncConfigurationError = configurationResult.ErrorMessage;
                _syncCoordinator = new TimerSyncCoordinator(_dataPaths.SyncStateFilePath, _syncOptions);
                _deviceIdentity = _syncCoordinator.DeviceIdentity;
                _syncTimer = new DispatcherTimer { Interval = SyncHeartbeatInterval };
                _syncTimer.Tick += SyncTimer_Tick;
                Loaded += MainWindow_OnLoaded;
                Closed += MainWindow_OnClosed;
                if (_syncConfigurationError is not null)
                {
                    SetSyncStatus($"同步：配置有误 · {_deviceIdentity.DeviceName}", _syncConfigurationError);
                    _syncFailureLog.Append([new TimerSyncFailure("load-config", null, "同步配置无效")]);
                }
            }
            catch (Exception exception)
            {
                ShowAndLogSyncError("同步：状态不可用", "initialize", null, exception);
            }
        }
        else
        {
            ManualSyncBtn.IsEnabled = false;
        }

        LoadDailyEntries();
        LoadLongTermTasks();
        ApplyLegacyCountToCurrentDate(LoadSavedCount());
        UpdateMinuteCountFromCurrentBusinessDate();
        UpdateCounterDisplay();
        SetIndicator(IdleBrush);
        LoadSelectedEntry();
        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();
    }

    private void InitializeTimer()
    {
        _minuteTimer = new DispatcherTimer();
        UpdateTimerInterval();
        _minuteTimer.Tick += MinuteTimer_Tick;
    }

    private void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        _isWindowLoaded = true;
        if (_syncCoordinator is not null)
        {
            _syncTimer?.Start();
        }

        _ = RunSyncAsync(force: true, waitForActiveSync: true);
    }

    private void MainWindow_OnClosed(object? sender, EventArgs e)
    {
        _isWindowLoaded = false;
        _syncTimer?.Stop();
        _syncCancellation.Cancel();
        _syncCancellation.Dispose();
    }

    private async void SyncTimer_Tick(object? sender, EventArgs e)
    {
        if (_isSyncCooldown)
        {
            _isSyncCooldown = false;
            _consecutiveSyncFailures = 0;
            if (_syncTimer != null)
            {
                _syncTimer.Interval = SyncHeartbeatInterval;
            }
        }

        await RunSyncAsync();
    }

    private async void ManualSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunSyncAsync(force: true, waitForActiveSync: true);
    }

    private async void SyncSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        var settingsWindow = new SyncSettingsWindow(_syncOptions)
        {
            Owner = this
        };
        if (settingsWindow.ShowDialog() != true || settingsWindow.SavedOptions is null)
        {
            return;
        }

        SyncSettingsBtn.IsEnabled = false;
        try
        {
            TimerSyncOptions options = settingsWindow.SavedOptions;
            _syncConfigurationStore.Save(options);
            if (_syncCoordinator is not null)
            {
                await _syncCoordinator.ReconfigureAsync(options, _syncCancellation.Token);
                _deviceIdentity = _syncCoordinator.DeviceIdentity;
            }

            _syncOptions = options;
            _syncConfigurationError = null;
            RecordSyncAttempt(succeeded: true);
            if (_isWindowLoaded)
            {
                _syncTimer?.Start();
            }

            RenderCalendar();

            if (_syncCoordinator is not null)
            {
                await RunSyncAsync(force: true, waitForActiveSync: true);
            }
        }
        catch (Exception exception)
        {
            ShowAndLogSyncError("同步：配置保存失败", "save-config", null, exception);
        }
        finally
        {
            SyncSettingsBtn.IsEnabled = true;
        }
    }

    private void ScheduleSynchronizationAfterLocalChange()
    {
        if (_syncCoordinator == null || !_isWindowLoaded || _isApplyingRemoteSync)
        {
            return;
        }

        _ = RunSyncAsync(force: true, waitForActiveSync: true);
    }

    private Task<bool> RunSyncAsync(bool force = false, bool waitForActiveSync = false)
    {
        if (_syncCoordinator is not { } coordinator)
        {
            return Task.FromResult(false);
        }

        return RunSyncWithGateAsync(
            coordinator.SynchronizeAsync, coordinator.CompletePull, force, waitForActiveSync, _syncCancellation.Token);
    }

    private async Task<bool> RunSyncWithGateAsync(
        FetchSyncResult fetch,
        Action<TimerSynchronizationResult> completePull,
        bool force,
        bool waitForActiveSync,
        CancellationToken cancellationToken)
    {
        if (!force && _isSyncCooldown)
        {
            return false;
        }

        try
        {
            if (!await _syncCycleGate.WaitAsync(waitForActiveSync ? -1 : 0, cancellationToken))
            {
                return false;
            }

            try
            {
                return await RunSyncCycleAsync(fetch, completePull, waitForActiveSync, cancellationToken);
            }
            finally
            {
                _syncCycleGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> RunSyncCycleAsync(
        FetchSyncResult fetch,
        Action<TimerSynchronizationResult> completePull,
        bool waitForActiveSync,
        CancellationToken cancellationToken)
    {
        long requestRevision = _longTaskLocalRevision;
        TimerSynchronizationResult result = await fetch(
            CaptureSyncSnapshots(),
            _canInferDailyEntryDeletions
                ? DailyEntryDeletionAuthoritativeEntityTypes
                : NoDeletionAuthoritativeEntityTypes,
            waitForActiveSync,
            cancellationToken);

        if (result.WasBusy || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (!result.Succeeded)
        {
            ReportSyncFailure(result);
            return false;
        }

        IReadOnlyList<ServerSyncEntity> changes = result.PullResponse?.Changes ?? [];
        if (requestRevision != _longTaskLocalRevision &&
            changes.Any(change => change.EntityType == "long-term-tasks" && change.EntityId == "default"))
        {
            // 保留新保存的顺序，由排队中的同步上传最新列表后重新拉取。
            return false;
        }

        string stage = "apply-remote";
        try
        {
            bool dataChanged = ApplyRemoteSyncChanges(changes);
            stage = "save-pull-state";
            completePull(result);
            stage = "refresh-local";
            RecordSyncAttempt(succeeded: true);
            ShowSyncConfigurationError();

            if (dataChanged)
            {
                UpdateMinuteCountFromCurrentBusinessDate();
                SaveCurrentCount();
                LoadSelectedEntry();
                RenderStatistics();
                RefreshCurrentTaskDisplay();
            }

            RenderCalendar();
            return true;
        }
        catch (Exception exception)
        {
            RecordSyncAttempt(succeeded: false);
            Uri.TryCreate(result.Endpoint, UriKind.Absolute, out Uri? endpoint);
            ShowAndLogSyncError("同步：应用失败", stage, endpoint, exception);
            return false;
        }
    }

    private IReadOnlyList<TimerSyncSnapshot> CaptureSyncSnapshots()
    {
        DateTime dailyUpdatedAtUtc = File.Exists(_dataPaths.PlanFilePath)
            ? File.GetLastWriteTimeUtc(_dataPaths.PlanFilePath)
            : DateTime.UtcNow;
        DateTime longTasksUpdatedAtUtc = File.Exists(_dataPaths.LongTaskFilePath)
            ? File.GetLastWriteTimeUtc(_dataPaths.LongTaskFilePath)
            : DateTime.UtcNow;

        List<TimerSyncSnapshot> snapshots = _dailyEntries
            .Where(pair => !IsEntryEmpty(pair.Value))
            .Select(pair => new TimerSyncSnapshot(
                "daily-entry",
                pair.Key,
                JsonSerializer.Serialize(pair.Value, JsonOptions),
                dailyUpdatedAtUtc))
            .ToList();
        if (_hasLongTermTaskSnapshot)
        {
            snapshots.Add(new TimerSyncSnapshot(
                "long-term-tasks",
                "default",
                JsonSerializer.Serialize(
                    _longTermTasks.Where(task => !task.IsEmpty).ToList(),
                    JsonOptions),
                longTasksUpdatedAtUtc));
        }
        return snapshots;
    }

    private bool ApplyRemoteSyncChanges(IReadOnlyList<ServerSyncEntity> changes)
    {
        if (changes.Count == 0)
        {
            return false;
        }

        _isApplyingRemoteSync = true;
        bool dailyEntriesChanged = false;
        bool longTasksChanged = false;
        try
        {
            foreach (ServerSyncEntity change in changes.OrderBy(item => item.ServerSequence))
            {
                if (change.EntityType == "daily-entry")
                {
                    if (change.IsDeleted)
                    {
                        dailyEntriesChanged |= _dailyEntries.Remove(change.EntityId);
                        continue;
                    }

                    DailyEntry entry = JsonSerializer.Deserialize<DailyEntry>(
                                           change.PayloadJson ?? string.Empty,
                                           JsonOptions) ??
                                       throw new InvalidDataException("服务器每日记录为空。");
                    _dailyEntries[change.EntityId] = NormalizeEntry(entry);
                    dailyEntriesChanged = true;
                }
                else if (change.EntityType == "long-term-tasks" && change.EntityId == "default")
                {
                    List<LongTermTask> tasks = change.IsDeleted
                        ? []
                        : JsonSerializer.Deserialize<List<LongTermTask>>(
                              change.PayloadJson ?? string.Empty,
                              JsonOptions) ?? [];
                    _isLoadingLongTermTasks = true;
                    _longTermTasks.Clear();
                    foreach (LongTermTask task in tasks)
                    {
                        task.Normalize();
                        if (!task.IsEmpty)
                        {
                            _longTermTasks.Add(task);
                        }
                    }

                    _isLoadingLongTermTasks = false;
                    longTasksChanged = true;
                }
            }

            if (dailyEntriesChanged)
            {
                SaveDailyEntries();
            }

            if (longTasksChanged)
            {
                SaveLongTermTasks();
            }

            return dailyEntriesChanged || longTasksChanged;
        }
        finally
        {
            _isLoadingLongTermTasks = false;
            _isApplyingRemoteSync = false;
        }
    }

    private void ReportSyncFailure(TimerSynchronizationResult result)
    {
        RecordSyncAttempt(succeeded: false, details: result.Message);
        _syncFailureLog.Append(result.Failures);
    }

    private void ShowAndLogSyncError(string message, string stage, Uri? endpoint, Exception exception)
    {
        SetSyncStatus(message, exception.Message);
        _syncFailureLog.Append([TimerSyncFailure.FromException(stage, endpoint, exception)]);
    }

    private void RecordSyncAttempt(bool succeeded, string? details = null)
    {
        if (succeeded)
        {
            _consecutiveSyncFailures = 0;
            _isSyncCooldown = false;
            if (_syncTimer != null)
            {
                _syncTimer.Interval = SyncHeartbeatInterval;
            }

            return;
        }

        _consecutiveSyncFailures = Math.Min(
            _consecutiveSyncFailures + 1,
            MAX_CONSECUTIVE_SYNC_FAILURES);
        if (_consecutiveSyncFailures >= MAX_CONSECUTIVE_SYNC_FAILURES)
        {
            _isSyncCooldown = true;
            if (_syncTimer != null)
            {
                _syncTimer.Interval = SyncRetryCooldown;
            }

            SetSyncStatus("同步：暂停 5 分钟", details);
            return;
        }

        SetSyncStatus(
            $"同步：失败 {_consecutiveSyncFailures}/{MAX_CONSECUTIVE_SYNC_FAILURES}",
            details);
    }

    private void ShowSyncConfigurationError()
    {
        SetSyncStatus(
            _syncConfigurationError is null ? null : $"同步：配置有误 · {_deviceIdentity?.DeviceName}",
            _syncConfigurationError);
    }

    private void SetSyncStatus(string? error, string? details = null)
    {
        SyncStatusTextBlock.Text = error ?? string.Empty;
        SyncStatusTextBlock.ToolTip = details;
        SyncStatusTextBlock.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MinuteTimer_Tick(object? sender, EventArgs e)
    {
        RefreshBusinessDateIfNeeded();

        DailyEntry entry = GetEntry(_currentBusinessDate, create: true)!;
        entry.ActualMinutes++;
        MarkDailyEntryRecorded(entry);
        _minuteCount = entry.ActualMinutes;

        PlanTask? activeTask = GetCurrentTask();
        PlanTask trackedTask = GetTaskForCurrentTick(entry, activeTask);
        bool wasCompleted = trackedTask.IsCompleted;
        trackedTask.ActualMinutes++;
        EnsureSelectedTaskVisible(trackedTask);
        bool progressUpdated = !wasCompleted && trackedTask.IsCompleted && ApplyTaskCompletionProgress(trackedTask, true);

        if (trackedTask.IsFreeTask || IsTaskCompleted(trackedTask))
        {
            SelectCurrentFreeTask();
        }

        UpdateCounterDisplay();
        SaveCurrentCount();
        if (progressUpdated)
        {
            SaveLongTermTasks();
        }
        SaveDailyEntries();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_minuteTimer != null && !_minuteTimer.IsEnabled)
        {
            RefreshBusinessDateIfNeeded();
            _speedFactor = 1;
            UpdateTimerInterval();

            if (IsTaskCompleted(GetCurrentTask()))
            {
                SelectCurrentFreeTask();
                RefreshCurrentTaskDisplay();
            }

            _minuteTimer.Start();
            SetIndicator(RunningBrush);
        }
    }

    private void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_minuteTimer != null && _minuteTimer.IsEnabled)
        {
            _minuteTimer.Stop();
            SetIndicator(StoppedBrush);

            SaveCurrentCount();
            SaveDailyEntries();
        }
    }

    private void CompleteCurrentTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        PlanTask? task = GetCurrentTask();
        if (task?.CanCompleteManually != true)
        {
            return;
        }

        CompleteRecurringTask(task);
    }

    private void CompletePlanTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDate.Date != _currentBusinessDate.Date ||
            sender is not Button { Tag: PlanTask task } ||
            !task.CanCompleteManually)
        {
            return;
        }

        CompleteRecurringTask(task);
    }

    private void AddCorrectProblemNumberBtn_Click(object sender, RoutedEventArgs e)
    {
        AddProblemNumber(sender, isCorrect: true);
    }

    private void AddNeedsImprovementProblemNumberBtn_Click(object sender, RoutedEventArgs e)
    {
        AddProblemNumber(sender, isCorrect: null, isNeedsImprovement: true);
    }

    private void AddWrongProblemNumberBtn_Click(object sender, RoutedEventArgs e)
    {
        AddProblemNumber(sender, isCorrect: false);
    }

    private void AddProblemNumber(object sender, bool? isCorrect, bool isNeedsImprovement = false)
    {
        if (sender is not Button { Tag: PlanTask task } ||
            !task.CanEditProblemNumbers ||
            !task.TryAddProblemNumber(isCorrect, isNeedsImprovement))
        {
            return;
        }

        PersistProblemNumberChanges(task);
    }

    private void RemoveProblemNumberBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlanTask task, CommandParameter: ProblemNumberEntry entry } ||
            !task.CanEditProblemNumbers ||
            !task.RemoveProblemNumber(entry))
        {
            return;
        }

        PersistProblemNumberChanges(task);
    }

    private void PersistProblemNumberChanges(PlanTask task)
    {
        if (_selectedDate.Date <= _currentBusinessDate.Date)
        {
            MarkDailyEntryRecorded(GetEntry(_selectedDate, create: true)!);
        }

        bool progressUpdated = SynchronizeCompletedProblemTaskProgress(task);
        SaveSelectedEntry();
        if (progressUpdated)
        {
            SaveLongTermTasks();
        }

        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();
    }

    private void TogglePlanTaskTimerModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPlanEditable(_selectedDate) ||
            sender is not Button { Tag: PlanTask task } ||
            !task.CanEdit)
        {
            return;
        }

        bool switchToCountdown = task.IsCountUpTimer;
        task.TimerMode = switchToCountdown ? "Countdown" : "CountUp";
        task.HasTimerModeOverride = true;

        if (switchToCountdown && task.PlannedTotalMinutes <= 0)
        {
            LongTermTask? template = _longTermTasks.FirstOrDefault(item =>
                item.Id == task.LongTermTaskId || item.Id == task.RecurringTaskId);
            if (template?.DefaultPlannedTotalMinutes > 0)
            {
                task.PlannedHours = template.DefaultPlannedHours;
                task.PlannedMinutes = template.DefaultPlannedMinutes;
            }
        }

        SaveSelectedEntry();
        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();
    }

    private void AdjustPlanTaskDurationBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPlanEditable(_selectedDate) ||
            sender is not Button { Tag: string deltaText, CommandParameter: PlanTask task } ||
            !task.CanEdit ||
            !int.TryParse(deltaText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
        {
            return;
        }

        task.AdjustPlannedMinutes(delta);
        SaveSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void AdjustPlanTaskActualTimeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAdjustActualTime(_selectedDate) ||
            sender is not Button { Tag: string deltaText, CommandParameter: PlanTask task } ||
            !task.CanAdjustActualTime ||
            !int.TryParse(deltaText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
        {
            return;
        }

        DailyEntry entry = GetEntry(_selectedDate, create: true)!;
        bool wasCompleted = task.IsCompleted;
        bool wasCurrentTask = _selectedDate.Date == _currentBusinessDate.Date &&
                              ReferenceEquals(GetCurrentTask(), task);
        int appliedDelta = task.AdjustActualMinutes(delta);
        if (appliedDelta == 0)
        {
            return;
        }

        entry.ActualMinutes = Math.Max(0, entry.ActualMinutes + appliedDelta);
        MarkDailyEntryRecorded(entry);
        bool isCompleted = task.IsCompleted;
        bool progressUpdated = wasCompleted != isCompleted && ApplyTaskCompletionProgress(task, isCompleted);

        if (_selectedDate.Date == _currentBusinessDate.Date)
        {
            _minuteCount = entry.ActualMinutes;
            UpdateCounterDisplay();
            SaveCurrentCount();
        }

        SaveSelectedEntry();
        if (progressUpdated)
        {
            SaveLongTermTasks();
        }

        RenderCalendar();
        RenderStatistics();
        if (!wasCompleted && isCompleted && wasCurrentTask)
        {
            SelectCurrentFreeTask();
        }

        RefreshCurrentTaskDisplay();
    }

    private void ExpandBtn_Click(object sender, RoutedEventArgs e)
    {
        SetExpanded(true);
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveSelectedEntry();
        SetExpanded(false);
    }

    private void StatsBtn_Click(object sender, RoutedEventArgs e)
    {
        SetLeftPaneMode(_leftPaneMode == LeftPaneMode.Statistics
            ? LeftPaneMode.Calendar
            : LeftPaneMode.Statistics);
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void PrevMonthBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveSelectedEntry();
        _displayMonth = _displayMonth.AddMonths(-1);
        RenderCalendar();
    }

    private void NextMonthBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveSelectedEntry();
        _displayMonth = _displayMonth.AddMonths(1);
        RenderCalendar();
    }

    private void CalendarDay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DateTime date })
        {
            return;
        }

        SaveSelectedEntry();
        _selectedDate = date.Date;
        _displayMonth = new DateTime(date.Year, date.Month, 1);
        LoadSelectedEntry();
        RenderCalendar();
    }

    private void AddTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPlanEditable(_selectedDate))
        {
            return;
        }

        PlanTask task = new()
        {
            TimerMode = "CountUp",
            IsReadOnly = false,
            CanAdjustActualTime = CanAdjustActualTime(_selectedDate)
        };
        _selectedTasks.Add(task);
        SaveSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void RemoveTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPlanEditable(_selectedDate) ||
            sender is not Button { Tag: PlanTask task } ||
            task.IsFreeTask)
        {
            return;
        }

        if (task.IsRecurringTask)
        {
            task.SkipOccurrence();
        }
        else
        {
            _selectedTasks.Remove(task);
        }

        SaveSelectedEntry();
        RenderCalendar();
        RenderStatistics();
        LoadSelectedEntry();
        RefreshCurrentTaskDisplay();
    }

    private void TransferFreeTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPlanEditable(_selectedDate) ||
            sender is not Button { Tag: PlanTask freeTask } button ||
            !freeTask.IsFreeTask ||
            freeTask.ActualMinutes <= 0)
        {
            return;
        }

        List<PlanTask> targetTasks = _selectedTasks
            .Where(task => !task.IsFreeTask && !task.IsHidden && !task.IsEmpty)
            .ToList();
        if (targetTasks.Count == 0)
        {
            return;
        }

        ContextMenu menu = new()
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom
        };

        for (int i = 0; i < targetTasks.Count; i++)
        {
            PlanTask targetTask = targetTasks[i];
            MenuItem item = new()
            {
                Header = GetTaskDisplayName(targetTask, i),
                Tag = new FreeTaskTransfer(freeTask, targetTask)
            };
            item.Click += TransferFreeTaskMenuItem_Click;
            menu.Items.Add(item);
        }

        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void TransferFreeTaskMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: FreeTaskTransfer transfer } ||
            transfer.FreeTask.ActualMinutes <= 0)
        {
            return;
        }

        transfer.TargetTask.ActualMinutes += transfer.FreeTask.ActualMinutes;
        transfer.FreeTask.ActualMinutes = 0;
        _selectedTasks.Remove(transfer.FreeTask);

        SaveSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void EnsureSelectedTaskVisible(PlanTask task)
    {
        if (_selectedDate.Date != _currentBusinessDate.Date ||
            task.IsHidden ||
            task.IsEmpty ||
            _selectedTasks.Contains(task))
        {
            return;
        }

        task.IsReadOnly = !IsPlanEditable(_selectedDate);
        task.CanAdjustActualTime = CanAdjustActualTime(_selectedDate);
        _selectedTasks.Add(task);
    }

    private void AddLongTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        _longTermTasks.Add(LongTermTask.CreateLongTermTask());
        SetLeftPaneMode(LeftPaneMode.LongTermTasks);
        SaveLongTermTasks();
    }

    private void ExpandLongTasksBtn_Click(object sender, RoutedEventArgs e)
    {
        SetLeftPaneMode(LeftPaneMode.LongTermTasks);
    }

    private void ReturnToCalendarBtn_Click(object sender, RoutedEventArgs e)
    {
        SetLeftPaneMode(LeftPaneMode.Calendar);
    }

    private void RemoveLongTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LongTermTask task })
        {
            return;
        }

        _longTermTasks.Remove(task);
        SaveLongTermTasks();
        RenderCalendar();
        RenderStatistics();
    }

    private void DecreaseLongTaskProgressBtn_Click(object sender, RoutedEventArgs e)
    {
        AdjustLongTaskProgress(sender, -1);
    }

    private void IncreaseLongTaskProgressBtn_Click(object sender, RoutedEventArgs e)
    {
        AdjustLongTaskProgress(sender, 1);
    }

    private void AdjustLongTaskProgress(object sender, int delta)
    {
        if (sender is not Button { Tag: LongTermTask task })
        {
            return;
        }

        task.AdjustProgress(delta);
        SaveLongTermTasks();
        RenderStatistics();
    }

    private void AddLongTaskSubTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LongTermTask task })
        {
            return;
        }

        task.AddSubTask();
    }

    private void RemoveLongTaskSubTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button
            {
                Tag: LongTermTask task,
                CommandParameter: LongTermSubTask subTask
            } ||
            !task.RemoveSubTask(subTask))
        {
            return;
        }

        SaveLongTermTasks();
    }

    private void AdjustLongTaskSubTaskProgressBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button
            {
                Tag: LongTermTask task,
                CommandParameter: LongTermSubTask subTask
            } button ||
            !int.TryParse(button.Uid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
        {
            return;
        }

        subTask.AdjustProgress(delta);
        task.NotifySubTasksChanged();
        SaveLongTermTasks();
    }

    private void LongTaskSubTaskTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingLongTermTasks ||
            sender is not TextBox textBox)
        {
            return;
        }

        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (textBox.Tag is LongTermTask task)
        {
            task.NotifySubTasksChanged();
        }

        SaveLongTermTasks();
    }

    private void AddLongTaskToTodayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LongTermTask task } ||
            !task.CanAddToToday)
        {
            return;
        }

        SaveSelectedEntry();

        DateTime targetDate = _currentBusinessDate.Date;
        DailyEntry entry = NormalizeEntry(GetEntry(targetDate, create: true)!);
        PlanTask? existingTask = task.IsRecurringTask
            ? entry.Tasks.FirstOrDefault(item => item.RecurringTaskId == task.Id)
            : entry.Tasks.FirstOrDefault(item => item.LongTermTaskId == task.Id);

        if (existingTask != null)
        {
            if (task.IsRecurringTask)
            {
                existingTask.Name = task.Name.Trim();
                existingTask.IsSkipped = false;
            }
        }
        else
        {
            entry.Tasks.Add(CreatePlanTaskFromLongTerm(task));
        }

        entry.Plan = BuildLegacyPlan(entry.Tasks);

        _selectedDate = targetDate;
        _displayMonth = new DateTime(targetDate.Year, targetDate.Month, 1);
        SaveDailyEntries();
        RenderCalendar();
        LoadSelectedEntry();
        RefreshCurrentTaskDisplay();
    }

    private static PlanTask CreatePlanTaskFromLongTerm(LongTermTask task)
    {
        PlanTask planTask = new()
        {
            Name = task.Name.Trim(),
            LongTermTaskId = task.Id,
            RecurringTaskId = task.IsRecurringTask ? task.Id : string.Empty
        };
        ApplyLongTermTaskSettings(planTask, task);
        return planTask;
    }

    private static void ApplyLongTermTaskSettings(PlanTask planTask, LongTermTask task)
    {
        planTask.LongTermTaskId = task.Id;
        planTask.RecurringTaskId = task.IsRecurringTask ? task.Id : string.Empty;
        planTask.TrackProblemNumbers = task.TrackProblemNumbers;

        if (!planTask.HasTimerModeOverride)
        {
            planTask.TimerMode = task.TimerMode;
        }

        if (!planTask.HasPlannedTimeOverride)
        {
            if (task.IsCountdownTimer)
            {
                planTask.PlannedHours = task.DefaultPlannedHours;
                planTask.PlannedMinutes = task.DefaultPlannedMinutes;
            }
            else if (!planTask.HasTimerModeOverride)
            {
                planTask.PlannedHours = 0;
                planTask.PlannedMinutes = 0;
            }
        }

        if (!planTask.IsProgressCountApplied)
        {
            planTask.ProgressIncrement = task.ProgressMode == "Count" ? task.CompletionIncrement : 0;
        }
    }

    private bool SynchronizeLongTermTaskForDate(LongTermTask task, DateTime date)
    {
        if (string.IsNullOrWhiteSpace(task.Id))
        {
            return false;
        }

        DailyEntry? entry = GetEntry(date, create: false);
        if (entry == null)
        {
            return false;
        }

        bool changed = false;
        foreach (PlanTask planTask in entry.Tasks.Where(item =>
                     item.LongTermTaskId == task.Id || item.RecurringTaskId == task.Id))
        {
            int previousPlannedMinutes = planTask.PlannedTotalMinutes;
            string previousTimerMode = planTask.TimerMode;
            int previousIncrement = planTask.ProgressIncrement;
            string previousLongTermTaskId = planTask.LongTermTaskId;
            string previousRecurringTaskId = planTask.RecurringTaskId;
            bool previousProblemTracking = planTask.TrackProblemNumbers;
            ApplyLongTermTaskSettings(planTask, task);
            changed |= previousPlannedMinutes != planTask.PlannedTotalMinutes ||
                       previousTimerMode != planTask.TimerMode ||
                       previousIncrement != planTask.ProgressIncrement ||
                       previousLongTermTaskId != planTask.LongTermTaskId ||
                       previousRecurringTaskId != planTask.RecurringTaskId ||
                       previousProblemTracking != planTask.TrackProblemNumbers;
        }

        if (changed)
        {
            entry.Plan = BuildLegacyPlan(entry.Tasks);
        }

        return changed;
    }

    private void PlanTaskTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingEntry)
        {
            return;
        }

        if (sender is TextBox textBox)
        {
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }
    }

    private void PlanTaskInputLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingEntry ||
            sender is not TextBox { DataContext: PlanTask task } textBox ||
            task.IsReadOnly ||
            task.IsFreeTask)
        {
            return;
        }

        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        SaveSelectedEntry();
        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();
    }

    private void LongTaskTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingLongTermTasks)
        {
            return;
        }

        if (sender is TextBox textBox)
        {
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (textBox.DataContext is LongTermTask task)
            {
                SynchronizeLongTermTaskForDate(task, _currentBusinessDate);
                if (task.IsRecurringTask)
                {
                    EnsureRecurringTasksForDate(_currentBusinessDate);
                }
            }
        }

        SaveLongTermTasks();
        SaveDailyEntries();
        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();
    }

    private void LongTaskSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingLongTermTasks ||
            sender is not FrameworkElement { DataContext: LongTermTask task })
        {
            return;
        }

        task.Normalize();
        SynchronizeLongTermTaskForDate(task, _currentBusinessDate);
        EnsureRecurringTasksForDate(_currentBusinessDate);
        SaveLongTermTasks();
        SaveDailyEntries();
        RenderCalendar();
        RenderStatistics();
        LoadSelectedEntry();
        RefreshCurrentTaskDisplay();
    }

    private void LongTaskScheduleChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingLongTermTasks ||
            sender is not FrameworkElement { DataContext: LongTermTask task })
        {
            return;
        }

        task.Normalize();
        SynchronizeLongTermTaskForDate(task, _currentBusinessDate);
        EnsureRecurringTasksForDate(_currentBusinessDate);
        SaveLongTermTasks();
        SaveDailyEntries();
        RenderCalendar();
        RenderStatistics();
        LoadSelectedEntry();
        RefreshCurrentTaskDisplay();
    }

    private void TotalPlanTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingEntry || _isUpdatingTotalPlan)
        {
            return;
        }

        SaveSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void PlanTaskInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;

        if (sender is TextBox textBox)
        {
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (textBox.DataContext is PlanTask task)
            {
                task.NormalizePlannedTime();
            }
        }

        NormalizeTotalPlanInputs();
        RootBorder.Focus();
        SaveSelectedEntry();
        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();
    }

    private void LongTaskInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;

        if (sender is TextBox textBox)
        {
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (textBox.DataContext is LongTermTask task)
            {
                task.NormalizeProgress();
            }
        }

        RootBorder.Focus();
        SaveLongTermTasks();
    }

    private void TotalPlanTimeLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingEntry || _isUpdatingTotalPlan)
        {
            return;
        }

        NormalizeTotalPlanInputs();
        SaveSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void PlanTaskTimeLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingEntry ||
            sender is not TextBox { DataContext: PlanTask task } textBox ||
            task.IsInputReadOnly)
        {
            return;
        }

        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        task.NormalizePlannedTime();

        SaveSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void LongTaskProgressLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingLongTermTasks ||
            sender is not TextBox { DataContext: LongTermTask task } textBox)
        {
            return;
        }

        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        task.NormalizeProgress();
        SaveLongTermTasks();
    }

    private void LongTaskNote_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox { DataContext: LongTermTask task } textBox)
        {
            return;
        }

        task.BeginNoteEdit();
        textBox.IsReadOnly = false;
        textBox.Focus();
        textBox.SelectAll();
        e.Handled = true;
    }

    private void LongTaskNote_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        CommitLongTaskNote(sender as TextBox);
        RootBorder.Focus();
    }

    private void LongTaskNote_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitLongTaskNote(sender as TextBox);
    }

    private void CommitLongTaskNote(TextBox? textBox)
    {
        if (_isLoadingLongTermTasks ||
            textBox is not { DataContext: LongTermTask task })
        {
            return;
        }

        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        task.EndNoteEdit();
        SaveLongTermTasks();
    }

    private void TaskUpBtn_Click(object sender, RoutedEventArgs e)
    {
        MoveCurrentTask(-1);
    }

    private void TaskDownBtn_Click(object sender, RoutedEventArgs e)
    {
        MoveCurrentTask(1);
    }

    private void Window_MouseDown(object? sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed &&
            e.ClickCount == 1 &&
            !IsFromInteractiveElement(e.OriginalSource as DependencyObject))
        {
            DragMove();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveSelectedEntry();
        SaveLongTermTasks();
        SaveCurrentCount();
        SaveDailyEntries();
    }

    private void SetExpanded(bool expanded)
    {
        SaveSelectedEntry();
        Point windowCenter = GetWindowCenter();

        CompactPanel.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        RootBorder.Background = expanded ? ExpandedRootBackground : CompactRootBackground;

        SetFixedWindowSize(
            expanded ? EXPANDED_WIDTH : COMPACT_WIDTH,
            expanded ? EXPANDED_HEIGHT : COMPACT_HEIGHT);
        PositionWindowAroundCenter(windowCenter);

        if (expanded)
        {
            LoadSelectedEntry();
            RenderCalendar();
            RenderStatistics();
        }
        else
        {
            RefreshCurrentTaskDisplay();
        }
    }

    private void SetLeftPaneMode(LeftPaneMode mode)
    {
        _leftPaneMode = mode;
        CalendarPanel.Visibility = mode == LeftPaneMode.Calendar ? Visibility.Visible : Visibility.Collapsed;
        LongTaskFocusPanel.Visibility = mode == LeftPaneMode.LongTermTasks ? Visibility.Visible : Visibility.Collapsed;
        StatisticsPanel.Visibility = mode == LeftPaneMode.Statistics ? Visibility.Visible : Visibility.Collapsed;

        StatsBtn.ToolTip = mode == LeftPaneMode.Statistics ? "返回日历" : "查看统计";
        StatsBtn.Background = mode == LeftPaneMode.Statistics ? CreateBrush("#3B4650") : CreateBrush("#2E363E");

        if (mode == LeftPaneMode.Statistics)
        {
            RenderStatistics();
        }
    }

    internal void RenderVerificationPng(UiVerificationScenario scenario, string outputPath)
    {
        if (scenario == UiVerificationScenario.InitialSync)
        {
            VerifyInitialLongTermTaskSync();
        }

        bool verifyStartup = scenario == UiVerificationScenario.StartupPlacement;
        double renderWidth = verifyStartup ? COMPACT_WIDTH : EXPANDED_WIDTH;
        double renderHeight = verifyStartup ? COMPACT_HEIGHT : EXPANDED_HEIGHT;
        CompactPanel.Visibility = verifyStartup ? Visibility.Visible : Visibility.Collapsed;
        ExpandedPanel.Visibility = verifyStartup ? Visibility.Collapsed : Visibility.Visible;
        RootBorder.Background = verifyStartup ? CompactRootBackground : ExpandedRootBackground;
        RootBorder.Width = renderWidth;
        RootBorder.Height = renderHeight;

        if (scenario == UiVerificationScenario.Calendar)
        {
            _selectedDate = UiVerificationFixture.HistoricalDate;
        }

        LoadSelectedEntry();
        RenderCalendar();
        RenderStatistics();
        RefreshCurrentTaskDisplay();

        SetLeftPaneMode(scenario switch
        {
            UiVerificationScenario.LongTermTasks or UiVerificationScenario.InitialSync => LeftPaneMode.LongTermTasks,
            UiVerificationScenario.Statistics => LeftPaneMode.Statistics,
            _ => LeftPaneMode.Calendar
        });

        RootBorder.Measure(new Size(renderWidth, renderHeight));
        RootBorder.Arrange(new Rect(0, 0, renderWidth, renderHeight));
        RootBorder.UpdateLayout();

        if (scenario == UiVerificationScenario.Calendar)
        {
            VerifyHistoricalProblemNumberEditing();
            RootBorder.UpdateLayout();
        }
        else if (scenario == UiVerificationScenario.TaskReorder)
        {
            VerifyTaskReorder();
            RootBorder.UpdateLayout();
        }
        else if (scenario == UiVerificationScenario.SyncFailure)
        {
            VerifySyncFailureStatus();
            RootBorder.UpdateLayout();
        }
        else if (verifyStartup)
        {
            VerifyStartupPlacement();
        }

        RenderTargetBitmap bitmap = new(
            (int)renderWidth,
            (int)renderHeight,
            96,
            96,
            PixelFormats.Pbgra32);
        bitmap.Render(RootBorder);

        string? outputDirectory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new InvalidOperationException("验证截图必须指定输出目录。");
        }

        Directory.CreateDirectory(outputDirectory);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using FileStream stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    private void VerifyTaskReorder()
    {
        PlanTask first = new() { Name = "复习笔记", TimerMode = "CountUp", ActualMinutes = 12 };
        PlanTask second = new() { Name = "整理今日计划", TimerMode = "CountUp" };
        GetEntry(_currentBusinessDate, create: true)!.Tasks.InsertRange(0, [first, second]);
        LoadSelectedEntry();
        _currentTaskIndex = 0;
        VerifyTaskArrows(PlanTaskItems, 0, up: false, down: true);
        VerifyTaskArrows(PlanTaskItems, 1, up: true, down: false);
        ClickTaskArrow(PlanTaskItems, 0, "TaskOrderDown");
        RequireUiVerification(
            _selectedTasks.SequenceEqual([second, first]) && ReferenceEquals(GetCurrentTask(), first),
            "调换今日任务后应保留当前计时项。");

        LongTermTask reading = _longTermTasks.Single();
        LongTermTask algorithms = LongTermTask.CreateLongTermTask();
        algorithms.Name = "算法题与数据结构复习计划";
        algorithms.TaskType = "Recurring";
        algorithms.ProgressMode = "Count";
        algorithms.ProgressUnit = "题";
        algorithms.CurrentValue = 32;
        algorithms.WeekdayMask = 59; // 五个周期日避开夹具选中的周三。
        VerifyTaskArrows(LongTaskItems, 0, up: false, down: false);
        _longTermTasks.Add(algorithms);
        LongTermTask framework = LongTermTask.CreateLongTermTask();
        framework.Name = "MFramework搭建";
        framework.CurrentValue = 20;
        _longTermTasks.Add(framework);
        SetLeftPaneMode(LeftPaneMode.LongTermTasks);
        VerifyTaskArrows(LongTaskFocusItems, 0, up: false, down: true);
        VerifyTaskArrows(LongTaskFocusItems, 1, up: true, down: true);
        VerifyTaskArrows(LongTaskFocusItems, 2, up: true, down: false);
        ClickTaskArrow(LongTaskFocusItems, 1, "TaskOrderUp");
        RequireUiVerification(_longTermTasks.SequenceEqual([algorithms, reading, framework]), "详情卡应能调整顺序。");
        VerifySyncKeepsLongTaskReorder(() => ClickTaskArrow(LongTaskItems, 1, "TaskOrderDown"));
        RequireUiVerification(
            _longTermTasks.Select(task => task.Id).SequenceEqual([algorithms.Id, framework.Id, reading.Id]),
            "快速卡应能调整顺序，且同步后应保留此次排序。");
        SetLeftPaneMode(LeftPaneMode.Calendar);

        _dailyEntries.Clear();
        LoadDailyEntries();
        LoadSelectedEntry();
        LoadLongTermTasks();
        RefreshCurrentTaskDisplay();
        RequireUiVerification(
            _selectedTasks.Select(task => task.Name).SequenceEqual([second.Name, first.Name]) &&
            GetCurrentTask() is { Name: "复习笔记", ActualMinutes: 12 } &&
            _longTermTasks.Select(task => task.Name).SequenceEqual([algorithms.Name, framework.Name, reading.Name]),
            "重载已保存文件后应保留两类任务的新顺序和已有计时。");
        VerifyTaskArrows(LongTaskItems, 0, up: false, down: true);
        VerifyTaskArrows(LongTaskItems, 1, up: true, down: true);
        VerifyTaskArrows(LongTaskItems, 2, up: true, down: false);
        VerifyLongTaskQuickLayout(0, titleLines: 2, summaryLines: 2);
        VerifyLongTaskQuickLayout(2, titleLines: 1, summaryLines: 1);
        RequireUiVerification(SyncStatusTextBlock.Visibility == Visibility.Collapsed, "正常状态应隐藏同步提示。");
    }

    private void VerifySyncKeepsLongTaskReorder(Action reorder)
    {
        Task verification = VerifySyncKeepsLongTaskReorderAsync(reorder).WaitAsync(TimeSpan.FromSeconds(5));
        if (!verification.IsCompleted)
        {
            var frame = new DispatcherFrame();
            verification.GetAwaiter().OnCompleted(() => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }

        verification.GetAwaiter().GetResult();
    }

    private async Task VerifySyncKeepsLongTaskReorderAsync(Action reorder)
    {
        static string LongTaskPayload(IReadOnlyList<TimerSyncSnapshot> snapshots) =>
            snapshots.Single(snapshot => snapshot.EntityType == "long-term-tasks").PayloadJson;

        static TimerSynchronizationResult Pull(string payload, long cursor) => new()
        {
            Succeeded = true,
            PullResponse = new SyncPullResponse
            {
                ServerCursor = cursor,
                Changes =
                [
                    new ServerSyncEntity
                    {
                        EntityType = "long-term-tasks",
                        EntityId = "default",
                        PayloadJson = payload,
                        ServerSequence = cursor
                    }
                ]
            }
        };

        var committedCursors = new List<long>();
        Task<bool> Run(FetchSyncResult fetch) => RunSyncWithGateAsync(
            fetch, result => committedCursors.Add(result.PullResponse!.ServerCursor),
            force: true, waitForActiveSync: true, CancellationToken.None);

        string before = LongTaskPayload(CaptureSyncSnapshots());
        var firstReply = new TaskCompletionSource<TimerSynchronizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> first = Run((snapshots, _, _, _) =>
        {
            RequireUiVerification(LongTaskPayload(snapshots) == before, "首轮同步应读取换位前的顺序。");
            return firstReply.Task;
        });

        reorder();
        string after = LongTaskPayload(CaptureSyncSnapshots());
        RequireUiVerification(before != after, "箭头点击应在同步等待期间更新本地顺序。");

        var nextSnapshot = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReply = new TaskCompletionSource<TimerSynchronizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> second = Run((snapshots, _, _, _) =>
        {
            nextSnapshot.SetResult(LongTaskPayload(snapshots));
            return secondReply.Task;
        });
        RequireUiVerification(!nextSnapshot.Task.IsCompleted, "下一轮同步应等上一轮应用结束后再取快照。");

        firstReply.SetResult(Pull(before, 1));
        RequireUiVerification(!await first && committedCursors.Count == 0 &&
                              File.ReadAllText(_dataPaths.LongTaskFilePath, Encoding.UTF8) == after,
            "旧响应不得覆盖新排序或提交该轮游标。");
        RequireUiVerification(await nextSnapshot.Task == after, "下一轮同步应携带最新排序。");
        secondReply.SetResult(Pull(after, 2));
        RequireUiVerification(await second && committedCursors.SequenceEqual([2L]),
            "新顺序的响应应正常提交游标。");

        RequireUiVerification(
            await Run((_, _, _, _) => Task.FromResult(Pull(before, 3))) &&
            committedCursors.SequenceEqual([2L, 3L]) &&
            File.ReadAllText(_dataPaths.LongTaskFilePath, Encoding.UTF8) == before,
            "同步期间没有本地改动时，应正常应用其他设备的排序。");
        reorder();
    }

    private void VerifyLongTaskQuickLayout(int index, int titleLines, int summaryLines)
    {
        TextBlock title = FindTaskVisual<TextBlock>(LongTaskItems, index, "LongTaskQuickTitle");
        TextBlock summary = FindTaskVisual<TextBlock>(LongTaskItems, index, "LongTaskQuickSummary");
        RequireUiVerification(
            Math.Abs(title.ActualWidth - summary.ActualWidth) <= 1 &&
            Math.Abs(title.ActualHeight - title.LineHeight * titleLines) <= 1 &&
            Math.Abs(summary.ActualHeight - summary.LineHeight * summaryLines) <= 1 &&
            Equals(title.ToolTip, title.Text) && Equals(summary.ToolTip, summary.Text),
            $"长期任务第 {index + 1} 项的文字列宽或换行不正确（标题 {title.ActualWidth:F1}×{title.ActualHeight:F1}，进度 {summary.ActualWidth:F1}×{summary.ActualHeight:F1}）。");
    }

    private void VerifyTaskArrows(ItemsControl list, int index, bool up, bool down)
    {
        Button upButton = FindTaskVisual<Button>(list, index, "TaskOrderUp");
        Button downButton = FindTaskVisual<Button>(list, index, "TaskOrderDown");
        RequireUiVerification(
            (upButton.Visibility == Visibility.Visible) == up &&
            (downButton.Visibility == Visibility.Visible) == down,
            $"排序箭头可见性不正确（{list.Name} 第 {index + 1} 项）。");
        if (up && down)
        {
            Point upPosition = upButton.TranslatePoint(new Point(), RootBorder);
            Point downPosition = downButton.TranslatePoint(new Point(), RootBorder);
            RequireUiVerification(
                Math.Abs(upPosition.X - downPosition.X) <= 1 &&
                downPosition.Y >= upPosition.Y + upButton.ActualHeight,
                $"排序箭头应上下对齐（{list.Name} 第 {index + 1} 项）。");
        }
    }

    private void ClickTaskArrow(ItemsControl list, int index, string name)
    {
        Button button = FindTaskVisual<Button>(list, index, name);
        RequireUiVerification(button.Visibility == Visibility.Visible && button.IsEnabled, "目标排序箭头应可点击。");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private T FindTaskVisual<T>(ItemsControl list, int index, string name) where T : FrameworkElement
    {
        RootBorder.UpdateLayout();
        DependencyObject card = list.ItemContainerGenerator.ContainerFromIndex(index) ??
            throw new InvalidDataException($"任务卡未生成（{list.Name} 第 {index + 1} 项）。");
        return FindNamedVisual<T>(card, name) ??
            throw new InvalidDataException($"任务卡控件未生成（{list.Name} 第 {index + 1} 项，{name}）。");
    }

    private static T? FindNamedVisual<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        if (parent is T element && element.Name == name)
        {
            return element;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            T? child = FindNamedVisual<T>(VisualTreeHelper.GetChild(parent, i), name);
            if (child is not null)
            {
                return child;
            }
        }

        return null;
    }

    private void VerifyStartupPlacement()
    {
        Rect primary = SystemParameters.WorkArea;
        RequireUiVerification(
            WindowStartupLocation == WindowStartupLocation.Manual &&
            Left == Math.Max(primary.Left, primary.Right - COMPACT_WIDTH - 16) &&
            Top == Math.Max(primary.Top, primary.Bottom - COMPACT_HEIGHT - 16),
            $"小窗未定位到主屏工作区右下角（{primary}，启动坐标 {Left}, {Top}）。");
        PositionAtPrimaryBottomRight(new Rect(-1000, 100, 200, 90));
        RequireUiVerification(Left == -1000 && Top == 100, "工作区小于窗口时应贴齐工作区起点。");
        PositionAtPrimaryBottomRight(primary);

        IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
        IntPtr primaryMonitor = MonitorFromPoint(new NativePoint(), MONITOR_DEFAULTTONEAREST);
        MonitorInfo monitor = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        RequireUiVerification(primaryMonitor != IntPtr.Zero && GetMonitorInfo(primaryMonitor, ref monitor),
            "无法读取主屏的原生工作区。");
        bool hasBounds = GetWindowRect(handle, out NativeRect bounds);
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int rightInset = monitor.WorkArea.Right - bounds.Right;
        int bottomInset = monitor.WorkArea.Bottom - bounds.Bottom;
        RequireUiVerification(
            hasBounds && bounds.Left >= monitor.WorkArea.Left && bounds.Top >= monitor.WorkArea.Top &&
            Math.Abs(rightInset - 16 * dpi.DpiScaleX) <= 1 &&
            Math.Abs(bottomInset - 16 * dpi.DpiScaleY) <= 1,
            $"原生小窗未位于主屏右下角（右侧 {rightInset}px，下侧 {bottomInset}px）。");
    }

    private void VerifySyncFailureStatus()
    {
        RequireUiVerification(SyncStatusTextBlock.Visibility == Visibility.Collapsed, "首次检查前应隐藏同步提示。");
        TimerSynchronizationResult failure = new()
        {
            Message = "验证场景中的连接失败",
            Failures = [new TimerSyncFailure("health", new Uri("http://local-test:5124/private"), "HTTP 503")]
        };
        for (int i = 0; i < MAX_CONSECUTIVE_SYNC_FAILURES; i++)
        {
            ReportSyncFailure(failure);
        }

        RequireUiVerification(_isSyncCooldown && SyncStatusTextBlock.Text == "同步：暂停 5 分钟",
            "连续同步失败时应显示暂停提示。");
        RecordSyncAttempt(succeeded: true);
        ShowSyncConfigurationError();
        RequireUiVerification(
            !_isSyncCooldown && SyncStatusTextBlock.Visibility == Visibility.Collapsed &&
            SyncStatusTextBlock.ToolTip is null,
            "同步恢复成功后应清除失败提示。");
        string logPath = _dataPaths.SyncFailureLogPath;
        string[] entries = File.ReadAllLines(logPath, Encoding.UTF8);
        RequireUiVerification(entries.Length == MAX_CONSECUTIVE_SYNC_FAILURES, "每次同步失败都应落盘。");
        using JsonDocument entry = JsonDocument.Parse(entries[0]);
        RequireUiVerification(
            entry.RootElement.GetProperty("timestamp").TryGetDateTimeOffset(out _) &&
            entry.RootElement.GetProperty("stage").GetString() == "health" &&
            entry.RootElement.GetProperty("endpoint").GetString() == "http://local-test:5124" &&
            entry.RootElement.GetProperty("reason").GetString() == "HTTP 503",
            "失败日志应包含时间、阶段、服务地址和失败原因。");
        File.AppendAllText(logPath, new string(' ', 256 * 1024), Encoding.UTF8);
        ReportSyncFailure(failure);
        RequireUiVerification(
            File.Exists(Path.ChangeExtension(logPath, ".previous.log")) &&
            File.ReadAllLines(logPath, Encoding.UTF8).Length == 1,
            "日志达到上限时应轮转并保留最新失败。");
        RequireUiVerification(
            SyncStatusTextBlock.Visibility == Visibility.Visible && SyncStatusTextBlock.Text == "同步：失败 1/5",
            "同步失败时应显示失败提示。");
    }

    private static void RequireUiVerification(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }

    private void VerifyInitialLongTermTaskSync()
    {
        TimerSyncSnapshot? LongTaskSnapshot() => CaptureSyncSnapshots()
            .SingleOrDefault(snapshot => snapshot.EntityType == "long-term-tasks");

        RequireUiVerification(!File.Exists(_dataPaths.LongTaskFilePath) && LongTaskSnapshot() is null,
            "新电脑缺少长期任务文件时不得生成空列表上传。");
        SaveLongTermTasks();
        RequireUiVerification(!File.Exists(_dataPaths.LongTaskFilePath) && LongTaskSnapshot() is null,
            "未初始化的空列表不得被自动保存为主动清空。");

        string payload = JsonSerializer.Serialize(
            new List<LongTermTask> { UiVerificationFixture.CreateLongTermTask() }, JsonOptions);
        ServerSyncEntity[] remoteChanges =
        [
            new()
            {
                EntityType = "long-term-tasks",
                EntityId = "default",
                PayloadJson = payload,
                ServerSequence = 1,
                UpdatedAtUtc = UiVerificationFixture.BusinessDate.ToUniversalTime(),
                ClientVersion = 1,
                DeviceId = "ui-verification-source"
            }
        ];
        ApplyRemoteSyncChanges(remoteChanges);
        LoadLongTermTasks();
        RequireUiVerification(LongTaskSnapshot()?.PayloadJson == payload &&
                _longTermTasks.Single().SubTasks.Select(task => task.ProgressPercent).SequenceEqual([35, 70]),
            "首次接收后重新加载应保留任务及子项目进度。");

        RemoveLongTaskBtn_Click(new Button { Tag = _longTermTasks.Single() }, new RoutedEventArgs());
        RequireUiVerification(File.Exists(_dataPaths.LongTaskFilePath) &&
                File.ReadAllText(_dataPaths.LongTaskFilePath, Encoding.UTF8) == "[]",
            "主动删除最后一项必须持久化有效空列表。");
        LoadLongTermTasks();
        RequireUiVerification(LongTaskSnapshot()?.PayloadJson == "[]",
            "重新加载后必须保留主动清空的同步语义。");
        SaveLongTermTasks();
        RequireUiVerification(File.ReadAllText($"{_dataPaths.LongTaskFilePath}.bak", Encoding.UTF8) == payload,
            "清空应保留原任务备份，重复保存不得覆盖备份。");

        foreach (string damagedJson in new[] { "{broken", "null", "[null]" })
        {
            File.WriteAllText(_dataPaths.LongTaskFilePath, damagedJson, Encoding.UTF8);
            LoadLongTermTasks();
            RequireUiVerification(LongTaskSnapshot() is null, "读取失败不得生成清空操作。");
            ApplyRemoteSyncChanges(remoteChanges);
            RequireUiVerification(File.ReadAllText($"{_dataPaths.LongTaskFilePath}.bak", Encoding.UTF8) == damagedJson,
                "同步恢复前必须保留损坏的原文件。");
        }

        using (FileStream lockedFile = new(
                   _dataPaths.LongTaskFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            bool failed = false;
            try
            {
                ApplyRemoteSyncChanges(remoteChanges);
            }
            catch (IOException)
            {
                failed = true;
            }

            RequireUiVerification(failed && LongTaskSnapshot() is null,
                "远端任务保存失败必须向同步调用方报告，禁止提交游标或上传未落盘任务。");
        }

        ApplyRemoteSyncChanges(remoteChanges);
        LoadLongTermTasks();
        RequireUiVerification(LongTaskSnapshot()?.PayloadJson == payload &&
                !File.Exists(_dataPaths.SyncStateFilePath) &&
                !Directory.EnumerateFiles(_dataPaths.RootDirectory, "long_tasks.json.*.tmp").Any(),
            "恢复重试必须成功，且隔离验证不得创建同步状态或遗留临时文件。");
    }

    private void VerifyHistoricalProblemNumberEditing()
    {
        PlanTask task = _selectedTasks.SingleOrDefault(item => item.Name == "算法题状态验证") ??
                        throw new InvalidDataException("历史题号验证任务不存在。");
        if (!task.IsReadOnly || task.CanEdit || !task.CanEditProblemNumbers || task.IsProblemNumberInputReadOnly)
        {
            throw new InvalidDataException("历史任务应保持整体只读，并单独允许题号补录。");
        }

        ProblemNumberEntry removableEntry = task.ProblemNumberEntries
            .Single(entry => entry.Value == "Legacy-04");
        RemoveProblemNumberBtn_Click(
            new Button { Tag = task, CommandParameter = removableEntry },
            new RoutedEventArgs());

        task.ProblemNumberInput = "补录-05";
        AddProblemNumber(new Button { Tag = task }, isCorrect: true);

        string json = File.ReadAllText(_dataPaths.PlanFilePath, Encoding.UTF8);
        Dictionary<string, DailyEntry>? persistedEntries =
            JsonSerializer.Deserialize<Dictionary<string, DailyEntry>>(json, JsonOptions);
        DailyEntry? persistedEntry = persistedEntries != null &&
                                     persistedEntries.TryGetValue(GetDateKey(_selectedDate), out DailyEntry? entry)
            ? entry
            : null;
        PlanTask? persistedTask = persistedEntry?.Tasks
            .SingleOrDefault(item => item.Name == task.Name);
        if (persistedTask == null ||
            persistedTask.ProblemNumberEntries.Any(entry => entry.Value == "Legacy-04") ||
            !persistedTask.ProblemNumberEntries.Any(entry => entry.Value == "补录-05" && entry.IsCorrect == true))
        {
            throw new InvalidDataException("历史题号的删除或补录未正确保存。");
        }
    }

    private void CompleteRecurringTask(PlanTask task)
    {
        if (!task.CanCompleteManually)
        {
            return;
        }

        bool isCompleting = !task.IsManuallyCompleted;
        task.ToggleManualCompletion();
        MarkDailyEntryRecorded(GetEntry(_currentBusinessDate, create: true)!);
        bool progressUpdated = ApplyTaskCompletionProgress(task, isCompleting);
        if (isCompleting && _minuteTimer?.IsEnabled == true)
        {
            _minuteTimer.Stop();
            SetIndicator(StoppedBrush);
        }

        SaveSelectedEntry();
        SaveCurrentCount();
        if (progressUpdated)
        {
            SaveLongTermTasks();
        }
        SaveDailyEntries();
        RenderCalendar();
        RenderStatistics();
        LoadSelectedEntry();
        if (isCompleting)
        {
            SelectCurrentFreeTask();
        }

        RefreshCurrentTaskDisplay();
    }

    private bool ApplyTaskCompletionProgress(PlanTask task, bool isCompleting)
    {
        LongTermTask? longTask = GetLinkedLongTermTask(task);
        if (longTask == null || longTask.ProgressMode != "Count")
        {
            return false;
        }

        if (isCompleting)
        {
            if (task.IsProgressCountApplied)
            {
                return false;
            }

            int increment = task.TrackProblemNumbers
                ? task.ProblemNumberEntries.Count
                : task.ProgressIncrement;
            if (increment <= 0)
            {
                return false;
            }

            longTask.AdjustProgress(increment);
            task.IsProgressCountApplied = true;
            task.AppliedProgressIncrement = increment;
            return true;
        }

        if (!task.IsProgressCountApplied)
        {
            return false;
        }

        int appliedIncrement = task.AppliedProgressIncrement > 0
            ? task.AppliedProgressIncrement
            : task.ProgressIncrement;
        if (appliedIncrement <= 0)
        {
            return false;
        }

        longTask.AdjustProgress(-appliedIncrement);
        task.IsProgressCountApplied = false;
        task.AppliedProgressIncrement = 0;
        return true;
    }

    private bool SynchronizeCompletedProblemTaskProgress(PlanTask task)
    {
        if (!task.TrackProblemNumbers || !task.IsCompleted)
        {
            return false;
        }

        LongTermTask? longTask = GetLinkedLongTermTask(task);
        if (longTask?.ProgressMode != "Count")
        {
            return false;
        }

        int appliedIncrement = task.IsProgressCountApplied
            ? (task.AppliedProgressIncrement > 0 ? task.AppliedProgressIncrement : task.ProgressIncrement)
            : 0;
        int desiredIncrement = task.ProblemNumberEntries.Count;
        if (desiredIncrement == appliedIncrement)
        {
            return false;
        }

        longTask.AdjustProgress(desiredIncrement - appliedIncrement);
        task.IsProgressCountApplied = desiredIncrement > 0;
        task.AppliedProgressIncrement = desiredIncrement;
        return true;
    }

    private LongTermTask? GetLinkedLongTermTask(PlanTask task)
    {
        return _longTermTasks.FirstOrDefault(item => item.Id == task.LongTermTaskId) ??
            _longTermTasks.FirstOrDefault(item => item.Id == task.RecurringTaskId);
    }

    private void SetFixedWindowSize(double width, double height)
    {
        MinWidth = 0;
        MinHeight = 0;
        MaxWidth = double.PositiveInfinity;
        MaxHeight = double.PositiveInfinity;

        Width = width;
        Height = height;
        MinWidth = width;
        MinHeight = height;
        MaxWidth = width;
        MaxHeight = height;
    }

    private Point GetWindowCenter()
    {
        Rect workArea = SystemParameters.WorkArea;
        double left = double.IsNaN(Left) ? workArea.Left : Left;
        double top = double.IsNaN(Top) ? workArea.Top : Top;
        return new Point(left + (Width / 2), top + (Height / 2));
    }

    private void PositionAtPrimaryBottomRight(Rect workArea)
    {
        const double margin = 16;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Max(workArea.Left, workArea.Right - Width - margin);
        Top = Math.Max(workArea.Top, workArea.Bottom - Height - margin);
    }

    private void PositionWindowAroundCenter(Point center)
    {
        Rect workArea = GetWorkAreaForCenter(center);
        double left = center.X - (Width / 2);
        double top = center.Y - (Height / 2);

        Left = ClampWindowCoordinate(left, workArea.Left, workArea.Right - Width);
        Top = ClampWindowCoordinate(top, workArea.Top, workArea.Bottom - Height);
    }

    private Rect GetWorkAreaForCenter(Point center)
    {
        PresentationSource? source = PresentationSource.FromVisual(this);
        Matrix toDevice = source?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        Matrix fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        Point deviceCenter = toDevice.Transform(center);

        NativePoint nativePoint = new()
        {
            X = (int)Math.Round(deviceCenter.X),
            Y = (int)Math.Round(deviceCenter.Y)
        };
        IntPtr monitor = MonitorFromPoint(nativePoint, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
        {
            return SystemParameters.WorkArea;
        }

        MonitorInfo monitorInfo = new()
        {
            Size = Marshal.SizeOf<MonitorInfo>()
        };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return SystemParameters.WorkArea;
        }

        Point topLeft = fromDevice.Transform(new Point(monitorInfo.WorkArea.Left, monitorInfo.WorkArea.Top));
        Point bottomRight = fromDevice.Transform(new Point(monitorInfo.WorkArea.Right, monitorInfo.WorkArea.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private static double ClampWindowCoordinate(double value, double min, double max)
    {
        if (max < min)
        {
            return min;
        }

        return Math.Clamp(value, min, max);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;

        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;

        public NativeRect MonitorArea;

        public NativeRect WorkArea;

        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;

        public int Top;

        public int Right;

        public int Bottom;
    }

    private void RenderCalendar()
    {
        MonthTitle.Text = _displayMonth.ToString("yyyy年M月", ZhCn);

        DateTime firstDay = _displayMonth;
        int mondayOffset = ((int)firstDay.DayOfWeek + 6) % 7;
        DateTime gridStart = firstDay.AddDays(-mondayOffset);

        List<CalendarDayViewModel> days = new();
        for (int i = 0; i < 42; i++)
        {
            DateTime date = gridStart.AddDays(i);
            bool isCurrentMonth = date.Month == _displayMonth.Month && date.Year == _displayMonth.Year;
            bool isSelected = date.Date == _selectedDate.Date;
            bool isToday = date.Date == _currentBusinessDate.Date;
            bool hasEntry = HasEntry(date);
            string timeText = GetCalendarTimeText(date);
            (string deviceLabel, string deviceToolTip) = GetCalendarDeviceInfo(date);

            days.Add(CreateCalendarDay(
                date,
                isCurrentMonth,
                isSelected,
                isToday,
                hasEntry,
                timeText,
                deviceLabel,
                deviceToolTip));
        }

        CalendarDayItems.ItemsSource = days;
        RenderStatistics();
    }

    private void RenderStatistics()
    {
        DateTime monthStart = new(_displayMonth.Year, _displayMonth.Month, 1);
        int daysInMonth = DateTime.DaysInMonth(monthStart.Year, monthStart.Month);
        int actualMinutes = 0;
        int plannedMinutes = 0;
        int activeDays = 0;
        int recurringScheduled = 0;
        int recurringCompleted = 0;
        int problemRecordCount = 0;
        int correctProblemCount = 0;
        int needsImprovementProblemCount = 0;
        int wrongProblemCount = 0;
        int unmarkedProblemCount = 0;
        List<int> dailyActualMinutes = new(daysInMonth);
        _problemRecordStatistics.Clear();

        for (int day = 1; day <= daysInMonth; day++)
        {
            DailyEntry? entry = GetEntry(monthStart.AddDays(day - 1), create: false);
            int actual = entry?.ActualMinutes ?? 0;
            dailyActualMinutes.Add(actual);
            actualMinutes += actual;

            if (entry == null)
            {
                continue;
            }

            plannedMinutes += GetEffectivePlannedMinutes(entry);
            if (actual > 0)
            {
                activeDays++;
            }

            recurringScheduled += entry.Tasks.Count(task => task.IsRecurringTask && !task.IsSkipped);
            recurringCompleted += entry.Tasks.Count(task => task.IsRecurringTask && task.IsCompleted);

            foreach (PlanTask task in entry.Tasks.Where(task => task.TrackProblemNumbers))
            {
                List<ProblemNumberEntry> problemNumbers = task.ProblemNumberEntries
                    .Where(item => !string.IsNullOrWhiteSpace(item.Value))
                    .ToList();
                if (problemNumbers.Count == 0)
                {
                    continue;
                }

                problemRecordCount += problemNumbers.Count;
                correctProblemCount += problemNumbers.Count(item => item.IsCorrect == true);
                needsImprovementProblemCount += problemNumbers.Count(item => item.IsNeedsImprovement);
                wrongProblemCount += problemNumbers.Count(item => item.IsCorrect == false);
                unmarkedProblemCount += problemNumbers.Count(item => item.IsUnmarked);
                string taskName = string.IsNullOrWhiteSpace(task.Name)
                    ? UNNAMED_TASK_PREFIX
                    : task.Name.Trim();
                _problemRecordStatistics.Add(new ProblemRecordStatistic
                {
                    DateText = monthStart.AddDays(day - 1).ToString("M/d", ZhCn),
                    TaskName = taskName,
                    ProblemNumbersText = string.Join("、", problemNumbers.Select(item => item.StatisticsDisplay))
                });
            }
        }

        StatisticsMonthTitle.Text = monthStart.ToString("yyyy年M月统计", ZhCn);
        StatisticsActualText.Text = FormatDuration(actualMinutes);
        StatisticsPlanText.Text = FormatDuration(plannedMinutes);
        StatisticsActiveDaysText.Text = $"{activeDays} 天";
        StatisticsRecurringText.Text = recurringScheduled == 0
            ? "暂无"
            : $"{recurringCompleted} / {recurringScheduled}";
        StatisticsProblemCountText.Text = problemRecordCount > 0
            ? $"本月 {problemRecordCount} 题 · 对 {correctProblemCount} · 待改 {needsImprovementProblemCount} · 错 {wrongProblemCount}" +
              (unmarkedProblemCount > 0 ? $" · 未标 {unmarkedProblemCount}" : string.Empty)
            : "暂无记录";
        StatisticsProblemEmptyText.Visibility = problemRecordCount > 0
            ? Visibility.Collapsed
            : Visibility.Visible;

        int maximumMinutes = Math.Max(1, dailyActualMinutes.Max());
        _statisticsBars.Clear();
        for (int index = 0; index < dailyActualMinutes.Count; index++)
        {
            int dailyMinutes = dailyActualMinutes[index];
            _statisticsBars.Add(new StatisticsBar
            {
                Label = (index + 1).ToString(CultureInfo.InvariantCulture),
                Value = dailyMinutes > 0 ? FormatCompactDuration(dailyMinutes) : string.Empty,
                Height = dailyMinutes <= 0
                    ? 2
                    : Math.Max(8, Math.Round((double)dailyMinutes / maximumMinutes * 130))
            });
        }
    }

    private void LoadSelectedEntry()
    {
        _isLoadingEntry = true;

        bool addedRecurringTask = EnsureRecurringTasksForDate(_selectedDate);
        DailyEntry entry = GetEntry(_selectedDate, create: false) ?? new DailyEntry();
        NormalizeEntry(entry);

        _selectedTasks.Clear();
        bool planEditable = IsPlanEditable(_selectedDate);
        PlanTaskItems.Tag = _selectedDate.Date == _currentBusinessDate.Date
            ? Visibility.Visible
            : Visibility.Collapsed;
        foreach (PlanTask task in entry.Tasks.Where(task => !task.IsHidden && !task.IsSkipped && !task.IsEmpty))
        {
            task.IsReadOnly = !planEditable;
            task.CanAdjustActualTime = CanAdjustActualTime(_selectedDate);
            _selectedTasks.Add(task);
        }

        SetTotalPlanInputs(GetEffectivePlannedMinutes(entry));
        SelectedDateTitle.Text = _selectedDate.ToString("yyyy年M月d日 dddd", ZhCn);

        AddTaskBtn.IsEnabled = planEditable;
        TotalHoursBox.IsReadOnly = !planEditable;
        TotalMinutesBox.IsReadOnly = !planEditable;
        TotalHoursBox.Opacity = planEditable ? 1 : 0.68;
        TotalMinutesBox.Opacity = planEditable ? 1 : 0.68;

        _isLoadingEntry = false;

        if (addedRecurringTask)
        {
            SaveDailyEntries();
        }
    }

    private int LoadSavedCount()
    {
        string countFilePath = _dataPaths.CountFilePath;
        if (!File.Exists(countFilePath))
        {
            return 0;
        }

        try
        {
            DateTime fileBusinessDate = GetBusinessDate(File.GetLastWriteTime(countFilePath));
            if (fileBusinessDate != _currentBusinessDate)
            {
                return 0;
            }

            string content = File.ReadAllText(countFilePath);
            return int.TryParse(content, out int savedCount) ? savedCount : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void ApplyLegacyCountToCurrentDate(int savedCount)
    {
        if (savedCount <= 0)
        {
            return;
        }

        DailyEntry entry = GetEntry(_currentBusinessDate, create: true)!;
        if (entry.ActualMinutes <= 0)
        {
            entry.ActualMinutes = savedCount;
            MarkDailyEntryRecorded(entry);
            if (entry.Tasks.All(task => task.ActualMinutes <= 0))
            {
                EnsureFreeTask(entry).ActualMinutes = savedCount;
            }
        }
    }

    private void SaveCurrentCount()
    {
        try
        {
            File.WriteAllText(_dataPaths.CountFilePath, _minuteCount.ToString(CultureInfo.InvariantCulture));
        }
        catch
        {
        }
    }

    private void LoadDailyEntries()
    {
        string planFilePath = _dataPaths.PlanFilePath;
        _canInferDailyEntryDeletions = false;
        if (!File.Exists(planFilePath))
        {
            return;
        }

        try
        {
            string content = File.ReadAllText(planFilePath, Encoding.UTF8);
            Dictionary<string, DailyEntry>? savedEntries = JsonSerializer.Deserialize<Dictionary<string, DailyEntry>>(content, JsonOptions);
            if (savedEntries == null)
            {
                return;
            }

            foreach ((string key, DailyEntry? value) in savedEntries)
            {
                if (DateTime.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                    value != null)
                {
                    _dailyEntries[key] = NormalizeEntry(value);
                }
            }

            _canInferDailyEntryDeletions = true;
        }
        catch
        {
            _dailyEntries.Clear();
            _canInferDailyEntryDeletions = false;
        }
    }

    private void SaveDailyEntries()
    {
        try
        {
            Dictionary<string, DailyEntry> entriesToSave = _dailyEntries
                .Where(pair => !IsEntryEmpty(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

            string json = JsonSerializer.Serialize(entriesToSave, JsonOptions);
            File.WriteAllText(_dataPaths.PlanFilePath, json, Encoding.UTF8);
            _canInferDailyEntryDeletions = true;
            ScheduleSynchronizationAfterLocalChange();
        }
        catch
        {
        }
    }

    private void LoadLongTermTasks()
    {
        _hasLongTermTaskSnapshot = false;
        _isLoadingLongTermTasks = true;
        try
        {
            _longTermTasks.Clear();
            string longTaskFilePath = _dataPaths.LongTaskFilePath;
            if (!File.Exists(longTaskFilePath))
            {
                return;
            }

            string content = File.ReadAllText(longTaskFilePath, Encoding.UTF8);
            List<LongTermTask>? savedTasks = JsonSerializer.Deserialize<List<LongTermTask>>(content, JsonOptions);
            if (savedTasks == null)
            {
                return;
            }

            foreach (LongTermTask task in savedTasks)
            {
                task.Normalize();
                if (!task.IsEmpty)
                {
                    _longTermTasks.Add(task);
                }
            }

            _hasLongTermTaskSnapshot = true;
        }
        catch
        {
            _longTermTasks.Clear();
        }
        finally
        {
            _isLoadingLongTermTasks = false;
        }
    }

    private void SaveLongTermTasks()
    {
        if (_isLoadingLongTermTasks)
        {
            return;
        }

        List<LongTermTask> tasksToSave = _longTermTasks
            .Where(task => !task.IsEmpty)
            .ToList();
        if (tasksToSave.Count == 0 &&
            !_hasLongTermTaskSnapshot &&
            !_isApplyingRemoteSync)
        {
            return;
        }

        string path = _dataPaths.LongTaskFilePath;
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(tasksToSave, JsonOptions);
            if (!File.Exists(path) || File.ReadAllText(path, Encoding.UTF8) != json)
            {
                File.WriteAllText(temporaryPath, json, Encoding.UTF8);
                if (File.Exists(path))
                {
                    File.Replace(temporaryPath, path, $"{path}.bak");
                }
                else
                {
                    File.Move(temporaryPath, path);
                }

                if (!_isApplyingRemoteSync)
                {
                    _longTaskLocalRevision++;
                }
            }

            _hasLongTermTaskSnapshot = true;
            ScheduleSynchronizationAfterLocalChange();
        }
        catch (Exception exception)
        {
            _hasLongTermTaskSnapshot = false;
            if (_isApplyingRemoteSync)
            {
                throw;
            }

            ShowAndLogSyncError("同步：长期任务保存失败", "save-long-tasks", null, exception);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch
            {
            }
        }
    }

    private void SaveSelectedEntry()
    {
        if (_isLoadingEntry)
        {
            return;
        }

        string key = GetDateKey(_selectedDate);
        DailyEntry entry = GetEntry(_selectedDate, create: true)!;
        PlanTask? existingHiddenTask = entry.Tasks.FirstOrDefault(task => task.IsHidden);
        List<PlanTask> skippedRecurringTasks = entry.Tasks
            .Where(task => task.IsRecurringTask && task.IsSkipped)
            .ToList();

        List<PlanTask> visibleTasks = _selectedTasks
            .Where(task => !task.IsHidden && !task.IsSkipped && !task.IsEmpty)
            .ToList();
        int visiblePlannedMinutes = visibleTasks.Sum(task => task.PlannedTotalMinutes);
        int totalPlannedMinutes = ReadTotalPlanMinutes();
        if (totalPlannedMinutes <= 0 && visiblePlannedMinutes > 0)
        {
            totalPlannedMinutes = visiblePlannedMinutes;
            SetTotalPlanInputs(totalPlannedMinutes);
        }

        entry.TotalPlannedMinutes = totalPlannedMinutes;
        entry.Tasks = visibleTasks.Concat(skippedRecurringTasks).ToList();
        EnsureHiddenTask(entry, existingHiddenTask);
        entry.Plan = BuildLegacyPlan(entry.Tasks);

        if (IsEntryEmpty(entry))
        {
            _dailyEntries.Remove(key);
        }

        SaveDailyEntries();
    }

    private int ReadTotalPlanMinutes()
    {
        int hours = ParseNonNegativeInteger(TotalHoursBox.Text);
        int minutes = ParseNonNegativeInteger(TotalMinutesBox.Text);
        return (hours * 60) + minutes;
    }

    private void SetTotalPlanInputs(int totalMinutes)
    {
        _isUpdatingTotalPlan = true;
        try
        {
            int safeTotalMinutes = Math.Max(0, totalMinutes);
            int hours = safeTotalMinutes / 60;
            int minutes = safeTotalMinutes % 60;
            TotalHoursBox.Text = hours > 0 ? hours.ToString(CultureInfo.InvariantCulture) : string.Empty;
            TotalMinutesBox.Text = minutes > 0 ? minutes.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }
        finally
        {
            _isUpdatingTotalPlan = false;
        }
    }

    private void NormalizeTotalPlanInputs()
    {
        SetTotalPlanInputs(ReadTotalPlanMinutes());
    }

    private void UpdateTimerInterval()
    {
        if (_minuteTimer == null)
        {
            return;
        }

        double intervalMinutes = INTERVAL_TIME / _speedFactor;
        _minuteTimer.Interval = TimeSpan.FromMinutes(intervalMinutes);
    }

    private void UpdateCounterDisplay()
    {
        string timeText = FormatCounterMinutes(_minuteCount);
        MinuteCounter.Text = timeText;
        ExpandedMinuteCounter.Text = timeText;
    }

    private void SetIndicator(Brush brush)
    {
        CompactIndicator.Background = brush;
        ExpandedIndicator.Background = brush;
    }

    private void RefreshBusinessDateIfNeeded()
    {
        DateTime businessDate = GetBusinessDate(DateTime.Now);
        if (businessDate == _currentBusinessDate)
        {
            return;
        }

        SaveSelectedEntry();
        _currentBusinessDate = businessDate;
        _selectedDate = businessDate;
        _displayMonth = new DateTime(businessDate.Year, businessDate.Month, 1);
        UpdateMinuteCountFromCurrentBusinessDate();
        LoadSelectedEntry();
        RenderCalendar();
        RefreshCurrentTaskDisplay();
    }

    private void UpdateMinuteCountFromCurrentBusinessDate()
    {
        DailyEntry? currentEntry = GetEntry(_currentBusinessDate, create: false);
        _minuteCount = currentEntry?.ActualMinutes ?? 0;
    }

    private void MoveCurrentTask(int delta)
    {
        List<PlanTask> tasks = GetCurrentBusinessTasks();
        if (tasks.Count == 0)
        {
            return;
        }

        _currentTaskIndex = (_currentTaskIndex + delta + tasks.Count) % tasks.Count;
        RefreshCurrentTaskDisplay();
    }

    private void TaskOrderArrow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PlanTask or LongTermTask } button ||
            FindVisualAncestor<ItemsControl>(button) is not ItemsControl list)
        {
            return;
        }

        bool moveUp = Equals(button.Tag, "-1");
        int from = list.Items.IndexOf(button.DataContext);
        int to = from + (moveUp ? -1 : 1);
        if (from >= 0 && to >= 0 && to < list.Items.Count)
        {
            ApplyTaskOrder(list, button.DataContext, list.Items[to], after: !moveUp);
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(element);
             parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is T ancestor)
            {
                return ancestor;
            }
        }

        return null;
    }

    private void ApplyTaskOrder(ItemsControl list, object source, object target, bool after)
    {
        if ((list == LongTaskItems || list == LongTaskFocusItems) &&
            source is LongTermTask longTask && target is LongTermTask longTarget)
        {
            if (MoveTask(_longTermTasks, longTask, longTarget, after))
            {
                SaveLongTermTasks();
            }

            return;
        }

        if (list != PlanTaskItems || _selectedDate.Date != _currentBusinessDate.Date ||
            source is not PlanTask planTask || target is not PlanTask planTarget)
        {
            return;
        }

        PlanTask? activeTask = GetCurrentTask();
        if (!MoveTask(_selectedTasks, planTask, planTarget, after))
        {
            return;
        }

        SaveSelectedEntry();
        int activeIndex = GetCurrentBusinessTasks().FindIndex(task =>
            ReferenceEquals(task, activeTask) ||
            (task.IsFreeTask && activeTask?.IsFreeTask == true));
        _currentTaskIndex = Math.Max(0, activeIndex);
        RefreshCurrentTaskDisplay();
    }

    private static bool MoveTask<T>(ObservableCollection<T> tasks, T source, T target, bool after)
        where T : class
    {
        int from = tasks.IndexOf(source);
        int targetIndex = tasks.IndexOf(target);
        if (from < 0 || targetIndex < 0 || from == targetIndex)
        {
            return false;
        }

        int to = targetIndex + (after ? 1 : 0) - (from < targetIndex ? 1 : 0);
        if (from == to)
        {
            return false;
        }

        tasks.Move(from, to);
        return true;
    }

    private void PlanTaskCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 ||
            _selectedDate.Date != _currentBusinessDate.Date ||
            sender is not Border { DataContext: PlanTask task } ||
            !IsSelectablePlanTask(task) ||
            IsFromButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        List<PlanTask> tasks = GetCurrentBusinessTasks();
        int taskIndex = tasks.FindIndex(candidate => ReferenceEquals(candidate, task));
        if (taskIndex < 0)
        {
            return;
        }

        _currentTaskIndex = taskIndex;
        RefreshCurrentTaskDisplay();
    }

    private void RefreshCurrentTaskDisplay()
    {
        List<PlanTask> tasks = GetCurrentBusinessTasks();
        if (tasks.Count == 0)
        {
            _currentTaskIndex = 0;
            CurrentTaskName.Text = FREE_STUDY_TASK_NAME;
            ExpandedCurrentTaskName.Text = FREE_STUDY_TASK_NAME;
            CurrentTaskState.Text = $"已进行{FormatElapsedDuration(_minuteCount)}";
            CurrentTaskState.Foreground = CompletedBrush;
            TaskUpBtn.IsEnabled = false;
            TaskDownBtn.IsEnabled = false;
            CompleteTaskBtn.IsEnabled = false;
            CompleteTaskBtn.ToolTip = "完成当前周期任务";
            UpdateCurrentTaskHighlight(null);
            return;
        }

        if (_currentTaskIndex >= tasks.Count)
        {
            _currentTaskIndex = tasks.Count - 1;
        }

        PlanTask task = tasks[_currentTaskIndex];
        CurrentTaskName.Text = GetTaskDisplayName(task, _currentTaskIndex);
        ExpandedCurrentTaskName.Text = CurrentTaskName.Text;
        RefreshCurrentTaskState(task);
        TaskUpBtn.IsEnabled = tasks.Count > 1;
        TaskDownBtn.IsEnabled = tasks.Count > 1;
        CompleteTaskBtn.IsEnabled = task.CanCompleteManually;
        CompleteTaskBtn.ToolTip = task.ManualCompleteToolTip;
        UpdateCurrentTaskHighlight(task);
    }

    private void UpdateCurrentTaskHighlight(PlanTask? currentTask)
    {
        bool canHighlight = _selectedDate.Date == _currentBusinessDate.Date;
        foreach (PlanTask selectedTask in _selectedTasks)
        {
            selectedTask.IsCurrentTimerTask = canHighlight && ReferenceEquals(selectedTask, currentTask);
        }
    }

    private void RefreshCurrentTaskState(PlanTask task)
    {
        if (task.IsCompleted)
        {
            CurrentTaskState.Text = "已完成";
            CurrentTaskState.Foreground = CompletedBrush;
            return;
        }

        if (task.IsFreeTask)
        {
            CurrentTaskState.Text = $"已进行{FormatElapsedDuration(task.ActualMinutes)}";
            CurrentTaskState.Foreground = CompletedBrush;
            return;
        }

        int plannedMinutes = task.PlannedTotalMinutes;
        if (plannedMinutes <= 0)
        {
            CurrentTaskState.Text = $"已进行{FormatElapsedDuration(task.ActualMinutes)}";
            CurrentTaskState.Foreground = CompletedBrush;
            return;
        }

        int remainingMinutes = Math.Max(0, plannedMinutes - task.ActualMinutes);
        if (remainingMinutes == 0)
        {
            CurrentTaskState.Text = "已完成";
            CurrentTaskState.Foreground = CompletedBrush;
            return;
        }

        CurrentTaskState.Text = $"剩余 {FormatDuration(remainingMinutes)}";
        CurrentTaskState.Foreground = RemainingBrush;
    }

    private PlanTask? GetCurrentTask()
    {
        List<PlanTask> tasks = GetCurrentBusinessTasks();
        if (tasks.Count == 0)
        {
            return null;
        }

        if (_currentTaskIndex >= tasks.Count)
        {
            _currentTaskIndex = tasks.Count - 1;
        }

        return tasks[_currentTaskIndex];
    }

    private List<PlanTask> GetCurrentBusinessTasks()
    {
        if (EnsureRecurringTasksForDate(_currentBusinessDate))
        {
            SaveDailyEntries();
        }

        DailyEntry? entry = GetEntry(_currentBusinessDate, create: false);
        List<PlanTask> tasks = entry?.Tasks
            .Where(IsSelectablePlanTask)
            .ToList() ?? new List<PlanTask>();

        PlanTask freeTask = entry?.Tasks.FirstOrDefault(task => task.IsFreeTask) ?? CreateFreeTask();
        tasks.Add(freeTask);
        return tasks;
    }

    private PlanTask GetTaskForCurrentTick(DailyEntry entry, PlanTask? activeTask)
    {
        if (activeTask == null || activeTask.IsFreeTask || IsTaskCompleted(activeTask))
        {
            return EnsureFreeTask(entry);
        }

        return activeTask;
    }

    private void SelectCurrentFreeTask()
    {
        List<PlanTask> tasks = GetCurrentBusinessTasks();
        int freeTaskIndex = tasks.FindIndex(task => task.IsFreeTask);
        if (freeTaskIndex >= 0)
        {
            _currentTaskIndex = freeTaskIndex;
        }
    }

    private static bool IsSelectablePlanTask(PlanTask task)
    {
        return !task.IsHidden &&
               !task.IsFreeTask &&
               !task.IsSkipped &&
               !task.IsCompleted &&
               !task.IsEmpty;
    }

    private string GetCalendarTimeText(DateTime date)
    {
        DailyEntry? entry = GetEntry(date, create: false);
        if (entry == null)
        {
            return date.Date == _currentBusinessDate.Date ? "0m" : string.Empty;
        }

        int plannedMinutes = GetPlannedMinutes(entry);
        int displayMinutes;
        if (date.Date > _currentBusinessDate.Date)
        {
            displayMinutes = plannedMinutes;
        }
        else if (date.Date == _currentBusinessDate.Date)
        {
            return entry.ActualMinutes > 0 ? FormatCompactDuration(entry.ActualMinutes) : "0m";
        }
        else
        {
            displayMinutes = entry.ActualMinutes > 0 ? entry.ActualMinutes : plannedMinutes;
        }

        return FormatCompactDuration(displayMinutes);
    }

    private (string Label, string ToolTip) GetCalendarDeviceInfo(DateTime date)
    {
        DailyEntry? entry = GetEntry(date, create: false);
        if (entry?.RecordedDeviceIds is not { Count: > 0 })
        {
            return (string.Empty, string.Empty);
        }

        List<string> deviceNames = entry.RecordedDeviceIds
            .Where(deviceId => !string.IsNullOrWhiteSpace(deviceId))
            .Distinct(StringComparer.Ordinal)
            .Select(deviceId => _syncCoordinator?.ResolveDeviceName(deviceId) ??
                                (deviceId.Length <= 2 ? deviceId : deviceId[..2]))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (deviceNames.Count == 0)
        {
            return (string.Empty, string.Empty);
        }

        string label = deviceNames.Count <= 2
            ? string.Join("·", deviceNames)
            : $"{deviceNames[0]}+{deviceNames.Count - 1}";
        return (label, $"记录设备：{string.Join("、", deviceNames)}");
    }

    private DailyEntry? GetEntry(DateTime date, bool create)
    {
        string key = GetDateKey(date);
        if (_dailyEntries.TryGetValue(key, out DailyEntry? entry))
        {
            return entry;
        }

        if (!create)
        {
            return null;
        }

        entry = new DailyEntry();
        _dailyEntries[key] = entry;
        return entry;
    }

    private void MarkDailyEntryRecorded(DailyEntry entry)
    {
        if (_deviceIdentity == null)
        {
            return;
        }

        entry.RecordedDeviceIds ??= new List<string>();
        if (!entry.RecordedDeviceIds.Contains(_deviceIdentity.DeviceId, StringComparer.Ordinal))
        {
            entry.RecordedDeviceIds.Add(_deviceIdentity.DeviceId);
        }
    }

    private bool EnsureRecurringTasksForDate(DateTime date)
    {
        DateTime targetDate = date.Date;
        List<LongTermTask> allRecurringTemplates = _longTermTasks
            .Where(task => task.IsRecurringTask &&
                           !string.IsNullOrWhiteSpace(task.Name))
            .ToList();

        DailyEntry? existingEntry = GetEntry(targetDate, create: false);
        bool changed = false;
        if (existingEntry != null)
        {
            DailyEntry entryToSynchronize = NormalizeEntry(existingEntry);
            foreach (PlanTask existingTask in entryToSynchronize.Tasks.Where(task => task.IsRecurringTask))
            {
                LongTermTask? template = allRecurringTemplates
                    .FirstOrDefault(item => item.Id == existingTask.RecurringTaskId);
                if (template != null)
                {
                    if (!string.Equals(existingTask.Name, template.Name.Trim(), StringComparison.Ordinal))
                    {
                        existingTask.Name = template.Name.Trim();
                        changed = true;
                    }

                    int previousPlannedMinutes = existingTask.PlannedTotalMinutes;
                    string previousTimerMode = existingTask.TimerMode;
                    int previousIncrement = existingTask.ProgressIncrement;
                    string previousLongTermTaskId = existingTask.LongTermTaskId;
                    string previousRecurringTaskId = existingTask.RecurringTaskId;
                    bool previousProblemTracking = existingTask.TrackProblemNumbers;
                    ApplyLongTermTaskSettings(existingTask, template);
                    changed |= previousPlannedMinutes != existingTask.PlannedTotalMinutes ||
                               previousTimerMode != existingTask.TimerMode ||
                               previousIncrement != existingTask.ProgressIncrement ||
                               previousLongTermTaskId != existingTask.LongTermTaskId ||
                               previousRecurringTaskId != existingTask.RecurringTaskId ||
                               previousProblemTracking != existingTask.TrackProblemNumbers;
                }
            }

            if (changed)
            {
                entryToSynchronize.Plan = BuildLegacyPlan(entryToSynchronize.Tasks);
            }
        }

        if (targetDate < _currentBusinessDate.Date)
        {
            return changed;
        }

        List<LongTermTask> scheduledTemplates = allRecurringTemplates
            .Where(task => task.OccursOn(targetDate))
            .ToList();
        if (scheduledTemplates.Count == 0)
        {
            return changed;
        }

        DailyEntry entry = existingEntry == null
            ? NormalizeEntry(GetEntry(targetDate, create: true)!)
            : NormalizeEntry(existingEntry);
        foreach (LongTermTask template in scheduledTemplates)
        {
            PlanTask? existingTask = entry.Tasks.FirstOrDefault(task => task.RecurringTaskId == template.Id);
            if (existingTask != null)
            {
                continue;
            }

            entry.Tasks.Add(CreatePlanTaskFromLongTerm(template));
            changed = true;
        }

        if (changed)
        {
            entry.Plan = BuildLegacyPlan(entry.Tasks);
        }

        return changed;
    }

    private bool HasEntry(DateTime date)
    {
        DailyEntry? entry = GetEntry(date, create: false);
        return entry != null &&
               (entry.ActualMinutes > 0 ||
                entry.Tasks.Any(task => !task.IsHidden &&
                                        !task.IsFreeTask &&
                                        !task.IsSkipped &&
                                        (task.ActualMinutes > 0 || task.IsCompleted)));
    }

    private bool IsPlanEditable(DateTime date)
    {
        return date.Date >= _currentBusinessDate.Date;
    }

    private bool CanAdjustActualTime(DateTime date)
    {
        return date.Date <= _currentBusinessDate.Date;
    }

    private static CalendarDayViewModel CreateCalendarDay(
        DateTime date,
        bool isCurrentMonth,
        bool isSelected,
        bool isToday,
        bool hasEntry,
        string timeText,
        string deviceLabel,
        string deviceToolTip)
    {
        Visibility timeVisibility = string.IsNullOrWhiteSpace(timeText) ? Visibility.Collapsed : Visibility.Visible;

        if (isSelected)
        {
            return new CalendarDayViewModel
            {
                Date = date.Date,
                DayText = date.Day.ToString(CultureInfo.InvariantCulture),
                TimeText = timeText,
                TimeVisibility = timeVisibility,
                DeviceLabel = deviceLabel,
                DeviceToolTip = deviceToolTip,
                Background = CalendarSelectedBackground,
                BorderBrush = CalendarSelectedBorder,
                Foreground = CalendarSelectedText,
                TimeForeground = CalendarSelectedText,
                FontWeight = FontWeights.Bold,
                DotBrush = CalendarSelectedDot,
                DotVisibility = hasEntry ? Visibility.Visible : Visibility.Collapsed
            };
        }

        if (isToday)
        {
            return new CalendarDayViewModel
            {
                Date = date.Date,
                DayText = date.Day.ToString(CultureInfo.InvariantCulture),
                TimeText = timeText,
                TimeVisibility = timeVisibility,
                DeviceLabel = deviceLabel,
                DeviceToolTip = deviceToolTip,
                Background = CalendarTodayBackground,
                BorderBrush = CalendarAccentBorder,
                Foreground = CalendarNormalText,
                TimeForeground = CalendarEntryText,
                FontWeight = FontWeights.SemiBold,
                DotBrush = CalendarEntryDot,
                DotVisibility = hasEntry ? Visibility.Visible : Visibility.Collapsed
            };
        }

        return new CalendarDayViewModel
        {
            Date = date.Date,
            DayText = date.Day.ToString(CultureInfo.InvariantCulture),
            TimeText = timeText,
            TimeVisibility = timeVisibility,
            DeviceLabel = deviceLabel,
            DeviceToolTip = deviceToolTip,
            Background = isCurrentMonth ? CalendarNormalBackground : CalendarMutedBackground,
            BorderBrush = isCurrentMonth ? CalendarNormalBorder : CalendarMutedBorder,
            Foreground = isCurrentMonth ? CalendarNormalText : CalendarMutedText,
            TimeForeground = CalendarEntryText,
            FontWeight = FontWeights.Normal,
            DotBrush = CalendarEntryDot,
            DotVisibility = hasEntry ? Visibility.Visible : Visibility.Collapsed
        };
    }

    private static DailyEntry NormalizeEntry(DailyEntry entry)
    {
        entry.Tasks ??= new List<PlanTask>();
        entry.RecordedDeviceIds = (entry.RecordedDeviceIds ?? new List<string>())
            .Where(deviceId => !string.IsNullOrWhiteSpace(deviceId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (PlanTask task in entry.Tasks)
        {
            task.Normalize();
        }

        if (entry.Tasks.Count == 0 && !string.IsNullOrWhiteSpace(entry.Plan))
        {
            string[] legacyLines = entry.Plan
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (string legacyLine in legacyLines)
            {
                entry.Tasks.Add(CreateTaskFromLegacyLine(legacyLine));
            }
        }

        if (entry.TotalPlannedMinutes <= 0)
        {
            entry.TotalPlannedMinutes = entry.Tasks
                .Where(task => !task.IsHidden && !task.IsFreeTask)
                .Sum(task => task.PlannedTotalMinutes);
        }

        MoveHiddenAndUnassignedActualMinutesToFreeTask(entry);
        EnsureHiddenTask(entry, entry.Tasks.FirstOrDefault(task => task.IsHidden));
        entry.Summary ??= string.Empty;
        entry.Plan ??= string.Empty;
        return entry;
    }

    private static bool IsEntryEmpty(DailyEntry entry)
    {
        return entry.ActualMinutes <= 0 &&
               entry.TotalPlannedMinutes <= 0 &&
               entry.Tasks.All(task => task.IsEmpty);
    }

    private static string BuildLegacyPlan(IEnumerable<PlanTask> tasks)
    {
        return string.Join(
            Environment.NewLine,
            tasks.Where(task => !task.IsHidden && !task.IsFreeTask).Select((task, index) =>
                string.IsNullOrWhiteSpace(task.PlannedText)
                    ? GetTaskDisplayName(task, index)
                    : $"{GetTaskDisplayName(task, index)} {task.PlannedText.Trim()}"));
    }

    private static PlanTask CreateTaskFromLegacyLine(string legacyLine)
    {
        string trimmedLine = legacyLine.Trim();
        int splitIndex = trimmedLine.LastIndexOf(' ');
        if (splitIndex > 0)
        {
            string possibleDuration = trimmedLine[(splitIndex + 1)..];
            if (ParsePlannedMinutes(possibleDuration) > 0)
            {
                return new PlanTask
                {
                    Name = trimmedLine[..splitIndex],
                    PlannedText = possibleDuration
                };
            }
        }

        return new PlanTask
        {
            Name = trimmedLine
        };
    }

    private static int GetPlannedMinutes(DailyEntry entry)
    {
        return GetEffectivePlannedMinutes(entry);
    }

    private static int GetEffectivePlannedMinutes(DailyEntry entry)
    {
        return entry.TotalPlannedMinutes > 0
            ? entry.TotalPlannedMinutes
            : GetVisiblePlannedMinutes(entry);
    }

    private static int GetVisiblePlannedMinutes(DailyEntry entry)
    {
        return entry.Tasks
            .Where(task => !task.IsHidden && !task.IsFreeTask)
            .Sum(task => task.PlannedTotalMinutes);
    }

    private static void MoveHiddenAndUnassignedActualMinutesToFreeTask(DailyEntry entry)
    {
        int hiddenActualMinutes = entry.Tasks
            .Where(task => task.IsHidden)
            .Sum(task => task.ActualMinutes);
        if (hiddenActualMinutes > 0)
        {
            EnsureFreeTask(entry).ActualMinutes += hiddenActualMinutes;
            foreach (PlanTask hiddenTask in entry.Tasks.Where(task => task.IsHidden))
            {
                hiddenTask.ActualMinutes = 0;
            }
        }

        int assignedActualMinutes = entry.Tasks
            .Where(task => !task.IsHidden)
            .Sum(task => task.ActualMinutes);
        int unassignedActualMinutes = Math.Max(0, entry.ActualMinutes - assignedActualMinutes);
        if (unassignedActualMinutes > 0)
        {
            EnsureFreeTask(entry).ActualMinutes += unassignedActualMinutes;
        }
    }

    private static PlanTask EnsureFreeTask(DailyEntry entry)
    {
        entry.Tasks ??= new List<PlanTask>();
        PlanTask? freeTask = entry.Tasks.FirstOrDefault(task => task.IsFreeTask);
        if (freeTask == null)
        {
            freeTask = CreateFreeTask();
            entry.Tasks.Add(freeTask);
        }

        freeTask.NormalizeFreeTask(FREE_STUDY_TASK_NAME);
        return freeTask;
    }

    private static PlanTask CreateFreeTask()
    {
        PlanTask freeTask = new()
        {
            IsFreeTask = true
        };
        freeTask.NormalizeFreeTask(FREE_STUDY_TASK_NAME);
        return freeTask;
    }

    private static void EnsureHiddenTask(DailyEntry entry, PlanTask? existingHiddenTask)
    {
        entry.Tasks.RemoveAll(task => task.IsHidden);

        int hiddenMinutes = Math.Max(0, entry.TotalPlannedMinutes - GetVisiblePlannedMinutes(entry));
        if (hiddenMinutes <= 0)
        {
            return;
        }

        PlanTask hiddenTask = new()
        {
            IsHidden = true,
            ActualMinutes = 0
        };
        hiddenTask.PlannedHours = hiddenMinutes / 60;
        hiddenTask.PlannedMinutes = hiddenMinutes % 60;
        entry.Tasks.Add(hiddenTask);
    }

    private static bool IsTaskCompleted(PlanTask? task)
    {
        return task != null &&
               !task.IsHidden &&
               !task.IsFreeTask &&
               task.IsCompleted;
    }

    internal static int ParsePlannedMinutes(string input)
    {
        string text = input.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        if (TryParseChineseDuration(text, out int chineseMinutes))
        {
            return chineseMinutes;
        }

        if (text.EndsWith('m') &&
            double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes))
        {
            return Math.Max(0, (int)Math.Round(minutes));
        }

        if (text.EndsWith('h') &&
            double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hoursWithSuffix))
        {
            return Math.Max(0, (int)Math.Round(hoursWithSuffix * 60));
        }

        if (text.Contains(':'))
        {
            string[] parts = text.Split(':', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hoursPart) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutesPart))
            {
                return Math.Max(0, (hoursPart * 60) + minutesPart);
            }
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double hours))
        {
            return Math.Max(0, (int)Math.Round(hours * 60));
        }

        return 0;
    }

    private static int ParseNonNegativeInteger(string input)
    {
        string text = new(input.Where(char.IsDigit).ToArray());
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedValue)
            ? Math.Max(0, parsedValue)
            : 0;
    }

    private static string NormalizeDurationText(string input)
    {
        int minutes = ParsePlannedMinutes(input);
        return minutes > 0 ? FormatDuration(minutes) : input.Trim();
    }

    private static bool TryParseChineseDuration(string text, out int minutes)
    {
        minutes = 0;
        bool parsedAny = false;
        string remainingText = text.Replace(" ", string.Empty, StringComparison.Ordinal);

        int hourMarker = remainingText.IndexOf("小时", StringComparison.Ordinal);
        if (hourMarker >= 0)
        {
            string hourText = remainingText[..hourMarker];
            if (!double.TryParse(hourText, NumberStyles.Float, CultureInfo.InvariantCulture, out double hours))
            {
                return false;
            }

            minutes += Math.Max(0, (int)Math.Round(hours * 60));
            parsedAny = true;
            remainingText = remainingText[(hourMarker + 2)..];
        }

        int minuteMarker = remainingText.IndexOf("分钟", StringComparison.Ordinal);
        if (minuteMarker >= 0)
        {
            string minuteText = remainingText[..minuteMarker];
            if (!double.TryParse(minuteText, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedMinutes))
            {
                return false;
            }

            minutes += Math.Max(0, (int)Math.Round(parsedMinutes));
            parsedAny = true;
        }

        return parsedAny;
    }

    private static string FormatCounterMinutes(int minutes)
    {
        int hours = Math.Max(0, minutes) / 60;
        int remainingMinutes = Math.Max(0, minutes) % 60;
        return $"{hours:00}:{remainingMinutes:00}";
    }

    private static string FormatElapsedDuration(int minutes)
    {
        return minutes > 0 ? FormatDuration(minutes) : "0分钟";
    }

    private static string GetTaskDisplayName(PlanTask task, int index)
    {
        string taskName = task.Name.Trim();
        return string.IsNullOrWhiteSpace(taskName)
            ? $"{UNNAMED_TASK_PREFIX}{index + 1:00}"
            : taskName;
    }

    internal static string FormatCompactDuration(int minutes)
    {
        if (minutes <= 0)
        {
            return string.Empty;
        }

        int hours = minutes / 60;
        int remainingMinutes = minutes % 60;
        if (hours > 0 && remainingMinutes > 0)
        {
            return $"{hours}h{remainingMinutes}m";
        }

        if (hours > 0)
        {
            return $"{hours}h";
        }

        return $"{remainingMinutes}m";
    }

    internal static string FormatDuration(int minutes)
    {
        if (minutes <= 0)
        {
            return string.Empty;
        }

        int hours = minutes / 60;
        int remainingMinutes = minutes % 60;
        if (hours > 0 && remainingMinutes > 0)
        {
            return $"{hours}小时{remainingMinutes}分钟";
        }

        if (hours > 0)
        {
            return $"{hours}小时";
        }

        return $"{remainingMinutes}分钟";
    }

    private static DateTime GetBusinessDate(DateTime now)
    {
        DateTime date = now.Date;
        return now.TimeOfDay < DailyRefreshTime ? date.AddDays(-1) : date;
    }

    private static string GetDateKey(DateTime date)
    {
        return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool IsFromInteractiveElement(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ButtonBase or TextBoxBase)
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private static bool IsFromButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private static Brush CreateBrush(string color)
    {
        SolidColorBrush brush = new((Color)ColorConverter.ConvertFromString(color)!);
        brush.Freeze();
        return brush;
    }
}

public sealed class DailyEntry
{
    public string Plan { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public int TotalPlannedMinutes { get; set; }

    public int ActualMinutes { get; set; }

    public List<PlanTask> Tasks { get; set; } = new();

    public List<string> RecordedDeviceIds { get; set; } = new();
}

public sealed class LongTermTask : INotifyPropertyChanged
{
    private const int CurrentSchemaVersion = 4;
    private const int TimerModeSchemaVersion = 3;
    private const string ProgressTaskType = "Progress";
    private const string RecurringTaskType = "Recurring";
    private const string PercentProgressMode = "Percent";
    private const string CountProgressMode = "Count";
    private const string ChildProgressMode = "Children";
    private const string CountdownTimerMode = "Countdown";
    private const string CountUpTimerMode = "CountUp";
    private const int AllWeekdaysMask = 127;

    private string _id = string.Empty;
    private string _name = string.Empty;
    private string _note = string.Empty;
    private string _taskType = ProgressTaskType;
    private string _progressMode = PercentProgressMode;
    private string _timerMode = CountdownTimerMode;
    private string _progressUnit = "题";
    private int _currentValue;
    private int _targetValue;
    private int _completionIncrement = 1;
    private int _defaultPlannedHours;
    private int _defaultPlannedMinutes;
    private int _weekdayMask = AllWeekdaysMask;
    private bool _trackProblemNumbers;
    private ObservableCollection<LongTermSubTask> _subTasks = new();
    private bool _isNoteEditing;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int SchemaVersion { get; set; }

    [JsonPropertyName("Progress")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyProgress { get; set; }

    public string Id
    {
        get => _id;
        set => _id = value ?? string.Empty;
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value ?? string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CanAddToToday));
        }
    }

    public string Note
    {
        get => _note;
        set
        {
            if (_note == value)
            {
                return;
            }

            _note = value ?? string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public string TaskType
    {
        get => _taskType;
        set
        {
            string nextValue = value == RecurringTaskType ? RecurringTaskType : ProgressTaskType;
            if (_taskType == nextValue)
            {
                return;
            }

            _taskType = nextValue;
            if (_taskType == RecurringTaskType && _weekdayMask == 0)
            {
                _weekdayMask = AllWeekdaysMask;
            }

            NotifyTaskTypeChanged();
        }
    }

    public string TimerMode
    {
        get => _timerMode;
        set
        {
            string nextValue = value == CountUpTimerMode ? CountUpTimerMode : CountdownTimerMode;
            if (_timerMode == nextValue)
            {
                return;
            }

            _timerMode = nextValue;
            NotifyTimerModeChanged();
        }
    }

    public bool TrackProblemNumbers
    {
        get => _trackProblemNumbers;
        set
        {
            if (_trackProblemNumbers == value)
            {
                return;
            }

            _trackProblemNumbers = value;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<LongTermSubTask> SubTasks
    {
        get => _subTasks;
        set => _subTasks = value ?? new ObservableCollection<LongTermSubTask>();
    }

    public string ProgressMode
    {
        get => _progressMode;
        set
        {
            string nextValue = value switch
            {
                CountProgressMode => CountProgressMode,
                ChildProgressMode => ChildProgressMode,
                _ => PercentProgressMode
            };
            if (_progressMode == nextValue)
            {
                return;
            }

            _progressMode = nextValue;
            if (_progressMode == PercentProgressMode)
            {
                _targetValue = 100;
                _currentValue = Math.Clamp(_currentValue, 0, 100);
            }
            else if (_targetValue <= 0)
            {
                _targetValue = 1;
            }

            NotifyProgressPresentationChanged();
        }
    }

    public string ProgressUnit
    {
        get => _progressUnit;
        set
        {
            string nextValue = string.IsNullOrWhiteSpace(value) ? "题" : value.Trim();
            if (_progressUnit == nextValue)
            {
                return;
            }

            _progressUnit = nextValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressDisplay));
        }
    }

    public int CurrentValue
    {
        get => _currentValue;
        set
        {
            int nextValue = Math.Max(0, value);
            if (ProgressMode == PercentProgressMode)
            {
                nextValue = Math.Min(nextValue, 100);
            }

            if (_currentValue == nextValue)
            {
                return;
            }

            _currentValue = nextValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentValueText));
            OnPropertyChanged(nameof(ProgressDisplay));
        }
    }

    public int CompletionIncrement
    {
        get => _completionIncrement;
        set
        {
            int nextValue = Math.Max(1, value);
            if (_completionIncrement == nextValue)
            {
                return;
            }

            _completionIncrement = nextValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CompletionIncrementText));
        }
    }

    public int TargetValue
    {
        get => _targetValue;
        set
        {
            int nextValue = ProgressMode == PercentProgressMode ? 100 : Math.Max(1, value);
            if (_targetValue == nextValue)
            {
                return;
            }

            _targetValue = nextValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TargetValueText));
            OnPropertyChanged(nameof(ProgressDisplay));
        }
    }

    public int DefaultPlannedHours
    {
        get => _defaultPlannedHours;
        set => SetDefaultPlannedTime(value, _defaultPlannedMinutes);
    }

    public int DefaultPlannedMinutes
    {
        get => _defaultPlannedMinutes;
        set => SetDefaultPlannedTime(_defaultPlannedHours, value);
    }

    public int WeekdayMask
    {
        get => _weekdayMask;
        set
        {
            int nextValue = Math.Clamp(value, 0, AllWeekdaysMask);
            if (_weekdayMask == nextValue)
            {
                return;
            }

            _weekdayMask = nextValue;
            NotifyWeekdaysChanged();
        }
    }

    [JsonIgnore]
    public string CurrentValueText
    {
        get => CurrentValue.ToString(CultureInfo.InvariantCulture);
        set => CurrentValue = ParseNonNegativeInt(KeepDigits(value));
    }

    [JsonIgnore]
    public string CompletionIncrementText
    {
        get => CompletionIncrement.ToString(CultureInfo.InvariantCulture);
        set => CompletionIncrement = Math.Max(1, ParseNonNegativeInt(KeepDigits(value)));
    }

    [JsonIgnore]
    public string TargetValueText
    {
        get => TargetValue.ToString(CultureInfo.InvariantCulture);
        set => TargetValue = ParseNonNegativeInt(KeepDigits(value));
    }

    [JsonIgnore]
    public string DefaultPlannedHoursText
    {
        get => DefaultPlannedHours > 0 ? DefaultPlannedHours.ToString(CultureInfo.InvariantCulture) : string.Empty;
        set => DefaultPlannedHours = ParseNonNegativeInt(KeepDigits(value));
    }

    [JsonIgnore]
    public string DefaultPlannedMinutesText
    {
        get => DefaultPlannedMinutes > 0 ? DefaultPlannedMinutes.ToString(CultureInfo.InvariantCulture) : string.Empty;
        set => DefaultPlannedMinutes = ParseNonNegativeInt(KeepDigits(value));
    }

    [JsonIgnore]
    public int DefaultPlannedTotalMinutes => (DefaultPlannedHours * 60) + DefaultPlannedMinutes;

    [JsonIgnore]
    public string DefaultCountdownDisplay => MainWindow.FormatDuration(DefaultPlannedTotalMinutes);

    [JsonIgnore]
    public bool IsManualTask => TaskType == ProgressTaskType;

    [JsonIgnore]
    public bool IsRecurringTask => TaskType == RecurringTaskType;

    [JsonIgnore]
    public bool IsCountUpTimer => TimerMode == CountUpTimerMode;

    [JsonIgnore]
    public bool IsCountdownTimer => TimerMode == CountdownTimerMode;

    [JsonIgnore]
    public Visibility ProgressSettingsVisibility => Visibility.Visible;

    [JsonIgnore]
    public Visibility RecurringSettingsVisibility => IsRecurringTask ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility CountProgressVisibility => ProgressMode == CountProgressMode ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility PercentProgressVisibility => ProgressMode == PercentProgressMode ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility ChildProgressVisibility => ProgressMode == ChildProgressMode ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility RootProgressAdjustmentVisibility => ProgressMode == ChildProgressMode
        ? Visibility.Collapsed
        : Visibility.Visible;

    [JsonIgnore]
    public Visibility CountdownSettingsVisibility => IsCountdownTimer ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility CountUpHelpVisibility => IsCountUpTimer ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public string ProgressDisplay
    {
        get
        {
            if (ProgressMode == ChildProgressMode)
            {
                return SubTasks.Count == 0 ? "暂无子项目" : $"{SubTasks.Count} 项";
            }

            string progress = ProgressMode == PercentProgressMode
                ? $"{CurrentValue}%"
                : $"{CurrentValue}{ProgressUnit}";
            return IsRecurringTask ? $"{progress} · {WeekdaySummary}" : progress;
        }
    }

    [JsonIgnore]
    public string WeekdaySummary
    {
        get
        {
            if (WeekdayMask == AllWeekdaysMask)
            {
                return "每天";
            }

            string weekdays = string.Concat(
                IsMonday ? "一" : string.Empty,
                IsTuesday ? "二" : string.Empty,
                IsWednesday ? "三" : string.Empty,
                IsThursday ? "四" : string.Empty,
                IsFriday ? "五" : string.Empty,
                IsSaturday ? "六" : string.Empty,
                IsSunday ? "日" : string.Empty);
            return string.IsNullOrEmpty(weekdays) ? "未安排" : $"每周 {weekdays}";
        }
    }

    [JsonIgnore]
    public bool IsMonday { get => HasWeekday(1); set => SetWeekday(1, value); }

    [JsonIgnore]
    public bool IsTuesday { get => HasWeekday(2); set => SetWeekday(2, value); }

    [JsonIgnore]
    public bool IsWednesday { get => HasWeekday(4); set => SetWeekday(4, value); }

    [JsonIgnore]
    public bool IsThursday { get => HasWeekday(8); set => SetWeekday(8, value); }

    [JsonIgnore]
    public bool IsFriday { get => HasWeekday(16); set => SetWeekday(16, value); }

    [JsonIgnore]
    public bool IsSaturday { get => HasWeekday(32); set => SetWeekday(32, value); }

    [JsonIgnore]
    public bool IsSunday { get => HasWeekday(64); set => SetWeekday(64, value); }

    [JsonIgnore]
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Name) &&
        string.IsNullOrWhiteSpace(Note) &&
        SubTasks.All(subTask => subTask.IsEmpty);

    [JsonIgnore]
    public bool CanAddToToday => !string.IsNullOrWhiteSpace(Name);

    [JsonIgnore]
    public bool IsNoteReadOnly => !_isNoteEditing;

    public static LongTermTask CreateLongTermTask()
    {
        return new LongTermTask
        {
            SchemaVersion = CurrentSchemaVersion,
            Id = Guid.NewGuid().ToString("N"),
            TaskType = ProgressTaskType,
            ProgressMode = PercentProgressMode,
            TimerMode = CountUpTimerMode,
            TargetValue = 100,
            CompletionIncrement = 1,
            ProgressUnit = "题",
            WeekdayMask = AllWeekdaysMask
        };
    }

    public void Normalize()
    {
        bool isOriginalLegacyTask = SchemaVersion < 2;
        bool needsTimerModeMigration = SchemaVersion < TimerModeSchemaVersion;
        Name ??= string.Empty;
        Note ??= string.Empty;
        SubTasks ??= new ObservableCollection<LongTermSubTask>();

        if (isOriginalLegacyTask)
        {
            _taskType = ProgressTaskType;
            _progressMode = PercentProgressMode;
            _targetValue = 100;
            _currentValue = Math.Clamp(LegacyProgress ?? _currentValue, 0, 100);
            _progressUnit = "题";
            _weekdayMask = AllWeekdaysMask;
        }

        if (string.IsNullOrWhiteSpace(Id))
        {
            Id = Guid.NewGuid().ToString("N");
        }

        TaskType = TaskType;
        ProgressMode = ProgressMode;
        TimerMode = needsTimerModeMigration
            ? (IsRecurringTask ? CountUpTimerMode : CountdownTimerMode)
            : TimerMode;
        if (ProgressMode == PercentProgressMode)
        {
            TargetValue = 100;
        }
        else if (TargetValue <= 0)
        {
            TargetValue = 1;
        }

        CurrentValue = CurrentValue;
        CompletionIncrement = CompletionIncrement;
        ProgressUnit = ProgressUnit;
        SetDefaultPlannedTime(DefaultPlannedHours, DefaultPlannedMinutes);
        if (IsRecurringTask && WeekdayMask == 0)
        {
            WeekdayMask = AllWeekdaysMask;
        }

        foreach (LongTermSubTask subTask in SubTasks)
        {
            subTask.Normalize();
        }

        for (int index = SubTasks.Count - 1; index >= 0; index--)
        {
            if (SubTasks[index].IsEmpty)
            {
                SubTasks.RemoveAt(index);
            }
        }

        LegacyProgress = null;
        SchemaVersion = CurrentSchemaVersion;
        EndNoteEdit();
        NotifyTaskTypeChanged();
        NotifyProgressPresentationChanged();
        NotifyTimerModeChanged();
        NotifyWeekdaysChanged();
    }

    public void NormalizeProgress()
    {
        Normalize();
    }

    public void AdjustProgress(int delta)
    {
        CurrentValue += delta;
    }

    public LongTermSubTask AddSubTask()
    {
        LongTermSubTask subTask = LongTermSubTask.Create();
        SubTasks.Add(subTask);
        NotifySubTasksChanged();
        return subTask;
    }

    public bool RemoveSubTask(LongTermSubTask subTask)
    {
        if (!SubTasks.Remove(subTask))
        {
            return false;
        }

        NotifySubTasksChanged();
        return true;
    }

    public void NotifySubTasksChanged()
    {
        OnPropertyChanged(nameof(SubTasks));
        OnPropertyChanged(nameof(ProgressDisplay));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public bool OccursOn(DateTime date)
    {
        int weekdayBit = date.DayOfWeek switch
        {
            DayOfWeek.Monday => 1,
            DayOfWeek.Tuesday => 2,
            DayOfWeek.Wednesday => 4,
            DayOfWeek.Thursday => 8,
            DayOfWeek.Friday => 16,
            DayOfWeek.Saturday => 32,
            _ => 64
        };
        return (WeekdayMask & weekdayBit) != 0;
    }

    public void BeginNoteEdit()
    {
        if (_isNoteEditing)
        {
            return;
        }

        _isNoteEditing = true;
        OnPropertyChanged(nameof(IsNoteReadOnly));
    }

    public void EndNoteEdit()
    {
        if (!_isNoteEditing)
        {
            return;
        }

        _isNoteEditing = false;
        OnPropertyChanged(nameof(IsNoteReadOnly));
    }

    private bool HasWeekday(int weekdayBit)
    {
        return (WeekdayMask & weekdayBit) != 0;
    }

    private void SetWeekday(int weekdayBit, bool isEnabled)
    {
        WeekdayMask = isEnabled ? WeekdayMask | weekdayBit : WeekdayMask & ~weekdayBit;
    }

    private void SetDefaultPlannedTime(int hours, int minutes)
    {
        int totalMinutes = (Math.Max(0, hours) * 60) + Math.Max(0, minutes);
        int nextHours = totalMinutes / 60;
        int nextMinutes = totalMinutes % 60;
        if (_defaultPlannedHours == nextHours && _defaultPlannedMinutes == nextMinutes)
        {
            return;
        }

        _defaultPlannedHours = nextHours;
        _defaultPlannedMinutes = nextMinutes;
        OnPropertyChanged(nameof(DefaultPlannedHours));
        OnPropertyChanged(nameof(DefaultPlannedMinutes));
        OnPropertyChanged(nameof(DefaultPlannedHoursText));
        OnPropertyChanged(nameof(DefaultPlannedMinutesText));
        OnPropertyChanged(nameof(DefaultPlannedTotalMinutes));
        OnPropertyChanged(nameof(DefaultCountdownDisplay));
        OnPropertyChanged(nameof(CanAddToToday));
    }

    private void NotifyTaskTypeChanged()
    {
        OnPropertyChanged(nameof(TaskType));
        OnPropertyChanged(nameof(IsManualTask));
        OnPropertyChanged(nameof(IsRecurringTask));
        OnPropertyChanged(nameof(ProgressSettingsVisibility));
        OnPropertyChanged(nameof(RecurringSettingsVisibility));
        OnPropertyChanged(nameof(CanAddToToday));
        OnPropertyChanged(nameof(ProgressDisplay));
    }

    private void NotifyTimerModeChanged()
    {
        OnPropertyChanged(nameof(TimerMode));
        OnPropertyChanged(nameof(IsCountUpTimer));
        OnPropertyChanged(nameof(IsCountdownTimer));
        OnPropertyChanged(nameof(CountdownSettingsVisibility));
        OnPropertyChanged(nameof(CountUpHelpVisibility));
    }

    private void NotifyProgressPresentationChanged()
    {
        OnPropertyChanged(nameof(ProgressMode));
        OnPropertyChanged(nameof(CountProgressVisibility));
        OnPropertyChanged(nameof(PercentProgressVisibility));
        OnPropertyChanged(nameof(ChildProgressVisibility));
        OnPropertyChanged(nameof(RootProgressAdjustmentVisibility));
        OnPropertyChanged(nameof(CurrentValue));
        OnPropertyChanged(nameof(CurrentValueText));
        OnPropertyChanged(nameof(TargetValue));
        OnPropertyChanged(nameof(TargetValueText));
        OnPropertyChanged(nameof(CompletionIncrement));
        OnPropertyChanged(nameof(CompletionIncrementText));
        OnPropertyChanged(nameof(ProgressDisplay));
    }

    private void NotifyWeekdaysChanged()
    {
        OnPropertyChanged(nameof(WeekdayMask));
        OnPropertyChanged(nameof(IsMonday));
        OnPropertyChanged(nameof(IsTuesday));
        OnPropertyChanged(nameof(IsWednesday));
        OnPropertyChanged(nameof(IsThursday));
        OnPropertyChanged(nameof(IsFriday));
        OnPropertyChanged(nameof(IsSaturday));
        OnPropertyChanged(nameof(IsSunday));
        OnPropertyChanged(nameof(WeekdaySummary));
        OnPropertyChanged(nameof(ProgressDisplay));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static int ParseNonNegativeInt(string value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedValue)
            ? Math.Max(0, parsedValue)
            : 0;
    }

    private static string KeepDigits(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        StringBuilder builder = new();
        foreach (char character in value)
        {
            if (char.IsDigit(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}

public sealed class LongTermSubTask : INotifyPropertyChanged
{
    private string _id = string.Empty;
    private string _name = string.Empty;
    private int _progressPercent;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id
    {
        get => _id;
        set => _id = value ?? string.Empty;
    }

    public string Name
    {
        get => _name;
        set
        {
            string nextValue = value ?? string.Empty;
            if (_name == nextValue)
            {
                return;
            }

            _name = nextValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public int ProgressPercent
    {
        get => _progressPercent;
        set
        {
            int nextValue = Math.Clamp(value, 0, 100);
            if (_progressPercent == nextValue)
            {
                return;
            }

            _progressPercent = nextValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(ProgressDisplay));
        }
    }

    [JsonIgnore]
    public string ProgressText
    {
        get => ProgressPercent.ToString(CultureInfo.InvariantCulture);
        set
        {
            string digits = new(value?.Where(char.IsDigit).ToArray() ?? Array.Empty<char>());
            ProgressPercent = int.TryParse(
                digits,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int progress)
                ? progress
                : 0;
        }
    }

    [JsonIgnore]
    public string ProgressDisplay => $"{ProgressPercent}%";

    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Name);

    public static LongTermSubTask Create()
    {
        return new LongTermSubTask
        {
            Id = Guid.NewGuid().ToString("N")
        };
    }

    public void AdjustProgress(int delta)
    {
        ProgressPercent += delta;
    }

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            Id = Guid.NewGuid().ToString("N");
        }

        Name = Name.Trim();
        ProgressPercent = ProgressPercent;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class PlanTask : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _plannedText = string.Empty;
    private int _plannedHours;
    private int _plannedMinutes;
    private string _plannedHoursText = string.Empty;
    private string _plannedMinutesText = string.Empty;
    private int _actualMinutes;
    private bool _isReadOnly;
    private bool _canAdjustActualTime;
    private bool _isManuallyCompleted;
    private bool _isSkipped;
    private bool _isCurrentTimerTask;
    private bool _trackProblemNumbers;
    private string? _legacyProblemNumbers;
    private List<ProblemNumberEntry> _problemNumberEntries = new();
    private string _problemNumberInput = string.Empty;
    private string _timerMode = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsHidden { get; set; }

    public bool IsFreeTask { get; set; }

    public string RecurringTaskId { get; set; } = string.Empty;

    public string LongTermTaskId { get; set; } = string.Empty;

    public bool HasTimerModeOverride { get; set; }

    public bool HasPlannedTimeOverride { get; set; }

    public bool TrackProblemNumbers
    {
        get => _trackProblemNumbers;
        set
        {
            if (_trackProblemNumbers == value)
            {
                return;
            }

            _trackProblemNumbers = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProblemNumbersVisibility));
            OnPropertyChanged(nameof(ProblemNumberEntriesVisibility));
            OnPropertyChanged(nameof(CanEditProblemNumbers));
            OnPropertyChanged(nameof(IsProblemNumberInputReadOnly));
        }
    }

    [JsonPropertyName("ProblemNumbers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyProblemNumbers
    {
        get => null;
        set
        {
            _legacyProblemNumbers = value;
        }
    }

    public List<ProblemNumberEntry> ProblemNumberEntries
    {
        get => _problemNumberEntries;
        set
        {
            List<ProblemNumberEntry> nextValue = value ?? new List<ProblemNumberEntry>();
            if (ReferenceEquals(_problemNumberEntries, nextValue))
            {
                return;
            }

            _problemNumberEntries = nextValue;
            NotifyProblemNumberEntriesChanged();
        }
    }

    [JsonIgnore]
    public string ProblemNumberInput
    {
        get => _problemNumberInput;
        set
        {
            string nextValue = value ?? string.Empty;
            if (_problemNumberInput == nextValue)
            {
                return;
            }

            _problemNumberInput = nextValue;
            OnPropertyChanged();
        }
    }

    public string TimerMode
    {
        get => _timerMode;
        set
        {
            string nextValue = value == "CountUp" ? "CountUp" : "Countdown";
            if (_timerMode == nextValue)
            {
                return;
            }

            _timerMode = nextValue;
            NotifyTimerModeChanged();
        }
    }

    public int ProgressIncrement { get; set; }

    public bool IsProgressCountApplied { get; set; }

    public int AppliedProgressIncrement { get; set; }

    public bool IsManuallyCompleted
    {
        get => _isManuallyCompleted;
        set
        {
            if (_isManuallyCompleted == value)
            {
                return;
            }

            _isManuallyCompleted = value;
            NotifyCompletionChanged();
        }
    }

    public bool IsSkipped
    {
        get => _isSkipped;
        set
        {
            if (_isSkipped == value)
            {
                return;
            }

            _isSkipped = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCompleteManually));
            OnPropertyChanged(nameof(ManualCompleteButtonVisibility));
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value ?? string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public string PlannedText
    {
        get => PlannedTotalMinutes > 0 ? MainWindow.FormatDuration(PlannedTotalMinutes) : _plannedText;
        set
        {
            string newValue = value ?? string.Empty;
            if (_plannedText == newValue)
            {
                return;
            }

            _plannedText = newValue;
            if (PlannedTotalMinutes <= 0)
            {
                int parsedMinutes = MainWindow.ParsePlannedMinutes(_plannedText);
                if (parsedMinutes > 0)
                {
                    SetPlannedFromMinutes(parsedMinutes);
                }
            }

            NotifyPlannedChanged();
        }
    }

    public int PlannedHours
    {
        get => _plannedHours;
        set => SetPlannedTime(Math.Max(0, value), _plannedMinutes);
    }

    public int PlannedMinutes
    {
        get => _plannedMinutes;
        set => SetPlannedTime(_plannedHours, Math.Max(0, value));
    }

    public int ActualMinutes
    {
        get => _actualMinutes;
        set
        {
            if (_actualMinutes == value)
            {
                return;
            }

            _actualMinutes = Math.Max(0, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(ActualDisplay));
            OnPropertyChanged(nameof(ActualCompactDisplay));
            OnPropertyChanged(nameof(ActualForeground));
            OnPropertyChanged(nameof(ActualVisibility));
            OnPropertyChanged(nameof(CanTransferFreeTime));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    [JsonIgnore]
    public bool IsReadOnly
    {
        get => _isReadOnly;
        set
        {
            if (_isReadOnly == value)
            {
                return;
            }

            _isReadOnly = value;

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsInputReadOnly));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanTransferFreeTime));
            OnPropertyChanged(nameof(CanCompleteManually));
            OnPropertyChanged(nameof(IsProblemNumberInputReadOnly));
        }
    }

    [JsonIgnore]
    public bool CanAdjustActualTime
    {
        get => _canAdjustActualTime;
        set
        {
            if (_canAdjustActualTime == value)
            {
                return;
            }

            _canAdjustActualTime = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsCurrentTimerTask
    {
        get => _isCurrentTimerTask;
        set
        {
            if (_isCurrentTimerTask == value)
            {
                return;
            }

            _isCurrentTimerTask = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsInputReadOnly => IsReadOnly || IsFreeTask || IsRecurringTask;

    [JsonIgnore]
    public bool IsProblemNumberInputReadOnly => !CanEditProblemNumbers;

    [JsonIgnore]
    public bool IsCountUpTimer => TimerMode == "CountUp";

    [JsonIgnore]
    public bool IsCountdownTimer => !IsCountUpTimer;

    [JsonIgnore]
    public Visibility PlannedTimeVisibility => IsCountdownTimer ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public string TimerModeLabel => IsCountdownTimer ? "倒计时" : "顺计时";

    [JsonIgnore]
    public string TimerModeToggleToolTip => IsCountdownTimer ? "切换为顺计时" : "切换为倒计时";

    [JsonIgnore]
    public Visibility ProblemNumbersVisibility =>
        TrackProblemNumbers && !IsFreeTask ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility ProblemNumberEntriesVisibility =>
        TrackProblemNumbers && !IsFreeTask && ProblemNumberEntries.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    [JsonIgnore]
    public bool CanEdit => !IsReadOnly && !IsFreeTask;

    [JsonIgnore]
    public bool CanEditProblemNumbers => TrackProblemNumbers && !IsFreeTask;

    [JsonIgnore]
    public bool IsRecurringTask => !string.IsNullOrWhiteSpace(RecurringTaskId);

    [JsonIgnore]
    public bool CanCompleteManually => IsCountUpTimer && !IsSkipped && !IsReadOnly && !IsFreeTask;

    [JsonIgnore]
    public Visibility ManualCompleteButtonVisibility =>
        IsCountUpTimer && !IsSkipped && !IsFreeTask ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public string ManualCompleteToolTip => IsManuallyCompleted ? "撤销完成" : "完成每日任务";

    [JsonIgnore]
    public bool CanTransferFreeTime => !IsReadOnly && IsFreeTask && ActualMinutes > 0;

    [JsonIgnore]
    public Visibility RemoveButtonVisibility => IsFreeTask ? Visibility.Collapsed : Visibility.Visible;

    [JsonIgnore]
    public Visibility TransferButtonVisibility => IsFreeTask ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public string PlannedHoursText
    {
        get => _plannedHoursText;
        set
        {
            string cleanedValue = KeepDigits(value);
            if (_plannedHoursText == cleanedValue)
            {
                return;
            }

            _plannedHoursText = cleanedValue;
            _plannedHours = ParseNonNegativeInt(cleanedValue);
            UpdateLegacyPlannedText();
            NotifyPlannedChanged();
        }
    }

    [JsonIgnore]
    public string PlannedMinutesText
    {
        get => _plannedMinutesText;
        set
        {
            string cleanedValue = KeepDigits(value);
            if (_plannedMinutesText == cleanedValue)
            {
                return;
            }

            _plannedMinutesText = cleanedValue;
            _plannedMinutes = ParseNonNegativeInt(cleanedValue);
            UpdateLegacyPlannedText();
            NotifyPlannedChanged();
        }
    }

    [JsonIgnore]
    public int PlannedTotalMinutes => (_plannedHours * 60) + _plannedMinutes;

    [JsonIgnore]
    public string PlannedCompactDisplay => PlannedTotalMinutes > 0
        ? MainWindow.FormatCompactDuration(PlannedTotalMinutes)
        : "0m";

    [JsonIgnore]
    public string ActualCompactDisplay => MainWindow.FormatCompactDuration(ActualMinutes);

    [JsonIgnore]
    public bool IsCompleted =>
        IsManuallyCompleted ||
        (IsCountdownTimer && !IsFreeTask && PlannedTotalMinutes > 0 && ActualMinutes >= PlannedTotalMinutes);

    [JsonIgnore]
    public bool IsEmpty =>
        IsFreeTask
            ? ActualMinutes <= 0
            : string.IsNullOrWhiteSpace(Name) &&
              !IsRecurringTask &&
              PlannedTotalMinutes <= 0 &&
              string.IsNullOrWhiteSpace(_plannedText) &&
              ActualMinutes <= 0 &&
              ProblemNumberEntries.Count == 0;

    [JsonIgnore]
    public string ActualDisplay
    {
        get
        {
            if (IsCompleted)
            {
                return "已完成";
            }

            if (ActualMinutes <= 0)
            {
                return string.Empty;
            }

            return $"已 {MainWindow.FormatDuration(ActualMinutes)}";
        }
    }

    [JsonIgnore]
    public string ActualForeground => IsCompleted ? "#2FB344" : "#8FA0AF";

    [JsonIgnore]
    public Visibility ActualVisibility => ActualMinutes > 0 || IsManuallyCompleted ? Visibility.Visible : Visibility.Collapsed;

    public void Normalize()
    {
        Name ??= string.Empty;
        PlannedText ??= string.Empty;
        RecurringTaskId ??= string.Empty;
        LongTermTaskId ??= string.Empty;
        NormalizeProblemNumberEntries();
        if (string.IsNullOrWhiteSpace(_timerMode))
        {
            _timerMode = IsRecurringTask ? "CountUp" : "Countdown";
        }
        else
        {
            TimerMode = TimerMode;
        }
        ProgressIncrement = Math.Max(0, ProgressIncrement);
        AppliedProgressIncrement = Math.Max(0, AppliedProgressIncrement);
        if (IsProgressCountApplied && AppliedProgressIncrement == 0)
        {
            AppliedProgressIncrement = ProgressIncrement;
        }

        if (IsFreeTask)
        {
            NormalizeFreeTask(MainWindow.FREE_STUDY_TASK_NAME);
            ActualMinutes = Math.Max(0, ActualMinutes);
            return;
        }

        if (PlannedTotalMinutes <= 0)
        {
            int parsedMinutes = MainWindow.ParsePlannedMinutes(_plannedText);
            if (parsedMinutes > 0)
            {
                SetPlannedFromMinutes(parsedMinutes);
            }
        }

        NormalizePlannedTime();
        ActualMinutes = Math.Max(0, ActualMinutes);
        NotifyTimerModeChanged();
    }

    public void ToggleManualCompletion()
    {
        if (CanCompleteManually)
        {
            IsManuallyCompleted = !IsManuallyCompleted;
        }
    }

    public void SkipOccurrence()
    {
        if (IsRecurringTask)
        {
            IsSkipped = true;
        }
    }

    public void NormalizePlannedTime()
    {
        SetPlannedFromMinutes(PlannedTotalMinutes);
    }

    public void AdjustPlannedMinutes(int delta)
    {
        SetPlannedFromMinutes(Math.Max(0, PlannedTotalMinutes + delta));
        HasPlannedTimeOverride = true;
    }

    public int AdjustActualMinutes(int delta)
    {
        int originalMinutes = ActualMinutes;
        ActualMinutes = Math.Max(0, originalMinutes + delta);
        return ActualMinutes - originalMinutes;
    }

    public bool TryAddProblemNumber(bool? isCorrect, bool isNeedsImprovement = false)
    {
        string value = ProblemNumberInput.Trim();
        if (value.Length == 0 || IsProblemNumberInputReadOnly)
        {
            return false;
        }

        List<ProblemNumberEntry> entries = new(ProblemNumberEntries)
        {
            new()
            {
                Value = value,
                IsCorrect = isCorrect,
                IsNeedsImprovement = isNeedsImprovement && isCorrect is null
            }
        };
        ProblemNumberEntries = entries;
        ProblemNumberInput = string.Empty;
        return true;
    }

    public bool RemoveProblemNumber(ProblemNumberEntry entry)
    {
        if (IsProblemNumberInputReadOnly)
        {
            return false;
        }

        List<ProblemNumberEntry> entries = new(ProblemNumberEntries);
        if (!entries.Remove(entry))
        {
            return false;
        }

        ProblemNumberEntries = entries;
        return true;
    }

    public void NormalizeFreeTask(string name)
    {
        IsFreeTask = true;
        IsHidden = false;
        Name = name;
        TrackProblemNumbers = false;
        _legacyProblemNumbers = null;
        ProblemNumberEntries.Clear();
        ProblemNumberInput = string.Empty;
        AppliedProgressIncrement = 0;
        NotifyProblemNumberEntriesChanged();
        SetPlannedFromMinutes(0);
        OnPropertyChanged(nameof(IsInputReadOnly));
        OnPropertyChanged(nameof(IsProblemNumberInputReadOnly));
        OnPropertyChanged(nameof(CanEditProblemNumbers));
        OnPropertyChanged(nameof(ProblemNumbersVisibility));
        OnPropertyChanged(nameof(ProblemNumberEntriesVisibility));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanTransferFreeTime));
        OnPropertyChanged(nameof(RemoveButtonVisibility));
        OnPropertyChanged(nameof(TransferButtonVisibility));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void SetPlannedTime(int hours, int minutes)
    {
        _plannedHours = Math.Max(0, hours);
        _plannedMinutes = Math.Max(0, minutes);
        _plannedHoursText = _plannedHours > 0 ? _plannedHours.ToString(CultureInfo.InvariantCulture) : string.Empty;
        _plannedMinutesText = _plannedMinutes > 0 ? _plannedMinutes.ToString(CultureInfo.InvariantCulture) : string.Empty;
        UpdateLegacyPlannedText();
        NotifyPlannedChanged();
    }

    private void SetPlannedFromMinutes(int totalMinutes)
    {
        int safeTotalMinutes = Math.Max(0, totalMinutes);
        _plannedHours = safeTotalMinutes / 60;
        _plannedMinutes = safeTotalMinutes % 60;
        _plannedHoursText = _plannedHours > 0 ? _plannedHours.ToString(CultureInfo.InvariantCulture) : string.Empty;
        _plannedMinutesText = _plannedMinutes > 0 ? _plannedMinutes.ToString(CultureInfo.InvariantCulture) : string.Empty;
        UpdateLegacyPlannedText();
        NotifyPlannedChanged();
    }

    private void UpdateLegacyPlannedText()
    {
        _plannedText = PlannedTotalMinutes > 0 ? MainWindow.FormatDuration(PlannedTotalMinutes) : string.Empty;
    }

    private void NotifyTimerModeChanged()
    {
        OnPropertyChanged(nameof(TimerMode));
        OnPropertyChanged(nameof(IsCountUpTimer));
        OnPropertyChanged(nameof(IsCountdownTimer));
        OnPropertyChanged(nameof(PlannedTimeVisibility));
        OnPropertyChanged(nameof(TimerModeLabel));
        OnPropertyChanged(nameof(TimerModeToggleToolTip));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(CanCompleteManually));
        OnPropertyChanged(nameof(ManualCompleteButtonVisibility));
        OnPropertyChanged(nameof(ManualCompleteToolTip));
        OnPropertyChanged(nameof(ActualDisplay));
        OnPropertyChanged(nameof(ActualForeground));
        OnPropertyChanged(nameof(ActualVisibility));
    }

    private void NotifyPlannedChanged()
    {
        OnPropertyChanged(nameof(PlannedText));
        OnPropertyChanged(nameof(PlannedHours));
        OnPropertyChanged(nameof(PlannedMinutes));
        OnPropertyChanged(nameof(PlannedHoursText));
        OnPropertyChanged(nameof(PlannedMinutesText));
        OnPropertyChanged(nameof(PlannedTotalMinutes));
        OnPropertyChanged(nameof(PlannedCompactDisplay));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(ActualDisplay));
        OnPropertyChanged(nameof(ActualForeground));
        OnPropertyChanged(nameof(ActualVisibility));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void NotifyCompletionChanged()
    {
        OnPropertyChanged(nameof(IsManuallyCompleted));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(CanCompleteManually));
        OnPropertyChanged(nameof(ManualCompleteButtonVisibility));
        OnPropertyChanged(nameof(ManualCompleteToolTip));
        OnPropertyChanged(nameof(ActualDisplay));
        OnPropertyChanged(nameof(ActualForeground));
        OnPropertyChanged(nameof(ActualVisibility));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void NormalizeProblemNumberEntries()
    {
        List<ProblemNumberEntry> entries = ProblemNumberEntries
            .Where(entry => entry != null)
            .Select(entry =>
            {
                entry.Normalize();
                return entry;
            })
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Value))
            .ToList();

        if (entries.Count == 0 && !string.IsNullOrWhiteSpace(_legacyProblemNumbers))
        {
            entries.AddRange(_legacyProblemNumbers
                .Split(new[] { ',', '，', '、', ';', '；', '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => new ProblemNumberEntry { Value = value }));
        }

        _legacyProblemNumbers = null;
        ProblemNumberEntries = entries;
    }

    private void NotifyProblemNumberEntriesChanged()
    {
        OnPropertyChanged(nameof(ProblemNumberEntries));
        OnPropertyChanged(nameof(ProblemNumberEntriesVisibility));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private static int ParseNonNegativeInt(string value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedValue)
            ? Math.Max(0, parsedValue)
            : 0;
    }

    private static string KeepDigits(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        StringBuilder builder = new();
        foreach (char character in value)
        {
            if (char.IsDigit(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}

public sealed class StatisticsBar
{
    public string Label { get; init; } = string.Empty;

    public string Value { get; init; } = string.Empty;

    public double Height { get; init; }
}

public sealed class ProblemNumberEntry
{
    private string _value = string.Empty;

    public string Value
    {
        get => _value;
        set => _value = value ?? string.Empty;
    }

    public bool? IsCorrect { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsNeedsImprovement { get; set; }

    [JsonIgnore]
    public bool IsUnmarked => IsCorrect is null && !IsNeedsImprovement;

    [JsonIgnore]
    public string StatisticsDisplay => IsCorrect switch
    {
        true => $"✓ {Value}",
        false => $"⊗ {Value}",
        _ when IsNeedsImprovement => $"△ {Value}",
        _ => $"? {Value}"
    };

    public void Normalize()
    {
        Value = Value.Trim();
        if (IsCorrect is not null)
        {
            IsNeedsImprovement = false;
        }
    }
}

public sealed class ProblemRecordStatistic
{
    public string DateText { get; init; } = string.Empty;

    public string TaskName { get; init; } = string.Empty;

    public string ProblemNumbersText { get; init; } = string.Empty;
}

public sealed class CalendarDayViewModel
{
    public DateTime Date { get; init; }

    public string DayText { get; init; } = string.Empty;

    public string TimeText { get; init; } = string.Empty;

    public Visibility TimeVisibility { get; init; } = Visibility.Collapsed;

    public string DeviceLabel { get; init; } = string.Empty;

    public string DeviceToolTip { get; init; } = string.Empty;

    public Visibility DeviceLabelVisibility => string.IsNullOrWhiteSpace(DeviceLabel)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Brush Background { get; init; } = Brushes.Transparent;

    public Brush BorderBrush { get; init; } = Brushes.Transparent;

    public Brush Foreground { get; init; } = Brushes.White;

    public Brush TimeForeground { get; init; } = Brushes.White;

    public FontWeight FontWeight { get; init; } = FontWeights.Normal;

    public Brush DotBrush { get; init; } = Brushes.White;

    public Visibility DotVisibility { get; init; } = Visibility.Collapsed;
}
