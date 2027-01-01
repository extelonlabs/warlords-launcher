using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Warlords.Launcher;

// Wire format and provisioning: CATALOG-SIGNING.md. Only the detached signature line
// is outside the signed bytes. A launcher update signature is never a catalog pin.
internal static class CatalogTrust
{
    private const int MaxPayload = 8 * 1024 * 1024;
    internal const int MaxBytes = MaxPayload + 1024;
    private const string Domain = "Warlords-Catalog-v1";
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes(Domain);
    private static readonly ConditionalWeakTable<ReleaseChannel, Proof> Accepted = new();
    private sealed record History(string Digest, byte[] Bytes, byte Entry);
    private sealed record Proof(string Lane, string Key, long Sequence, long Issued, long Expires, string Digest,
        byte[] Envelope, string Location, ReleaseChannel Snapshot, string? Installed = null, History? Versions = null)
    {
        internal bool Offline => Installed != null;
    }
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static ChannelSource Authenticate(byte[] input, string location) =>
        Verify(input, location, installed: null);

    private static ChannelSource Verify(byte[] input, string location, string? installed)
    {
        try { return VerifyCore(input, location, installed); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid signed catalog format.", ex); }
    }

    private static ChannelSource VerifyCore(byte[] input, string location, string? installed)
    {
        string lane = location == DevAccess.Catalog ? "DEV" : location == Profile.DefaultChannelUrl ? "Main" : "Local";
        var header = Open(input, Domain, lane);
        byte[] json = new byte[header.Bytes.Length - header.Offset];
        Buffer.BlockCopy(header.Bytes, header.Offset, json, 0, json.Length);
        ReleaseChannel release = Validate(json, lane, header.Issued);
        var proof = new Proof(lane, header.Key, header.Sequence, header.Issued, header.Expires, Hash(header.Bytes), header.Bytes, location,
            release with { Files = [.. release.Files], Archives = [.. release.Archives] }, installed);
        CheckSequence(proof, advance: !proof.Offline);
        Accepted.Add(release, proof);
        return new ChannelSource(release, location);
    }

    private sealed record Header(byte[] Bytes, int Offset, string Key, long Sequence, long Issued, long Expires);
    private static Header Open(byte[] input, string domain, string lane)
    {
        if (input.Length > MaxBytes) throw Invalid();
        byte[] bytes = (byte[])input.Clone();
        int offset = 0;
        string Line(int limit)
        {
            int start = offset;
            while (offset < bytes.Length && offset - start <= limit)
            {
                byte b = bytes[offset++];
                if (b == 10) return Encoding.ASCII.GetString(bytes, start, offset - start - 1);
                if (b < 33 || b > 126) throw Invalid();
            }
            throw Invalid();
        }
        long Number()
        {
            string value = Line(19);
            if (value.Length == 0 || value[0] == '0' || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number)
                || number <= 0) throw Invalid();
            return number;
        }
        string signatureText = Line(684);
        int signedOffset = offset;
        if (Line(32) != domain || Line(5) != lane) throw Invalid();
        string key = Line(64);
        long sequence = Number(), issued = Number(), expires = Number();
        if (offset >= bytes.Length || bytes.Length - offset > MaxPayload || expires <= issued || expires - issued > 30 * 86400)
            throw Invalid();
        CheckTime(issued, expires);
        byte[] signature = Convert.FromBase64String(signatureText);
        byte[] modulus = CatalogKeys.Resolve(lane, key, sequence);
        using (var rsa = RSA.Create())
        {
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = [1, 0, 1] });
            if (signature.Length != modulus.Length || Convert.ToBase64String(signature) != signatureText ||
                !rsa.VerifyData(bytes, signedOffset, bytes.Length - signedOffset, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new CryptographicException("The mod catalog signature is invalid.");
        }

        return new Header(bytes, offset, key, sequence, issued, expires);
    }

    private static ReleaseChannel Validate(byte[] json, string lane, long issued)
    {
        ReleaseChannel release = LauncherJson.DeserializeReleaseChannel(json) ?? throw Invalid();
        InstallService.ValidateRelease(release);
        if (release.CreatedUtc.ToUnixTimeSeconds() > issued || !Regex.IsMatch(release.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z")
            || !Version.TryParse(release.Version, out var version)) throw Invalid();
        if (lane == "DEV")
            DevAccess.ValidateCatalog(release);
        else
        {
            if (release.Branch == DevAccess.Branch || version.Build >= 10000) throw Invalid();
            if (lane == "Local")
            {
                if (release.SchemaVersion != 1 || !Regex.IsMatch(release.Package, @"\A[A-Za-z0-9][A-Za-z0-9._+-]{0,249}\.zip\z"))
                    throw Invalid();
            }
            else if (release.SchemaVersion == 1)
            {
                if (!Uri.TryCreate(release.Package, UriKind.Absolute, out var package)) throw Invalid();
                NetworkPolicy.RequireRelease(package);
            }
            foreach (var archive in release.Archives) NetworkPolicy.RequireRelease(new Uri(archive.Package));
        }
        return release;
    }

    // Main remains the sole live version. The optional signed list authorizes exact
    // alternative catalogs only for that particular live envelope and its lifetime.
    internal static IReadOnlyList<ChannelSource> Versions(ChannelSource live, byte[] input)
    {
        RequireInstall(live);
        return ReadVersions(live, input);
    }

    private static IReadOnlyList<ChannelSource> ReadVersions(ChannelSource live, byte[] input)
    {
        var proof = Check(live.Release);
        if (proof.Lane != "Main" || proof.Versions != null || live.Location != Profile.DefaultChannelUrl) throw Invalid();
        try
        {
            var header = Open(input, "Warlords-Versions-v1", "Main");
            byte[] bytes = header.Bytes;
            int offset = header.Offset;
            if (header.Key != proof.Key || header.Sequence != proof.Sequence || header.Issued != proof.Issued || header.Expires != proof.Expires
                || bytes.Length - offset < 65 || Encoding.ASCII.GetString(bytes, offset, 64) != proof.Digest.ToLowerInvariant()
                || bytes[offset + 64] != 10) throw Invalid();
            offset += 65;
            var versions = new List<ChannelSource> { live };
            var builds = new HashSet<string>(StringComparer.Ordinal) { live.Release.BuildId };
            var names = new HashSet<Version> { Version.Parse(live.Release.Version) };
            string digest = Hash(bytes);
            while (offset < bytes.Length)
            {
                // One signed list of up to 16 length-prefixed UTF-8 catalog bodies.
                if (versions.Count > 16 || bytes.Length - offset < 4) throw Invalid();
                int size = bytes[offset] << 24 | bytes[offset+1] << 16 | bytes[offset+2] << 8 | bytes[offset+3];
                offset += 4;
                if (size <= 0 || size > bytes.Length - offset) throw Invalid();
                byte[] json = new byte[size];
                Buffer.BlockCopy(bytes, offset, json, 0, size);
                offset += size;
                var release = Validate(json, "Main", header.Issued);
                if (!builds.Add(release.BuildId) || !names.Add(Version.Parse(release.Version))
                    || release.ExpiresUtc?.ToUnixTimeSeconds() < header.Expires) throw Invalid();
                var selected = proof with {
                    Snapshot = release with { Files = [.. release.Files], Archives = [.. release.Archives] },
                    Versions = new History(digest, bytes, (byte)versions.Count)
                };
                Accepted.Add(release, selected);
                versions.Add(new ChannelSource(release, live.Location));
            }
            CheckSequence(proof with { Lane = "MainVersions", Digest = digest }, advance: !proof.Offline);
            return versions.AsReadOnly();
        }
        catch (FormatException ex) { throw new InvalidDataException("Invalid signed version list.", ex); }
    }

    private static void CheckTime(long issued, long expires)
    {
        long now = Now;
        if (issued > now || expires <= now)
            throw new InvalidDataException("This signed catalog is not current. Check the clock and refresh the channel.");
    }

    private static InvalidDataException Invalid() => new("Expected a valid signed catalog for the selected channel.");
    private static string Hash(byte[] value)
    {
        using var sha = SHA256.Create();
        return Net48.ToHex(sha.ComputeHash(value));
    }

    internal static void Require(ReleaseChannel release, string? gameRoot = null)
    {
        Proof proof = Check(release);
        if (proof.Offline && (gameRoot == null || proof.Installed != Binding(gameRoot, release))) throw Invalid();
    }

    internal static void RequireInstall(ChannelSource source)
    {
        Proof proof = Check(source.Release);
        if (proof.Offline || proof.Location != source.Location) throw Invalid();
    }

    private static Proof Check(ReleaseChannel release)
    {
        if (!Accepted.TryGetValue(release, out var proof)) throw Invalid();
        var snapshot = proof.Snapshot;
        if (snapshot != (release with { Files = snapshot.Files, Archives = snapshot.Archives })
            || !snapshot.Files.SequenceEqual(release.Files) || !snapshot.Archives.SequenceEqual(release.Archives))
            throw Invalid();
        CheckTime(proof.Issued, proof.Expires);
        if (release.ExpiresUtc <= DateTimeOffset.UtcNow) throw Invalid();
        CheckSequence(proof, advance: false);
        if (proof.Versions is { } versions)
            CheckSequence(proof with { Lane = "MainVersions", Digest = versions.Digest }, advance: false);
        return proof;
    }

    // Store one authenticated high-water mark per publishing lane. An explicit rollback
    // is a new signed sequence. Offline Play checks its installed build without advancing.
    private static void CheckSequence(Proof proof, bool advance)
    {
        string path = LocalFile(proof.Lane + ".sequence");
        string gate = path + ".lock";
        SafeFiles.NoLinks(gate);
        using var exclusive = File.Open(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        byte[] expected = Encoding.ASCII.GetBytes(proof.Lane + "|" + proof.Sequence.ToString(CultureInfo.InvariantCulture) + "|" + proof.Digest);
        byte[]? current = null;
        try { current = ProtectedData.Unprotect(Read(path, 4096), Entropy, DataProtectionScope.CurrentUser); }
        catch (FileNotFoundException) when (advance) { }
        if (current != null)
        {
            if (current.SequenceEqual(expected)) return;
            string[] fields = Encoding.ASCII.GetString(current).Split('|');
            if (fields.Length != 3 || fields[0] != proof.Lane ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long previous))
                throw Invalid();
            if (proof.Offline && proof.Sequence < previous) return;
            if (!advance || proof.Sequence <= previous)
                throw new InvalidDataException("A newer or conflicting signed catalog has already been seen.");
        }
        Write(path, ProtectedData.Protect(expected, Entropy, DataProtectionScope.CurrentUser));
    }

    internal static void RememberInstalled(string gameRoot, ReleaseChannel release)
    {
        Proof proof = Check(release);
        if (proof.Offline || proof.Location != Profile.DefaultChannelUrl) return;
        string binding = Binding(gameRoot, release);
        byte[] stored = new byte[64 + proof.Envelope.Length + (proof.Versions is { } list ? 6 + list.Bytes.Length : 0)];
        Encoding.ASCII.GetBytes(binding, 0, 64, stored, 0);
        if (proof.Versions is { } history)
        {
            // A zero marker cannot begin a legacy base64 signature. Retain both
            // signed envelopes so offline authorization remains independently verifiable.
            stored[65] = history.Entry;
            Buffer.BlockCopy(BitConverter.GetBytes(proof.Envelope.Length), 0, stored, 66, 4);
            Buffer.BlockCopy(proof.Envelope, 0, stored, 70, proof.Envelope.Length);
            Buffer.BlockCopy(history.Bytes, 0, stored, 70 + proof.Envelope.Length, history.Bytes.Length);
        }
        else Buffer.BlockCopy(proof.Envelope, 0, stored, 64, proof.Envelope.Length);
        Write(InstalledPath(gameRoot), ProtectedData.Protect(stored, Entropy, DataProtectionScope.CurrentUser));
    }

    internal static ChannelSource LoadOffline(string gameRoot)
    {
        var bytes = ProtectedData.Unprotect(Read(InstalledPath(gameRoot), 2 * MaxBytes + 65536), Entropy, DataProtectionScope.CurrentUser);
        if (bytes.Length <= 64) throw Invalid();
        string binding = Encoding.ASCII.GetString(bytes, 0, 64);
        int offset = bytes[64] == 0 ? 70 : 64;
        if (bytes.Length <= offset) throw Invalid();
        int length = offset == 64 ? bytes.Length - offset : BitConverter.ToInt32(bytes, 66);
        if (length <= 0 || length > MaxBytes || length > bytes.Length - offset) throw Invalid();
        byte[] envelope = new byte[length];
        Buffer.BlockCopy(bytes, offset, envelope, 0, length);
        var source = Verify(envelope, Profile.DefaultChannelUrl, binding);
        if (offset == 70)
        {
            var history = new byte[bytes.Length - offset - length];
            Buffer.BlockCopy(bytes, offset + length, history, 0, history.Length);
            var options = ReadVersions(source, history);
            if (bytes[65] == 0 || bytes[65] >= options.Count) throw Invalid();
            source = options[bytes[65]];
        }
        Require(source.Release, gameRoot);
        return source;
    }

    private static string Binding(string root, ReleaseChannel release) => Hash(Encoding.UTF8.GetBytes(
        InstalledPath(root) + "|" + InstallService.InstalledTransaction(root, release)));

    private static string InstalledPath(string root) => LocalFile(Hash(Encoding.UTF8.GetBytes(
        Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant())) + ".installed");
    private static string LocalFile(string name)
    {
        string folder = Path.Combine(App.DataDirectory, "Catalogs");
        SafeFiles.RequireLocalDrive(folder);
        SafeFiles.NoLinks(folder);
        Directory.CreateDirectory(folder);
        return SafeFiles.Under(folder, name);
    }

    private static byte[] Read(string path, int limit)
    {
        SafeFiles.NoLinks(path);
        using var file = File.OpenRead(path);
        if (file.Length > limit) throw Invalid();
        using var reader = new BinaryReader(file);
        return reader.ReadBytes((int)file.Length);
    }

    private static void Write(string path, byte[] bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        bool created = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            SafeFiles.NoLinks(path);
            SafeFiles.MoveReplacing(temp, path);
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }
}
