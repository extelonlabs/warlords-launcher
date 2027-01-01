using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;

namespace Warlords.Launcher;

internal static class StartupGameLog
{
    // Never copy raw log lines into diagnostics. Even the startup section can contain login data.
    private static readonly Regex AssemblyName = new(
        @"(?<![\w.])(?<name>MBWarlords\.LastConcord(?:\.View|\.GauntletUI)?|StrategusBattleBridge\.GauntletUI|0Harmony|Bannerlord\.UIExtenderEx|Concentus|TaleWorlds\.[A-Za-z0-9.]{1,100}?)(?:\.dll\b|(?=,\s*Version=))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static List<StartupEvidence> Read(ModuleSlot slot, DateTime sinceUtc, DateTime untilUtc,
        CancellationToken token, out bool incomplete)
    {
        incomplete = false;
        var findings = new List<StartupEvidence>();
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Mount and Blade II Bannerlord", "logs");
            SafeFiles.NoLinks(folder);
            // LastWriteTime includes gameplay and may be stale while the game still has the log open.
            var log = new DirectoryInfo(folder).EnumerateFiles("rgl_log_*.txt")
                .Where(f => f.CreationTimeUtc >= sinceUtc && f.CreationTimeUtc <= untilUtc
                    && Regex.IsMatch(f.Name, @"^rgl_log_[0-9]+\.txt$", RegexOptions.IgnoreCase))
                .OrderByDescending(f => f.CreationTimeUtc).FirstOrDefault();
            if (log is null) return findings;
            DateTime start = log.CreationTimeUtc;
            string text = Prefix(log.FullName, token);
            // Bannerlord enumerates SubModule.xml for disabled mods too. Require active use.
            // A legacy DEV release shares Main's ID. Only its own bin path
            // identifies that release unambiguously in an older game log.
            bool Loaded(ModuleSlot mod) => Has(text, $@"\Modules\{mod.Folder}\bin\")
                || Has(text, $"/Modules/{mod.Folder}/bin/");
            if (Loaded(slot.Other) || (!Loaded(slot) && !Has(text, $"*{slot.ModuleId}*")))
            {
                findings.Add(new("pending", "", "", start));
                return findings;
            }

            Scan(text, start, findings, token);
            if (findings.Exists(f => f.Kind == "success")) return findings;
            var errors = new FileInfo(Path.Combine(folder, log.Name.Replace("rgl_log_", "rgl_log_errors_")));
            if (errors.Exists && Math.Abs((errors.CreationTimeUtc - start).TotalSeconds) <= 3)
                Scan(Prefix(errors.FullName, token), start, findings, token);
            if (findings.Count == 0) findings.Add(new("pending", "", "", start));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            incomplete = true;
        }
        return findings;
    }

    private static string Prefix(string path, CancellationToken token)
    {
        SafeFiles.NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        token.ThrowIfCancellationRequested();
        var buffer = new char[Math.Min(stream.Length, 512 * 1024)];
        return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
    }

    private static bool Has(string text, string value) => text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    private static void Scan(string text, DateTime start, List<StartupEvidence> findings, CancellationToken token)
    {
        using var lines = new StringReader(text);
        string pending = "";
        int context = 0;
        while (lines.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (Has(line, "LastConcordLobbyGauntletScreen::HandleActivate"))
            {
                findings.Clear();
                findings.Add(new("success", "", "Warlords lobby opened.", start));
                return;
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (Has(line, "Assembly load result: SUCCESS") || --context <= 0) pending = "";
            bool loading = Has(line, "Loading assembly:");
            bool policy = Has(line, "0x800711C7");
            bool failed = Has(line, "Cannot load:") || Has(line, "Could not load file or assembly")
                || Has(line, "Failed to load assembly") || Has(line, "Assembly load result: FAIL")
                || Has(line, "missing or conflicting dependency");
            if (!loading && !failed && !policy) continue;
            var match = AssemblyName.Match(line);
            if (loading || match.Success)
            {
                pending = match.Success ? match.Groups["name"].Value + ".dll" : "";
                context = 6;
            }
            if (policy)
            {
                findings.Clear();
                findings.Add(new("policy", pending, "Bannerlord reported Windows App Control error 0x800711C7.", start));
                continue;
            }
            if (!failed || pending.Length == 0 || findings.Count != 0) continue;
            bool missingGame = pending.StartsWith("TaleWorlds.", StringComparison.OrdinalIgnoreCase)
                && (Has(line, "cannot find the file") || Has(line, "0x80070002") || Has(line, "FileNotFoundException"));
            findings.Add(new(missingGame ? "game" : "load", pending, "Bannerlord reported an assembly load failure.", start));
        }
    }
}
