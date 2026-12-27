using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Tasks;
using TeamToDo.Core.Domain;
using TeamToDo.Core.Localization;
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
    private static bool _hooks;

    // The progress mirror listens from the moment the class is loaded: the handler only enqueues.
    static PhoneMissionToolTeamToDo() => HookOnce();

    private static readonly object ProgressSync = new();
    private static readonly ConcurrentQueue<string> PendingProgress = new();
    private static readonly ConcurrentQueue<(string TaskId, string Message)> PendingFailures = new();
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(60);

    private static string DirectoryPath => SandboxPath.Resolve("/.phonemission");
    private static string AgentFile => Path.Combine(DirectoryPath, "agent.json");
    private static string StateFile => Path.Combine(DirectoryPath, "teamtodo-state.json");
    private static string ProgressFile => Path.Combine(DirectoryPath, "ttd-progress.json");

    /// <summary>Mirror state of one local task: which Team To Do task it belongs to and what was posted.</summary>
    private sealed class ProgressEntry
    {
        public string? TeamTaskId { get; set; }
        public string? LastUpdated { get; set; }
        public bool Completed { get; set; }
        public DateTime LastPostUtc { get; set; }
        public DateTime LastCommentUtc { get; set; }
    }

    /// <summary>Connection and state summary for the simulations and diagnostics.</summary>
    internal static string DebugStatus => _service == null
        ? _identity == null ? "no identity" : $"identity connected={_identity.IsConnected} userId={_identity.UserId}"
        : $"service connected={_identity?.IsConnected} userId={_identity?.UserId} teams={_service.State.Teams.Count} lists={_service.State.Lists.Count} tasks={_service.State.Tasks.Count} memberships={_service.State.Memberships.Count} me={_service.MeId}";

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
            HookOnce();
            _timer = new Timer(_ => TickSafe(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>Subscribes the progress mirror to the task store and to the scheduler's failures.</summary>
    private static void HookOnce()
    {
        if (_hooks) return;
        _hooks = true;
        TaskStore.Saved += OnTaskSaved;
        TaskSchedulerService.RunFailed += OnRunFailed;
    }

    private static void OnTaskSaved(TaskRecord task)
    {
        if (task?.Mission != null && task.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal))
            PendingProgress.Enqueue(task.Id);
    }

    private static void OnRunFailed(string taskId, string message)
    {
        var record = TaskStore.Load(taskId);
        if (record?.Mission == null || !record.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal)) return;
        PendingFailures.Enqueue((taskId, message));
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
            PullBossComments(service);
            HandleProgress(service);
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
                {
                    Log.LogStep($"PhoneMissionTool Team To Do: task not created ({error})");
                }
                else
                {
                    Log.LogStep($"PhoneMissionTool Team To Do: created AIOrchestrator task {created.Id} for {task.TaskId}");
                    // The creation is not a progress update: adopt it without posting a comment.
                    lock (ProgressSync)
                    {
                        var map = LoadProgress();
                        map[created.Id] = new ProgressEntry { TeamTaskId = task.TaskId, LastUpdated = created.Updated, Completed = false };
                        SaveProgress(map);
                    }
                }
            }
        }
    }

    // ── progress mirror: comments at the end of each run, completion, failures ──

    private static Language AgentLanguage() => (PhoneMissionToolPairing.PairedLanguage ?? "").Trim().ToLowerInvariant() switch
    {
        "it" => Language.It,
        "fr" => Language.Fr,
        "es" => Language.Es,
        "de" => Language.De,
        "ru" => Language.Ru,
        _ => Language.En
    };

    private static Dictionary<string, ProgressEntry> LoadProgress()
    {
        try
        {
            if (!File.Exists(ProgressFile)) return new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase);
            var map = JsonSerializer.Deserialize<Dictionary<string, ProgressEntry>>(File.ReadAllText(ProgressFile), JsonOpts);
            return map == null
                ? new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ProgressEntry>(map, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveProgress(Dictionary<string, ProgressEntry> map)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var tmp = ProgressFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(map, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, ProgressFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot save the progress state ({ex.Message})");
        }
    }

    /// <summary>Posts the queued updates: a comment per finished run, a completion comment and note,
    /// and the reason of a failed run. Rate-limited to one progress comment per task every 60 s.</summary>
    internal static void HandleProgress(TeamToDoService service)
    {
        while (PendingFailures.TryDequeue(out var failure))
        {
            var record = TaskStore.Load(failure.TaskId);
            if (record?.Mission == null || !record.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal)) continue;
            var teamTaskId = record.Mission[MissionPrefix.Length..];
            if (service.Task(teamTaskId) == null) continue;
            TryComment(service, teamTaskId, Localizer.Get(AgentLanguage(), L.AgentFailedHeader, record.Id) + "\n\n" + failure.Message);
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (PendingProgress.TryDequeue(out var id)) ids.Add(id);
        foreach (var id in ids)
            UpdateTaskProgress(service, id);
    }

    private static void UpdateTaskProgress(TeamToDoService service, string localId)
    {
        var record = TaskStore.Load(localId);
        if (record?.Mission == null || !record.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal)) return;
        var teamTaskId = record.Mission[MissionPrefix.Length..];
        if (service.Task(teamTaskId) == null) return;

        var completedNow = record.Completed != null;
        var postCompletion = false;
        var postProgress = false;
        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (!map.TryGetValue(localId, out var entry) || entry == null)
            {
                map[localId] = new ProgressEntry { TeamTaskId = teamTaskId, LastUpdated = record.Updated, Completed = completedNow };
                SaveProgress(map);
                return;
            }

            if (entry.Completed == completedNow &&
                string.Equals(entry.LastUpdated, record.Updated, StringComparison.Ordinal))
                return;

            if (completedNow)
            {
                if (entry.Completed) return;
                postCompletion = true;
            }
            else
            {
                if (DateTime.UtcNow - entry.LastPostUtc < ProgressInterval)
                {
                    // Retried on a later tick: dropping the id would lose the update for good.
                    PendingProgress.Enqueue(localId);
                    return;
                }

                postProgress = true;
            }
        }

        if (postCompletion)
        {
            TryComment(service, teamTaskId, Localizer.Get(AgentLanguage(), L.AgentCompletedHeader, record.Id) + "\n\n" + record.Body.Trim());
            TryComplete(service, teamTaskId, Summary(record));
        }
        else if (postProgress)
        {
            TryComment(service, teamTaskId, Localizer.Get(AgentLanguage(), L.AgentUpdateHeader, record.Id) + "\n\n" + record.Body.Trim());
        }

        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (map.TryGetValue(localId, out var entry) && entry != null)
            {
                entry.TeamTaskId = teamTaskId;
                entry.LastUpdated = record.Updated;
                entry.Completed = completedNow;
                entry.LastPostUtc = DateTime.UtcNow;
                SaveProgress(map);
            }
        }
    }

    /// <summary>Copies the comments the other members wrote on the Team To Do task into the local task
    /// body (deterministic English header), so the next agent run reads them.</summary>
    internal static void PullBossComments(TeamToDoService service)
    {
        var me = service.MeId;
        if (string.IsNullOrEmpty(me)) return;

        List<(string LocalId, string TeamTaskId)> pairs;
        lock (ProgressSync)
        {
            var map = LoadProgress();
            pairs = map.Where(x => !string.IsNullOrWhiteSpace(x.Value?.TeamTaskId))
                .Select(x => (x.Key, x.Value!.TeamTaskId!)).ToList();
        }

        foreach (var (localId, teamTaskId) in pairs)
        {
            var teamTask = service.Task(teamTaskId);
            if (teamTask == null) continue;
            var assignment = teamTask.Assignments.FirstOrDefault(a => a.UserId == me);
            if (assignment == null || assignment.State is AssignmentState.Rejected or AssignmentState.Completed) continue;

            DateTime lastCommentUtc;
            lock (ProgressSync)
            {
                var map = LoadProgress();
                lastCommentUtc = map.TryGetValue(localId, out var e) && e != null ? e.LastCommentUtc : DateTime.MinValue;
            }

            var fresh = teamTask.Comments.Where(c => c.AuthorId != me && c.CreatedUtc > lastCommentUtc)
                .OrderBy(c => c.CreatedUtc).ToList();
            if (fresh.Count == 0) continue;

            var record = TaskStore.Load(localId);
            if (record == null || !string.IsNullOrWhiteSpace(record.Completed)) continue;

            var lines = string.Join("\n", fresh.Select(c =>
                $"- {(string.IsNullOrWhiteSpace(c.AuthorName) ? c.AuthorId : c.AuthorName)} ({c.CreatedUtc:yyyy-MM-dd HH:mm} UTC): {c.Body}"));
            var body = record.Body.TrimEnd();
            body += body.Contains("## Team To Do comments", StringComparison.Ordinal)
                ? "\n" + lines
                : "\n\n## Team To Do comments\n\n" + lines;
            record.Body = body;
            record.Updated = TaskStore.Iso(DateTime.UtcNow);

            var newest = fresh.Max(c => c.CreatedUtc);
            lock (ProgressSync)
            {
                var map = LoadProgress();
                if (!map.TryGetValue(localId, out var entry) || entry == null)
                {
                    entry = new ProgressEntry { TeamTaskId = teamTaskId };
                    map[localId] = entry;
                }

                entry.TeamTaskId = teamTaskId;
                entry.LastUpdated = record.Updated; // the save below must not echo a progress comment
                entry.LastCommentUtc = newest;
                SaveProgress(map);
            }

            if (!TaskStore.Save(record, out var error))
                Log.LogStep($"PhoneMissionTool Team To Do: cannot add the comments to {localId} ({error})");
        }
    }

    private static void TryComment(TeamToDoService service, string teamTaskId, string body)
    {
        try
        {
            service.AddComment(teamTaskId, body);
            Log.LogStep($"PhoneMissionTool Team To Do: comment on {teamTaskId}");
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot comment on {teamTaskId} ({ex.Message})");
        }
    }

    private static void TryComplete(TeamToDoService service, string teamTaskId, string note)
    {
        try
        {
            service.CompleteTask(teamTaskId, note);
            Log.LogStep($"PhoneMissionTool Team To Do: completed task {teamTaskId}");
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot complete task {teamTaskId} ({ex.Message})");
        }
    }

    /// <summary>The outcome section of the task body ("## Esito"), or the whole body, trimmed to 1500 chars.</summary>
    internal static string Summary(TaskRecord record)
    {
        var body = (record.Body ?? "").Trim();
        var index = body.LastIndexOf("## Esito", StringComparison.OrdinalIgnoreCase);
        var text = index >= 0 ? body[(index + "## Esito".Length)..].Trim() : body;
        if (text.Length == 0) text = record.Title;
        return text.Length <= 1500 ? text : text[..1500].TrimEnd() + "…";
    }
}
