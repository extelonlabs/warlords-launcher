using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Warlords.Launcher;

public sealed class ChannelService
{
    private const int MaximumChannelBytes = CatalogTrust.MaxBytes;
    private const long MaximumLauncherBytes = 512L * 1024 * 1024;
    private readonly ConditionalWeakTable<LauncherUpdate, object> _verifiedOffers = new();
    private static readonly HttpClient Http = CreateClient();
    // Same redirect rules, but long enough for the launcher exe itself.
    private static readonly HttpClient Downloads = CreateDownloadClient();

    private static HttpClient CreateDownloadClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Warlords-Launcher/" + Profile.LauncherVersion);
        return client;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Warlords-Closed-Test/" + Profile.LauncherVersion);
        client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true, MaxAge = TimeSpan.Zero };
        client.DefaultRequestHeaders.Pragma.ParseAdd("no-cache");
        return client;
    }

    public async Task<ChannelSource> LoadAsync(string location, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        cancellationToken = timeout.Token;
        byte[] bytes;
        if (location == Profile.DefaultChannelUrl || location == DevAccess.Catalog)
        {
            // No legacy fallback. Keep the old logical channel names in saved preferences.
            var address = new Uri(new Uri(location), "channel.signed?warlords=" + Guid.NewGuid().ToString("N"));
            NetworkPolicy.Require(address);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = location == DevAccess.Catalog
                ? await DevAccess.SendAsync(Http, request, cancellationToken, allowDev: true)
                : await GetHttpsAsync(address, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
                throw new IOException("The signed Main catalog is unavailable. Try again later or use Play offline for an eligible Main installation.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumChannelBytes)
                throw new InvalidDataException("The update channel is larger than the supported limit.");
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            bytes = await ReadBoundedAsync(stream, cancellationToken);
        }
        else
        {
            // Only the Local key can authorize a local pack. Never contact a custom origin.
            if (location.Length < 4 || location[1] != ':' || location[2] != '\\'
                || location.IndexOf(':', 2) >= 0 || location.IndexOf('/') >= 0 || Path.GetFullPath(location) != location
                || !location.EndsWith(".signed", StringComparison.OrdinalIgnoreCase)
                || new DriveInfo(Path.GetPathRoot(location)).DriveType != DriveType.Fixed)
                throw new InvalidDataException("Select a local signed catalog.");
            SafeFiles.NoLinks(location);
            using var stream = File.OpenRead(location);
            bytes = await ReadBoundedAsync(stream, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return CatalogTrust.Authenticate(bytes, location);
    }

    internal async Task<IReadOnlyList<ChannelSource>> LoadVersionsAsync(ChannelSource live, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CatalogTrust.RequireInstall(live);
        if (live.Location != Profile.DefaultChannelUrl) return new[] { live };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var uri = new Uri(new Uri(live.Location), "versions.signed?warlords=" + Guid.NewGuid().ToString("N"));
        using var response = await GetHttpsAsync(uri, timeout.Token);
        // Legacy Main deployments have no sidecar. A pinned build is never
        // substituted on a 404: selection still requires its exact build id.
        if (response.StatusCode == HttpStatusCode.NotFound) return new[] { live };
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumChannelBytes)
            throw new InvalidDataException("The signed version list is too large.");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        byte[] bytes = await ReadBoundedAsync(stream, timeout.Token);
        return await Task.Run(() => CatalogTrust.Versions(live, bytes), timeout.Token);
    }

    /// <summary>Reads the signed launcher manifest. Returns it only when it names a newer launcher.</summary>
    public async Task<LauncherUpdate?> CheckLauncherUpdateAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await GetHttpsAsync(new Uri(Profile.LauncherUpdateUrl + "?warlords=" + Guid.NewGuid().ToString("N")), timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var envelope = LauncherJson.DeserializeLauncherUpdateEnvelope(await ReadBoundedAsync(stream, timeout.Token, 64 * 1024))
            ?? throw new InvalidDataException("The launcher update manifest is empty.");
        // Check the signature on the exact bytes before reading anything inside them.
        if (string.IsNullOrWhiteSpace(envelope.Manifest) || string.IsNullOrWhiteSpace(envelope.Signature))
            throw new InvalidDataException("Incomplete launcher update signature.");
        var manifest = Convert.FromBase64String(envelope.Manifest);
        using (var rsa = RSA.Create())
        {
            rsa.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String(Profile.LauncherUpdateKeyModulus), Exponent = [1, 0, 1] });
            if (!rsa.VerifyData(manifest, Convert.FromBase64String(envelope.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new InvalidDataException("The launcher update is not signed by the Warlords key.");
        }
        var update = LauncherJson.DeserializeLauncherUpdate(manifest)
            ?? throw new InvalidDataException("The launcher update manifest is empty.");
        if (update.SchemaVersion != 1 || !Regex.IsMatch(update.Version ?? "", @"\A[0-9]+\.[0-9]+\.[0-9]+\z")
            || !Version.TryParse(update.Version, out var version)
            || update.Size is <= 0 or > MaximumLauncherBytes
            || !Regex.IsMatch(update.Sha256 ?? "", @"\A[0-9a-f]{64}\z")
            || !Uri.TryCreate(update.Url, UriKind.Absolute, out var url))
            throw new InvalidDataException("The launcher update manifest is invalid.");
        NetworkPolicy.RequireRelease(url);
        if (update.Url != Profile.GitHubUrl + "/releases/download/v" + update.Version + "/Warlords.exe")
            throw new InvalidDataException("The launcher does not match the signed release location.");
        // Strictly newer only: an old signed manifest can never roll a launcher back.
        if (version <= Version.Parse(Profile.LauncherVersion)) return null;
        _verifiedOffers.Add(update, new object());
        return update;
    }

    /// <summary>Downloads the launcher and checks its size and SHA-256 against the signed manifest.</summary>
    public async Task DownloadLauncherAsync(LauncherUpdate update, string destination, IProgress<OperationProgress> progress, CancellationToken cancellationToken)
    {
        if (!_verifiedOffers.TryGetValue(update, out _))
            throw new InvalidDataException("Check for a signed launcher update first.");
        SafeFiles.NoLinks(destination);
        bool created = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            using var response = await GetHttpsAsync(new Uri(update.Url), timeout.Token, Downloads);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != update.Size)
                throw new InvalidDataException("The launcher download size does not match the signed manifest.");
            using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
            {
                created = true;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[131072];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    total += read;
                    if (total > update.Size) throw new InvalidDataException("The server sent more data than the signed launcher.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer, 0, read, timeout.Token);
                    progress.Report(new("Downloading launcher " + update.Version, (double)total / update.Size, Step: "download"));
                }
                if (total != update.Size) throw new InvalidDataException("The launcher download ended early.");
                progress.Report(new("Checking the fingerprint", 1, Step: "check"));
                if (Net48.ToHex(hash.GetHashAndReset()).ToLowerInvariant() != update.Sha256)
                    throw new InvalidDataException("The launcher download does not match the signed fingerprint.");
            }
        }
        catch
        {
            if (created) { SafeFiles.NoLinks(destination); File.Delete(destination); }
            throw;
        }
    }

    internal static async Task<HttpResponseMessage> GetHttpsAsync(Uri uri, CancellationToken cancellationToken, HttpClient? client = null)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            NetworkPolicy.RequirePublic(uri);
            var response = await (client ?? Http).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308)) return response;
            var destination = response.Headers.Location;
            response.Dispose();
            if (destination is null) throw new InvalidDataException("The channel server returned a redirect without a destination.");
            uri = destination.IsAbsoluteUri ? destination : new Uri(uri, destination);
        }
        throw new InvalidDataException("The channel server redirected too many times.");
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken, int limit = MaximumChannelBytes)
    {
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("The server response is larger than the supported limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
