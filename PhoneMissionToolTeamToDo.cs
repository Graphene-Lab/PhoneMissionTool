using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Contacts;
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
    private const string CommentsHeader = "## Team To Do comments";

    /// <summary>Clock used by the mirror (injectable so compressed-time tests can advance days at once).</summary>
    internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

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
    private static readonly ConcurrentQueue<string> PendingNoChange = new();
    private static readonly ConcurrentQueue<(string TaskId, string Message)> PendingFailures = new();
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(60);
    private const long MaxAttachmentBytes = 4 * 1024 * 1024;
    private static string? _runUpdatedTaskId;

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
        public bool CompletionCommented { get; set; }
        public DateTime LastPostUtc { get; set; }
        public DateTime LastCommentUtc { get; set; }
        public List<string>? SeenComments { get; set; }
        public string? CommentBlock { get; set; }
        public string? LastPostedHash { get; set; }
        /// <summary>Files already attached to the Team To Do task ("name|length|mtime ticks").</summary>
        public List<string>? AttachedFiles { get; set; }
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
            {
                // A new pairing may name another router: the old connection is dropped so the next
                // tick connects to the new one.
                var wanted = string.IsNullOrWhiteSpace(entryPoint) ? null : entryPoint!.Trim();
                if (wanted != null && !string.Equals(wanted, _entryPoint, StringComparison.OrdinalIgnoreCase))
                {
                    _entryPoint = wanted;
                    SaveLocked();
                    try { _identity?.Dispose(); } catch { }
                    _identity = null;
                    _service = null;
                    _syncRequested = false;
                }

                return (_userId, _displayName, _publicKey);
            }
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

    /// <summary>Runs one tick synchronously (used by the compressed-time tests).</summary>
    internal static void RunTick() => TickSafe();

    /// <summary>Subscribes the progress mirror to the task store and to the scheduler's run events.</summary>
    private static void HookOnce()
    {
        if (_hooks) return;
        _hooks = true;
        TaskStore.RunUpdated += OnRunUpdated;
        TaskSchedulerService.RunFailed += OnRunFailed;
        TaskSchedulerService.RunCompleted += OnRunCompleted;
    }

    private static void OnRunUpdated(TaskRecord task)
    {
        if (task?.Mission == null || !task.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal)) return;
        _runUpdatedTaskId = task.Id;
        PendingProgress.Enqueue(task.Id);
    }

    private static void OnRunFailed(string taskId, string message)
    {
        var record = TaskStore.Load(taskId);
        if (record?.Mission == null || !record.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal)) return;
        PendingFailures.Enqueue((taskId, message));
    }

    private static void OnRunCompleted(string taskId)
    {
        // The session-close update of this run already signalled a save: nothing to say.
        if (string.Equals(_runUpdatedTaskId, taskId, StringComparison.OrdinalIgnoreCase))
        {
            _runUpdatedTaskId = null;
            return;
        }

        var record = TaskStore.Load(taskId);
        if (record?.Mission == null || !record.Mission.StartsWith(MissionPrefix, StringComparison.Ordinal)) return;
        PendingNoChange.Enqueue(taskId);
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

            if (!identity.IsConnected && UtcNow() - _lastReconnectUtc > TimeSpan.FromSeconds(15))
            {
                _lastReconnectUtc = UtcNow();
                identity.Reconnect();
                Log.LogStep($"PhoneMissionTool Team To Do: router connection lost for agent {_userId} — reconnect requested");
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
                    UtcNow() - _lastDirectSyncUtc > TimeSpan.FromSeconds(15))
                {
                    _lastDirectSyncUtc = UtcNow();
                    RequestSnapshotFromBoss(service);
                }
            }
            else
            {
                _syncRequested = false;
            }

            // While the router is unreachable nothing changes in the Team To Do state: the mirror
            // rests (the queues keep the pending updates) instead of rereading the files every tick.
            if (!identity.IsConnected) return;

            HandleAssignments(service);
            PullBossComments(service);
            SyncTeamToDoIds(service);
            HandleChat(service);
            HandleProgress(service);
            NormalizeMappedTasks(service);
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
                _service = new TeamToDoService(store, null, () => UtcNow());
                _service.Connect(_identity.CreateTransport(), _displayName);
                _identity.Context.OnRouterConnectionChange = connected =>
                {
                    // A dropped (or replaced) router session: the next tick re-syncs as soon as the
                    // connection is back and, with nothing known yet, asks the boss for a snapshot.
                    _syncRequested = false;
                    if (connected) _lastDirectSyncUtc = DateTime.MinValue;
                };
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

    /// <summary>True for a Team To Do task the agent can still work on or comment about.</summary>
    private static bool IsOpenForAgent(TaskItem task) =>
        task.State is TaskState.Accepted or TaskState.InProgress or TaskState.Overdue or TaskState.Reopened;

    internal static void HandleAssignments(TeamToDoService service)
    {
        var me = service.MeId;
        if (string.IsNullOrEmpty(me)) return;

        foreach (var task in service.State.Tasks.ToList())
        {
            var assignment = task.Assignments.FirstOrDefault(a => a.UserId == me);
            if (assignment == null) continue;

            var membership = service.State.Memberships.FirstOrDefault(m => m.TeamId == task.TeamId && m.UserId == me);
            var memberActive = membership != null && membership.Status == MembershipStatus.Active;
            var closedByBoss = task.State is TaskState.Cancelled or TaskState.Archived;

            // The task is gone for the agent (cancelled, archived, withdrawn or removed from the
            // team): the local task is closed too, without mirroring a completion the boss did not get.
            if (closedByBoss || !memberActive || assignment.State == AssignmentState.Rejected)
            {
                var reason = closedByBoss
                    ? $"the Team To Do task is {task.State}"
                    : assignment.State == AssignmentState.Rejected ? "the assignment was withdrawn" : "the agent is no longer a member of the team";
                CloseLocalTask(task.TaskId, reason);
                continue;
            }

            if (assignment.State == AssignmentState.Reopened)
            {
                try
                {
                    if (task.State == TaskState.Rejected)
                        service.ReopenTask(task.TaskId);
                    service.StartTask(task.TaskId);
                }
                catch (Exception ex)
                {
                    Log.LogStep($"PhoneMissionTool Team To Do: cannot resume task {task.TaskId} ({ex.Message})");
                    continue;
                }

                var rejection = task.History.FirstOrDefault(h => h.Action == "CompletionRejected")?.Note;
                ReopenLocalTask(task.TaskId, rejection);
            }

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

            var existingLocal = LocalForTeamTask(task.TaskId);
            if (existingLocal != null)
            {
                // The reference contacts of the Team To Do task follow the local mirror: they are
                // what makes the task reach the deterministic phone context (contacts → address
                // book phones → caller id backfill → phone:<digits>). Without them a task about a
                // client stays invisible to the call about that client.
                var wanted = CleanContacts(task.ContactNames);
                if (!wanted.SequenceEqual(existingLocal.Contacts, StringComparer.OrdinalIgnoreCase))
                {
                    existingLocal.Contacts = wanted;
                    existingLocal.Updated = TaskStore.Iso(UtcNow());
                    if (TaskStore.Save(existingLocal, out var syncError))
                        Log.LogStep($"PhoneMissionTool Team To Do: contacts of {existingLocal.Id} synced from {task.TaskId} ({wanted.Count})");
                    else
                        Log.LogStep($"PhoneMissionTool Team To Do: cannot sync the contacts of {existingLocal.Id} ({syncError})");
                }
                continue;
            }
            var body = $"## Team To Do task\n{task.Title}\n\n{(task.Description ?? "").Trim()}\n";
            var created = TaskStore.Create(task.Title, body, null, CleanContacts(task.ContactNames), null, MissionPrefix + task.TaskId,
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

    /// <summary>The local task mirrored onto the given Team To Do task, or null. A stale entry
    /// (local file deleted) is dropped so the assignment is mirrored again.</summary>
    private static TaskRecord? LocalForTeamTask(string teamTaskId)
    {
        string? localId;
        lock (ProgressSync)
        {
            var map = LoadProgress();
            var pair = map.FirstOrDefault(x => string.Equals(x.Value?.TeamTaskId, teamTaskId, StringComparison.Ordinal));
            localId = pair.Key;
            if (localId == null) return null;
            var record = TaskStore.Load(localId);
            if (record == null)
            {
                map.Remove(localId);
                SaveProgress(map);
            }

            return record;
        }
    }

    /// <summary>The Team To Do task a local task is mirrored onto, or null when the local task was
    /// not born from an assignment (e.g. a follow-up task created during a Team To Do session).</summary>
    private static string? MappedTeamTaskId(string localId)
    {
        lock (ProgressSync)
        {
            var map = LoadProgress();
            return map.TryGetValue(localId, out var entry) && entry != null ? entry.TeamTaskId : null;
        }
    }

    /// <summary>Closes a local task because its Team To Do task is no longer the agent's to work on.
    /// The progress entry is marked completed so no completion comment or note is mirrored.</summary>
    private static void CloseLocalTask(string teamTaskId, string reason)
    {
        var record = LocalForTeamTask(teamTaskId);
        if (record == null || !string.IsNullOrWhiteSpace(record.Completed)) return;
        var now = UtcNow();
        record.Completed = TaskStore.Iso(now);
        record.SuspendedUntil = null;
        record.Body = (record.Body.TrimEnd() + "\n\n## Team To Do closure\n\nClosed locally: " + reason + ".\n").Trim();
        record.Updated = TaskStore.Iso(now);
        if (!TaskStore.Save(record, out var error))
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot close {record.Id} ({error})");
            return;
        }

        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (!map.TryGetValue(record.Id, out var entry) || entry == null)
            {
                entry = new ProgressEntry { TeamTaskId = teamTaskId };
                map[record.Id] = entry;
            }

            entry.TeamTaskId = teamTaskId;
            entry.Completed = true;
            entry.CompletionCommented = true;
            entry.LastUpdated = record.Updated;
            SaveProgress(map);
        }

        Log.LogStep($"PhoneMissionTool Team To Do: local task {record.Id} closed ({reason})");
    }

    /// <summary>Reopens the local task after the boss rejected its completion: the next scheduler
    /// pass picks it up again, with the rejection reason appended to the body.</summary>
    private static void ReopenLocalTask(string teamTaskId, string? reason)
    {
        var record = LocalForTeamTask(teamTaskId);
        if (record == null || string.IsNullOrWhiteSpace(record.Completed)) return;
        var now = UtcNow();
        var note = string.IsNullOrWhiteSpace(reason) ? "" : "\n\nReason: " + reason.Trim();
        record.Completed = null;
        record.SuspendedUntil = null;
        record.Body = (record.Body.TrimEnd() + "\n\n## Team To Do rework requested\n\nThe boss rejected the completion; the task is open again." + note).Trim();
        record.Updated = TaskStore.Iso(now);
        if (!TaskStore.Save(record, out var error))
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot reopen {record.Id} ({error})");
            return;
        }

        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (map.TryGetValue(record.Id, out var entry) && entry != null)
            {
                entry.Completed = false;
                entry.CompletionCommented = false;
                entry.LastPostedHash = null;
                entry.LastUpdated = record.Updated;
                SaveProgress(map);
            }
        }

        Log.LogStep($"PhoneMissionTool Team To Do: local task {record.Id} reopened after a completion rejection");
    }

    /// <summary>Posts the queued updates: a comment per finished run, a completion comment and note,
    /// and the reason of a failed run. Rate-limited to one progress comment per task every 60 s.
    /// A failed send keeps the update queued for the next tick.</summary>
    internal static void HandleProgress(TeamToDoService service)
    {
        // Offline: the queues stay as they are (no rereading, no losing) and the next tick retries.
        if (!service.IsConnected) return;

        while (PendingFailures.TryDequeue(out var failure))
        {
            var record = TaskStore.Load(failure.TaskId);
            if (record == null) continue;
            var teamTaskId = MappedTeamTaskId(record.Id);
            if (teamTaskId == null) continue;
            var teamTask = service.Task(teamTaskId);
            if (teamTask == null || !IsOpenForAgent(teamTask)) continue;
            var header = Localizer.Get(AgentLanguage(), L.AgentFailedHeader);
            if (!TryComment(service, teamTaskId, header + "\n\n" + failure.Message))
                PendingFailures.Enqueue(failure);
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (PendingProgress.TryDequeue(out var id)) ids.Add(id);
        foreach (var id in ids)
            UpdateTaskProgress(service, id);

        var quiet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (PendingNoChange.TryDequeue(out var id)) quiet.Add(id);
        foreach (var id in quiet)
            UpdateTaskProgress(service, id, noChange: true);
    }

    private static void UpdateTaskProgress(TeamToDoService service, string localId, bool noChange = false)
    {
        var record = TaskStore.Load(localId);
        if (record == null) return;
        var teamTaskId = MappedTeamTaskId(localId);
        if (teamTaskId == null) return;
        var teamTask = service.Task(teamTaskId);
        if (teamTask == null) return;

        var completedNow = record.Completed != null;
        var hash = completedNow ? null : Hash(ReadableBody(record.Body));
        var postCompletion = false;
        var postProgress = false;
        var postNoChange = false;
        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (!map.TryGetValue(localId, out var entry) || entry == null) return;

            if (completedNow)
            {
                if (entry.Completed) return;
                postCompletion = true;
            }
            else
            {
                // The content already published (or already seen) is not published again, unless
                // the scheduler reported a run that left the task unchanged.
                var sameContent = string.Equals(entry.LastPostedHash, hash, StringComparison.Ordinal);
                if (sameContent && !noChange) return;
                if (UtcNow() - entry.LastPostUtc < ProgressInterval)
                {
                    // Retried on a later tick: dropping the id would lose the update for good.
                    (sameContent ? PendingNoChange : PendingProgress).Enqueue(localId);
                    return;
                }

                postProgress = !sameContent;
                postNoChange = sameContent && noChange;
            }
        }

        if (!service.IsConnected)
        {
            (postCompletion || postProgress ? PendingProgress : PendingNoChange).Enqueue(localId);
            return;
        }

        if (IsOpenForAgent(teamTask))
            MirrorAttachments(service, teamTaskId, record);

        if (postCompletion)
        {
            if (!IsOpenForAgent(teamTask))
            {
                // The Team To Do task is no longer open (already closed or waiting for approval):
                // nothing to mirror, just settle the entry.
                lock (ProgressSync)
                {
                    var map = LoadProgress();
                    if (map.TryGetValue(localId, out var entry) && entry != null)
                    {
                        entry.Completed = true;
                        entry.LastUpdated = record.Updated;
                        SaveProgress(map);
                    }
                }

                return;
            }

            bool commented;
            lock (ProgressSync)
            {
                var map = LoadProgress();
                commented = map.TryGetValue(localId, out var entry) && entry != null && entry.CompletionCommented;
            }

            if (!commented)
            {
                var header = Localizer.Get(AgentLanguage(), L.AgentCompletedHeader);
                if (!TryComment(service, teamTaskId, header + "\n\n" + ReadableBody(record.Body)))
                {
                    PendingProgress.Enqueue(localId);
                    return;
                }

                lock (ProgressSync)
                {
                    var map = LoadProgress();
                    if (map.TryGetValue(localId, out var entry) && entry != null)
                    {
                        entry.CompletionCommented = true;
                        SaveProgress(map);
                    }
                }
            }

            if (!TryComplete(service, teamTaskId, Summary(record)))
            {
                PendingProgress.Enqueue(localId);
                return;
            }
        }
        else if (postProgress || postNoChange)
        {
            if (!IsOpenForAgent(teamTask)) return;
            var header = Localizer.Get(AgentLanguage(), L.AgentUpdateHeader);
            var text = postProgress ? ReadableBody(record.Body) : Localizer.Get(AgentLanguage(), L.AgentNoChange);
            if (!TryComment(service, teamTaskId, header + "\n\n" + text))
            {
                (postProgress ? PendingProgress : PendingNoChange).Enqueue(localId);
                return;
            }

            if (postProgress)
            {
                lock (ProgressSync)
                {
                    var map = LoadProgress();
                    if (map.TryGetValue(localId, out var entry) && entry != null)
                    {
                        entry.LastPostedHash = hash;
                        SaveProgress(map);
                    }
                }
            }
        }

        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (map.TryGetValue(localId, out var entry) && entry != null)
            {
                entry.TeamTaskId = teamTaskId;
                entry.LastUpdated = record.Updated;
                entry.Completed = completedNow;
                entry.LastPostUtc = UtcNow();
                if (!completedNow) entry.CompletionCommented = false;
                SaveProgress(map);
            }
        }

        EnsureCommentsBlock(record, localId);
    }

    /// <summary>Puts back the boss-comment section if the session-close rewrite of the body dropped it.</summary>
    private static void EnsureCommentsBlock(TaskRecord record, string localId)
    {
        string? block;
        lock (ProgressSync)
        {
            var map = LoadProgress();
            block = map.TryGetValue(localId, out var entry) && entry != null ? entry.CommentBlock : null;
        }

        if (string.IsNullOrWhiteSpace(block)) return;
        if ((record.Body ?? "").Contains(CommentsHeader, StringComparison.Ordinal)) return;
        record.Body = (record.Body ?? "").TrimEnd() + "\n\n" + CommentsHeader + "\n\n" + block!.Trim();
        record.Updated = TaskStore.Iso(UtcNow());
        if (!TaskStore.Save(record, out var error))
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot restore the comments of {record.Id} ({error})");
            return;
        }

        lock (ProgressSync)
        {
            var map = LoadProgress();
            if (map.TryGetValue(localId, out var entry) && entry != null)
            {
                entry.LastUpdated = record.Updated;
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
            // A run is writing this task: the comment is pulled on the next tick, after the save.
            if (string.Equals(TaskSchedulerService.CurrentTaskId, localId, StringComparison.OrdinalIgnoreCase)) continue;
            var teamTask = service.Task(teamTaskId);
            if (teamTask == null) continue;
            var assignment = teamTask.Assignments.FirstOrDefault(a => a.UserId == me);
            if (assignment == null || assignment.State is AssignmentState.Rejected or AssignmentState.Completed) continue;

            List<string>? seen;
            DateTime lastCommentUtc;
            lock (ProgressSync)
            {
                var map = LoadProgress();
                var entry = map.TryGetValue(localId, out var e) ? e : null;
                seen = entry?.SeenComments;
                lastCommentUtc = entry?.LastCommentUtc ?? DateTime.MinValue;
            }

            var fresh = teamTask.Comments
                .Where(c => c.AuthorId != me && (seen != null ? !seen.Contains(c.CommentId) : c.CreatedUtc > lastCommentUtc))
                .OrderBy(c => c.CreatedUtc).ToList();
            if (fresh.Count == 0) continue;

            var record = TaskStore.Load(localId);
            if (record == null || !string.IsNullOrWhiteSpace(record.Completed)) continue;

            var lines = string.Join("\n", fresh.Select(c =>
                $"- {(string.IsNullOrWhiteSpace(c.AuthorName) ? c.AuthorId : c.AuthorName)} ({c.CreatedUtc:yyyy-MM-dd HH:mm} UTC): {c.Body}"));
            var body = (record.Body ?? "").TrimEnd();
            body += body.Contains(CommentsHeader, StringComparison.Ordinal)
                ? "\n" + lines
                : "\n\n" + CommentsHeader + "\n\n" + lines;
            record.Body = body;
            record.Updated = TaskStore.Iso(UtcNow());
            if (!TaskStore.Save(record, out var error))
            {
                Log.LogStep($"PhoneMissionTool Team To Do: cannot add the comments to {localId} ({error})");
                continue;
            }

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
                entry.LastUpdated = record.Updated; // the save above must not echo a progress comment
                entry.LastCommentUtc = newest;
                entry.SeenComments ??= new List<string>();
                foreach (var c in fresh)
                    if (!entry.SeenComments.Contains(c.CommentId)) entry.SeenComments.Add(c.CommentId);
                entry.CommentBlock = string.IsNullOrWhiteSpace(entry.CommentBlock)
                    ? lines
                    : entry.CommentBlock!.TrimEnd() + "\n" + lines;
                SaveProgress(map);
            }
        }
    }

    /// <summary>Team To Do owns the lifecycle of a mirrored task: the model cannot pause it
    /// (requires_supervisor, recurrence, a far suspended_until) or rename it away from the title
    /// the boss sees.</summary>
    internal static void NormalizeMappedTasks(TeamToDoService service)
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

        var now = UtcNow();
        var latestAllowed = now + TaskSchedulerService.RetryDelay + TimeSpan.FromMinutes(1);
        foreach (var (localId, teamTaskId) in pairs)
        {
            if (string.Equals(TaskSchedulerService.CurrentTaskId, localId, StringComparison.OrdinalIgnoreCase)) continue;
            var teamTask = service.Task(teamTaskId);
            if (teamTask == null || !IsOpenForAgent(teamTask)) continue;
            var record = TaskStore.Load(localId);
            if (record == null || !string.IsNullOrWhiteSpace(record.Completed)) continue;

            var changed = false;
            if (record.RequiresSupervisor) { record.RequiresSupervisor = false; changed = true; }
            if (!string.IsNullOrWhiteSpace(record.Recurrence)) { record.Recurrence = null; changed = true; }
            if (!string.IsNullOrWhiteSpace(teamTask.Title) &&
                !string.Equals(record.Title, teamTask.Title, StringComparison.Ordinal))
            {
                record.Title = teamTask.Title;
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(record.SuspendedUntil) &&
                DateTimeOffset.TryParse(record.SuspendedUntil, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var until) &&
                until.UtcDateTime > latestAllowed)
            {
                record.SuspendedUntil = TaskStore.Iso(now + TaskSchedulerService.RetryDelay);
                changed = true;
            }

            if (!changed) continue;
            record.Updated = TaskStore.Iso(now);
            if (!TaskStore.Save(record, out var error))
            {
                Log.LogStep($"PhoneMissionTool Team To Do: cannot normalise {localId} ({error})");
                continue;
            }

            lock (ProgressSync)
            {
                var map = LoadProgress();
                if (map.TryGetValue(localId, out var entry) && entry != null)
                {
                    entry.LastUpdated = record.Updated;
                    SaveProgress(map);
                }
            }
        }

        // Entries whose task is closed and settled are dropped so the progress file stays small.
        lock (ProgressSync)
        {
            var map = LoadProgress();
            var stale = map.Where(x => ShouldPrune(service, x.Key, x.Value)).Select(x => x.Key).ToList();
            if (stale.Count == 0) return;
            foreach (var id in stale) map.Remove(id);
            SaveProgress(map);
        }
    }

    private static bool ShouldPrune(TeamToDoService service, string localId, ProgressEntry? entry)
    {
        if (entry == null) return true;
        var record = TaskStore.Load(localId);
        if (record == null) return true;
        if (string.IsNullOrWhiteSpace(record.Completed) || !entry.Completed) return false;
        var teamTask = string.IsNullOrWhiteSpace(entry.TeamTaskId) ? null : service.Task(entry.TeamTaskId!);
        if (teamTask == null) return true;
        return teamTask.State is TaskState.Approved or TaskState.CompletedByAssignees or TaskState.Archived or TaskState.Cancelled;
    }

    /// <summary>Attaches to the Team To Do task the files of the local task that are new or changed.</summary>
    private static void MirrorAttachments(TeamToDoService service, string teamTaskId, TaskRecord record)
    {
        if (record.Files == null || record.Files.Count == 0) return;
        var pending = new List<(string Key, string Path)>();
        lock (ProgressSync)
        {
            var map = LoadProgress();
            var entry = map.TryGetValue(record.Id, out var e) ? e : null;
            if (entry == null) return;
            entry.AttachedFiles ??= new List<string>();
            foreach (var file in record.Files)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                if (!SandboxPath.TryResolve(file, out var full)) continue;
                var info = new FileInfo(full);
                if (!info.Exists || info.Length == 0) continue;
                var key = info.Name + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
                if (entry.AttachedFiles.Contains(key)) continue;
                pending.Add((key, full));
            }
        }

        foreach (var (key, path) in pending)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length > MaxAttachmentBytes)
                {
                    Log.LogStep($"PhoneMissionTool Team To Do: attachment {info.Name} skipped ({info.Length} bytes > {MaxAttachmentBytes})");
                    continue;
                }

                var bytes = File.ReadAllBytes(path);
                service.AddAttachment(teamTaskId, info.Name, info.Extension.TrimStart('.').ToLowerInvariant(), bytes);
                Log.LogStep($"PhoneMissionTool Team To Do: attached {info.Name} ({bytes.Length} bytes) to {teamTaskId}");
                lock (ProgressSync)
                {
                    var map = LoadProgress();
                    if (map.TryGetValue(record.Id, out var entry) && entry != null)
                    {
                        entry.AttachedFiles ??= new List<string>();
                        if (!entry.AttachedFiles.Contains(key)) entry.AttachedFiles.Add(key);
                        SaveProgress(map);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.LogStep($"PhoneMissionTool Team To Do: cannot attach {path} ({ex.Message})");
            }
        }
    }

    /// <summary>Reads the unread chat messages: a message from the paired boss is an instruction for
    /// the open mirrored task (or a new task) and gets a short reply; a message from another Team
    /// To Do contact known to the agent's address book (the card carries the Team To Do id) becomes
    /// a task that concerns that person only. An unknown sender is not answered: Team To Do is
    /// privacy-first and keeps its own address book, and only the boss is entitled to talk to the
    /// agent about everything — a non-qualified person could otherwise make the agent reveal
    /// company data (see also AgentHarness' task index: a non-boss message gets only the tasks of
    /// that person).</summary>
    internal static void HandleChat(TeamToDoService service)
    {
        var boss = PhoneMissionToolPairing.PairedUserId;
        if (string.IsNullOrWhiteSpace(boss)) return;
        var senders = service.State.DirectMessages
            .Where(m => m.ToUserId == service.MeId && m.ReadUtc == null && !string.IsNullOrWhiteSpace(m.FromUserId))
            .Select(m => m.FromUserId)
            .Distinct()
            .ToList();
        foreach (var sender in senders)
        {
            var unread = service.UnreadMessagesFrom(sender);
            if (unread.Count == 0) continue;
            var isBoss = string.Equals(sender, boss, StringComparison.Ordinal);
            var senderName = isBoss ? null : ContactsProvider.FindByTeamToDoId(sender)?.Name;
            if (!isBoss && string.IsNullOrWhiteSpace(senderName))
            {
                Log.LogStep($"PhoneMissionTool Team To Do: chat message from an unknown sender ignored ({sender})");
                service.MarkConversationRead(sender);
                continue;
            }

            foreach (var message in unread)
            {
                var text = (message.Body ?? "").Trim();
                if (text.Length == 0) continue;

                var target = isBoss ? OpenLocalTask(service) : OpenLocalTaskFor(service, senderName!);
                string title;
                if (target != null)
                {
                    target.Body = (target.Body ?? "").TrimEnd() + "\n\n## Team To Do messages\n\n- From " + (isBoss ? "the boss" : senderName) + ": " + text;
                    target.SuspendedUntil = null;
                    target.Updated = TaskStore.Iso(UtcNow());
                    if (!TaskStore.Save(target, out var error))
                    {
                        Log.LogStep($"PhoneMissionTool Team To Do: cannot add the message to {target.Id} ({error})");
                        continue;
                    }

                    title = target.Title;
                }
                else
                {
                    title = text.Replace('\n', ' ');
                    if (title.Length > 60) title = title[..60].TrimEnd() + "…";
                    // The marker mission tells the scheduler chat that this task is a Team To Do chat
                    // message: the boss gets the task index (every open task and the last two closed
                    // ones), another contact gets only the tasks that concern that person.
                    var body = isBoss
                        ? "## Team To Do message\n\nFrom the boss: " + text
                        : "## Team To Do message\n\nFrom " + senderName + " (Team To Do contact, not the boss): " + text;
                    var created = TaskStore.Create(title, body, null, isBoss ? null : new[] { senderName! }, null,
                        TaskStore.TeamToDoChatMission, ephemeral: false, requiresSupervisor: false, recurrence: null, out var error);
                    if (created == null)
                    {
                        Log.LogStep($"PhoneMissionTool Team To Do: cannot create a task from the chat message ({error})");
                        continue;
                    }
                }

                TrySendChat(service, sender, Localizer.Get(AgentLanguage(),
                    target != null ? L.AgentChatReceived : L.AgentChatNewTask, title));
                Log.LogStep($"PhoneMissionTool Team To Do: chat message from {(isBoss ? "the boss" : senderName)} handled ({(target != null ? "task " + target.Id : "new task")})");
            }

            service.MarkConversationRead(sender);
        }
    }

    /// <summary>The open local task that concerns the named person (a chat task of that person or an
    /// open mirrored task whose reference contacts include the name): a non-boss message is added
    /// only to the work of that person, never to another task.</summary>
    private static TaskRecord? OpenLocalTaskFor(TeamToDoService service, string name)
    {
        TaskRecord? best = null;
        foreach (var record in TaskStore.LoadAll())
        {
            if (!string.IsNullOrWhiteSpace(record.Completed)) continue;
            if (!record.Contacts.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase))) continue;
            if (string.Equals(record.Mission, TaskStore.TeamToDoChatMission, StringComparison.OrdinalIgnoreCase))
            {
                if (best == null || string.CompareOrdinal(record.Updated, best.Updated) > 0) best = record;
                continue;
            }
            var teamTaskId = MappedTeamTaskId(record.Id);
            var teamTask = teamTaskId == null ? null : service.Task(teamTaskId);
            if (teamTask != null && IsOpenForAgent(teamTask) && (best == null || string.CompareOrdinal(record.Updated, best.Updated) > 0)) best = record;
        }
        return best;
    }

    /// <summary>Copies the Team To Do user id onto the agent's contacts (the card's teamToDoId) for
    /// the people the agent knows in Team To Do (team members, known contacts) whose full name
    /// matches a contact card. Team To Do is privacy-first and keeps its own address book without
    /// the rich contact data: the two address books are not merged, only this id crosses over, so
    /// the agent can recognise a Team To Do sender (a non-boss contact) and the tasks that concern
    /// that person. A person without a matching card stays unknown and is not answered.</summary>
    internal static void SyncTeamToDoIds(TeamToDoService service)
    {
        try
        {
            var me = service.MeId;
            var people = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in service.State.Memberships)
                if (!string.IsNullOrWhiteSpace(member.UserId) && member.UserId != me && !string.IsNullOrWhiteSpace(member.DisplayName))
                    people[member.UserId] = member.DisplayName.Trim();
            foreach (var known in service.State.KnownUsers)
                if (!string.IsNullOrWhiteSpace(known.UserId) && known.UserId != me && !string.IsNullOrWhiteSpace(known.DisplayName))
                    people[known.UserId] = known.DisplayName.Trim();
            if (people.Count == 0) return;

            foreach (var card in ContactsProvider.LoadAll())
            {
                if (!string.IsNullOrWhiteSpace(card.TeamToDoId)) continue;
                var match = people.FirstOrDefault(p => string.Equals(p.Value, card.Name, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(match.Key)) continue;
                card.TeamToDoId = match.Key;
                if (ContactsProvider.Save(card, null, out var error))
                    Log.LogStep($"PhoneMissionTool Team To Do: contact '{card.Name}' linked to Team To Do id {match.Key}");
                else
                    Log.LogStep($"PhoneMissionTool Team To Do: cannot link contact '{card.Name}' to Team To Do id {match.Key} ({error})");
            }
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: contact link sync failed ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static List<string> CleanContacts(IEnumerable<string>? names) =>
        (names ?? Enumerable.Empty<string>())
            .Select(n => (n ?? "").Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static TaskRecord? OpenLocalTask(TeamToDoService service)
    {
        List<string> ids;
        lock (ProgressSync)
        {
            var map = LoadProgress();
            ids = map.Where(x => !string.IsNullOrWhiteSpace(x.Value?.TeamTaskId)).Select(x => x.Key).ToList();
        }

        TaskRecord? best = null;
        foreach (var id in ids)
        {
            var record = TaskStore.Load(id);
            if (record == null || !string.IsNullOrWhiteSpace(record.Completed)) continue;
            var teamTaskId = MappedTeamTaskId(id);
            var teamTask = teamTaskId == null ? null : service.Task(teamTaskId);
            if (teamTask == null || !IsOpenForAgent(teamTask)) continue;
            if (best == null || string.CompareOrdinal(record.Updated, best.Updated) > 0) best = record;
        }

        return best;
    }

    private static void TrySendChat(TeamToDoService service, string userId, string body)
    {
        if (!service.IsConnected) return;
        try
        {
            service.SendDirectMessage(userId, body);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot reply in chat ({ex.Message})");
        }
    }

    private static bool TryComment(TeamToDoService service, string teamTaskId, string body)
    {
        if (!service.IsConnected) return false;
        try
        {
            service.AddComment(teamTaskId, body);
            Log.LogStep($"PhoneMissionTool Team To Do: comment on {teamTaskId}");
            return true;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot comment on {teamTaskId} ({ex.Message})");
            return false;
        }
    }

    private static bool TryComplete(TeamToDoService service, string teamTaskId, string note)
    {
        if (!service.IsConnected) return false;
        try
        {
            service.CompleteTask(teamTaskId, note);
            Log.LogStep($"PhoneMissionTool Team To Do: completed task {teamTaskId}");
            return true;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool Team To Do: cannot complete task {teamTaskId} ({ex.Message})");
            return false;
        }
    }

    /// <summary>The task body as plain text for the Team To Do app: no markdown heading markers and
    /// no copy of the boss comments.</summary>
    internal static string ReadableBody(string? body)
    {
        var text = (body ?? "").Replace("\r\n", "\n");
        var cut = text.IndexOf("\n" + CommentsHeader, StringComparison.Ordinal);
        if (cut >= 0) text = text[..cut];
        if (text.StartsWith(CommentsHeader, StringComparison.Ordinal)) text = "";

        var sb = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#'))
            {
                var heading = trimmed.TrimStart('#').Trim();
                if (heading.Length == 0) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(heading).Append('\n');
                continue;
            }

            sb.Append(line).Append('\n');
        }

        var result = sb.ToString().Trim();
        while (result.Contains("\n\n\n", StringComparison.Ordinal))
            result = result.Replace("\n\n\n", "\n\n");
        return result;
    }

    private static string Hash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""));
        return Convert.ToHexString(bytes);
    }

    /// <summary>The outcome section of the task body ("## Esito"), or the whole body, trimmed to 1500 chars.</summary>
    internal static string Summary(TaskRecord record)
    {
        var body = (record.Body ?? "").Trim();
        var cut = body.IndexOf("\n" + CommentsHeader, StringComparison.Ordinal);
        if (cut >= 0) body = body[..cut].TrimEnd();
        if (body.StartsWith(CommentsHeader, StringComparison.Ordinal)) body = "";
        var index = body.LastIndexOf("## Esito", StringComparison.OrdinalIgnoreCase);
        var text = index >= 0 ? body[(index + "## Esito".Length)..].Trim() : body;
        if (text.Length == 0) text = record.Title;
        return text.Length <= 1500 ? text : text[..1500].TrimEnd() + "…";
    }
}
