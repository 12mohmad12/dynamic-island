using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using DynamicIsland.Services;

namespace DynamicIsland;

public partial class App : Application
{
    private static Mutex? _mutex;
    private static bool _ownsMutex;
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, "DynamicIsland.Singleton", out bool first);
        if (!first) { Shutdown(); return; }
        _ownsMutex = true;

        var logDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "Logs");
        Directory.CreateDirectory(logDirectory);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(logDirectory, "dynamic-island-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 10, shared: true)
            .CreateLogger();

        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Error(ev.Exception, "Unhandled UI dispatcher exception");
            MessageBox.Show("Dynamic Island encountered an unexpected error. Details were written to the log file.\n\n" + ev.Exception.Message,
                "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Error);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
            Log.Fatal(ev.ExceptionObject as Exception, "Fatal application exception");
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            Log.Error(ev.Exception, "Unobserved task exception");
            ev.SetObserved();
        };

        var services = new ServiceCollection();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<WindowsSearchService>();
        services.AddSingleton<InstalledAppCatalogService>();
        services.AddTransient<MainWindow>();
        _services = services.BuildServiceProvider();

        base.OnStartup(e);
        try
        {
            var window = _services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application startup failed");
            var diagnosticPath = Path.Combine(logDirectory, "startup-error.txt");
            try { File.WriteAllText(diagnosticPath, ex.ToString()); }
            catch (Exception fileEx) { Log.Error(fileEx, "Could not write startup diagnostic report"); }

            var rootMessage = ex.GetBaseException().Message;
            var startupMessage = string.Join(Environment.NewLine,
                "Dynamic Island could not start.",
                string.Empty,
                rootMessage,
                string.Empty,
                "Full details were saved to:",
                diagnosticPath);
            MessageBox.Show(startupMessage,
                "Dynamic Island startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _services?.Dispose(); } catch (Exception ex) { Log.Warning(ex, "Service provider disposal failed"); }
        Log.CloseAndFlush();
        if (_ownsMutex) { try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { } }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
