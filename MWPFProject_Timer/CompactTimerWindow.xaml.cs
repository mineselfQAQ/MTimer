using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MWPFProject_Timer;

public partial class CompactTimerWindow : Window
{
    private readonly CompactTimerStore store;
    private CompactState state;
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch elapsed = new();
    private bool syncing;
    private bool closed;
    private int ticks;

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
        SetTasks();
        pulse.Tick += Pulse_Tick;
        Loaded += async (_, _) => { PlaceWindow(); pulse.Start(); await SyncAsync(); };
        Closing += (_, _) => { StopSession(); closed = true; pulse.Stop(); };
        UpdateDisplay();
    }

    private void PlaceWindow()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
    }

    private void SetTasks()
    {
        string previous = TaskSelector.Text;
        string? id = (TaskSelector.SelectedItem as CompactTask)?.Id;
        TaskSelector.ItemsSource = state.Tasks.Where(t => t.Status is "pending" or "active").ToArray();
        TaskSelector.SelectedItem = TaskSelector.Items.Cast<CompactTask>().FirstOrDefault(t => t.Id == id);
        if (TaskSelector.SelectedItem is null) TaskSelector.Text = previous;
    }

    private void UpdateDisplay()
    {
        var seconds = elapsed.Elapsed.TotalSeconds;
        Counter.Text = TimeSpan.FromSeconds((long)seconds).ToString(@"hh\:mm\:ss");
        StartButton.IsEnabled = state.Active is null;
        StopButton.IsEnabled = state.Active is not null;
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
        { Status.Text = "本地保存失败，请检查磁盘。"; }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (state.Active is not null) return;
        var task = TaskSelector.SelectedItem as CompactTask;
        string title = TaskSelector.Text.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200)
        { Status.Text = "请选择或输入任务名称。"; return; }
        var now = DateTimeOffset.UtcNow;
        state = state with { Active = new(Guid.NewGuid().ToString("N"),
            task?.Title == title ? task.Id : null, title, now, now, 0) };
        try { store.Save(state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { state = state with { Active = null }; Status.Text = "无法保存计时。"; return; }
        elapsed.Restart();
        UpdateDisplay();
        Status.Text = "计时中";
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
            Status.Text = "无法保存，计时继续";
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

    private void TaskSelector_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (state?.Active is not null && TaskSelector.SelectedItem is CompactTask task &&
            task.Id != state.Active.TaskId)
        {
            StopSession();
            Status.Text = "已停止上一项计时";
        }
    }

    private async Task SyncAsync()
    {
        if (syncing || closed) return;
        if (string.IsNullOrWhiteSpace(state.PlatformUrl))
        { Status.Text = "右键配置中台地址"; return; }
        syncing = true;
        string url = state.PlatformUrl;
        try
        {
            using var client = new CompactPlatformClient(url);
            var tasks = await client.ReadTasksAsync();
            if (closed || url != state.PlatformUrl) return;
            if (!tasks.SequenceEqual(state.Tasks))
            {
                state = state with { Tasks = tasks };
                if (state.Active is null) SetTasks();
                store.Save(state);
            }
            foreach (var entry in state.Outbox.ToArray())
            {
                await client.UploadAsync(entry);
                if (closed || url != state.PlatformUrl) return;
                state.Outbox.RemoveAll(item => item.Id == entry.Id);
                store.Save(state);
            }
            Status.Text = state.Active is null ? "已同步" : "计时中 · 已连接";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { Status.Text = "同步失败，记录保留在本机"; }
        finally { syncing = false; }
    }

    private async void Sync_Click(object sender, RoutedEventArgs e) => await SyncAsync();

    private void OpenPlanning_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var client = new CompactPlatformClient(state.PlatformUrl);
            var uri = new Uri(new Uri(state.PlatformUrl.TrimEnd('/') + "/"), "?page=planning");
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        { Status.Text = "请检查中台地址和浏览器设置"; }
    }

    private async void Configure_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window { Title = "配置中台地址", Width = 380, Height = 150,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(12) };
        var input = new System.Windows.Controls.TextBox { Text = state.PlatformUrl, Margin = new Thickness(0, 0, 0, 8) };
        var save = new System.Windows.Controls.Button { Content = "保存", Width = 70 };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "中台根地址" });
        panel.Children.Add(input); panel.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                if (state.Outbox.Count > 0 && input.Text.Trim() != state.PlatformUrl)
                    throw new ArgumentException("请先同步待上传记录。");
                using var client = new CompactPlatformClient(input.Text.Trim());
                state = state with { PlatformUrl = input.Text.Trim() };
                store.Save(state);
                dialog.DialogResult = true;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            { MessageBox.Show("地址无效或保存失败。", "配置中台地址", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        dialog.Content = panel;
        if (dialog.ShowDialog() == true) await SyncAsync();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == RootBorder && e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    internal void RenderVerificationPng(string output)
    {
        TaskSelector.ItemsSource = new[] { new CompactTask("fixture", "阅读技术文档", "active") };
        TaskSelector.SelectedIndex = 0;
        Counter.Text = "00:25:00";
        Status.Text = "计时中 · 已连接";
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        RootBorder.Measure(new Size(300, 155));
        RootBorder.Arrange(new Rect(0, 0, 300, 155));
        RootBorder.UpdateLayout();
        var bitmap = new RenderTargetBitmap(300, 155, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(RootBorder);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(output);
        encoder.Save(stream);
    }
}
