using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Warlords.Launcher;

/// <summary>Discovers the Steam game and inspects only the profile this launcher manages.</summary>
public sealed class GameService
{
    private const string SteamAppId = "261550";
    private const string LegacyWarlordsWorkshopId = "3716004111";
    internal const string WorkshopMainGuidance = "To play DEV, unsubscribe from Warlords (3716004111) in Steam Workshop. Keep Armory. Wait for Steam to finish, then choose Check again. You can also switch to Main.";
    private const string ArmoryId = "MBWarlords.Armory";
    private const string ArmoryItem = "3712562953";
    public ArmorySelection? ArmoryChoice { get; set; }
    // Allows an unavailable catalog to show the selected installation. A signed
    // release always determines the slot for checks that can lead to Play.
    internal bool SelectedDev { get; set; }
    private static bool WarlordsId(string id) =>
        id.Equals(Profile.ModuleId, StringComparison.OrdinalIgnoreCase)
        || id.Equals(ModuleSlot.Dev.ModuleId, StringComparison.OrdinalIgnoreCase);
    private const int MaximumFolders = 2048;
    private static readonly Regex VdfPath = new("\\\"path\\\"\\s*\\\"(?<value>(?:\\\\.|[^\\\"])*)\\\"", RegexOptions.CultureInvariant);
    private static readonly Regex InstallDirectory = new("\\\"installdir\\\"\\s*\\\"(?<value>(?:\\\\.|[^\\\"])*)\\\"", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public string? Discover()
    {
        string? root = RegisteredSteamGameRoot(SteamLibraries());
        return root is not null && IsGameRoot(root) ? root : null;
    }

    public GameInspection Inspect(string gameRoot, ReleaseChannel? release) =>
        Inspect(gameRoot, release, SteamLibraries());

    internal GameInspection Inspect(string gameRoot, ReleaseChannel? release, IEnumerable<string> libraries)
    {
        var slot = release == null ? ModuleSlot.FromDev(SelectedDev) : ModuleSlot.For(release);
        var other = slot.Other;
        if (release != null && !ReleaseChannel.ValidArmory(release.RequiredArmoryVersion))
            release = null;
        var messages = new List<string>();
        string root;
        try
        {
            root = Net48.TrimEndingSeparator(Path.GetFullPath(gameRoot.Trim()));
            SafeFiles.RequireLocalDrive(root);
            if (!IsGameRoot(root))
                return new GameInspection(root, null, false, [MissingGameFile(root) is { } missing
                    ? "Bannerlord is not in this folder. Missing: " + missing + ". Pick the folder Steam shows under Manage > Browse local files."
                    : "Select the Bannerlord game folder containing Modules and bin/Win64_Shipping_Client."]);
            AssertNotLink(root);
            AssertNotLink(Path.Combine(root, "Modules"));
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return new GameInspection(gameRoot, null, false, ["Cannot read the selected game folder: " + ex.Message]);
        }

        var inventory = new Dictionary<string, List<ModuleDescriptor>>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string localModules = Path.Combine(root, "Modules");
        string selectedFolder = Path.Combine(localModules, slot.Folder);
        string otherFolder = Path.Combine(localModules, other.Folder);
        string? conflict = null;
        bool ready = true;
        bool changingVersion = false;
        string? native = null, installedGame = null, recommended = null;
        string[] additional = [];
        bool mismatch = false;
        bool inventoryReadable = true;
        bool workshopMain = false;
        foreach (string container in ModuleContainers(root, libraries))
        {
            try
            {
                AssertNotLink(container);
                int count = 0;
                foreach (string folder in Directory.EnumerateDirectories(container))
                {
                    if (++count > MaximumFolders)
                    {
                        messages.Add("There are too many module folders to inspect safely. Remove unused module copies before playing.");
                        ready = false;
                        inventoryReadable = false;
                        break;
                    }
                    bool selected = folder.Equals(selectedFolder, StringComparison.OrdinalIgnoreCase);
                    bool opposite = folder.Equals(otherFolder, StringComparison.OrdinalIgnoreCase);
                    string descriptor = Path.Combine(folder, "SubModule.xml");
                    string parked = Path.Combine(folder, ModuleSlot.Parked);
                    bool visible = File.Exists(descriptor);
                    if (!visible && !(selected && File.Exists(parked))) continue;
                    if (!folders.Add(Path.GetFullPath(folder))) continue;
                    bool legacyItem = Path.GetFileName(folder) == LegacyWarlordsWorkshopId
                        && !container.Equals(localModules, StringComparison.OrdinalIgnoreCase);
                    // Count even an unreadable published descriptor at this item ID.
                    // Distinct DEV cannot establish which modules Steam will enable.
                    if (legacyItem && visible) workshopMain = true;
                    try
                    {
                        AssertNotLink(folder);
                        if (selected || opposite)
                        {
                            if (visible && (File.Exists(parked) || Directory.Exists(parked)))
                            {
                                conflict = $"Both active and inactive descriptors exist in {Path.GetFileName(folder)}. Keep both files and contact support.";
                                continue;
                            }
                            if (!visible)
                            {
                                if (!InstallService.IsManagedInstallation(root, slot.IsDev))
                                {
                                    conflict = $"Cannot identify the inactive installation in {slot.Folder}. Keep its files and contact support.";
                                    continue;
                                }
                                descriptor = parked;
                            }
                        }
                        AssertNotLink(descriptor);
                        ModuleDescriptor module = ReadModule(descriptor);
                        if (opposite)
                        {
                            // Ignore only the other launcher-owned module at its exact path.
                            // This permits the first install and pre-switch inspection.
                            if (other.Accepts(module.Id, module.Version)
                                && InstallService.IsManagedInstallation(root, other.IsDev)) continue;
                            conflict = $"Check the existing copy in {other.Folder}. Only a launcher-managed copy can be switched off safely.";
                            continue;
                        }
                        if (selected && !slot.Accepts(module.Id, module.Version))
                        {
                            conflict = $"The module in {slot.Folder} belongs to a different installation. Check its files before continuing.";
                            continue;
                        }
                        // Physical Main and legacy DEV use the same ID as Workshop.
                        // Defer the separate-ID conflict check until all libraries
                        // have been inspected, regardless of enumeration order.
                        if (legacyItem && module.Id.Equals(Profile.ModuleId, StringComparison.OrdinalIgnoreCase))
                            continue;
                        // Count both Warlords identities toward duplicate detection.
                        string key = WarlordsId(module.Id) ? Profile.ModuleId : module.Id;
                        if (!Profile.Modules.Contains(key, StringComparer.OrdinalIgnoreCase)) continue;
                        if (!inventory.TryGetValue(key, out List<ModuleDescriptor>? modules))
                        {
                            modules = [];
                            inventory.Add(key, modules);
                        }
                        modules.Add(module);
                    }
                    catch (Exception ex) when (IsDescriptorError(ex))
                    {
                        string folderName = Path.GetFileName(folder);
                        if (opposite)
                        {
                            conflict = $"Cannot check the other module in {other.Folder}. Keep its files intact and check its SubModule.xml before switching.";
                            continue;
                        }
                        bool requiredFolder = folderName.Equals("Native", StringComparison.OrdinalIgnoreCase)
                            || folderName.Equals("Multiplayer", StringComparison.OrdinalIgnoreCase)
                            || selected
                            || folderName.Equals(ArmoryItem, StringComparison.OrdinalIgnoreCase);
                        if (requiredFolder)
                        {
                            messages.Add($"Cannot read {folderName}/SubModule.xml: {ex.Message}");
                            ready = false;
                        }
                    }
                }
            }
            catch (Exception ex) when (IsPathError(ex))
            {
                messages.Add("Cannot inspect module library " + container + ": " + ex.Message);
                ready = false;
                inventoryReadable = false;
            }
        }

        string? installedVersion = null, installedModuleId = null;
        var moduleReady = new Dictionary<string, bool>(StringComparer.Ordinal);
        var gameMessages = new List<string>();
        var armoryMessages = new List<string>();
        ArmoryCopy[] copies = [];
        ArmorySelection? candidate = null;
        var saved = ArmoryChoice;
        if (!root.Equals(saved?.GameRoot, StringComparison.OrdinalIgnoreCase)) saved = null;
        var warlordsMessages = new List<string>();
        bool warlordsNeedsManualAttention = false;
        foreach (string id in Profile.Modules)
        {
            moduleReady[id] = false;
            var requirementMessages = id == Profile.ModuleId ? warlordsMessages : id == ArmoryId ? armoryMessages : gameMessages;
            int before = messages.Count;
            void Issue(string message)
            {
                messages.Add(message);
                requirementMessages.Add(message);
                ready = false;
            }
            if (id == Profile.ModuleId && conflict != null)
            {
                warlordsNeedsManualAttention = true;
                Issue(conflict);
                continue;
            }
            if (!inventory.TryGetValue(id, out List<ModuleDescriptor>? matches) || matches.Count == 0)
            {
                Issue(id == Profile.ModuleId
                    ? slot.IsDev ? "Warlords DEV is not installed. Choose Install Warlords DEV to get started."
                        : "Warlords is not installed. Choose Install Warlords to get started."
                    : id == ArmoryId
                        ? "Subscribe to Warlords Armory in Steam Workshop and let Steam finish its download."
                        : $"{id} is missing. Verify Bannerlord's files in Steam.");
                continue;
            }
            if (release is null && id == ArmoryId)
            {
                Issue("Check for updates to confirm the required Armory version.");
                continue;
            }
            if (id == ArmoryId && (matches.Count > 1 || saved != null))
            {
                // Steam launches by app ID. Only allow confirmation of its own library's
                // Workshop item, never mask a local override or a different item.
                string? apps = Directory.GetParent(root)?.Parent?.FullName;
                string? expectedFile = apps == null ? null : Path.Combine(apps, "workshop", "content", SteamAppId, ArmoryItem, "SubModule.xml");
                bool IsLocal(ModuleDescriptor m) => Path.GetDirectoryName(m.Folder).Equals(localModules, StringComparison.OrdinalIgnoreCase);
                bool registered = root.Equals(RegisteredSteamGameRoot(libraries), StringComparison.OrdinalIgnoreCase);
                bool workshopOnly = matches.All(m => Path.GetFileName(m.Folder) == ArmoryItem && !IsLocal(m));
                var active = matches.FirstOrDefault(m => m.File.Equals(expectedFile, StringComparison.OrdinalIgnoreCase));
                bool eligible = matches.Count > 1 && registered && inventoryReadable && workshopOnly
                    && active is { Id: ArmoryId } && active.Version == release!.RequiredArmoryVersion;
                copies = matches.Select(m => new ArmoryCopy(m.Folder, m.Version,
                    m == active ? "Bannerlord library" : IsLocal(m) ? "Local Modules folder" : "Other Workshop folder", eligible && m == active))
                    .OrderByDescending(c => c.CanConfirm).ThenBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).ToArray();
                if (matches.Count == 1)
                {
                    // Never silently fall back to the stale library if the confirmed item disappears.
                    if (active == null || !active.Folder.Equals(saved?.Folder, StringComparison.OrdinalIgnoreCase))
                    {
                        Issue("Your confirmed Armory copy is missing. Restore it in Steam or forget your choice to check the remaining copy.");
                        continue;
                    }
                }
                else
                {
                    if (eligible)
                        candidate = new(root, active!.Folder, LauncherJson.SerializeArmoryInventory(copies));
                    if (candidate == null || saved != candidate)
                    {
                        Issue(eligible ? "Multiple copies found. Confirm the one in your Bannerlord library below."
                            : !workshopOnly ? "Move extra local copies outside Modules or resolve duplicate subscriptions in Steam."
                            : !registered ? "Check which Bannerlord installation Steam has registered under Manage → Browse local files."
                            : !inventoryReadable ? "Finish checking the game folders first."
                            : $"Steam needs Armory {release!.RequiredArmoryVersion} in Bannerlord’s library. Check Steam downloads and storage.");
                        continue;
                    }
                    matches = [active!];
                }
            }
            if (matches.Count != 1)
            {
                Issue($"More than one installed copy uses {id}. Keep one copy for this profile; the launcher will not delete Workshop content.");
                if (id == Profile.ModuleId) warlordsNeedsManualAttention = true;
                continue;
            }
            ModuleDescriptor module = matches[0];
            if (id == Profile.ModuleId ? !slot.Accepts(module.Id, module.Version) : !module.Id.Equals(id, StringComparison.Ordinal))
            {
                Issue($"{id} has an unexpected module identity. Repair or reinstall its official package.");
            }
            if (id is "Native" or "Multiplayer")
            {
                if (!module.Folder.Equals(Path.Combine(localModules, id), StringComparison.OrdinalIgnoreCase))
                    Issue($"{id} is outside the expected game folder. Verify Bannerlord's files in Steam.");
                if (id == "Native" && ReleaseChannel.ValidGame(module.Version)) native = module.Version;
                if (id == "Multiplayer" && module.Version == native) installedGame = native;
            }
            if (id == ArmoryId && module.Version != release!.RequiredArmoryVersion)
                Issue($"{id}: found {module.Version}; requires exactly {release.RequiredArmoryVersion}.");
            if (id == Profile.ModuleId)
            {
                installedVersion = module.Version;
                installedModuleId = module.Id;
                if (!Path.GetFullPath(module.Folder).Equals(selectedFolder, StringComparison.OrdinalIgnoreCase))
                {
                    Issue("An existing Warlords copy is outside the launcher's folder. Remove that copy before installing with this launcher; Workshop content is never removed automatically.");
                    warlordsNeedsManualAttention = true;
                }
                if (!module.IsMultiplayer)
                {
                    Issue("The Warlords module descriptor does not declare a multiplayer module. Repair this installation.");
                }
                // The installed descriptor is part of the verified package. It moves
                // atomically with the mod on install, recovery and rollback.
                if (!module.Dependencies.TryGetValue("Native", out var game)
                    || !module.Dependencies.TryGetValue("Multiplayer", out var multiplayer))
                    Issue("Warlords must declare Native and Multiplayer dependencies. Repair this installation.");
                else if (game == multiplayer && ReleaseChannel.ValidGame(game))
                {
                    recommended = game;
                    additional = module.AdditionalGameVersions();
                    mismatch = installedGame != null && installedGame != game && !additional.Contains(installedGame);
                }
                if (release is null) continue;
                if (!module.Dependencies.TryGetValue(ArmoryId, out var armory) || !ReleaseChannel.ValidArmory(armory))
                    Issue("Repair the Warlords Armory dependency.");
                else if (armory != release.RequiredArmoryVersion)
                {
                    changingVersion = ready;
                    Issue($"Update Warlords for Armory {release.RequiredArmoryVersion}.");
                }
            }
            moduleReady[id] = messages.Count == before;
        }
        bool workshopConflict = slot.IsDev && installedModuleId == slot.ModuleId && workshopMain;
        if (workshopConflict)
        {
            messages.Add(WorkshopMainGuidance);
            warlordsMessages.Add(WorkshopMainGuidance);
        }
        else if (ready)
            messages.Add("Game and required modules found. In Bannerlord, select the Multiplayer tab and the four modules shown below.");
        return new GameInspection(root, installedVersion, ready && !workshopConflict, messages)
        {
            WorkshopMainConflict = workshopConflict,
            InstalledModuleId = installedModuleId,
            InstalledGameVersion = installedGame,
            RecommendedGameVersion = recommended,
            AdditionalGameVersions = additional,
            GameVersionMismatch = mismatch,
            GameFound = true,
            CanUpdate = ready || changingVersion,
            GameReady = inventoryReadable && moduleReady["Native"] && moduleReady["Multiplayer"],
            ArmoryReady = inventoryReadable && moduleReady[ArmoryId],
            ArmoryDetected = inventory.ContainsKey(ArmoryId),
            ArmoryCopies = copies,
            ArmoryCandidate = candidate,
            WarlordsNeedsManualAttention = warlordsNeedsManualAttention,
            GameMessages = gameMessages,
            ArmoryMessages = armoryMessages,
            WarlordsMessages = warlordsMessages
        };
    }

    internal static void RequirePlayable(GameInspection inspection)
    {
        if (inspection.WorkshopMainConflict)
            throw new InvalidOperationException(WorkshopMainGuidance);
        if (!inspection.CanPlay)
            throw new InvalidOperationException(string.Join(Environment.NewLine, inspection.Messages));
    }

    // Called by InstallService's verified-launch callback while it owns the same installation lock.
    internal void PlayUnderLock(string gameRoot, ReleaseChannel release)
    {
        EnsureClosed();
        // Inspection can also read a parked descriptor. A launch requires the
        // selected module to be the only visible launcher-managed installation.
        InstallService.RequireActive(gameRoot, release);
        RequirePlayable(Inspect(gameRoot, release));
        string root = Net48.TrimEndingSeparator(Path.GetFullPath(gameRoot));
        if (!root.Equals(RegisteredSteamGameRoot(SteamLibraries()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Steam could not confirm this Bannerlord folder. In Steam, open Bannerlord's Manage > Browse local files, then select that folder in Warlords. If Steam has two copies registered, resolve the duplicate first.");
        EnsureClosed();
        InstallService.RequireActive(gameRoot, release);
        // Shell activation can reuse an existing Steam process and legitimately return null.
        string uri = "steam://rungameid/" + SteamAppId;
        if (WineSteam.Active && Registry.GetValue(@"HKEY_CLASSES_ROOT\steam\shell\open\command", "", null) == null)
        {
            // Native Steam handles the URI on the host, outside this Wine prefix.
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "winebrowser.exe"), uri)
                {
                    UseShellExecute = false
                });
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new InvalidOperationException("Wine could not open Steam. Start Bannerlord from Linux Steam and select Multiplayer.", ex);
            }
            return;
        }
        Process.Start(new ProcessStartInfo(uri)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.Combine(root, "bin", "Win64_Shipping_Client")
        });
    }

    public static void EnsureClosed()
    {
        var running = new List<string>();
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    string name = process.ProcessName;
                    if (name.StartsWith("Bannerlord", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("TaleWorlds.MountAndBlade.Launcher", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("TaleWorlds.MountAndBlade.SteamWorkshop", StringComparison.OrdinalIgnoreCase))
                        running.Add(name);
                }
                catch (InvalidOperationException) { /* A process that exited is already closed. */ }
            }
        }
        if (running.Count > 0)
            throw new InvalidOperationException("Close Bannerlord and its game launcher before continuing (" + string.Join(", ", running.Distinct()) + ").");
    }

    private static bool IsGameRoot(string root)
    {
        return Directory.Exists(Path.Combine(root, "Modules"))
            && File.Exists(Path.Combine(root, "bin", "Win64_Shipping_Client", "Bannerlord.exe"))
            && File.Exists(Path.Combine(root, "bin", "Win64_Shipping_Client", "TaleWorlds.MountAndBlade.Launcher.exe"));
    }

    // Names the first part IsGameRoot did not find, so the player knows why the folder was refused.
    private static string? MissingGameFile(string root)
    {
        if (!Directory.Exists(Path.Combine(root, "Modules"))) return "Modules";
        foreach (var name in new[] { "Bannerlord.exe", "TaleWorlds.MountAndBlade.Launcher.exe" })
            if (!File.Exists(Path.Combine(root, "bin", "Win64_Shipping_Client", name))) return @"bin\Win64_Shipping_Client\" + name;
        return null;
    }

    private static IEnumerable<string> ModuleContainers(string gameRoot, IEnumerable<string> libraries)
    {
        var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(gameRoot, "Modules") };
        foreach (string library in libraries)
        {
            string workshop = Path.Combine(library, "steamapps", "workshop", "content", SteamAppId);
            if (Directory.Exists(workshop)) containers.Add(workshop);
        }
        DirectoryInfo? common = Directory.GetParent(gameRoot);
        if (common?.Name.Equals("common", StringComparison.OrdinalIgnoreCase) == true && common.Parent != null)
        {
            string workshop = Path.Combine(common.Parent.FullName, "workshop", "content", SteamAppId);
            if (Directory.Exists(workshop)) containers.Add(workshop);
        }
        return containers;
    }

    private static string? RegisteredSteamGameRoot(IEnumerable<string> libraries)
    {
        string[] roots = SteamGameRoots(libraries).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        // The Steam URI selects the game by App ID, without a folder argument.
        return roots.Length == 1 ? roots[0] : null;
    }

    private static IEnumerable<string> SteamGameRoots(IEnumerable<string> libraries)
    {
        foreach (string library in libraries)
        {
            string manifest = Path.Combine(library, "steamapps", "appmanifest_" + SteamAppId + ".acf");
            string root;
            try
            {
                if (!File.Exists(manifest) || new FileInfo(manifest).Length > 1024 * 1024) continue;
                Match match = InstallDirectory.Match(File.ReadAllText(manifest));
                if (!match.Success) continue;
                string installName = UnescapeVdf(match.Groups["value"].Value);
                if (string.IsNullOrWhiteSpace(installName) || installName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || installName is "." or "..") continue;
                root = Path.GetFullPath(Path.Combine(library, "steamapps", "common", installName));
            }
            catch (Exception ex) when (IsPathError(ex)) { continue; }
            yield return root;
        }
    }

    private static IEnumerable<string> SteamLibraries()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((RegistryKey hive, string keyName, string valueName) in new[]
        {
            (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
        })
        {
            try
            {
                using RegistryKey? key = hive.OpenSubKey(keyName);
                if (key?.GetValue(valueName) is string path && Directory.Exists(WineSteam.ToDosPath(path)))
                    roots.Add(WineSteam.Normalize(Path.GetFullPath(WineSteam.ToDosPath(path))));
            }
            catch (Exception ex) when (IsPathError(ex) || ex is System.Security.SecurityException) { }
        }
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        if (Directory.Exists(fallback)) roots.Add(fallback);
        foreach (string candidate in WineSteam.SteamRoots())
            if (Directory.Exists(candidate)) roots.Add(WineSteam.Normalize(Path.GetFullPath(candidate)));
        var libraries = new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots)
        {
            string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            try
            {
                if (!File.Exists(vdf) || new FileInfo(vdf).Length > 4 * 1024 * 1024) continue;
                foreach (Match match in VdfPath.Matches(File.ReadAllText(vdf)).Cast<Match>().Take(32))
                {
                    string path = WineSteam.ToDosPath(UnescapeVdf(match.Groups["value"].Value));
                    if (Net48.IsPathFullyQualified(path) && Directory.Exists(path)) libraries.Add(WineSteam.Normalize(Path.GetFullPath(path)));
                }
            }
            catch (Exception ex) when (IsPathError(ex)) { }
        }
        return libraries;
    }

    private static string UnescapeVdf(string value) => value.Replace("\\\\", "\\").Replace("\\\"", "\"");

    private static ModuleDescriptor ReadModule(string path)
    {
        using XmlReader reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 2 * 1024 * 1024
        });
        XElement root = XDocument.Load(reader).Root ?? throw new InvalidDataException("Missing XML root.");
        if (root.Name != "Module") throw new InvalidDataException("Expected a Module descriptor.");
        string id = (string?)root.Element("Id")?.Attribute("value") ?? "";
        string version = (string?)root.Element("Version")?.Attribute("value") ?? "";
        bool gameModule = id is "Native" or "Multiplayer";
        if (gameModule && root.Elements("Version").Count() != 1) version = "";
        if (string.IsNullOrWhiteSpace(id) || (!gameModule && string.IsNullOrWhiteSpace(version)))
            throw new InvalidDataException("Missing module Id or Version.");
        bool warlords = WarlordsId(id);
        if ((warlords || Profile.Modules.Contains(id, StringComparer.OrdinalIgnoreCase))
            && (root.Elements("Id").Count() != 1 || (!gameModule && root.Elements("Version").Count() != 1)))
            throw new InvalidDataException("Duplicate module Id or Version.");
        if (warlords && root.Elements("DependedModules").Count() > 1)
            throw new InvalidDataException("Duplicate dependency list.");
        var dependencies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement element in root.Element("DependedModules")?.Elements("DependedModule") ?? [])
        {
            string dependency = (string?)element.Attribute("Id") ?? "";
            string required = (string?)element.Attribute("DependentVersion") ?? "";
            if (warlords && !string.Equals((string?)element.Attribute("Optional"), "false", StringComparison.OrdinalIgnoreCase))
            {
                if (dependency is "Native" or "Multiplayer" or ArmoryId)
                    throw new InvalidDataException("Expected a mandatory dependency: " + dependency);
                required = "";
            }
            if (!dependencies.TryAdd(dependency, required)) throw new InvalidDataException("Duplicate dependency declaration.");
        }
        bool multiplayer = (string?)root.Element("ModuleCategory")?.Attribute("value") == "Multiplayer"
            || string.Equals((string?)root.Element("MultiplayerModule")?.Attribute("value"), "true", StringComparison.OrdinalIgnoreCase);
        return new ModuleDescriptor(id, version, path, multiplayer, dependencies)
        {
            SupportNote = warlords ? root.Nodes().OfType<XComment>()
                .Select(note => note.Value.Trim()).FirstOrDefault(note => note.StartsWith(ModuleDescriptor.SupportPrefix, StringComparison.Ordinal)) : null
        };
    }

    private static void AssertNotLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked module folders and files are not supported: " + path);
    }

    private static bool IsPathError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
    private static bool IsDescriptorError(Exception ex) => IsPathError(ex) || ex is XmlException or InvalidDataException;
    private sealed record ModuleDescriptor(string Id, string Version, string File, bool IsMultiplayer, Dictionary<string, string> Dependencies)
    {
        public const string SupportPrefix = "supportedGameVersions:";
        public string? SupportNote { get; init; }
        public string[] AdditionalGameVersions()
        {
            if (SupportNote is { Length: <= 512 })
                return SupportNote.Substring(SupportPrefix.Length).Split(',').Select(item => item.Trim())
                    .Where(ReleaseChannel.ValidGame).Distinct().ToArray();
            if (Version.TrimStart('v') != "2.0.5") return [];
            try
            {
                using var stream = System.IO.File.OpenRead(File);
                if (stream.Length != 7214) return [];
                using var hash = System.Security.Cryptography.SHA256.Create();
                if (Net48.ToHex(hash.ComputeHash(stream)).Equals(ReleaseChannel.Workshop205Hash, StringComparison.OrdinalIgnoreCase))
                    return [ReleaseChannel.Workshop205Extra];
            }
            catch (Exception ex) when (IsPathError(ex) || ex is System.Security.Cryptography.CryptographicException)
            { /* Optional compatibility evidence must not block play. */ }
            return [];
        }
        public string Folder => Path.GetDirectoryName(File);
    }
}
