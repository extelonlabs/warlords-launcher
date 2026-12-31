using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Warlords.Launcher;

public partial class App : Application
{
    private Mutex? _instance;
    private bool _ownsInstance;
    internal static Task<bool> StartupReady { get; private set; } = Task.FromResult(true);

    static App()
    {
        // .NET Framework otherwise allows only two connections per host.
        ServicePointManager.DefaultConnectionLimit = 8;
    }

    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WarlordsLauncherV2");
    public static string LogPath => Path.Combine(DataDirectory, "launcher.log");
    public const string AfterUpdateArgument = "--after-update";
    // The location is read when the exe loads, so it stays right after self-update renames the file.
    public static string LauncherPath => Assembly.GetEntryAssembly()?.Location is { Length: > 0 } location ? location : throw new InvalidOperationException("The launcher path is unknown.");
    // Caller-supplied text may contain paths, URLs, credentials or remote data.
    // Record only a bounded call site for support, never that text.
    public static void Log(string message, [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        try
        {
            if (member.Length > 80 || member.Any(c => !char.IsLetterOrDigit(c) && c != '_')) member = "Launcher";
            SafeFiles.RequireLocalDrive(DataDirectory);
            SafeFiles.NoLinks(DataDirectory);
            Directory.CreateDirectory(DataDirectory);
            SafeFiles.NoLinks(LogPath);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 2 * 1024 * 1024)
            {
                SafeFiles.NoLinks(LogPath + ".previous");
                SafeFiles.MoveReplacing(LogPath, LogPath + ".previous");
            }
            SafeFiles.NoLinks(LogPath);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {member} ({line}){Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private bool AcquireInstance(int milliseconds)
    {
        try { _ownsInstance = _instance!.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { _ownsInstance = true; }
        return _ownsInstance;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Check for .NET Framework 4.8 before initializing the main window and networking.
        if (!Net48.IsNewEnough())
        {
            Log("Older .NET Framework found; asking the player to install 4.8.");
            if (MessageBox.Show("Warlords needs Microsoft .NET Framework 4.8, a free part of Windows that this PC does not have yet.\n\nChoose OK to open Microsoft's download page. Install it, restart if asked, then open Warlords again.",
                "Warlords", MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Profile.Net48DownloadUrl) { UseShellExecute = true }); }
                catch (Exception ex) { Log("Could not open the .NET Framework page: " + ex.Message); }
            }
            Shutdown();
            return;
        }
        string? last = e.Args.LastOrDefault();
        bool afterUpdate = last == AfterUpdateArgument; // Legacy handoff from older launchers.
        bool replacement = false;
#if !WARLORDS_STORE
        replacement = last?.StartsWith(AfterUpdateArgument + "=", StringComparison.Ordinal) == true;
#endif
        var args = afterUpdate || replacement ? e.Args.Take(e.Args.Length - 1).ToArray() : e.Args;
        _instance = new Mutex(false, @"Local\WarlordsClosedTestLauncherV2");
        if (!replacement && !AcquireInstance(afterUpdate ? 15000 : 0))
        {
            MessageBox.Show("Warlords is already open.", "Warlords", MessageBoxButton.OK, MessageBoxImage.Information);
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception.ToString());
            if (_ownsInstance)
                MessageBox.Show("Warlords could not continue. " + args.Exception.Message + "\n\nDetails: " + LogPath,
                    "Warlords", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            Shutdown(1);
        };
        try
        {
#if !WARLORDS_STORE
            if (replacement || File.Exists(LauncherPath + ".update"))
            {
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                StartupReady = gate.Task;
                MainWindow = new MainWindow(ReadChannelArgument(args)) { IsEnabled = false };
                MainWindow.ContentRendered += OnRendered;
                async void OnRendered(object sender, EventArgs eventArgs)
                {
                    MainWindow.ContentRendered -= OnRendered;
                    try
                    {
                        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
                        if (!MainWindow.IsVisible || Dispatcher.HasShutdownStarted) return;
                        // The constructor loaded settings, the Loaded handlers ran,
                        // and WPF rendered a real window. Remote services cannot veto
                        // a healthy local startup or run mod operations during the swap.
                        if (!MainWindow.IsLoaded || !MainWindow.IsInitialized
                            || PresentationSource.FromVisual(MainWindow) is null
                            || MainWindow.FindName("PrimaryButton") is not System.Windows.Controls.Button
                            || Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) != Profile.LauncherVersion)
                            throw new IOException("The replacement launcher did not finish local startup.");
                        SafeFiles.RequireLocalDrive(DataDirectory);
                        SafeFiles.NoLinks(DataDirectory);
                        if (replacement)
                        {
                            var recovery = LauncherRecovery.ReadPending(LauncherPath)
                                ?? throw new IOException("Missing launcher update record.");
                            recovery.SignalReady(last!);
                            // The UI thread must own and release the mutex. Keep pumping
                            // messages while the previous instance archives the transaction.
                            var wait = System.Diagnostics.Stopwatch.StartNew();
                            while (!AcquireInstance(0))
                            {
                                if (wait.Elapsed >= TimeSpan.FromSeconds(15))
                                    throw new IOException("The previous launcher is still open.");
                                await Task.Delay(100);
                            }
                        }
                        LauncherRecovery.ReadPending(LauncherPath)?.FinishInterrupted();
                    }
                    catch (Exception ex)
                    {
                        Log(ex.GetType().Name);
                        if (!_ownsInstance)
                        {
                            gate.TrySetResult(false);
                            Shutdown(1);
                            return;
                        }
                        MessageBox.Show("An interrupted launcher update needs review. Keep the update record and previous launcher. Automatic replacement is paused.",
                            "Warlords", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    MainWindow.IsEnabled = true;
                    gate.TrySetResult(true);
                }
            }
            else
#endif
                MainWindow = new MainWindow(ReadChannelArgument(args));
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            // During replacement the parent reports the error after rollback.
            if (_ownsInstance)
                MessageBox.Show(ex.Message + "\n\nDetails: " + LogPath, "Warlords could not open", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static string? ReadChannelArgument(string[] args)
    {
        if (args.Length == 0) return null;
        if (args.Length == 2 && args[0] == "--channel" && !string.IsNullOrWhiteSpace(args[1]) && args[1] != AfterUpdateArgument)
            return args[1];
        throw new ArgumentException("Open Warlords.exe without arguments, or use --channel with the full path to a signed local catalog (.signed).");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_instance != null)
        {
            if (_ownsInstance) _instance.ReleaseMutex();
            _instance.Dispose();
        }
        base.OnExit(e);
    }
}
