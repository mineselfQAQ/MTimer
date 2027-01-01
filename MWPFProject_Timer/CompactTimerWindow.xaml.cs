using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MWPFProject_Timer;

public partial class CompactTimerWindow : Window
{
    private enum PlatformReachability { Unknown, Checking, Reachable, Offline }
    private const int SyncWarningThreshold = 3;
    private const long WorkdayThresholdSeconds = 15 * 60;
    private readonly CompactTimerStore store;
    private readonly CompactTimerDiagnostics diagnostics;
    private readonly Func<string, CompactPlatformClient> createPlatformClient;
    private CompactState state;
    private CompactTask? selectedTask;
    private CompactGoal? selectedGoal;
    private string? selectedAlgorithmTaskId;
    private int? selectedAlgorithmProblemNumber;
    private const string FreeStudyTitle = "自由学习";
    private string displayedDay = CompactBusinessDay.Current();
    private string? algorithmCarryoverCheckedDate;
    private string? platformUrl;
    private string? configurationError;
    private string? statusMessage;
    private bool statusMessageIsError;
    private int consecutiveSyncFailures;
    private bool syncSaveFailed;
    private string? syncIssue;
    private PlatformReachability platformReachability;
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch elapsed = new();
    private bool syncing;
    private bool closed;
    private int ticks;
    private ActiveSession? recoveredSelection;
    private DateTimeOffset nextTimeRefresh;

    public CompactTimerWindow() : this(CompactTimerDiagnostics.DefaultDataDirectory) { }

    internal CompactTimerWindow(
        string directory,
        Func<string, CompactPlatformClient>? createPlatformClient = null,
        CompactTimerDiagnostics? diagnostics = null)
    {
        this.diagnostics = diagnostics ?? new CompactTimerDiagnostics(directory);
        this.createPlatformClient = createPlatformClient ?? (url => new CompactPlatformClient(url));
        try
        {
            store = new CompactTimerStore(directory);
            state = store.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            this.diagnostics.Write("startup.failed", "读取计时数据", "停止启动", ex);
            throw;
        }
        InitializeComponent();
        var recovered = state.Active;
        if (recovered is not null)
        {
            var next = QueueSession(recovered);
            try { store.Save(next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                this.diagnostics.Write("startup.failed", "保存恢复的计时记录", "保留原检查点并停止启动", ex);
                throw;
            }
            state = next;
        }
        ConfigurePlatform();
        SelectTask(null);
        if (recovered is not null && InCurrentBusinessDay(recovered))
        {
            recoveredSelection = recovered;
            CurrentTaskName.Text = recovered.Title;
            RefreshIdleSelection();
        }
        pulse.Tick += async (_, _) => await PulseAsync();
        Loaded += async (_, _) => { PlaceWindow(); pulse.Start(); await SyncAsync(); };
        Closing += (_, e) =>
        {
            StopSession();
            if (state.Active is not null) { e.Cancel = true; return; }
            closed = true;
            pulse.Stop();
        };
        UpdateDisplay();
    }

    private void ConfigurePlatform()
    {
        string stage = "读取中台配置";
        try
        {
            platformUrl = store.LoadPlatformUrl();
            bool timeQueueAddressMismatch = state.Outbox.Count > 0 &&
                (string.IsNullOrWhiteSpace(state.PlatformUrl) ||
                 !string.Equals(state.PlatformUrl.TrimEnd('/') + "/", platformUrl, StringComparison.OrdinalIgnoreCase));
            bool algorithmQueueAddressMismatch = (state.PendingAlgorithmAttempts ?? []).Any(item =>
                !string.Equals(item.PlatformUrl.TrimEnd('/') + "/", platformUrl, StringComparison.OrdinalIgnoreCase));
            if (timeQueueAddressMismatch || algorithmQueueAddressMismatch)
            {
                configurationError = "待上传内容属于其他地址，请先核对配置。";
                diagnostics.Write("config.queue_address_mismatch", "核对队列所属中台",
                    "保留本机队列并暂停同步",
                    pending: state.Outbox.Count + (state.PendingAlgorithmAttempts?.Length ?? 0));
                return;
            }
            if (state.PlatformUrl != platformUrl)
            {
                stage = "保存中台配置关联";
                state = state with { PlatformUrl = platformUrl, Tasks = [], Goals = [], RecordedEntries = [] };
                store.Save(state);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidDataException)
        {
            diagnostics.Write("config.failed", stage, "暂停同步", ex, pending: state.Outbox.Count);
            configurationError = "中台配置读取失败，请检查 platform-config.json。";
        }
    }

    private void PlaceWindow()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
    }

    private CompactTask[] TodayTasks()
    {
        CompactTask[] tasks = state.Tasks
            .Where(task => task.PlanDate == displayedDay && task.Status != "cancelled").ToArray();
        foreach (var goal in state.Goals ?? [])
        {
            if (goal.ProgressMode != "Algorithm" || goal.Status is "completed" or "cancelled" ||
                tasks.Any(task => task.GoalId == goal.Id && task.Status is not ("completed" or "cancelled")))
                continue;

            var carry = LocalCarryoverProblems(goal.Id, displayedDay, []);
            if (carry.Length == 0) continue;
            tasks = [.. tasks, new CompactTask(
                $"offline-carryover:{goal.Id}:{displayedDay}", goal.Title, "pending",
                PlanDate: displayedDay, GoalId: goal.Id, PlannedProblems: carry)];
        }
        Array.Sort(tasks, CompareTaskOrder);
        return tasks;
    }

    private int CompareTaskOrder(CompactTask first, CompactTask second)
    {
        if (first.GoalId == second.GoalId)
        {
            int phaseOrder = TaskMilestoneOrder(first).CompareTo(TaskMilestoneOrder(second));
            if (phaseOrder != 0) return phaseOrder;
        }

        int priorityOrder = first.Priority.CompareTo(second.Priority);
        return priorityOrder != 0 ? priorityOrder : StringComparer.Ordinal.Compare(first.Id, second.Id);
    }

    private int TaskMilestoneOrder(CompactTask task)
    {
        if (task.MilestoneId is not { } milestoneId || task.GoalId is not { } goalId) return int.MaxValue;
        var goal = state.Goals?.FirstOrDefault(item => item.Id == goalId && item.ProgressMode == "PhaseDays");
        int index = Array.FindIndex(goal?.Milestones ?? [], milestone => milestone.Id == milestoneId);
        return index < 0 ? int.MaxValue : index;
    }

    private CompactGoal? TaskGoal(CompactTask task) =>
        state.Goals?.FirstOrDefault(goal => goal.Id == task.GoalId);

    private string TaskDisplayTitle(CompactTask task) =>
        TaskGoal(task) is { ProgressMode: "PhaseDays" } goal ? goal.Title : task.Title;

    private string? TaskPhaseTitle(CompactTask task) => task.MilestoneId is { } milestoneId
        ? TaskGoal(task)?.Milestones?.FirstOrDefault(milestone => milestone.Id == milestoneId)?.Title
        : null;

    private CompactTask[] AvailableTasks() => TodayTasks()
        .Where(task => !IsAlgorithmTaskFinished(task)).ToArray();

    private void SelectTask(CompactTask? task, CompactGoal? goal = null)
    {
        recoveredSelection = null;
        selectedTask = task;
        selectedGoal = goal;
        CurrentTaskName.Text = task is null ? goal?.Title ?? FreeStudyTitle : TaskDisplayTitle(task);
        CurrentTaskPhase.Text = task is null ? string.Empty : TaskPhaseTitle(task) ?? string.Empty;
        CurrentTaskPhase.Visibility = string.IsNullOrWhiteSpace(CurrentTaskPhase.Text)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshIdleSelection()
    {
        if (state.Active is not null) return;
        var today = CompactBusinessDay.Current();
        if (displayedDay != today)
        {
            var previousGoal = selectedGoal ?? (selectedTask?.GoalId is { } goalId
                ? (state.Goals ?? []).FirstOrDefault(goal => goal.Id == goalId) : null);
            displayedDay = today;
            GoalPickerToggle.IsChecked = false;
            if (previousGoal is not null)
            {
                var todayTask = AvailableTasks().FirstOrDefault(task => task.GoalId == previousGoal.Id);
                SelectTask(todayTask, todayTask is null ? previousGoal : null);
            }
            else if (selectedTask is null)
            {
                string title = CurrentTaskName.Text;
                SelectTask(null);
                if (!string.IsNullOrWhiteSpace(title)) CurrentTaskName.Text = title;
            }
            return;
        }
        if (recoveredSelection is { } recovered && CurrentTaskName.Text == recovered.Title)
        {
            var restoredTask = AvailableTasks().FirstOrDefault(task => task.Id == recovered.TaskId)
                ?? AvailableTasks().FirstOrDefault(task => recovered.GoalId is not null && task.GoalId == recovered.GoalId);
            if (restoredTask is not null) SelectTask(restoredTask);
        }
        if (selectedTask is { } previous)
        {
            selectedTask = AvailableTasks().FirstOrDefault(task => task.Id == previous.Id)
                ?? (IsProvisionalAlgorithmTask(previous)
                    ? AvailableTasks().FirstOrDefault(task =>
                        task.PlanDate == previous.PlanDate && task.GoalId == previous.GoalId)
                    : null)
                ?? (previous.PlanDate != displayedDay
                    ? state.Tasks.FirstOrDefault(task => task.Id == previous.Id && task.Status != "cancelled")
                    : null);
            if (CurrentTaskName.Text.Trim() == TaskDisplayTitle(previous))
                SelectTask(selectedTask);
        }
        else if (selectedGoal is { } goal && CurrentTaskName.Text.Trim() == goal.Title)
        {
            var task = AvailableTasks().FirstOrDefault(item => item.GoalId == goal.Id);
            if (task is not null) SelectTask(task);
        }
    }

    private void GoalPickerToggle_Checked(object sender, RoutedEventArgs e)
    {
        RefreshIdleSelection();
        var goals = (state.Goals ?? []).Where(goal => goal.Status is "pending" or "active")
            .OrderBy(goal => goal.Title, StringComparer.CurrentCulture)
            .ThenBy(goal => goal.Id, StringComparer.Ordinal).ToArray();
        GoalList.ItemsSource = goals;
        NoGoalsText.Visibility = goals.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        GoalList.Visibility = goals.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GoalList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GoalList.SelectedItem is not CompactGoal goal || state.Active is not null) return;
        RefreshIdleSelection();
        var task = AvailableTasks().FirstOrDefault(item => item.GoalId == goal.Id);
        SelectTask(task, task is null ? goal : null);
        GoalPickerToggle.IsChecked = false;
        GoalList.SelectedIndex = -1;
        ClearStatusMessage();
        UpdateDisplay();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || GoalPickerToggle.IsChecked != true) return;
        GoalPickerToggle.IsChecked = false;
        GoalPickerToggle.Focus();
        e.Handled = true;
    }

    private bool CanComplete() => !syncing && configurationError is null &&
        selectedTask is { Status: not ("completed" or "cancelled") } task &&
        !IsProvisionalAlgorithmTask(task) &&
        task.PlanDate == CompactBusinessDay.Current() && TaskDisplayTitle(task) == CurrentTaskName.Text.Trim();

    private static bool IsProvisionalAlgorithmTask(CompactTask task) =>
        task.Id.StartsWith("offline-carryover:", StringComparison.Ordinal);

    private CompactTask? CurrentAlgorithmTask()
    {
        if (selectedTask is not { } selected) return null;
        CompactTask? task = state.Tasks.FirstOrDefault(item => item.Id == selected.Id)
            ?? (IsProvisionalAlgorithmTask(selected) ? selected : null);
        return task is { Status: not ("completed" or "cancelled") } &&
            task.PlanDate == CompactBusinessDay.Current() &&
            state.Goals?.Any(goal => goal.Id == task.GoalId && goal.ProgressMode == "Algorithm") == true &&
            !IsAlgorithmTaskFinished(task)
                ? task : null;
    }

    private void UpdateAlgorithmControls()
    {
        CompactTask? task = CurrentAlgorithmTask();
        CompactPlannedProblem[] problems = task is null ? [] : AlgorithmProblems(task);
        CompactPlannedProblem[] unansweredProblems = task is null
            ? [] : UnansweredAlgorithmProblems(task);
        if (task?.Id != selectedAlgorithmTaskId)
        {
            selectedAlgorithmTaskId = task?.Id;
            selectedAlgorithmProblemNumber = unansweredProblems.FirstOrDefault()?.Number;
        }
        else if (unansweredProblems.Length == 0 ||
                 !unansweredProblems.Any(problem => problem.Number == selectedAlgorithmProblemNumber))
        {
            selectedAlgorithmProblemNumber = unansweredProblems.FirstOrDefault()?.Number;
        }

        bool isAlgorithmTask = task is not null;
        bool hasProblems = unansweredProblems.Length > 0;
        int currentIndex = Array.FindIndex(unansweredProblems,
            problem => problem.Number == selectedAlgorithmProblemNumber);
        AlgorithmProblemCycleButton.Visibility = isAlgorithmTask ? Visibility.Visible : Visibility.Collapsed;
        AlgorithmProblemCycleButton.IsEnabled = state.Active is null && unansweredProblems.Length > 1;
        AlgorithmProblemCycleButton.Content = problems.Length == 0 ? "未安排题目"
            : !hasProblems ? "已完成"
            : $"#{selectedAlgorithmProblemNumber} 待做{unansweredProblems.Length - currentIndex}";
        AlgorithmProblemCycleButton.ToolTip = hasProblems
            ? "点击切换当前题目\n" + string.Join("\n", unansweredProblems.Select(problem =>
                $"#{problem.Number} {problem.Title}"))
            : problems.Length == 0 ? "请先在中台规划中安排当天题目。"
            : "已结算题目不会再显示。";

        AlgorithmResultButtons.Visibility = isAlgorithmTask ? Visibility.Visible : Visibility.Collapsed;
        bool resultEnabled = hasProblems && configurationError is null;
        AlgorithmCorrectButton.IsEnabled = resultEnabled;
        AlgorithmNeedsReviewButton.IsEnabled = resultEnabled;
        AlgorithmIncorrectButton.IsEnabled = resultEnabled;
        CompleteTaskBtn.Visibility = isAlgorithmTask ? Visibility.Collapsed : Visibility.Visible;
        CompleteAlgorithmTaskMenuItem.Visibility = isAlgorithmTask ? Visibility.Visible : Visibility.Collapsed;
        CompleteAlgorithmTaskMenuItem.IsEnabled = CanComplete();
    }

    private void AlgorithmProblemCycleButton_Click(object sender, RoutedEventArgs e)
    {
        if (state.Active is not null || CurrentAlgorithmTask() is not { } task) return;
        var problems = UnansweredAlgorithmProblems(task);
        if (problems.Length <= 1) return;

        int index = Array.FindIndex(problems,
            problem => problem.Number == selectedAlgorithmProblemNumber);
        selectedAlgorithmProblemNumber = problems[(index + 1) % problems.Length].Number;
        ClearStatusMessage();
        UpdateDisplay();
    }

    private CompactPlannedProblem[] AlgorithmProblems(CompactTask task)
    {
        CompactPlannedProblem[] planned = task.PlannedProblems ?? [];
        return task.GoalId is { } goalId && task.PlanDate == displayedDay && IsCarryoverTarget(task)
            ? LocalCarryoverProblems(goalId, displayedDay, planned)
            : planned;
    }

    private bool IsCarryoverTarget(CompactTask task)
    {
        CompactTask? scheduledTarget = state.Tasks
            .Where(item => item.GoalId == task.GoalId && item.PlanDate == displayedDay &&
                item.Status is not ("completed" or "cancelled"))
            .OrderBy(item => item.Priority)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        return scheduledTarget is null
            ? IsProvisionalAlgorithmTask(task)
            : scheduledTarget.Id == task.Id;
    }

    private CompactPlannedProblem[] LocalCarryoverProblems(
        string goalId, string workDate, CompactPlannedProblem[] planned)
    {
        var alreadyPlanned = planned.Select(problem => problem.Number).ToHashSet();
        var attempted = state.Tasks
            .Where(task => task.GoalId == goalId && task.PlanDate is { } date &&
                string.CompareOrdinal(date, workDate) <= 0)
            .SelectMany(task => task.AlgorithmAttempts ?? [])
            .Where(attempt => attempt.Resolution != "discarded" && attempt.Resolution != "duplicate")
            .Select(attempt => attempt.CompletedNumber)
            .ToHashSet();

        foreach (var pending in state.PendingAlgorithmAttempts ?? [])
        {
            CompactTask? source = pending.TaskId is null
                ? null : state.Tasks.FirstOrDefault(task => task.Id == pending.TaskId);
            bool sameGoal = pending.Request.GoalId == goalId || source?.GoalId == goalId;
            bool occurredByDate = pending.Request.WorkDate is null ||
                string.CompareOrdinal(pending.Request.WorkDate, workDate) <= 0;
            if (sameGoal && occurredByDate) attempted.Add(pending.Request.Number);
        }

        var carry = state.Tasks
            .Where(task => task.GoalId == goalId && task.PlanDate is { } date &&
                string.CompareOrdinal(date, workDate) < 0)
            .OrderBy(task => task.PlanDate, StringComparer.Ordinal)
            .ThenBy(task => task.Priority)
            .ThenBy(task => task.Id, StringComparer.Ordinal)
            .SelectMany(task => (task.PlannedProblems ?? [])
                .Where(problem => !attempted.Contains(problem.Number) && !alreadyPlanned.Contains(problem.Number))
                .Select(problem => problem with { CarriedFromDate = task.PlanDate }))
            .DistinctBy(problem => problem.Number)
            .ToArray();
        return [.. carry, .. planned];
    }

    private CompactPlannedProblem[] UnansweredAlgorithmProblems(CompactTask task) =>
        AlgorithmProblems(task).Where(problem =>
            !IsAlgorithmProblemCompleted(task, problem.Number)).ToArray();

    private void SetStatusMessage(string? message, bool isError = false)
    {
        statusMessage = message;
        statusMessageIsError = isError;
    }

    private void ClearStatusMessage() => SetStatusMessage(null);

    private async void RecordAlgorithmResult_Click(object sender, RoutedEventArgs e) =>
        await ProcessAlgorithmResultAsync(sender);

    private Task ProcessAlgorithmResultAsync(object sender)
    {
        if (sender is not Button { Tag: string outcome } || outcome is not ("correct" or "needsReview" or "incorrect") ||
            CurrentAlgorithmTask() is not { } task || selectedAlgorithmProblemNumber is not { } number)
            return Task.CompletedTask;

        bool resumeForNextProblem = state.Active is not null;
        if (resumeForNextProblem)
        {
            StopSession();
            if (state.Active is not null) return Task.CompletedTask;
        }

        if (!CacheAlgorithmAttempt(task, number, outcome))
        {
            if (resumeForNextProblem) Start_Click(this, new RoutedEventArgs());
            return Task.CompletedTask;
        }

        bool hasNextProblem = AdvanceAlgorithmQueue(task, number);
        if (resumeForNextProblem && hasNextProblem)
            Start_Click(this, new RoutedEventArgs());
        return Task.CompletedTask;
    }

    private bool CacheAlgorithmAttempt(CompactTask task, int number, string outcome)
    {
        if (configurationError is not null || platformUrl is null ||
            AlgorithmProblems(task).FirstOrDefault(problem => problem.Number == number) is not { } problem ||
            task.GoalId is not { } goalId)
            return false;

        var pending = (state.PendingAlgorithmAttempts ?? []).FirstOrDefault(item =>
            item.Request.GoalId == goalId && item.Request.WorkDate == CompactBusinessDay.Current() &&
            item.Request.Number == number);
        if (pending is not null)
        {
            SetStatusMessage($"#{number} 已保存，等待自动同步");
            UpdateDisplay();
            return false;
        }

        var request = new CompactAlgorithmAttemptRequest(Guid.NewGuid(), number, outcome,
            CompactBusinessDay.Current(), goalId, state.DeviceId, DateTimeOffset.UtcNow,
            IsProvisionalAlgorithmTask(task) ? null : task.Id);
        var record = new CompactPendingAlgorithmAttempt(platformUrl,
            IsProvisionalAlgorithmTask(task) ? null : task.Id, request);
        try
        {
            var queued = state with
            {
                PendingAlgorithmAttempts = [.. (state.PendingAlgorithmAttempts ?? []), record]
            };
            store.Save(queued);
            state = queued;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Write("algorithm.queue_failed", "保存待登记作答", "未向中台发送作答结果", ex);
            SetStatusMessage("本地保存失败，题目未切换", isError: true);
            UpdateDisplay();
            return false;
        }

        SetStatusMessage($"已存 #{number}");
        UpdateDisplay();
        return true;
    }

    private bool HasAlgorithmGoal(CompactTask task) =>
        state.Goals?.Any(goal => goal.Id == task.GoalId && goal.ProgressMode == "Algorithm") == true;

    private bool IsAlgorithmTaskFinished(CompactTask task) =>
        HasAlgorithmGoal(task) && AlgorithmProblems(task) is { Length: > 0 } problems &&
        problems.All(problem => IsAlgorithmProblemCompleted(task, problem.Number));

    private bool IsAlgorithmProblemCompleted(CompactTask task, int number) =>
        (task.AlgorithmAttempts ?? []).Any(attempt =>
            attempt.CompletedNumber == number && attempt.Resolution != "discarded") ||
        (state.PendingAlgorithmAttempts ?? []).Any(pending =>
            pending.Request.Number == number &&
            (pending.Request.GoalId == task.GoalId || pending.TaskId == task.Id) &&
            pending.Request.WorkDate == task.PlanDate);

    private bool HasUnansweredAlgorithmProblems() => AvailableTasks()
        .Where(task => task.Status is not ("completed" or "cancelled") && HasAlgorithmGoal(task))
        .Any(task => AlgorithmProblems(task)
            .Any(problem => !IsAlgorithmProblemCompleted(task, problem.Number)));

    private (CompactTask Task, CompactPlannedProblem? Problem)? FindNextTaskAfterAlgorithm(string currentTaskId)
    {
        var tasks = TodayTasks()
            .Where(task => task.Status is not ("completed" or "cancelled"))
            .ToArray();
        if (tasks.Length == 0) return null;

        int currentIndex = Array.FindIndex(tasks, task => task.Id == currentTaskId);
        int startingIndex = currentIndex < 0 ? tasks.Length - 1 : currentIndex;
        for (int offset = 1; offset <= tasks.Length; offset++)
        {
            var candidate = tasks[(startingIndex + offset) % tasks.Length];
            if (IsAlgorithmTaskFinished(candidate)) continue;
            if (!HasAlgorithmGoal(candidate)) return (candidate, null);

            var problem = AlgorithmProblems(candidate)
                .FirstOrDefault(item => !IsAlgorithmProblemCompleted(candidate, item.Number));
            if (problem is not null) return (candidate, problem);
        }

        return null;
    }

    private bool AdvanceAlgorithmQueue(CompactTask task, int number)
    {
        var updatedTask = state.Tasks.FirstOrDefault(item => item.Id == task.Id)
            ?? (IsProvisionalAlgorithmTask(task) ? task : null);
        if (updatedTask is null) return false;

        var problems = AlgorithmProblems(updatedTask);
        int currentIndex = Array.FindIndex(problems, problem => problem.Number == number);
        if (currentIndex < 0) currentIndex = problems.Length - 1;
        var nextProblem = Enumerable.Range(1, problems.Length)
            .Select(offset => problems[(currentIndex + offset) % problems.Length])
            .FirstOrDefault(problem => !IsAlgorithmProblemCompleted(updatedTask, problem.Number));

        if (nextProblem is not null)
        {
            selectedAlgorithmTaskId = updatedTask.Id;
            selectedAlgorithmProblemNumber = nextProblem.Number;
            SetStatusMessage($"已存 #{number} → #{nextProblem.Number}");
            UpdateDisplay();
            return true;
        }

        StopSession();
        if (state.Active is not null) return false;

        var nextTask = FindNextTaskAfterAlgorithm(updatedTask.Id);
        if (nextTask is { } target)
        {
            SelectTask(target.Task);
            selectedAlgorithmTaskId = HasAlgorithmGoal(target.Task) ? target.Task.Id : null;
            selectedAlgorithmProblemNumber = target.Problem?.Number;
            SetStatusMessage(HasUnansweredAlgorithmProblems()
                ? "已切换任务，计时已暂停"
                : "作答已保存，计时已暂停");
        }
        else
        {
            SelectTask(null);
            SetStatusMessage("作答已保存，计时已暂停");
        }

        UpdateDisplay();
        return false;
    }

    private void MoveCurrentTask(int direction)
    {
        StopSession();
        if (state.Active is not null) return;
        RefreshIdleSelection();
        GoalPickerToggle.IsChecked = false;
        var tasks = new CompactTask?[] { null }.Concat(AvailableTasks()).ToArray();
        int index = Array.FindIndex(tasks, t => t?.Id == selectedTask?.Id);
        if (index < 0) index = 0;
        SelectTask(tasks[(index + direction + tasks.Length) % tasks.Length]);
        ClearStatusMessage();
        UpdateDisplay();
    }

    private void TaskUpBtn_Click(object sender, RoutedEventArgs e) => MoveCurrentTask(-1);
    private void TaskDownBtn_Click(object sender, RoutedEventArgs e) => MoveCurrentTask(1);

    private void UpdateDisplay()
    {
        RefreshIdleSelection();
        long seconds = GetTotalSeconds(CompactBusinessDay.Current());
        Counter.Text = FormatCounter(seconds);
        Counter.ToolTip = $"当天投入 {FormatCounter(seconds)}\n" +
            $"跨天累计 {FormatCounter(GetTotalSeconds())}";
        UpdateAlgorithmControls();
        UpdateGoalWorkdayBadge();
        bool syncWarning = consecutiveSyncFailures >= SyncWarningThreshold;
        string? displayMessage = configurationError is not null ? "配置异常"
            : syncSaveFailed ? "本地保存失败"
            : statusMessage ?? (syncWarning ? "同步异常" : null);
        var pendingParts = new List<string>();
        if (state.Outbox.Count > 0) pendingParts.Add($"计时待上传 {state.Outbox.Count}");
        int pendingAttempts = state.PendingAlgorithmAttempts?.Length ?? 0;
        if (pendingAttempts > 0) pendingParts.Add($"作答待同步 {pendingAttempts}");
        string? pending = pendingParts.Count == 0 ? null : string.Join(" · ", pendingParts);
        CurrentTaskState.Text = displayMessage is null
            ? pending ?? $"已进行{seconds / 60}分钟"
            : pending is null ? displayMessage : $"{displayMessage} · {pending}";
        bool isError = configurationError is not null || syncSaveFailed || statusMessageIsError ||
            (statusMessage is null && syncWarning);
        string detail = configurationError ?? (syncSaveFailed ? syncIssue : null) ?? statusMessage
            ?? (syncWarning ? syncIssue : null)
            ?? (pending is not null ? "本机队列已保存，网络恢复后自动同步。" : null)
            ?? (state.Active is null ? "空闲" : "计时中");
        CurrentTaskState.Foreground = isError ? Brushes.IndianRed
            : pending is not null ? Brushes.DarkGoldenrod : Brushes.ForestGreen;
        CurrentTaskState.ToolTip = detail;
        CompactIndicator.Background = state.Active is null ? Brushes.White : Brushes.LimeGreen;
        CompactIndicator.ToolTip = state.Active is null ? "本地计时：空闲" : "本地计时：计时中";
        UpdatePlatformConnectionIndicator();
        StartButton.IsEnabled = state.Active is null;
        StopButton.IsEnabled = state.Active is not null;
        CurrentTaskName.IsReadOnly = state.Active is not null;
        GoalPickerToggle.IsEnabled = state.Active is null;
        CompleteTaskBtn.IsEnabled = CanComplete();
    }

    private void UpdatePlatformConnectionIndicator()
    {
        (Brush color, string label) = platformReachability switch
        {
            PlatformReachability.Checking => (Brushes.DarkOrange, "正在连接中台"),
            PlatformReachability.Reachable => (Brushes.SteelBlue, "中台最近可达"),
            PlatformReachability.Offline => (Brushes.IndianRed, "中台连接失败"),
            _ => (Brushes.Gray, "中台连接尚未检测")
        };
        PlatformConnectionIndicator.Fill = color;
        int pendingAttempts = state.PendingAlgorithmAttempts?.Length ?? 0;
        PlatformConnectionIndicator.ToolTip =
            $"{label}\n待同步计时 {state.Outbox.Count} 条 · 作答 {pendingAttempts} 条";
    }

    private static string FormatCounter(long seconds) => $"{seconds / 3600:00}:{seconds / 60 % 60:00}";

    private static bool InCurrentBusinessDay(ActiveSession session)
    {
        var (from, until) = CompactBusinessDay.Range(CompactBusinessDay.Current(), TimeZoneInfo.Local);
        return session.StartedAt < until && session.Checkpoint >= from;
    }

    private static CompactRecordedEntry ToRecorded(CompactEntry entry, string? resolvedTaskId = null) =>
        new(entry.Id, resolvedTaskId ?? entry.TaskId, entry.Title, entry.StartedAt, entry.EndedAt,
            entry.DurationSeconds, entry.PlanDate, entry.GoalId);

    private CompactGoal? CurrentBudgetGoal()
    {
        string title = CurrentTaskName.Text.Trim();
        string? goalId = state.Active?.GoalId
            ?? (selectedTask is { } task && TaskDisplayTitle(task) == title ? task.GoalId : null)
            ?? (selectedGoal?.Title == title ? selectedGoal.Id : null)
            ?? (recoveredSelection?.Title == title ? recoveredSelection.GoalId : null);
        return goalId is null ? null : state.Goals?.FirstOrDefault(goal => goal.Id == goalId);
    }

    private void UpdateGoalWorkdayBadge()
    {
        if (AlgorithmProblemCycleButton.Visibility == Visibility.Visible)
        {
            GoalWorkdayBadge.Visibility = Visibility.Collapsed;
            GoalWorkdayText.Text = string.Empty;
            GoalWorkdayBadge.ToolTip = null;
            return;
        }

        if (CurrentBudgetGoal() is { WorkdayLimit: > 0 } goal)
        {
            int usedDays = GetGoalWorkdayCount(goal.Id);
            GoalWorkdayText.Text = $"{usedDays}/{goal.WorkdayLimit}天";
            GoalWorkdayBadge.ToolTip = $"投入工作日 {usedDays} / {goal.WorkdayLimit} 天";
            GoalWorkdayBadge.Visibility = Visibility.Visible;
            return;
        }

        GoalWorkdayBadge.Visibility = Visibility.Collapsed;
        GoalWorkdayText.Text = string.Empty;
        GoalWorkdayBadge.ToolTip = null;
    }

    private int GetGoalWorkdayCount(string goalId)
    {
        TimeZoneInfo zone = TimeZoneInfo.Local;
        var tasks = state.Tasks.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var totals = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);

        void Count(CompactRecordedEntry entry, string? localGoalId)
        {
            string? entryGoalId = entry.GoalId ?? localGoalId;
            if (entryGoalId is null && entry.TaskId is { } taskId && tasks.TryGetValue(taskId, out var linkedTask))
                entryGoalId = linkedTask.GoalId;
            if (entryGoalId != goalId) return;

            foreach (string day in CompactBusinessDay.EnumerateBusinessDays(entry, zone))
            {
                long seconds = CompactBusinessDay.SecondsOnDay(entry, day, zone);
                if (seconds <= 0) continue;
                if (!totals.TryGetValue(day, out var byEntry))
                    totals[day] = byEntry = new Dictionary<string, long>(StringComparer.Ordinal);
                if (!byEntry.TryGetValue(entry.Id, out long previous) || seconds > previous)
                    byEntry[entry.Id] = seconds;
            }
        }

        foreach (var entry in state.RecordedEntries ?? []) Count(entry, null);
        foreach (var entry in state.Outbox) Count(ToRecorded(entry), entry.GoalId);
        if (state.Active is { } active && (!active.IsCheckpoint || active.Seconds >= 60))
            foreach (var entry in CompactBusinessDay.CreateEntries(active, state.DeviceId))
                Count(ToRecorded(entry), entry.GoalId);

        return totals.Values.Count(byEntry => byEntry.Values.Sum() >= WorkdayThresholdSeconds);
    }

    private long GetTotalSeconds(string? day = null)
    {
        string title = CurrentTaskName.Text.Trim();
        var restored = recoveredSelection?.Title == title ? recoveredSelection : null;
        var task = selectedTask is { } selected &&
            (TaskDisplayTitle(selected) == title || selected.Title == title) ? selected : null;
        string? taskId = state.Active?.TaskId ?? task?.Id ?? restored?.TaskId;
        string? goalId = state.Active?.GoalId ?? task?.GoalId
            ?? (selectedGoal?.Title == title ? selectedGoal.Id : null) ?? restored?.GoalId;
        var tasks = state.Tasks.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        void Count(CompactRecordedEntry entry, string? localGoal)
        {
            string? entryGoal = entry.GoalId ?? localGoal;
            if (entryGoal is null && entry.TaskId is { } id && tasks.TryGetValue(id, out var linkedTask))
                entryGoal = linkedTask.GoalId;

            bool matches = goalId is not null ? entryGoal == goalId
                : taskId is not null ? entry.TaskId == taskId
                : entry.TaskId is null && entryGoal is null && entry.Title == title;
            if (!matches) return;
            long seconds = day is null ? entry.DurationSeconds
                : CompactBusinessDay.SecondsOnDay(entry, day, TimeZoneInfo.Local);
            if (!totals.TryGetValue(entry.Id, out long previous) || seconds > previous)
                totals[entry.Id] = seconds;
        }

        foreach (var entry in state.RecordedEntries ?? []) Count(entry, null);
        foreach (var entry in state.Outbox) Count(ToRecorded(entry), entry.GoalId);
        if (state.Active is { } active &&
            (!active.IsCheckpoint || active.Seconds >= 60))
            foreach (var entry in CompactBusinessDay.CreateEntries(active, state.DeviceId))
                Count(ToRecorded(entry), entry.GoalId);
        return totals.Values.Sum();
    }

    private bool Checkpoint(TimeSpan duration)
    {
        if (state.Active is not { } active) return false;
        active = active with
        {
            Checkpoint = active.StartedAt.Add(duration),
            Seconds = (long)duration.TotalSeconds
        };
        var next = state with { Active = active };
        bool queued = active.IsCheckpoint && active.Seconds - active.LastQueuedSeconds >= 60;
        if (queued)
        {
            next = AddToQueue(next, active) with { Active = active with { LastQueuedSeconds = active.Seconds } };
        }
        store.Save(next);
        state = next;
        return queued;
    }

    private async Task PulseAsync()
    {
        try
        {
            bool queued = Checkpoint(elapsed.Elapsed);
            UpdateDisplay();
            if (++ticks % 10 == 0 || queued) await SyncAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Write("timer.save_failed", "保存计时检查点", "继续计时并重试保存", ex);
            SetStatusMessage("本地保存失败", isError: true);
            UpdateDisplay();
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (state.Active is not null) return;
        RefreshIdleSelection();
        GoalPickerToggle.IsChecked = false;
        string title = CurrentTaskName.Text.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200)
        {
            SetStatusMessage("请输入任务名称", isError: true);
            UpdateDisplay();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var task = selectedTask is { } current &&
            (TaskDisplayTitle(current) == title || current.Title == title) ? current : null;
        var restored = recoveredSelection?.Title == title ? recoveredSelection : null;
        var goalId = task?.GoalId ?? (selectedGoal is { } goal && goal.Title == title ? goal.Id : restored?.GoalId);
        string? taskId = task is not null && !IsProvisionalAlgorithmTask(task) ? task.Id : restored?.TaskId;
        int? algorithmProblemNumber = CurrentAlgorithmTask() is { } algorithmTask && algorithmTask.Id == task?.Id
            ? selectedAlgorithmProblemNumber : null;
        state = state with { Active = new(Guid.NewGuid().ToString("N"),
            taskId, title, now, now, 0, goalId, TimeZoneInfo.Local.Id, IsCheckpoint: true,
            AlgorithmProblemNumber: algorithmProblemNumber) };
        try { store.Save(state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Write("timer.save_failed", "保存计时开始记录", "取消本次启动", ex);
            state = state with { Active = null };
            SetStatusMessage("无法保存计时", isError: true);
            UpdateDisplay();
            return;
        }
        elapsed.Restart();
        ClearStatusMessage();
        UpdateDisplay();
    }

    private CompactState QueueSession(ActiveSession session)
    {
        if (session.IsCheckpoint && session.Seconds < 60 && session.LastQueuedSeconds == 0 &&
            session.AlgorithmProblemNumber is null)
            return state with { Active = null };

        return AddToQueue(state, session) with { Active = null };
    }

    private static CompactState AddToQueue(CompactState current, ActiveSession session)
    {
        var entries = CompactBusinessDay.CreateEntries(session, current.DeviceId);
        if (session.IsCheckpoint && session.LastQueuedSeconds > 0)
        {
            var previous = session with
            {
                Seconds = session.LastQueuedSeconds,
                Checkpoint = session.StartedAt.AddSeconds(session.LastQueuedSeconds)
            };
            var durations = CompactBusinessDay.CreateEntries(previous, current.DeviceId)
                .ToDictionary(entry => entry.Id, entry => entry.DurationSeconds, StringComparer.Ordinal);
            entries = entries.Where(entry => !durations.TryGetValue(entry.Id, out long seconds)
                || seconds < entry.DurationSeconds);
        }
        var snapshots = entries.ToArray();
        var ids = snapshots.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        return current with { Outbox = [.. current.Outbox.Where(entry => !ids.Contains(entry.Id)), .. snapshots] };
    }

    private void StopSession() => StopSession(elapsed.Elapsed);

    private void StopSession(TimeSpan duration)
    {
        if (state.Active is null) return;
        elapsed.Stop();
        var active = state.Active with
        {
            Checkpoint = state.Active.StartedAt.Add(duration),
            Seconds = (long)duration.TotalSeconds
        };
        var next = QueueSession(active);
        try { store.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Write("timer.save_failed", "停止计时并入队", "恢复计时", ex);
            elapsed.Start();
            SetStatusMessage("无法保存，计时继续", isError: true);
            UpdateDisplay();
            return;
        }
        state = next;
        elapsed.Reset();
        UpdateDisplay();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopSession();
        await SyncAsync();
    }

    private async Task FlushPendingAlgorithmAttemptsAsync(CompactPlatformClient client)
    {
        foreach (var pending in (state.PendingAlgorithmAttempts ?? [])
                     .OrderBy(item => item.Request.WorkDate ?? "9999-12-31", StringComparer.Ordinal)
                     .ToArray())
        {
            if (closed) return;
            CompactTask? source = pending.TaskId is null
                ? null : state.Tasks.FirstOrDefault(task => task.Id == pending.TaskId);
            string? goalId = pending.Request.GoalId ?? source?.GoalId;
            string? workDate = pending.Request.WorkDate ?? source?.PlanDate;
            if (goalId is null || workDate is null)
                throw new InvalidDataException("待同步作答缺少目标或原业务日期。");

            var request = pending.Request with
            {
                GoalId = goalId,
                WorkDate = workDate,
                DeviceId = pending.Request.DeviceId ?? state.DeviceId,
                SubmittedAt = pending.Request.SubmittedAt ?? DateTimeOffset.UtcNow,
                TaskId = pending.Request.TaskId ?? pending.TaskId
            };
            CompactTask saved = await client.RecordAlgorithmAttemptAsync(request);
            if (closed) return;

            var next = state with
            {
                Tasks = [.. state.Tasks.Where(task => task.Id != saved.Id), saved],
                PendingAlgorithmAttempts = (state.PendingAlgorithmAttempts ?? [])
                    .Where(item => item.Request.AttemptId != request.AttemptId).ToArray()
            };
            store.Save(next);
            state = next;
            platformReachability = PlatformReachability.Reachable;
        }
    }

    private async Task SyncAsync()
    {
        if (syncing || closed || configurationError is not null || platformUrl is null) return;
        syncing = true;
        platformReachability = PlatformReachability.Checking;
        UpdateDisplay();
        string stage = "读取规划";
        var duration = Stopwatch.StartNew();
        try
        {
            using var client = createPlatformClient(platformUrl);
            if ((state.PendingAlgorithmAttempts?.Length ?? 0) > 0)
            {
                stage = "上传待登记作答";
                await FlushPendingAlgorithmAttemptsAsync(client);
            }
            string businessDate = CompactBusinessDay.Current();
            CompactPlanning planning;
            if (algorithmCarryoverCheckedDate != businessDate)
            {
                stage = "补齐未作答算法题";
                planning = await client.EnsureAlgorithmCarryoverAsync();
                algorithmCarryoverCheckedDate = businessDate;
            }
            else
            {
                planning = await client.ReadPlanningAsync();
            }
            platformReachability = PlatformReachability.Reachable;
            if (closed) return;
            stage = "保存规划缓存";
            var refreshed = state with { Tasks = planning.Tasks, Goals = planning.Goals ?? [] };
            store.Save(refreshed);
            state = refreshed;
            bool rejected = false;
            foreach (var entry in state.Outbox.ToArray())
            {
                stage = "上传计时";
                CompactGoalTimeResult result;
                try { result = await client.UploadAsync(entry); }
                catch (HttpRequestException ex) when (ex.StatusCode is
                    HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
                {
                    if (closed) return;
                    diagnostics.Write("sync.upload_rejected", stage, "保留记录并继续上传",
                        ex, pending: state.Outbox.Count, elapsedMs: duration.ElapsedMilliseconds);
                    rejected = true;
                    continue;
                }
                if (closed) return;
                platformReachability = PlatformReachability.Reachable;
                var savedTask = result.Task;
                var recordedEntry = result.Entry ?? (!entry.IsCheckpoint && savedTask is not null
                    ? ToRecorded(entry, savedTask.Id) : null);
                var cachedEntries = state.RecordedEntries;
                if (recordedEntry is not null && !string.IsNullOrEmpty(recordedEntry.Id))
                    cachedEntries = [.. (cachedEntries ?? []).Where(item => item.Id != recordedEntry.Id), recordedEntry];
                else if (entry.IsCheckpoint && cachedEntries is not null)
                    cachedEntries = cachedEntries.Where(item => item.Id != entry.Id).ToArray();

                var next = state with
                {
                    Outbox = state.Outbox.Where(item => item != entry).ToList(),
                    Tasks = savedTask is null ? state.Tasks
                        : [.. state.Tasks.Where(task => task.Id != savedTask.Id), savedTask],
                    RecordedEntries = cachedEntries
                };
                stage = "保存上传结果";
                store.Save(next);
                state = next;
                UpdateDisplay();
            }

            if (DateTimeOffset.UtcNow >= nextTimeRefresh)
            {
                stage = "读取计时历史";
                var entries = await client.ReadTimeEntriesAsync();
                platformReachability = PlatformReachability.Reachable;
                if (closed) return;
                stage = "保存计时历史缓存";
                var withEntries = state with { RecordedEntries = entries };
                store.Save(withEntries);
                state = withEntries;
                nextTimeRefresh = DateTimeOffset.UtcNow.AddMinutes(1);
            }
            if (rejected)
            {
                RecordSyncFailure("上传计时", "部分计时记录被中台拒绝，将自动重试。",
                    null, duration.ElapsedMilliseconds);
                return;
            }

            if (consecutiveSyncFailures > 0)
                diagnostics.Write("sync.recovered", "同步规划和计时", "完成同步",
                    failures: consecutiveSyncFailures, pending: state.Outbox.Count,
                    elapsedMs: duration.ElapsedMilliseconds, force: true);

            consecutiveSyncFailures = 0;
            syncSaveFailed = false;
            syncIssue = null;
            ClearStatusMessage();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            ArgumentException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
            InvalidOperationException or KeyNotFoundException)
        {
            if (closed) return;
            if (ex is HttpRequestException { StatusCode: not null })
                platformReachability = PlatformReachability.Reachable;
            else if (ex is HttpRequestException or TaskCanceledException)
                platformReachability = PlatformReachability.Offline;
            bool saveFailed = stage is "保存规划缓存" or "保存上传结果" or "保存计时历史缓存";
            string detail = saveFailed ? $"{stage}失败。" : $"{stage}失败，将自动重试。";
            RecordSyncFailure(stage, detail, ex, duration.ElapsedMilliseconds, saveFailed);
        }
        finally { syncing = false; if (!closed) UpdateDisplay(); }
    }

    private void RecordSyncFailure(string stage, string detail, Exception? error, long elapsedMs,
        bool saveFailed = false)
    {
        consecutiveSyncFailures++;
        syncSaveFailed = saveFailed;
        syncIssue = detail;
        diagnostics.Write("sync.failed", stage, "保留本机数据并自动重试", error,
            failures: consecutiveSyncFailures, pending: state.Outbox.Count, elapsedMs: elapsedMs,
            force: consecutiveSyncFailures is 1 or SyncWarningThreshold);
    }

    private async void Sync_Click(object sender, RoutedEventArgs e) => await SyncAsync();

    private async void CompleteTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!CanComplete() || platformUrl is null || selectedTask is not { } task) return;
        StopSession();
        if (state.Active is not null) return;
        syncing = true;
        UpdateDisplay();
        string stage = "提交任务完成";
        try
        {
            using var client = createPlatformClient(platformUrl);
            var completed = await client.CompleteAsync(task);
            stage = "保存任务完成结果";
            state = state with { Tasks = state.Tasks.Select(t => t.Id == completed.Id ? completed : t).ToArray() };
            store.Save(state);
            ClearStatusMessage();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            ArgumentException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
            InvalidOperationException or KeyNotFoundException)
        {
            diagnostics.Write("task.complete_failed", stage, "提示同步后重试", ex);
            SetStatusMessage("完成失败，请同步后重试", isError: true);
            return;
        }
        finally { syncing = false; UpdateDisplay(); }
        await SyncAsync();
    }

    private void OpenPlanning_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (platformUrl is null) throw new InvalidOperationException();
            var uri = new Uri(new Uri(platformUrl), "?page=planning");
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            diagnostics.Write("planning.open_failed", "打开中台规划网页", "提示打开失败", ex);
            SetStatusMessage("无法打开规划网页", isError: true);
            UpdateDisplay();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!GoalList.IsMouseOver && !GoalPickerToggle.IsMouseOver &&
            e.ClickCount == 1 && e.LeftButton == MouseButtonState.Pressed &&
            e.OriginalSource is Border or Grid or TextBlock) DragMove();
    }

    private void VerifyConfigurationAndQueue()
    {
        string directory = Path.Combine(store.DirectoryPath, "config-check");
        var fixture = new CompactTimerStore(directory);
        var now = DateTimeOffset.UtcNow;
        var entry = new CompactEntry("fixture-entry", null, "测试任务", "fixture-device",
            now.AddMinutes(-1), now, 60);
        fixture.Save(new CompactState("https://previous.example/platform/", "fixture-device",
            [], [entry], null));
        string configPath = Path.Combine(directory, "platform-config.json");
        File.WriteAllText(configPath, """{"platformUrl":"https://new.example/platform/"}""");
        var window = new CompactTimerWindow(directory);
        var saved = fixture.Load();
        if (window.configurationError is null || saved.PlatformUrl != "https://previous.example/platform/" ||
            saved.Outbox.Count != 1 || saved.Outbox[0] != entry)
            throw new InvalidDataException("地址变更时应保留待上传记录并暂停同步。");
        if (!ReadDiagnostics(directory).Any(item =>
                item.GetProperty("eventName").GetString() == "config.queue_address_mismatch" &&
                item.GetProperty("pending").GetInt32() == 1))
            throw new InvalidDataException("地址不匹配应记录暂停同步及待上传数量。");

        const string invalid = "{";
        File.WriteAllText(configPath, invalid);
        var invalidWindow = new CompactTimerWindow(directory);
        if (invalidWindow.configurationError is null || File.ReadAllText(configPath) != invalid ||
            !ReadDiagnostics(directory).Any(item =>
                item.GetProperty("eventName").GetString() == "config.failed" &&
                item.GetProperty("cause").GetString() == "invalid_data"))
            throw new InvalidDataException("无效配置应报告错误并保留原文件。");
    }

    internal async Task RenderVerificationPngAsync(string output)
    {
        VerifyConfigurationAndQueue();
        if (platformUrl is null || configurationError is not null)
            throw new InvalidDataException("中台配置验证失败。");
        var platform = platformUrl;
        string today = displayedDay;
        string yesterday = CompactBusinessDay.Format(
            DateOnly.ParseExact(today, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).AddDays(-1));
        state = state with
        {
            Tasks =
            [
                new("history", "历史算法题", "active", PlanDate: "2000-01-01"),
                new("historical-algorithm", "算法题", "completed", PlanDate: "2000-01-01", GoalId: "algorithm"),
                new("cancelled", "已取消任务", "cancelled", PlanDate: today),
                new("fixture", "阅读技术文档", "active", PlanDate: today)
            ],
            Goals =
            [
                new("algorithm", "算法题", "active", WorkdayLimit: 7, ProgressMode: "Algorithm"),
                new("reading", "阅读", "pending"),
                new("heart", "心核汇总", "active"),
                new("framework", "MFramework搭建", "active"),
                new("finished", "已完成目标", "completed")
            ],
            RecordedEntries =
            [
                new("algorithm-day-1", null, "算法题", null, null, 15 * 60, yesterday, "algorithm"),
                new("algorithm-day-2-a", "historical-algorithm", "算法题", null, null, 10 * 60, today),
                new("algorithm-day-2-b", null, "算法题", null, null, 5 * 60, today, "algorithm")
            ]
        };
        if (CurrentTaskName.Text != FreeStudyTitle || AvailableTasks().Length != 1)
            throw new InvalidDataException("默认选择或当天任务筛选失败。");
        SaveVerificationPng(output);
        var goalButtonPosition = GoalPickerToggle.TranslatePoint(new Point(), RootBorder);
        var indicatorPosition = CompactIndicator.TranslatePoint(new Point(), RootBorder);
        if (GoalPickerToggle.Content is not "+" ||
            goalButtonPosition.X + GoalPickerToggle.ActualWidth > indicatorPosition.X ||
            goalButtonPosition.Y != indicatorPosition.Y)
            throw new InvalidDataException("长期目标加号应显示在小窗右上角的状态灯左侧。");

        GoalPickerToggle.IsChecked = true;
        if (GoalList.Items.Count != 4) throw new InvalidDataException("长期目标筛选失败。");
        SaveVerificationPng(Path.ChangeExtension(output, ".goals.png"));
        if (GoalList.ItemContainerGenerator.ContainerFromIndex(3) is not ListBoxItem fourthRow ||
            fourthRow.TranslatePoint(new Point(0, fourthRow.ActualHeight), GoalList).Y > GoalList.ActualHeight)
            throw new InvalidDataException("长期目标下拉应完整显示四行。");

        GoalList.SelectedItem = GoalList.Items.Cast<CompactGoal>().Single(goal => goal.Id == "algorithm");
        if (selectedGoal?.Id != "algorithm" || state.Outbox.Count != 0 || AvailableTasks().Length != 1)
            throw new InvalidDataException("选择算法题时应切换目标，且不应创建任务或计时。");
        if (GoalWorkdayBadge.Visibility != Visibility.Visible || GoalWorkdayText.Text != "2/7天" ||
            Counter.Text != "00:15" || CurrentTaskState.Text != "已进行15分钟")
            throw new InvalidDataException("目标投入工作日应按业务日期自动累计，并同时汇总当天 15 分钟计时。");
        SaveVerificationPng(Path.ChangeExtension(output, ".workdays.png"));

        var start = new DateTimeOffset(2026, 12, 17, 3, 59, 50, TimeSpan.Zero);
        var session = new ActiveSession("recovery-fixture", "earlier-task", "算法题", start,
            start.AddSeconds(20), 20, "algorithm", TimeZoneInfo.Utc.Id);
        var entries = CompactBusinessDay.CreateEntries(session, state.DeviceId).ToArray();
        if (entries.Length != 2 || entries[0].PlanDate != "2026-12-16" ||
            entries[1].PlanDate != "2026-12-17" || entries.Any(entry => entry.DurationSeconds != 10) ||
            entries[0].TaskId != "earlier-task" || entries[1].TaskId is not null ||
            CompactBusinessDay.CreateEntries(session with { Seconds = 0 }, state.DeviceId).Any())
            throw new InvalidDataException("跨业务日计时拆分失败。");

        string recoveryDirectory = Path.Combine(store.DirectoryPath, "recovery");
        var recoveryStore = new CompactTimerStore(recoveryDirectory);
        recoveryStore.Save(new(platform, state.DeviceId, [], [], session));
        _ = new CompactTimerWindow(recoveryDirectory);
        _ = new CompactTimerWindow(recoveryDirectory);
        var recovered = recoveryStore.Load();
        if (recovered.Active is not null || !recovered.Outbox.SequenceEqual(entries))
            throw new InvalidDataException("恢复计时时应按相同的 ID 和日期入队一次。");
        var legacy = JsonSerializer.Deserialize<CompactEntry>("""
            {"id":"legacy","taskId":null,"title":"自由学习","deviceId":"old",
             "startedAt":"2026-12-16T04:00:00Z","endedAt":"2026-12-16T04:00:10Z","durationSeconds":10}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (legacy is not { GoalId: null, PlanDate: null, DurationSeconds: 10 })
            throw new InvalidDataException("旧计时队列格式读取失败。");

        MoveCurrentTask(1);
        if (selectedTask?.Id != "fixture" || new Uri(new Uri(platform), "?page=planning").Query != "?page=planning")
            throw new InvalidDataException("小窗任务切换或网页地址验证失败。");
        SaveVerificationPng(Path.ChangeExtension(output, ".today.png"));
        var phaseTasks = state.Tasks;
        var phaseGoals = state.Goals;
        var phaseGoal = new CompactGoal("phase-goal", "心核汇总", "active", ProgressMode: "PhaseDays",
            Milestones: [new("phase-one", "心核服务端解读", 0, 7), new("phase-two", "服务端汇总", 0, 7)]);
        var firstPhase = new CompactTask("phase-first", "心核汇总", "pending", PlanDate: today,
            GoalId: phaseGoal.Id, Priority: 4, MilestoneId: "phase-one");
        var secondPhase = new CompactTask("phase-second", "心核汇总", "pending", PlanDate: today,
            GoalId: phaseGoal.Id, Priority: 1, MilestoneId: "phase-two");
        state = state with { Tasks = [secondPhase, firstPhase], Goals = [phaseGoal] };
        SelectTask(null);
        MoveCurrentTask(1);
        if (selectedTask?.Id != firstPhase.Id || CurrentTaskName.Text != phaseGoal.Title ||
            CurrentTaskPhase.Text != "心核服务端解读")
            throw new InvalidDataException("阶段任务应显示父目标，并按目标配置顺序选中第一个子项。");
        SaveVerificationPng(Path.ChangeExtension(output, ".phases.png"));
        MoveCurrentTask(1);
        if (selectedTask?.Id != secondPhase.Id || CurrentTaskName.Text != phaseGoal.Title ||
            CurrentTaskPhase.Text != "服务端汇总")
            throw new InvalidDataException("同一父目标的多个阶段应按配置顺序切换。");
        state = state with { Tasks = phaseTasks, Goals = phaseGoals };
        SelectTask(null);
        var ordinaryTasks = state.Tasks;
        var algorithmTask = new CompactTask("scheduled-algorithm", "算法题", "pending", PlanDate: today,
            GoalId: "algorithm", PlannedProblems:
            [
                new(242, "有效的字母异位词", "哈希表"),
                new(49, "字母异位词分组", "哈希表"),
                new(70, "爬楼梯", "DP")
            ]);
        state = state with { Tasks = [.. ordinaryTasks, algorithmTask] };
        SelectTask(algorithmTask);
        UpdateDisplay();
        if (CurrentTaskName.Text != "算法题" || AlgorithmProblemCycleButton.Content as string != "#242 待做3" ||
            AlgorithmProblemCycleButton.Visibility != Visibility.Visible ||
            GoalWorkdayBadge.Visibility != Visibility.Collapsed ||
            AlgorithmProblemCycleButton.ToolTip as string !=
                "点击切换当前题目\n#242 有效的字母异位词\n#49 字母异位词分组\n#70 爬楼梯" ||
            AlgorithmResultButtons.Visibility != Visibility.Visible || CompleteTaskBtn.Visibility != Visibility.Collapsed)
            throw new InvalidDataException("算法任务应显示可循环题号和三种作答结果按钮。");
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (AlgorithmProblemCycleButton.Content as string != "#49 待做2")
            throw new InvalidDataException("点击题号后应切换到当日下一题。");
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (AlgorithmProblemCycleButton.Content as string != "#242 待做3")
            throw new InvalidDataException("循环到最后一道题后应回到第一题。");
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SaveVerificationPng(Path.ChangeExtension(output, ".algorithm.png"));
        var carryoverTask = algorithmTask with
        {
            Id = "carryover-algorithm",
            PlannedProblems =
            [
                new(49, "字母异位词分组", "哈希表"),
                new(242, "有效的字母异位词", "哈希表"),
                new(70, "爬楼梯", "DP")
            ]
        };
        state = state with { Tasks = [.. ordinaryTasks, carryoverTask] };
        SelectTask(carryoverTask);
        UpdateDisplay();
        if (AlgorithmProblemCycleButton.Content as string != "#49 待做3")
            throw new InvalidDataException("补齐题应在当天新题之前显示。");
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (AlgorithmProblemCycleButton.Content as string != "#242 待做2")
            throw new InvalidDataException("补齐题之后应继续显示当天原排题目。");
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-carryover.png"));
        var singleProblemTask = algorithmTask with
        {
            Id = "single-problem-algorithm",
            PlannedProblems = [new(242, "有效的字母异位词", "哈希表")]
        };
        state = state with { Tasks = [.. ordinaryTasks, singleProblemTask] };
        SelectTask(singleProblemTask);
        UpdateDisplay();
        if (AlgorithmProblemCycleButton.Content as string != "#242 待做1" ||
            AlgorithmProblemCycleButton.IsEnabled)
            throw new InvalidDataException("只有一道预排题时应显示待做 1 且无需切换。");
        AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (AlgorithmProblemCycleButton.Content as string != "#242 待做1")
            throw new InvalidDataException("只有一道预排题时点击不应切换题号。");
        SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-single.png"));
        state = state with { Tasks = ordinaryTasks };
        SelectTask(ordinaryTasks.Single(item => item.Id == "fixture"));
        UpdateDisplay();
        if (GoalWorkdayBadge.Visibility != Visibility.Collapsed)
            throw new InvalidDataException("切换到普通任务后应移除算法题号。");

        (int Seconds, string Expected)[] counterCases =
        [
            (7, "00:00"),
            (7 * 60, "00:07"),
            (3599, "00:59"),
            (3600, "01:00"),
            (25 * 3600, "25:00"),
            (3600 + 23 * 60, "01:23")
        ];
        foreach (var (seconds, expected) in counterCases)
        {
            if (FormatCounter(seconds) != expected)
                throw new InvalidDataException($"计时 {seconds} 秒应显示为 {expected}。");
        }
        state = state with { RecordedEntries = [new("elapsed", "fixture", "阅读技术文档", null, null, 4980, today)] };
        UpdateDisplay();
        SaveVerificationPng(Path.ChangeExtension(output, ".elapsed.png"));

        VerifyContinuousTotals(output);
        await VerifyAlgorithmAttemptAsync(output);
        await VerifyAlgorithmAutoAdvanceAsync(output);
        await VerifyAlgorithmCarryoverSyncAsync();
        await VerifyDailyRecoveryAsync(output);
        await VerifySyncAsync(output);
        VerifyDiagnosticRotation();
    }

    private async Task VerifyAlgorithmAttemptAsync(string output)
    {
        string directory = Path.Combine(store.DirectoryPath, "algorithm-attempt");
        var fixture = new CompactTimerStore(directory);
        var problem = new CompactPlannedProblem(242, "有效的字母异位词", "哈希表");
        var nextProblem = new CompactPlannedProblem(49, "字母异位词分组", "哈希表");
        var goal = new CompactGoal("algorithm-fixture", "算法题", "active", ProgressMode: "Algorithm");
        var task = new CompactTask("algorithm-task", goal.Title, "pending", PlanDate: displayedDay,
            GoalId: goal.Id, PlannedProblems: [problem, nextProblem]);
        fixture.Save(new(fixture.LoadPlatformUrl(), "fixture-device", [task], [], null, [goal]));

        var requests = new List<CompactAlgorithmAttemptRequest>();
        CompactTask saved = task;
        CompactPlatformClient CreateClient(string url) => new(url, new VerificationHttpHandler(async (request, cancellationToken) =>
        {
            string route = request.RequestUri!.AbsolutePath.Split("/api/")[^1];
            if (route == "session")
                return JsonResponse(HttpStatusCode.OK, """{"csrfToken":"fixture"}""");
            if (route == "planning/algorithm-attempts")
            {
                var attempt = await request.Content!.ReadFromJsonAsync<CompactAlgorithmAttemptRequest>(cancellationToken)
                    ?? throw new InvalidDataException("缺少算法作答请求。");
                requests.Add(attempt);
                saved = saved with
                {
                    Version = saved.Version + 1,
                    AlgorithmAttempts = [.. saved.AlgorithmAttempts ?? [],
                        new(attempt.AttemptId, attempt.Number, attempt.Outcome)]
                };
                return JsonResponse(HttpStatusCode.OK,
                    JsonSerializer.Serialize(saved, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
            if (route == "planning/algorithm-carryover" || route == "planning")
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(
                    new CompactPlanning([saved], [goal]), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            if (route == "planning/time-entries")
                return JsonResponse(HttpStatusCode.OK, "[]");
            throw new InvalidOperationException($"未预期的算法结果请求 {route}");
        }));
        var window = new CompactTimerWindow(directory, CreateClient);
        window.SelectTask(task);
        window.UpdateDisplay();
        window.Start_Click(window, new RoutedEventArgs());
        await window.ProcessAlgorithmResultAsync(window.AlgorithmCorrectButton);
        var queued = fixture.Load();
        if (queued.PendingAlgorithmAttempts is not [{ } firstPending] ||
            firstPending.Request.Outcome != "correct" || queued.Tasks.Single().AlgorithmAttempts is not null ||
            window.selectedAlgorithmProblemNumber != nextProblem.Number ||
            window.state.Active?.AlgorithmProblemNumber != nextProblem.Number ||
            window.AlgorithmProblemCycleButton.IsEnabled ||
            window.AlgorithmProblemCycleButton.Content as string != "#49 待做1" ||
            window.CompactIndicator.Background != Brushes.LimeGreen ||
            window.state.Active is null)
            throw new InvalidDataException("离线结果应写入本地、把活动计时归给下一题并锁定切题按钮。");
        window.platformReachability = PlatformReachability.Offline;
        window.UpdateDisplay();
        if (window.PlatformConnectionIndicator.Fill != Brushes.IndianRed ||
            window.PlatformConnectionIndicator.Fill == window.CompactIndicator.Background)
            throw new InvalidDataException("中台连接红灯应与本地计时绿灯分别显示。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-queued-running.png"));

        window.Close();
        var resumed = new CompactTimerWindow(directory, CreateClient);
        await resumed.SyncAsync();
        var completed = fixture.Load();
        if (requests.Count != 1 || requests[0].AttemptId != firstPending.Request.AttemptId ||
            requests[0].WorkDate != displayedDay || requests[0].GoalId != goal.Id ||
            completed.PendingAlgorithmAttempts?.Length != 0 || completed.Tasks.Single().AlgorithmAttempts is not
                [{ Outcome: "correct" }] || resumed.PlatformConnectionIndicator.Fill != Brushes.SteelBlue ||
            resumed.CompactIndicator.Background != Brushes.White)
            throw new InvalidDataException("重启联网后应以同一提交标识自动补传并清除本地待同步记录。");

        resumed.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-synced.png"));
        resumed.Close();
    }

    private void VerifyContinuousTotals(string output)
    {
        var fixture = new CompactTimerStore(Path.Combine(store.DirectoryPath, "continuous"));
        var platform = fixture.LoadPlatformUrl();
        string today = CompactBusinessDay.Current();
        string yesterday = CompactBusinessDay.Format(DateOnly.ParseExact(today, "yyyy-MM-dd").AddDays(-1));
        var goal = new CompactGoal("goal", "心核汇总", "active");
        var oldTask = new CompactTask("old", goal.Title, "completed", PlanDate: yesterday, GoalId: goal.Id);
        var newTask = new CompactTask("new", goal.Title, "active", PlanDate: today, GoalId: goal.Id);
        var independent = new CompactTask("independent", "独立任务", "active", PlanDate: yesterday);
        var now = DateTimeOffset.UtcNow;
        var pending = new CompactEntry("snapshot", newTask.Id, goal.Title, "fixture", now.AddSeconds(-120), now,
            120, goal.Id, today, true);
        fixture.Save(new(platform, "fixture", [oldTask, newTask, independent], [pending], null, [goal],
        [
            new("old-entry", oldTask.Id, goal.Title, null, null, 3600, yesterday),
            new("snapshot", newTask.Id, goal.Title, null, null, 60, today),
            new("independent-entry", independent.Id, independent.Title, null, null, 90, yesterday)
        ]));

        var window = new CompactTimerWindow(fixture.DirectoryPath);
        window.displayedDay = yesterday;
        window.SelectTask(oldTask);
        window.RefreshIdleSelection();
        window.UpdateDisplay();
        if (window.selectedTask?.Id != newTask.Id || window.GetTotalSeconds() != 3720 ||
            window.GetTotalSeconds(today) != 120 || window.Counter.Text != "00:02")
            throw new InvalidDataException("凌晨切日应保留目标并累计历史时长。");

        window.MoveCurrentTask(-1);
        window.MoveCurrentTask(1);
        if (window.selectedTask?.Id != newTask.Id || window.GetTotalSeconds() != 3720)
            throw new InvalidDataException("切回目标后应保留跨日累计并对检查点去重。");

        window.displayedDay = yesterday;
        window.SelectTask(independent);
        window.RefreshIdleSelection();
        window.UpdateDisplay();
        if (window.selectedTask?.Id != independent.Id || window.GetTotalSeconds() != 90)
            throw new InvalidDataException("独立任务跨日应保留原任务和累计时长。");
        window.SelectTask(newTask);

        var (boundary, _) = CompactBusinessDay.Range(today, TimeZoneInfo.Local);
        window.state = window.state with
        {
            Active = new("crossing", oldTask.Id, goal.Title, boundary.AddSeconds(-30),
                boundary.AddSeconds(30), 60, goal.Id, TimeZoneInfo.Local.Id, true)
        };
        var pieces = CompactBusinessDay.CreateEntries(window.state.Active!, "fixture").ToArray();
        window.UpdateDisplay();
        if (pieces.Length != 2 || pieces[0].PlanDate != yesterday || pieces[1].PlanDate != today ||
            pieces.Any(piece => piece.DurationSeconds != 30) || window.GetTotalSeconds() != 3780 ||
            window.GetTotalSeconds(today) != 150 || window.Counter.Text != "00:02")
            throw new InvalidDataException("跨四点分段应按当天显示并保留跨天累计。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".continuous.png"));
        window.state = window.state with { Active = null };
        window.Close();
    }

    private async Task VerifyAlgorithmCarryoverSyncAsync()
    {
        string directory = Path.Combine(store.DirectoryPath, "algorithm-carryover-sync");
        var fixture = new CompactTimerStore(directory);
        string today = CompactBusinessDay.Current();
        var problem = new CompactPlannedProblem(49, "字母异位词分组", "哈希表");
        var goal = new CompactGoal("carryover-goal", "算法题", "active", ProgressMode: "Algorithm");
        var task = new CompactTask("carryover-task", goal.Title, "pending", PlanDate: today,
            GoalId: goal.Id, PlannedProblems: [problem]);
        var planning = new CompactPlanning([task], [goal]);
        var routes = new List<(string Route, HttpMethod Method)>();
        var window = new CompactTimerWindow(directory, url => new CompactPlatformClient(url,
            new VerificationHttpHandler((request, _) =>
            {
                string route = request.RequestUri!.AbsolutePath.Split("/api/")[^1];
                routes.Add((route, request.Method));
                if (route == "session")
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"csrfToken":"fixture"}"""));
                if (route is "planning/algorithm-carryover" or "planning")
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(planning,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web))));
                if (route == "planning/time-entries")
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, "[]"));
                throw new InvalidOperationException($"未预期的补题同步请求 {route}");
            })));

        await window.SyncAsync();
        await window.SyncAsync();
        if (!routes.Contains(("planning/algorithm-carryover", HttpMethod.Post)) ||
            routes.Count(item => item.Route == "planning/algorithm-carryover") != 1 ||
            routes.Count(item => item.Route == "planning" && item.Method == HttpMethod.Get) != 1 ||
            window.AvailableTasks().Single().PlannedProblems?.Single().Number != 49)
            throw new InvalidDataException("MTimer 每个业务日应只执行一次补题同步，随后读取当天题单。");
        window.Close();
    }

    private async Task VerifyAlgorithmAutoAdvanceAsync(string output)
    {
        string directory = Path.Combine(store.DirectoryPath, "algorithm-auto-advance");
        var fixture = new CompactTimerStore(directory);
        string today = CompactBusinessDay.Current();
        var firstProblem = new CompactPlannedProblem(242, "有效的字母异位词", "哈希表");
        var secondProblem = new CompactPlannedProblem(49, "字母异位词分组", "哈希表");
        var thirdProblem = new CompactPlannedProblem(70, "爬楼梯", "DP");
        var goal = new CompactGoal("advance-goal", "算法题", "active", ProgressMode: "Algorithm");
        var algorithmTask = new CompactTask("advance-algorithm", goal.Title, "pending", PlanDate: today,
            GoalId: goal.Id, Priority: 1, PlannedProblems: [firstProblem, secondProblem, thirdProblem]);
        var ordinaryTask = new CompactTask("advance-ordinary", "下一项任务", "pending", PlanDate: today, Priority: 2);
        fixture.Save(new(fixture.LoadPlatformUrl(), "fixture-device", [algorithmTask, ordinaryTask], [], null, [goal]));

        CompactTask savedTask = algorithmTask;
        var window = new CompactTimerWindow(directory, url => new CompactPlatformClient(url,
            new VerificationHttpHandler(async (request, cancellationToken) =>
            {
                string route = request.RequestUri!.AbsolutePath.Split("/api/")[^1];
                if (route == "session")
                    return JsonResponse(HttpStatusCode.OK, """{"csrfToken":"fixture"}""");
                if (route != "planning/tasks/advance-algorithm/algorithm-attempts")
                    throw new InvalidOperationException($"未预期的自动推进请求 {route}");

                var attempt = await request.Content!.ReadFromJsonAsync<CompactAlgorithmAttemptRequest>(cancellationToken)
                    ?? throw new InvalidDataException("缺少算法作答请求。");
                var problem = (savedTask.PlannedProblems ?? []).Single(item => item.Number == attempt.Number);
                savedTask = savedTask with
                {
                    Version = savedTask.Version + 1,
                    AlgorithmAttempts = [.. savedTask.AlgorithmAttempts ?? [],
                        new(attempt.AttemptId, problem.Number, attempt.Outcome)]
                };
                var responseTask = new
                {
                    savedTask.Id,
                    savedTask.Title,
                    savedTask.Status,
                    savedTask.Version,
                    savedTask.Progress,
                    savedTask.PlanDate,
                    savedTask.GoalId,
                    savedTask.Priority,
                    savedTask.PlannedProblems,
                    AlgorithmAttempts = (savedTask.AlgorithmAttempts ?? []).Select(item => new
                    {
                        Problem = savedTask.PlannedProblems!.Single(problem => problem.Number == item.Number),
                        item.Outcome,
                        item.AttemptId
                    }).ToArray()
                };
                return JsonResponse(HttpStatusCode.OK,
                    JsonSerializer.Serialize(responseTask, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            })));

        window.SelectTask(algorithmTask);
        window.UpdateDisplay();
        window.Start_Click(window, new RoutedEventArgs());
        if (!window.Checkpoint(TimeSpan.FromMinutes(15)))
            throw new InvalidDataException("15 分钟应保存计时快照。");
        window.StopSession(TimeSpan.FromMinutes(15));
        if (fixture.Load().Tasks.Single(task => task.Id == algorithmTask.Id) is not
                { Status: "pending", AlgorithmAttempts: null } ||
            fixture.Load().Outbox.Single() is not
                { DurationSeconds: 900, AlgorithmProblemNumber: 242 })
            throw new InvalidDataException("15 分钟只应记录任务时间，不应自动完成算法题。");

        window.Start_Click(window, new RoutedEventArgs());
        await window.ProcessAlgorithmResultAsync(window.AlgorithmCorrectButton);
        if (window.selectedAlgorithmProblemNumber != secondProblem.Number || window.state.Active is null ||
            window.state.Active.AlgorithmProblemNumber != secondProblem.Number ||
            window.AlgorithmProblemCycleButton.IsEnabled ||
            window.AlgorithmProblemCycleButton.Content as string != "#49 待做2" ||
            window.AlgorithmProblemCycleButton.ToolTip is not string remainingTooltip ||
            remainingTooltip.Contains("#242", StringComparison.Ordinal) ||
            window.state.Tasks.Single(task => task.Id == algorithmTask.Id).AlgorithmAttempts is not null ||
            window.state.PendingAlgorithmAttempts?.Length != 1 ||
            window.CurrentTaskState.Foreground != Brushes.DarkGoldenrod ||
            window.CompactIndicator.Background != Brushes.LimeGreen)
            throw new InvalidDataException("登记正确后应从题单隐藏已结算题、把计时续到下一题并锁定切题按钮。");

        window.AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (window.selectedAlgorithmProblemNumber != secondProblem.Number ||
            window.AlgorithmProblemCycleButton.IsEnabled)
            throw new InvalidDataException("计时期间不得切换当前算法题。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-question-timing-running.png"));

        window.StopSession(TimeSpan.FromSeconds(120));
        if (window.state.Active is not null || !window.AlgorithmProblemCycleButton.IsEnabled ||
            fixture.Load().Outbox.Single(entry => entry.AlgorithmProblemNumber == secondProblem.Number)
                .DurationSeconds != 120)
            throw new InvalidDataException("暂停应保存当前题目的两分钟并重新启用题号切换。");
        window.AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (window.selectedAlgorithmProblemNumber != thirdProblem.Number ||
            window.AlgorithmProblemCycleButton.Content as string != "#70 待做1")
            throw new InvalidDataException("暂停后循环题目应显示包含当前题目的待做数量。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-last-question.png"));
        window.AlgorithmProblemCycleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (window.selectedAlgorithmProblemNumber != secondProblem.Number ||
            window.AlgorithmProblemCycleButton.ToolTip is not string unansweredTooltip ||
            unansweredTooltip.Contains("#242", StringComparison.Ordinal))
            throw new InvalidDataException("题目循环不应返回已正确结算的题目。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-auto-advance.png"));

        window.Start_Click(window, new RoutedEventArgs());
        await window.ProcessAlgorithmResultAsync(window.AlgorithmIncorrectButton);
        if (window.selectedAlgorithmProblemNumber != thirdProblem.Number || window.state.Active is null ||
            window.state.Active.AlgorithmProblemNumber != thirdProblem.Number ||
            window.AlgorithmProblemCycleButton.Content as string != "#70 待做1" ||
            window.state.Tasks.Single(task => task.Id == algorithmTask.Id).AlgorithmAttempts is not null ||
            window.state.PendingAlgorithmAttempts?.Length != 2)
            throw new InvalidDataException("登记错误后应立即本地结算并继续显示最后一题。");

        await window.ProcessAlgorithmResultAsync(window.AlgorithmNeedsReviewButton);
        if (window.selectedTask?.Id != ordinaryTask.Id || window.state.Active is not null ||
            window.AlgorithmProblemCycleButton.Visibility != Visibility.Collapsed ||
            window.AlgorithmResultButtons.Visibility != Visibility.Collapsed ||
            window.statusMessage != "作答已保存，计时已暂停" ||
            window.state.Tasks.Single(task => task.Id == algorithmTask.Id) is not
                { Status: "pending", AlgorithmAttempts: null } ||
            window.state.PendingAlgorithmAttempts?.Length != 3 ||
            fixture.Load().Outbox.Single(entry => entry.AlgorithmProblemNumber == firstProblem.Number)
                .DurationSeconds != 900 ||
            fixture.Load().Outbox.Single(entry => entry.AlgorithmProblemNumber == secondProblem.Number)
                .DurationSeconds != 120)
            throw new InvalidDataException("当天最后一道算法题登记非最优解后应结算、暂停计时并选择下一任务。");

        window.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-queue-complete.png"));
        window.SelectTask(window.state.Tasks.Single(task => task.Id == algorithmTask.Id));
        window.UpdateDisplay();
        if (window.selectedTask is not null || window.CurrentTaskName.Text != FreeStudyTitle ||
            window.AlgorithmProblemCycleButton.Visibility != Visibility.Collapsed ||
            window.AlgorithmResultButtons.Visibility != Visibility.Collapsed)
            throw new InvalidDataException("重新切到已答完的算法任务时应跳过该任务并隐藏算法控件。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".algorithm-question-hidden.png"));
        window.Close();
    }

    private async Task VerifyDailyRecoveryAsync(string output)
    {
        var fixture = new CompactTimerStore(Path.Combine(store.DirectoryPath, "daily-recovery"));
        var platform = fixture.LoadPlatformUrl();
        string day = CompactBusinessDay.Current();
        var (from, until) = CompactBusinessDay.Range(day, TimeZoneInfo.Local);
        var start = from.AddHours(1);
        var task = new CompactTask("daily-task", "心核汇总", "active", PlanDate: day);
        var session = new ActiveSession("daily-session", task.Id, task.Title, start, start, 0,
            TimeZoneId: TimeZoneInfo.Local.Id, IsCheckpoint: true);
        fixture.Save(new(platform, "daily-device", [task], [], null));
        var manual = new CompactRecordedEntry("manual", task.Id, task.Title, null, null, 420, day);
        var uploads = new List<CompactEntry>();
        CompactRecordedEntry? uploaded = null;
        bool offline = false;
        TaskCompletionSource? uploadStarted = null;
        TaskCompletionSource? releaseUpload = null;
        CompactPlatformClient CreateClient(string url) => new(url,
            new VerificationHttpHandler(async (request, cancellationToken) =>
            {
                string path = request.RequestUri!.AbsolutePath.Split("/api/")[^1];
                if (path == "planning")
                    return JsonResponse(offline ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK,
                        JsonSerializer.Serialize(new CompactPlanning([task])));
                if (path == "session") return JsonResponse(HttpStatusCode.OK, """{"csrfToken":"fixture"}""");
                if (path == "planning/time-entries" && request.Method == HttpMethod.Get)
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(
                        uploaded is null ? new[] { manual } : new[] { manual, uploaded },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                if (path != "planning/time-checkpoints")
                    throw new InvalidDataException($"未预期的检查点请求 {path}");

                var checkpoint = await request.Content!.ReadFromJsonAsync<CompactCheckpointRequest>(cancellationToken)
                    ?? throw new InvalidDataException("未收到检查点请求。");
                uploads.Add(checkpoint.Entry);
                if (releaseUpload is not null)
                {
                    uploadStarted?.SetResult();
                    await releaseUpload.Task;
                }
                uploaded = ToRecorded(checkpoint.Entry);
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new CompactGoalTimeResult(null, uploaded),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }));

        var window = new CompactTimerWindow(fixture.DirectoryPath, CreateClient);
        window.algorithmCarryoverCheckedDate = CompactBusinessDay.Current();
        await window.SyncAsync();
        window.SelectTask(task);
        window.UpdateDisplay();
        if (window.Counter.Text != "00:07" || fixture.Load().RecordedEntries?.Single() != manual)
            throw new InvalidDataException("启动同步应读取并保存当天已有投入。");

        window.state = window.state with { Active = session };
        if (window.Checkpoint(TimeSpan.FromSeconds(59)) || !window.Checkpoint(TimeSpan.FromSeconds(60)))
            throw new InvalidDataException("活跃会话应在满一分钟后入队。");
        uploadStarted = new();
        releaseUpload = new();
        var syncing = window.SyncAsync();
        await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (!window.Checkpoint(TimeSpan.FromSeconds(120)))
            throw new InvalidDataException("活跃会话应在下一分钟再次入队。");
        releaseUpload.SetResult();
        await syncing;
        releaseUpload = null;
        if (fixture.Load().Outbox.Single().DurationSeconds != 120 || uploads.Single().DurationSeconds != 60)
            throw new InvalidDataException("旧上传响应不得移除正在排队的更新检查点。");
        if (window.Checkpoint(TimeSpan.FromSeconds(145)))
            throw new InvalidDataException("不足一分钟的尾数应先留在活动检查点。");

        // 模拟进程丢弃内存状态，隔离进程退出时不能再由旧窗口执行结算。
        window.state = window.state with { Active = null };
        window.Close();
        offline = true;
        var reopened = new CompactTimerWindow(fixture.DirectoryPath, CreateClient);
        reopened.algorithmCarryoverCheckedDate = CompactBusinessDay.Current();
        await reopened.SyncAsync();
        if (reopened.selectedTask?.Id != task.Id || reopened.GetTotalSeconds() != 565 ||
            reopened.Counter.Text != "00:09" || fixture.Load().Outbox.Single().DurationSeconds != 145 ||
            fixture.Load().Active is not null)
            throw new InvalidDataException("断网重开应恢复任务和最后检查点，合并同 ID 的中台快照。");
        if (!ReadDiagnostics(fixture.DirectoryPath).Any(item =>
            item.GetProperty("eventName").GetString() == "sync.failed"))
            throw new InvalidDataException("断网失败应写入诊断日志。");
        reopened.SaveVerificationPng(Path.ChangeExtension(output, ".daily-recovery.png"));

        offline = false;
        await reopened.SyncAsync();
        if (uploads.Count != 2 || uploads[0].Id != uploads[1].Id || uploads[1].DurationSeconds != 145 ||
            reopened.GetTotalSeconds() != 565 || fixture.Load().Outbox.Count != 0)
            throw new InvalidDataException("恢复同步应以同一 ID 上传尾数且累计保持不变。");

        var crossing = session with { StartedAt = until.AddSeconds(-30), Checkpoint = until.AddSeconds(31), Seconds = 61 };
        var pieces = CompactBusinessDay.CreateEntries(crossing, "daily-device").ToArray();
        if (pieces.Length != 2 || pieces[0].PlanDate != day || pieces[0].Id == pieces[1].Id ||
            pieces[0].DurationSeconds != 30 || pieces[1].DurationSeconds != 31)
            throw new InvalidDataException("活动检查点跨凌晨四点应生成两个独立业务日的稳定 ID。");

        reopened.state = reopened.state with { Active = session with { Id = "short" } };
        reopened.Checkpoint(TimeSpan.FromSeconds(59));
        if (reopened.GetTotalSeconds(day) != 565 || fixture.Load().Outbox.Count != 0)
            throw new InvalidDataException("不足一分钟的会话不应显示或入队。");
        reopened.StopSession(TimeSpan.FromSeconds(59));
        if (fixture.Load().Active is not null || fixture.Load().Outbox.Count != 0)
            throw new InvalidDataException("不足一分钟停止时应丢弃会话。");

        reopened.state = reopened.state with { Active = session with { Id = "minute" } };
        reopened.StopSession(TimeSpan.FromSeconds(60));
        if (fixture.Load().Outbox.Single() is not { DurationSeconds: 60, IsCheckpoint: true })
            throw new InvalidDataException("满一分钟停止时应保存计时。");

        var recoveryStore = new CompactTimerStore(Path.Combine(store.DirectoryPath, "short-recovery"));
        string recoveryPlatform = recoveryStore.LoadPlatformUrl();
        recoveryStore.Save(new(recoveryPlatform, "daily-device", [task], [],
            session with { Seconds = 59, Checkpoint = start.AddSeconds(59) }));
        var shortRecovery = new CompactTimerWindow(recoveryStore.DirectoryPath);
        if (recoveryStore.Load() is not { Active: null, Outbox.Count: 0 })
            throw new InvalidDataException("异常恢复不足一分钟的会话时不应生成记录。");
        shortRecovery.Close();
    }

    private async Task VerifySyncAsync(string output)
    {
        var fixture = new CompactTimerStore(Path.Combine(store.DirectoryPath, "sync"));
        var platform = fixture.LoadPlatformUrl();
        var now = DateTimeOffset.UtcNow;
        var cachedTask = new CompactTask("cached", "缓存中的任务", "active", PlanDate: displayedDay);
        var cachedGoal = new CompactGoal("cached-goal", "缓存中的长期目标", "active");
        fixture.Save(new(platform, "fixture-device", [cachedTask], [], null, [cachedGoal]));

        int planningRequests = 0;
        var responses = new Queue<HttpStatusCode>();
        var uploads = new List<string>();
        bool rejectFirstEntry = true;
        var window = new CompactTimerWindow(fixture.DirectoryPath, url =>
            new CompactPlatformClient(url, new VerificationHttpHandler(async (request, cancellationToken) =>
            {
                string route = request.RequestUri!.AbsolutePath.Split("/api/")[^1];
                switch (route)
                {
                    case "planning":
                        planningRequests++;
                        var status = responses.Dequeue();
                        if (status == HttpStatusCode.RequestTimeout)
                            throw new TaskCanceledException("模拟客户端请求超时");
                        return JsonResponse(status, """
                            {"tasks":[{"id":"remote","title":"同步后的任务","status":"active"}],"goals":[]}
                            """);
                    case "session":
                        return JsonResponse(HttpStatusCode.OK, """{"csrfToken":"PRIVATE-CSRF"}""");
                    case "planning/time-entries":
                        if (request.Method == HttpMethod.Get) return JsonResponse(HttpStatusCode.OK, "[]");
                        var entry = await request.Content!.ReadFromJsonAsync<CompactEntry>(cancellationToken);
                        uploads.Add(entry!.Id);
                        return JsonResponse(rejectFirstEntry && entry.Id == "first"
                            ? HttpStatusCode.Conflict : HttpStatusCode.OK, "{}");
                    default:
                        throw new InvalidOperationException($"未预期的验证请求 {route}");
                }
            })));
        window.algorithmCarryoverCheckedDate = CompactBusinessDay.Current();

        responses.Enqueue(HttpStatusCode.RequestTimeout);
        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        await window.SyncAsync();
        window.VerifySyncDisplay("已进行0分钟", red: false);
        var firstFailure = ReadDiagnostics(fixture.DirectoryPath).Single();
        if (firstFailure.GetProperty("eventName").GetString() != "sync.failed" ||
            firstFailure.GetProperty("stage").GetString() != "读取规划" ||
            firstFailure.GetProperty("cause").GetString() != "request_timeout" ||
            firstFailure.GetProperty("failures").GetInt32() != 1 ||
            firstFailure.GetProperty("pending").GetInt32() != 0)
            throw new InvalidDataException("首次请求超时应在界面亮红灯之前写入诊断记录。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".sync-first-failure.png"));

        for (int tick = 0; tick < 9; tick++) await window.PulseAsync();
        if (planningRequests != 1) throw new InvalidDataException("第十次时钟触发前不应自动重试。");
        await window.PulseAsync();
        if (planningRequests != 2) throw new InvalidDataException("第十次时钟触发应自动重试。");
        window.VerifySyncDisplay("已进行0分钟", red: false);
        await window.SyncAsync();
        window.VerifySyncDisplay("同步异常", red: true);
        if (window.CompactIndicator.Background != Brushes.White)
            throw new InvalidDataException("空闲时的同步异常不应改变计时状态灯。");
        if (!ReadDiagnostics(fixture.DirectoryPath).Any(item =>
                item.GetProperty("eventName").GetString() == "sync.failed" &&
                item.GetProperty("failures").GetInt32() == SyncWarningThreshold &&
                item.GetProperty("httpStatus").GetInt32() == (int)HttpStatusCode.ServiceUnavailable))
            throw new InvalidDataException("达到红灯阈值时应记录失败次数及 HTTP 状态。");
        if (window.AvailableTasks().Single() != cachedTask || window.state.Goals?.Single() != cachedGoal ||
            fixture.Load().Tasks.Single() != cachedTask || fixture.Load().Goals?.Single() != cachedGoal)
            throw new InvalidDataException("失败时应保留内存及磁盘中的规划缓存。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".sync-failed.png"));

        var first = new CompactEntry("first", null, "PRIVATE-TASK-TITLE", "fixture-device", now.AddSeconds(-2), now, 2);
        var second = first with { Id = "second" };
        window.state = window.state with { Outbox = [first, second] };
        fixture.Save(window.state);
        window.UpdateDisplay();
        window.VerifySyncDisplay("同步异常 · 计时待上传 2", red: true);
        window.SaveVerificationPng(Path.ChangeExtension(output, ".sync-pending.png"));

        responses.Enqueue(HttpStatusCode.OK);
        await window.SyncAsync();
        window.VerifySyncDisplay("同步异常 · 计时待上传 1", red: true);
        if (!uploads.SequenceEqual(["first", "second"]) || !fixture.Load().Outbox.SequenceEqual([first]))
            throw new InvalidDataException("部分上传时应保留中台拒绝的原记录，并继续上传后续记录。");
        if (!ReadDiagnostics(fixture.DirectoryPath).Any(item =>
                item.GetProperty("eventName").GetString() == "sync.upload_rejected" &&
                item.GetProperty("httpStatus").GetInt32() == (int)HttpStatusCode.Conflict))
            throw new InvalidDataException("上传拒绝应保留 HTTP 状态。");

        rejectFirstEntry = false;
        responses.Enqueue(HttpStatusCode.OK);
        await window.SyncAsync();
        window.VerifySyncDisplay("已进行0分钟", red: false);
        if (!uploads.SequenceEqual(["first", "second", "first"]) || fixture.Load().Outbox.Count != 0 ||
            fixture.Load().Tasks.Single().Id != "remote" || window.consecutiveSyncFailures != 0)
            throw new InvalidDataException("恢复后应以原 ID 补传、刷新缓存、清空队列并重置失败次数。");
        if (!ReadDiagnostics(fixture.DirectoryPath).Any(item =>
                item.GetProperty("eventName").GetString() == "sync.recovered" &&
                item.GetProperty("pending").GetInt32() == 0))
            throw new InvalidDataException("完整同步成功后应记录恢复事件及剩余待上传数量。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".sync-recovered.png"));

        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        await window.SyncAsync();
        window.VerifySyncDisplay("已进行0分钟", red: false);

        window.state = window.state with { Outbox = [first] };
        fixture.Save(window.state);
        window.UpdateDisplay();
        window.VerifySyncDisplay("计时待上传 1", red: false);
        string blockedStorePath = Path.Combine(fixture.DirectoryPath, "compact-timer.json.tmp");
        Directory.CreateDirectory(blockedStorePath);
        responses.Enqueue(HttpStatusCode.OK);
        await window.SyncAsync();
        window.VerifySyncDisplay("本地保存失败 · 计时待上传 1", red: true);
        if (window.CompactIndicator.Background != Brushes.White)
            throw new InvalidDataException("空闲时本地保存错误不应把计时状态灯显示为正在计时。");
        if (!fixture.Load().Outbox.SequenceEqual([first]))
            throw new InvalidDataException("本地保存失败时应保留磁盘上的待上传记录。");
        if (!ReadDiagnostics(fixture.DirectoryPath).Any(item =>
                item.GetProperty("stage").GetString() == "保存规划缓存" &&
                item.GetProperty("cause").GetString() is "access_denied" or "io_error" &&
                item.GetProperty("pending").GetInt32() == 1))
            throw new InvalidDataException("同步日志应区分本地写入失败并保留队列数量。");

        string logPath = Path.Combine(fixture.DirectoryPath, "logs", CompactTimerDiagnostics.FileName);
        string content = File.ReadAllText(logPath);
        if (content.Contains("PRIVATE-CSRF") || content.Contains("PRIVATE-TASK-TITLE") ||
            content.Contains(platform))
            throw new InvalidDataException("诊断日志不应包含凭据、任务内容或配置地址。");

        Directory.Delete(blockedStorePath);
        File.Move(logPath, logPath + ".checked");
        Directory.CreateDirectory(logPath);
        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        await window.SyncAsync();
        responses.Enqueue(HttpStatusCode.OK);
        await window.SyncAsync();
        window.VerifySyncDisplay("已进行0分钟", red: false);
        if (fixture.Load().Outbox.Count != 0 || uploads.Last() != "first")
            throw new InvalidDataException("诊断日志不可写时应继续同步和补传。");
        window.Start_Click(window, new RoutedEventArgs());
        if (fixture.Load().Active is null || !window.elapsed.IsRunning)
            throw new InvalidDataException("诊断日志不可写时仍应能开始计时并保存检查点。");
        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        await window.SyncAsync();
        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        await window.SyncAsync();
        responses.Enqueue(HttpStatusCode.ServiceUnavailable);
        await window.SyncAsync();
        window.VerifySyncDisplay("同步异常", red: true);
        if (window.state.Active is null || window.CompactIndicator.Background != Brushes.LimeGreen)
            throw new InvalidDataException("连续同步失败时，活动计时应保持绿灯。");
        window.SaveVerificationPng(Path.ChangeExtension(output, ".sync-failed-running.png"));
        window.StopSession();
        if (fixture.Load().Active is not null)
            throw new InvalidDataException("诊断日志不可写时仍应能停止和保存计时。");
        Directory.Delete(logPath);
        File.Move(logPath + ".checked", logPath);
    }

    private void VerifyDiagnosticRotation()
    {
        string directory = Path.Combine(store.DirectoryPath, "log-rotation");
        string logPath = Path.Combine(directory, "logs", CompactTimerDiagnostics.FileName);
        var log = new CompactTimerDiagnostics(directory);
        log.Write("timer.save_failed", "保存计时检查点", "继续计时", new IOException());
        log.Write("timer.save_failed", "保存计时检查点", "继续计时", new IOException());
        if (ReadDiagnostics(directory).Length != 1)
            throw new InvalidDataException("一分钟内同类检查点失败应限频。");

        string fullLog = "{\"padding\":\"" + new string('x', (int)CompactTimerDiagnostics.MaxFileBytes - 15) + "\"}\n";
        File.WriteAllText(logPath, fullLog);
        log.Write("sync.recovered", "同步规划和计时", "完成同步", force: true);
        if (new FileInfo(logPath + ".1").Length != CompactTimerDiagnostics.MaxFileBytes ||
            ReadDiagnostics(directory).Single().GetProperty("eventName").GetString() != "sync.recovered")
            throw new InvalidDataException("达到日志大小上限后应先轮转，随后写入新事件。");
    }

    private static JsonElement[] ReadDiagnostics(string directory) =>
        File.ReadLines(Path.Combine(directory, "logs", CompactTimerDiagnostics.FileName))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    private void VerifySyncDisplay(string message, bool red)
    {
        if (CurrentTaskState.Text != message || (CurrentTaskState.Foreground == Brushes.IndianRed) != red)
            throw new InvalidDataException(
                $"同步界面状态应显示「{message}」、实际为「{CurrentTaskState.Text}」。");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class VerificationHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    private void SaveVerificationPng(string output)
    {
        RootBorder.Measure(new Size(256, 118));
        RootBorder.Arrange(new Rect(0, 0, 256, 118));
        RootBorder.UpdateLayout();
        var bitmap = new RenderTargetBitmap(256, 118, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(RootBorder);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(output);
        encoder.Save(stream);
    }
}
