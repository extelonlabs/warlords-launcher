using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace Warlords.Launcher;

internal static class StartupWindowsEvents
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string drive, StringBuilder buffer, int capacity);

    public static List<StartupEvidence> Read(string gameRoot, ModuleSlot slot, DateTime sinceUtc, DateTime untilUtc,
        CancellationToken token, out bool incomplete)
    {
        List<StartupEvidence> findings = [];
        incomplete = false;
        token.ThrowIfCancellationRequested();
        if (WineSteam.Active || string.IsNullOrWhiteSpace(gameRoot))
        {
            incomplete = true;
            return findings;
        }
        string root = Path.GetFullPath(gameRoot).TrimEnd('\\') + "\\";
        // Code Integrity commonly records \Device\HarddiskVolumeN instead of a drive letter.
        string? deviceRoot = null;
        StringBuilder buffer = new(4096);
        if (root.Length >= 3 && root[1] == ':' && QueryDosDevice(root.Substring(0, 2), buffer, buffer.Capacity) != 0)
            deviceRoot = buffer.ToString() + root.Substring(2);
        else incomplete = true;

        string from = sinceUtc.ToString("O", CultureInfo.InvariantCulture);
        string to = untilUtc.ToString("O", CultureInfo.InvariantCulture);
        // Skip 3076 (audit only) and 1116 (detection without proof of action).
        foreach (var (channel, id) in new[]
        {
            ("Microsoft-Windows-CodeIntegrity/Operational", 3077),
            ("Microsoft-Windows-Windows Defender/Operational", 1117)
        })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string filter = $"*[System[EventID={id} and TimeCreated[@SystemTime >= '{from}' and @SystemTime <= '{to}']]]";
                using EventLogReader reader = new(new EventLogQuery(channel, PathType.LogName, filter)
                    { ReverseDirection = true });
                for (int i = 0; i < 64; i++)
                {
                    token.ThrowIfCancellationRequested();
                    using EventRecord? record = reader.ReadEvent(TimeSpan.FromMilliseconds(250));
                    if (record == null) break;
                    if (i == 63) incomplete = true;
                    if (record.TimeCreated is not DateTime time) continue;
                    XElement data = XElement.Parse(record.ToXml());
                    string Field(string name) => data.Descendants(data.Name.Namespace + "Data")
                        .FirstOrDefault(e => (string?)e.Attribute("Name") == name)?.Value.Trim() ?? "";
                    if (id == 3077)
                    {
                        Add(Field("File Name"), "policy", "Windows App Control blocked the file (Code Integrity 3077).");
                        continue;
                    }
                    // MPTHREAT_ACTION numbers are stable across Windows display languages.
                    string? action = Field("Action ID") switch
                    {
                        "2" => "quarantined",
                        "3" => "removed",
                        "10" => "blocked",
                        _ => null
                    };
                    if (action == null || Field("Error Code") is not ("0" or "0x0" or "0x00000000")) continue;
                    foreach (string path in Field("Path").Split(';', '\r', '\n'))
                    {
                        string file = path.Trim();
                        if (file.StartsWith("file:_", StringComparison.OrdinalIgnoreCase)) file = file.Substring(6);
                        Add(file, "defender", $"Microsoft Defender {action} the file (event 1117).");
                    }

                    void Add(string path, string kind, string detail)
                    {
                        string? file = GameBinary(path, root, deviceRoot, slot);
                        if (file != null && !findings.Any(f => f.Kind == kind && f.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
                            findings.Add(new StartupEvidence(kind, file, detail, time.ToUniversalTime()));
                    }
                }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or
                System.Security.SecurityException or System.Xml.XmlException or NotSupportedException or IOException)
            {
                // One restricted or unavailable channel must not hide evidence in the other.
                incomplete = true;
            }
        }
        return findings;
    }

    private static string? GameBinary(string path, string root, string? deviceRoot, ModuleSlot slot)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (path.StartsWith(@"\\?\", comparison) || path.StartsWith(@"\??\", comparison)) path = path.Substring(4);
        if (path.StartsWith(root, comparison)) path = path.Substring(root.Length);
        else if (deviceRoot != null && path.StartsWith(deviceRoot, comparison)) path = path.Substring(deviceRoot.Length);
        else return null;
        foreach (string prefix in new[] { $@"Modules\{slot.Folder}\", @"Modules\Native\", @"Modules\Multiplayer\", "" })
        {
            string folder = prefix + @"bin\Win64_Shipping_Client\";
            if (!path.StartsWith(folder, comparison)) continue;
            string name = path.Substring(folder.Length);
            if (name.Length <= 200 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && (name.EndsWith(".dll", comparison) || name.EndsWith(".exe", comparison))) return name;
        }
        return null;
    }
}
