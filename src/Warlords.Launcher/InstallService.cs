using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Warlords.Launcher;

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
    private const string StageName = ".StratLords.warlords-stage";
    private const string JournalName = ".StratLords.warlords-update.json";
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
                || first.Equals(InventoryName, StringComparison.OrdinalIgnoreCase))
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
    public static bool Recover(string gameRoot)
    {
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        // Checked first, so a running game is no reason to stop when nothing needs recovery.
        if (!File.Exists(Path.Combine(modules, JournalName))) return false;
        using IDisposable exclusive = AcquireLock(gameRoot);
        GameService.EnsureClosed();
        RecoverCore(modules);
        return true;
    }

    // Repair and incremental update both require verified content before reuse.
    public async Task<InstallResult> InstallAsync(string gameRoot, ChannelSource source, IProgress<OperationProgress> progress,
        CancellationToken cancellationToken, bool repair = false, Action? recheckSetup = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CatalogTrust.RequireInstall(source);
        ValidateRelease(source.Release);
        using IDisposable exclusive = AcquireLock(gameRoot);
        progress.Report(new("Making sure Bannerlord is closed", Step: "closed"));
        GameService.EnsureClosed();
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        RecoverCore(modules);
        string target = Path.Combine(modules, "StratLords");
        ValidateExistingTarget(target);
        string recovery = RecoveryFolder(modules, true);
        string stage = Path.Combine(recovery, StageName);
        SafeFiles.NoLinks(stage);
        if (Directory.Exists(stage) || File.Exists(stage)) throw new IOException("An unrecognized staging folder remains. Keep it intact and contact the owner.");
        string transaction = Guid.NewGuid().ToString("N");
        Journal journal = new(1, transaction, ".StratLords.warlords-backup-" + transaction, "staging", Directory.Exists(target));
        WriteJournal(modules, journal);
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
            WriteJournal(modules, journal with { Phase = "prepared" });
            cancellationToken.ThrowIfCancellationRequested();
            GameService.EnsureClosed();
            ValidateRelease(source.Release);
            // Steam may have changed either dependency while the package downloaded.
            recheckSetup?.Invoke();
            ValidateExistingTarget(target);
            if (journal.TargetWasPresent != Directory.Exists(target))
                throw new IOException("The previous installation changed during download. Check again.");
            CatalogTrust.RequireInstall(source);
            await VerifyStageAsync(stage, source.Release, installed, inventoryText, keepOptions ? oldOptions : null, progress, cancellationToken).ConfigureAwait(false);
            GameService.EnsureClosed();
            cancellationToken.ThrowIfCancellationRequested();
            CatalogTrust.RequireInstall(source);
            ValidateRelease(source.Release);
            string backup = Path.Combine(recovery, journal.BackupName);
            SafeFiles.NoLinks(backup);
            if (File.Exists(backup) || Directory.Exists(backup)) throw new IOException("The backup destination already exists. Nothing was replaced.");
            if (journal.TargetWasPresent)
            {
                progress.Report(new("Preparing to replace the old version", 0.98, Step: "backup"));
                await MoveWhenFreeAsync(target, backup, progress, "backup", cancellationToken).ConfigureAwait(false);
            }
            WriteJournal(modules, journal with { Phase = "backedUp" });
            progress.Report(new("Installing Warlords", 0.99, Step: "swap"));
            await MoveWhenFreeAsync(stage, target, progress, "swap", cancellationToken, () =>
            {
                CatalogTrust.RequireInstall(source);
                ValidateRelease(source.Release);
                if (InstalledBuild(stage) != installed)
                    throw new InvalidDataException("The installation records changed before activation.");
            }).ConfigureAwait(false);
            WriteJournal(modules, journal with { Phase = "committed" });
            // The prior module can contain user edits or other files. Keep that exact
            // directory outside module discovery, even after a successful swap.
            File.Delete(Path.Combine(modules, JournalName));
            progress.Report(new("Installed", 1));
            return new InstallResult(SafeFiles.Long(target), Directory.Exists(backup) ? SafeFiles.Long(backup) : null);
        }
        catch
        {
            // Recovery either restores the previous directory or recognizes the completed
            // verified swap. It never guesses about an unrelated or unowned folder.
            RecoverCore(modules);
            throw;
        }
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

    // Hash every signed payload file. Only user-owned settings are checked separately.
    // Drain all readers before recovery, activation, launch or release of the installer lock.
    private static async Task<ReleaseFile?> VerifyPayloadAsync(string root, ReleaseChannel release, bool preserveOptions,
        bool staged, IProgress<OperationProgress> progress, CancellationToken token)
    {
        var files = release.Files.Where(f => !preserveOptions ||
            !f.Path.Equals(OptionsPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        long total = files.Sum(f => f.Size), bytes = 0;
        int next = 0, completed = 0;
        ReleaseFile? failed = null;
        object gate = new();
        var clock = Stopwatch.StartNew();
        bool firstPartial = true;
        void Report()
        {
            double ratio = completed == files.Length ? 1 : Math.Min(0.99, (double)bytes / Math.Max(1, total));
            progress.Report(staged
                ? new($"Verifying staged files ({completed} / {files.Length})", StageReady + (HashesReady - StageReady) * ratio, bytes, total, "verify")
                : new($"Checking your files ({completed} / {files.Length})", ratio, bytes, total, "verify"));
            clock.Restart();
        }

        token.ThrowIfCancellationRequested();
        Report();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Worker()
        {
            byte[] buffer = new byte[131072];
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
                    bool valid = await SafeFiles.MatchesAsync(SafeFiles.Under(root, file.Path), file.Size,
                        file.Sha256, stop.Token, buffer, OnRead).ConfigureAwait(false);
                    lock (gate)
                    {
                        if (stop.IsCancellationRequested || failed != null) return;
                        if (!valid) failed = file;
                        else if (++completed == files.Length || clock.ElapsedMilliseconds >= 120) Report();
                    }
                    if (!valid) { stop.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch { stop.Cancel(); throw; }
        }

        int concurrency = Math.Min(files.Length, Math.Min(Environment.ProcessorCount, 4));
        var workers = new Task[concurrency];
        for (int n = 0; n < workers.Length; n++) workers[n] = Task.Run(Worker);
        await Task.WhenAll(workers).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (failed == null && (completed != files.Length || bytes != total))
            throw new InvalidDataException("File verification did not finish.");
        return failed;
    }

    private static async Task VerifyStageAsync(string stage, ReleaseChannel release, InstalledState expectedState,
        string inventory, string? previousOptions, IProgress<OperationProgress> progress, CancellationToken token)
    {
        ValidateDescriptor(stage, release);
        string inventoryPath = SafeFiles.Under(stage, InventoryName);
        if (InstalledBuild(stage) != expectedState || new FileInfo(inventoryPath).Length > MaximumInventory
            || File.ReadAllText(inventoryPath) != inventory)
            throw new InvalidDataException("The staged installation records have changed.");
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StateName, InventoryName };
        foreach (var file in release.Files) expected.Add(file.Path);
        var failed = await VerifyPayloadAsync(stage, release, previousOptions != null, true, progress, token).ConfigureAwait(false);
        if (failed != null) throw new InvalidDataException("The staged file failed verification: " + failed.Path);
        token.ThrowIfCancellationRequested();
        progress.Report(new("Checking staged folder and settings", HashesReady, Step: "inventory"));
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
    private static async Task MoveWhenFreeAsync(string from, string to, IProgress<OperationProgress> progress, string step, CancellationToken cancellationToken, Action? beforeMove = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GameService.EnsureClosed();
            SafeFiles.NoLinks(from);
            SafeFiles.NoLinks(to);
            beforeMove?.Invoke();
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 60 && Directory.Exists(from) && !Directory.Exists(to))
            {
                if (attempt == 1)
                {
                    App.Log("Windows is still using the files, so the launcher waits and tries again: " + ex.Message);
                    progress.Report(new("Waiting for Windows to finish with the files", 0.99, Step: step));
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
        bool valid = await VerifyCoreAsync(gameRoot, release, progress, cancellationToken, fullCheck).ConfigureAwait(false);
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        return valid;
    }

    public async Task<bool> VerifyAndRunAsync(string gameRoot, ReleaseChannel release, IProgress<OperationProgress> progress, CancellationToken cancellationToken, Action whenValid)
    {
        if (whenValid is null) throw new ArgumentNullException(nameof(whenValid));
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        using IDisposable exclusive = AcquireLock(gameRoot);
        if (!await VerifyCoreAsync(gameRoot, release, progress, cancellationToken, false).ConfigureAwait(false)) return false;
        cancellationToken.ThrowIfCancellationRequested();
        CatalogTrust.Require(release, gameRoot);
        ValidateRelease(release);
        whenValid();
        return true;
    }

    internal static bool MatchesInstalledBuild(string gameRoot, ReleaseChannel release) =>
        MatchingBuild(gameRoot, release) != null;

    internal static string InstalledTransaction(string gameRoot, ReleaseChannel release) =>
        MatchingBuild(gameRoot, release)?.Transaction ?? throw new InvalidDataException("The installed build does not match the catalog.");

    private static InstalledState? MatchingBuild(string gameRoot, ReleaseChannel release)
    {
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        SafeFiles.NoLinks(Path.Combine(modules, JournalName));
        if (File.Exists(Path.Combine(modules, JournalName))) return null;
        var state = ManagedBuild(Path.Combine(modules, "StratLords"));
        return state != null && state.Version == release.Version && state.SourceCommit == release.SourceCommit && state.BuildId == release.BuildId ? state : null;
    }

    // File metadata never substitutes for a digest. fullCheck also permits a manual verification of an unmanaged copy.
    private static async Task<bool> VerifyCoreAsync(string gameRoot, ReleaseChannel release, IProgress<OperationProgress> progress, CancellationToken cancellationToken, bool fullCheck)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GameService.EnsureClosed();
        string modules = SafeFiles.Extended(SafeFiles.Modules(gameRoot));
        SafeFiles.NoLinks(Path.Combine(modules, JournalName));
        if (File.Exists(Path.Combine(modules, JournalName))) throw new IOException("An interrupted update needs recovery. Choose Check again.");
        string target = Path.Combine(modules, "StratLords");
        if (!Directory.Exists(target)) return false;
        ValidateExistingTarget(target);
        Dictionary<string, ReleaseFile> expected = release.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        HashSet<string> actual = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in SafeFiles.TreeFiles(target))
        {
            string relative = SafeFiles.RelativeTo(target, path).Replace('\\', '/');
            if (!actual.Add(relative)) return false;
            if (relative.Equals(StateName, StringComparison.OrdinalIgnoreCase) || relative.Equals(OptionsPath, StringComparison.OrdinalIgnoreCase)
                || relative.Equals(InventoryName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!expected.ContainsKey(relative)) return false;
        }
        // An install of another build needs the update anyway, so reading every file first only wastes time.
        InstalledState? installed = InstalledBuild(target);
        string optionsPath = SafeFiles.Under(target, OptionsPath);
        if (File.Exists(optionsPath) && new FileInfo(optionsPath).Length > MaximumOptions)
            throw new InvalidDataException("The settings file exceeds its size limit.");
        if (installed != null && (installed.SourceCommit != release.SourceCommit || installed.BuildId != release.BuildId
            || installed.Version != release.Version)) return false;
        if (!fullCheck && ManagedBuild(target) == null) return false;
        if (await VerifyPayloadAsync(target, release, true, false, progress, cancellationToken).ConfigureAwait(false) != null)
            return false;
        ValidateDescriptor(target, release);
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

    private static void ValidateExistingTarget(string target)
    {
        SafeFiles.NoLinks(target);
        if (File.Exists(target)) throw new IOException("Modules/StratLords is a file, not a managed module folder.");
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
        string descriptor = Path.Combine(target, "SubModule.xml");
        if (!File.Exists(descriptor) || SafeFiles.ReadXml(descriptor).Root?.Element("Id")?.Attribute("value")?.Value != Profile.ModuleId)
            throw new IOException("Modules/StratLords contains unrecognized files. Keep it intact and choose the real game installation.");
    }

    private static void ValidateDescriptor(string root, ReleaseChannel release)
    {
        XElement? module = SafeFiles.ReadXml(Path.Combine(root, "SubModule.xml")).Root;
        if (module?.Name != "Module" || module.Elements("Id").Count() != 1 || module.Element("Id")?.Attribute("value")?.Value != Profile.ModuleId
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

    // An update keeps the installed files that did not change and downloads only the changed ones,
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
            string installed = SafeFiles.Under(target, file.Path);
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
            if (name == "StratLords/") continue;
            if (!name.StartsWith("StratLords/", StringComparison.Ordinal)) throw new InvalidDataException("The ZIP must contain only the StratLords module folder.");
            string member = name.Substring("StratLords/".Length);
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
            await ExtractAsync(download.Path, stage, files, allowOtherMembers, progress, cancellationToken).ConfigureAwait(false);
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
        IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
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
            if (full == "StratLords/") continue;
            if (!full.StartsWith("StratLords/", StringComparison.Ordinal)) throw new InvalidDataException("The ZIP must contain only the StratLords module folder.");
            string relative = full.Substring("StratLords/".Length);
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

    private static void WriteJournal(string modules, Journal journal)
    {
        string path = Path.Combine(modules, JournalName);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        SafeFiles.NoLinks(path);
        SafeFiles.NoLinks(temporary);
        WriteNewText(temporary, LauncherJson.SerializeJournal(journal), 8192);
        SafeFiles.MoveReplacing(temporary, path);
    }

    private static void RecoverCore(string modules)
    {
        string path = Path.Combine(modules, JournalName);
        SafeFiles.NoLinks(path);
        if (!File.Exists(path)) return;
        if (new FileInfo(path).Length > 8192) throw new IOException("The interrupted-update record is unrecognized. Keep all recovery folders intact.");
        Journal journal = LauncherJson.DeserializeJournal(File.ReadAllText(path))
            ?? throw new IOException("The interrupted-update record is empty.");
        if (journal.SchemaVersion != 1 || journal.Transaction is null || !Regex.IsMatch(journal.Transaction, @"^[0-9a-f]{32}\z")
            || journal.BackupName != ".StratLords.warlords-backup-" + journal.Transaction || journal.Phase is not ("staging" or "prepared" or "backedUp" or "committed"))
            throw new IOException("The interrupted-update record is unsafe. Keep it intact and contact the owner.");
        string target = Path.Combine(modules, "StratLords");
        string recovery = RecoveryFolder(modules, false);
        string stage = Path.Combine(recovery, StageName);
        string backup = Path.Combine(recovery, journal.BackupName);
        SafeFiles.NoLinks(target);
        SafeFiles.NoLinks(stage);
        SafeFiles.NoLinks(backup);
        bool completed = Directory.Exists(target) && StateOwns(target, journal.Transaction);
        if (completed)
        {
            ValidateExistingTarget(target);
            if (ManagedBuild(target)?.Transaction != journal.Transaction)
                throw new IOException("The interrupted installation does not match its record. Keep all recovery files intact.");
        }
        if (!completed && !Directory.Exists(target) && Directory.Exists(backup))
        {
            ValidateExistingTarget(backup);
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

    private static string RecoveryFolder(string modules, bool create)
    {
        // Native discovers direct children of Modules, so neither a staged
        // descriptor nor a retained backup may live there.
        string gameRoot = Path.GetDirectoryName(modules) ?? throw new IOException("The game installation has no parent folder.");
        string recovery = Path.Combine(gameRoot, ".warlords-recovery");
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
