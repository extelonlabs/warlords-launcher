using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Warlords.Launcher;

// An install can be committed before a separate channel switch completes.
// Callers must not retry the installation or report that the update rolled back.
internal sealed class ActivationPendingException : IOException
{
    internal ActivationPendingException(ReleaseChannel release, Exception reason)
        : base($"{(ModuleSlot.For(release).IsDev ? "Warlords DEV" : "Warlords")} {release.Version} was installed, but activation could not finish. " +
            "Close Bannerlord and apps using the module folders, then choose Check again. " + reason.Message, reason) { }
}

public sealed partial class InstallService
{
    private const long MaximumPackage = 16L * 1024 * 1024 * 1024;
    private const long MaximumRelease = 100L * 1024 * 1024 * 1024;
    private const int MaximumOptions = 4 * 1024 * 1024;
    private const int MaximumInventory = 32 * 1024 * 1024;
    private const int MaximumFiles = 50000;
    private const int MaximumArchives = 256;
    // Reserve a visible part of the bar for the independent on-disk hash pass.
    private const double StageReady = 0.75;
    private const double HashesReady = 0.97;
    private const string StateName = ".warlords-launcher-state.json";
    private const string OwnerName = ".warlords-stage-owner.json";
    private const string OptionsPath = "ModuleData/wl_client_options.json";
    private const string StampVersion = "2";
    private static readonly Regex Hash = new(@"^[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Commit = new(@"^[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ModuleVersion = new(@"^[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly string[] RequiredFiles =
    [
        "SubModule.xml",
        "bin/Win64_Shipping_Client/MBWarlords.LastConcord.dll",
        "bin/Win64_Shipping_Client/MBWarlords.LastConcord.View.dll",
        "bin/Win64_Shipping_Client/MBWarlords.LastConcord.GauntletUI.dll",
        "bin/Win64_Shipping_Client/StrategusBattleBridge.GauntletUI.dll"
    ];

    public static void ValidateRelease(ReleaseChannel release)
    {
        if (release is null) throw new ArgumentNullException(nameof(release));
        if (release.SchemaVersion is not (1 or 2) || release.Branch is not (Profile.Branch or Profile.PreviousBranch or DevAccess.Branch) || release.SourceRepository != Profile.Repository)
            throw new InvalidDataException("This update is not for your version of the game. Check for a newer launcher.");
        if (!ReleaseChannel.ValidArmory(release.RequiredArmoryVersion))
            throw new InvalidDataException("The update must specify an exact Armory version. Check again later.");
        if (release.SourceCommit is null || !Commit.IsMatch(release.SourceCommit) || release.Version is null || !ModuleVersion.IsMatch(release.Version)
            || string.IsNullOrWhiteSpace(release.BuildId) || release.BuildId.Length > 200 || release.BuildId.Any(char.IsControl))
            throw new InvalidDataException("The update information is damaged. Try again later.");
        if (release.CreatedUtc == default || release.CreatedUtc > DateTimeOffset.UtcNow.AddMinutes(10)
            || (release.ExpiresUtc is { } expiry && (expiry <= DateTimeOffset.UtcNow || expiry <= release.CreatedUtc)))
            throw new InvalidDataException("This update has expired. Try again later.");
        bool incremental = release.SchemaVersion == 2;
        if (incremental)
        {
            if (release.Archives is not { Count: > 0 and <= MaximumArchives }
                || release.Package != "" || release.PackageSize != 0 || release.PackageSha256 != "")
                throw new InvalidDataException("The incremental archive list is invalid.");
            HashSet<string> addresses = new(StringComparer.Ordinal);
            long archiveBytes = 0;
            foreach (ReleaseArchive archive in release.Archives)
            {
                ValidateArchive(archive, onlineOnly: true);
                archiveBytes += archive.PackageSize;
                if (!addresses.Add(archive.Package) || archiveBytes > MaximumRelease)
                    throw new InvalidDataException("The incremental archive list exceeds its bounds or repeats an archive.");
            }
        }
        else
        {
            if (release.Archives is not { Count: 0 }) throw new InvalidDataException("The package has unexpected archive metadata.");
            ValidateArchive(new(release.Package, release.PackageSize, release.PackageSha256), onlineOnly: false);
        }
        if (release.Files is not { Count: > 0 and <= MaximumFiles })
            throw new InvalidDataException("The update information is incomplete. Try again later.");
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        HashSet<int> referencedArchives = [];
        long total = 0;
        foreach (ReleaseFile? file in release.Files)
        {
            if (file is null || file.Path is null || file.Sha256 is null || !Hash.IsMatch(file.Sha256) || file.Size < 0 || file.Size > MaximumPackage)
                throw new InvalidDataException("The package inventory contains invalid file metadata.");
            string path = SafeFiles.Relative(file.Path);
            string first = path.Split('/')[0];
            if (!paths.Add(path) || first.Equals(StateName, StringComparison.OrdinalIgnoreCase) || first.Equals(OwnerName, StringComparison.OrdinalIgnoreCase)
                || first.Equals(InventoryName, StringComparison.OrdinalIgnoreCase) || first.Equals(ModuleSlot.Parked, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The package inventory contains duplicate or reserved files.");
            if (path.Equals(OptionsPath, StringComparison.OrdinalIgnoreCase) && file.Size > MaximumOptions)
                throw new InvalidDataException("The options file exceeds the supported size.");
            int archive = file.Archive ?? -1;
            if (incremental)
            {
                if (archive < 0 || archive >= release.Archives.Count)
                    throw new InvalidDataException("A package file does not have an approved archive.");
                referencedArchives.Add(archive);
            }
            else if (file.Archive is not null)
                throw new InvalidDataException("The package inventory has unexpected archive references.");
            total = checked(total + file.Size);
            if (total > MaximumRelease) throw new InvalidDataException("The package expands beyond the supported size.");
        }
        foreach (string path in paths)
        {
            string[] segments = path.Split('/');
            for (int index = 1; index < segments.Length; index++)
                if (paths.Contains(string.Join("/", segments.Take(index))))
                    throw new InvalidDataException("The package treats a file as a folder.");
        }
        if (RequiredFiles.Any(path => !paths.Contains(path) || release.Files.Single(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Size == 0))
            throw new InvalidDataException("The package is missing the module descriptor or a required client assembly.");
        if (incremental && referencedArchives.Count != release.Archives.Count)
            throw new InvalidDataException("The incremental archive list contains an unreferenced archive.");
    }

    private static void ValidateArchive(ReleaseArchive archive, bool onlineOnly)
    {
        if (archive is null || archive.PackageSize <= 0 || archive.PackageSize > MaximumPackage
            || archive.PackageSha256 is null || !Hash.IsMatch(archive.PackageSha256) || string.IsNullOrWhiteSpace(archive.Package))
            throw new InvalidDataException("The package size, address or SHA-256 is invalid.");
        if (Uri.TryCreate(archive.Package, UriKind.Absolute, out Uri? address))
        {
            NetworkPolicy.Require(address);
            if (address.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(address.UserInfo)
                || (onlineOnly && !string.IsNullOrEmpty(address.Fragment)))
                throw new InvalidDataException("Remote packages must use HTTPS without embedded credentials.");
        }
        else
        {
            if (onlineOnly) throw new InvalidDataException("Incremental archives require absolute HTTPS addresses.");
            SafeFiles.Relative(archive.Package);
            if (archive.Package.Contains('/')) throw new InvalidDataException("A local package must be beside its channel file.");
        }
    }

    public static IDisposable AcquireLock(string gameRoot)
    {
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        string lockPath = Path.Combine(modules, ".StratLords.warlords-update.lock");
        SafeFiles.NoLinks(lockPath);
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new IOException("Another Warlords launcher is updating or starting this installation. Close it and try again.", error); }
    }

    /// <summary>Finishes cleaning up after a killed update. Returns false when there was nothing to do.</summary>
    public static bool Recover(string gameRoot, bool dev = false)
    {
        var lane = ModuleSlot.FromDev(dev);
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        // Checked first, so a running game is no reason to stop when nothing needs recovery.
        if (!File.Exists(Path.Combine(modules, lane.JournalName))) return false;
        using IDisposable exclusive = AcquireLock(gameRoot);
        GameService.EnsureClosed();
        RecoverCore(modules, lane);
        return true;
    }

    // Repair and incremental update both require verified content before reuse.
    public async Task<InstallResult> InstallAsync(string gameRoot, ChannelSource source, IProgress<OperationProgress> progress,
        CancellationToken cancellationToken, bool repair = false, Action? recheckSetup = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CatalogTrust.RequireInstall(source);
        ValidateRelease(source.Release);
        var lane = ModuleSlot.For(source.Release);
        using IDisposable exclusive = AcquireLock(gameRoot);
        progress.Report(new("Making sure Bannerlord is closed", Step: "closed"));
        GameService.EnsureClosed();
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        RecoverCore(modules, lane);
        if (IsLegacyDev(gameRoot))
            throw new IOException("Switch to DEV and choose Check again to move your existing DEV copy before installing either channel.");
        string target = Path.Combine(modules, lane.Folder);
        ValidateExistingTarget(target, lane);
        // An interrupted update may temporarily have hidden the other descriptor.
        // Never publish a new one which would conflict when that journal rolls back.
        if (!File.Exists(SafeFiles.Under(target, Descriptor)) || File.Exists(SafeFiles.Under(modules, lane.Other.Folder + "/" + Descriptor)))
            CheckJournal(modules, lane.Other);
        // A missing or inactive slot stays out of discovery until its signed install commits.
        bool installParked = IsParked(target) || File.Exists(SafeFiles.Under(modules, lane.Other.Folder + "/" + Descriptor));
        string recovery = RecoveryFolder(modules, true, lane);
        string stage = Path.Combine(recovery, lane.StageName);
        SafeFiles.NoLinks(stage);
        if (Directory.Exists(stage) || File.Exists(stage)) throw new IOException("An unrecognized staging folder remains. Keep it intact and contact the owner.");
        var layout = new LayoutChanges();
        var prior = Interlocked.Exchange(ref _verifiedAssets[lane.Index], null);
        if (!repair && Directory.Exists(target) && ManagedBuild(target, lane) is { } previous && previous.BuildId != source.Release.BuildId)
        {
            using var assets = new AssetPass(gameRoot, source.Release.Branch, prior);
            var delta = await TryDeltaAsync(gameRoot, modules, target, recovery, stage, previous, source,
                progress, cancellationToken, recheckSetup, assets, layout).ConfigureAwait(false);
            if (delta != null)
            {
                FinishCommittedInstall(gameRoot, source.Release, progress, assets.Result);
                return delta;
            }
            cancellationToken.ThrowIfCancellationRequested();
            CatalogTrust.RequireInstall(source);
            ValidateRelease(source.Release);
            GameService.EnsureClosed();
            ValidateExistingTarget(target, lane);
        }
        string transaction = Guid.NewGuid().ToString("N");
        Journal journal = new(1, transaction, lane.BackupPrefix + transaction, "staging", Directory.Exists(target));
        WriteJournal(modules, lane, journal);
        try
        {
            Directory.CreateDirectory(stage);
            WriteNewText(SafeFiles.Under(stage, OwnerName), transaction, 100);
            if (source.Release.SchemaVersion == 2)
                await StageIncrementalAsync(target, stage, source, progress, cancellationToken, repair).ConfigureAwait(false);
            else if (repair || !await TryPatchAsync(target, stage, source, progress, cancellationToken).ConfigureAwait(false))
            {
                var archive = new ReleaseArchive(source.Release.Package, source.Release.PackageSize, source.Release.PackageSha256);
                await StageWholeArchiveAsync(stage, source.Location, archive, source.Release.Files, allowOtherMembers: false,
                    progress, cancellationToken).ConfigureAwait(false);
            }
            ValidateDescriptor(stage, source.Release);
            string oldOptions = SafeFiles.Under(target, OptionsPath);
            bool keepOptions = File.Exists(oldOptions);
            if (keepOptions)
            {
                progress.Report(new("Keeping your settings", StageReady, Step: "settings"));
                if (new FileInfo(oldOptions).Length > MaximumOptions) throw new IOException("Player options are unexpectedly large; keep the current installation and contact the owner.");
                string options = SafeFiles.Under(stage, OptionsPath);
                Directory.CreateDirectory(Path.GetDirectoryName(options)!);
                if (File.Exists(options)) File.Delete(options);
                // Copy only the bounded settings payload into a newly created file.
                using var input = File.OpenRead(oldOptions);
                if (input.Length > MaximumOptions) throw new IOException("The settings file exceeds its size limit.");
                using var output = new FileStream(options, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
            var installed = new InstalledState(1, source.Release.Version, source.Release.SourceCommit, source.Release.BuildId, transaction);
            string inventoryText = LauncherJson.SerializeInstallInventory(new InstallInventory(installed, source.Release.Files));
            WriteNewText(SafeFiles.Under(stage, InventoryName), inventoryText, MaximumInventory);
            WriteNewText(SafeFiles.Under(stage, StateName), LauncherJson.SerializeInstalledState(installed), 8192);
            File.Delete(SafeFiles.Under(stage, OwnerName));
            WriteJournal(modules, lane, journal with { Phase = "prepared" });
            cancellationToken.ThrowIfCancellationRequested();
            GameService.EnsureClosed();
            ValidateRelease(source.Release);
            // Steam may have changed either dependency while the package downloaded.
            recheckSetup?.Invoke();
            ValidateExistingTarget(target, lane);
            if (journal.TargetWasPresent != Directory.Exists(target))
                throw new IOException("The previous installation changed during download. Check again.");
            CatalogTrust.RequireInstall(source);
            // Keep the verified bytes read-locked through the previous folder's
            // move, including any sharing retries and layout checks. Windows
            // requires the handles closed for the stage directory rename itself.
            if (installParked) File.Move(SafeFiles.Under(stage, Descriptor), SafeFiles.Under(stage, ModuleSlot.Parked));
            string backup = Path.Combine(recovery, journal.BackupName);
            using var held = new StageGuards();
            async Task<AssetSnapshot> CheckStageAsync(string previous, IProgress<OperationProgress> report)
            {
                held.Files.Add(File.OpenRead(SafeFiles.Under(stage, StateName)));
                held.Files.Add(File.OpenRead(SafeFiles.Under(stage, InventoryName)));
                if (keepOptions) held.Files.Add(File.OpenRead(SafeFiles.Under(stage, OptionsPath)));
                using var assets = new AssetPass(gameRoot, source.Release.Branch, null);
                await VerifyStageAsync(stage, source.Release, installed, inventoryText,
                    keepOptions ? SafeFiles.Under(previous, OptionsPath) : null, report, cancellationToken,
                    assets, guards: held.Files, parked: installParked).ConfigureAwait(false);
                return assets.Result;
            }
            var verified = await CheckStageAsync(target, progress).ConfigureAwait(false);
            GameService.EnsureClosed();
            cancellationToken.ThrowIfCancellationRequested();
            CatalogTrust.RequireInstall(source);
            ValidateRelease(source.Release);
            SafeFiles.NoLinks(backup);
            if (File.Exists(backup) || Directory.Exists(backup)) throw new IOException("The backup destination already exists. Nothing was replaced.");
            if (journal.TargetWasPresent)
            {
                progress.Report(new("Preparing to replace the old version", 0.98, Step: "backup"));
                await MoveWhenFreeAsync(target, backup, progress, "backup", cancellationToken).ConfigureAwait(false);
            }
            WriteJournal(modules, lane, journal with { Phase = "backedUp" });
            // Validate the exact previous files again after obtaining the move.
            // On failure RecoverCore restores the whole former tree unchanged.
            if (layout.Any) await layout.VerifyAsync(backup, lane, false, cancellationToken).ConfigureAwait(false);
            progress.Report(new("Installing Warlords", 0.99, Step: "swap"));
            await MoveWhenFreeAsync(stage, target, progress, "swap", cancellationToken, async () =>
            {
                // A failed rename released the guards. Always hash again after
                // waiting, even on filesystems where change tracking is absent.
                if (held.Files.Count == 0)
                    verified = await CheckStageAsync(backup, new RetryProgress(progress)).ConfigureAwait(false);
                if (InstalledBuild(stage) != installed || IsParked(stage) != installParked)
                    throw new InvalidDataException("The installation records changed before activation.");
                // Read locks protect existing files, not the set of directory entries.
                if (journal.TargetWasPresent && File.Exists(SafeFiles.Under(backup, OptionsPath)) != keepOptions)
                    throw new InvalidDataException("Your options changed during the update. Try again.");
                CheckStageContents(stage, source.Release, keepOptions ? SafeFiles.Under(backup, OptionsPath) : null,
                    cancellationToken, separateDescriptor: false, parked: installParked);
                GameService.EnsureClosed();
                CatalogTrust.RequireInstall(source);
                ValidateRelease(source.Release);
                held.Release();
            }).ConfigureAwait(false);
            WriteJournal(modules, lane, journal with { Phase = "committed" });
            // The prior module can contain user edits or other files. Keep that exact
            // directory outside module discovery, even after a successful swap.
            File.Delete(Path.Combine(modules, lane.JournalName));
            FinishCommittedInstall(gameRoot, source.Release, progress, verified);
            return new InstallResult(SafeFiles.Long(target), Directory.Exists(backup) ? SafeFiles.Long(backup) : null);
        }
        catch
        {
            // Recovery either restores the previous directory or recognizes the completed
            // verified swap. It never guesses about an unrelated or unowned folder.
            RecoverCore(modules, lane);
            throw;
        }
    }

    // The last cancellable operation is the publication of the staged directory
    // or delta descriptor. The old transaction is already closed at this point.
    // Finish the short activation under the same lock, still checking game state,
    // catalog trust, source identity and descriptor hashes. Never launch here.
    private void FinishCommittedInstall(string gameRoot, ReleaseChannel release,
        IProgress<OperationProgress> progress, AssetSnapshot verified)
    {
        progress.Report(new("Finishing activation", 0.99, Step: "activate"));
        try
        {
            ActivateVerified(gameRoot, release, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or CryptographicException or System.Xml.XmlException
            or System.Security.SecurityException or JsonFormatException or ArgumentException or NotSupportedException)
        {
            throw new ActivationPendingException(release, ex);
        }
        _verifiedAssets[ModuleSlot.For(release).Index] = verified;
        progress.Report(new("Installed", 1));
    }

    private static void WriteNewText(string path, string text, int limit)
    {
        SafeFiles.NoLinks(path);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > limit) throw new InvalidDataException("Launcher metadata exceeds its size limit.");
        using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes, 0, bytes.Length);
        output.Flush(true);
    }

    // Account for every signed file. Only user-owned settings are checked separately.
    // Drain all readers before recovery, activation, launch or release of the installer lock.
    private static async Task<ReleaseFile?> VerifyPayloadAsync(string root, ReleaseChannel release, bool preserveOptions,
        bool staged, IProgress<OperationProgress> progress, CancellationToken token, AssetPass assets, string? descriptorRoot = null,
        List<FileStream>? guards = null, bool parked = false)
    {
        var files = release.Files.Where(f => !preserveOptions ||
            !f.Path.Equals(OptionsPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        long total = files.Sum(f => f.Size), bytes = 0, reusedBytes = 0;
        int next = 0, completed = 0, reused = 0;
        ReleaseFile? failed = null;
        object gate = new();
        var clock = Stopwatch.StartNew();
        bool firstPartial = true;
        void Report()
        {
            double ratio = completed == files.Length ? 1 : Math.Min(0.99, (double)(bytes + reusedBytes) / Math.Max(1, total));
            string label = staged ? "Verifying staged files" : "Checking your files";
            string detail = reused == 0 ? "" : $" · {reused} verified assets reused";
            progress.Report(new($"{label} ({completed} / {files.Length}){detail}",
                staged ? StageReady + (HashesReady - StageReady) * ratio : ratio, bytes, total - reusedBytes, "verify")
                { ReusedBytes = reusedBytes });
            clock.Restart();
        }

        token.ThrowIfCancellationRequested();
        Report();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Worker()
        {
            byte[] buffer = new byte[131072];
            byte[] evidence = new byte[1024];
            try
            {
                while (true)
                {
                    ReleaseFile file;
                    lock (gate)
                    {
                        if (stop.IsCancellationRequested || failed != null || next == files.Length) return;
                        file = files[next++];
                    }
                    long previous = 0;
                    void OnRead(long position)
                    {
                        lock (gate)
                        {
                            if (stop.IsCancellationRequested || failed != null) return;
                            bytes += position - previous;
                            previous = position;
                            if (position < file.Size && (firstPartial || clock.ElapsedMilliseconds >= 120))
                            {
                                firstPartial = false;
                                Report();
                            }
                        }
                    }
                    bool descriptor = descriptorRoot != null && DeltaNames.Equals(file.Path, Descriptor);
                    string relative = parked && DeltaNames.Equals(file.Path, Descriptor) ? ModuleSlot.Parked : file.Path;
                    string path = SafeFiles.Under(descriptor ? descriptorRoot! : root, relative);
                    bool eligible = assets.Eligible(file);
                    FileStream? guard = null;
                    // Keep signed client binaries read-locked from hashing through
                    // the visibility switch and the checked launch callback.
                    bool clientBinary = !staged && file.Path.StartsWith("bin/", StringComparison.OrdinalIgnoreCase);
                    if (!descriptor && (guards != null || eligible || clientBinary))
                    {
                        // Never fall through to a temporary stream if a required
                        // guard could not be obtained. The file may reappear later.
                        // Only the NTFS observations use synchronous handles.
                        // Other reads can yield while retaining the same guard.
                        var options = eligible ? FileOptions.None : FileOptions.Asynchronous | FileOptions.SequentialScan;
                        try { guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, options); }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            lock (gate) failed ??= file;
                            stop.Cancel();
                            return;
                        }
                        if (guards != null) { lock (guards) guards.Add(guard); }
                        else assets.Hold(guard);
                    }
                    var before = eligible && guard != null ? AssetPass.Observe(guard, file.Size, evidence) : null;
                    bool hit = assets.Reuse(file, before);
                    // MatchesAsync repeats the link check after open. Do the same
                    // for a reused handle, whose target alone cannot prove the path.
                    if (hit) SafeFiles.NoLinks(path);
                    bool valid = hit || await SafeFiles.MatchesAsync(path, file.Size,
                        file.Sha256, stop.Token, buffer, OnRead, guard).ConfigureAwait(false);
                    if (!hit && valid && before != null) assets.Learn(file, guard!, before, evidence);
                    lock (gate)
                    {
                        if (stop.IsCancellationRequested || failed != null) return;
                        if (hit) { reused++; reusedBytes += file.Size; }
                        if (!valid) failed = file;
                        else if (++completed == files.Length || clock.ElapsedMilliseconds >= 120) Report();
                    }
                    if (!valid) { stop.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch { stop.Cancel(); throw; }
        }

        int concurrency = Math.Min(files.Length, Math.Min(Environment.ProcessorCount, assets.WorkerLimit(descriptorRoot != null)));
        var workers = new Task[concurrency];
        for (int n = 0; n < workers.Length; n++) workers[n] = Task.Run(Worker);
        await Task.WhenAll(workers).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (failed == null && (completed != files.Length || bytes + reusedBytes != total))
            throw new InvalidDataException("File verification did not finish.");
        return failed;
    }

    private static async Task VerifyStageAsync(string stage, ReleaseChannel release, InstalledState expectedState,
        string inventory, string? previousOptions, IProgress<OperationProgress> progress, CancellationToken token,
        AssetPass assets, string? descriptorRoot = null, List<FileStream>? guards = null, bool parked = false)
    {
        ValidateDescriptor(descriptorRoot ?? stage, release);
        string inventoryPath = SafeFiles.Under(stage, InventoryName);
        if (InstalledBuild(stage) != expectedState || new FileInfo(inventoryPath).Length > MaximumInventory
            || File.ReadAllText(inventoryPath) != inventory)
            throw new InvalidDataException("The staged installation records have changed.");
        var failed = await VerifyPayloadAsync(stage, release, previousOptions != null, true, progress, token, assets, descriptorRoot, guards, parked).ConfigureAwait(false);
        if (failed != null) throw new InvalidDataException("The staged file failed verification: " + failed.Path);
        token.ThrowIfCancellationRequested();
        progress.Report(new("Checking staged folder and settings", HashesReady, Step: "inventory"));
        CheckStageContents(stage, release, previousOptions, token, descriptorRoot != null, parked);
    }

    private sealed class StageGuards : IDisposable
    {
        internal readonly List<FileStream> Files = new();
        internal void Release()
        {
            foreach (var stream in Files) stream.Dispose();
            Files.Clear();
        }
        public void Dispose() => Release();
    }

    private sealed class RetryProgress(IProgress<OperationProgress> progress) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => progress.Report(value with
        {
            Message = "After folder lock: " + value.Message, Step = "swap", Fraction = 0.99
        });
    }

    private static void CheckStageContents(string stage, ReleaseChannel release, string? previousOptions,
        CancellationToken token, bool separateDescriptor, bool parked)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StateName, InventoryName };
        foreach (var file in release.Files)
            expected.Add(parked && DeltaNames.Equals(file.Path, Descriptor) ? ModuleSlot.Parked : file.Path);
        if (separateDescriptor && !expected.Remove(Descriptor)) throw new InvalidDataException("Missing module descriptor.");
        if (previousOptions != null)
        {
            expected.Add(OptionsPath);
            string options = SafeFiles.Under(stage, OptionsPath);
            SafeFiles.NoLinks(previousOptions);
            if (new FileInfo(previousOptions).Length > MaximumOptions || new FileInfo(options).Length > MaximumOptions
                || !File.ReadAllBytes(previousOptions).SequenceEqual(File.ReadAllBytes(options)))
                throw new InvalidDataException("Your options changed during the update. Try again.");
        }
        foreach (string path in SafeFiles.TreeFiles(stage, token))
        {
            token.ThrowIfCancellationRequested();
            if (!expected.Remove(SafeFiles.RelativeTo(stage, path).Replace('\\', '/')))
                throw new InvalidDataException("The staged installation contains unexpected files.");
        }
        if (expected.Count != 0) throw new InvalidDataException("The staged installation is incomplete.");
    }

    // Retry sharing violations briefly, rechecking both paths before each attempt.
    private static async Task MoveWhenFreeAsync(string from, string to, IProgress<OperationProgress> progress, string step, CancellationToken cancellationToken, Func<Task>? beforeMove = null)
    {
        var elapsed = Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GameService.EnsureClosed();
            SafeFiles.NoLinks(from);
            SafeFiles.NoLinks(to);
            if (beforeMove != null) await beforeMove().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && Directory.Exists(from) && !Directory.Exists(to))
            {
                if (attempt >= 60 || elapsed.Elapsed >= TimeSpan.FromMinutes(1))
                    throw new IOException("Windows could not move the Warlords folder. Close apps using the mod folder, check write permissions and retry.", ex);
                if (attempt == 1)
                {
                    App.Log("Windows is still using the files, so the launcher waits and tries again: " + ex.Message);
                    progress.Report(new("Close apps using the mod folder. Windows will retry for up to a minute.", step == "download" ? StageReady : 0.99, Step: step));
                }
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> VerifyAsync(string gameRoot, ReleaseChannel release, IProgress<OperationProgress> progress, CancellationToken cancellationToken, bool fullCheck)
    {
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        using IDisposable exclusive = AcquireLock(gameRoot);
        var lane = ModuleSlot.For(release);
        if (fullCheck) _verifiedAssets[lane.Index] = null;
        using var assets = new AssetPass(gameRoot, release.Branch, fullCheck ? null : _verifiedAssets[lane.Index]);
        bool valid = await VerifyCoreAsync(gameRoot, release, progress, cancellationToken, fullCheck, assets).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        if (valid)
        {
            if (!fullCheck || MatchesInstalledBuild(gameRoot, release)) ActivateVerified(gameRoot, release, cancellationToken);
            _verifiedAssets[lane.Index] = assets.Result;
        }
        return valid;
    }

    public async Task<bool> VerifyAndRunAsync(string gameRoot, ReleaseChannel release, IProgress<OperationProgress> progress, CancellationToken cancellationToken, Action whenValid)
    {
        if (whenValid is null) throw new ArgumentNullException(nameof(whenValid));
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        using IDisposable exclusive = AcquireLock(gameRoot);
        var lane = ModuleSlot.For(release);
        using var assets = new AssetPass(gameRoot, release.Branch, _verifiedAssets[lane.Index]);
        if (!await VerifyCoreAsync(gameRoot, release, progress, cancellationToken, false, assets).ConfigureAwait(false)) return false;
        cancellationToken.ThrowIfCancellationRequested();
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        ActivateVerified(gameRoot, release, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        whenValid();
        _verifiedAssets[lane.Index] = assets.Result;
        return true;
    }

    internal static bool MatchesInstalledBuild(string gameRoot, ReleaseChannel release) =>
        MatchingBuild(gameRoot, release) != null;

    internal static string InstalledTransaction(string gameRoot, ReleaseChannel release) =>
        MatchingBuild(gameRoot, release)?.Transaction ?? throw new InvalidDataException("The installed build does not match the catalog.");

    private static InstalledState? MatchingBuild(string gameRoot, ReleaseChannel release)
    {
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        var lane = ModuleSlot.For(release);
        SafeFiles.NoLinks(Path.Combine(modules, lane.JournalName));
        if (File.Exists(Path.Combine(modules, lane.JournalName))) return null;
        var state = ManagedBuild(Path.Combine(modules, lane.Folder), lane);
        return state != null && state.Version == release.Version && state.SourceCommit == release.SourceCommit && state.BuildId == release.BuildId ? state : null;
    }

    // Manual verification ignores previous results and permits an unmanaged copy.
    private static async Task<bool> VerifyCoreAsync(string gameRoot, ReleaseChannel release, IProgress<OperationProgress> progress, CancellationToken cancellationToken, bool fullCheck, AssetPass assets)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GameService.EnsureClosed();
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        var lane = ModuleSlot.For(release);
        SafeFiles.NoLinks(Path.Combine(modules, lane.JournalName));
        if (File.Exists(Path.Combine(modules, lane.JournalName))) throw new IOException("An interrupted update needs recovery. Choose Check again.");
        string target = Path.Combine(modules, lane.Folder);
        if (!Directory.Exists(target)) return false;
        ValidateExistingTarget(target, lane);
        Dictionary<string, ReleaseFile> expected = release.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        HashSet<string> actual = new(StringComparer.OrdinalIgnoreCase);
        bool parked = IsParked(target);
        var generated = new List<string>();
        foreach (string path in SafeFiles.TreeFiles(target, cancellationToken))
        {
            string relative = SafeFiles.RelativeTo(target, path).Replace('\\', '/');
            if (parked && relative == ModuleSlot.Parked) relative = Descriptor;
            if (!actual.Add(relative)) return false;
            if (relative.Equals(StateName, StringComparison.OrdinalIgnoreCase) || relative.Equals(OptionsPath, StringComparison.OrdinalIgnoreCase)
                || relative.Equals(InventoryName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!expected.ContainsKey(relative))
            {
                if (generated.Count >= DeltaLimit || !GeneratedShaderCache(relative, expected.Keys))
                    return false;
                generated.Add(relative);
            }
        }
        // An install of another build needs the update anyway, so reading every file first only wastes time.
        InstalledState? installed = InstalledBuild(target);
        string optionsPath = SafeFiles.Under(target, OptionsPath);
        if (File.Exists(optionsPath) && new FileInfo(optionsPath).Length > MaximumOptions)
            throw new InvalidDataException("The settings file exceeds its size limit.");
        if (installed != null && (installed.SourceCommit != release.SourceCommit || installed.BuildId != release.BuildId
            || installed.Version != release.Version)) return false;
        var managed = ManagedBuild(target, lane);
        if ((!fullCheck && managed == null) || (managed != null && managed != installed)) return false;
        if (await VerifyPayloadAsync(target, release, true, false, progress, cancellationToken, assets, parked: parked).ConfigureAwait(false) != null)
            return false;
        ValidateDescriptor(target, release);
        // Manual Verify always hashes the full signed payload. It can also inspect
        // an unmanaged copy, but must never move anything out of one.
        if (ManagedBuild(target, lane) != managed || IsParked(target) != parked)
            throw new IOException("The installation changed while checking files. Choose Check again.");
        if (generated.Count > 0 && managed != null)
        {
            // Preserve only the exact generated headers recognized by the delta
            // installer. They are not signed data and must not be used for Play.
            CatalogTrust.Require(release, gameRoot);
            ValidateRelease(release);
            GameService.EnsureClosed();
            string saved = SafeFiles.Under(RecoveryFolder(modules, true, lane), "ShaderCache-" + Guid.NewGuid().ToString("N"));
            foreach (string relative in generated)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string file = SafeFiles.Under(target, relative);
                string destination = SafeFiles.Under(saved, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                MoveAddition(file, destination, AdditionIdentity(file, false), DeltaDigest(file, cancellationToken), cancellationToken);
            }
        }
        return true;
    }

    private static string StampPath => Path.Combine(App.DataDirectory, "verified-files.txt");

    // Kept only for uninstalling older installations that predate local inventories.
    private static string? ReadStamp()
    {
        try
        {
            SafeFiles.NoLinks(StampPath);
            return File.Exists(StampPath) && new FileInfo(StampPath).Length <= 32 * 1024 * 1024 ? File.ReadAllText(StampPath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void DeleteStamp()
    {
        try { SafeFiles.NoLinks(StampPath); File.Delete(StampPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log("The file check stamp could not be removed: " + ex.Message);
        }
    }

    private static void ValidateExistingTarget(string target, ModuleSlot lane, bool legacyRecovery = false)
    {
        SafeFiles.NoLinks(target);
        if (File.Exists(target)) throw new IOException($"Modules/{lane.Folder} is a file. Choose the correct game installation.");
        if (!Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any()) return;
        if (new[] { ".git", ".svn", ".hg" }.Any(name => Directory.Exists(Path.Combine(target, name)) || File.Exists(Path.Combine(target, name))))
            throw new IOException("The selected target contains source-control files. A developer checkout cannot be replaced by the launcher.");
        foreach (string path in SafeFiles.TreeFiles(target))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || SafeFiles.RelativeTo(target, path).Split(Path.DirectorySeparatorChar).Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The selected target contains source files. A developer checkout cannot be replaced by the launcher.");
        }
        string descriptor = InstalledDescriptor(target);
        if (!File.Exists(descriptor) || !lane.Accepts(SafeFiles.ReadXml(descriptor).Root, legacyRecovery))
            throw new IOException($"Modules/{lane.Folder} does not belong to this channel. Keep it intact and check the selected installation.");
    }

    private static void ValidateDescriptor(string root, ReleaseChannel release)
    {
        XElement? module = SafeFiles.ReadXml(InstalledDescriptor(root)).Root;
        if (module == null || !ModuleSlot.For(release).Accepts(module)
            || module.Elements("Version").Count() != 1 || module.Element("Version")?.Attribute("value")?.Value.TrimStart('v') != release.Version
            || (module.Element("ModuleCategory")?.Attribute("value")?.Value != "Multiplayer"
                && !string.Equals(module.Element("MultiplayerModule")?.Attribute("value")?.Value, "true", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The packaged module descriptor does not match this multiplayer build.");
        if (module.Elements("DependedModules").Count() != 1)
            throw new InvalidDataException("The packaged module must have one dependency list.");
        List<XElement> dependencies = module.Element("DependedModules")!.Elements("DependedModule").ToList();
        if (dependencies.Select(element => element.Attribute("Id")?.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count() != dependencies.Count)
            throw new InvalidDataException("The module descriptor has duplicate dependencies.");
        foreach (string id in Profile.Modules.Take(3))
        {
            XElement? dependency = dependencies.SingleOrDefault(element => element.Attribute("Id")?.Value == id);
            if (dependency is null || (id == "MBWarlords.Armory" && dependency.Attribute("DependentVersion")?.Value != release.RequiredArmoryVersion) || !string.Equals(dependency.Attribute("Optional")?.Value, "false", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The packaged module has an incompatible dependency: " + id);
        }
    }

    private static Uri? RemoteAddress(string location, string package)
    {
        if (Uri.TryCreate(package, UriKind.Absolute, out Uri? absolute)) return absolute;
        if (Uri.TryCreate(location, UriKind.Absolute, out Uri? channelUri) && channelUri.Scheme == Uri.UriSchemeHttps)
            return new Uri(channelUri, package);
        return null;
    }

    // The local inventory is a transfer hint, never evidence that a byte is valid.
    // Only the signed target and VerifyStageAsync authorize the assembled module.
    private const string Descriptor = "SubModule.xml";
    private const int DeltaLimit = 128;
    private const long DeltaBackupLimit = 128L * 1024 * 1024;
    private const int PlanLimit = 1024 * 1024;
    private static readonly StringComparer DeltaNames = StringComparer.OrdinalIgnoreCase;

    // Bannerlord writes this cache during play. Back it up like a removed file,
    // never carry unsigned cache bytes into the verified new installation.
    private static bool GeneratedShaderCache(string name, IEnumerable<string> managed)
    {
        var parts = name.Split('/');
        if (parts.Length != 5 || !DeltaNames.Equals(parts[0], "SceneObj")
            || !DeltaNames.Equals(parts[2], "ShaderCache") || !DeltaNames.Equals(parts[3], "D3D11")
            || !DeltaNames.Equals(parts[4], "terrain_shaders_header_data.bin")) return false;
        string scene = "SceneObj/" + parts[1] + "/";
        return managed.Any(path => path.StartsWith(scene, StringComparison.OrdinalIgnoreCase));
    }

    // An installed file can become a directory or a whole directory can become
    // one signed file. Such changes always use full staging and an intact backup.
    // The local inventory can never authorize deleting a collision or skipping
    // verification of the incoming package.
    private sealed class LayoutChanges
    {
        internal readonly HashSet<string> Files = new(DeltaNames);
        internal readonly HashSet<string> Folders = new(DeltaNames);
        private readonly Dictionary<string, ReleaseFile> _expected = new(DeltaNames);
        private readonly Dictionary<string, string> _identities = new(DeltaNames);
        private string? _inventoryDigest;
        private InstalledState? _previous;
        internal bool Any => Files.Count != 0 || Folders.Count != 0;

        internal void Bind(Dictionary<string, ReleaseFile> prior, InstalledState previous, string digest)
        {
            _previous = previous;
            _inventoryDigest = digest;
            foreach (string name in Files)
            {
                if (!prior.TryGetValue(name, out var file)) throw Conflict(name);
                _expected.Add(name, file);
            }
            if (Folders.Count == 0) return;
            foreach (var file in prior.Values)
            {
                string name = file.Path;
                for (int i = name.IndexOf('/'); i >= 0; i = name.IndexOf('/', i + 1))
                {
                    if (!Folders.Contains(name.Substring(0, i))) continue;
                    _expected.Add(name, file);
                    break;
                }
            }
        }

        private static IOException Conflict(string name) =>
            new($"Cannot change the layout at {name}. A file or folder is missing, modified, or not part of the installed build. Back up your changes and check again.");

        internal async Task VerifyAsync(string root, ModuleSlot lane, bool first, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string inventory = SafeFiles.Under(root, InventoryName);
            if (_previous == null || ManagedBuild(root, lane) != _previous
                || new FileInfo(inventory).Length > MaximumInventory || DeltaDigest(inventory, token) != _inventoryDigest)
                throw Conflict(lane.Folder);

            void CheckIdentity(string name, string id)
            {
                if (first) _identities.Add(name, id);
                else if (!_identities.TryGetValue(name, out var original) || original != id) throw Conflict(name);
            }
            var found = new HashSet<string>(Files, DeltaNames);
            foreach (string name in Folders)
            {
                token.ThrowIfCancellationRequested();
                string folder = SafeFiles.Under(root, name);
                CheckIdentity(name, AdditionIdentity(folder, true));
                foreach (string path in SafeFiles.TreeFiles(folder, token, rejectEmptyFolders: true))
                {
                    string relative = SafeFiles.RelativeTo(root, path).Replace('\\', '/');
                    if (!_expected.ContainsKey(relative) || !found.Add(relative)) throw Conflict(relative);
                }
            }
            if (found.Count != _expected.Count) throw Conflict(lane.Folder);
            byte[] buffer = new byte[131072];
            foreach (var file in _expected.Values)
            {
                token.ThrowIfCancellationRequested();
                string path = SafeFiles.Under(root, file.Path);
                using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                CheckIdentity(file.Path, AdditionIdentity(held.SafeFileHandle, false));
                if (!await SafeFiles.MatchesAsync(path, file.Size, file.Sha256, token, buffer, guard: held).ConfigureAwait(false))
                    throw Conflict(file.Path);
            }
        }
    }

    private static async Task<InstallResult?> TryDeltaAsync(string gameRoot, string modules, string target,
        string recovery, string stage, InstalledState previous, ChannelSource source,
        IProgress<OperationProgress> progress, CancellationToken token, Action? recheckSetup, AssetPass assets, LayoutChanges layout)
    {
        var release = source.Release;
        var lane = ModuleSlot.For(release);
        if (release.SchemaVersion == 1 && RemoteAddress(source.Location, release.Package) == null) return null;
        bool parked = IsParked(target);
        string CurrentPath(string name) => SafeFiles.Under(target, parked && name == Descriptor ? ModuleSlot.Parked : name);
        string priorInventory = SafeFiles.Under(target, InventoryName);
        if (!File.Exists(priorInventory) || new FileInfo(priorInventory).Length > MaximumInventory) return null;
        Dictionary<string, ReleaseFile> prior;
        string priorDigest;
        // Bind the rollback plan to the very inventory that selected the
        // replacement paths. Do not adopt edits made while downloading.
        using (File.OpenRead(priorInventory))
        {
            priorDigest = DeltaDigest(priorInventory, token);
            try { prior = RemovalFiles(gameRoot, target, previous, null, Array.Empty<string>()); }
            catch (InvalidDataException) { return null; }
        }
        var options = SafeFiles.Under(target, OptionsPath);
        bool preserve = File.Exists(options);
        if (preserve && new FileInfo(options).Length > MaximumOptions)
            throw new IOException("Player options are unexpectedly large. Keep the current installation and contact the owner.");
        var additions = new List<ReleaseFile>();
        var directories = new HashSet<string>(DeltaNames);
        bool stageInstead = false;
        foreach (var file in release.Files)
        {
            if (prior.ContainsKey(file.Path) || DeltaNames.Equals(file.Path, OptionsPath)) continue;
            token.ThrowIfCancellationRequested();
            bool parentWasFile = false;
            for (int i = file.Path.IndexOf('/'); i >= 0; i = file.Path.IndexOf('/', i + 1))
            {
                string relative = file.Path.Substring(0, i);
                string parent = SafeFiles.Under(target, relative);
                if (File.Exists(parent))
                {
                    layout.Files.Add(relative);
                    parentWasFile = true;
                    break;
                }
                if (!Directory.Exists(parent))
                {
                    if (!stageInstead && directories.Add(relative) && directories.Count > DeltaLimit) stageInstead = true;
                }
            }
            if (parentWasFile) continue;
            string destination = SafeFiles.Under(target, file.Path);
            if (File.Exists(destination))
                throw new IOException($"Cannot add {file.Path}. A file already exists there. Back it up before retrying.");
            if (Directory.Exists(destination)) { layout.Folders.Add(file.Path); continue; }
            if (additions.Count >= DeltaLimit || file.Size > DeltaBackupLimit) stageInstead = true;
            if (!stageInstead) additions.Add(file);
        }
        if (layout.Any)
        {
            layout.Bind(prior, previous, priorDigest);
            progress.Report(new("Checking the previous file layout", 0, Step: "download"));
            await layout.VerifyAsync(target, lane, true, token).ConfigureAwait(false);
            return null;
        }
        if (stageInstead) return null;
        var actual = new HashSet<string>(prior.Keys, DeltaNames) { StateName, InventoryName };
        if (preserve) actual.Add(OptionsPath);
        var generated = new HashSet<string>(DeltaNames);
        foreach (var path in SafeFiles.TreeFiles(target, token))
        {
            string name = SafeFiles.RelativeTo(target, path).Replace('\\', '/');
            if (parked && name == ModuleSlot.Parked) name = Descriptor;
            if (actual.Remove(name)) continue;
            if (generated.Count >= DeltaLimit || !GeneratedShaderCache(name, prior.Keys)
                || !generated.Add(SafeFiles.Relative(name))) return null;
        }
        if (actual.Count != 0) return null;

        var changed = new List<ReleaseFile>();
        var removed = new HashSet<string>(prior.Keys, DeltaNames);
        foreach (var file in release.Files)
        {
            if (preserve && DeltaNames.Equals(file.Path, OptionsPath)) continue;
            if (!prior.TryGetValue(file.Path, out var old))
            {
                if (DeltaNames.Equals(file.Path, OptionsPath) || file.Path == Descriptor) return null;
                continue;
            }
            if (old.Path != file.Path) return null;
            removed.Remove(file.Path);
            if (old.Size != file.Size || !DeltaNames.Equals(old.Sha256, file.Sha256)) changed.Add(file);
        }
        removed.UnionWith(generated);
        if (changed.Count + removed.Count + additions.Count > DeltaLimit || changed.Count >= prior.Count) return null;
        var newFolders = directories.OrderBy(path => path.Length).ToArray();
        var descriptor = release.Files.SingleOrDefault(file => file.Path == Descriptor);
        if (descriptor == null || descriptor.Size > DeltaBackupLimit) return null;
        var replace = new[] { Descriptor }.Concat(changed.Select(f => f.Path).Where(name => name != Descriptor))
            .Concat(removed).Concat(new[] { InventoryName, StateName }).ToArray();
        // The descriptor is backed up even if unchanged. Apply the same bound
        // as recovery before creating a journal or moving any live file.
        if (replace.Length + additions.Count > DeltaLimit + 2) return null;
        long originalBytes = 0;
        foreach (string name in replace)
        {
            long size = new FileInfo(CurrentPath(name)).Length;
            if (size > DeltaBackupLimit - originalBytes) return null;
            originalBytes += size;
        }
        var transaction = Guid.NewGuid().ToString("N");
        var journal = new Journal(1, transaction, lane.BackupPrefix + transaction, "staging", true);
        string workspace = SafeFiles.Extended(SafeFiles.Under(recovery, "Delta-" + transaction));
        string incoming = SafeFiles.Under(stage, "incoming");
        if (Directory.Exists(workspace) || File.Exists(workspace)) throw new IOException("Recovery destination occupied.");
        WriteJournal(modules, lane, journal);
        try
        {
            Directory.CreateDirectory(stage);
            WriteNewText(SafeFiles.Under(stage, OwnerName), transaction, 100);
            Directory.CreateDirectory(incoming);
            progress.Report(new($"Preparing {changed.Count} changed files · {additions.Count} new · {removed.Count} removed", 0.02, Step: "download"));
            if (changed.Count + additions.Count > 0)
            {
                try { await DownloadDeltaAsync(source, incoming, changed.Concat(additions).ToList(), progress, token).ConfigureAwait(false); }
                catch (TesterCodeException) { throw; }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
                {
                    App.Log("Partial transfer unavailable. Using the full staging path.");
                    RecoverCore(modules, lane);
                    return null;
                }
            }
            var installed = new InstalledState(1, release.Version, release.SourceCommit, release.BuildId, transaction);
            string inventory = LauncherJson.SerializeInstallInventory(new InstallInventory(installed, release.Files));
            WriteNewText(SafeFiles.Under(incoming, InventoryName), inventory, MaximumInventory);
            WriteNewText(SafeFiles.Under(incoming, StateName), LauncherJson.SerializeInstalledState(installed), 8192);
            if (preserve)
            {
                using var input = File.OpenRead(options);
                if (input.Length > MaximumOptions) throw new InvalidDataException("Player options changed.");
                using var output = new FileStream(SafeFiles.Under(stage, "options"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }

            GameService.EnsureClosed();
            recheckSetup?.Invoke();
            CatalogTrust.RequireInstall(source);
            ValidateRelease(release);
            ValidateExistingTarget(target, lane);
            if (IsParked(target) != parked || ManagedBuild(target, lane) != previous || File.Exists(options) != preserve)
                throw new IOException("Installation changed while preparing the update. Try again.");
            // Persist the original digests for idempotent rollback. Recovery never
            // treats a downloaded replacement as a backup, even after a second crash.
            if (!changed.Contains(descriptor))
                File.Copy(CurrentPath(Descriptor), SafeFiles.Under(incoming, Descriptor));
            progress.Report(new("Checking files before replacement", StageReady, Step: "delta"));
            var plan = new StringBuilder(previous.Transaction);
            var digests = new Dictionary<string, string>(DeltaNames);
            foreach (string name in replace)
            {
                token.ThrowIfCancellationRequested();
                string digest;
                try { digest = DeltaDigest(CurrentPath(name), token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw FileUpdateError(name, ex); }
                if (name == InventoryName && digest != priorDigest)
                    throw new IOException("The installation inventory changed during the update. Try again.");
                digests.Add(name, digest);
                plan.Append('\n').Append(digest).Append('|').Append(name);
            }
            var identities = new Dictionary<string, string>(DeltaNames);
            if (additions.Count > 0)
            {
                using var sha = SHA256.Create();
                string expectedInventory = Net48.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(inventory)));
                if (DeltaDigest(SafeFiles.Under(incoming, InventoryName), token) != expectedInventory)
                    throw new InvalidDataException("The staged file list changed before installation.");
                plan.Append("\nI|").Append(expectedInventory);
                // Record each object before it moves. Paths and matching bytes
                // alone cannot distinguish an original from a restored copy.
                foreach (var file in additions)
                {
                    string id = AdditionIdentity(SafeFiles.Under(incoming, file.Path), false);
                    identities.Add(file.Path, id);
                    plan.Append("\n+|").Append(id).Append('|').Append(file.Path);
                }
                for (int i = 0; i < newFolders.Length; i++)
                {
                    string slot = SafeFiles.Under(stage, "dir-" + i);
                    Directory.CreateDirectory(slot);
                    string id = AdditionIdentity(slot, true);
                    identities.Add(newFolders[i], id);
                    plan.Append("\nD|").Append(id).Append('|').Append(newFolders[i]);
                }
            }
            WriteNewText(SafeFiles.Under(stage, "plan"), plan.ToString(), PlanLimit);
            string phase = "delta-" + DeltaDigest(SafeFiles.Under(stage, "plan"));
            Directory.CreateDirectory(SafeFiles.Under(stage, "before"));
            Directory.Move(stage, workspace);
            // Hide the discovery descriptor first and publish it last. Older clients
            // must decline recovery of this file-level transaction.
            // Schemas 6 and 7 restore to the parked name even after a crash.
            int schema = parked ? (additions.Count == 0 ? 6 : 7) : (additions.Count == 0 ? 3 : 5);
            WriteJournal(modules, lane, new Journal(schema, transaction, "Delta-" + transaction, phase, true));
            var before = SafeFiles.Under(workspace, "before");
            incoming = SafeFiles.Under(workspace, "incoming");
            CatalogTrust.RequireInstall(source);
            if (IsParked(target) != parked || ManagedBuild(target, lane) != previous || File.Exists(options) != preserve)
                throw new IOException("The current installation changed. Try again.");
            int done = 0;
            foreach (string name in replace)
            {
                token.ThrowIfCancellationRequested();
                GameService.EnsureClosed();
                try
                {
                    string current = CurrentPath(name);
                    string saved = SafeFiles.Under(before, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    if (DeltaDigest(current, token) != digests[name])
                        throw new InvalidDataException("The current installation changed. Try again.");
                    File.Move(current, saved);
                    progress.Report(new($"Replacing changed files ({++done} / {replace.Length + additions.Count})", StageReady, Step: "delta"));
                    token.ThrowIfCancellationRequested();
                    if (name != Descriptor && !removed.Contains(name)) File.Move(SafeFiles.Under(incoming, name), current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw FileUpdateError(name, ex); }
            }
            for (int i = 0; i < newFolders.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string slot = SafeFiles.Under(workspace, "dir-" + i);
                MoveAddition(slot, SafeFiles.Under(target, newFolders[i]), identities[newFolders[i]], null, token);
            }
            foreach (var file in additions)
            {
                token.ThrowIfCancellationRequested();
                GameService.EnsureClosed();
                try
                {
                    string staged = SafeFiles.Under(incoming, file.Path);
                    MoveAddition(staged, SafeFiles.Under(target, file.Path), identities[file.Path], file.Sha256, token);
                    progress.Report(new($"Adding new files ({++done} / {replace.Length + additions.Count})", StageReady, Step: "delta"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw FileUpdateError(file.Path, ex); }
            }
            var guards = new List<FileStream>();
            try
            {
                try
                {
                    guards.Add(File.OpenRead(SafeFiles.Under(target, StateName)));
                    guards.Add(File.OpenRead(SafeFiles.Under(target, InventoryName)));
                    if (preserve) guards.Add(File.OpenRead(SafeFiles.Under(target, OptionsPath)));
                    await VerifyStageAsync(target, release, installed, inventory, preserve ? SafeFiles.Under(workspace, "options") : null,
                        progress, token, assets, incoming, guards).ConfigureAwait(false);
                    progress.Report(new("Activating verified Warlords files", 0.99, Step: "swap"));
                    GameService.EnsureClosed();
                    CatalogTrust.RequireInstall(source);
                    ValidateRelease(release);
                    string ready = SafeFiles.Under(incoming, Descriptor);
                    if (!await SafeFiles.MatchesAsync(ready, descriptor.Size, descriptor.Sha256, token).ConfigureAwait(false))
                        throw new InvalidDataException("Module descriptor changed before activation.");
                    token.ThrowIfCancellationRequested();
                    File.Move(ready, CurrentPath(Descriptor));
                }
                finally { foreach (var guard in guards) guard.Dispose(); }
            }
            catch (InvalidDataException)
            {
                // A same-size local edit can disagree with the inventory hint.
                // Restore first, then let the normal installer locate and repair it.
                RecoverCore(modules, lane);
                App.Log("Delta verification failed. Restored prior files for full staging.");
                return null;
            }
            File.Delete(Path.Combine(modules, lane.JournalName));
            return new InstallResult(SafeFiles.Long(target), SafeFiles.Long(before));
        }
        catch
        {
            RecoverCore(modules, lane);
            throw;
        }
    }

    private static async Task DownloadDeltaAsync(ChannelSource source, string incoming, List<ReleaseFile> changed,
        IProgress<OperationProgress> progress, CancellationToken token)
    {
        var release = source.Release;
        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Warlords-Launcher/" + Profile.LauncherVersion);
        foreach (var group in changed.GroupBy(file => file.Archive ?? 0))
        {
            bool split = release.SchemaVersion == 2;
            var archive = split ? release.Archives[group.Key] : new ReleaseArchive(release.Package, release.PackageSize, release.PackageSha256);
            Uri address = RemoteAddress(source.Location, archive.Package)!;
            bool dev = source.Location == DevAccess.Catalog;
            var files = group.ToList();
            var (entries, starts) = await ReadZipDirectoryAsync(client, dev, address, archive.PackageSize,
                split ? files : release.Files, token, allowOtherMembers: split).ConfigureAwait(false);
            await DownloadChangedAsync(client, dev, address, archive.PackageSize, entries, starts,
                files, incoming, progress, token).ConfigureAwait(false);
        }
    }

    private static string DeltaDigest(string path, CancellationToken token = default)
    {
        SafeFiles.NoLinks(path);
        using var input = File.OpenRead(path);
        if (input.Length > DeltaBackupLimit) throw new IOException("Update backup exceeds the expected size.");
        return HashAddition(input, token);
    }

    private static string HashAddition(FileStream input, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Net48.ToHex(hash.GetHashAndReset());
    }

    private static IOException FileUpdateError(string name, Exception error) =>
        new IOException($"Cannot update {name}. Close apps using this file, check permissions and retry.", error);

    private static void RecoverDelta(string modules, Journal journal, ModuleSlot lane)
    {
        const string error = "Incomplete update. Keep all recovery folders intact and contact support.";
        if (!journal.TargetWasPresent || journal.Transaction == null || !Regex.IsMatch(journal.Transaction, @"^[a-f0-9]{32}\z")
            || journal.BackupName != "Delta-" + journal.Transaction || journal.Phase == null
            || !Regex.IsMatch(journal.Phase, @"^delta-[A-F0-9]{64}\z")) throw new IOException(error);
        string root = SafeFiles.Under(RecoveryFolder(modules, false, lane), journal.BackupName);
        string work = SafeFiles.Extended(SafeFiles.Under(root, "module"));
        string target = SafeFiles.Extended(SafeFiles.Under(modules, lane.Folder));
        string plan = SafeFiles.Under(root, "plan");
        if (!StateOwnerMatches(root, journal.Transaction)) throw new IOException(error);
        string[] lines;
        using (var input = File.OpenRead(plan))
        using (var hash = SHA256.Create())
        {
            if (input.Length > PlanLimit || "delta-" + Net48.ToHex(hash.ComputeHash(input)) != journal.Phase)
                throw new IOException(error);
            input.Position = 0;
            using var reader = new StreamReader(input, new UTF8Encoding(false, true), false);
            lines = reader.ReadToEnd().Split('\n');
        }
        bool hasAdditions = journal.SchemaVersion is 4 or 5 or 7;
        bool parked = journal.SchemaVersion is 6 or 7;
        if (lines.Length < 3 || lines.Length > (hasAdditions ? 2 * DeltaLimit + 4 : DeltaLimit + 3)
            || !Regex.IsMatch(lines[0], @"^[a-f0-9]{32}\z"))
            throw new IOException(error);

        bool inPlace = journal.SchemaVersion is 3 or 4 or 5 or 6 or 7;
        if (inPlace && (Directory.Exists(work) || !Directory.Exists(target))) throw new IOException(error);
        if (inPlace) work = target;
        string CurrentPath(string name) => SafeFiles.Under(work, parked && name == Descriptor ? ModuleSlot.Parked : name);
        if (inPlace && File.Exists(SafeFiles.Under(target, parked ? Descriptor : ModuleSlot.Parked))) throw new IOException(error);
        if (inPlace ? !File.Exists(CurrentPath(Descriptor)) : Directory.Exists(work))
        {
            if (!inPlace && (File.Exists(target) || Directory.Exists(target))) throw new IOException(error);
            _ = SafeFiles.TreeFiles(work);
            string before = SafeFiles.Under(root, "before");
            string incoming = SafeFiles.Under(root, "incoming");
            var names = new HashSet<string>(DeltaNames);
            var moves = new List<(string Saved, string Current, string Spare)>();
            int split = hasAdditions ? Array.FindIndex(lines, line => line.StartsWith("I|", StringComparison.Ordinal)) : lines.Length;
            if (split < 3 || split > DeltaLimit + 3) throw new IOException(error);
            foreach (string line in lines.Skip(1).Take(split - 1))
            {
                if (line.Length <= 65 || line[64] != '|') throw new IOException(error);
                string name = SafeFiles.Relative(line.Substring(65));
                if (!names.Add(name) || DeltaNames.Equals(name, OptionsPath) || DeltaNames.Equals(name, ModuleSlot.Parked)) throw new IOException(error);
                string saved = SafeFiles.Under(before, name);
                string current = CurrentPath(name);
                string spare = SafeFiles.Under(incoming, name);
                bool moved = File.Exists(saved);
                if (DeltaDigest(moved ? saved : current) != line.Substring(0, 64)) throw new IOException(error);
                if (!moved) continue;
                if (File.Exists(current) && File.Exists(spare)) throw new IOException(error);
                moves.Add((saved, current, spare));
            }
            if (!names.Contains(StateName) || !names.Contains(InventoryName)) throw new IOException(error);
            if (inPlace)
            {
                if (!lines[1].EndsWith("|" + Descriptor, StringComparison.Ordinal)
                    || !File.Exists(SafeFiles.Under(before, Descriptor))) throw new IOException(error);
                moves.Reverse(); // Restore discovery only after every other preimage is back.
            }
            string Original(string name)
            {
                string saved = SafeFiles.Under(before, name);
                return names.Contains(name) && File.Exists(saved) ? saved : CurrentPath(name);
            }
            string originalState = Original(StateName);
            string originalInventory = Original(InventoryName);
            if (new FileInfo(originalState).Length > 8192 || new FileInfo(originalInventory).Length > MaximumInventory)
                throw new IOException(error);
            var state = LauncherJson.DeserializeInstalledState(File.ReadAllText(originalState));
            var inventory = LauncherJson.DeserializeInstallInventory(File.ReadAllText(originalInventory));
            var descriptor = SafeFiles.ReadXml(Original("SubModule.xml")).Root;
            if (state == null || state.Transaction != lines[0] || inventory?.State != state ||
                descriptor == null || !lane.Accepts(descriptor, legacyRecovery: true) ||
                descriptor.Element("Version")?.Attribute("value")?.Value.TrimStart('v') != state.Version)
                throw new IOException(error);
            var allowed = new HashSet<string>(inventory.Files.Select(f => SafeFiles.Relative(f.Path)), DeltaNames)
                { StateName, InventoryName };
            if (names.Any(name => !allowed.Contains(name) && !GeneratedShaderCache(name, allowed))) throw new IOException(error);
            if (hasAdditions)
                RestoreAdditions(root, work, incoming, journal.Transaction, lines, split, allowed, names.Count,
                    journal.SchemaVersion is 5 or 7);
            foreach (var move in moves)
            {
                SafeFiles.NoLinks(move.Current);
                SafeFiles.NoLinks(move.Saved);
                SafeFiles.NoLinks(move.Spare);
                if (File.Exists(move.Current)) File.Move(move.Current, move.Spare);
                File.Move(move.Saved, move.Current);
            }
            ValidateExistingTarget(work, lane, legacyRecovery: true);
            if (ManagedBuild(work, lane, legacyRecovery: true)?.Transaction != lines[0]) throw new IOException(error);
            if (!inPlace) Directory.Move(work, target);
        }
        // An already visible descriptor is not by itself proof that the transaction
        // finished. A sync tool could restore it in the middle of a file update.
        ValidateExistingTarget(target, lane, legacyRecovery: true);
        var transaction = ManagedBuild(target, lane, legacyRecovery: true)?.Transaction;
        if (transaction != lines[0] && transaction != journal.Transaction) throw new IOException(error);
        if (inPlace)
        {
            string savedRoot = SafeFiles.Under(root, "before");
            if (transaction == lines[0])
            {
                if (SafeFiles.TreeFiles(savedRoot).Count != 0) throw new IOException(error);
            }
            else if (!File.Exists(SafeFiles.Under(savedRoot, Descriptor))
                || File.Exists(SafeFiles.Under(root, "incoming/" + Descriptor)))
                throw new IOException(error);
        }
        File.Delete(Path.Combine(modules, lane.JournalName));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdditionInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out AdditionInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] data, int size);

    private static SafeFileHandle OpenAddition(string path, bool directory, bool move, bool publishChild = false)
    {
        if (publishChild && (move || !directory)) throw new ArgumentException("Only a stationary folder may accept a child.");
        SafeFiles.NoLinks(path);
        // OPEN_EXISTING, OPEN_REPARSE_POINT and BACKUP_SEMANTICS for directories.
        // Request DELETE only on the exact object being renamed. Deny competing
        // renames and writes between checking its identity and the no-replace move.
        uint access = 0x80u | (move ? 0x10000u : 0u) | (move && !directory ? 0x80000000u : 0u);
        // Publishing a missing inventory requires permission to add a child.
        // Keep denying delete/rename of its parent throughout publication.
        var handle = CreateFileW(path, access, publishChild ? FileShare.ReadWrite : FileShare.Read, IntPtr.Zero, 3,
            0x00200000u | (directory ? 0x02000000u : 0u), IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int code = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new IOException("Cannot check update file ownership. Keep recovery files intact.",
            new System.ComponentModel.Win32Exception(code));
    }

    private static string AdditionIdentity(string path, bool directory)
    {
        using var handle = OpenAddition(path, directory, false);
        return AdditionIdentity(handle, directory);
    }

    private static string AdditionIdentity(SafeFileHandle handle, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out var info)
            || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0
            || ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory
            || (!directory && info.Links != 1) || (info.IndexHigh | info.IndexLow) == 0)
            throw new IOException("Cannot establish update file identity. Keep recovery files intact.");
        // NTFS can carry an earlier occupant's creation time across a rename.
        // Use the volume and file index, never timestamps, as the identity.
        return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}";
    }

    private static void MoveAddition(string source, string destination, string identity, string? hash,
        CancellationToken token = default, bool recovering = false)
    {
        using var handle = OpenAddition(source, hash == null, true);
        if (AdditionIdentity(handle, hash == null) != identity)
            throw new IOException("The update file or folder was replaced. Keep the recovery folders intact.");
        using var input = hash == null ? null : new FileStream(handle, FileAccess.Read);
        if (input != null)
        {
            if (input.Length > DeltaBackupLimit || !DeltaNames.Equals(HashAddition(input, token), hash))
                throw new IOException("The update file changed. Keep the recovery folders intact.");
        }
        else if (Directory.EnumerateFileSystemEntries(source).Any())
        {
            if (recovering) return; // A player added content. Preserve the entire directory.
            throw new IOException("Staged directory changed.");
        }
        token.ThrowIfCancellationRequested();
        RenameAddition(handle, destination);
        // Another process can create a child while the directory itself is
        // locked against rename. Put that directory back without overwriting.
        if (input == null && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            RenameAddition(handle, source);
            if (!recovering) throw new IOException("Staged directory changed during installation.");
        }
    }

    private static void RenameAddition(SafeFileHandle handle, string destination)
    {
        SafeFiles.NoLinks(destination);
        // FILE_RENAME_INFO, ReplaceIfExists=false, RootDirectory=NULL.
        byte[] name = Encoding.Unicode.GetBytes(destination);
        int lengthOffset = 2 * IntPtr.Size;
        byte[] data = new byte[lengthOffset + 4 + name.Length + 2];
        Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, data, lengthOffset, 4);
        Buffer.BlockCopy(name, 0, data, lengthOffset + 4, name.Length);
        if (!SetFileInformationByHandle(handle, 3, data, data.Length))
            throw new IOException("Cannot move the update file without replacing another item.",
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }

    private static void RestoreAdditions(string root, string target, string incoming, string transaction,
        string[] lines, int split, HashSet<string> original, int planned, bool identified)
    {
        const string error = "Cannot safely restore new files. Keep the installation and recovery folders intact.";
        string record = SafeFiles.Under(incoming, InventoryName);
        if (!File.Exists(record)) record = SafeFiles.Under(target, InventoryName);
        using var held = File.OpenRead(record);
        if (held.Length > MaximumInventory || lines[split] != "I|" + DeltaDigest(record)) throw new IOException(error);
        var next = LauncherJson.DeserializeInstallInventory(File.ReadAllText(record));
        if (next?.State?.Transaction != transaction || next.Files == null) throw new IOException(error);
        var expected = next.Files.ToDictionary(file => SafeFiles.Relative(file.Path), DeltaNames);
        var added = new HashSet<string>(DeltaNames);
        var folders = new List<string>();
        var restore = new List<(string Current, string Spare, string Hash, string Identity)>();
        var directoryMoves = new List<(string Current, string Slot, string Identity)>();
        foreach (string line in lines.Skip(split + 1))
        {
            if (line.Length < 3) throw new IOException(error);
            if (identified && (line.Length < 28 || line[26] != '|'
                || !Regex.IsMatch(line.Substring(2, 24), @"^[A-F0-9]{24}\z"))) throw new IOException(error);
            string id = identified ? line.Substring(2, 24) : "";
            string name = SafeFiles.Relative(line.Substring(identified ? 27 : 2));
            if (line.StartsWith("D|", StringComparison.Ordinal))
            {
                if (folders.Count >= DeltaLimit || folders.Contains(name, DeltaNames)
                    || !added.Any(p => p.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase))
                    || original.Any(p => p.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new IOException(error);
                if (identified)
                {
                    string slot = SafeFiles.Under(root, "dir-" + folders.Count);
                    string path = SafeFiles.Under(target, name);
                    if (Directory.Exists(slot) || File.Exists(slot))
                    {
                        if (AdditionIdentity(slot, true) != id || Directory.EnumerateFileSystemEntries(slot).Any())
                            throw new IOException(error);
                    }
                    else
                    {
                        if (AdditionIdentity(path, true) != id) throw new IOException(error);
                        directoryMoves.Add((path, slot, id));
                    }
                }
                folders.Add(name);
                continue;
            }
            if (!line.StartsWith("+|", StringComparison.Ordinal) || folders.Count != 0 || !added.Add(name)
                || original.Contains(name) || DeltaNames.Equals(name, OptionsPath)
                || !expected.TryGetValue(name, out var file) || file.Path != name || file.Size > DeltaBackupLimit)
                throw new IOException(error);
            string spare = SafeFiles.Under(incoming, name);
            string current = SafeFiles.Under(target, name);
            if (File.Exists(spare) || Directory.Exists(spare))
            {
                if (identified ? AdditionIdentity(spare, false) != id :
                    Directory.Exists(spare) || File.Exists(current) || Directory.Exists(current))
                    throw new IOException(error);
                continue;
            }
            if (identified && AdditionIdentity(current, false) != id) throw new IOException(error);
            if (!DeltaNames.Equals(DeltaDigest(current), file.Sha256)) throw new IOException(error);
            restore.Add((current, spare, file.Sha256, identified ? id : AdditionIdentity(current, false)));
        }
        if (added.Count == 0 || planned + added.Count > DeltaLimit + 2) throw new IOException(error);
        foreach (var item in restore)
            MoveAddition(item.Current, item.Spare, item.Identity, item.Hash);
        // Legacy journals lack directory identity. Leave empty folders in place.
        directoryMoves.Reverse();
        foreach (var item in directoryMoves)
            MoveAddition(item.Current, item.Slot, item.Identity, null, recovering: true);
    }

    private static bool StateOwnerMatches(string root, string transaction)
    {
        string owner = SafeFiles.Under(root, OwnerName);
        return File.Exists(owner) && new FileInfo(owner).Length == 32 && File.ReadAllText(owner) == transaction;
    }

    // The legacy staging path keeps the installed files that did not change and downloads only the changed ones,
    // reading just their bytes out of the ZIP with HTTP ranges. Every file is still checked against
    // its SHA-256 during reuse, then checked again from the completed stage.
    private static async Task<bool> TryPatchAsync(string target, string stage, ChannelSource source, IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
        ReleaseChannel release = source.Release;
        Uri? address = RemoteAddress(source.Location, release.Package);
        if (address is null || address.Scheme != Uri.UriSchemeHttps || !Directory.Exists(target)) return false;
        try
        {
            using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Warlords-Launcher/" + Profile.LauncherVersion);
            // Read the ZIP's table of contents first, so a server without ranges costs nothing.
            (Dictionary<string, ZipEntry> entries, List<long> starts) = await ReadZipDirectoryAsync(client, source.Location == DevAccess.Catalog, address,
                release.PackageSize, release.Files, cancellationToken).ConfigureAwait(false);
            List<ReleaseFile> changed = await CopyUnchangedAsync(target, stage, release.Files, progress, cancellationToken).ConfigureAwait(false);
            await DownloadChangedAsync(client, source.Location == DevAccess.Catalog, address, release.PackageSize, entries, starts, changed, stage, progress, cancellationToken).ConfigureAwait(false);
            App.Log("Downloaded " + changed.Count + " changed files.");
            return true;
        }
        // A timed-out request also throws a cancellation; only the player's Cancel stops the update.
        catch (TesterCodeException) { throw; }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            App.Log("Downloading only the changed files did not work, so the whole update is downloaded: " + ex.Message);
            progress.Report(new("Partial download unavailable. Preparing the full update", Step: "download"));
            ClearStageFiles(stage, release.Files);
            return false;
        }
    }

    private static async Task StageIncrementalAsync(string target, string stage, ChannelSource source,
        IProgress<OperationProgress> progress, CancellationToken cancellationToken, bool repair)
    {
        ReleaseChannel release = source.Release;
        List<ReleaseFile> missing = release.Files;
        bool useRanges = !repair && Directory.Exists(target);
        if (useRanges)
        {
            try
            {
                missing = await CopyUnchangedAsync(target, stage, release.Files, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                App.Log("Could not reuse the installed files. Downloading the full release: " + ex.Message);
                ClearStageFiles(stage, release.Files);
                useRanges = false;
            }
        }

        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Warlords-Launcher/" + Profile.LauncherVersion);
        foreach (var group in missing.GroupBy(file => file.Archive!.Value))
        {
            ReleaseArchive archive = release.Archives[group.Key];
            List<ReleaseFile> files = group.ToList();
            if (useRanges)
            {
                try
                {
                    Uri address = new(archive.Package);
                    (Dictionary<string, ZipEntry> entries, List<long> starts) = await ReadZipDirectoryAsync(client, source.Location == DevAccess.Catalog,
                        address, archive.PackageSize, files, cancellationToken, allowOtherMembers: true).ConfigureAwait(false);
                    await DownloadChangedAsync(client, source.Location == DevAccess.Catalog, address, archive.PackageSize, entries, starts, files,
                        stage, progress, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch (TesterCodeException) { throw; }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    App.Log("Partial download unavailable. Downloading the complete archive: " + ex.Message);
                    ClearStageFiles(stage, files);
                }
            }
            await StageWholeArchiveAsync(stage, source.Location, archive, files, allowOtherMembers: true,
                progress, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ClearStageFiles(string stage, IEnumerable<ReleaseFile> files)
    {
        // A failed range request can leave partial payloads. Keep the owner
        // marker and any unexpected content for final verification/recovery.
        foreach (var file in files)
        {
            string path = SafeFiles.Under(stage, file.Path);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static async Task<List<ReleaseFile>> CopyUnchangedAsync(string target, string stage, List<ReleaseFile> files,
        IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
        List<ReleaseFile> missing = [];
        int done = 0;
        foreach (ReleaseFile file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string installed = DeltaNames.Equals(file.Path, Descriptor)
                ? InstalledDescriptor(target) : SafeFiles.Under(target, file.Path);
            string destination = SafeFiles.Under(stage, file.Path);
            if (!await CopyIfSameAsync(installed, destination, file, cancellationToken).ConfigureAwait(false))
                missing.Add(file);
            progress.Report(new("Keeping your unchanged files (" + (++done) + " / " + files.Count + ")", 0.4 * done / files.Count, Step: "download"));
        }
        App.Log("Kept " + (files.Count - missing.Count) + " verified files.");
        return missing;
    }

    // Copies an installed file into the stage while hashing it. Returns false, keeping nothing, when it differs.
    private static async Task<bool> CopyIfSameAsync(string installed, string destination, ReleaseFile file, CancellationToken cancellationToken)
    {
        if (!File.Exists(installed) || new FileInfo(installed).Length != file.Size) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        bool same;
        using (FileStream input = new(installed, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan))
        using (FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
        using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            byte[] buffer = new byte[131072];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > file.Size) break;
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
            }
            same = total == file.Size && Net48.FixedTimeEquals(hash.GetHashAndReset(), Net48.FromHex(file.Sha256));
        }
        if (!same) File.Delete(destination);
        return same;
    }

    private sealed record ZipEntry(long Offset, long CompressedSize, long Size, int Method);

    // Reads the central directory: the list at the end of a ZIP of every file and where its bytes start.
    private static async Task<(Dictionary<string, ZipEntry> Entries, List<long> Starts)> ReadZipDirectoryAsync(HttpClient client, bool allowDev,
        Uri address, long packageSize, IReadOnlyList<ReleaseFile> files, CancellationToken cancellationToken, bool allowOtherMembers = false)
    {
        int tailLength = (int)Math.Min(packageSize, 65536 + 22);
        byte[] tail = await GetRangeAsync(client, allowDev, address, packageSize, packageSize - tailLength, tailLength, cancellationToken).ConfigureAwait(false);
        int end = -1;
        for (int index = tail.Length - 22; index >= 0 && end < 0; index--)
            if (BitConverter.ToUInt32(tail, index) == 0x06054b50) end = index;
        if (end < 0) throw new InvalidDataException("The ZIP has no end record.");
        int count = BitConverter.ToUInt16(tail, end + 10);
        long directorySize = BitConverter.ToUInt32(tail, end + 12);
        long directoryOffset = BitConverter.ToUInt32(tail, end + 16);
        // A ZIP64 or split archive marks these fields; it goes the safe whole-file way.
        if (BitConverter.ToUInt16(tail, end + 4) != 0 || BitConverter.ToUInt16(tail, end + 6) != 0 || BitConverter.ToUInt16(tail, end + 8) != count
            || count == 0xFFFF || directorySize == 0xFFFFFFFF || directoryOffset == 0xFFFFFFFF
            || directorySize > 16 * 1024 * 1024 || directoryOffset + directorySize > packageSize - tailLength + end)
            throw new InvalidDataException("The ZIP's file list is not supported for partial downloads.");
        byte[] directory = await GetRangeAsync(client, allowDev, address, packageSize, directoryOffset, (int)directorySize, cancellationToken).ConfigureAwait(false);
        string? zipPrefix = null;
        Dictionary<string, ZipEntry> entries = new(StringComparer.OrdinalIgnoreCase);
        if (count > (allowOtherMembers ? MaximumFiles : files.Count * 2 + 100))
            throw new InvalidDataException("The ZIP contains too many entries.");
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int position = 0;
        for (int index = 0; index < count; index++)
        {
            if (position + 46 > directory.Length || BitConverter.ToUInt32(directory, position) != 0x02014b50) throw new InvalidDataException("The ZIP's file list is damaged.");
            int flags = BitConverter.ToUInt16(directory, position + 8);
            int method = BitConverter.ToUInt16(directory, position + 10);
            long compressed = BitConverter.ToUInt32(directory, position + 20);
            long size = BitConverter.ToUInt32(directory, position + 24);
            int nameLength = BitConverter.ToUInt16(directory, position + 28);
            int skip = nameLength + BitConverter.ToUInt16(directory, position + 30) + BitConverter.ToUInt16(directory, position + 32);
            long offset = BitConverter.ToUInt32(directory, position + 42);
            if (position + 46 + skip > directory.Length) throw new InvalidDataException("The ZIP's file list is damaged.");
            byte[] nameBytes = new byte[nameLength];
            Array.Copy(directory, position + 46, nameBytes, 0, nameLength);
            // Names are UTF-8 when flag 11 is set; otherwise only plain ASCII names are safe to read.
            if ((flags & 0x800) == 0 && nameBytes.Any(value => value >= 0x80)) throw new InvalidDataException("The ZIP has a file name in an old encoding.");
            string name = new UTF8Encoding(false, true).GetString(nameBytes);
            int attributes = BitConverter.ToInt32(directory, position + 38);
            if (((attributes >> 16) & 0xF000) is not (0 or 0x8000 or 0x4000)
                || (attributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The ZIP contains a linked or special file.");
            position += 46 + skip;
            string member = ModuleSlot.ArchiveMember(name, allowDev, ref zipPrefix);
            if (member.Length == 0) continue;
            if (member.EndsWith('/'))
            {
                string folder = SafeFiles.Relative(member.Substring(0, member.Length - 1));
                if (!directories.Add(folder) || entries.ContainsKey(folder)
                    || (!allowOtherMembers && !files.Any(file => file.Path.StartsWith(member, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidDataException("The ZIP contains a duplicate or unlisted directory.");
                if (size != 0) throw new InvalidDataException("A ZIP directory contains unexpected data.");
                continue;
            }
            SafeFiles.Relative(member);
            if ((flags & 1) != 0 || method is not (0 or 8) || (method == 0 && compressed != size) || offset >= directoryOffset)
                throw new InvalidDataException("The ZIP stores a file in an unsupported way.");
            if (directories.Contains(member) || !entries.TryAdd(member, new ZipEntry(offset, compressed, size, method)))
                throw new InvalidDataException("The ZIP contains duplicate paths.");
        }
        // Only schema 2 archives can legitimately include unused files from another release.
        if (!allowOtherMembers && entries.Count != files.Count)
            throw new InvalidDataException("The ZIP does not match the signed file inventory.");
        foreach (ReleaseFile file in files)
            if (!entries.TryGetValue(file.Path, out ZipEntry? entry) || entry.Size != file.Size)
                throw new InvalidDataException("The ZIP does not match its approved file inventory: " + file.Path);
        // Each entry's bytes end where the next entry starts, so one range read covers its header and data.
        List<long> starts = entries.Values.Select(entry => entry.Offset).Concat(new[] { directoryOffset }).Distinct().OrderBy(offset => offset).ToList();
        if (starts.Count != entries.Count + 1) throw new InvalidDataException("The ZIP has overlapping files.");
        return (entries, starts);
    }

    private static async Task DownloadChangedAsync(HttpClient client, bool allowDev, Uri address, long packageSize, Dictionary<string, ZipEntry> entries, List<long> starts, List<ReleaseFile> changed,
        string stage, IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
        if (changed.Count == 0) return;
        const long Gap = 256 * 1024, MaximumRange = 64L * 1024 * 1024;
        // Neighbouring files are fetched together; a gap is cheaper to download than another request.
        List<(long Start, long End, List<ReleaseFile> Files)> ranges = [];
        foreach (ReleaseFile file in changed.OrderBy(file => entries[file.Path].Offset))
        {
            ZipEntry entry = entries[file.Path];
            // The last start is the file list itself, so every entry has a next start.
            long end = starts[starts.BinarySearch(entry.Offset) + 1];
            if (end - entry.Offset > MaximumRange) throw new InvalidDataException("A changed file is too large for a partial download.");
            int last = ranges.Count - 1;
            if (last >= 0 && entry.Offset - ranges[last].End <= Gap && end - ranges[last].Start <= MaximumRange)
            {
                ranges[last].Files.Add(file);
                ranges[last] = (ranges[last].Start, end, ranges[last].Files);
            }
            else ranges.Add((entry.Offset, end, [file]));
        }
        if (ranges.Count > 300) throw new InvalidDataException("Too many separate changes for a partial download.");
        long total = ranges.Sum(range => range.End - range.Start), received = 0;
        int written = 0;
        foreach ((long start, long end, List<ReleaseFile> files) in ranges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes = await GetRangeAsync(client, allowDev, address, packageSize, start, (int)(end - start), cancellationToken, downloaded =>
                progress.Report(new("Downloading changed files (" + written + " / " + changed.Count + ")", 0.4 + (StageReady - 0.4) * (received + downloaded) / total, received + downloaded, total, "download"))).ConfigureAwait(false);
            received += end - start;
            progress.Report(new("Unpacking and checking files (" + written + " / " + changed.Count + ")", 0.4 + (StageReady - 0.4) * received / total, Step: "download"));
            foreach (ReleaseFile file in files)
            {
                ZipEntry entry = entries[file.Path];
                int header = (int)(entry.Offset - start);
                if (header + 30 > bytes.Length || BitConverter.ToUInt32(bytes, header) != 0x04034b50) throw new InvalidDataException("A ZIP file header is damaged: " + file.Path);
                long data = header + 30L + BitConverter.ToUInt16(bytes, header + 26) + BitConverter.ToUInt16(bytes, header + 28);
                if (data + entry.CompressedSize > bytes.Length) throw new InvalidDataException("A ZIP file runs past its range: " + file.Path);
                string destination = SafeFiles.Under(stage, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using Stream packed = new MemoryStream(bytes, (int)data, (int)entry.CompressedSize, false);
                using Stream input = entry.Method == 8 ? new DeflateStream(packed, CompressionMode.Decompress) : packed;
                using (FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
                {
                    using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[131072];
                    long length = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        length += read;
                        if (length > file.Size) throw new InvalidDataException("A ZIP entry expands beyond its approved length.");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                    }
                    if (length != file.Size || !Net48.FixedTimeEquals(hash.GetHashAndReset(), Net48.FromHex(file.Sha256)))
                        throw new InvalidDataException("A downloaded file failed SHA-256 verification: " + file.Path);
                }
                written++;
                progress.Report(new("Unpacking and checking files (" + written + " / " + changed.Count + ")", 0.4 + (StageReady - 0.4) * received / total, Step: "download"));
            }
        }
    }

    // Reads exactly length bytes at offset. Only a 206 reply for that exact range is accepted.
    private static async Task<byte[]> GetRangeAsync(HttpClient client, bool allowDev, Uri address, long packageSize, long offset, int length, CancellationToken cancellationToken, Action<int>? reportBytes = null)
    {
        // HttpClient's own timeout stops at the headers; this one also ends a stalled body read.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        CancellationToken token = timeout.Token;
        reportBytes?.Invoke(0);
        var progressClock = System.Diagnostics.Stopwatch.StartNew();
        for (int redirects = 0; redirects < 6; redirects++)
        {
            NetworkPolicy.Require(address);
            using HttpRequestMessage request = new(HttpMethod.Get, address);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + length - 1);
            using HttpResponseMessage response = await DevAccess.SendAsync(client, request, token, allowDev && redirects == 0).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or (HttpStatusCode)308)
            {
                Uri next = response.Headers.Location is { } location ? new Uri(address, location) : throw new IOException("The download server returned an empty redirect.");
                NetworkPolicy.Require(next);
                address = next;
                continue;
            }
            System.Net.Http.Headers.ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range is null || range.From != offset || range.To != offset + length - 1 || range.Length != packageSize)
                throw new IOException("The download server does not support partial downloads.");
            using Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] bytes = new byte[length];
            byte[] buffer = new byte[131072];
            int total = 0, read;
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (read > length - total) throw new IOException("The server sent more data than the requested range.");
                Array.Copy(buffer, 0, bytes, total, read);
                total += read;
                if (progressClock.ElapsedMilliseconds >= 100 || total == length)
                {
                    reportBytes?.Invoke(total);
                    progressClock.Restart();
                }
            }
            if (total != length) throw new IOException("A partial download ended early.");
            return bytes;
        }
        throw new IOException("The download server returned too many redirects.");
    }

    private static async Task StageWholeArchiveAsync(string stage, string location, ReleaseArchive archive,
        IReadOnlyList<ReleaseFile> files, bool allowOtherMembers, IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
        PackageLocation download = await GetPackageAsync(location, archive, progress, cancellationToken).ConfigureAwait(false);
        try
        {
            progress.Report(new("Checking the download", 0.55, Step: "check"));
            if (!await SafeFiles.MatchesAsync(download.Path, archive.PackageSize, archive.PackageSha256, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The download is damaged or incomplete. Choose Try again to download it again.");
            await ExtractAsync(download.Path, stage, files, allowOtherMembers, progress, cancellationToken, location == DevAccess.Catalog).ConfigureAwait(false);
        }
        finally
        {
            if (download.Temporary)
            {
                SafeFiles.NoLinks(download.Path);
                File.Delete(download.Path);
            }
        }
    }

    private static async Task<PackageLocation> GetPackageAsync(string channelLocation, ReleaseArchive archive,
        IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
        Uri? address = RemoteAddress(channelLocation, archive.Package);
        if (address is null)
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(channelLocation)) ?? throw new InvalidDataException("The local channel has no parent folder.");
            string path = SafeFiles.Under(folder, archive.Package);
            if (!File.Exists(path)) throw new FileNotFoundException("Keep the complete test-pack ZIP beside channel.signed. Extract the entire launcher kit first.", path);
            return new PackageLocation(path, false);
        }
        if (address.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(address.UserInfo)) throw new InvalidDataException("The package address must use HTTPS.");
        string temporary = Path.Combine(Path.GetTempPath(), "Warlords-" + Guid.NewGuid().ToString("N") + ".warlords-download");
        bool created = false;
        try
        {
            SafeFiles.RequireLocalDrive(temporary);
            SafeFiles.NoLinks(temporary);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            CancellationToken downloadToken = timeout.Token;
            using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Warlords-Launcher/" + Profile.LauncherVersion);
            progress.Report(new("Downloading Warlords", 0, 0, archive.PackageSize, "download"));
            for (int redirects = 0; redirects < 6; redirects++)
            {
                NetworkPolicy.Require(address);
                using HttpRequestMessage request = new(HttpMethod.Get, address);
                using HttpResponseMessage response = await DevAccess.SendAsync(client, request, downloadToken, channelLocation == DevAccess.Catalog && redirects == 0).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or (HttpStatusCode)308)
                {
                    Uri next = response.Headers.Location is { } location ? new Uri(address, location) : throw new IOException("The download server returned an empty redirect.");
                    NetworkPolicy.Require(next);
                    address = next;
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && length != archive.PackageSize)
                    throw new InvalidDataException("The server package length does not match the channel.");
                using Stream input = await response.Content.ReadAsStreamAsync(downloadToken).ConfigureAwait(false);
                using FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous);
                created = true;
                byte[] buffer = new byte[131072];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, downloadToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > archive.PackageSize) throw new InvalidDataException("The server sent more data than the approved package.");
                    await output.WriteAsync(buffer, 0, read, downloadToken).ConfigureAwait(false);
                    progress.Report(new("Downloading Warlords", 0.55 * total / archive.PackageSize, total, archive.PackageSize, "download"));
                }
                if (total != archive.PackageSize) throw new InvalidDataException("The package download ended early.");
                return new PackageLocation(temporary, true);
            }
            throw new IOException("The download server returned too many redirects.");
        }
        catch
        {
            if (created) { SafeFiles.NoLinks(temporary); File.Delete(temporary); }
            throw;
        }
    }

    private static async Task ExtractAsync(string package, string stage, IReadOnlyList<ReleaseFile> files, bool allowOtherMembers,
        IProgress<OperationProgress> progress, CancellationToken cancellationToken, bool dev)
    {
        string? zipPrefix = null;
        using ZipArchive archive = ZipFile.OpenRead(package);
        int maximumEntries = allowOtherMembers ? MaximumFiles : files.Count * 2 + 100;
        if (archive.Entries.Count > maximumEntries) throw new InvalidDataException("The ZIP contains too many entries.");
        Dictionary<string, ReleaseFile> expected = files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        int completed = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string full = entry.FullName;
            string relative = ModuleSlot.ArchiveMember(full, dev, ref zipPrefix);
            if (relative.Length == 0) continue;
            bool directory = relative.EndsWith('/');
            if (directory) relative = relative.Substring(0, relative.Length - 1);
            SafeFiles.Relative(relative);
            int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The ZIP contains a linked or special file.");
            if (!names.Add(relative)) throw new InvalidDataException("The ZIP contains duplicate paths.");
            if (directory)
            {
                if (entry.Length != 0 || (!allowOtherMembers && !expected.Keys.Any(path => path.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidDataException("The ZIP contains an unexpected directory.");
                continue;
            }
            if (!expected.TryGetValue(relative, out ReleaseFile? file))
            {
                // Other manifests may still need this immutable member. Never extract it for this release.
                if (allowOtherMembers) continue;
                throw new InvalidDataException("The ZIP does not match its approved file inventory: " + relative);
            }
            if (entry.Length != file.Size)
                throw new InvalidDataException("The ZIP does not match its approved file inventory: " + relative);
            string destination = SafeFiles.Under(stage, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using Stream input = entry.Open();
            using (FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
            {
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[131072];
                long total = 0;
                int read;
                // The token is checked at each read. A read must never be abandoned here: disposing
                // the ZIP stream during one would free native memory it is still using.
                while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > file.Size) throw new InvalidDataException("A ZIP entry expands beyond its approved length.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                }
                if (total != file.Size || !Net48.FixedTimeEquals(hash.GetHashAndReset(), Net48.FromHex(file.Sha256)))
                    throw new InvalidDataException("A ZIP file failed SHA-256 verification: " + relative);
            }
            progress.Report(new("Unpacking files (" + (++completed) + " / " + files.Count + ")", 0.60 + (StageReady - 0.60) * completed / files.Count, Step: "unpack"));
        }
        if (completed != files.Count) throw new InvalidDataException("The ZIP is missing approved files.");
    }

    private static void WriteJournal(string modules, ModuleSlot lane, Journal journal)
    {
        string path = Path.Combine(modules, lane.JournalName);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        SafeFiles.NoLinks(path);
        SafeFiles.NoLinks(temporary);
        WriteNewText(temporary, LauncherJson.SerializeJournal(journal), 8192);
        SafeFiles.MoveReplacing(temporary, path);
    }

    private static void RecoverCore(string modules, ModuleSlot lane)
    {
        string path = Path.Combine(modules, lane.JournalName);
        SafeFiles.NoLinks(path);
        if (!File.Exists(path)) return;
        if (new FileInfo(path).Length > 8192) throw new IOException("The interrupted-update record is unrecognized. Keep all recovery folders intact.");
        Journal journal = LauncherJson.DeserializeJournal(File.ReadAllText(path))
            ?? throw new IOException("The interrupted-update record is empty.");
        if (journal.SchemaVersion is 2 or 3 or 4 or 5 or 6 or 7)
        {
            RecoverDelta(modules, journal, lane);
            return;
        }
        if (journal.SchemaVersion != 1 || journal.Transaction is null || !Regex.IsMatch(journal.Transaction, @"^[0-9a-f]{32}\z")
            || journal.BackupName != lane.BackupPrefix + journal.Transaction || journal.Phase is not ("staging" or "prepared" or "backedUp" or "committed"))
            throw new IOException("The interrupted-update record is unsafe. Keep it intact and contact the owner.");
        string target = Path.Combine(modules, lane.Folder);
        string recovery = RecoveryFolder(modules, false, lane);
        string stage = Path.Combine(recovery, lane.StageName);
        string backup = Path.Combine(recovery, journal.BackupName);
        SafeFiles.NoLinks(target);
        SafeFiles.NoLinks(stage);
        SafeFiles.NoLinks(backup);
        bool completed = Directory.Exists(target) && StateOwns(target, journal.Transaction);
        if (completed)
        {
            ValidateExistingTarget(target, lane, legacyRecovery: true);
            if (ManagedBuild(target, lane, legacyRecovery: true)?.Transaction != journal.Transaction)
                throw new IOException("The interrupted installation does not match its record. Keep all recovery files intact.");
        }
        if (!completed && !Directory.Exists(target) && Directory.Exists(backup))
        {
            ValidateExistingTarget(backup, lane, legacyRecovery: true);
            Directory.Move(backup, target);
        }
        else if (!completed && Directory.Exists(backup))
            throw new IOException("Both the installed module and recovery backup exist unexpectedly. Keep them intact and contact the owner.");
        else if (!completed && journal.TargetWasPresent && !Directory.Exists(target))
            throw new IOException("The previous module and its backup are missing. Keep all recovery files intact and contact the owner.");
        if (Directory.Exists(stage))
        {
            string owner = Path.Combine(stage, OwnerName);
            SafeFiles.NoLinks(owner);
            long ownerLength = File.Exists(owner) ? new FileInfo(owner).Length : -1;
            bool owned = ownerLength is > 0 and <= 100 && File.ReadAllText(owner) == journal.Transaction;
            // An interruption can leave the stage empty or leave only the newly created, unwritten owner file.
            bool incompleteOwner = journal.Phase == "staging" && ownerLength == 0;
            bool empty = !Directory.EnumerateFileSystemEntries(stage).Any(entry =>
                !incompleteOwner || !Path.GetFileName(entry).Equals(OwnerName, StringComparison.OrdinalIgnoreCase));
            if (!owned && !empty && !StateOwns(stage, journal.Transaction)) throw new IOException("The staging folder is not owned by this update. Keep it intact and contact the owner.");
            _ = SafeFiles.TreeFiles(stage);
            // Retain interrupted work outside game discovery for diagnosis. Never
            // recursively remove an ambiguous stage or sweep unrelated backups.
            string interrupted = Path.Combine(recovery, "Interrupted-" + journal.Transaction);
            SafeFiles.NoLinks(interrupted);
            Directory.Move(stage, interrupted);
        }
        File.Delete(path);
    }

    private static InstalledState? InstalledBuild(string folder)
    {
        string path = Path.Combine(folder, StateName);
        SafeFiles.NoLinks(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 8192) return null;
        try { return LauncherJson.DeserializeInstalledState(File.ReadAllText(path)); }
        catch (JsonFormatException) { return null; }
    }

    private static bool StateOwns(string folder, string transaction)
    {
        string path = Path.Combine(folder, StateName);
        SafeFiles.NoLinks(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 8192) return false;
        try { return LauncherJson.DeserializeInstalledState(File.ReadAllText(path))?.Transaction == transaction; }
        catch (JsonFormatException) { return false; }
    }

    private static string RecoveryFolder(string modules, bool create, ModuleSlot lane)
    {
        // Native discovers direct children of Modules, so neither a staged
        // descriptor nor a retained backup may live there.
        string gameRoot = Path.GetDirectoryName(modules) ?? throw new IOException("The game installation has no parent folder.");
        string recovery = Path.Combine(gameRoot, lane.RecoveryName);
        SafeFiles.NoLinks(recovery);
        if (File.Exists(recovery)) throw new IOException("The launcher recovery path is occupied by a file. Keep it intact and contact the owner.");
        if (create)
        {
            Directory.CreateDirectory(recovery);
            SafeFiles.NoLinks(recovery);
        }
        return recovery;
    }

    internal sealed record Journal(int SchemaVersion, string Transaction, string BackupName, string Phase, bool TargetWasPresent);
    internal sealed record InstalledState(int SchemaVersion, string Version, string SourceCommit, string BuildId, string Transaction);
    private sealed record PackageLocation(string Path, bool Temporary);
}
