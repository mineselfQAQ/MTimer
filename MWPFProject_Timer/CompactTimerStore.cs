using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MWPFProject_Timer;

internal record CompactTask(string Id, string Title, string Status, long Version = 0, int Progress = 0,
    string? PlanDate = null, string? GoalId = null, int Priority = 3,
    CompactPlannedProblem[]? PlannedProblems = null,
    CompactAlgorithmAttempt[]? AlgorithmAttempts = null, string? MilestoneId = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}
internal record CompactPlannedProblem(int Number, string Title, string Category,
    string? CarriedFromDate = null);
internal record CompactAlgorithmAttempt(Guid AttemptId, int Number, string Outcome,
    CompactPlannedProblem? Problem = null, string? DeviceId = null,
    DateTimeOffset? SubmittedAt = null, string? Resolution = null)
{
    [JsonIgnore]
    public int CompletedNumber => Number > 0 ? Number : Problem?.Number ?? 0;
}
internal record CompactPendingAlgorithmAttempt(string PlatformUrl, string? TaskId,
    CompactAlgorithmAttemptRequest Request);
internal record PlatformConfiguration(string PlatformUrl);
internal record CompactMilestone(string Id, string Title, int Progress, int? PlannedDays = null);
internal record CompactGoal(string Id, string Title, string Status, int? WorkdayLimit = null,
    string? ProgressMode = null, CompactMilestone[]? Milestones = null);
internal record CompactPlanning(CompactTask[] Tasks, CompactGoal[]? Goals = null);
internal record CompactEntry(string Id, string? TaskId, string Title, string DeviceId,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, long DurationSeconds,
    string? GoalId = null, string? PlanDate = null, bool IsCheckpoint = false,
    int? AlgorithmProblemNumber = null);
internal record ActiveSession(string Id, string? TaskId, string Title, DateTimeOffset StartedAt,
    DateTimeOffset Checkpoint, long Seconds, string? GoalId = null, string? TimeZoneId = null,
    bool IsCheckpoint = false, long LastQueuedSeconds = 0, int? AlgorithmProblemNumber = null);
internal record CompactRecordedEntry(string Id, string? TaskId, string Title,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, long DurationSeconds,
    string? WorkDate = null, string? GoalId = null, int? AlgorithmProblemNumber = null);
internal record CompactState(string PlatformUrl, string DeviceId, CompactTask[] Tasks,
    List<CompactEntry> Outbox, ActiveSession? Active, CompactGoal[]? Goals = null,
    CompactRecordedEntry[]? RecordedEntries = null, CompactPendingAlgorithmAttempt[]? PendingAlgorithmAttempts = null);
internal record CompactGoalTimeRequest(string GoalId, string PlanDate, CompactEntry Entry);
internal record CompactCheckpointRequest(string WorkDate, CompactEntry Entry);
internal record CompactGoalTimeResult(CompactTask? Task, CompactRecordedEntry? Entry = null);
internal record CompactAlgorithmAttemptRequest(Guid AttemptId, int Number, string Outcome,
    string? WorkDate = null, string? GoalId = null, string? DeviceId = null,
    DateTimeOffset? SubmittedAt = null, string? TaskId = null);

internal sealed class CompactTimerStore
{
    private readonly string path;
    internal string DirectoryPath => Path.GetDirectoryName(path)!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal CompactTimerStore(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "compact-timer.json");
    }
    internal CompactState Load()
    {
        if (!File.Exists(path))
            return new("", Guid.NewGuid().ToString("N"), [], [], null);
        return JsonSerializer.Deserialize<CompactState>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("计时数据无法读取，请保留原文件并检查。");
    }
    internal string LoadPlatformUrl()
    {
        string configPath = Path.Combine(Path.GetDirectoryName(path)!, "platform-config.json");
        if (!File.Exists(configPath))
        {
            using var defaults = typeof(CompactTimerStore).Assembly
                .GetManifestResourceStream("MTimer.platform-config.json")
                ?? throw new InvalidDataException("缺少默认中台配置。");
            using var output = new FileStream(configPath, FileMode.CreateNew, FileAccess.Write);
            defaults.CopyTo(output);
        }

        var config = JsonSerializer.Deserialize<PlatformConfiguration>(File.ReadAllText(configPath), Json)
            ?? throw new InvalidDataException("中台配置无效。");
        return CompactPlatformClient.NormalizeUrl(config.PlatformUrl);
    }
    internal void Save(CompactState state)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
        File.Move(temp, path, true);
    }
}

internal sealed class CompactPlatformClient : IDisposable
{
    private readonly HttpClient http;
    private string? csrf;
    internal static string NormalizeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("请输入有效的中台地址。");
        return uri.AbsoluteUri.TrimEnd('/') + "/";
    }
    internal CompactPlatformClient(string url, HttpMessageHandler? handler = null)
    {
        string normalizedUrl = NormalizeUrl(url);
        http = new HttpClient(handler ?? CreateHandler(normalizedUrl))
        {
            BaseAddress = new Uri(normalizedUrl),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    private static HttpMessageHandler CreateHandler(string normalizedUrl)
    {
        var uri = new Uri(normalizedUrl);
        bool isTailscaleHost = uri.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase);
        return new HttpClientHandler { AllowAutoRedirect = false, UseProxy = !isTailscaleHost };
    }
    internal async Task<CompactPlanning> ReadPlanningAsync() =>
        await http.GetFromJsonAsync<CompactPlanning>("api/planning")
        ?? throw new InvalidDataException("中台未返回规划数据。");

    internal Task<CompactPlanning> EnsureAlgorithmCarryoverAsync() =>
        PostAsync<object, CompactPlanning>("api/planning/algorithm-carryover", new { });

    internal async Task<CompactRecordedEntry[]> ReadTimeEntriesAsync()
    {
        return await http.GetFromJsonAsync<CompactRecordedEntry[]>("api/planning/time-entries")
            ?? throw new InvalidDataException("中台未返回计时明细。");
    }

    internal async Task<CompactGoalTimeResult> UploadAsync(CompactEntry entry)
    {
        // 业务日和检查点标记由服务端根据请求入口写入。
        var payload = entry with { IsCheckpoint = false };
        if (entry.GoalId is not { } goalId)
        {
            if (entry.IsCheckpoint)
                return await PostAsync<CompactCheckpointRequest, CompactGoalTimeResult>(
                    "api/planning/time-checkpoints", new(entry.PlanDate!, payload));

            var saved = await PostAsync<CompactEntry, CompactRecordedEntry>("api/planning/time-entries", payload);
            return new(null, saved);
        }
        var date = entry.PlanDate ?? throw new InvalidDataException("目标计时缺少业务日期。");
        return await PostAsync<CompactGoalTimeRequest, CompactGoalTimeResult>(
            entry.IsCheckpoint ? "api/planning/goal-time-checkpoints" : "api/planning/goal-time-entries",
            new(goalId, date, payload));
    }

    internal async Task<CompactTask> CompleteAsync(CompactTask task)
        => await PostAsync<CompactTask, CompactTask>("api/planning/tasks",
            task with { Status = "completed", Progress = 100 });

    internal Task<CompactTask> RecordAlgorithmAttemptAsync(CompactAlgorithmAttemptRequest attempt)
        => PostAsync<CompactAlgorithmAttemptRequest, CompactTask>("api/planning/algorithm-attempts", attempt);

    private async Task<TResponse> PostAsync<TBody, TResponse>(string path, TBody body)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (csrf is null)
            {
                var session = await http.GetFromJsonAsync<JsonElement>("api/session");
                csrf = session.GetProperty("csrfToken").GetString()
                    ?? throw new InvalidDataException("中台未返回安全令牌。");
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && attempt == 0)
            {
                csrf = null;
                continue;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<TResponse>()
                ?? throw new InvalidDataException("中台响应为空。");
        }
        throw new HttpRequestException("中台安全令牌验证失败。");
    }
    public void Dispose() => http.Dispose();
}
