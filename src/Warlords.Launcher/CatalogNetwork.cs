using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Warlords.Launcher;

// Enforce before creating a request, including each relative or absolute redirect.
internal static class NetworkPolicy
{
    internal static void Require(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || uri.HostNameType != UriHostNameType.Dns || uri.IdnHost != uri.Host)
            throw new InvalidDataException("Expected an authorized HTTPS download address.");

        bool allowed = uri.Host switch
        {
            "raw.githubusercontent.com" => uri.AbsolutePath.StartsWith("/extelonlabs/warlords-launcher/StratLords/", StringComparison.Ordinal),
            "github.com" => uri.AbsolutePath.StartsWith("/extelonlabs/warlords-launcher/releases/download/", StringComparison.Ordinal),
            "release-assets.githubusercontent.com" or "objects.githubusercontent.com" =>
                uri.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal),
            "api.stratlords.online" => uri.AbsolutePath.StartsWith("/launcher/dev/", StringComparison.Ordinal),
            _ => false
        };
        if (!allowed) throw new InvalidDataException("This download destination is not authorized.");
    }

    internal static void RequirePublic(Uri uri)
    {
        Require(uri);
        if (uri.Host == "api.stratlords.online")
            throw new InvalidDataException("A public download cannot switch to DEV.");
    }

    internal static void RequireRelease(Uri uri)
    {
        RequirePublic(uri);
        if (uri.Host != "github.com" || uri.Query.Length != 0 || uri.OriginalString != uri.AbsoluteUri
            || !Regex.IsMatch(uri.AbsolutePath, @"\A/extelonlabs/warlords-launcher/releases/download/(?!\.{1,2}/)[a-zA-Z0-9._+-]+/(?!\.{1,2}\z)[a-zA-Z0-9._+-]+\z"))
            throw new InvalidDataException("Expected a permanent Warlords release URL.");
    }
}
