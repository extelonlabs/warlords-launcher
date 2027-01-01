using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace Warlords.Launcher;

internal sealed class VersionSelectionException : IOException
{
    internal VersionSelectionException(string message) : base(message) { }
}

// Keep this preference separate so older launchers can still read settings.json.
// A pin has no authority. Only a freshly authenticated Main catalog can supply files.
internal sealed record VersionPin(string BuildId, string Version, string Commit)
{
    private static string FileName => Path.Combine(App.DataDirectory, "main-version.txt");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static VersionPin From(ReleaseChannel release) => new(release.BuildId, release.Version, release.SourceCommit);
    private bool Valid => !string.IsNullOrWhiteSpace(BuildId) && BuildId.Length <= 200 && !Array.Exists(BuildId.ToCharArray(), char.IsControl)
        && Regex.IsMatch(Version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z") && System.Version.TryParse(Version, out _)
        && Regex.IsMatch(Commit, @"\A[a-f0-9]{40}\z");
    internal static VersionPin? Read()
    {
        string path = FileName;
        SafeFiles.RequireLocalDrive(path);
        SafeFiles.NoLinks(path);
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 1024) throw new InvalidDataException();
            using var reader = new StreamReader(file, Utf8, false);
            string value = reader.ReadToEnd();
            if (value == "auto") return null;
            var fields = value.Split('\n');
            if (fields.Length != 3) throw new InvalidDataException();
            var result = new VersionPin(fields[0], fields[1], fields[2]);
            if (!result.Valid) throw new InvalidDataException();
            return result;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void Save(VersionPin? pin)
    {
        string value = pin == null ? "auto" : pin.BuildId + "\n" + pin.Version + "\n" + pin.Commit;
        if (pin != null && !pin.Valid) throw new InvalidDataException("Invalid version selection.");
        string path = FileName;
        SafeFiles.RequireLocalDrive(path);
        SafeFiles.NoLinks(path);
        Directory.CreateDirectory(App.DataDirectory);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        bool owned = false;
        try
        {
            SafeFiles.NoLinks(temp);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                var bytes = Utf8.GetBytes(value);
                output.Write(bytes, 0, bytes.Length);
                output.Flush(true);
            }
            SafeFiles.NoLinks(path);
            SafeFiles.MoveReplacing(temp, path);
            owned = false;
        }
        finally
        {
            if (owned) { SafeFiles.NoLinks(temp); File.Delete(temp); }
        }
    }
}

public partial class MainWindow
{
    private VersionPin? _pin;
    private bool _pinUnreadable;
    private ChannelSource? _live;
    private int _versionView;
    private bool Pinned => !_channelOverride && !IsDev && (_pin != null || _pinUnreadable);
    private bool Historical => Pinned && _pin != null && _live != null && _pin != VersionPin.From(_live.Release);

    private void ReadPin()
    {
        try { _pin = VersionPin.Read(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            _pinUnreadable = true;
            App.Log("Could not read Main version selection.");
        }
    }

    private void UpdateVersionControls()
    {
        VersionsButton.Visibility = IsDev || _channelOverride ? Visibility.Collapsed : Visibility.Visible;
        VersionsButton.IsEnabled = !_busy && _live != null;
        VersionRows.IsEnabled = LiveButton.IsEnabled = !_busy;
        bool open = VersionsPanel.Visibility == Visibility.Visible;
        VersionsButton.Content = (Pinned ? "Mod version · " + (_pin?.Version ?? "Choose") : "Mod version · Auto") + (open ? "  ▴" : "  ▾");
        AutomationProperties.SetName(VersionsButton, "Choose Warlords mod version, "
            + (Pinned ? _pin == null ? "selection unavailable" : "pinned to " + _pin.Version : "automatic")
            + (open ? ", expanded" : ", collapsed"));
        LiveButton.Visibility = PinNotice.Visibility = Pinned ? Visibility.Visible : Visibility.Collapsed;
        PinNotice.Text = _pinUnreadable ? "Saved version unavailable. Choose a version or follow live to resume."
            : Historical ? $"Pinned to {_pin!.Version}. Live servers use {_live!.Release.Version}. You may be unable to join."
            : Pinned ? $"Pinned to {_pin!.Version}. Choose Follow live to resume automatic mod updates." : "";
    }

    private async Task<ChannelSource> SelectMainAsync(ChannelSource live, CancellationToken token)
    {
        _live = live;
        if (_pinUnreadable) throw new VersionSelectionException("Saved selection unreadable. Choose a mod version or Follow live.");
        if (_pin == null) return live;
        IReadOnlyList<ChannelSource> choices = new[] { live };
        if (Historical) choices = await _channels.LoadVersionsAsync(live, token);
        ChannelSource selected;
        try { selected = ModVersions.Select(choices, _pin.BuildId); }
        catch (InvalidDataException) { throw new VersionSelectionException($"Warlords {_pin.Version} is unavailable. Retry, choose another version or Follow live."); }
        if (VersionPin.From(selected.Release) != _pin) throw new VersionSelectionException("The pinned build changed. Choose a version again or Follow live.");
        return selected;
    }

    private void VersionHint(string text)
    {
        AutomationProperties.SetLiveSetting(VersionsHelp, AutomationLiveSetting.Polite);
        VersionsHelp.Text = text;
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(VersionsHelp)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void CloseVersions()
    {
        ++_versionView;
        VersionRows.Children.Clear();
        VersionsPanel.Visibility = Visibility.Collapsed;
        UpdateVersionControls();
        if (VersionsButton.IsEnabled) VersionsButton.Focus();
        else LiveButton.Focus();
    }

    private async void Versions_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _live is not { } live || IsDev || _channelOverride) return;
        if (VersionsPanel.Visibility == Visibility.Visible)
        {
            CloseVersions();
            return;
        }
        int view = ++_versionView;
        VersionsPanel.Visibility = Visibility.Visible;
        VersionRows.Children.Clear();
        VersionHint("Checking approved releases…");
        UpdateVersionControls();
        try
        {
            var choices = await _channels.LoadVersionsAsync(live, CancellationToken.None);
            if (!_windowClosed && ReferenceEquals(_live, live) && view == _versionView) ShowVersions(choices);
        }
        catch (Exception ex)
        {
            if (_windowClosed || !ReferenceEquals(_live, live) || view != _versionView) return;
            App.Log("Optional version list unavailable: " + ex.GetType().Name);
            ShowVersions(new[] { live });
            VersionHint("Other versions could not be verified. Reopen this list to retry.");
        }
    }

    private bool IsInstalledRelease(ReleaseChannel release) => _releaseReady && _source != null
        && VersionPin.From(_source.Release) == VersionPin.From(release);

    private string VersionAdvice(ReleaseChannel release)
    {
        // Only the active, verified installation can supply descriptor-only details.
        // A historical target must never inherit the current build's support list.
        bool installed = IsInstalledRelease(release);
        string? recommended = installed ? _inspection?.RecommendedGameVersion : release.RequiredGameVersion;
        if (!ReleaseChannel.ValidGame(recommended)) recommended = release.RequiredGameVersion;
        if (!ReleaseChannel.ValidGame(recommended)) return "Bannerlord compatibility unknown";
        string preferred = recommended!.TrimStart('v');
        var extra = installed && _inspection != null
            ? _inspection.AdditionalGameVersions.Where(v => v != recommended).Select(v => v.TrimStart('v')).ToArray()
            : release.IsWorkshop205 ? new[] { ReleaseChannel.Workshop205Extra.TrimStart('v') } : Array.Empty<string>();
        string summary = "Bannerlord " + preferred + " recommended"
            + (extra.Length == 0 ? "" : " · Also supports " + string.Join(", ", extra));
        if (_inspection?.InstalledGameVersion is not { } game) return summary;
        string current = game.TrimStart('v');
        return summary + " · Your " + current + (current == preferred || extra.Contains(current) ? " is supported" : " is unconfirmed");
    }

    private static string VersionFootprint(ReleaseChannel release)
    {
        static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / 1073741824d:0.00} GiB"
            : bytes >= 1L << 20 ? $"{bytes / 1048576d:0.0} MiB" : $"{Math.Ceiling(bytes / 1024d):0} KiB";
        long full = release.SchemaVersion == 2 ? release.Archives.Sum(a => a.PackageSize) : release.PackageSize;
        long temp = release.SchemaVersion == 2 ? release.Archives.Max(a => a.PackageSize) : release.PackageSize;
        return $"Full download {Size(full)} · Staging {Size(release.Files.Sum(f => f.Size))} · Largest temporary archive {Size(temp)}";
    }

    private void ShowVersions(IReadOnlyList<ChannelSource> choices)
    {
        VersionRows.Children.Clear();
        VersionHint("Auto follows live servers. Pin a build to stop automatic mod updates."
            + (choices.Count == 1 ? " Only the live build is offered." : " Other builds may not join live servers."));
        foreach (var choice in choices)
        {
            var release = choice.Release;
            bool live = ReferenceEquals(choice, choices[0]);
            bool selected = VersionPin.From(release) == _pin;
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var button = new Button { Content = selected ? "Pinned" : live ? "Pin live build…" : "Switch to " + release.Version + "…",
                IsEnabled = !selected, MinWidth = 132, Padding = new Thickness(12, 6, 12, 6) };
            string title = release.Version + (live ? " · Live servers" : " · Other build")
                + (IsInstalledRelease(release) ? " · Installed" : "") + " · Armory " + release.RequiredArmoryVersion.TrimStart('v');
            string advice = VersionAdvice(release);
            AutomationProperties.SetName(button, (selected ? "Pinned " : "Review pin for ") + title + ". " + advice);
            button.Click += (_, _) => PreviewVersion(choice);
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            var details = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            details.Children.Add(new TextBlock { Text = title, Foreground = (Brush)FindResource(live ? "Accent" : "Text"),
                FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            details.Children.Add(new TextBlock { Text = advice, Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap });
            row.Children.Add(details);
            VersionRows.Children.Add(row);
        }
    }

    private void Live_Click(object sender, RoutedEventArgs e) => PreviewVersion(null);

    private void PreviewVersion(ChannelSource? target)
    {
        if (_busy || IsDev || _channelOverride || _windowClosed) return;
        var live = _live;
        int view = ++_versionView;
        var release = (target ?? live)?.Release;
        var pin = target == null ? null : VersionPin.From(target.Release);
        bool staying = release != null && IsInstalledRelease(release);
        string action = target == null ? "Follow live" : (staying ? "Pin " : "Switch to ") + target.Release.Version;
        string message = target == null ? "Resume automatic mod updates with the latest live build?"
            : $"Pin Warlords {target.Release.Version} and stop automatic mod updates?"
                + (live?.Release.BuildId != target.Release.BuildId ? " You may be unable to join live servers." : "");
        if (release != null)
        {
            message += $"\nWarlords {release.Version} · Armory {release.RequiredArmoryVersion.TrimStart('v')} · {VersionAdvice(release)}"
                + (staying ? "\nAlready installed. Only verification is expected."
                    : "\n" + VersionFootprint(release) + ". Reusing files can reduce the download.");
        }
        else message += "\nDownload size and compatibility are unknown until Main reconnects.";
        message += "\nManaged files sync now and retry on startup. Player options are kept.";

        VersionsPanel.Visibility = Visibility.Visible;
        VersionRows.Children.Clear();
        UpdateVersionControls();
        VersionHint(message);
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var confirm = new Button { Content = action, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel" };
        AutomationProperties.SetHelpText(confirm, message);
        confirm.Click += async (_, _) =>
        {
            if (view != _versionView || _busy || _windowClosed || !ReferenceEquals(live, _live)) return;
            CloseVersions();
            await SwitchVersionAsync(pin);
        };
        cancel.Click += (_, _) => CloseVersions();
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        VersionRows.Children.Add(buttons);
        cancel.Focus();
    }

    private Task SwitchVersionAsync(VersionPin? pin) => RunAsync(async token =>
    {
        if (IsDev || _channelOverride) return;
        VersionPin.Save(pin);
        _pin = pin;
        _pinUnreadable = false;
        await RefreshAndSynchronizeAsync(token);
    });
}
