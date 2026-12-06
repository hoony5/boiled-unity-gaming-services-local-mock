using System.Text.Json;

namespace UgsLocalMock;

// Single-process, local-only Cloud Save storage with atomic writeLock CAS.
public sealed class CloudSaveStore
{
    private const int MaximumKeysPerOwner = 2000;
    private const int MaximumItemBytes = 5 * 1024 * 1024;
    private readonly object _sync = new();
    private readonly string _path;
    private Dictionary<string, Entry> _entries;

    public CloudSaveStore(string path)
    {
        _path = Path.GetFullPath(path);
        _entries = File.Exists(_path)
            ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path))
                ?? new(StringComparer.Ordinal)
            : new(StringComparer.Ordinal);
    }

    public sealed record Entry(JsonElement Value, string WriteLock,
        DateTimeOffset CreatedAt, DateTimeOffset ModifiedAt);
    public sealed record ReadResult(string Key, JsonElement Value, string WriteLock,
        object Created, object Modified);
    public sealed record Page(ReadResult[] Results, string? NextPageToken);

    private static string Prefix(string scope, string project, string owner) =>
        $"{scope.Length}:{scope}{project.Length}:{project}{owner.Length}:{owner}";
    private static string Identity(string scope, string project, string owner, string key) =>
        Prefix(scope, project, owner) + $"{key.Length}:{key}";

    public Page Get(string scope, string project, string owner,
        IReadOnlyList<string>? keys, string? after)
    {
        lock (_sync)
        {
            string prefix = Prefix(scope, project, owner);
            var found = _entries
                .Where(row => row.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(row => new { Key = ExtractKey(row.Key[prefix.Length..]), row.Value })
                .Where(row => row.Key != null &&
                    (keys == null || keys.Count == 0 || keys.Contains(row.Key)) &&
                    (after == null || string.CompareOrdinal(row.Key, after) > 0))
                .OrderBy(row => row.Key, StringComparer.Ordinal)
                .Take(21).ToArray();
            return new Page(found.Take(20).Select(row => new ReadResult(
                row.Key!, row.Value.Value.Clone(), row.Value.WriteLock,
                new { date = row.Value.CreatedAt },
                new { date = row.Value.ModifiedAt })).ToArray(),
                found.Length > 20 ? found[19].Key : null);
        }
    }

    public (int Status, string? WriteLock, string? Error) Set(
        string scope, string project, string owner, string key,
        JsonElement value, string? expectedWriteLock)
    {
        if (!ValidId(project) || !ValidId(owner) || !ValidKey(key))
            return (400, null, "Invalid project, owner or key.");
        if (JsonSerializer.SerializeToUtf8Bytes(value).Length > MaximumItemBytes)
            return (413, null, "Cloud Save item exceeds 5 MB.");

        lock (_sync)
        {
            string identity = Identity(scope, project, owner, key);
            bool exists = _entries.TryGetValue(identity, out Entry? previous);
            if (expectedWriteLock != null &&
                (!exists || !string.Equals(previous!.WriteLock,
                    expectedWriteLock, StringComparison.Ordinal)))
                return (409, null, "writeLock conflict");

            if (!exists && _entries.Keys.Count(row =>
                    row.StartsWith(Prefix(scope, project, owner),
                        StringComparison.Ordinal)) >= MaximumKeysPerOwner)
                return (400, null, "Maximum Cloud Save key count reached.");

            string nextLock = Guid.NewGuid().ToString("N");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var next = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [identity] = new Entry(value.Clone(), nextLock,
                    previous?.CreatedAt ?? now, now)
            };
            try { Persist(next); }
            catch (IOException) { return (500, null, "Local persistence failed."); }
            catch (UnauthorizedAccessException) { return (500, null, "Local persistence denied."); }
            _entries = next;
            return (200, nextLock, null);
        }
    }

    private void Persist(Dictionary<string, Entry> next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(next));
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string? ExtractKey(string suffix)
    {
        int colon = suffix.IndexOf(':');
        if (colon < 1 || !int.TryParse(suffix[..colon], out int length) ||
            length < 1 || length > 255 || suffix.Length != colon + 1 + length)
            return null;
        return suffix[(colon + 1)..];
    }

    public static bool ValidId(string value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) ||
            c is '-' or '_' or '.');

    public static bool ValidKey(string value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 255 && !value.Any(char.IsControl);
}
