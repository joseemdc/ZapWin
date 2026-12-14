using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace ZapWin;

public partial class App : Application
{
    private const string SingleInstanceKey = "ZapWin_MainInstance_v1";
    private const string MockupInstanceKey = "ZapWin_MockupInstance_v1";
    private static readonly object CrashLogLock = new();
    private static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZapWin",
        "crash.log");

    public static bool IsMockupLaunch { get; private set; }

    public static Window Window { get; private set; } = null!;

    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;

    public static nint WindowHandle =>
        WinRT.Interop.WindowNative.GetWindowHandle(Window);

    public App()
    {
        InitializeComponent();

        UnhandledException += OnXamlUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    public static void LogCrash(string source, Exception? ex, string? message = null)
    {
        try
        {
            lock (CrashLogLock)
            {
                var dir = Path.GetDirectoryName(CrashLogPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(CrashLogPath) && new FileInfo(CrashLogPath).Length > 512 * 1024)
                {
                    var backup = CrashLogPath + ".old";
                    File.Move(CrashLogPath, backup, overwrite: true);
                }

                var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{source}] {message ?? ex?.Message ?? "(sin detalle)"}{Environment.NewLine}{ex}{Environment.NewLine}---{Environment.NewLine}";
                File.AppendAllText(CrashLogPath, entry);
            }
        }
        catch
        {
            // Never throw from crash logger
        }
    }

    private void OnXamlUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogCrash("WinUI.UnhandledException", e.Exception, e.Message);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        LogCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception, e.ExceptionObject?.ToString());
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        IsMockupLaunch = DetectMockupLaunch(args?.Arguments);

        try
        {
            var instanceKey = IsMockupLaunch ? MockupInstanceKey : SingleInstanceKey;
            var mainInstance = AppInstance.FindOrRegisterForKey(instanceKey);
            if (!mainInstance.IsCurrent)
            {
                var activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
                mainInstance.RedirectActivationToAsync(activatedArgs).AsTask().GetAwaiter().GetResult();
                Environment.Exit(0);
                return;
            }
            mainInstance.Activated += OnSecondaryInstanceActivated;
        }
        catch
        {
            // Continue normally if AppLifecycle single-instance is unavailable
        }

        Window = new MainWindow();
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Window.Activate();
    }

    private static bool DetectMockupLaunch(string? launchArgs)
    {
        var envFlag = Environment.GetEnvironmentVariable("ZAPWIN_MOCKUP");
        if (string.Equals(envFlag, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(envFlag, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(launchArgs) &&
            (launchArgs.Contains("--mockup", StringComparison.OrdinalIgnoreCase) ||
             launchArgs.Contains("-mockup", StringComparison.OrdinalIgnoreCase) ||
             launchArgs.Contains("--demo", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        try
        {
            foreach (var arg in Environment.GetCommandLineArgs())
            {
                if (string.Equals(arg, "--mockup", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-mockup", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "--demo", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private void OnSecondaryInstanceActivated(object? sender, AppActivationArguments e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (Window is MainWindow mainWin)
            {
                mainWin.BringToFront();
            }
            else
            {
                Window?.Activate();
            }
        });
    }
}
