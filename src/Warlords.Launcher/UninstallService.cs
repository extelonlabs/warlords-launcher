using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Warlords.Launcher;

public sealed record UninstallResult(string? SavedPath, bool CleanupIncomplete);

public sealed partial class InstallService
{
    private const string InventoryName = ".warlords-launcher-files.json";
    internal sealed record InstallInventory(InstalledState State, List<ReleaseFile> Files);

    internal static bool IsManagedInstallation(string root, bool dev = false)
    {
        try
        {
            SafeFiles.RequireLocalDrive(root);
            var slot = ModuleSlot.FromDev(dev);
            return ManagedBuild(Path.Combine(root, "Modules", slot.Folder), slot) != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonFormatException or System.Xml.XmlException
            or ArgumentException or NotSupportedException or InvalidOperationException or InvalidDataException)
        {
            return false;
        }
    }

    private static InstalledState? ManagedBuild(string target, ModuleSlot slot, bool legacyRecovery = false)
    {
        var state = InstalledBuild(target);
        if (state is not { SchemaVersion: 1 } || !ModuleVersion.IsMatch(state.Version ?? "")
            || !Commit.IsMatch(state.SourceCommit ?? "") || string.IsNullOrWhiteSpace(state.BuildId)
            || !Regex.IsMatch(state.Transaction ?? "", @"^[0-9a-f]{32}\z")) return null;
        var module = SafeFiles.ReadXml(InstalledDescriptor(target)).Root;
        return slot.Accepts(module, legacyRecovery)
            && module!.Element("Version")?.Attribute("value")?.Value.TrimStart('v') == state.Version ? state : null;
    }

    private static bool StampMatches(string[] lines, string target, InstalledState state) =>
        lines.Length >= 5 && lines[0] == StampVersion && string.Equals(lines[1], SafeFiles.Long(target), StringComparison.OrdinalIgnoreCase)
        && lines[2] == state.SourceCommit && lines[3] == state.BuildId;

    // Old stamps identify the original path. Materialize their validated file
    // list (or the exact signed release) before that path changes. A failure
    // leaves either the old records or a complete inventory in the old folder.
    // The original stamp may still be needed by another copy, so leave it alone.
    private static string WriteMigratingInventory(string modules, string inventory, InstalledState state,
        Dictionary<string, ReleaseFile> files, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string text = LauncherJson.SerializeInstallInventory(new InstallInventory(state, files.Values.ToList()));
        string temp = SafeFiles.Under(RecoveryFolder(modules, true, ModuleSlot.Dev),
            "LegacyInventory-" + Guid.NewGuid().ToString("N") + ".tmp");
        WriteNewText(temp, text, MaximumInventory);
        using var sha = SHA256.Create();
        string digest = Net48.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
        MoveAddition(temp, inventory, AdditionIdentity(temp, false), digest, token);
        return digest;
    }

    private static Dictionary<string, ReleaseFile> RemovalFiles(string gameRoot, string target, InstalledState state, ReleaseChannel? release, string[] stamp)
    {
        const string missing = "No matching Warlords file list was found. Nothing was removed. Back up custom files, then verify the installed build or use Reinstall / repair.";
        const string damaged = "The Warlords file list is damaged. Nothing was removed. Back up custom files before using Reinstall / repair.";
        string path = SafeFiles.Under(target, InventoryName);
        List<ReleaseFile> files;
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > MaximumInventory) throw new InvalidDataException(damaged);
            InstallInventory? inventory;
            try { inventory = LauncherJson.DeserializeInstallInventory(File.ReadAllText(path)); }
            catch (JsonFormatException ex) { throw new InvalidDataException(damaged, ex); }
            if (inventory == null || inventory.State != state) throw new InvalidDataException(damaged);
            files = inventory.Files;
        }
        // Launchers through 0.5.21 wrote only a per-user verification stamp.
        else if (release != null && release.SourceCommit == state.SourceCommit && release.Version == state.Version && release.BuildId == state.BuildId)
        {
            CatalogTrust.Require(release, gameRoot);
            ValidateRelease(release);
            files = release.Files;
        }
        else
        {
            if (!StampMatches(stamp, target, state)) throw new InvalidDataException(missing);
            files = [];
            foreach (string line in stamp.Skip(4))
            {
                if (line.Length == 0) continue;
                string[] parts = line.Split('|');
                if (parts.Length != 4 || !long.TryParse(parts[1], out long size) || !long.TryParse(parts[3], out _))
                    throw new InvalidDataException(missing);
                files.Add(new(parts[0], size, parts[2]));
            }
        }
        if (files is not { Count: > 0 and <= MaximumFiles }) throw new InvalidDataException(damaged);
        Dictionary<string, ReleaseFile> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (file == null || file.Size is < 0 or > MaximumPackage || file.Sha256 is not { Length: 64 }
                || !Hash.IsMatch(file.Sha256) || !result.TryAdd(SafeFiles.Relative(file.Path), file))
                throw new InvalidDataException(damaged);
        }
        if (RequiredFiles.Any(name => !result.ContainsKey(name)) || result.ContainsKey(StateName) || result.ContainsKey(InventoryName) || result.ContainsKey(ModuleSlot.Parked))
            throw new InvalidDataException(damaged);
        result.Remove(OptionsPath);
        return result;
    }

    // One same-volume rename takes the mod out of Bannerlord and stops automatic updates.
    // After that point a failure can leave files to keep, never a partially installed mod.
    public static async Task<UninstallResult> UninstallAsync(string gameRoot, ReleaseChannel? release,
        IProgress<OperationProgress> progress, CancellationToken cancellationToken, bool dev = false)
    {
        var slot = ModuleSlot.FromDev(dev);
        if (release != null && ModuleSlot.For(release) != slot) throw new InvalidDataException("Choose the matching channel before removing a module.");
        cancellationToken.ThrowIfCancellationRequested();
        using var exclusive = AcquireLock(gameRoot);
        GameService.EnsureClosed();
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        string journal = Path.Combine(modules, slot.JournalName);
        SafeFiles.NoLinks(journal);
        if (File.Exists(journal)) throw new IOException("An interrupted update needs recovery. Choose Check again before uninstalling.");
        string target = Path.Combine(modules, slot.Folder);
        ValidateExistingTarget(target, slot);
        var state = ManagedBuild(target, slot) ?? throw new IOException("Only a launcher-managed Warlords installation can be removed.");
        string[] stamp = (ReadStamp() ?? "").Split('\n');
        var files = RemovalFiles(gameRoot, target, state, release, stamp);
        string saved = Path.Combine(RecoveryFolder(modules, true, slot), "Uninstalled-" + Guid.NewGuid().ToString("N"));
        SafeFiles.NoLinks(saved);
        GameService.EnsureClosed();
        cancellationToken.ThrowIfCancellationRequested();
        Directory.Move(target, saved);
        try
        {
            if (StampMatches(stamp, target, state)) DeleteStamp();
            if (ManagedBuild(saved, slot) != state) throw new IOException("The Warlords installation changed during removal.");
            var paths = SafeFiles.TreeFiles(saved);
            HashSet<string> folders = new(StringComparer.OrdinalIgnoreCase);
            int checkedCount = 0;
            bool incomplete = false;
            // Only use paths enumerated from the detached folder. Never delete by a path taken from metadata.
            foreach (string path in paths)
            {
                string relative = SafeFiles.RelativeTo(saved, path).Replace('\\', '/');
                if (relative == ModuleSlot.Parked) relative = Descriptor;
                if (!files.TryGetValue(relative, out var file)) continue;
                progress.Report(new("Removing verified Warlords files…", (double)checkedCount++ / files.Count));
                try
                {
                    string full = SafeFiles.Long(path);
                    if (!await SafeFiles.MatchesAsync(full, file.Size, file.Sha256, CancellationToken.None).ConfigureAwait(false)) continue;
                    SafeFiles.NoLinks(full);
                    File.Delete(full);
                    for (int i = relative.LastIndexOf('/'); i > 0; i = relative.LastIndexOf('/', i - 1))
                        if (!folders.Add(relative.Substring(0, i))) break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    incomplete = true;
                    App.Log("Could not remove " + relative + ": " + ex.Message);
                }
            }
            File.Delete(SafeFiles.Under(saved, StateName));
            File.Delete(SafeFiles.Under(saved, InventoryName));
            foreach (string relative in folders.OrderByDescending(f => f.Length))
            {
                string folder = SafeFiles.Under(saved, relative);
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            if (Directory.EnumerateFileSystemEntries(saved).Any()) return new(SafeFiles.Long(saved), incomplete);
            Directory.Delete(saved);
            return new(null, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException)
        {
            App.Log("Uninstalled Warlords. Cleanup stopped in " + saved + ": " + ex.Message);
            return new(SafeFiles.Long(saved), true);
        }
    }
}
