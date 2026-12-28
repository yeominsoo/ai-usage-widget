using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AiUsageWidget.Services;

namespace AiUsageWidget;

public partial class App : Application
{
    private const string MutexName = @"Local\AiUsageWidget_SingleInstance_v1";
    private const string WakeEventName = @"Local\AiUsageWidget_WakeEvent_v1";

    private Mutex? _mutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogError("DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogError("UnhandledException", ex);
        };

        base.OnStartup(e);

        try
        {
            _mutex = new Mutex(true, MutexName, out var createdNew);
            if (!createdNew)
            {
                try
                {
                    using var evt = EventWaitHandle.OpenExisting(WakeEventName);
                    evt.Set();
                }
                catch
                {
                    // Ignore if primary instance is shutting down
                }
                Shutdown();
                return;
            }

            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeCts = new CancellationTokenSource();
            StartWakeListener(_wakeCts.Token);

            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            _mainWindow.Show();
        }
        catch (Exception ex)
        {
            LogError("OnStartup", ex);
            Shutdown(1);
        }
    }

    private static void LogError(string source, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(ClaudeProvider.DataDirectory);
            var logPath = Path.Combine(ClaudeProvider.DataDirectory, "error.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\r\n\r\n");
        }
        catch
        {
            // Ignore logging failures
        }
    }

    private void StartWakeListener(CancellationToken ct)
    {
        Task.Run(() =>
        {
            var handles = new WaitHandle[] { _wakeEvent!, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    Dispatcher.BeginInvoke(new Action(() => _mainWindow?.BringToFront()));
                }
                else
                {
                    break;
                }
            }
        }, ct);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeCts?.Cancel();
        _wakeEvent?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
