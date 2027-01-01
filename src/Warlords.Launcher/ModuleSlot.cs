using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Warlords.Launcher;

// Only these constants select filesystem destinations. No URL, ZIP member, local
// setting or catalog string becomes a directory, backup name or journal path.
internal sealed class ModuleSlot
{
    internal const string Parked = ".warlords-inactive.xml";
    internal static readonly ModuleSlot Main = new(false);
    internal static readonly ModuleSlot Dev = new(true);
    private ModuleSlot(bool dev) { IsDev = dev; }
    internal static ModuleSlot FromDev(bool dev) => dev ? Dev : Main;
    internal static ModuleSlot For(ReleaseChannel release) => FromDev(release.Branch == DevAccess.Branch);
    internal bool IsDev { get; }
    internal int Index => IsDev ? 1 : 0;
    internal ModuleSlot Other => FromDev(!IsDev);
    internal string Folder => IsDev ? "WarlordsDev" : "StratLords";
    internal string ModuleId => IsDev ? "MBWarlords.LastConcord.Dev" : Profile.ModuleId;
    internal string JournalName => "." + Folder + ".warlords-update.json";
    internal string StageName => "." + Folder + ".warlords-stage";
    internal string BackupPrefix => "." + Folder + ".warlords-backup-";
    internal string RecoveryName => IsDev ? ".warlords-dev-recovery" : ".warlords-recovery";

    // Existing private builds have the same engine ID as Main. They are still
    // DEV-only, signed with the DEV key and from its disjoint version range.
    internal bool Accepts(string? id, string? version)
    {
        if (string.IsNullOrEmpty(version)) return false;
        string number = version![0] == 'v' ? version.Substring(1) : version;
        return Version.TryParse(number, out var v) && v.Build >= 0 && v.Revision == -1
            && IsDev == (v.Build >= 10000) && (id == ModuleId || (IsDev && id == Profile.ModuleId));
    }

    internal bool Accepts(XElement? module, bool legacyRecovery = false)
    {
        if (module?.Name != "Module" || module.Elements("Id").Count() != 1 || module.Elements("Version").Count() != 1)
            return false;
        string? id = module.Element("Id")?.Attribute("value")?.Value;
        string? version = module.Element("Version")?.Attribute("value")?.Value;
        return Accepts(id, version) || (legacyRecovery && !IsDev && id == Profile.ModuleId && Dev.Accepts(id, version));
    }

    internal static string ArchiveMember(string name, bool dev, ref string? prefix)
    {
        // Older signed DEV packages use StratLords/. Never accept a mixed
        // archive. In either case only the signed relative names can be written.
        prefix ??= dev && name.StartsWith("WarlordsDev/", StringComparison.Ordinal) ? "WarlordsDev/" : "StratLords/";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("The ZIP must contain only the selected module folder.");
        return name.Substring(prefix.Length);
    }
}

// A confirmation belongs to one observed installation and one authenticated
// catalog. Never let a later folder, transaction or channel inherit it.
internal sealed class LegacyDevRecoveryException : IOException
{
    internal sealed record Observation(string Folder, string Identity, InstallService.InstalledState State,
        string Marker, string MarkerHash, string? InventoryHash);
    internal Observation Original { get; }
    internal ChannelSource SignedSource { get; }

    internal LegacyDevRecoveryException(Observation original, ChannelSource source)
        : base("The old DEV file list is missing or damaged. Nothing was moved. Restore the original file list and check again, or save the entire old DEV folder before a fresh install.")
    {
        Original = original;
        SignedSource = source;
    }
}

public sealed partial class InstallService
{
    // A switch is two no-replace renames, never a directory swap or a copy.
    // A crash between them leaves both modules hidden. The next successful
    // signed check can expose exactly the selected descriptor again.
    private static bool IsParked(string target)
    {
        string active = SafeFiles.Under(target, Descriptor);
        string parked = SafeFiles.Under(target, ModuleSlot.Parked);
        if (Directory.Exists(active) || Directory.Exists(parked) || (File.Exists(parked) && File.Exists(active)))
            throw new IOException("Conflicting Warlords module descriptors. Keep both files intact and check the module folder.");
        return File.Exists(parked);
    }

    private static string InstalledDescriptor(string target) =>
        SafeFiles.Under(target, IsParked(target) ? ModuleSlot.Parked : Descriptor);

    private static void CheckJournal(string modules, ModuleSlot slot)
    {
        string path = SafeFiles.Under(modules, slot.JournalName);
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException("An interrupted " + (slot.IsDev ? "DEV" : "Main") + " update needs recovery. Choose Check again on that channel.");
    }

    internal static void RequireActive(string gameRoot, ReleaseChannel release)
    {
        var slot = ModuleSlot.For(release);
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        CheckJournal(modules, slot);
        string selected = SafeFiles.Under(modules, slot.Folder);
        string other = SafeFiles.Under(modules, slot.Other.Folder);
        if (IsParked(selected) || !File.Exists(SafeFiles.Under(selected, Descriptor))
            || File.Exists(SafeFiles.Under(other, Descriptor)))
            throw new IOException("The selected Warlords module is not active on its own. Choose Check again.");
        ValidateDescriptor(selected, release);
    }

    // Called only after checking the complete signed payload, under the same
    // exclusive lock as update, verification and launch. Never expose an old
    // descriptor merely because local metadata identifies it as managed.
    private static void ActivateVerified(string gameRoot, ReleaseChannel release, CancellationToken token)
    {
        var slot = ModuleSlot.For(release);
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        string target = SafeFiles.Under(modules, slot.Folder);
        string other = SafeFiles.Under(modules, slot.Other.Folder);
        string otherActive = SafeFiles.Under(other, Descriptor);
        bool parked = IsParked(target);
        bool hideOther = File.Exists(otherActive);
        if (hideOther || parked) CheckJournal(modules, slot.Other);
        token.ThrowIfCancellationRequested();
        GameService.EnsureClosed();
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        if (!hideOther && !parked) { RequireActive(gameRoot, release); return; }
        if (!MatchesInstalledBuild(gameRoot, release))
            throw new IOException("The selected installation changed. Choose Check again.");
        string selected = InstalledDescriptor(target);
        var manifest = release.Files.Single(f => DeltaNames.Equals(f.Path, Descriptor));
        if (manifest.Size > 2 * 1024 * 1024 || !DeltaNames.Equals(DeltaDigest(selected, token), manifest.Sha256))
            throw new InvalidDataException("The selected module descriptor changed. Verify the selected channel.");
        string selectedIdentity = AdditionIdentity(selected, false);
        string otherParked = SafeFiles.Under(other, ModuleSlot.Parked);
        string? oldId = null, oldHash = null;
        if (hideOther)
        {
            if (IsParked(other) || ManagedBuild(other, slot.Other) == null)
                throw new IOException("The other module is not managed by this launcher. It was left untouched.");
            ValidateExistingTarget(other, slot.Other);
            oldId = AdditionIdentity(otherActive, false);
            oldHash = DeltaDigest(otherActive, token);
            GameService.EnsureClosed();
            MoveAddition(otherActive, otherParked, oldId, oldHash, token);
        }
        bool exposed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            GameService.EnsureClosed();
            CatalogTrust.Require(release, gameRoot);
            ValidateRelease(release);
            if (parked)
            {
                MoveAddition(selected, SafeFiles.Under(target, Descriptor), selectedIdentity, manifest.Sha256, token);
                exposed = true;
            }
            RequireActive(gameRoot, release);
        }
        catch
        {
            if (exposed)
                MoveAddition(SafeFiles.Under(target, Descriptor), selected, selectedIdentity, manifest.Sha256);
            if (oldId != null && !File.Exists(SafeFiles.Under(target, Descriptor)))
                MoveAddition(otherParked, otherActive, oldId, oldHash);
            throw;
        }
    }

    internal static bool IsLegacyDev(string gameRoot)
    {
        try
        {
            string main = SafeFiles.Under(SafeFiles.Modules(gameRoot), ModuleSlot.Main.Folder);
            return Directory.Exists(main) && ManagedBuild(main, ModuleSlot.Dev) != null
                && SafeFiles.ReadXml(InstalledDescriptor(main)).Root?.Element("Id")?.Attribute("value")?.Value == Profile.ModuleId;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or JsonFormatException or System.Xml.XmlException) { return false; }
    }

    public async Task<bool> MigrateLegacyDevAsync(string gameRoot, ChannelSource source, CancellationToken token) =>
        await MoveLegacyDevAsync(gameRoot, source, null, token).ConfigureAwait(false) != null;

    // Called only after explicit confirmation. This keeps every file, including
    // unverified data, outside discovery. No metadata is trusted for cleanup.
    internal async Task<string> PreserveLegacyDevAsync(string gameRoot, ChannelSource source,
        LegacyDevRecoveryException inspected, CancellationToken token) =>
        await MoveLegacyDevAsync(gameRoot, source, inspected ?? throw new ArgumentNullException(nameof(inspected)), token)
            .ConfigureAwait(false) ?? throw new IOException("The previous DEV folder changed. Choose Check again.");

    // One atomic same-volume rename. The signed update/verify must still
    // succeed before the migrated installation is playable.
    private static async Task<string?> MoveLegacyDevAsync(string gameRoot, ChannelSource source,
        LegacyDevRecoveryException? inspected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CatalogTrust.RequireInstall(source);
        ValidateRelease(source.Release);
        if (!ModuleSlot.For(source.Release).IsDev || source.Location != DevAccess.Catalog)
            throw new InvalidDataException("A signed DEV release is required to separate a legacy DEV installation.");
        using var exclusive = AcquireLock(gameRoot);
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        CheckJournal(modules, ModuleSlot.Dev);
        CheckJournal(modules, ModuleSlot.Main);
        if (!IsLegacyDev(gameRoot)) return null;
        GameService.EnsureClosed();
        string existing = SafeFiles.Under(modules, ModuleSlot.Main.Folder);
        string separate = SafeFiles.Under(modules, ModuleSlot.Dev.Folder);
        if (Directory.Exists(separate) || File.Exists(separate))
            throw new IOException("Both Warlords folders already exist. Nothing was merged or overwritten. Keep both copies and resolve the old DEV installation first.");
        string identity = AdditionIdentity(existing, true);
        ValidateExistingTarget(existing, ModuleSlot.Dev);
        var state = ManagedBuild(existing, ModuleSlot.Dev) ?? throw new IOException("The previous DEV installation changed.");
        string path = InstalledDescriptor(existing);
        string inventory = SafeFiles.Under(existing, InventoryName);
        string? InventoryProof()
        {
            SafeFiles.NoLinks(inventory);
            if (Directory.Exists(inventory)) throw new IOException("A folder occupies the DEV inventory path. Keep it intact and contact support.");
            if (!File.Exists(inventory)) return null;
            // An oversized record cannot prove ownership. Identify it only for
            // an explicit preservation move without reading its contents.
            return new FileInfo(inventory).Length > MaximumInventory
                ? "oversize-" + AdditionIdentity(inventory, false) : DeltaDigest(inventory, token);
        }
        var original = new LegacyDevRecoveryException.Observation(existing, identity, state, path,
            DeltaDigest(path, token), InventoryProof());
        if (inspected != null && (inspected.Original != original || !ReferenceEquals(inspected.SignedSource, source)))
            throw new IOException("The previous DEV folder or selected update changed. Choose Check again.");
        string? expected = original.InventoryHash;
        Dictionary<string, ReleaseFile>? files;
        try { files = RemovalFiles(gameRoot, existing, state, source.Release, (ReadStamp() ?? "").Split('\n')); }
        catch (InvalidDataException) { files = null; }
        if (files != null)
        {
            var descriptor = files[Descriptor];
            if (descriptor.Size > 2 * 1024 * 1024 ||
                !await SafeFiles.MatchesAsync(path, descriptor.Size, descriptor.Sha256, token).ConfigureAwait(false))
                files = null;
        }
        token.ThrowIfCancellationRequested();
        GameService.EnsureClosed();
        CatalogTrust.RequireInstall(source);
        ValidateRelease(source.Release);
        if (files == null && inspected == null) throw new LegacyDevRecoveryException(original, source);
        if (files != null && inspected != null)
            throw new IOException("The old DEV file list is available again. Choose Check again to migrate normally.");

        string destination = separate;
        if (inspected != null)
        {
            destination = SafeFiles.Under(RecoveryFolder(modules, true, ModuleSlot.Dev),
                "LegacyDEV-" + Guid.NewGuid().ToString("N"));
        }
        else if (expected == null)
        {
            // A pending directory move handle conflicts with adding a child on
            // Windows. Pin the original parent without delete sharing, publish
            // the missing inventory without replacement, then check the same
            // folder ID again on the handle used for the actual move.
            using var guard = OpenAddition(existing, true, false, publishChild: true);
            if (AdditionIdentity(guard, true) != identity || ManagedBuild(existing, ModuleSlot.Dev) != state
                || InstalledDescriptor(existing) != path || DeltaDigest(path, token) != original.MarkerHash
                || InventoryProof() != null)
                throw new IOException("The previous DEV folder changed. Nothing was moved.");
            expected = WriteMigratingInventory(modules, inventory, state, files!, token);
        }
        using var handle = OpenAddition(existing, true, true);
        CheckJournal(modules, ModuleSlot.Main);
        CheckJournal(modules, ModuleSlot.Dev);
        if (Directory.Exists(separate) || File.Exists(separate))
            throw new IOException("The WarlordsDev destination is now occupied. Keep both copies intact.");
        if (AdditionIdentity(handle, true) != identity || InventoryProof() != expected || ManagedBuild(existing, ModuleSlot.Dev) != state
            || InstalledDescriptor(existing) != path || DeltaDigest(path, token) != original.MarkerHash)
            throw new IOException("The previous DEV records changed. Nothing was moved.");
        GameService.EnsureClosed();
        CatalogTrust.RequireInstall(source);
        ValidateRelease(source.Release);
        token.ThrowIfCancellationRequested();
        RenameAddition(handle, destination);
        return destination;
    }
}
