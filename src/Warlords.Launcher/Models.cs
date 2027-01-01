using System;
using System.Collections.Generic;
using System.Globalization;

namespace Warlords.Launcher;

public static class Profile
{
    public const string LauncherVersion = "0.5.27";
    public const string DefaultChannelUrl = "https://raw.githubusercontent.com/extelonlabs/warlords-launcher/StratLords/channel.json";
    // Launcher self-update: a manifest signed by the owner's offline key. Only this
    // pinned public key is trusted; it never comes from the feed.
    public const string LauncherUpdateUrl = "https://raw.githubusercontent.com/extelonlabs/warlords-launcher/StratLords/launcher.json";
    public const string LauncherReleasesUrl = "https://github.com/extelonlabs/warlords-launcher/releases/latest";
    public const string LauncherUpdateKeyModulus = "uC5OAKE+v5jiL3qbWviECsMqTT8LFHRRAlQqZojefAz3QGIx1aczF7zCQlypwistOe65kg01/t6ScFHQ/yTymZjcb44f6hf6890U+quMoCMKfixPONxgKStx18vlsYtIxdcSQ229TqnP+c49JPfldQGPDEb0U6JLjoWvQ//i2tDHPKFm43D0WtzVQTZtuWfAiaX3vSxOXZKZ8zpauRhQeST9DPbpQMwnKdEg/P0nRtrTjY5HCkCzkOrW6EMhkXJp6BwN5AD8SusnxowJziYznvuKO502pEd2fAti6qYdNX2pqITFN8GoHF3Y2cDINx0BYKfffV0jQ1aOYxSDY1ONVyyVfw9yamggOt8c6l1E5PTo9Yy6WqMZKT0El0uj8XZMzSTs2ZXUO9TE6ONfhavQ738babtMjnPd4Nnxs1SQKRFBYHNKuCW62PIl9v4kr4Cf4jUD6uZJXgcKLpLnUcCE2rum6Bq1RzsBrG+W+WnUFUiYHvCxgOqJATuCXN1kltgZ";
    public const string Net48DownloadUrl = "https://dotnet.microsoft.com/download/dotnet-framework/net48";
    public const string SmartAppControlGuideUrl = "https://support.microsoft.com/en-us/windows/security/threat-malware-protection/smart-app-control-frequently-asked-questions";
    public const string WebsiteUrl = "https://stratlords.online/";
    public const string DiscordUrl = "https://discord.com/invite/stratlords";
    public const string GitHubUrl = "https://github.com/extelonlabs/warlords-launcher";
    public const string Repository = "MB-Warlords/The-Last-Concord";
    // Mod source branch the launcher follows. The feed may still name the previous branch while it moves.
    public const string Branch = "main";
    public const string PreviousBranch = "StratLords";
    public const string ModuleId = "MBWarlords.LastConcord";
    public static readonly string[] Modules = ["Native", "Multiplayer", "MBWarlords.Armory", ModuleId];
}

public sealed record ReleaseFile(string Path, long Size, string Sha256)
{
    public int? Archive { get; init; }
}

public sealed record ReleaseArchive(string Package, long PackageSize, string PackageSha256);

public sealed record ReleaseChannel
{
    public int SchemaVersion { get; init; }
    public string Branch { get; init; } = "";
    public string SourceRepository { get; init; } = "";
    public string SourceCommit { get; init; } = "";
    public string Version { get; init; } = "";
    public string RequiredGameVersion { get; init; } = "";
    public string RequiredArmoryVersion { get; init; } = "";

    internal static bool ValidArmory(string? version) => CanonicalVersion(version, 4);
    internal static bool ValidGame(string? version) => CanonicalVersion(version, 3);

    // The published Workshop build predates supportedGameVersions. This advisory
    // exception never supplies a recommendation or changes installation authority.
    internal const string Workshop205Hash = "34c2836a311964a3864ffa13b4c9c73d938fb5ff7e129934ea5a462bfca2efe1";
    internal const string Workshop205Extra = "v1.5.8";
    internal bool IsWorkshop205 => Version == "2.0.5"
        && SourceCommit == "180d070dd35e7cac85d0e8d5626bb9fbd5f97186"
        && BuildId == "993f033dd6a0986481eec3f4dc8254b5b7dda8074de053fe0a39abf445847108"
        && System.Linq.Enumerable.Any(Files, file => file.Path == "SubModule.xml" && file.Size == 7214
            && string.Equals(file.Sha256, Workshop205Hash, StringComparison.OrdinalIgnoreCase));

    private static bool CanonicalVersion(string? version, int count)
    {
        if (string.IsNullOrEmpty(version) || version!.Length > 6 * count || version[0] != 'v') return false;
        var parts = version.Substring(1).Split('.');
        if (parts.Length != count) return false;
        foreach (var part in parts)
            if (!ushort.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value.ToString(CultureInfo.InvariantCulture) != part) return false;
        return true;
    }

    public string BuildId { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? ExpiresUtc { get; init; }
    public string Package { get; init; } = "";
    public string PackageSha256 { get; init; } = "";
    public long PackageSize { get; init; }
    public List<ReleaseArchive> Archives { get; init; } = [];
    public List<ReleaseFile> Files { get; init; } = [];
}

public sealed record ChannelSource(ReleaseChannel Release, string Location);

// launcher.json: the exact manifest bytes (base64) and their RSA SHA-256 signature.
public sealed record LauncherUpdateEnvelope(string Manifest, string Signature);
public sealed record LauncherUpdate(int SchemaVersion, string Version, string Url, long Size, string Sha256);
public sealed record ReleaseChangelog
{
    public int SchemaVersion { get; init; }
    public string SourceCommit { get; init; } = "";
    public string Version { get; init; } = "";
    public List<ChangelogEntry> Entries { get; init; } = [];
}
public sealed record ChangelogEntry
{
    public string Version { get; init; } = "";
    public string Date { get; init; } = "";
    public List<ChangelogSection> Sections { get; init; } = [];
}
public sealed record ChangelogSection
{
    public string Title { get; init; } = "";
    public List<string> Items { get; init; } = [];
}
// Step names one line of the live steps box; reports without one only move the bar.
public sealed record OperationProgress(string Message, double? Fraction = null, long? DoneBytes = null, long? TotalBytes = null, string? Step = null)
{
    public long ReusedBytes { get; init; }
}
public sealed record ArmoryCopy(string Folder, string Version, string Location, bool CanConfirm);
public sealed record ArmorySelection(string GameRoot, string Folder, string Inventory);

public sealed record GameInspection(string GameRoot, string? InstalledVersion, bool CanPlay, IReadOnlyList<string> Messages)
{
    public IReadOnlyList<ArmoryCopy> ArmoryCopies { get; init; } = [];
    public ArmorySelection? ArmoryCandidate { get; init; }
    public string? InstalledGameVersion { get; init; }
    public string? InstalledModuleId { get; init; }
    public string? RecommendedGameVersion { get; init; }
    public IReadOnlyList<string> AdditionalGameVersions { get; init; } = [];
    public bool GameVersionMismatch { get; init; }
    public bool GameFound { get; init; }
    public bool GameReady { get; init; }
    public bool ArmoryReady { get; init; }
    public bool ArmoryDetected { get; init; }
    public bool WarlordsNeedsManualAttention { get; init; }
    // Workshop Main can coexist as a selectable, separate engine ID. This
    // blocks Play on the new DEV profile only. Updating that copy remains safe.
    public bool WorkshopMainConflict { get; init; }
    public bool CanInstall => GameReady && ArmoryReady && !WarlordsNeedsManualAttention;
    public bool CanUpdate { get; init; }
    public IReadOnlyList<string> GameMessages { get; init; } = [];
    public IReadOnlyList<string> ArmoryMessages { get; init; } = [];
    public IReadOnlyList<string> WarlordsMessages { get; init; } = [];
}
public sealed record InstallResult(string ModulePath, string? BackupPath);
// Legacy Channel is ignored. No setting can supply a download address.
public sealed record LauncherPreferences(string GameRoot = "", string Channel = "", string DevCredential = "",
    ArmorySelection? ArmoryChoice = null);
