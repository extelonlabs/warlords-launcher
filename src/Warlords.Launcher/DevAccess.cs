using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Warlords.Launcher;

internal sealed class TesterCodeException : IOException
{
    public TesterCodeException() : base("Enter a current tester code to use DEV, or switch to Main.") { }
}

internal static class DevAccess
{
    private const string Root = "https://api.stratlords.online/launcher/dev/";
    public const string Catalog = Root + "channel.json";
    public const string Branch = "DEV";
    // One launcher instance, one active update. Never set credentials on a shared HttpClient.
    public static string? Code { get; set; }

    public static string Protect(string code) => Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(code), null, DataProtectionScope.CurrentUser));

    public static string? Restore(string value)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    public static void ValidateCatalog(ReleaseChannel release)
    {
        if (release.Branch != Branch || release.SchemaVersion != 1
            || !Version.TryParse(release.Version, out var version) || version.Build < 10000
            || !Regex.IsMatch(release.BuildId, @"\A[a-f0-9]{64}\z")
            || release.Package != Root + "package/" + release.PackageSha256)
            throw new InvalidDataException("The download does not match the selected DEV build.");
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken token, bool allowDev = false)
    {
        var uri = request.RequestUri ?? throw new InvalidDataException("Missing download address.");
        if (allowDev) NetworkPolicy.Require(uri);
        else NetworkPolicy.RequirePublic(uri);
        var address = uri.AbsoluteUri;
        bool dev = address.StartsWith(Root, StringComparison.Ordinal);
        if (dev != allowDev || request.Headers.Authorization != null || request.Method != HttpMethod.Get)
            throw new InvalidDataException("Unexpected channel credentials or request.");
        if (dev)
        {
            if (!Regex.IsMatch(address.Substring(Root.Length),
                @"\A(?:channel\.signed(?:\?warlords=[a-f0-9]{32})?|package/[a-f0-9]{64})\z"))
                throw new InvalidDataException("Unexpected DEV request.");
            var code = Code;
            if (code is null || !Regex.IsMatch(code, @"\A[A-Za-z0-9_-]{24}\z")) throw new TesterCodeException();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", code);
        }
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (dev && !response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new TesterCodeException();
            if ((status is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
                && uri.AbsolutePath == "/launcher/dev/channel.signed")
                throw new IOException("The signed DEV catalog is unavailable. Try again later or switch to Main.");
            // Never follow a redirect from the private feed.
            throw new IOException("DEV download unavailable. Try again or switch to Main.");
        }
        return response;
    }
}
