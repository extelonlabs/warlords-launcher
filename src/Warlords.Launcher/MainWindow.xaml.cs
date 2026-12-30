using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace Warlords.Launcher;

public partial class MainWindow : Window
{
    private readonly GameService _game = new();
    private readonly InstallService _installer = new();
    private readonly ChannelService _channels = new();
    private LauncherUpdate? _launcherUpdate;
    private readonly ChangelogService _changelogs = new();
    private readonly string _preferencesPath = Path.Combine(App.DataDirectory, "settings.json");
    private ChannelSource? _source;
    private GameInspection? _inspection;
    private string _channelLocation;
    private readonly bool _channelOverride;
    private string _savedCredential;
    private bool IsDev => _channelLocation == DevAccess.Catalog;
    private string? RequiredGameVersion => _source?.Release.RequiredGameVersion;
    private string? RequiredArmoryVersion => _source?.Release.RequiredArmoryVersion;
    private bool NeedsCode => IsDev && !_channelOverride && DevAccess.Code is null;
    private CancellationTokenSource? _operation;
    private bool _busy;
    private bool _uninstalling;
    private bool _closeAfterOperation;
    private bool _releaseReady;
    private bool _localChannelMode;
    private bool _managedInstallation;
    private bool _hadError;
    private bool _wasCancelled;
    private bool _steamOpened;
    private bool _showOperationResult;
    private string _busyTitle = "Checking your setup";
    private CancellationTokenSource? _changelogOperation;
    private string? _changelogLoadedKey;
    private string? _changelogCachedText;
    private bool _windowClosed;
    private Storyboard? _splash;
    private bool? _setupFoldedFor;
    private readonly Stopwatch _speedClock = new();
    private readonly Stopwatch _downloadIdleClock = new();
    private readonly System.Windows.Threading.DispatcherTimer _downloadTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    // Re-checks the Bannerlord and Armory steps while one is still open, so the player never has to press Check again.
    private readonly System.Windows.Threading.DispatcherTimer _setupTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _setupChecking;
    private long _speedBytes;
    private long _downloadBytes;
    private long _downloadTotal;
    private double _bytesPerSecond;
    private bool _downloadWaiting;
    private readonly List<(string Key, string Label, DockPanel Line)> _steps = new();
    private int _activeStep = -1;
    private bool _stepsOpen;
    // Steps of each operation, in order. A step that does not apply this time is dropped.
    private static readonly (string Key, string Label)[] InstallSteps =
    {
        ("version", "Check your Bannerlord version"),
        ("closed", "Make sure Bannerlord is closed"),
        ("download", "Download Warlords"),
        ("check", "Check the download is safe"),
        ("unpack", "Unpack and check every file"),
        ("settings", "Keep your settings"),
        ("backup", "Prepare to replace the old version"),
        ("swap", "Put the new version in place"),
    };
    private static readonly (string Key, string Label)[] LauncherSteps =
    {
        ("download", "Download the new launcher"),
        ("check", "Check it is the real, signed file"),
        ("swap", "Swap the old launcher for the new one"),
        ("restart", "Restart the launcher"),
    };
    private const string ChangelogLoadedStatus = "Changes for this build and recent releases. Some features may still be in testing.";

    private enum PrimaryAction { ChooseFolder, CheckAgain, GetArmory, Install, Play }

    public MainWindow(string? channelOverride)
    {
        InitializeComponent();
        GameRootBox.TextChanged += (_, _) => StopDiagnosis();
        _downloadTimer.Tick += (_, _) => RefreshDownloadWait();
        _setupTimer.Tick += async (_, _) => await CheckSetupQuietlyAsync();
        LauncherVersionText.Text = "Launcher " + Profile.LauncherVersion;
        var workArea = SystemParameters.WorkArea;
        var availableWidth = Math.Max(1, workArea.Width - 24);
        var availableHeight = Math.Max(1, workArea.Height - 24);
        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);
        Width = Math.Min(Width, availableWidth);
        Height = Math.Min(Height, availableHeight);
        var preferences = ReadPreferences();
        _game.ArmoryChoice = preferences.ArmoryChoice;
        GameRootBox.Text = preferences.GameRoot ?? "";
        // Players always use the official feed, even when an old settings file names another one.
        _channelOverride = channelOverride is not null;
        _savedCredential = preferences.DevCredential ?? "";
        _channelLocation = channelOverride ?? (_savedCredential.Length == 0 ? Profile.DefaultChannelUrl : DevAccess.Catalog);
        ChannelPanel.Visibility = _channelOverride ? Visibility.Collapsed : Visibility.Visible;
        if (!_channelOverride && IsDev) DevAccess.Code = DevAccess.Restore(_savedCredential);
        _localChannelMode = channelOverride is not null && !channelOverride.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        ChoosePackButton.Visibility = _localChannelMode ? Visibility.Visible : Visibility.Collapsed;
        Loaded += async (_, _) => await RunAsync(InitializeAsync);
        Loaded += (_, _) => _setupTimer.Start();
        Activated += async (_, _) =>
        {
            if (_setupTimer.IsEnabled) await CheckSetupQuietlyAsync();
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _windowClosed = true;
            StopDiagnosis();
            _setupTimer.Stop();
            ResetDownloadDetail();
            CancelChangelogRequest();
        };
        // Window chrome and the startup animation are visual only. The splash
        // starts after the setup check above and any click or key skips it.
        Loaded += (_, _) => StartSplash();
        PreviewMouseDown += (_, _) => FinishSplash();
        PreviewKeyDown += (_, _) => FinishSplash();
        StateChanged += (_, _) => UpdateWindowChrome();
        SetupExpander.Expanded += (_, _) => HeroBlock.MinHeight = 180;
        SetupExpander.Collapsed += (_, _) => HeroBlock.MinHeight = 320;
        UpdateButtons();
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        Append("Warlords " + Profile.LauncherVersion + ". Automatic updates: " + (_channelOverride ? "custom" : IsDev ? "DEV" : "Main") + ".");
#if !WARLORDS_STORE
        if (!_localChannelMode) _ = CheckLauncherUpdateAsync();
#endif
        if (string.IsNullOrWhiteSpace(GameRootBox.Text))
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (attempt > 1)
                    await Task.Delay(TimeSpan.FromSeconds(1), token);

                if (await Task.Run(_game.Discover, token) is { } root)
                {
                    GameRootBox.Text = root;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(_channelLocation))
        {
            await InspectGameAsync(token);
            ReleaseText.Text = "No automatic update channel is configured.";
            SetStatus("Connect an update channel to get started.");
            return;
        }
        await RefreshAndSynchronizeAsync(token);
    }

    private LauncherPreferences ReadPreferences()
    {
        try
        {
            return File.Exists(_preferencesPath)
                ? JsonSerializer.Deserialize<LauncherPreferences>(File.ReadAllText(_preferencesPath), Profile.Json) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            App.Log("Preferences could not be read: " + ex.Message);
            return new();
        }
    }

    private void SavePreferences(bool rememberChannel = false)
    {
        var temporary = _preferencesPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            var credential = _savedCredential;
            if (rememberChannel && !_channelOverride)
                credential = IsDev ? DevAccess.Protect(DevAccess.Code ?? throw new TesterCodeException()) : "";
            Directory.CreateDirectory(App.DataDirectory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new LauncherPreferences(GameRootBox.Text.Trim(), DevCredential: credential, ArmoryChoice: _game.ArmoryChoice), Profile.Json));
            SafeFiles.MoveReplacing(temporary, _preferencesPath);
            _savedCredential = credential;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            if (rememberChannel) throw new IOException("Could not save the selected channel. Check folder permissions and try again.", ex);
            Append("Folder preferences could not be saved: " + ex.Message);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<ChannelSource> LoadChannelAsync(string location, CancellationToken token)
    {
        CancelChangelogRequest();
        NewsCard.Visibility = Visibility.Collapsed;
        ChangelogExpander.Visibility = Visibility.Collapsed;
        ChangelogText.Clear();
        ChangelogStatusText.Text = "Release notes will be available after the update check.";
        ChangelogRetryButton.Visibility = Visibility.Collapsed;
        _source = null;
        _releaseReady = false;
        _channelLocation = location;
        ReleaseText.Text = "Checking the latest version…";
        SetStatus("Checking for the latest Warlords update…", "Checking for updates");
        var loaded = await _channels.LoadAsync(location, token);
        _source = loaded;
        // Keep the selected feed entry point for every retry, including Main's v2 probe.
        var release = loaded.Release;
        ReleaseText.Text = $"Latest version: {release.Version}";
        Append($"Loaded module {release.Version}, source {release.SourceCommit.Substring(0, 12)}, {release.Files.Count} verified inventory entries.");
        SetStatus("Latest version found. Checking your installation…", "Checking your files");
        if (!IsDev) _ = RefreshChangelogAsync();
        return loaded;
    }

    private Task RefreshAndSynchronizeAsync(CancellationToken token) => RefreshAndSynchronizeAsync(_channelLocation, token);

    private async Task<bool> RefreshAndSynchronizeAsync(string location, CancellationToken token)
    {
        _releaseReady = false;
        if (string.IsNullOrWhiteSpace(location))
            throw new InvalidOperationException("Connect the owner's HTTPS update channel first.");
        ChannelSource source;
        try { source = await LoadChannelAsync(location, token); }
        finally
        {
            // Each upload can change both requirements. Never guess them offline.
            await InspectGameAsync(token);
        }
        if (string.IsNullOrWhiteSpace(GameRootBox.Text))
        {
            SetStatus("Choose your Bannerlord folder to continue.");
            return false;
        }
        var root = GameRootBox.Text.Trim();
        // A killed update leaves a record behind. Put the last good copy back before judging the files.
        if (_inspection?.GameReady == true && await Task.Run(() => InstallService.Recover(root), token))
            await InspectGameAsync(token);
        if (!InstallService.IsManagedInstallation(root))
        {
            // Install is the next step only once the game and Armory are ready.
            SetStatus(_inspection?.GameFound != true ? "Choose your Bannerlord folder to continue."
                : _inspection.CanInstall ? "Choose Install Warlords to set up automatic updates."
                : "Finish the setup steps below, then choose Check again.");
            return false;
        }
        if (_inspection?.CanUpdate != true)
        {
            SetStatus("Finish the setup steps below, then choose Check again.");
            return false;
        }
        SetStatus("Checking your installed files…", "Checking your files");
        if (_inspection.CanPlay && await _installer.VerifyAsync(root, source.Release, Reporter(), token, fullCheck: false))
        {
            RememberSelection();
            _releaseReady = true;
            Progress.Value = 100;
            SetStatus($"Warlords {source.Release.Version} is up to date.");
            return true;
        }
        SetStatus($"Updating Warlords to {source.Release.Version}…", "Updating Warlords");
        await InstallCurrentAsync(token);
        return _releaseReady;
    }

    // repair reads every file; an update trusts the files the last check stamped.
    private async Task InstallCurrentAsync(CancellationToken token, bool repair = false)
    {
        _releaseReady = false;
        var source = _source ?? throw new InvalidOperationException("Refresh the update channel before installing.");
        var root = GameRootBox.Text.Trim();
        SetStatus($"Preparing Warlords {source.Release.Version}…", _managedInstallation ? "Updating Warlords" : "Installing Warlords");
        StartSteps(InstallSteps);
        ShowStep("version", "Checking your Bannerlord version");
        // Check the actual game descriptors before writing a new module, including
        // first installations where the managed module does not yet exist.
        var modules = SafeFiles.Modules(root);
        foreach (var id in new[] { "Native", "Multiplayer" })
            if (SafeFiles.ReadXml(Path.Combine(modules, id, "SubModule.xml")).Root?.Element("Version")?.Attribute("value")?.Value != source.Release.RequiredGameVersion)
                throw new InvalidOperationException("This build requires Bannerlord " + source.Release.RequiredGameVersion + ". Select the matching Steam installation.");
        var result = await _installer.InstallAsync(root, source, Reporter(), token, repair, () =>
        {
            if (!_game.Inspect(root, source.Release).CanInstall)
                throw new InvalidOperationException("The game setup changed during the download. Finish Steam updates and choose Check again.");
        });
        RememberSelection();
        EndSteps(true);
        if (result.BackupPath is not null) Append("Windows could not remove temporary old-version files at " + result.BackupPath + ". Cleanup will be retried at the next update.");
        await InspectGameAsync(token);
        _releaseReady = _inspection?.CanPlay == true && InstallService.IsManagedInstallation(root);
        Progress.Value = 100;
        SetStatus(_releaseReady
            ? $"Warlords {source.Release.Version} is up to date."
            : "Warlords is installed. Finish the remaining setup steps before playing.");
    }

    private async Task InspectGameAsync(CancellationToken token)
    {
        var selected = GameRootBox.Text.Trim();
        var root = WineSteam.Normalize(selected);
        if (root != selected) GameRootBox.Text = root;
        if (root.Length == 0)
        {
            _inspection = null;
            ArmoryCopiesPanel.Visibility = Visibility.Collapsed;
            _managedInstallation = false;
            GameStatusText.Text = "Choose the folder where Steam installed Bannerlord.";
            ArmoryStatusText.Text = "Checked after Bannerlord is found.";
            return;
        }
        var required = _source?.Release;
        var result = await Task.Run(() => (Inspection: _game.Inspect(root, required), Managed: InstallService.IsManagedInstallation(root)), token);
        _inspection = result.Inspection;
        _managedInstallation = result.Managed;
        ShowSetupStatus(_inspection);
        if (!_inspection.CanPlay)
            Append(string.Join(Environment.NewLine, _inspection.Messages));
        SavePreferences();
        UpdateButtons();
    }

    private void ShowSetupStatus(GameInspection inspection)
    {
        bool confirmed = inspection.ArmoryReady && inspection.ArmoryCopies.Count > 0;
        ArmoryCopiesPanel.Visibility = inspection.ArmoryCopies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ArmoryCopiesTitle.Text = confirmed ? "Armory confirmed in Bannerlord’s library"
            : inspection.ArmoryCandidate != null ? "Which Armory copy do you use?"
            : inspection.ArmoryCopies.Count == 1 ? "Remaining Armory copy" : "Armory copies found";
        ForgetArmoryButton.Visibility = inspection.GameRoot.Equals(_game.ArmoryChoice?.GameRoot, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        ArmoryCopiesList.ItemsSource = confirmed
            ? inspection.ArmoryCopies.Select(c => c with { CanConfirm = false }).ToArray() : inspection.ArmoryCopies;
        GameStatusText.Text = inspection.GameReady
            ? $"Bannerlord {RequiredGameVersion?.TrimStart('v')} found."
            : FirstMessage(inspection.GameMessages,
                inspection.GameFound ? "The required game files need attention. Open logs in Settings & help has the details." : FirstMessage(inspection.Messages, "Choose a valid Bannerlord folder."));
        ArmoryStatusText.Text = inspection.ArmoryReady
            ? $"Armory {RequiredArmoryVersion?.TrimStart('v')} is installed."
            : inspection.GameFound
                ? FirstMessage(inspection.ArmoryMessages, "Armory could not be checked. Finish the Bannerlord step first.")
                : "Checked after Bannerlord is found.";
    }

    private IProgress<OperationProgress> Reporter()
    {
        var operation = _operation;
        return new UiProgress(Dispatcher, value =>
        {
            if (!_busy || !ReferenceEquals(_operation, operation) || operation?.IsCancellationRequested == true) return;
            OperationText.Text = value.Message;
            ShowDownloadDetail(value);
            if (value.Step is { } step)
                ShowStep(step, value.DoneBytes is { } done && value.TotalBytes is { } total
                    ? $"{value.Message}  {done / (1024.0 * 1024):0.0} / {total / (1024.0 * 1024):0.0} MB"
                    : value.Message);
            Progress.IsIndeterminate = value.Fraction is null;
            if (value.Fraction is { } fraction)
            {
                Progress.Value = Math.Max(0, Math.Min(fraction, 1)) * 100;
                ProgressPercentText.Text = $"{Progress.Value:0}%";
            }
            else ProgressPercentText.Text = "Working…";
        });
    }

    private void ShowDownloadDetail(OperationProgress value)
    {
        if (value.DoneBytes is not { } done || value.TotalBytes is not { } total)
        {
            ResetDownloadDetail();
            return;
        }
        var advanced = done > _downloadBytes;
        if (!_speedClock.IsRunning || done < _downloadBytes || total != _downloadTotal || (_downloadWaiting && advanced))
        {
            _speedClock.Restart();
            _speedBytes = done;
            _bytesPerSecond = 0;
            _downloadWaiting = false;
        }
        if (!_downloadIdleClock.IsRunning || advanced || done < _downloadBytes || total != _downloadTotal)
            _downloadIdleClock.Restart();
        _downloadBytes = done;
        _downloadTotal = total;
        if (!_downloadWaiting && _speedClock.Elapsed.TotalSeconds >= 1)
        {
            // Smoothed, so the time left doesn't jump around.
            var latest = (done - _speedBytes) / _speedClock.Elapsed.TotalSeconds;
            _bytesPerSecond = _bytesPerSecond == 0 ? latest : _bytesPerSecond * 0.7 + latest * 0.3;
            _speedBytes = done;
            _speedClock.Restart();
        }
        if (done < total) _downloadTimer.Start();
        else _downloadTimer.Stop();
        RenderDownloadDetail();
    }

    private void RefreshDownloadWait()
    {
        if (!_busy || _windowClosed || _operation?.IsCancellationRequested != false)
        {
            ResetDownloadDetail();
            return;
        }
        if (_downloadIdleClock.Elapsed.TotalSeconds < 5) return;
        _downloadWaiting = true;
        _bytesPerSecond = 0;
        RenderDownloadDetail();
    }

    private void ResetDownloadDetail()
    {
        _downloadTimer.Stop();
        _speedClock.Reset();
        _downloadIdleClock.Reset();
        _bytesPerSecond = 0;
        _downloadBytes = _downloadTotal = 0;
        _downloadWaiting = false;
        ProgressDetailText.Visibility = Visibility.Collapsed;
    }

    private void RenderDownloadDetail()
    {
        const double Megabyte = 1024 * 1024;
        var text = $"{_downloadBytes / Megabyte:0.0} MB of {_downloadTotal / Megabyte:0.0} MB";
        if (_downloadWaiting)
            text += "  ·  Waiting for download server…";
        else if (_bytesPerSecond > 0 && _downloadBytes < _downloadTotal)
        {
            var seconds = (_downloadTotal - _downloadBytes) / _bytesPerSecond;
            text += $"  ·  {_bytesPerSecond / Megabyte:0.0} MB/s  ·  about "
                + (seconds < 60 ? $"{Math.Ceiling(seconds):0} s left" : $"{Math.Ceiling(seconds / 60):0} min left");
        }
        else if (_downloadBytes < _downloadTotal)
            text += _downloadBytes > 0 ? "  ·  Downloading…" : "  ·  Starting download…";
        ProgressDetailText.Text = text;
        ProgressDetailText.Visibility = Visibility.Visible;
    }

    // Like Progress<T>, but a report made on the UI thread shows at once. Otherwise a step
    // reported just before a sudden failure would arrive after the failure was shown.
    private sealed class UiProgress(System.Windows.Threading.Dispatcher dispatcher, Action<OperationProgress> handler) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            if (dispatcher.CheckAccess()) handler(value);
            else dispatcher.BeginInvoke(handler, value);
        }
    }

    private void StartSteps((string Key, string Label)[] steps)
    {
        StepsList.Children.Clear();
        _steps.Clear();
        _activeStep = -1;
        _stepsOpen = true;
        foreach (var (key, label) in steps)
        {
            // Mark in a fixed column: ✓ comes from a fallback font with a different width.
            var line = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
            line.Children.Add(new TextBlock { Width = 22 });
            line.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap });
            StepsList.Children.Add(line);
            _steps.Add((key, label, line));
            SetStepLine(line, "○", label, "Muted");
        }
        StepsBox.Visibility = Visibility.Visible;
    }

    // Ticks the current step and lights up the named one. Steps never go backwards.
    private void ShowStep(string key, string text)
    {
        var index = _steps.FindIndex(step => step.Key == key);
        if (!_stepsOpen || index < 0 || index < _activeStep) return;
        if (index > _activeStep)
        {
            if (_activeStep >= 0) SetStepLine(_steps[_activeStep].Line, "✓", _steps[_activeStep].Label, "Success");
            // Steps passed over did not apply this time (no old version, no saved settings).
            for (var skipped = index - 1; skipped > _activeStep; skipped--)
            {
                StepsList.Children.Remove(_steps[skipped].Line);
                _steps.RemoveAt(skipped);
                index--;
            }
            _activeStep = index;
        }
        SetStepLine(_steps[index].Line, "●", text, "Accent");
    }

    private void EndSteps(bool success, bool cancelled = false, string reason = "failed")
    {
        if (!_stepsOpen) return;
        _stepsOpen = false;
        if (_activeStep < 0) return;
        var (_, label, line) = _steps[_activeStep];
        if (!success)
        {
            SetStepLine(line, cancelled ? "■" : "✗", label + " — " + (cancelled ? "cancelled" : reason), cancelled ? "Muted" : "Danger");
            return;
        }
        SetStepLine(line, "✓", label, "Success");
        for (var unused = _steps.Count - 1; unused > _activeStep; unused--)
        {
            StepsList.Children.Remove(_steps[unused].Line);
            _steps.RemoveAt(unused);
        }
    }

    private void SetStepLine(DockPanel line, string mark, string text, string brush)
    {
        var markText = (TextBlock)line.Children[0];
        var lineText = (TextBlock)line.Children[1];
        markText.Text = mark;
        markText.Foreground = (Brush)FindResource(brush);
        lineText.Text = text;
        lineText.Foreground = (Brush)FindResource(brush == "Muted" ? "Muted" : "Text");
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, bool uninstalling = false)
    {
        if (_busy) return;
        StopDiagnosis();
        _busy = true;
        _uninstalling = uninstalling;
        _hadError = false;
        _wasCancelled = false;
        _steamOpened = false;
        _showOperationResult = false;
        _busyTitle = "Checking your setup";
        _operation = new CancellationTokenSource();
        ResetDownloadDetail();
        OperationText.Foreground = (Brush)FindResource("Text");
        OperationText.Text = "Checking your setup…";
        Progress.Value = 0;
        Progress.IsIndeterminate = true;
        ProgressPercentText.Text = "Working…";
        StepsBox.Visibility = Visibility.Collapsed;
        _stepsOpen = false;
        UpdateButtons();
        try { await action(_operation.Token); }
        catch (OperationCanceledException)
        {
            _releaseReady = false;
            _wasCancelled = _operation.IsCancellationRequested;
            _hadError = !_wasCancelled;
            EndSteps(false, _wasCancelled, "timed out");
            if (_source is null) ReleaseText.Text = _wasCancelled ? "Update check cancelled." : "Latest version unavailable.";
            SetStatus(_operation.IsCancellationRequested
                ? "Cancelled. Any interrupted installation will be recovered before the next update."
                : "The update request timed out. Check your connection, then choose Try again.");
        }
        catch (Exception ex)
        {
            _releaseReady = false;
            _hadError = true;
            if (ex is TesterCodeException && !_channelOverride)
            {
                DevAccess.Code = null;
                TesterPanel.Visibility = Visibility.Visible;
                _source = null;
            }
            EndSteps(false, reason: ex is System.Net.Http.HttpRequestException ? "could not reach the server" : ex.Message);
            if (_source is null) ReleaseText.Text = "Latest version unavailable.";
            OperationText.Foreground = new SolidColorBrush(Color.FromRgb(255, 181, 166));
            SetStatus(ex is System.Net.Http.HttpRequestException
                ? "Could not check for updates. Check your internet connection, then choose Try again."
                : ex.Message);
            App.Log(ex.ToString());
        }
        finally
        {
            ResetDownloadDetail();
            _operation.Dispose();
            _operation = null;
            _busy = false;
            _uninstalling = false;
            Progress.IsIndeterminate = false;
            if (_source is null && ChangelogExpander.IsExpanded) ShowChangelogNeedsBuild();
            UpdateButtons();
            if (TesterPanel.IsVisible) TesterCodeBox.Focus();
            if (_closeAfterOperation) Close();
        }
    }

    private void SetStatus(string message, string? busyTitle = null)
    {
        if (busyTitle is not null) _busyTitle = busyTitle;
        OperationText.Text = message;
        Append(message);
        UpdateButtons();
    }

    private void Append(string message)
    {
        App.Log(message);
    }

    private void UpdateButtons()
    {
        var inspection = _inspection;
        var hasGame = inspection?.GameFound == true;
        var hasRelease = _source is not null;
        ChannelText.Text = NeedsCode ? "DEV · Code required" : IsDev ? "DEV · Test servers" : "Main · Live servers";
        SwitchChannelButton.Content = IsDev ? "Switch to _Main" : "Switch to _DEV";
        SwitchChannelButton.IsEnabled = TesterPanel.IsEnabled = !_busy;
        InstallButton.IsEnabled = !_busy && hasRelease && inspection?.CanInstall == true;
        UninstallButton.IsEnabled = !_busy && hasGame && _managedInstallation;
        DiagnoseButton.IsEnabled = !_busy && hasGame;
        VerifyButton.IsEnabled = !_busy && hasGame && hasRelease;
        PrimaryButton.IsEnabled = !_busy;
        CancelButton.IsEnabled = _busy && _operation?.IsCancellationRequested != true;
        CancelButton.Visibility = _busy && !_uninstalling ? Visibility.Visible : Visibility.Collapsed;
        GameStartHelpButton.Visibility = !_busy && _steamOpened ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = ProgressPercentText.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        if (!_busy) ProgressDetailText.Visibility = Visibility.Collapsed;
        DetectButton.IsEnabled = BrowseButton.IsEnabled = ChoosePackButton.IsEnabled = RefreshButton.IsEnabled = !_busy;
        ArmoryButton.IsEnabled = LauncherUpdateButton.IsEnabled = !_busy;
        ArmoryCopiesPanel.IsEnabled = !_busy;
        GameRootBox.IsEnabled = !_busy;
        BrowseButton.Content = hasGame ? "_Change…" : "Choose _folder";
        BrowseButton.Visibility = _busy && !hasGame ? Visibility.Hidden : Visibility.Visible;
        GameRefreshButton.IsEnabled = ArmoryRefreshButton.IsEnabled = !_busy;

        InstallStateText.Text = inspection is { WarlordsNeedsManualAttention: true }
            ? FirstMessage(inspection.WarlordsMessages, "Keep one Warlords copy for this installation.")
            : _releaseReady && inspection?.CanPlay == true ? "Installed and up to date."
            : !_busy && !_managedInstallation && inspection?.InstalledVersion is { } unmanaged
                ? $"Warlords {unmanaged.TrimStart('v')} is installed, but not by this launcher."
            : inspection?.InstalledVersion is { } installed ? $"Installed version: {installed.TrimStart('v')}."
            : "Not installed yet. The launcher will keep it updated after setup.";

        var next = NextAction();
        PrimaryButton.Content = _busy ? "Working…" : NeedsCode ? "Enter tester _code" : next switch
        {
            PrimaryAction.ChooseFolder => "Choose game _folder",
            PrimaryAction.GetArmory => "Get _Armory",
            PrimaryAction.Install => _managedInstallation ? "_Repair Warlords" : "_Install Warlords",
            PrimaryAction.Play => "_Play Warlords",
            _ => _hadError || _wasCancelled ? "_Try again" : "_Check again"
        };
        PrimaryButton.Tag = _busy ? null : next switch
        {
            PrimaryAction.Play => "Play",
            PrimaryAction.Install => "Install",
            _ => null
        };
        // When the primary button is Get Armory, the card button would only repeat it.
        ArmoryButton.Visibility = hasGame && inspection?.ArmoryReady != true && inspection?.ArmoryCopies.Count == 0 && next != PrimaryAction.GetArmory ? Visibility.Visible : Visibility.Collapsed;
        // The operation line only repeats the heading in these states. Verify files keeps it, as the answer the player asked for.
        OperationRow.Visibility = !_busy && !_hadError && !_wasCancelled && !_showOperationResult
            && next is PrimaryAction.Play or PrimaryAction.Install or PrimaryAction.ChooseFolder or PrimaryAction.CheckAgain or PrimaryAction.GetArmory ? Visibility.Collapsed : Visibility.Visible;

        // Badges: "Done" = check, "Action" = needs the player, empty = step number.
        var playReady = _releaseReady && inspection?.CanPlay == true;
        var gameVersion = RequiredGameVersion?.TrimStart('v');
        var armoryVersion = RequiredArmoryVersion?.TrimStart('v');
        var setupDone = hasRelease && inspection is { CanInstall: true };
        SetupExpander.Tag = setupDone ? "Done" : _busy ? null : "Action";
        SetupExpander.Header = playReady ? $"Everything is ready  ·  Bannerlord {gameVersion}  ·  Armory {armoryVersion}  ·  Warlords {_source?.Release.Version}"
            : setupDone ? $"Bannerlord {gameVersion} and Armory {armoryVersion} are ready"
            : inspection is null ? "Checking your setup" : "Setup steps";
        // Only when the answer changes, so a player's own open or close stays as they left it.
        if (!_busy && _setupFoldedFor != setupDone)
        {
            _setupFoldedFor = setupDone;
            SetupExpander.IsExpanded = !setupDone;
        }
        HeroBlock.MinHeight = SetupExpander.IsExpanded ? 180 : 320;
        GameStepBadge.Tag = inspection?.GameReady == true ? "Done" : inspection is not null || !_busy ? "Action" : null;
        ArmoryStepBadge.Tag = inspection?.ArmoryReady == true ? "Done" : inspection?.GameReady == true ? "Action" : null;
        WarlordsStepBadge.Tag = playReady ? "Done"
            : inspection is { WarlordsNeedsManualAttention: true } || (!_busy && next == PrimaryAction.Install) ? "Action" : null;
        StatusBadge.Tag = _busy ? "Busy" : _hadError ? "Error" : _steamOpened || playReady ? "Ready" : "Attention";
        static string StepState(object? tag) => tag switch { "Done" => "done", "Action" => "needs action", _ => "pending" };
        AutomationProperties.SetName(GameStepBadge, "Step 1 Bannerlord: " + StepState(GameStepBadge.Tag));
        AutomationProperties.SetName(ArmoryStepBadge, "Step 2 Armory: " + StepState(ArmoryStepBadge.Tag));
        AutomationProperties.SetName(WarlordsStepBadge, "Step 3 Warlords: " + StepState(WarlordsStepBadge.Tag));
        AutomationProperties.SetName(StatusBadge, "Status: " + StatusBadge.Tag switch { "Busy" => "working", "Error" => "error", "Ready" => "ready", _ => "attention" });

        if (_busy && _operation?.IsCancellationRequested == true)
        {
            StatusTitleText.Text = _closeAfterOperation ? "Finishing before closing" : "Cancelling safely";
            StatusHintText.Text = "The current file operation will finish before Warlords stops.";
        }
        else if (_busy)
        {
            StatusTitleText.Text = _busyTitle;
            StatusHintText.Text = _uninstalling ? "Keep Bannerlord closed until removal finishes."
                : "Keep this window open while this finishes. You can cancel safely.";
        }
        else if (_hadError)
        {
            StatusTitleText.Text = NeedsCode ? "Tester code required" : "Something went wrong";
            StatusHintText.Text = NeedsCode ? "Ask the host for the current code. Your installed files are unchanged."
                : next == PrimaryAction.ChooseFolder
                ? "Choose your Bannerlord folder to continue. Open logs in Settings & help has the details."
                : "Follow the message below, then try again. Open logs in Settings & help has the details.";
        }
        else if (_wasCancelled)
        {
            StatusTitleText.Text = next == PrimaryAction.ChooseFolder ? "Setup paused" : "Update cancelled";
            StatusHintText.Text = next == PrimaryAction.ChooseFolder
                ? "Choose your Bannerlord folder when you’re ready to continue."
                : "Choose Try again when you’re ready. Interrupted updates are recovered safely.";
        }
        else if (_steamOpened)
        {
            StatusTitleText.Text = "Continue in Steam";
            StatusHintText.Text = (WineSteam.Active ? "If needed, start Bannerlord from Steam. " : "")
                + $"In Bannerlord’s launcher, select Multiplayer and enable Native, Multiplayer, Armory and Warlords {_source?.Release.Version}.";
        }
        else if (inspection is not { GameFound: true })
        {
            StatusTitleText.Text = "Find your Bannerlord game";
            StatusHintText.Text = "Choose the folder where Steam installed Mount & Blade II Bannerlord.";
        }
        else if (!inspection.GameReady)
        {
            StatusTitleText.Text = "Check your Bannerlord setup";
            StatusHintText.Text = gameVersion is null ? "Check for updates to confirm the required Bannerlord and Armory versions."
                : inspection.GameMessages.Any(IsVersionMismatch)
                ? SteamVersionInstructions
                : $"Warlords needs Bannerlord {gameVersion} with its Multiplayer files. Fix the problem shown below, then choose Check again.";
        }
        else if (!inspection.ArmoryReady && inspection.ArmoryCandidate != null)
        {
            StatusTitleText.Text = "Confirm your Armory copy";
            StatusHintText.Text = "Check the paths below. Choose Use this copy if Steam uses the library shown for Bannerlord.";
        }
        else if (inspection.ArmoryReady != true)
        {
            StatusTitleText.Text = inspection.ArmoryDetected ? "Check your Armory installation" : "Install Armory in Steam";
            StatusHintText.Text = (inspection.ArmoryDetected ? "Resolve the Armory issue below." : "Subscribe in Steam and let the download finish.")
                + " We check every 5 seconds, or you can choose Check again.";
        }
        else if (!hasRelease)
        {
            StatusTitleText.Text = "Check for the latest version";
            StatusHintText.Text = "Connect to the internet and choose Check again to load the Warlords update.";
        }
        else if (inspection.WarlordsNeedsManualAttention)
        {
            StatusTitleText.Text = "Keep only one Warlords copy";
            StatusHintText.Text = "Fix the Warlords problem shown below, then choose Check again. Workshop files are never removed for you.";
        }
        else if (_releaseReady && inspection.CanPlay)
        {
            StatusTitleText.Text = "Ready to play";
            StatusHintText.Text = IsDev ? "Steam will open Bannerlord. Join the DEV Warlords lobby to sign in." : "Press Play. Steam will open the game.";
        }
        else if (!_managedInstallation && inspection.InstalledVersion is not null)
        {
            StatusTitleText.Text = "Let the launcher manage Warlords";
            StatusHintText.Text = "The launcher can only update a copy it installed. Install once and future updates are automatic. Your player options are kept.";
        }
        else
        {
            StatusTitleText.Text = _managedInstallation ? "Repair your Warlords files" : "Install Warlords once";
            StatusHintText.Text = _managedInstallation
                ? "Some files changed or are missing. The launcher replaces them and preserves your player options."
                : "The launcher downloads the correct version and keeps it updated for you.";
        }
    }

    private PrimaryAction NextAction()
    {
        var inspection = _inspection;
        if (inspection is not { GameFound: true }) return PrimaryAction.ChooseFolder;
        if (_hadError || _wasCancelled || !inspection.GameReady) return PrimaryAction.CheckAgain;
        if (!inspection.ArmoryReady) return inspection.ArmoryDetected ? PrimaryAction.CheckAgain : PrimaryAction.GetArmory;
        if (_source is null || inspection.WarlordsNeedsManualAttention) return PrimaryAction.CheckAgain;
        return _releaseReady && inspection.CanPlay ? PrimaryAction.Play : PrimaryAction.Install;
    }

    private static string FirstMessage(System.Collections.Generic.IReadOnlyList<string> messages, string fallback)
        => messages.Count > 0 ? messages[0] : fallback;

    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (NeedsCode)
        {
            ShowTesterCode();
            return;
        }
        switch (NextAction())
        {
            case PrimaryAction.ChooseFolder: await ChooseGameFolderAsync(); break;
            case PrimaryAction.GetArmory: OpenArmoryPage(); break;
            case PrimaryAction.Install: await RunAsync(InstallWithConsentAsync); break;
            case PrimaryAction.Play: await RunAsync(PlayCurrentAsync); break;
            default:
                // "Check again" and "Try again" are quick. Only Repair and Verify files read every file.
                await RunAsync(RefreshAndSynchronizeAsync);
                break;
        }
    }

    private async void Changelog_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        QueueChangelogIntoView();
        await RefreshChangelogAsync();
        QueueChangelogIntoView();
    }

    // The notes are plain text: a "Warlords 1.1.3 · date" line, then "• " items, for each release.
    private void ShowNews(string notes)
    {
        var lines = notes.Split('\n').Select(line => line.Trim()).ToList();
        var items = lines.Skip(1).TakeWhile(line => !line.StartsWith("Warlords ", StringComparison.Ordinal))
            .Where(line => line.StartsWith("• ", StringComparison.Ordinal)).Take(3)
            .Select(line => line.Length > 120 ? line.Substring(0, 117).TrimEnd() + "…" : line).ToList();
        NewsCard.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewsTitleText.Text = "New in " + lines[0];
        NewsItemsText.Text = string.Join("\n", items);
    }

    private void NewsAll_Click(object sender, RoutedEventArgs e)
    {
        ChangelogExpander.Visibility = Visibility.Visible;
        ChangelogExpander.IsExpanded = true;
        QueueChangelogIntoView();
    }

    private async void ChangelogRetry_Click(object sender, RoutedEventArgs e)
    {
        await RefreshChangelogAsync();
        QueueChangelogIntoView();
    }

    private void QueueChangelogIntoView()
    {
        if (_windowClosed || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_windowClosed && ChangelogExpander.IsExpanded) ChangelogExpander.BringIntoView();
        }));
    }

    private static string ChangelogKey(ChannelSource source)
        => source.Location + "\n" + source.Release.SourceCommit + "\n" + source.Release.Version;

    private void CancelChangelogRequest()
    {
        var previous = _changelogOperation;
        _changelogOperation = null;
        // Each request owns its own disposal in finally; cancellation alone
        // avoids disposing a token while its read is still completing.
        previous?.Cancel();
    }

    private void ShowChangelogNeedsBuild()
    {
        ChangelogText.Clear();
        ChangelogStatusText.Text = _busy
            ? "Release notes will appear after the update check finishes."
            : "Choose Check again to load the current build and its release notes.";
        ChangelogRetryButton.Visibility = Visibility.Collapsed;
    }

    private bool IsCurrentChangelogRequest(CancellationTokenSource request, string key)
        => !_windowClosed && ReferenceEquals(_changelogOperation, request) && !request.IsCancellationRequested
            && _source is { } source && ChangelogKey(source) == key;

    private async Task RefreshChangelogAsync()
    {
        if (_windowClosed || IsDev) return;
        var source = _source;
        if (source is null)
        {
            ShowChangelogNeedsBuild();
            return;
        }
        var key = ChangelogKey(source);
        if (_changelogLoadedKey == key && _changelogCachedText is { } cached)
        {
            ChangelogText.Text = cached;
            ShowNews(cached);
            ChangelogStatusText.Text = ChangelogLoadedStatus;
            ChangelogRetryButton.Visibility = Visibility.Collapsed;
            return;
        }

        CancelChangelogRequest();
        var request = new CancellationTokenSource();
        _changelogOperation = request;
        ChangelogText.Clear();
        ChangelogStatusText.Text = "Loading release notes…";
        ChangelogRetryButton.Visibility = Visibility.Collapsed;
        ChangelogRetryButton.IsEnabled = false;
        try
        {
            var notes = await _changelogs.LoadAsync(source, request.Token);
            if (!IsCurrentChangelogRequest(request, key)) return;
            _changelogLoadedKey = key;
            _changelogCachedText = notes;
            ChangelogText.Text = notes;
            ShowNews(notes);
            ChangelogStatusText.Text = ChangelogLoadedStatus;
        }
        catch (Exception ex)
        {
            if (!IsCurrentChangelogRequest(request, key)) return;
            ChangelogText.Clear();
            NewsCard.Visibility = Visibility.Collapsed;
            ChangelogExpander.Visibility = Visibility.Visible;
            ChangelogStatusText.Text = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "Release notes are not available for this build yet. You can still play.",
                InvalidDataException => "Release notes could not be read for this build. You can still play.",
                OperationCanceledException => "Release notes took too long to load. You can still play.",
                _ => "Could not load release notes. You can still play."
            };
            ChangelogRetryButton.IsEnabled = true;
            ChangelogRetryButton.Visibility = Visibility.Visible;
            App.Log("Optional release notes unavailable: " + ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_changelogOperation, request)) _changelogOperation = null;
            request.Dispose();
        }
    }

    private void RememberSelection()
    {
        if (_channelOverride) return;
        if (IsDev ? _savedCredential.Length == 0 || DevAccess.Restore(_savedCredential) != DevAccess.Code
                  : _savedCredential.Length != 0)
            SavePreferences(rememberChannel: true);
    }

    private void ShowTesterCode()
    {
        TesterPanel.Visibility = Visibility.Visible;
        TesterCodeBox.Focus();
        TesterPanel.BringIntoView();
    }

    private async void DismissCode_Click(object sender, RoutedEventArgs e)
    {
        TesterCodeBox.Clear();
        TesterPanel.Visibility = Visibility.Collapsed;
        if (NeedsCode && _savedCredential.Length == 0) await SelectChannelAsync(null);
    }

    private async void SwitchChannel_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _channelOverride) return;
        if (!IsDev)
        {
            ShowTesterCode();
            return;
        }
        await SelectChannelAsync(null);
    }

    private async void TesterCode_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SelectChannelAsync(TesterCodeBox.Password.Trim());
    }

    private async void UseCode_Click(object sender, RoutedEventArgs e) =>
        await SelectChannelAsync(TesterCodeBox.Password.Trim());

    private Task SelectChannelAsync(string? code) => RunAsync(async token =>
    {
        if (_channelOverride) return;
        TesterCodeBox.Clear();
        TesterPanel.Visibility = Visibility.Collapsed;
        CancelChangelogRequest();
        NewsCard.Visibility = ChangelogExpander.Visibility = Visibility.Collapsed;
        ChangelogText.Clear();
        _releaseReady = false;
        _source = null;
        DevAccess.Code = code;
        _channelLocation = code is null ? Profile.DefaultChannelUrl : DevAccess.Catalog;
        await RefreshAndSynchronizeAsync(token);
    });

    private async void Detect_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        GameRootBox.Text = await Task.Run(_game.Discover, token) ?? "";
        await RefreshAndSynchronizeAsync(token);
    });

    private async void Browse_Click(object sender, RoutedEventArgs e) => await ChooseGameFolderAsync();

    private async Task ChooseGameFolderAsync()
    {
        if (Net48.PickFolder(this, "Select Mount & Blade II Bannerlord") is not { } folder) return;
        GameRootBox.Text = folder;
        await RunAsync(RefreshAndSynchronizeAsync);
    }

    private async void GameRoot_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_busy && !string.Equals(_inspection?.GameRoot, GameRootBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            await RunAsync(RefreshAndSynchronizeAsync);
    }

    private async void ChoosePack_Click(object sender, RoutedEventArgs e)
    {
        if (!_localChannelMode) return;
        var dialog = new OpenFileDialog { Title = "Choose channel.json from the extracted Warlords test pack", Filter = "Warlords channel (channel.json)|channel.json|JSON files (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
            await RunAsync(token => RefreshAndSynchronizeAsync(dialog.FileName, token));
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        // Retry Steam discovery after a fresh game install without replacing a chosen folder.
        if (string.IsNullOrWhiteSpace(GameRootBox.Text) && await Task.Run(_game.Discover, token) is { } found)
            GameRootBox.Text = found;
        await RefreshAndSynchronizeAsync(token);
    });

    // Every 5 s while the Bannerlord or Armory step is open: look again without the busy screen.
    // When a step has become ready (game finished installing, Armory downloaded), run the normal check to move on.
    private async Task CheckSetupQuietlyAsync()
    {
        var before = _inspection;
        var root = GameRootBox.Text.Trim();
        var channel = _channelLocation;
        bool Superseded() => _busy || _windowClosed || TesterPanel.IsVisible || GameRootBox.IsKeyboardFocusWithin
            || GameRootBox.Text.Trim() != root || channel != _channelLocation || !ReferenceEquals(before, _inspection);
        if (_setupChecking || Superseded() || string.IsNullOrWhiteSpace(channel) || before?.CanInstall == true) return;
        _setupChecking = true;
        try
        {
            if (root.Length == 0)
            {
                var found = await Task.Run(_game.Discover);
                if (found is null || Superseded()) return;
                GameRootBox.Text = found;
            }
            else
            {
                var required = _source?.Release;
                var now = await Task.Run(() => _game.Inspect(root, required));
                if (Superseded()) return;
                var better = (now.GameFound && before?.GameFound != true)
                    || (now.GameReady && before?.GameReady != true)
                    || (now.ArmoryReady && before?.ArmoryReady != true)
                    || (now.CanInstall && before?.CanInstall != true);
                if (!better)
                {
                    // For example, Steam downloaded a duplicate or an incompatible Armory.
                    // Show the new reason without contacting the feed or starting an update.
                    if (before != null && (now.ArmoryDetected != before.ArmoryDetected || !now.Messages.SequenceEqual(before.Messages)
                        || !now.ArmoryCopies.SequenceEqual(before.ArmoryCopies) || now.ArmoryCandidate != before.ArmoryCandidate))
                    {
                        _inspection = now;
                        _releaseReady = false;
                        ShowSetupStatus(now);
                        UpdateButtons();
                    }
                    return;
                }
            }
            Append("Setup changed. Checking again by itself.");
        }
        catch (Exception ex)
        {
            App.Log("Quiet setup check failed: " + ex.Message);
            return;
        }
        finally
        {
            _setupChecking = false;
        }
        await RunAsync(RefreshAndSynchronizeAsync);
    }

    private async void Install_Click(object sender, RoutedEventArgs e) => await RunAsync(InstallWithConsentAsync);

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_managedInstallation) return;
        var root = GameRootBox.Text.Trim();
        if (MessageBox.Show(this,
            "Remove the Warlords mod from this folder?\n\n" + Path.Combine(root, "Modules", "StratLords") +
            "\n\nVerified mod files will be deleted. Player options, modified files and extra files will be kept in .warlords-recovery beside Modules." +
            "\n\nThe launcher, Bannerlord, Armory and Steam Workshop subscriptions will stay in place.",
            "Uninstall Warlords", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await RunAsync(async token =>
        {
            _releaseReady = false;
            SetStatus("Checking the installation…", "Uninstalling Warlords");
            var progress = Reporter();
            var release = _source?.Release;
            var result = await Task.Run(() => InstallService.UninstallAsync(root, release, progress, token), token);
            _managedInstallation = false;
            await InspectGameAsync(token);
            _showOperationResult = true;
            SetStatus(result.CleanupIncomplete ? "Warlords was removed from Bannerlord, but cleanup was incomplete. Review the remaining files in " + result.SavedPath
                : result.SavedPath == null ? "Warlords uninstalled." : "Warlords uninstalled. Your saved files are in " + result.SavedPath);
            if (!_closeAfterOperation)
                MessageBox.Show(this, OperationText.Text, "Uninstall Warlords", MessageBoxButton.OK,
                    result.CleanupIncomplete ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }, uninstalling: true);
    }

    private async Task InstallWithConsentAsync(CancellationToken token)
    {
        await LoadChannelAsync(_channelLocation, token);
        await InspectGameAsync(token);
        if (_inspection?.CanInstall != true)
        {
            SetStatus("Finish the Bannerlord and Armory setup steps, then choose Check again.");
            return;
        }
        var root = GameRootBox.Text.Trim();
        var target = Path.Combine(root, "Modules", "StratLords");
        if (Directory.Exists(target) && !InstallService.IsManagedInstallation(root))
        {
            if (MessageBox.Show(this,
                "Let Warlords manage this existing installation and download the latest version?\n\nYour player options are preserved. Old-version files are removed after a successful update. Future updates are automatic.\n\n" + target,
                "Set up Warlords", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                SetStatus("Nothing was changed. You can choose Install Warlords when you’re ready.");
                return;
            }
        }
        await InstallCurrentAsync(token, true);
    }

    private async void Verify_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        var source = await LoadChannelAsync(_channelLocation, token);
        var valid = await _installer.VerifyAsync(GameRootBox.Text.Trim(), source.Release, Reporter(), token, true);
        await InspectGameAsync(token);
        _releaseReady = valid && _inspection?.CanPlay == true && _managedInstallation;
        if (_releaseReady) RememberSelection();
        _showOperationResult = true;
        SetStatus(_releaseReady ? "Your Warlords files are up to date."
            : valid && _inspection?.CanPlay != true ? "The Warlords files passed verification. Finish the setup steps before playing."
            : valid ? "Files are up to date. Choose Install Warlords once to enable automatic updates."
            : "Some Warlords files need updating. Choose Repair Warlords to replace them.");
    });

    private async Task PlayCurrentAsync(CancellationToken token)
    {
        if (!await RefreshAndSynchronizeAsync(_channelLocation, token) || _source is null) return;
        var root = GameRootBox.Text.Trim();
        var release = _source.Release;
        DateTime started = default;
        var valid = await _installer.VerifyAndRunAsync(root, release, Reporter(), token, () =>
        {
            started = DateTime.UtcNow;
            _game.PlayUnderLock(root, release);
        });
        _releaseReady = valid;
        _steamOpened = valid;
        if (valid) StartDiagnosis(started, automatic: true);
        SetStatus(valid
            ? (WineSteam.Active ? "Launch requested. " : "Steam opened. ")
                + $"In Bannerlord's launcher, enable Native, Multiplayer, Armory and Warlords {_source.Release.Version}, then Play."
            : "Some Warlords files need updating. Choose Repair Warlords before playing.");
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        SetStatus("Cancelling safely…");
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_busy) return;
        e.Cancel = true;
        _closeAfterOperation = true;
        if (!_uninstalling) _operation?.Cancel();
        SetStatus("Finishing the current file operation before closing…");
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.DataDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = Net48.QuoteArgument(App.DataDirectory), UseShellExecute = true });
        }
        catch (Exception ex) { SetStatus("Could not open the logs folder: " + ex.Message); }
    }

    private void GameStartHelp_Click(object sender, RoutedEventArgs e)
    {
        SettingsExpander.IsExpanded = true;
        SettingsExpander.UpdateLayout();
        GameLogsButton.Focus();
        GameStartHelp.BringIntoView();
        if (DiagnoseButton.IsEnabled) Diagnose_Click(sender, e);
    }

    private void OpenGameLogs_Click(object sender, RoutedEventArgs e)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Mount and Blade II Bannerlord", "logs");
        if (Directory.Exists(path))
            OpenLink(path, "the Bannerlord logs folder");
        else
            MessageBox.Show(this, "Bannerlord’s logs folder is missing. Try starting Bannerlord, then open the game logs again.",
                "Bannerlord logs", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SmartAppControlGuide_Click(object sender, RoutedEventArgs e) => OpenLink(Profile.SmartAppControlGuideUrl, "Microsoft’s Smart App Control guide");

    // Fixed addresses from Profile only; never built from channel or remote data.
    private void Website_Click(object sender, RoutedEventArgs e) => OpenLink(Profile.WebsiteUrl, "the StratLords website");

    private void Discord_Click(object sender, RoutedEventArgs e) => OpenLink(Profile.DiscordUrl, "the StratLords Discord");

    private void GitHub_Click(object sender, RoutedEventArgs e) => OpenLink(Profile.GitHubUrl, "the Warlords GitHub page");

    private void OpenLink(string url, string name)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { SetStatus("Could not open " + name + ": " + ex.Message); }
    }

    // Never blocks the mod update or Play: any failure only hides the button.
    private async Task CheckLauncherUpdateAsync()
    {
        try
        {
            _launcherUpdate = await _channels.CheckLauncherUpdateAsync(CancellationToken.None);
            if (_windowClosed || _launcherUpdate is null) return;
            LauncherUpdateText.Text = "Update launcher " + _launcherUpdate.Version;
            LauncherUpdateButton.Visibility = Visibility.Visible;
            Append("Launcher " + _launcherUpdate.Version + " is available. Choose Update launcher at the top.");
        }
        catch (Exception ex)
        {
            App.Log("Launcher update check skipped: " + ex.Message);
        }
    }

    private async void UpdateLauncher_Click(object sender, RoutedEventArgs e) => await RunAsync(UpdateLauncherAsync);

    // Swaps this exe for the signed newer one, then restarts. Mod files are not touched.
    private async Task UpdateLauncherAsync(CancellationToken token)
    {
        var update = _launcherUpdate ?? throw new InvalidOperationException("No launcher update is available.");
        if (MessageBox.Show(this,
            $"Update the Warlords launcher from {Profile.LauncherVersion} to {update.Version}?\n\n"
            + "The launcher downloads the new version, checks its signature and fingerprint, and restarts. Your Warlords mod files are not touched.",
            "Update launcher", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        SetStatus("Downloading launcher " + update.Version + "…", "Updating the launcher");
        StartSteps(LauncherSteps);
        var current = App.LauncherPath;
        var arguments = Environment.GetCommandLineArgs().Skip(1).Where(arg => arg != App.AfterUpdateArgument).Append(App.AfterUpdateArgument);
        var restart = new ProcessStartInfo(current) { Arguments = string.Join(" ", arguments.Select(Net48.QuoteArgument)), UseShellExecute = false };
        try
        {
            await _channels.DownloadLauncherAsync(update, App.NewLauncherPath, Reporter(), token);
            ShowStep("swap", "Swapping the old launcher for the new one");
            await SwapLauncherAsync(current, App.NewLauncherPath, App.OldLauncherPath, () =>
            {
                ShowStep("restart", "Restarting the launcher");
                // The new instance waits for OnExit to release the mutex.
                using var process = Process.Start(restart)
                    ?? throw new InvalidOperationException("Windows did not start the updated launcher.");
            }, token);
        }
        catch (UnauthorizedAccessException)
        {
            EndSteps(false, reason: "the launcher folder can't be changed");
            OpenLink(Profile.LauncherReleasesUrl, "the launcher download page");
            SetStatus("The launcher's folder can't be changed. Download the new Warlords.exe from the Warlords releases page.");
            return;
        }
        _closeAfterOperation = true;
        EndSteps(true);
        SetStatus("Launcher " + update.Version + " installed. Restarting…");
    }

    internal static async Task SwapLauncherAsync(string current, string downloaded, string backup, Action restart, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Windows allows the running executable to be moved but not overwritten.
        File.Delete(backup);
        File.Move(current, backup);
        try
        {
            // Antivirus often holds a freshly written exe for a moment.
            for (var attempt = 1; ; attempt++)
            {
                try { File.Move(downloaded, current); break; }
                catch (IOException) when (attempt < 5) { await Task.Delay(1000, token); }
            }
            restart();
        }
        catch (Exception failure)
        {
            try { SafeFiles.MoveReplacing(backup, current); }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Launcher update failed and the previous launcher could not be restored. It is saved at {backup}.",
                    new AggregateException(failure, rollback));
            }
            throw;
        }
    }

    private async void ConfirmArmory_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _inspection is null || sender is not Button { DataContext: ArmoryCopy { CanConfirm: true } copy }
            || !_inspection.ArmoryCopies.Contains(copy)) return;
        _game.ArmoryChoice = _inspection.ArmoryCandidate;
        await RunAsync(RefreshAndSynchronizeAsync);
    }

    private async void ForgetArmory_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _game.ArmoryChoice = null;
        await RunAsync(RefreshAndSynchronizeAsync);
    }

    private void OpenArmoryFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ArmoryCopy copy }) return;
        try
        {
            if (!Directory.Exists(copy.Folder)) throw new DirectoryNotFoundException();
            Process.Start(new ProcessStartInfo(copy.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, "Could not open this folder. Choose Check again.\n" + copy.Folder, "Armory");
        }
    }

    private void Armory_Click(object sender, RoutedEventArgs e) => OpenArmoryPage();

    private void OpenArmoryPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://steamcommunity.com/sharedfiles/filedetails/?id=3712562953") { UseShellExecute = true });
            SetStatus("Armory’s Steam Workshop page is open. Subscribe and wait for Steam to finish. The launcher moves on by itself.");
        }
        catch (Exception ex)
        {
            _hadError = true;
            SetStatus("Could not open the Armory page: " + ex.Message);
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    // Close() keeps the OnClosing path that finishes a file operation first.
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateWindowChrome()
    {
        var maximized = WindowState == WindowState.Maximized;
        // A maximized custom-chrome window extends past the screen by its resize
        // frame plus the padded border; inset the content by the same amount.
        var frame = SystemParameters.WindowResizeBorderThickness;
        var padded = GetSystemMetrics(SmCxPaddedBorder) / VisualTreeHelper.GetDpi(this).DpiScaleX;
        WindowFrame.Margin = maximized
            ? new Thickness(frame.Left + padded, frame.Top + padded, frame.Right + padded, frame.Bottom + padded)
            : new Thickness();
        WindowFrame.BorderThickness = new Thickness(maximized ? 0 : 1);
        MaximizeGlyph.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    private void StartSplash()
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        ((Storyboard)FindResource("HeroDrift")).Begin(this, true);
        var splash = ((Storyboard)FindResource("SplashStoryboard")).Clone();
        splash.Completed += (_, _) => FinishSplash();
        _splash = splash;
        splash.Begin(this, true);
    }

    // Removing the animation restores the finished layout: overlay collapsed,
    // not hit-testable, content fully visible.
    private void FinishSplash()
    {
        var splash = _splash;
        if (splash is null) return;
        _splash = null;
        splash.Remove(this);
    }

    private const int SmCxPaddedBorder = 92;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
