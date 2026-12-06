using System.Net;
using System.Text.Json;

namespace UgsLocalMock;

public sealed record ModuleRegistration(
    string ProjectId, string ModuleName, string FunctionName,
    string Mode, JsonElement? Output, string? TargetUrl,
    int StatusCode, long Revision);

public sealed record ModuleRegistrationRequest(
    string ProjectId, string ModuleName, string FunctionName,
    string Mode, JsonElement? Output, string? TargetUrl,
    int? StatusCode, long ExpectedRevision);

public sealed class ModuleRegistry
{
    private readonly object _sync = new();
    private readonly string _path;
    private Dictionary<string, ModuleRegistration> _entries;

    public ModuleRegistry(string path)
    {
        _path = Path.GetFullPath(path);
        _entries = File.Exists(_path)
            ? JsonSerializer.Deserialize<Dictionary<string, ModuleRegistration>>(
                  File.ReadAllText(_path)) ?? new(StringComparer.Ordinal)
            : new(StringComparer.Ordinal);
        foreach (ModuleRegistration row in _entries.Values)
        {
            if (!Validate(row, out string error))
                throw new InvalidDataException("Invalid registered module: " + error);
        }
    }

    private static string Key(string project, string module, string function) =>
        $"{project.Length}:{project}{module.Length}:{module}{function.Length}:{function}";

    public ModuleRegistration? Find(string project, string module, string function)
    {
        lock (_sync)
            return _entries.TryGetValue(Key(project, module, function), out var row)
                ? row : null;
    }

    public ModuleRegistration[] List(string? projectId)
    {
        lock (_sync)
            return _entries.Values.Where(row => projectId == null ||
                string.Equals(row.ProjectId, projectId, StringComparison.Ordinal))
                .OrderBy(row => row.ProjectId, StringComparer.Ordinal)
                .ThenBy(row => row.ModuleName, StringComparer.Ordinal)
                .ThenBy(row => row.FunctionName, StringComparer.Ordinal)
                .ToArray();
    }

    public (int Status, ModuleRegistration? Registration, string? Error) Register(
        ModuleRegistrationRequest request)
    {
        var candidate = new ModuleRegistration(request.ProjectId,
            request.ModuleName, request.FunctionName, request.Mode,
            request.Output?.Clone(), request.TargetUrl,
            request.StatusCode ?? 200, 1);
        if (!Validate(candidate, out string error) || request.ExpectedRevision < 0)
            return (400, null, error ?? "Invalid expected revision.");

        lock (_sync)
        {
            string key = Key(candidate.ProjectId, candidate.ModuleName,
                candidate.FunctionName);
            long previous = _entries.TryGetValue(key, out var old)
                ? old.Revision : 0;
            if (request.ExpectedRevision != previous)
                return (409, null, "Module revision conflict.");
            if (previous == long.MaxValue)
                return (409, null, "Module revision exhausted.");
            var updated = candidate with { Revision = previous + 1 };
            var next = new Dictionary<string, ModuleRegistration>(_entries,
                StringComparer.Ordinal) { [key] = updated };
            if (!Persist(next)) return (500, null, "Module registry persistence failed.");
            _entries = next;
            return (200, updated, null);
        }
    }

    public (int Status, string? Error) Unregister(string project,
        string module, string function, long expectedRevision)
    {
        if (!CloudSaveStore.ValidId(project) ||
            !CloudSaveStore.ValidId(module) ||
            !CloudSaveStore.ValidId(function) || expectedRevision < 1)
            return (400, "Invalid module identity or revision.");
        lock (_sync)
        {
            string key = Key(project, module, function);
            if (!_entries.TryGetValue(key, out var current))
                return (404, "Module not found.");
            if (current.Revision != expectedRevision)
                return (409, "Module revision conflict.");
            var next = new Dictionary<string, ModuleRegistration>(_entries,
                StringComparer.Ordinal);
            next.Remove(key);
            if (!Persist(next)) return (500, "Module registry persistence failed.");
            _entries = next;
            return (200, null);
        }
    }

    private bool Persist(Dictionary<string, ModuleRegistration> next)
    {
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(next));
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool Validate(ModuleRegistration row, out string error)
    {
        error = "";
        if (!CloudSaveStore.ValidId(row.ProjectId) ||
            !CloudSaveStore.ValidId(row.ModuleName) ||
            !CloudSaveStore.ValidId(row.FunctionName))
        { error = "Invalid project, module or function name."; return false; }
        if (row.Mode is not ("static" or "proxy" or "error" or "unbound"))
        { error = "Mode must be static, proxy, error or unbound."; return false; }
        if (row.StatusCode is < 200 or > 599)
        { error = "Invalid HTTP status code."; return false; }
        if (row.Mode == "static" && row.StatusCode != 200)
        { error = "Static functions use HTTP 200 and an output envelope."; return false; }
        if (row.Mode == "error" && row.StatusCode < 400)
        { error = "Error mode must use a 4xx or 5xx status."; return false; }
        if (row.Mode == "proxy")
        {
            if (!ValidLoopbackUrl(row.TargetUrl))
            { error = "Proxy target must be an explicit HTTP loopback URL."; return false; }
        }
        else if (row.TargetUrl != null)
        { error = "Only proxy mode may specify targetUrl."; return false; }
        if (row.Output.HasValue &&
            JsonSerializer.SerializeToUtf8Bytes(row.Output.Value).Length > 65_536)
        { error = "Output fixture exceeds 64 KiB."; return false; }
        return true;
    }

    public static bool ValidLoopbackUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length > 0 ||
            uri.Fragment.Length > 0 || uri.Port < 1 || uri.Port > 65535)
            return false;
        return IPAddress.TryParse(uri.Host, out var address) &&
            IPAddress.IsLoopback(address);
    }
}
