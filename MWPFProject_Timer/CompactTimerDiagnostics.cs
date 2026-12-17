using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace MWPFProject_Timer;

internal sealed class CompactTimerDiagnostics(string dataDirectory)
{
    internal const long MaxFileBytes = 2 * 1024 * 1024;
    internal const string FileName = "diagnostics.jsonl";
    internal static string DefaultDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCodexCore", "MTimer");
    private static readonly string? AppVersion = typeof(CompactTimerDiagnostics).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    private readonly object writeLock = new();
    private readonly string directory = Path.Combine(dataDirectory, "logs");
    private readonly Dictionary<(string Event, string Stage, string Cause, int? Status), long> lastWritten = new();

    internal void Write(string eventName, string stage, string outcome, Exception? error = null,
        int? failures = null, int? pending = null, long? elapsedMs = null, bool force = false,
        bool includeProcess = false, bool includeStackTrace = false, int? exitCode = null)
    {
        lock (writeLock)
        {
            WriteCore(eventName, stage, outcome, error, failures, pending, elapsedMs, force,
                includeProcess, includeStackTrace, exitCode);
        }
    }

    private void WriteCore(string eventName, string stage, string outcome, Exception? error,
        int? failures, int? pending, long? elapsedMs, bool force,
        bool includeProcess, bool includeStackTrace, int? exitCode)
    {
        var http = error as HttpRequestException;
        int? status = http?.StatusCode is { } code ? (int)code : null;
        string cause = error switch
        {
            TaskCanceledException => "request_timeout",
            HttpRequestException when status.HasValue => "http_status",
            HttpRequestException request => request.HttpRequestError.ToString(),
            JsonException or InvalidDataException => "invalid_data",
            UnauthorizedAccessException => "access_denied",
            IOException => "io_error",
            null => "none",
            _ => error.GetType().Name
        };
        var key = (eventName, stage, cause, status);
        long now = Stopwatch.GetTimestamp();
        if (!force && lastWritten.TryGetValue(key, out var previous) &&
            Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromMinutes(1))
            return;

        string? stackTrace = includeStackTrace && error is not null
            ? new StackTrace(error, fNeedFileInfo: false).ToString()
            : null;
        const int maxStackTraceLength = 16 * 1024;
        if (stackTrace?.Length > maxStackTraceLength)
            stackTrace = stackTrace[..maxStackTraceLength];

        var line = JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.UtcNow, eventName, stage, cause, outcome,
            httpStatus = status, failures, pending, elapsedMs,
            processId = includeProcess ? (int?)Environment.ProcessId : null,
            appVersion = includeProcess ? AppVersion : null,
            exitCode,
            exceptionType = includeStackTrace ? error?.GetType().FullName : null,
            stackTrace
        }) + "\n";
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, FileName);
            var file = new FileInfo(path);
            if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(line) > MaxFileBytes)
                File.Move(path, path + ".1", overwrite: true);

            File.AppendAllText(path, line);
            lastWritten[key] = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 日志不可写时，仍继续原有业务流程。
        }
    }
}
