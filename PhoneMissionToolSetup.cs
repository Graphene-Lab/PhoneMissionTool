using System.Text;
using System.Text.Json;

namespace AIOrchestrator.API;

/// <summary>
/// PhoneMissionTool's own settings file: <c>PersistentData\phonemissiontool.json</c> of the host
/// (never touched by an update). The URL is plain text, the token is stored protected with
/// <see cref="Setup.ProtectSecret"/>. A value here wins over <see cref="Setup.PhoneMissionUrl"/> /
/// <see cref="Setup.PhoneMissionToken"/>, which stay as the legacy fallback for hosts that wrote
/// the global setup file.
/// </summary>
internal static class PhoneMissionToolSettings
{
    private const string FileName = "phonemissiontool.json";
    private static readonly object Sync = new();
    private static bool _loaded;
    private static string? _url;
    private static string? _token;

    /// <summary>Test seam: replaces the host PersistentData path.</summary>
    internal static string? FilePathOverride { get; set; }

    public static string ConfigFile => FilePathOverride ?? Path.Combine(Setup.PersistentDataPath, FileName);

    public static string? Url { get { lock (Sync) { EnsureLoaded(); return _url; } } }

    public static string? Token { get { lock (Sync) { EnsureLoaded(); return _token; } } }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _url = null;
        _token = null;
        try
        {
            var file = ConfigFile;
            if (!File.Exists(file)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                _url = string.IsNullOrWhiteSpace(u.GetString()) ? null : u.GetString()!.Trim();
            if (doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(t.GetString()))
                _token = Setup.UnprotectSecret(t.GetString()!);
            Log.LogStep($"PhoneMissionTool settings: loaded {file} — url='{_url ?? "(none)"}', token={(_token != null ? "set" : "empty")}");
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool settings: cannot read {ConfigFile} ({ex.Message})");
        }
    }

    /// <summary>Forgets the cached values and the discovery answer, so the next call reads them again.</summary>
    public static void Reload()
    {
        lock (Sync)
        {
            _loaded = false;
            _url = null;
            _token = null;
        }
        PhoneMissionDiscovery.ResetCache();
    }

    /// <summary>Writes the settings atomically; empty values are stored as null (not configured).</summary>
    public static void Save(string? url, string? token)
    {
        var cleanUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim().TrimEnd('/');
        var cleanToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        lock (Sync)
        {
            var file = ConfigFile;
            var directory = Path.GetDirectoryName(file);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(new
            {
                url = cleanUrl,
                token = cleanToken == null ? null : Setup.ProtectSecret(cleanToken)
            }, new JsonSerializerOptions { WriteIndented = true });
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
            _url = cleanUrl;
            _token = cleanToken;
            _loaded = true;
            Log.LogStep($"PhoneMissionTool settings: saved {file} — url='{cleanUrl ?? "(auto)"}', token={(cleanToken != null ? "set" : "empty")}");
        }
        PhoneMissionDiscovery.ResetCache();
    }

    internal static void ResetForTests()
    {
        lock (Sync)
        {
            _loaded = false;
            _url = null;
            _token = null;
        }
        PhoneMissionDiscovery.ResetCache();
    }
}
