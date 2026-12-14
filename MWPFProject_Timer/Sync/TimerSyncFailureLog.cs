using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MWPFProject_Timer.Sync;

internal sealed record TimerSyncFailure(string Stage, Uri? Endpoint, string Reason)
{
    internal static TimerSyncFailure FromException(string stage, Uri? endpoint, Exception exception)
    {
        string reason = exception switch
        {
            HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
            HttpRequestException http when http.GetBaseException() is SocketException socket =>
                $"{http.HttpRequestError}: {socket.SocketErrorCode}",
            HttpRequestException http => http.HttpRequestError.ToString(),
            OperationCanceledException or TimeoutException => "请求超时",
            _ => $"{exception.GetType().Name} (0x{exception.HResult:X8})"
        };
        return new TimerSyncFailure(stage, endpoint, reason);
    }
}

internal sealed class TimerSyncFailureLog(string path)
{
    private const long MaxFileBytes = 256 * 1024;

    internal void Append(IReadOnlyList<TimerSyncFailure> failures)
    {
        if (failures.Count == 0)
        {
            return;
        }

        DateTimeOffset timestamp = DateTimeOffset.Now;
        var entries = new StringBuilder();
        foreach (TimerSyncFailure failure in failures)
        {
            entries.AppendLine(JsonSerializer.Serialize(new
            {
                timestamp,
                stage = failure.Stage,
                endpoint = failure.Endpoint?.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped),
                reason = failure.Reason
            }));
        }

        string text = entries.ToString();
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(text) > MaxFileBytes)
            {
                File.Move(path, Path.ChangeExtension(path, ".previous.log"), overwrite: true);
            }

            File.AppendAllText(path, text, Encoding.UTF8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 诊断文件不可写时，界面仍应显示原始同步失败。
        }
    }
}
