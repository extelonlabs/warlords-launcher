using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Warlords.Launcher;

internal sealed class JsonFormatException : FormatException
{
    public JsonFormatException(string message) : base(message) { }
    public JsonFormatException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Strict, zero-dependency RFC 8259 JSON codec for launcher feeds and local state.</summary>
internal static class LauncherJson
{
    private const int DefaultMaxDepth = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex Iso8601 = new(
        @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant);

    public static ReleaseChannel? DeserializeReleaseChannel(byte[] bytes) =>
        Parse(DecodeUtf8(bytes), DefaultMaxDepth, static r => ReadReleaseChannel(r));

    public static LauncherUpdateEnvelope? DeserializeLauncherUpdateEnvelope(byte[] bytes) =>
        Parse(DecodeUtf8(bytes), DefaultMaxDepth, static r => ReadLauncherUpdateEnvelope(r));

    public static LauncherUpdate? DeserializeLauncherUpdate(byte[] bytes) =>
        Parse(DecodeUtf8(bytes), DefaultMaxDepth, static r => ReadLauncherUpdate(r));

    public static ReleaseChangelog? DeserializeReleaseChangelog(byte[] bytes, int maxDepth = 12) =>
        Parse(DecodeUtf8(bytes), maxDepth, static r => ReadReleaseChangelog(r));

    public static LauncherPreferences? DeserializePreferences(string json) =>
        Parse(json, DefaultMaxDepth, static r => ReadPreferences(r));

    public static InstallService.Journal? DeserializeJournal(string json) =>
        Parse(json, DefaultMaxDepth, static r => ReadJournal(r));

    public static InstallService.InstalledState? DeserializeInstalledState(string json) =>
        Parse(json, DefaultMaxDepth, static r => ReadInstalledState(r));

    public static InstallService.InstallInventory? DeserializeInstallInventory(string json) =>
        Parse(json, DefaultMaxDepth, static r => ReadInstallInventory(r));

    public static string SerializePreferences(LauncherPreferences value)
    {
        var w = new Writer(indented: true);
        w.StartObject();
        w.Property("gameRoot", value.GameRoot);
        w.Property("channel", value.Channel);
        w.Property("devCredential", value.DevCredential);
        if (value.ArmoryChoice is not null)
        {
            w.PropertyName("armoryChoice");
            WriteArmorySelection(w, value.ArmoryChoice);
        }
        w.EndObject();
        return w.ToString();
    }

    public static string SerializeJournal(InstallService.Journal value)
    {
        var w = new Writer(indented: true);
        w.StartObject();
        w.Property("schemaVersion", value.SchemaVersion);
        w.Property("transaction", value.Transaction);
        w.Property("backupName", value.BackupName);
        w.Property("phase", value.Phase);
        w.Property("targetWasPresent", value.TargetWasPresent);
        w.EndObject();
        return w.ToString();
    }

    public static string SerializeInstalledState(InstallService.InstalledState value)
    {
        var w = new Writer(indented: true);
        WriteInstalledState(w, value);
        return w.ToString();
    }

    public static string SerializeInstallInventory(InstallService.InstallInventory value)
    {
        var w = new Writer(indented: true);
        w.StartObject();
        w.PropertyName("state");
        WriteInstalledState(w, value.State);
        w.PropertyName("files");
        if (value.Files is null)
        {
            w.NullValue();
        }
        else
        {
            w.StartArray();
            foreach (var file in value.Files)
            {
                w.ArrayItem();
                if (file is null)
                {
                    w.NullValue();
                }
                else
                {
                    w.StartObject();
                    w.Property("path", file.Path);
                    w.Property("size", file.Size);
                    w.Property("sha256", file.Sha256);
                    w.Property("archive", file.Archive);
                    w.EndObject();
                }
            }
            w.EndArray();
        }
        w.EndObject();
        return w.ToString();
    }

    /// <summary>Matches the compact PascalCase JSON used for saved duplicate-Armory confirmation.</summary>
    public static string SerializeArmoryInventory(IEnumerable<ArmoryCopy> copies)
    {
        var w = new Writer(indented: false);
        w.StartArray();
        foreach (var copy in copies)
        {
            w.ArrayItem();
            w.StartObject();
            w.Property("Folder", copy.Folder);
            w.Property("Version", copy.Version);
            w.EndObject();
        }
        w.EndArray();
        return w.ToString();
    }

    private static void WriteArmorySelection(Writer w, ArmorySelection value)
    {
        w.StartObject();
        w.Property("gameRoot", value.GameRoot);
        w.Property("folder", value.Folder);
        w.Property("inventory", value.Inventory);
        w.EndObject();
    }

    private static void WriteInstalledState(Writer w, InstallService.InstalledState? value)
    {
        if (value is null)
        {
            w.NullValue();
            return;
        }
        w.StartObject();
        w.Property("schemaVersion", value.SchemaVersion);
        w.Property("version", value.Version);
        w.Property("sourceCommit", value.SourceCommit);
        w.Property("buildId", value.BuildId);
        w.Property("transaction", value.Transaction);
        w.EndObject();
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));
        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try
        {
            return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException ex)
        {
            throw new JsonFormatException("The JSON document contains invalid UTF-8 bytes.", ex);
        }
    }

    private static T? Parse<T>(string json, int maxDepth, Func<Reader, T?> read) where T : class
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        if (json.Length > 32 * 1024 * 1024) throw new JsonFormatException("JSON input is too large.");
        var reader = new Reader(json, maxDepth);
        T? result = read(reader);
        reader.ExpectEnd();
        return result;
    }

    private static ReleaseChannel? ReadReleaseChannel(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        int schemaVersion = 0;
        string branch = "";
        string sourceRepository = "";
        string sourceCommit = "";
        string version = "";
        string requiredGameVersion = "";
        string requiredArmoryVersion = "";
        string buildId = "";
        DateTimeOffset createdUtc = default;
        DateTimeOffset? expiresUtc = null;
        string package = "";
        string packageSha256 = "";
        long packageSize = 0;
        List<ReleaseArchive> archives = [];
        List<ReleaseFile> files = [];
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "schemaVersion": schemaVersion = r.ReadInt32(); break;
                case "branch": branch = r.ReadNullableString()!; break;
                case "sourceRepository": sourceRepository = r.ReadNullableString()!; break;
                case "sourceCommit": sourceCommit = r.ReadNullableString()!; break;
                case "version": version = r.ReadNullableString()!; break;
                case "requiredGameVersion": requiredGameVersion = r.ReadAdvisory(); break;
                case "requiredArmoryVersion": requiredArmoryVersion = r.ReadNullableString()!; break;
                case "buildId": buildId = r.ReadNullableString()!; break;
                case "createdUtc": createdUtc = r.ReadDateTimeOffset(); break;
                case "expiresUtc": expiresUtc = r.ReadNullableDateTimeOffset(); break;
                case "package": package = r.ReadNullableString()!; break;
                case "packageSha256": packageSha256 = r.ReadNullableString()!; break;
                case "packageSize": packageSize = r.ReadInt64(); break;
                case "archives": archives = r.ReadList(ReadReleaseArchive, 256)!; break;
                case "files": files = r.ReadList(ReadReleaseFile, 50000)!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ReleaseChannel
        {
            SchemaVersion = schemaVersion,
            Branch = branch,
            SourceRepository = sourceRepository,
            SourceCommit = sourceCommit,
            Version = version,
            RequiredGameVersion = requiredGameVersion,
            RequiredArmoryVersion = requiredArmoryVersion,
            BuildId = buildId,
            CreatedUtc = createdUtc,
            ExpiresUtc = expiresUtc,
            Package = package,
            PackageSha256 = packageSha256,
            PackageSize = packageSize,
            Archives = archives,
            Files = files
        };
    }

    private static ReleaseArchive ReadReleaseArchive(Reader r)
    {
        if (r.TryConsumeNull()) return null!;
        string package = null!;
        long packageSize = 0;
        string packageSha256 = null!;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "package": package = r.ReadNullableString()!; break;
                case "packageSize": packageSize = r.ReadInt64(); break;
                case "packageSha256": packageSha256 = r.ReadNullableString()!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ReleaseArchive(package, packageSize, packageSha256);
    }

    private static ReleaseFile ReadReleaseFile(Reader r)
    {
        if (r.TryConsumeNull()) return null!;
        string path = null!;
        long size = 0;
        string sha256 = null!;
        int? archive = null;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "path": path = r.ReadNullableString()!; break;
                case "size": size = r.ReadInt64(); break;
                case "sha256": sha256 = r.ReadNullableString()!; break;
                case "archive": archive = r.ReadNullableInt32(); break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ReleaseFile(path, size, sha256) { Archive = archive };
    }

    private static LauncherUpdateEnvelope? ReadLauncherUpdateEnvelope(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        string manifest = null!;
        string signature = null!;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "manifest": manifest = r.ReadNullableString()!; break;
                case "signature": signature = r.ReadNullableString()!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new LauncherUpdateEnvelope(manifest, signature);
    }

    private static LauncherUpdate? ReadLauncherUpdate(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        int schemaVersion = 0;
        string version = null!;
        string url = null!;
        long size = 0;
        string sha256 = null!;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "schemaVersion": schemaVersion = r.ReadInt32(); break;
                case "version": version = r.ReadNullableString()!; break;
                case "url": url = r.ReadNullableString()!; break;
                case "size": size = r.ReadInt64(); break;
                case "sha256": sha256 = r.ReadNullableString()!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new LauncherUpdate(schemaVersion, version, url, size, sha256);
    }

    private static ReleaseChangelog? ReadReleaseChangelog(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        int schemaVersion = 0;
        string sourceCommit = "";
        string version = "";
        List<ChangelogEntry> entries = [];
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "schemaVersion": schemaVersion = r.ReadInt32(); break;
                case "sourceCommit": sourceCommit = r.ReadNullableString()!; break;
                case "version": version = r.ReadNullableString()!; break;
                case "entries": entries = r.ReadList(ReadChangelogEntry, 8)!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ReleaseChangelog
        {
            SchemaVersion = schemaVersion,
            SourceCommit = sourceCommit,
            Version = version,
            Entries = entries
        };
    }

    private static ChangelogEntry ReadChangelogEntry(Reader r)
    {
        if (r.TryConsumeNull()) return null!;
        string version = "";
        string date = "";
        List<ChangelogSection> sections = [];
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "version": version = r.ReadNullableString()!; break;
                case "date": date = r.ReadNullableString()!; break;
                case "sections": sections = r.ReadList(ReadChangelogSection, 6)!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ChangelogEntry { Version = version, Date = date, Sections = sections };
    }

    private static ChangelogSection ReadChangelogSection(Reader r)
    {
        if (r.TryConsumeNull()) return null!;
        string title = "";
        List<string> items = [];
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "title": title = r.ReadNullableString()!; break;
                case "items": items = r.ReadList(static reader => reader.ReadNullableString()!, 20)!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ChangelogSection { Title = title, Items = items };
    }

    private static LauncherPreferences? ReadPreferences(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        string gameRoot = "";
        string channel = "";
        string devCredential = "";
        ArmorySelection? armoryChoice = null;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "gameRoot": gameRoot = r.ReadNullableString()!; break;
                case "channel": channel = r.ReadNullableString()!; break;
                case "devCredential": devCredential = r.ReadNullableString()!; break;
                case "armoryChoice": armoryChoice = ReadArmorySelection(r); break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new LauncherPreferences(gameRoot, channel, devCredential, armoryChoice);
    }

    private static ArmorySelection? ReadArmorySelection(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        string gameRoot = null!;
        string folder = null!;
        string inventory = null!;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "gameRoot": gameRoot = r.ReadNullableString()!; break;
                case "folder": folder = r.ReadNullableString()!; break;
                case "inventory": inventory = r.ReadNullableString()!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new ArmorySelection(gameRoot, folder, inventory);
    }

    private static InstallService.Journal? ReadJournal(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        int schemaVersion = 0;
        string transaction = null!;
        string backupName = null!;
        string phase = null!;
        bool targetWasPresent = false;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "schemaVersion": schemaVersion = r.ReadInt32(); break;
                case "transaction": transaction = r.ReadNullableString()!; break;
                case "backupName": backupName = r.ReadNullableString()!; break;
                case "phase": phase = r.ReadNullableString()!; break;
                case "targetWasPresent": targetWasPresent = r.ReadBool(); break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new InstallService.Journal(schemaVersion, transaction, backupName, phase, targetWasPresent);
    }

    private static InstallService.InstalledState? ReadInstalledState(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        int schemaVersion = 0;
        string version = null!;
        string sourceCommit = null!;
        string buildId = null!;
        string transaction = null!;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "schemaVersion": schemaVersion = r.ReadInt32(); break;
                case "version": version = r.ReadNullableString()!; break;
                case "sourceCommit": sourceCommit = r.ReadNullableString()!; break;
                case "buildId": buildId = r.ReadNullableString()!; break;
                case "transaction": transaction = r.ReadNullableString()!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new InstallService.InstalledState(schemaVersion, version, sourceCommit, buildId, transaction);
    }

    private static InstallService.InstallInventory? ReadInstallInventory(Reader r)
    {
        if (r.TryConsumeNull()) return null;
        InstallService.InstalledState state = null!;
        List<ReleaseFile> files = null!;
        r.ReadObject(key =>
        {
            switch (key)
            {
                case "state": state = ReadInstalledState(r)!; break;
                case "files": files = r.ReadList(ReadReleaseFile, 50000)!; break;
                default: throw r.UnknownProperty(key);
            }
        });
        return new InstallService.InstallInventory(state, files);
    }

    private sealed class Reader(string text, int maxDepth)
    {
        private readonly string _text = text;
        private readonly int _maxDepth = maxDepth;
        private int _pos;
        private int _depth;

        public JsonFormatException UnknownProperty(string name) =>
            new("Unexpected JSON property.");

        public void ExpectEnd()
        {
            SkipWhitespace();
            if (_pos != _text.Length) throw Error("Unexpected trailing content in JSON.");
        }

        public bool TryConsumeNull()
        {
            SkipWhitespace();
            if (_pos + 4 <= _text.Length
                && _text[_pos] == 'n' && _text[_pos + 1] == 'u'
                && _text[_pos + 2] == 'l' && _text[_pos + 3] == 'l'
                && (_pos + 4 == _text.Length || IsDelimiter(_text[_pos + 4])))
            {
                _pos += 4;
                return true;
            }
            return false;
        }

        public void ReadObject(Action<string> onProperty)
        {
            SkipWhitespace();
            Expect('{');
            EnterDepth();
            SkipWhitespace();
            if (Peek('}'))
            {
                _pos++;
                _depth--;
                return;
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                string key = ReadString();
                if (names.Count >= 128 || key.Length > 128 || !names.Add(key))
                    throw Error("Duplicate or oversized JSON property set.");
                SkipWhitespace();
                Expect(':');
                onProperty(key);
                SkipWhitespace();
                if (Peek(','))
                {
                    _pos++;
                    SkipWhitespace();
                    continue;
                }
                Expect('}');
                _depth--;
                return;
            }
        }

        public List<T>? ReadList<T>(Func<Reader, T> readElement, int maximum)
        {
            if (TryConsumeNull()) return null;
            var items = new List<T>();
            ReadArray(() => items.Add(readElement(this)), maximum);
            return items;
        }

        private void ReadArray(Action readElement, int maximum)
        {
            SkipWhitespace();
            Expect('[');
            EnterDepth();
            SkipWhitespace();
            int count = 0;
            if (!Peek(']'))
            {
                while (true)
                {
                    if (++count > maximum) throw Error("Too many JSON array elements.");
                    readElement();
                    SkipWhitespace();
                    if (!Peek(',')) break;
                    _pos++;
                    SkipWhitespace();
                }
            }
            Expect(']');
            _depth--;
        }

        // Older catalogs include this mirror of the packaged game dependencies.
        // A wrong JSON type here must not invalidate an otherwise usable release.
        public string ReadAdvisory()
        {
            SkipWhitespace();
            if (Peek('"')) return ReadString();
            if (Peek('{')) ReadObject(_ => ReadAdvisory());
            else if (Peek('[')) ReadArray(() => ReadAdvisory(), 4096);
            else if (Peek('t') || Peek('f')) ReadBool();
            else if (!TryConsumeNull())
            {
                int start = _pos;
                while (_pos < _text.Length && !IsDelimiter(_text[_pos])) _pos++;
                if (!Regex.IsMatch(_text.Substring(start, _pos - start), @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z"))
                    throw Error("Expected JSON value.");
            }
            return "";
        }

        public string? ReadNullableString() => TryConsumeNull() ? null : ReadString();

        public string ReadString()
        {
            SkipWhitespace();
            Expect('"');
            int start = _pos;
            while (_pos < _text.Length)
            {
                char ch = _text[_pos];
                if (ch == '"')
                {
                    string plain = _text.Substring(start, _pos - start);
                    _pos++;
                    return plain;
                }
                if (ch == '\\') break;
                if (ch < 0x20) throw Error("Unescaped control character in JSON string.");
                _pos++;
            }
            if (_pos >= _text.Length) throw Error("Unterminated JSON string.");
            var sb = new StringBuilder(_pos - start + 16);
            sb.Append(_text, start, _pos - start);
            while (_pos < _text.Length)
            {
                char ch = _text[_pos++];
                if (ch == '"') return sb.ToString();
                if (ch < 0x20) throw Error("Unescaped control character in JSON string.");
                if (ch != '\\')
                {
                    sb.Append(ch);
                    continue;
                }
                if (_pos >= _text.Length) throw Error("Unterminated escape sequence in JSON string.");
                char esc = _text[_pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        char unit = ReadHex4();
                        if (char.IsHighSurrogate(unit))
                        {
                            if (_pos + 6 > _text.Length || _text[_pos] != '\\' || _text[_pos + 1] != 'u')
                                throw Error("Unpaired high surrogate in JSON string.");
                            _pos += 2;
                            char low = ReadHex4();
                            if (!char.IsLowSurrogate(low))
                                throw Error("Invalid low surrogate in JSON string.");
                            sb.Append(unit).Append(low);
                        }
                        else if (char.IsLowSurrogate(unit))
                        {
                            throw Error("Unpaired low surrogate in JSON string.");
                        }
                        else
                        {
                            sb.Append(unit);
                        }
                        break;
                    default:
                        throw Error("Invalid escape sequence in JSON string.");
                }
            }
            throw Error("Unterminated JSON string.");
        }

        public int? ReadNullableInt32() => TryConsumeNull() ? null : ReadInt32();

        public int ReadInt32()
        {
            string token = ReadIntegerToken();
            if (!int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
                throw Error("Invalid 32-bit integer in JSON.");
            return value;
        }

        public long ReadInt64()
        {
            string token = ReadIntegerToken();
            if (!long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value))
                throw Error("Invalid 64-bit integer in JSON.");
            return value;
        }

        public bool ReadBool()
        {
            SkipWhitespace();
            if (_pos + 4 <= _text.Length
                && _text[_pos] == 't' && _text[_pos + 1] == 'r'
                && _text[_pos + 2] == 'u' && _text[_pos + 3] == 'e'
                && (_pos + 4 == _text.Length || IsDelimiter(_text[_pos + 4])))
            {
                _pos += 4;
                return true;
            }
            if (_pos + 5 <= _text.Length
                && _text[_pos] == 'f' && _text[_pos + 1] == 'a'
                && _text[_pos + 2] == 'l' && _text[_pos + 3] == 's' && _text[_pos + 4] == 'e'
                && (_pos + 5 == _text.Length || IsDelimiter(_text[_pos + 5])))
            {
                _pos += 5;
                return false;
            }
            throw Error("Expected JSON boolean.");
        }

        public DateTimeOffset? ReadNullableDateTimeOffset() => TryConsumeNull() ? null : ReadDateTimeOffset();

        public DateTimeOffset ReadDateTimeOffset()
        {
            string text = ReadString();
            if (text.Length > 33 || !Iso8601.IsMatch(text)
                || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
                throw Error("Invalid ISO-8601 timestamp in JSON.");
            return value;
        }

        private string ReadIntegerToken()
        {
            SkipWhitespace();
            int start = _pos;
            if (_pos < _text.Length && _text[_pos] == '-') _pos++;
            if (_pos >= _text.Length) throw Error("Expected JSON integer.");
            if (_text[_pos] == '0')
            {
                _pos++;
                if (_pos < _text.Length && _text[_pos] is >= '0' and <= '9')
                    throw Error("Leading zeros are not allowed in JSON numbers.");
            }
            else if (_text[_pos] is >= '1' and <= '9')
            {
                while (_pos < _text.Length && _text[_pos] is >= '0' and <= '9') _pos++;
            }
            else
            {
                throw Error("Expected JSON integer.");
            }
            if (_pos < _text.Length && !IsDelimiter(_text[_pos]))
                throw Error("Expected an integer value in JSON.");
            return _text.Substring(start, _pos - start);
        }

        private char ReadHex4()
        {
            if (_pos + 4 > _text.Length) throw Error("Incomplete Unicode escape in JSON string.");
            int value = 0;
            for (int i = 0; i < 4; i++)
            {
                char ch = _text[_pos++];
                int digit = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'f' => ch - 'a' + 10,
                    >= 'A' and <= 'F' => ch - 'A' + 10,
                    _ => throw Error("Invalid hex digit in Unicode escape.")
                };
                value = (value << 4) | digit;
            }
            return (char)value;
        }

        private void EnterDepth()
        {
            if (++_depth > _maxDepth) throw Error("JSON exceeds maximum nesting depth.");
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && _text[_pos] is ' ' or '\t' or '\r' or '\n') _pos++;
        }

        private bool Peek(char expected) => _pos < _text.Length && _text[_pos] == expected;

        private void Expect(char expected)
        {
            if (_pos >= _text.Length || _text[_pos] != expected)
                throw Error($"Expected '{expected}' in JSON.");
            _pos++;
        }

        private static bool IsDelimiter(char ch) => ch is ' ' or '\t' or '\r' or '\n' or ',' or '}' or ']';

        private JsonFormatException Error(string message) => new($"{message} (position {_pos})");
    }

    private sealed class Writer(bool indented)
    {
        private readonly StringBuilder _sb = new(256);
        private readonly bool _indented = indented;
        private readonly Stack<bool> _hasItems = new();
        private int _indent;

        public void StartObject()
        {
            _sb.Append('{');
            _hasItems.Push(false);
            _indent++;
        }

        public void EndObject()
        {
            _indent--;
            bool hadItems = _hasItems.Pop();
            if (_indented && hadItems) AppendIndent();
            _sb.Append('}');
        }

        public void StartArray()
        {
            _sb.Append('[');
            _hasItems.Push(false);
            _indent++;
        }

        public void EndArray()
        {
            _indent--;
            bool hadItems = _hasItems.Pop();
            if (_indented && hadItems) AppendIndent();
            _sb.Append(']');
        }

        public void ArrayItem()
        {
            if (_hasItems.Pop()) _sb.Append(',');
            _hasItems.Push(true);
            if (_indented) AppendIndent();
        }

        public void PropertyName(string name)
        {
            if (_hasItems.Pop()) _sb.Append(',');
            _hasItems.Push(true);
            if (_indented) AppendIndent();
            WriteString(name);
            _sb.Append(_indented ? ": " : ":");
        }

        public void Property(string name, string? value)
        {
            PropertyName(name);
            if (value is null) NullValue(); else WriteString(value);
        }

        public void Property(string name, int value)
        {
            PropertyName(name);
            _sb.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        public void Property(string name, int? value)
        {
            PropertyName(name);
            if (value is null) NullValue(); else _sb.Append(value.Value.ToString(CultureInfo.InvariantCulture));
        }

        public void Property(string name, long value)
        {
            PropertyName(name);
            _sb.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        public void Property(string name, bool value)
        {
            PropertyName(name);
            _sb.Append(value ? "true" : "false");
        }

        public void NullValue() => _sb.Append("null");

        public override string ToString() => _sb.ToString();

        private void AppendIndent()
        {
            _sb.Append(Environment.NewLine);
            _sb.Append(' ', _indent * 2);
        }

        private void WriteString(string value)
        {
            _sb.Append('"');
            foreach (char ch in value)
            {
                switch (ch)
                {
                    case '\\': _sb.Append(@"\\"); break;
                    case '\b': _sb.Append(@"\b"); break;
                    case '\t': _sb.Append(@"\t"); break;
                    case '\n': _sb.Append(@"\n"); break;
                    case '\f': _sb.Append(@"\f"); break;
                    case '\r': _sb.Append(@"\r"); break;
                    case '"':
                    case '&':
                    case '\'':
                    case '+':
                    case '<':
                    case '>':
                    case '`':
                        AppendUnicodeEscape(ch);
                        break;
                    default:
                        if (ch < 0x20 || ch >= 0x7F) AppendUnicodeEscape(ch);
                        else _sb.Append(ch);
                        break;
                }
            }
            _sb.Append('"');
        }

        private void AppendUnicodeEscape(char ch)
        {
            const string hex = "0123456789ABCDEF";
            int code = ch;
            _sb.Append(@"\u")
               .Append(hex[(code >> 12) & 0xF])
               .Append(hex[(code >> 8) & 0xF])
               .Append(hex[(code >> 4) & 0xF])
               .Append(hex[code & 0xF]);
        }
    }
}
