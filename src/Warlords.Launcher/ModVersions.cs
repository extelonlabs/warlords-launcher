using System.Collections.Generic;
using System.IO;

namespace Warlords.Launcher;

internal static class ModVersions
{
    internal static ChannelSource Select(IReadOnlyList<ChannelSource> versions, string? buildId)
    {
        if (versions.Count == 0) throw new InvalidDataException("No verified release is available.");
        if (string.IsNullOrEmpty(buildId)) return versions[0];
        foreach (var choice in versions)
            if (choice.Release.BuildId == buildId) return choice;
        throw new InvalidDataException("The selected build is unavailable. Retry or select the live version.");
    }
}
