using System.Diagnostics;
using System.IO;
using System.Net.Http;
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
    private readonly CompactTimerStore store;
    private CompactState state;
    private CompactTask? selectedTask;
    private CompactGoal? selectedGoal;
    private const string FreeStudyTitle = "自由学习";
    private string displayedDay = CompactBusinessDay.Current();
    private string? platformUrl;
    private string? configurationError;
    private string? statusMessage;
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch elapsed = new();
    private bool syncing;
    private bool closed;
    private int ticks;
    private long lastSeconds;

    public CompactTimerWindow() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCodexCore", "MTimer")) { }

    internal CompactTimerWindow(string directory)
    {
        store = new CompactTimerStore(directory);
        state = store.Load();
        InitializeComponent();
        if (state.Active is { } recovered)
        {
            var next = QueueSession(recovered);
            store.Save(next);
            state = next;
        }
        ConfigurePlatform();
        SelectTask(null);
        pulse.Tick += Pulse_Tick;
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
        try
        {
            platformUrl = store.LoadPlatformUrl();
            if (state.Outbox.Count > 0 &&
                (string.IsNullOrWhiteSpace(state.PlatformUrl) ||
                 !string.Equals(state.PlatformUrl.TrimEnd('/') + "/", platformUrl, StringComparison.OrdinalIgnoreCase)))
            {
                configurationError = "待上传记录属于其他地址，请先核对配置。";
                return;
            }
            if (state.PlatformUrl != platformUrl)
            {
                state = state with { PlatformUrl = platformUrl, Tasks = [], Goals = [] };
                store.Save(state);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            configurationError = "中台配置读取失败，请检查 platform-config.json。";
        }
    }

    private void PlaceWindow()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
    }

    private CompactTask[] AvailableTasks() =>
        state.Tasks.Where(t => t.PlanDate == displayedDay && t.Status != "cancelled")
            .OrderBy(t => t.Priority).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();

    private void SelectTask(CompactTask? task, CompactGoal? goal = null)
    {
        selectedTask = task;
        selectedGoal = goal;
        CurrentTaskName.Text = task?.Title ?? goal?.Title ?? FreeStudyTitle;
    }

    private void RefreshIdleSelection()
    {
        if (state.Active is not null) return;
        var today = CompactBusinessDay.Current();
        if (displayedDay != today)
        {
            displayedDay = today;
            GoalPickerToggle.IsChecked = false;
            SelectTask(null);
            lastSeconds = 0;
            return;
        }
        if (selectedTask is { } previous)
        {
            selectedTask = AvailableTasks().FirstOrDefault(task => task.Id == previous.Id);
            if (CurrentTaskName.Text.Trim() == previous.Title)
                CurrentTaskName.Text = selectedTask?.Title ?? FreeStudyTitle;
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
        lastSeconds = 0;
        statusMessage = null;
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
        task.PlanDate == CompactBusinessDay.Current() && task.Title == CurrentTaskName.Text.Trim();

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
        lastSeconds = 0;
        statusMessage = null;
        UpdateDisplay();
    }

    private void TaskUpBtn_Click(object sender, RoutedEventArgs e) => MoveCurrentTask(-1);
    private void TaskDownBtn_Click(object sender, RoutedEventArgs e) => MoveCurrentTask(1);

    private void UpdateDisplay()
    {
        RefreshIdleSelection();
        long seconds = state.Active is null ? lastSeconds : (long)elapsed.Elapsed.TotalSeconds;
        Counter.Text = $"{seconds / 60:00}:{seconds % 60:00}";
        CurrentTaskState.Text = configurationError ?? statusMessage ?? $"已进行{seconds / 60}分钟";
        CurrentTaskState.Foreground = configurationError is not null || statusMessage is not null
            ? Brushes.IndianRed : new SolidColorBrush(Color.FromRgb(0x2F, 0xB3, 0x44));
        CompactIndicator.Background = configurationError is not null || statusMessage is not null
            ? Brushes.IndianRed : state.Active is null ? Brushes.White : Brushes.LimeGreen;
        CompactIndicator.ToolTip = configurationError ?? statusMessage ?? (state.Active is null ? "空闲" : "计时中");
        StartButton.IsEnabled = state.Active is null;
        StopButton.IsEnabled = state.Active is not null;
        CurrentTaskName.IsReadOnly = state.Active is not null;
        GoalPickerToggle.IsEnabled = state.Active is null;
        CompleteTaskBtn.IsEnabled = CanComplete();
    }

    private void Checkpoint()
    {
        if (state.Active is not { } active) return;
        state = state with { Active = active with
        {
            Checkpoint = active.StartedAt.Add(elapsed.Elapsed),
            Seconds = (long)elapsed.Elapsed.TotalSeconds
        }};
        store.Save(state);
    }

    private async void Pulse_Tick(object? sender, EventArgs e)
    {
        try
        {
            UpdateDisplay();
            Checkpoint();
            if (++ticks % 10 == 0) await SyncAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            statusMessage = "本地保存失败";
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
            statusMessage = "请输入任务名称";
            UpdateDisplay();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var task = selectedTask is { } current && current.Title == title ? current : null;
        var goalId = task?.GoalId ?? (selectedGoal is { } goal && goal.Title == title ? goal.Id : null);
        state = state with { Active = new(Guid.NewGuid().ToString("N"),
            task?.Id, title, now, now, 0, goalId, TimeZoneInfo.Local.Id) };
        try { store.Save(state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state = state with { Active = null };
            statusMessage = "无法保存计时";
            UpdateDisplay();
            return;
        }
        elapsed.Restart();
        lastSeconds = 0;
        statusMessage = null;
        UpdateDisplay();
    }

    private CompactState QueueSession(ActiveSession session) => state with
    {
        Active = null,
        Outbox = [.. state.Outbox, .. CompactBusinessDay.CreateEntries(session, state.DeviceId)]
    };

    private void StopSession()
    {
        if (state.Active is null) return;
        elapsed.Stop();
        var active = state.Active with
        {
            Checkpoint = state.Active.StartedAt.Add(elapsed.Elapsed),
            Seconds = (long)elapsed.Elapsed.TotalSeconds
        };
        var next = QueueSession(active);
        try { store.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            elapsed.Start();
            statusMessage = "无法保存，计时继续";
            UpdateDisplay();
            return;
        }
        state = next;
        lastSeconds = active.Seconds;
        elapsed.Reset();
        UpdateDisplay();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopSession();
        await SyncAsync();
    }

    private async Task SyncAsync()
    {
        if (syncing || closed || configurationError is not null || platformUrl is null) return;
        syncing = true;
        UpdateDisplay();
        try
        {
            using var client = new CompactPlatformClient(platformUrl);
            var planning = await client.ReadPlanningAsync();
            if (closed) return;
            var refreshed = state with { Tasks = planning.Tasks, Goals = planning.Goals ?? [] };
            store.Save(refreshed);
            state = refreshed;
            bool rejected = false;
            foreach (var entry in state.Outbox.ToArray())
            {
                CompactTask? savedTask;
                try { savedTask = await client.UploadAsync(entry); }
                catch (HttpRequestException ex) when (ex.StatusCode is
                    System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict or
                    System.Net.HttpStatusCode.NotFound)
                {
                    rejected = true;
                    continue;
                }
                if (closed) return;
                var next = state with
                {
                    Outbox = state.Outbox.Where(item => item.Id != entry.Id).ToList(),
                    Tasks = savedTask is null ? state.Tasks
                        : [.. state.Tasks.Where(task => task.Id != savedTask.Id), savedTask]
                };
                store.Save(next);
                state = next;
            }
            statusMessage = rejected ? "部分记录未同步，已保留在本机" : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            ArgumentException or IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException)
        {
            statusMessage = "同步失败，记录保留在本机";
        }
        finally { syncing = false; if (!closed) UpdateDisplay(); }
    }

    private async void Sync_Click(object sender, RoutedEventArgs e) => await SyncAsync();

    private async void CompleteTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!CanComplete() || platformUrl is null || selectedTask is not { } task) return;
        StopSession();
        if (state.Active is not null) return;
        syncing = true;
        UpdateDisplay();
        try
        {
            using var client = new CompactPlatformClient(platformUrl);
            var completed = await client.CompleteAsync(task);
            state = state with { Tasks = state.Tasks.Select(t => t.Id == completed.Id ? completed : t).ToArray() };
            store.Save(state);
            lastSeconds = 0;
            statusMessage = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            ArgumentException or IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException)
        {
            statusMessage = "完成失败，请同步后重试";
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
            statusMessage = "无法打开规划网页";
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

        const string invalid = "{";
        File.WriteAllText(configPath, invalid);
        bool rejected = false;
        try { fixture.LoadPlatformUrl(); }
        catch (JsonException) { rejected = true; }
        if (!rejected || File.ReadAllText(configPath) != invalid)
            throw new InvalidDataException("无效配置应报告错误并保留原文件。");
    }

    internal void RenderVerificationPng(string output)
    {
        VerifyConfigurationAndQueue();
        if (platformUrl is null || configurationError is not null)
            throw new InvalidDataException("中台配置验证失败。");
        var platform = platformUrl;
        string today = displayedDay;
        state = state with
        {
            Tasks =
            [
                new("history", "历史算法题", "active", PlanDate: "2000-01-01"),
                new("cancelled", "已取消任务", "cancelled", PlanDate: today),
                new("fixture", "阅读技术文档", "active", PlanDate: today)
            ],
            Goals =
            [
                new("algorithm", "算法题", "active"),
                new("reading", "技术阅读", "pending"),
                new("finished", "已完成目标", "completed")
            ]
        };
        if (CurrentTaskName.Text != FreeStudyTitle || AvailableTasks().Length != 1)
            throw new InvalidDataException("默认选择或当天任务筛选失败。");
        SaveVerificationPng(output);
        GoalPickerToggle.IsChecked = true;
        if (GoalList.Items.Count != 2) throw new InvalidDataException("长期目标筛选失败。");
        SaveVerificationPng(Path.ChangeExtension(output, ".goals.png"));
        GoalList.SelectedIndex = 0;
        if (selectedGoal is null || state.Outbox.Count != 0 || AvailableTasks().Length != 1)
            throw new InvalidDataException("选择长期目标时不应创建任务或计时。");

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
