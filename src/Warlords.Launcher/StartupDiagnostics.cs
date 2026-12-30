using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Warlords.Launcher;

internal sealed record StartupEvidence(string Kind, string File, string Detail, DateTime TimeUtc);

public partial class MainWindow
{
    private CancellationTokenSource? _diagnosis;
    private string _startupReport = "";

    private static bool IsVersionMismatch(string message) =>
        message.StartsWith("Native: found ", StringComparison.Ordinal)
        || message.StartsWith("Multiplayer: found ", StringComparison.Ordinal);

    private string SteamVersionInstructions =>
        $"In Steam, open Bannerlord → Properties → Betas. Select {RequiredGameVersion} (None if it’s the current release). Wait for the download, then choose Check again.";

    private void StopDiagnosis()
    {
        _diagnosis?.Cancel();
        _diagnosis = null;
        DiagnoseButton.Content = "_Diagnose startup problems";
        _startupReport = "";
        DiagnosisPanel.Visibility = Visibility.Collapsed;
    }

    private void DismissDiagnosis_Click(object sender, RoutedEventArgs e) => StopDiagnosis();
    private void Security_Click(object sender, RoutedEventArgs e) => OpenLink("windowsdefender:", "Windows Security");

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (_startupReport.Length == 0) return;
        try
        {
            Clipboard.SetText(_startupReport);
            CopyReportButton.Content = "Report copied";
        }
        catch (System.Runtime.InteropServices.ExternalException) { CopyReportButton.Content = "Clipboard busy – try again"; }
    }

    private void Diagnose_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy) StartDiagnosis(DateTime.UtcNow.AddMinutes(-30), automatic: false);
    }

    private async void StartDiagnosis(DateTime since, bool automatic)
    {
        StopDiagnosis();
        using var request = new CancellationTokenSource();
        _diagnosis = request;
        var token = request.Token;
        string root = GameRootBox.Text.Trim();
        var release = _source?.Release;
        DiagnoseButton.IsEnabled = automatic;
        if (!automatic) DiagnoseButton.Content = "Checking recent startup…";
        try
        {
            var result = await Task.Run(() => CheckStartupAsync(root, release, since, automatic, token), token);
            if (token.IsCancellationRequested || result == null || _windowClosed) return;
            ShowDiagnosis(result, release);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _windowClosed) return;
            App.Log("Startup diagnostics unavailable: " + ex.GetType().Name);
            if (!automatic) ShowDiagnosis(new("unknown", "", "Startup logs could not be checked.", DateTime.UtcNow), release);
        }
        finally
        {
            if (_diagnosis == request)
            {
                _diagnosis = null;
                DiagnoseButton.Content = "_Diagnose startup problems";
                DiagnoseButton.IsEnabled = !_busy && _inspection?.GameFound == true;
            }
        }
    }

    private static async Task<StartupEvidence?> CheckStartupAsync(string root, ReleaseChannel? release,
        DateTime since, bool automatic, CancellationToken token)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var deadline = TimeSpan.FromMinutes(3);
        var from = since;
        bool retried = false;
        StartupEvidence? issue;
        bool partial;
        do
        {
            if (automatic) await Task.Delay(5000, token).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            var game = StartupGameLog.Read(since, now, token, out bool logUnavailable).FirstOrDefault();
            if (game?.Kind == "success")
            {
                if (automatic) return null;
                issue = game;
                partial = logUnavailable;
                break;
            }
            // Read only new Windows events, with overlap for late event delivery.
            if (game != null && from < game.TimeUtc.AddSeconds(-2)) from = game.TimeUtc.AddSeconds(-2);
            var events = StartupWindowsEvents.Read(root, from, now, token, out bool eventsUnavailable);
            from = now.AddSeconds(-10);
            partial = logUnavailable || eventsUnavailable;
            if (game?.Kind == "pending") game = null;
            issue = events.Where(e => game == null || (game.File.Length == 0
                    ? e.Kind == game.Kind : e.File.Equals(game.File, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(e => e.TimeUtc).FirstOrDefault() ?? game;
            if (automatic && !retried && issue?.Kind is ("game" or "load"))
            {
                retried = true;
                continue;
            }
            if (issue != null || !automatic) break;
        } while (timer.Elapsed < deadline);
        if (automatic && issue == null) return null;

        string integrity = "Mod DLLs could not be checked. Choose Check again to refresh the build.";
        if (release != null)
        {
            try
            {
                string folder = Path.Combine(root, "Modules", "StratLords");
                int checkedCount = 0;
                foreach (var file in release.Files.Where(f => f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                {
                    token.ThrowIfCancellationRequested();
                    string path = SafeFiles.Under(folder, file.Path);
                    if (!await SafeFiles.MatchesAsync(path, file.Size, file.Sha256, token).ConfigureAwait(false))
                    {
                        integrity = Path.GetFileName(path) + " is missing or differs from the selected build.";
                        if (issue?.Kind is not ("policy" or "defender"))
                            issue = new("repair", "", "", DateTime.UtcNow);
                        break;
                    }
                    checkedCount++;
                    integrity = $"{checkedCount} mod DLLs match the selected build.";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                integrity = "Some mod DLLs could not be read. Close Bannerlord and choose Verify files.";
            }
        }
        issue ??= new("unknown", "", "No specific failure found in the last 30 minutes.", DateTime.UtcNow);
        string detail = (issue.Detail + " " + integrity).Trim();
        if (partial) detail += " Some logs were unavailable or incomplete.";
        return issue with { Detail = detail };
    }

    private void ShowDiagnosis(StartupEvidence issue, ReleaseChannel? release)
    {
        const string steam = "In Steam, right-click Bannerlord → Properties → Installed Files → Verify integrity of game files. Wait for downloads to finish, then start Multiplayer again.";
        const string support = "If it still fails, copy this report and send it to Warlords support with the newest rgl_log after reviewing it for private details.";
        var (title, steps) = issue.Kind switch
        {
            "policy" => ("Windows blocked a file",
                "Open Windows Security → App & browser control → Smart App Control settings. If it’s On, there’s no individual app exception. Keep protection on and send this report to Warlords support to request a signed build. If it’s off or missing, ask your PC administrator to review the App Control policy for this file. Reinstalling the same file won’t change the policy."),
            "defender" => ("Microsoft Defender took action",
                "Open Windows Security → Virus & threat protection → Protection history. Find the matching file and time. Leave the file quarantined and send the detection name and this report to support for review. Once a cleared update is available, close Bannerlord and choose Settings & help → Reinstall / repair."),
            "repair" => ("Warlords files need attention",
                "Close Bannerlord. Check that you selected the intended Main or DEV build. Choose Settings & help → Reinstall / repair, then Verify files. If a file disappears again, check Windows Security → Protection history."),
            "game" => ("Bannerlord could not find a game dependency", steam),
            "load" => ("Bannerlord could not load a DLL", steam + " " + support),
            "success" => ("The latest Warlords session reached the lobby", "If a later attempt failed, try Diagnose startup problems again after the error appears."),
            _ => ("Startup problem unconfirmed", "Close Bannerlord. Choose Settings & help → Verify files. If it fails, choose Reinstall / repair. If it passes, try Play again with Warlords open. " + support)
        };
        var mismatch = _inspection?.GameMessages.FirstOrDefault(IsVersionMismatch);
        if (mismatch != null && RequiredGameVersion != null && issue.Kind is not ("policy" or "defender"))
        {
            title = "Bannerlord version mismatch";
            steps = mismatch + " " + SteamVersionInstructions;
        }
        string file = issue.File.Length == 0 ? "" : issue.File + " · ";
        string summary = $"{file}{issue.TimeUtc.ToLocalTime():g}\n{issue.Detail}";
        _startupReport = $"Warlords Launcher {Profile.LauncherVersion} · {release?.Version ?? "build unavailable"}\n{title}\n{summary}";
        DiagnosisTitle.Text = title;
        DiagnosisBody.Text = summary + "\n\n" + steps;
        SecurityButton.Visibility = issue.Kind is "policy" or "defender" ? Visibility.Visible : Visibility.Collapsed;
        PolicyButton.Visibility = issue.Kind == "policy" ? Visibility.Visible : Visibility.Collapsed;
        CopyReportButton.Content = "Copy report";
        DiagnosisPanel.Visibility = Visibility.Visible;
        DiagnosisPanel.BringIntoView();
    }
}
