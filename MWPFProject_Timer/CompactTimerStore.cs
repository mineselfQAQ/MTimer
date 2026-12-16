using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace MWPFProject_Timer;

internal record CompactTask(string Id, string Title, string Status);
internal record CompactPlanning(CompactTask[] Tasks);
internal record CompactEntry(string Id, string? TaskId, string Title, string DeviceId,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, long DurationSeconds);
internal record ActiveSession(string Id, string? TaskId, string Title, DateTimeOffset StartedAt,
    DateTimeOffset Checkpoint, long Seconds);
internal record CompactState(string PlatformUrl, string DeviceId, CompactTask[] Tasks,
    List<CompactEntry> Outbox, ActiveSession? Active);

internal sealed class CompactTimerStore
{
    private readonly string path;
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
    internal CompactPlatformClient(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("请输入有效的中台地址。");
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }
    internal async Task<CompactTask[]> ReadTasksAsync()
    {
        var data = await http.GetFromJsonAsync<CompactPlanning>("api/planning");
        return data?.Tasks ?? [];
    }
    internal async Task UploadAsync(CompactEntry entry)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (csrf is null)
            {
                var session = await http.GetFromJsonAsync<JsonElement>("api/session");
                csrf = session.GetProperty("csrfToken").GetString();
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/planning/time-entries");
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            request.Content = JsonContent.Create(entry);
            using var response = await http.SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && attempt == 0)
            {
                csrf = null;
                continue;
            }
            response.EnsureSuccessStatusCode();
            return;
        }
    }
    public void Dispose() => http.Dispose();
}
