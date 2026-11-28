using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using AlwaysRun.Infrastructure;
using AlwaysRun.Services;
using AlwaysRun.ViewModels;
using AlwaysRun.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;
using WpfApplication = System.Windows.Application;
using WpfExitEventArgs = System.Windows.ExitEventArgs;
using WpfStartupEventArgs = System.Windows.StartupEventArgs;

namespace AlwaysRun;

/// <summary>
/// Application entry point with DI setup, single-instance enforcement, and tray integration.
/// </summary>
public partial class App : WpfApplication
{
    private const string MutexName = "AlwaysRun_SingleInstance_Mutex";
    private const string ShowWindowEventName = "AlwaysRun_ShowWindow_Event";
    private const int MaxDispatcherExceptionsInWindow = 10;
    private static readonly TimeSpan DispatcherExceptionWindow = TimeSpan.FromSeconds(5);

    private readonly Queue<DateTimeOffset> _recentDispatcherExceptions = new();
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowRegistration;
    private IServiceProvider? _serviceProvider;
    private ITrayService? _trayService;
    private MainWindow? _mainWindow;

    protected override void OnStartup(WpfStartupEventArgs e)
    {
        base.OnStartup(e);

        // Ensure running as administrator — re-launch elevated if not
        if (!IsRunningAsAdministrator())
        {
            RelaunchAsAdministrator(e.Args);
            Shutdown();
            return;
        }

        // Check for single instance BEFORE opening the exclusive log file so a
        // second launch does not contend with the running instance's Serilog sink.
        if (!AcquireSingleInstanceMutex())
        {
            BringExistingInstanceToForeground();
            Shutdown();
            return;
        }

        // Ensure directories exist
        AppPaths.EnsureDirectoriesExist();

        // Configure Serilog
        ConfigureSerilog();
        RegisterGlobalExceptionHandlers();

        // Setup DI
        _serviceProvider = ConfigureServices();

        // Initialize tray service
        _trayService = _serviceProvider.GetRequiredService<ITrayService>();
        _trayService.Initialize();
        _trayService.Show();
        _trayService.OpenRequested += OnTrayOpenRequested;
        _trayService.ExitRequested += OnTrayExitRequested;
        _trayService.PauseAllRequested += OnTrayPauseAllRequested;
        _trayService.ResumeAllRequested += OnTrayResumeAllRequested;

        // Create and show main window
        _mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        _mainWindow.Show();

        ListenForShowWindowRequests();

        Log.Information("AlwaysRun application started");
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Log.Information("Windows session ending ({Reason}); shutting down managed applications", e.ReasonSessionEnding);
        _mainWindow?.MarkShuttingDown();
        base.OnSessionEnding(e);
        Shutdown();
    }

    protected override void OnExit(WpfExitEventArgs e)
    {
        Log.Information("AlwaysRun application exiting");

        _showWindowRegistration?.Unregister(null);
        _showWindowEvent?.Dispose();

        if (_trayService is not null)
        {
            _trayService.OpenRequested -= OnTrayOpenRequested;
            _trayService.ExitRequested -= OnTrayExitRequested;
            _trayService.PauseAllRequested -= OnTrayPauseAllRequested;
            _trayService.ResumeAllRequested -= OnTrayResumeAllRequested;
            _trayService.Hide();
            _trayService.Dispose();
        }

        if (_serviceProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }

        // Only the instance that created the mutex owns it; releasing it from a
        // second instance throws.
        if (_ownsInstanceMutex)
        {
            _instanceMutex?.ReleaseMutex();
        }
        _instanceMutex?.Dispose();

        Log.CloseAndFlush();

        base.OnExit(e);
    }

    private static void ConfigureSerilog()
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(
                path: AppPaths.LogFilePath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        Log.Information("Serilog configured, logging to {LogPath}", AppPaths.LogsDirectory);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        // A supervisor should keep running after an unexpected UI error, so log it
        // and mark it handled — unless exceptions are looping uncontrollably, in which
        // case letting the process crash avoids an infinite log-flooding freeze.
        DispatcherUnhandledException += (_, args) =>
        {
            var now = DateTimeOffset.UtcNow;
            while (_recentDispatcherExceptions.Count > 0 &&
                   now - _recentDispatcherExceptions.Peek() > DispatcherExceptionWindow)
            {
                _recentDispatcherExceptions.Dequeue();
            }

            _recentDispatcherExceptions.Enqueue(now);

            if (_recentDispatcherExceptions.Count >= MaxDispatcherExceptionsInWindow)
            {
                Log.Fatal(args.Exception,
                    "Too many unhandled UI exceptions ({Count} within {WindowSeconds}s); terminating",
                    _recentDispatcherExceptions.Count, DispatcherExceptionWindow.TotalSeconds);
                Log.CloseAndFlush();
                args.Handled = false;
                return;
            }

            Log.Error(args.Exception, "Unhandled exception on the UI thread");
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Fatal(args.ExceptionObject as Exception,
                "Unhandled exception (terminating: {IsTerminating})", args.IsTerminating);
            if (args.IsTerminating)
            {
                Log.CloseAndFlush();
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };
    }

    private bool AcquireSingleInstanceMutex()
    {
        _instanceMutex = new Mutex(true, MutexName, out var createdNew);
        _ownsInstanceMutex = createdNew;
        return createdNew;
    }

    /// <summary>
    /// Lets a second launch (for example from a shortcut while AlwaysRun sits in
    /// the tray) bring this instance's window to the front.
    /// </summary>
    private void ListenForShowWindowRequests()
    {
        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            _showWindowRegistration = ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                (_, _) => Dispatcher.InvokeAsync(() => _mainWindow?.BringToForeground()),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not listen for requests from other instances to show the window");
        }
    }

    private static void BringExistingInstanceToForeground()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var showWindowEvent))
            {
                using (showWindowEvent)
                {
                    showWindowEvent.Set();
                }
            }
        }
        catch
        {
            // Running instance may have exited concurrently; nothing else to do.
        }
    }

    private IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // Logging
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(Log.Logger, dispose: false);
        });

        // Services (singletons)
        services.AddSingleton<BackoffPolicy>();
        services.AddSingleton<IConfigService, ConfigService>();
        services.AddSingleton<IAutoStartService, AutoStartService>();
        services.AddSingleton<IProcessLauncher, ProcessLauncher>();
        services.AddSingleton<IRecoveryLogService, RecoveryLogService>();
        services.AddSingleton<IProcessMonitorService, ProcessMonitorService>();
        services.AddSingleton<IValidationService, ValidationService>();
        services.AddSingleton<IAppCoordinator, AppCoordinator>();
        services.AddSingleton<IWebUiService, WebUiService>();
        services.AddSingleton<IShellService, ShellService>();
        services.AddSingleton<ITrayService, TrayService>();

        // ViewModels
        services.AddSingleton<MainViewModel>();
        services.AddTransient<AddEditAppViewModel>();

        // Factory for AddEditAppViewModel
        services.AddSingleton<Func<AddEditAppViewModel>>(sp =>
            () => sp.GetRequiredService<AddEditAppViewModel>());

        // Views
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    private void OnTrayOpenRequested(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _mainWindow?.BringToForeground();
        });
    }

    private async void OnTrayExitRequested(object? sender, EventArgs e)
    {
        try
        {
            await RunOnUiThreadAsync(async () =>
            {
                Log.Information("Exit requested from tray");

                try
                {
                    if (_mainWindow != null)
                    {
                        await _mainWindow.ForceCloseAsync();
                    }
                }
                finally
                {
                    // Exit even if stopping the apps failed; disposal still ends them.
                    Shutdown();
                }
            });
        }
        catch (TaskCanceledException)
        {
            // Dispatcher is already shutting down.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error handling tray exit request");
        }
    }

    private async void OnTrayPauseAllRequested(object? sender, EventArgs e)
    {
        try
        {
            await RunOnUiThreadAsync(async () =>
            {
                Log.Information("Pause All requested from tray");
                var mainVm = _serviceProvider?.GetService<MainViewModel>();
                if (mainVm != null)
                {
                    await mainVm.PauseAllCommand.ExecuteAsync(null);
                }
            });
        }
        catch (TaskCanceledException)
        {
            // Dispatcher is shutting down.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error handling tray Pause All request");
        }
    }

    private async void OnTrayResumeAllRequested(object? sender, EventArgs e)
    {
        try
        {
            await RunOnUiThreadAsync(async () =>
            {
                Log.Information("Resume All requested from tray");
                var mainVm = _serviceProvider?.GetService<MainViewModel>();
                if (mainVm != null)
                {
                    await mainVm.ResumeAllCommand.ExecuteAsync(null);
                }
            });
        }
        catch (TaskCanceledException)
        {
            // Dispatcher is shutting down.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error handling tray Resume All request");
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread and waits for all of it.
    /// Awaiting Dispatcher.InvokeAsync(async ...) directly only waits for the first
    /// await inside, and any exception after that is lost.
    /// </summary>
    private Task RunOnUiThreadAsync(Func<Task> action) =>
        Dispatcher.InvokeAsync(action).Task.Unwrap();

    private static bool IsRunningAsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void RelaunchAsAdministrator(string[] args)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Verb = "runas"
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        try
        {
            Process.Start(startInfo)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User declined the UAC prompt — nothing to do
        }
    }
}
