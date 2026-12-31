using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Warlords.Launcher;

// Only the running updater may roll back files it just moved. On a later start
// the journal is evidence, never authority to execute or overwrite another file.
internal sealed class LauncherRecovery
{
    private readonly string _current;
    private readonly string _id;
    private readonly string _previousHash;
    private readonly string _nextHash;
    private string Pending => _current + ".update";
    private string Prefix => _current + "." + _id;
    internal string Download => Prefix + ".download";
    internal string Backup => Prefix + ".previous.exe";
    private string Record => _id + "|" + _previousHash + "|" + _nextHash;
    private string EventName => @"Local\Warlords.Ready." + _id;
    internal string Argument => App.AfterUpdateArgument + "=" + _id;

    private LauncherRecovery(string current, string id, string previousHash, string nextHash)
    {
        _current = current;
        _id = id;
        _previousHash = previousHash;
        _nextHash = nextHash;
    }

    internal static LauncherRecovery Prepare(string current, LauncherUpdate update)
    {
        current = Path.GetFullPath(current);
        SafeFiles.RequireLocalDrive(current);
        var transaction = new LauncherRecovery(current, Guid.NewGuid().ToString("N"), Hash(current), update.Sha256);
        if (!ValidHash(update.Sha256) || transaction._previousHash == update.Sha256)
            throw new InvalidDataException("The launcher update has an invalid or unchanged fingerprint.");
        transaction.CheckFreePaths();
        return transaction;
    }

    private void CheckFreePaths()
    {
        foreach (string path in new[] { Pending, Backup, Download })
        {
            SafeFiles.NoLinks(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("A previous launcher update needs attention. Keep the update files and reopen the launcher.");
        }
    }

    private static bool ValidHash(string value) => value is { Length: 64 }
        && System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");

    private static string Hash(string path)
    {
        SafeFiles.NoLinks(path);
        using var file = File.OpenRead(path);
        return Hash(file);
    }

    private static string Hash(Stream file)
    {
        if (file.Length is <= 0 or > 512L * 1024 * 1024)
            throw new InvalidDataException("Unexpected launcher file size.");
        using var sha = SHA256.Create();
        return Net48.ToHex(sha.ComputeHash(file)).ToLowerInvariant();
    }

    private static void RequireHash(string path, string expected)
    {
        if (Hash(path) != expected)
            throw new IOException("The launcher files changed. Keep all copies for review.");
    }

    private static void Move(string source, string destination)
    {
        SafeFiles.NoLinks(source);
        SafeFiles.NoLinks(destination);
        File.Move(source, destination); // No overwrite, including stale recovery evidence.
    }

    private void WritePending()
    {
        string temporary = Prefix + ".preparing";
        SafeFiles.NoLinks(temporary);
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(Record);
            file.Write(bytes, 0, bytes.Length);
            file.Flush(true);
        }
        Move(temporary, Pending);
    }

    internal static LauncherRecovery? ReadPending(string current)
    {
        string path = current + ".update";
        if (!File.Exists(path)) return null;
        SafeFiles.NoLinks(path);
        using var input = File.OpenRead(path);
        if (input.Length != 162) throw InvalidRecord();
        using var reader = new StreamReader(input, Encoding.ASCII, false);
        string[] fields = reader.ReadToEnd().Split('|');
        if (fields.Length != 3 || !Guid.TryParseExact(fields[0], "N", out var id) || fields[0] != id.ToString("N")
            || !ValidHash(fields[1]) || !ValidHash(fields[2]) || fields[1] == fields[2])
            throw InvalidRecord();
        return new LauncherRecovery(current, fields[0], fields[1], fields[2]);
    }

    private static IOException InvalidRecord() =>
        new("The launcher update record is inconsistent. Keep all copies and contact support.");

    private void Archive(string outcome)
    {
        if (ReadPending(_current)?.Record != Record) throw InvalidRecord();
        Move(Pending, Prefix + "." + outcome);
    }

    private void CheckReplacement()
    {
        RequireHash(_current, _nextHash);
        RequireHash(Backup, _previousHash);
    }

    // Called only by a rendered replacement. A stale command-line switch cannot
    // confirm an unrelated transaction. The parent still owns the application mutex.
    internal void SignalReady(string argument)
    {
        if (argument != Argument) throw InvalidRecord();
        CheckReplacement();
        using var ready = EventWaitHandle.OpenExisting(EventName);
        ready.Set();
    }

    // Called after rendering while holding the application mutex, including
    // after a parent crash. No automatic executable moves from a disk record.
    internal void FinishInterrupted()
    {
        if (Hash(_current) == _previousHash)
        {
            Archive("interrupted");
            return;
        }
        CheckReplacement();
        Archive("recovered");
    }

    internal async Task ReplaceAsync(Func<string, Process> start, CancellationToken token)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName, out var created);
        if (!created) throw InvalidRecord();
        RequireHash(_current, _previousHash);
        RequireHash(Download, _nextHash);
        token.ThrowIfCancellationRequested();
        WritePending();
        Move(_current, Backup);
        Process? child = null;
        bool installed = false;
        try
        {
            RequireHash(Backup, _previousHash);
            Move(Download, _current);
            installed = true;
            // Hold the verified replacement against writes and renames through process creation.
            SafeFiles.NoLinks(_current);
            using (var file = File.OpenRead(_current))
            {
                if (Hash(file) != _nextHash) throw InvalidRecord();
                child = start(Argument) ?? throw new IOException("Windows could not start the replacement launcher.");
            }
            var clock = Stopwatch.StartNew();
            while (!ready.WaitOne(0))
            {
                if (child.HasExited) throw new IOException("The new launcher closed before confirming startup.");
                if (clock.Elapsed >= TimeSpan.FromSeconds(30))
                    throw new IOException("The new launcher did not confirm startup in time.");
                await Task.Delay(100);
            }
            if (child.HasExited) throw new IOException("The replacement launcher exited during startup.");
            CheckReplacement();
            Archive("confirmed");
        }
        catch (Exception failure)
        {
            try
            {
                if (child != null && !child.HasExited)
                    throw new IOException("A replacement process is still active.");
                RequireHash(Backup, _previousHash);
                if (installed && File.Exists(_current))
                {
                    RequireHash(_current, _nextHash);
                    Move(_current, Prefix + ".failed");
                }
                Move(Backup, _current);
                Archive("rolledback");
            }
            catch (Exception rollback)
            {
                throw new IOException("Launcher startup was not confirmed. Keep all update files. Previous launcher: " + Backup,
                    new AggregateException(failure, rollback));
            }
            throw new IOException("Launcher update failed. The previous launcher was restored.", failure);
        }
        finally { child?.Dispose(); }
    }
}
