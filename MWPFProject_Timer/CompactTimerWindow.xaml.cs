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
            if (recovered.Seconds > 0)
                state.Outbox.Add(new(recovered.Id, recovered.TaskId, recovered.Title, state.DeviceId,
                    recovered.StartedAt, recovered.Checkpoint, recovered.Seconds));
            state = state with { Active = null };
            store.Save(state);
        }
        ConfigurePlatform();
        selectedTask = AvailableTasks().FirstOrDefault();
        CurrentTaskName.Text = selectedTask?.Title ?? "自由学习";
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
                state = state with { PlatformUrl = platformUrl };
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
        state.Tasks.Where(t => t.Status is "pending" or "active").ToArray();

    private void MoveCurrentTask(int direction)
    {
        var tasks = new CompactTask?[] { null }.Concat(AvailableTasks()).ToArray();
        int index = Array.FindIndex(tasks, t => t?.Id == selectedTask?.Id);
        if (index < 0) index = 0;
        StopSession();
        if (state.Active is not null) return;
        selectedTask = tasks[(index + direction + tasks.Length) % tasks.Length];
        CurrentTaskName.Text = selectedTask?.Title ?? "自由学习";
        lastSeconds = 0;
        statusMessage = null;
        UpdateDisplay();
    }

    private void TaskUpBtn_Click(object sender, RoutedEventArgs e) => MoveCurrentTask(-1);
    private void TaskDownBtn_Click(object sender, RoutedEventArgs e) => MoveCurrentTask(1);

    private void UpdateDisplay()
    {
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
        CompleteTaskBtn.IsEnabled = !syncing && configurationError is null &&
            selectedTask is not null && selectedTask.Title == CurrentTaskName.Text.Trim();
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
        string title = CurrentTaskName.Text.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200)
        {
            statusMessage = "请输入任务名称";
            UpdateDisplay();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        state = state with { Active = new(Guid.NewGuid().ToString("N"),
            selectedTask?.Title == title ? selectedTask.Id : null, title, now, now, 0) };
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

    private void StopSession()
    {
        if (state.Active is null) return;
        elapsed.Stop();
        var active = state.Active with
        {
            Checkpoint = state.Active.StartedAt.Add(elapsed.Elapsed),
            Seconds = (long)elapsed.Elapsed.TotalSeconds
        };
        var next = state with { Active = null, Outbox = [.. state.Outbox,
            new(active.Id, active.TaskId, active.Title, state.DeviceId,
                active.StartedAt, active.Checkpoint, active.Seconds)] };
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
            var tasks = await client.ReadTasksAsync();
            if (closed) return;
            bool firstTasks = state.Tasks.Length == 0;
            state = state with { Tasks = tasks };
            if (state.Active is null)
            {
                if (selectedTask is not null)
                    selectedTask = AvailableTasks().FirstOrDefault(t => t.Id == selectedTask.Id);
                else if (firstTasks && CurrentTaskName.Text == "自由学习")
                    selectedTask = AvailableTasks().FirstOrDefault();
                if (selectedTask is not null) CurrentTaskName.Text = selectedTask.Title;
            }
            store.Save(state);
            foreach (var entry in state.Outbox.ToArray())
            {
                await client.UploadAsync(entry);
                if (closed) return;
                state.Outbox.RemoveAll(item => item.Id == entry.Id);
                store.Save(state);
            }
            statusMessage = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            ArgumentException or IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException)
        {
            statusMessage = "同步失败，记录保留在本机";
        }
        finally { syncing = false; UpdateDisplay(); }
    }

    private async void Sync_Click(object sender, RoutedEventArgs e) => await SyncAsync();

    private async void CompleteTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (syncing || configurationError is not null || platformUrl is null ||
            selectedTask is not { } task || task.Title != CurrentTaskName.Text.Trim()) return;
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
            selectedTask = AvailableTasks().FirstOrDefault();
            CurrentTaskName.Text = selectedTask?.Title ?? "自由学习";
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
        if (e.ClickCount == 1 && e.LeftButton == MouseButtonState.Pressed &&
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
        state = state with { Tasks = [new CompactTask("fixture", "阅读技术文档", "active")] };
        selectedTask = null;
        MoveCurrentTask(1);
        if (selectedTask?.Id != "fixture" || new Uri(new Uri(platformUrl), "?page=planning").Query != "?page=planning")
            throw new InvalidDataException("小窗任务切换或网页地址验证失败。");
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
