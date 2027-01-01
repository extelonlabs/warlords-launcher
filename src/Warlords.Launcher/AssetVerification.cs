using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Warlords.Launcher;

public sealed partial class InstallService
{
    // A successful check is remembered only by this launcher instance. The local
    // inventory, file times, and player-writable settings never authorize a skip.
    private readonly AssetSnapshot?[] _verifiedAssets = new AssetSnapshot?[2];

    private sealed class AssetSnapshot
    {
        internal readonly string Root, Branch;
        internal readonly Dictionary<string, Proof> Entries = new(StringComparer.Ordinal);
        internal AssetSnapshot(string root, string branch) { Root = root; Branch = branch; }
    }

    private sealed record Identity(uint Volume, ulong FileId, ulong Journal, long Usn,
        long Created, long Written, long Changed, uint Attributes);
    private sealed record Proof(string Digest, long Size, Identity Id, long NextUsn, long HashedAt);
    private sealed record Observation(Identity Id, long First, long Next);

    private sealed class AssetPass : IDisposable
    {
        private const int Limit = 2048;
        private readonly AssetSnapshot? _prior;
        private readonly bool _enabled;
        private int _considered;
        private readonly List<FileStream> _held = new();
        internal readonly AssetSnapshot Result;

        internal AssetPass(string gameRoot, string branch, AssetSnapshot? prior)
        {
            string root = SafeFiles.Extended(gameRoot);
            Result = new(root, branch);
            if (prior != null && prior.Root == root && prior.Branch == branch) _prior = prior;
            if (WineSteam.Active || root.Length < 7 || root[5] != ':' || root[6] != '\\') return;
            try
            {
                var drive = new DriveInfo(root.Substring(4, 3));
                _enabled = drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException) { }
        }

        // The workers are bounded by the CPU count too. Do not increase parallel
        // requests for Wine, network drives or other filesystems.
        internal int WorkerLimit(bool delta) => _enabled || delta ? 12 : 4;

        internal bool Eligible(ReleaseFile file)
        {
            if (!_enabled || file.Size == 0 || !file.Path.StartsWith("SceneObj/", StringComparison.Ordinal)) return false;
            string[] parts = file.Path.Split('/');
            return parts.Length == 3 && parts[2] is ("terrain.bin" or "navmesh.bin" or "flora.bin"
                or "prt_data.bin" or "terrain_ed.bin" or "scene.xscene")
                && Interlocked.Increment(ref _considered) <= Limit;
        }

        // Play keeps the read handles until the launch callback returns. For a delta
        // the installer already holds the same files through descriptor publication.
        internal void Hold(FileStream stream) { lock (_held) _held.Add(stream); }
        public void Dispose() { foreach (var stream in _held) stream.Dispose(); }

        internal bool Reuse(ReleaseFile file, Observation? current)
        {
            if (current == null || _prior == null || !_prior.Entries.TryGetValue(file.Path, out var proof)
                || proof.Size != file.Size || proof.Digest != file.Sha256 || proof.Id != current.Id
                || current.First > proof.NextUsn || current.Next < proof.NextUsn) return false;
            long age = Stopwatch.GetTimestamp() - proof.HashedAt;
            if (age < 0 || age > Stopwatch.Frequency * 3600L) return false;
            Remember(file.Path, proof); // Neither the original journal boundary nor the hash age slides.
            return true;
        }

        internal void Learn(ReleaseFile file, FileStream stream, Observation? before, byte[] buffer)
        {
            if (before == null) return;
            var after = Observe(stream, file.Size, buffer);
            if (after == null || after.Id != before.Id || after.First > before.Next || after.Next < before.Next) return;
            Remember(file.Path, new(file.Sha256, file.Size, before.Id, before.Next, Stopwatch.GetTimestamp()));
        }

        private void Remember(string path, Proof proof)
        {
            lock (Result.Entries)
                if (Result.Entries.Count < Limit) Result.Entries.Add(path, proof);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            public long Creation, Access, Write, Change;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, int length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputSize,
            [Out] byte[] output, int size, out int returned, IntPtr overlapped);

        // Query only the ordinary, synchronous FileShare.Read handle used for the hash.
        // No volume handle, journal creation, elevation, or journal contents are needed.
        internal static Observation? Observe(FileStream stream, long size, byte[] buffer)
        {
            const uint ReadFileUsnData = 0x000900eb, QueryUsnJournal = 0x000900f4;
            try
            {
                var handle = stream.SafeFileHandle;
                if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 || info.Volume == 0
                    || (((long)info.SizeHigh << 32) | info.SizeLow) != size
                    || ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.SparseFile | FileAttributes.Offline | FileAttributes.Encrypted)) != 0
                    || !GetFileInformationByHandleEx(handle, 0, out var basic, Marshal.SizeOf<BasicInfo>())
                    || basic.Change <= 0 || basic.Attributes != info.Attributes) return null;
                ulong id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
                if (id == 0 || !DeviceIoControl(handle, ReadFileUsnData, IntPtr.Zero, 0, buffer, buffer.Length, out int length, IntPtr.Zero)
                    || length < 60 || length > buffer.Length || BitConverter.ToUInt32(buffer, 0) != length
                    || BitConverter.ToUInt16(buffer, 4) != 2 || BitConverter.ToUInt16(buffer, 6) != 0
                    || BitConverter.ToUInt64(buffer, 8) != id) return null;
                long usn = BitConverter.ToInt64(buffer, 24);
                if (usn <= 0 || !DeviceIoControl(handle, QueryUsnJournal, IntPtr.Zero, 0, buffer, buffer.Length, out length, IntPtr.Zero)
                    || length < 56 || length > buffer.Length) return null;
                ulong journal = BitConverter.ToUInt64(buffer, 0);
                long first = BitConverter.ToInt64(buffer, 8), next = BitConverter.ToInt64(buffer, 16),
                    lowest = BitConverter.ToInt64(buffer, 24);
                if (journal == 0 || first < 0 || lowest < 0 || first > next || usn < lowest || usn >= next) return null;
                return new(new(info.Volume, id, journal, usn, basic.Creation, basic.Write, basic.Change,
                    basic.Attributes), Math.Max(first, lowest), next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
                or EntryPointNotFoundException or DllNotFoundException or NotSupportedException) { return null; }
        }
    }
}
