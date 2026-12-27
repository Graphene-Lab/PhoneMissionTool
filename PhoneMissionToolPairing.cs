using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.API;

/// <summary>
/// The Team To Do pairing of PhoneMissionTool: a minimal pairing code
/// (<c>ttd-pair://&lt;host&gt;:&lt;port&gt;/&lt;token&gt;</c>) shown as a QR code in the host TUI
/// (<c>/toolsetup</c>). The Team To Do app scans it and posts its identity (userId, display name,
/// public key, router entry point) to the local pairing listener; the pairing is stored in the
/// sandbox (<c>/.phonemission/teamtodo.json</c>) and gives the tool what it needs to communicate
/// with Team To Do.
/// </summary>
internal static class PhoneMissionToolPairing
{
    private static readonly object Sync = new();
    private static TcpListener? _listener;
    private static int _port;
    private static string? _token;
    private static CancellationTokenSource? _cts;

    public static string? PairedUserId { get; private set; }
    public static string? PairedName { get; private set; }
    public static string? PairedPublicKey { get; private set; }
    public static string? PairedEntryPoint { get; private set; }
    public static string? PairedLanguage { get; private set; }

    private static string StateFile => Path.Combine(SandboxPath.Resolve("/.phonemission"), "teamtodo.json");

    /// <summary>Reads the saved pairing (if any).</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(StateFile));
            var r = doc.RootElement;
            PairedUserId = r.TryGetProperty("userId", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            PairedName = r.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            PairedPublicKey = r.TryGetProperty("publicKey", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            PairedEntryPoint = r.TryGetProperty("entryPoint", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            PairedLanguage = r.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool pairing: cannot read the saved pairing ({ex.Message})");
        }
    }

    /// <summary>Starts the pairing listener (idempotent) and returns the minimal pairing code.</summary>
    public static string EnsureCode()
    {
        lock (Sync)
        {
            if (_listener != null && _token != null) return Code();
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            _listener = Bind();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
            Log.LogStep($"PhoneMissionTool pairing: listener on port {_port}");
            return Code();
        }
    }

    /// <summary>One-line pairing status for /toolsetup.</summary>
    public static string Status
    {
        get
        {
            Load();
            return string.IsNullOrWhiteSpace(PairedUserId)
                ? "not paired — scan this QR code with the Team To Do app"
                : $"paired with {PairedName ?? PairedUserId} — agent {PhoneMissionToolTeamToDo.DisplayName}";
        }
    }

    private static string Code() => $"ttd-pair://{HostAddress()}:{_port}/{_token}";

    private static TcpListener Bind()
    {
        for (var port = 8790; port < 8800; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return listener;
            }
            catch (SocketException) { }
        }
        throw new InvalidOperationException("no free port for the pairing listener (8790-8799)");
    }

    private static string HostAddress()
    {
        try
        {
            // The source address of the default route: the LAN interface the phone can reach.
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect("8.8.8.8", 53);
            if (probe.LocalEndPoint is IPEndPoint { Address: var route } && IsLan(route))
                return route.ToString();
        }
        catch { }
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsLan(ua.Address))
                        return ua.Address.ToString();
            }
        }
        catch { }
        return "127.0.0.1";
    }

    // Loopback, link-local (169.254/16) and CGNAT (100.64/10, e.g. Tailscale) are not reachable
    // from a phone on the LAN.
    private static bool IsLan(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        if (b[0] == 169 && b[1] == 254) return false;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
        return true;
    }

    private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private static async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 8000;
                client.SendTimeout = 8000;
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream).ConfigureAwait(false);
                if (request == null) return;
                var (status, body) = Route(request);
                await WriteResponseAsync(stream, status, body).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogStep($"PhoneMissionTool pairing: request failed ({ex.Message})");
            }
        }
    }

    private sealed class HttpRequest
    {
        public string Method { get; set; } = "GET";
        public string Path { get; set; } = "/";
        public Dictionary<string, string> Query { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string Body { get; set; } = "";
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var text = new StringBuilder();
        var headerEnd = -1;
        while (headerEnd < 0 && text.Length < 32 * 1024)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read <= 0) return null;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            headerEnd = text.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
        }
        if (headerEnd < 0) return null;

        var headerText = text.ToString(0, headerEnd);
        var rest = text.ToString(headerEnd + 4, text.Length - headerEnd - 4);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;

        var request = new HttpRequest { Method = first[0].ToUpperInvariant() };
        var target = first[1];
        var q = target.IndexOf('?');
        request.Path = q >= 0 ? target[..q] : target;
        if (q >= 0)
        {
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                request.Query[Uri.UnescapeDataString(eq >= 0 ? pair[..eq] : pair)] = Uri.UnescapeDataString((eq >= 0 ? pair[(eq + 1)..] : "").Replace('+', ' '));
            }
        }
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) request.Headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var body = rest;
        if (request.Headers.TryGetValue("Content-Length", out var lengthText) && int.TryParse(lengthText, out var length) && length > 0)
        {
            while (Encoding.UTF8.GetByteCount(body) < length && body.Length < 256 * 1024)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0) break;
                body += Encoding.UTF8.GetString(buffer, 0, read);
            }
        }
        request.Body = body;
        return request;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string body)
    {
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", _ => "Error" };
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static (int status, string body) Route(HttpRequest request)
    {
        if (request.Method != "POST" || request.Path.Trim('/') != "pair")
            return (404, "{\"error\":\"not found\"}");
        var token = request.Query.TryGetValue("t", out var t) ? t : "";
        if (string.IsNullOrEmpty(_token) || !string.Equals(token, _token, StringComparison.Ordinal))
            return (401, "{\"error\":\"unauthorized\"}");

        try
        {
            using var doc = JsonDocument.Parse(request.Body);
            var r = doc.RootElement;
            var userId = r.TryGetProperty("userId", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            var publicKey = r.TryGetProperty("publicKey", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(publicKey))
                return (400, "{\"error\":\"userId and publicKey are required\"}");

            PairedUserId = userId!.Trim();
            PairedName = r.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            PairedPublicKey = publicKey!.Trim();
            PairedEntryPoint = r.TryGetProperty("entryPoint", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            PairedLanguage = r.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;

            var directory = Path.GetDirectoryName(StateFile);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var tmp = StateFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                userId = PairedUserId,
                displayName = PairedName,
                publicKey = PairedPublicKey,
                entryPoint = PairedEntryPoint,
                language = PairedLanguage,
                pairedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, StateFile, overwrite: true);
            Log.LogStep($"PhoneMissionTool pairing: paired with {PairedName ?? PairedUserId}");

            // The app adds the agent as a contact and an active team member: it needs the agent identity.
            var agent = PhoneMissionToolTeamToDo.EnsureIdentity(PairedEntryPoint);
            PhoneMissionToolTeamToDo.Start();
            var reply = new Dictionary<string, object?>
            {
                ["paired"] = true,
                ["tool"] = "PhoneMissionTool"
            };
            if (agent != null)
                reply["agent"] = new
                {
                    userId = agent.Value.userId,
                    displayName = agent.Value.displayName,
                    publicKey = agent.Value.publicKey
                };
            return (200, JsonSerializer.Serialize(reply));
        }
        catch (Exception ex)
        {
            return (400, JsonSerializer.Serialize(new { error = ex.Message }));
        }
    }
}
