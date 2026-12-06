using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace BadCut.App;

public partial class App : Application
{
    /// <summary>"0.5.0", from Directory.Build.props (the build's informational version, minus the commit hash).</summary>
    public static string Version { get; } =
        (System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    public static string LogDir => BadCut.Core.AppPaths.Logs;

    protected override void OnStartup(StartupEventArgs e)
    {
        Services.StorageMove.ApplyAtStartup();                                // the data folder: chosen in Tools > Storage
        Directory.CreateDirectory(LogDir);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log("FATAL", a.ExceptionObject?.ToString() ?? "unknown");
        TaskScheduler.UnobservedTaskException += (_, a) => { Log("TASK", a.Exception.ToString()); a.SetObserved(); };
        base.OnStartup(e);
        Core.Model.TitleRasterizer.Current = new Text.WpfTitleRasterizer();   // titles: Windows' text engine, for preview and export
        var win = new MainWindow();
        MainWindow = win;
        if (e.Args.Length >= 2 && e.Args[0] == "--smoke-test")
        {
            // CI: launch the real UI, exercise it, screenshot it, exit with a status code. No dialogs.
            IsSmokeTest = true;
            win.Show();
            _ = RunSmokeAsync(win, e.Args[1], e.Args.Length > 2 ? e.Args[2] : null);
            return;
        }
        win.Show();
        win.StartupWithArgs(e.Args);
    }

    public static bool IsSmokeTest { get; private set; }

    private async Task RunSmokeAsync(MainWindow win, string outDir, string? project)
    {
        int code = await win.RunSmokeTestAsync(outDir, project);
        Shutdown(code);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("UI", e.Exception.ToString());
        if (IsSmokeTest)
        {
            Console.Error.WriteLine(e.Exception);
            Environment.Exit(3);
        }
        // Keep the editor alive: the autosave is the safety net. Tell the user what happened.
        MessageBox.Show($"Something went wrong, but BadCUT kept running:\n\n{e.Exception.Message}\n\nDetails were written to:\n{LogDir}",
            "BadCUT", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    public static void Log(string category, string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(LogDir, $"badcut_{DateTime.Now:yyyyMMdd}.log"), $"[{DateTime.Now:HH:mm:ss}] {category}: {message}{Environment.NewLine}");
        }
        catch
        {
            // logging must never crash the app
        }
    }
}
