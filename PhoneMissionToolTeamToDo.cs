using System.Text;
using System.Text.Json;
using AIOrchestrator.Tasks;
using TeamToDo.Core.Domain;
using TeamToDo.Core.Protocol;
using TeamToDo.Core.Services;

namespace AIOrchestrator.API;

/// <summary>
/// The Team To Do side of PhoneMissionTool: the agent owns a Team To Do identity (a secp256k1 key
/// pair derived from a passphrase kept in the sandbox) and appears as a contact named like the role
/// it plays toward the boss (default "Steward"). At pairing the app adds it as an active member of
/// the boss's teams, so tasks can be assigned to it: the agent accepts each assignment and creates
/// the matching AIOrchestrator task, and completes the Team To Do one when the local task is done.
/// </summary>
internal static class PhoneMissionToolTeamToDo
{
    /// <summary>Name of the agent contact while no mission has named it.</summary>
    public const string DefaultName = "Steward";

    /// <summary>Router the agent connects to when the pairing did not name one.</summary>
    public const string DefaultEntryPoint = "server.tc0.it";

    private const string MissionPrefix = "ttd:";

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static bool _loaded;
    private static string _passphrase = "";
    private static string _userId = "";
    private static string _publicKey = "";
    private static string _displayName = DefaultName;
    private static string _entryPoint = "";

    private static Timer? _timer;
    private static int _ticking;
    private static IdentityService? _identity;
    private static TeamToDoService? _service;
    private static DateTime _lastReconnectUtc = DateTime.MinValue;
    private static DateTime _lastDirectSyncUtc = DateTime.MinValue;
    private static bool _syncRequested;

    private static string DirectoryPath => SandboxPath.Resolve("/.phonemission");
    private static string AgentFile => Path.Combine(DirectoryPath, "agent.json");
    private static string StateFile => Path.Combine(DirectoryPath, "teamtodo-state.json");

    /// <summary>Current name of the agent contact (default "Steward").</summary>
    public static string DisplayName
    {
        get { lock (Sync) { LoadLocked(); return _displayName; } }
    }

    /// <summary>True while the agent still carries the default name and a boss mission may set it.</summary>
    public static bool IsDefaultName
    {
        get { lock (Sync) { LoadLocked(); return IsDefaultNameLocked; } }
    }

    private static bool IsDefaultNameLocked =>
        string.IsNullOrWhiteSpace(_displayName) ||
        string.Equals(_displayName, DefaultName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the saved agent identity and name (idempotent).</summary>
    public static void Load()
    {
        lock (Sync) LoadLocked();
    }

    private static void LoadLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(AgentFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(AgentFile));
            var r = doc.RootElement;
            _passphrase = r.TryGetProperty("passphrase", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            _userId = r.TryGetProperty("userId", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
            _publicKey = r.TryGetProperty("publicKey", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
            _entryPoint = r.TryGetProperty("entryPoint", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
            _displayName = r.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString())
                ? n.GetString()!.Trim()
                : DefaultName;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot read the agent identity ({ex.Message})");
        }
    }

    private static void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var tmp = AgentFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                passphrase = _passphrase,
                userId = _userId,
                publicKey = _publicKey,
                displayName = _displayName,
                entryPoint = _entryPoint
            }, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, AgentFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot save the agent identity ({ex.Message})");
        }
    }

    /// <summary>
    /// Returns the agent identity, creating it on first pairing: the app receives it in the pairing
    /// response and adds it as a contact and as an active member of the boss's teams.
    /// </summary>
    public static (string userId, string displayName, string publicKey)? EnsureIdentity(string? entryPoint)
    {
        lock (Sync)
        {
            LoadLocked();
            if (!string.IsNullOrWhiteSpace(_userId) && !string.IsNullOrWhiteSpace(_publicKey) &&
                !string.IsNullOrWhiteSpace(_passphrase))
                return (_userId, _displayName, _publicKey);
            try
            {
                var ep = string.IsNullOrWhiteSpace(entryPoint) ? DefaultEntryPoint : entryPoint!.Trim();
                using (var identity = IdentityService.Create(ep, null, _displayName))
                {
                    _passphrase = identity.Passphrase;
                    _userId = identity.UserId;
                    _publicKey = identity.PublicKey;
                }

                _entryPoint = ep;
                SaveLocked();
                Log.LogStep($"PhoneMissionTool Team To Do: agent identity created ({_userId}, name '{_displayName}')");
                return (_userId, _displayName, _publicKey);
            }
            catch (Exception ex)
            {
                Log.LogStep($"PhoneMissionTool Team To Do: cannot create the agent identity ({ex.Message})");
                return null;
            }
        }
    }

    /// <summary>Sets the agent name from a mission (only while it is still the default) and renames the contact.</summary>
    public static void SetAgentName(string name, string source)
    {
        var changed = false;
        lock (Sync)
        {
            LoadLocked();
            if (!IsDefaultNameLocked || string.IsNullOrWhiteSpace(name)) return;
            _displayName = name.Trim();
            SaveLocked();
            changed = true;
            Log.LogStep($"PhoneMissionTool Team To Do: agent name set to '{_displayName}' ({source})");
        }

        if (!changed) return;
        var service = _service;
        if (service == null) return;
        try
        {
            service.SetDisplayName(DisplayName);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot rename the contact ({ex.Message})");
        }
    }

    /// <summary>Starts the periodic client (idempotent); it does nothing until the tool is paired.</summary>
    public static void Start()
    {
        lock (Sync)
        {
            if (_timer != null) return;
            LoadLocked();
            _timer = new Timer(_ => TickSafe(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        }
    }

    private static void TickSafe()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            if (string.IsNullOrWhiteSpace(PhoneMissionToolPairing.PairedUserId)) return;
            EnsureConnected();
            var service = _service;
            var identity = _identity;
            if (service == null || identity == null) return;

            if (!identity.IsConnected && DateTime.UtcNow - _lastReconnectUtc > TimeSpan.FromSeconds(15))
            {
                _lastReconnectUtc = DateTime.UtcNow;
                IdentityService.ReEstablishConnection();
            }

            service.Tick();

            if (identity.IsConnected)
            {
                if (!_syncRequested)
                {
                    _syncRequested = true;
                    service.RequestSync();
                }

                // Nothing known yet (the boss added the agent before this side was connected):
                // ask the paired app directly for a snapshot of its teams.
                if (service.State.Teams.Count == 0 &&
                    DateTime.UtcNow - _lastDirectSyncUtc > TimeSpan.FromSeconds(15))
                {
                    _lastDirectSyncUtc = DateTime.UtcNow;
                    RequestSnapshotFromBoss(service);
                }
            }
            else
            {
                _syncRequested = false;
            }

            HandleAssignments(service);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: tick failed ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private static void EnsureConnected()
    {
        if (_service != null) return;
        lock (Sync)
        {
            if (_service != null) return;
            LoadLocked();
            if (string.IsNullOrWhiteSpace(_passphrase)) return;

            var entry = !string.IsNullOrWhiteSpace(_entryPoint)
                ? _entryPoint
                : PhoneMissionToolPairing.PairedEntryPoint ?? DefaultEntryPoint;
            try
            {
                var store = new JsonStateStore(StateFile);
                var previousName = store.Load()?.Me?.DisplayName;
                _identity = IdentityService.Create(entry, _passphrase, _displayName);
                _service = new TeamToDoService(store);
                _service.Connect(_identity.CreateTransport(), _displayName);
                if (!string.IsNullOrWhiteSpace(previousName) &&
                    !string.Equals(previousName, _displayName, StringComparison.Ordinal))
                    _service.SetDisplayName(_displayName);
                Log.LogStep($"PhoneMissionTool Team To Do: agent {_userId} connected to {entry}");
            }
            catch (Exception ex)
            {
                Log.LogStep($"PhoneMissionTool Team To Do: cannot connect ({ex.Message})");
                try { _identity?.Dispose(); } catch { }
                _identity = null;
                _service = null;
            }
        }
    }

    private static void RequestSnapshotFromBoss(TeamToDoService service)
    {
        var bossId = PhoneMissionToolPairing.PairedUserId;
        var bossKey = PhoneMissionToolPairing.PairedPublicKey;
        if (string.IsNullOrWhiteSpace(bossId) || string.IsNullOrWhiteSpace(bossKey)) return;
        var transport = service.Transport;
        if (transport == null) return;
        try
        {
            var envelope = new ProtocolEnvelope
            {
                SenderId = service.MeId,
                SenderName = DisplayName,
                SenderPublicKey = service.State.Me?.PublicKey
            }.WithPayload(new SyncRequestPayload { TeamIds = new List<string>(), FullSnapshot = true });
            transport.Send(new ProtocolRecipient(bossId!, bossKey!), Command.SyncRequest, envelope);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot ask for a snapshot ({ex.Message})");
        }
    }

    internal static void HandleAssignments(TeamToDoService service)
    {
        var me = service.MeId;
        if (string.IsNullOrEmpty(me)) return;

        foreach (var task in service.State.Tasks.ToList())
        {
            var assignment = task.Assignments.FirstOrDefault(a => a.UserId == me);
            if (assignment == null) continue;

            if (assignment.State == AssignmentState.PendingAcceptance)
            {
                try
                {
                    service.AcceptTask(task.TaskId);
                    Log.LogStep($"PhoneMissionTool Team To Do: accepted task '{task.Title}' ({task.TaskId})");
                }
                catch (Exception ex)
                {
                    Log.LogStep($"PhoneMissionTool Team To Do: cannot accept task {task.TaskId} ({ex.Message})");
                    continue;
                }

                try { service.StartTask(task.TaskId); }
                catch (Exception ex) { Log.LogStep($"PhoneMissionTool Team To Do: cannot start task {task.TaskId} ({ex.Message})"); }
            }

            // Simple teams assign directly (Accepted), workflow teams need the acceptance above.
            if (assignment.State is not (AssignmentState.Accepted or AssignmentState.InProgress)) continue;

            var mission = MissionPrefix + task.TaskId;
            var record = TaskStore.LoadAll().FirstOrDefault(t => t.Mission == mission);
            if (record == null)
            {
                var body = $"## Team To Do task\n{task.Title}\n\n{(task.Description ?? "").Trim()}\n";
                var created = TaskStore.Create(task.Title, body, null, null, null, mission,
                    ephemeral: false, requiresSupervisor: false, recurrence: null, out var error);
                if (created == null)
                    Log.LogStep($"PhoneMissionTool Team To Do: task not created ({error})");
                else
                    Log.LogStep($"PhoneMissionTool Team To Do: created AIOrchestrator task {created.Id} for {task.TaskId}");
                continue;
            }

            if (string.IsNullOrWhiteSpace(record.Completed)) continue;
            try
            {
                service.CompleteTask(task.TaskId, "Done by the agent.");
                Log.LogStep($"PhoneMissionTool Team To Do: completed task {task.TaskId}");
            }
            catch (Exception ex)
            {
                Log.LogStep($"PhoneMissionTool Team To Do: cannot complete task {task.TaskId} ({ex.Message})");
            }
        }
    }
}
