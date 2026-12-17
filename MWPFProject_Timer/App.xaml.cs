using System.Configuration;
using System.Data;
using System.IO;
using System.Threading;
using System.Windows;

namespace MWPFProject_Timer;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static Mutex? _mainInstanceMutex;
    private static bool _ownsMainInstance;
    private CompactTimerDiagnostics? appDiagnostics;
    private bool compactTimerStarted;
    private int fatalExceptionLogged;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length == 4 && e.Args[0] == "--verify-compact" && e.Args[2] == "--output")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var window = new CompactTimerWindow(e.Args[1]);
                await window.RenderVerificationPngAsync(e.Args[3]);
                Shutdown(0);
            }
            catch (Exception exception)
            {
                File.WriteAllText(Path.Combine(e.Args[1], "ui-verification-error.txt"), exception.ToString());
                Shutdown(1);
            }
            return;
        }

        bool isUiVerification = UiVerificationRequest.IsRequested(e.Args);
        if (isUiVerification)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            UiVerificationRequest? request = null;
            try
            {
                request = UiVerificationRequest.Parse(e.Args);
                TimerDataPaths dataPaths = new(request.DataRoot);
                UiVerificationFixture.Write(
                    dataPaths,
                    includeLongTermTasks: true);

                MainWindow verificationWindow = new(
                    dataPaths,
                    UiVerificationFixture.BusinessDate,
                    startTimer: false);
                verificationWindow.RenderVerificationPng(
                    request.Scenario,
                    request.OutputPath);

                Shutdown(0);
            }
            catch (Exception exception)
            {
                if (request != null)
                {
                    File.WriteAllText(
                        Path.Combine(request.DataRoot, "ui-verification-error.txt"),
                        exception.ToString());
                }

                Shutdown(1);
            }

            return;
        }

        StartCompactTimer();
    }

    private void StartCompactTimer()
    {
        string directory = CompactTimerDiagnostics.DefaultDataDirectory;
        var diagnostics = new CompactTimerDiagnostics(directory);
        appDiagnostics = diagnostics;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnRuntimeUnhandledException;

        try
        {
            _mainInstanceMutex = new Mutex(
                initiallyOwned: true,
                name: @"Local\MCodexCore.MTimer",
                createdNew: out _ownsMainInstance);

            if (!_ownsMainInstance)
            {
                Shutdown(0);
                return;
            }

            var window = new CompactTimerWindow(directory, diagnostics: diagnostics);
            MainWindow = window;
            window.Show();

            compactTimerStarted = true;
            diagnostics.Write("app.started", "显示计时小窗", "启动成功",
                force: true, includeProcess: true);
        }
        catch (Exception exception)
        {
            LogUnhandledException("应用启动", exception);
            throw;
        }
    }

    private void OnDispatcherUnhandledException(
        object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        LogUnhandledException("WPF 界面线程", e.Exception);
    }

    private void OnRuntimeUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            LogUnhandledException(".NET 运行时", exception);
    }

    private void LogUnhandledException(string stage, Exception exception)
    {
        if (Interlocked.Exchange(ref fatalExceptionLogged, 1) != 0)
            return;

        appDiagnostics?.Write("app.unhandled_exception", stage, "记录未处理异常",
            exception, force: true, includeProcess: true, includeStackTrace: true);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (compactTimerStarted && Volatile.Read(ref fatalExceptionLogged) == 0)
            {
                appDiagnostics?.Write("app.exited", "应用退出", "完成退出",
                    force: true, includeProcess: true, exitCode: e.ApplicationExitCode);
            }
        }
        finally
        {
            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -= OnRuntimeUnhandledException;

            try
            {
                if (_ownsMainInstance)
                    _mainInstanceMutex?.ReleaseMutex();
            }
            finally
            {
                _mainInstanceMutex?.Dispose();
                _mainInstanceMutex = null;
                _ownsMainInstance = false;
                base.OnExit(e);
            }
        }
    }
}

