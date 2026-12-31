using System;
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
    private sealed record Proof(string Lane, long Sequence, long Issued, long Expires, string Digest,
        byte[] Envelope, string Location, ReleaseChannel Snapshot, string? Installed = null)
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
        string lane = location == DevAccess.Catalog ? "DEV" : location == Profile.DefaultChannelUrl ? "Main" : "Local";
        if (Line(32) != Domain || Line(5) != lane) throw Invalid();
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

        byte[] json = new byte[bytes.Length - offset];
        Buffer.BlockCopy(bytes, offset, json, 0, json.Length);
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
        var proof = new Proof(lane, sequence, issued, expires, Hash(bytes), bytes, location,
            release with { Files = [.. release.Files], Archives = [.. release.Archives] }, installed);
        CheckSequence(proof, advance: !proof.Offline);
        Accepted.Add(release, proof);
        return new ChannelSource(release, location);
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
        byte[] stored = new byte[64 + proof.Envelope.Length];
        Encoding.ASCII.GetBytes(binding, 0, 64, stored, 0);
        Buffer.BlockCopy(proof.Envelope, 0, stored, 64, proof.Envelope.Length);
        Write(InstalledPath(gameRoot), ProtectedData.Protect(stored, Entropy, DataProtectionScope.CurrentUser));
    }

    internal static ChannelSource LoadOffline(string gameRoot)
    {
        var bytes = ProtectedData.Unprotect(Read(InstalledPath(gameRoot), MaxBytes + 65536), Entropy, DataProtectionScope.CurrentUser);
        if (bytes.Length <= 64) throw Invalid();
        string binding = Encoding.ASCII.GetString(bytes, 0, 64);
        byte[] envelope = new byte[bytes.Length - 64];
        Buffer.BlockCopy(bytes, 64, envelope, 0, envelope.Length);
        var source = Verify(envelope, Profile.DefaultChannelUrl, binding);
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
