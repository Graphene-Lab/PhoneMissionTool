using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Background;
using AIOrchestrator.Contacts;
using AIOrchestrator.Tasks;

namespace AIOrchestrator.API;

/// <summary>Whether a PhoneMission mission answers a call or places one.</summary>
public enum PhoneMissionMode
{
    /// <summary>The mission answers an incoming call.</summary>
    Incoming,
    /// <summary>The mission places a call to a target number.</summary>
    Outgoing
}

/// <summary>
/// PhoneMission: list, read, create, start and stop missions, read the finished missions with their
/// purpose and transcript, and find PhoneMission on the local network.
/// </summary>
[ToolPurpose(ToolPurpose.Telephony)]
public class PhoneMissionTool : BaseAgentTool, IToolQrSetup, IToolSetup
{
    // IToolQrSetup — the Team To Do pairing code shown by /toolsetup in the host TUI. Implemented
    // explicitly so the setup members stay out of the agent-facing public surface.
    string IToolQrSetup.SetupName => "PhoneMissionTool — Team To Do";

    string IToolQrSetup.SetupStatus => PhoneMissionToolPairing.Status;

    string? IToolQrSetup.GetSetupCode()
    {
        try { return PhoneMissionToolPairing.EnsureCode(); }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: pairing code not available — {ex.Message}");
            return null;
        }
    }

    // IToolSetup — the PhoneMission connection, asked by /toolsetup in the host TUI: URL and token
    // saved in PersistentData\phonemissiontool.json, validated against GET /status before saving.
    string IToolSetup.SetupName => "PhoneMissionTool — PhoneMission";

    bool IToolSetup.IsConfigured => PhoneMissionClient.IsConfigured;

    string IToolSetup.SetupStatus => PhoneMissionClient.ConnectionStatus;

    IReadOnlyList<SetupQuestion> IToolSetup.GetSetupQuestions() => new[]
    {
        new SetupQuestion
        {
            Key = "url",
            Label = "PhoneMission API URL",
            Kind = SetupQuestionKind.Url,
            Required = false,
            Default = PhoneMissionClient.UrlForSetup(),
            Help = "http://host:8787 — leave empty for local PhoneMission or LAN discovery",
        },
        new SetupQuestion
        {
            Key = "token",
            Label = "PhoneMission API token",
            Kind = SetupQuestionKind.Secret,
            Required = false,
            Default = PhoneMissionClient.TokenForSetup(),
            Help = "X-PhoneMission-Token — leave empty when the API has no token",
        },
    };

    SetupResult IToolSetup.ApplySetup(IReadOnlyDictionary<string, string> answers)
    {
        try
        {
            var url = answers != null && answers.TryGetValue("url", out var u) ? (u ?? "").Trim() : "";
            var token = answers != null && answers.TryGetValue("token", out var t) ? (t ?? "").Trim() : "";
            if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            {
                Log.LogStep($"PhoneMissionTool setup: rejected — URL not valid: {url}");
                return SetupResult.Failure($"URL not valid: {url}");
            }
            if (url.Length > 0)
            {
                var error = PhoneMissionClient.TestConnectionAsync(url, token, CancellationToken.None).GetAwaiter().GetResult();
                if (error != null)
                {
                    Log.LogStep($"PhoneMissionTool setup: connection test failed for {url} — {error}");
                    return SetupResult.Failure(error);
                }
            }
            PhoneMissionToolSettings.Save(url, token);
            PhoneMissionToolSettings.Reload();
            Log.LogStep($"PhoneMissionTool setup: saved url='{(url.Length > 0 ? url : "(auto)")}', token={(token.Length > 0 ? "set" : "empty")}");
            return SetupResult.Success(PhoneMissionClient.ConnectionStatus);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool setup: failed ({ex.GetType().Name}: {ex.Message})");
            return SetupResult.Failure(ex.Message);
        }
    }

    // Connection: local when PhoneMission runs on this machine (PHONEMISSION_ROOT /
    // Setup.PhoneMissionRoot), remote when the tool's settings file or Setup.PhoneMissionUrl sets
    // an address (PhoneMission's LAN API, token from the file or Setup.PhoneMissionToken),
    // otherwise discovered with mDNS. The background poll is a BackgroundLoops source: it runs
    // only during a quiet period, one sequential LLM call per mission.

    /// <summary>Background poll interval in seconds (default 60).</summary>
    internal static int PollSeconds { get; set; } = 60;

    /// <summary>Test seam: replaces the LLM triage of a finished mission (index, entry, token) →
    /// raw JSON answer.</summary>
    internal static Func<int, CompletedEntry, CancellationToken, Task<string?>>? TriageOverride { get; set; }

    /// <summary>Model provider for the triage (default: the scheduler provider or the configured one).</summary>
    internal static string? Provider { get; set; }

    /// <summary>Target and JSON of the caller context last pushed to PhoneMission (unchanged entries
    /// to the same target are not sent again at every poll).</summary>
    private static string? _lastCallerContextKey;

    /// <summary>1 while a debounced push of the caller context after a task save is pending.</summary>
    private static int _callerContextPushPending;
    private static bool _callerContextHook;

    static PhoneMissionTool() => RegisterBackgroundSource();

    /// <summary>Registers the completed-missions poll with <see cref="BackgroundLoops"/>
    /// (idempotent by source name); the static constructor calls it when the plugin type is first loaded.</summary>
    internal static void RegisterBackgroundSource()
    {
        if (!Setup.BackgroundLoopsEnabled) return;
        BackgroundLoops.RegisterSource("PhoneMissionTool", PollSeconds, _ => PollAsync(CancellationToken.None));
        PhoneMissionToolTeamToDo.Start();
        if (_callerContextHook) return;
        _callerContextHook = true;
        // A task saved between two polls (created, completed, edited) refreshes the caller context at
        // once: the next call must not get a task that is already closed. The handler only schedules.
        TaskStore.Saved += _ => ScheduleCallerContextPush();
    }

    /// <summary>Schedules one debounced caller-context push (1.5 s) after a task save, when background
    /// loops are enabled; a burst of saves produces one push. Never throws.</summary>
    private static void ScheduleCallerContextPush()
    {
        if (!Setup.BackgroundLoopsEnabled) return;
        if (Interlocked.Exchange(ref _callerContextPushPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                Interlocked.Exchange(ref _callerContextPushPending, 0);
                await PushCallerContextAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _callerContextPushPending, 0);
                Log.LogStep($"PhoneMissionTool: caller context push after save failed ({ex.GetType().Name}: {ex.Message})");
            }
        });
    }

    // ─────────────────────────────────────────────────────────────
    //  Agent-facing methods
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Lists the PhoneMission missions (name, purpose, mode, automaticContext).
    /// </summary>
    /// <returns>A JSON array of mission summaries, or an "Error: ..." message.</returns>
    public string ListMissions()
    {
        Log.LogStep("PhoneMissionTool.ListMissions: entry");
        try
        {
            var result = ErrorAware(PhoneMissionClient.ListMissionsAsync(CancellationToken.None).GetAwaiter().GetResult());
            Log.LogStep($"PhoneMissionTool.ListMissions: returned {result.Length} characters");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.ListMissions: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot list missions ({ex.Message})";
        }
    }

    /// <summary>
    /// Returns one mission in full: purpose, role, context, prompt, mode and automaticContext.
    /// </summary>
    /// <param name="name">The mission folder name (as returned by list_missions).</param>
    /// <returns>The mission as JSON, or an "Error: ..." message when not found.</returns>
    public string GetMission(string name)
    {
        Log.LogStep($"PhoneMissionTool.GetMission: name='{name}'");
        try
        {
            var result = ErrorAware(PhoneMissionClient.GetMissionAsync(name, CancellationToken.None).GetAwaiter().GetResult());
            Log.LogStep($"PhoneMissionTool.GetMission: returned {result.Length} characters");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.GetMission: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot read mission '{name}' ({ex.Message})";
        }
    }

    /// <summary>
    /// Creates a new PhoneMission mission. Use it for a mission to make a call in a second time:
    /// outgoing with a target number and an ephemeral purpose. The mission is created only — call
    /// start_mission to run it.
    /// </summary>
    /// <param name="name">Folder name of the mission (letters, digits, dashes).</param>
    /// <param name="purpose">The mission's purpose (recommended; shown with the transcript so the task knows the goal).</param>
    /// <param name="role">The character's role: who it is and how it speaks.</param>
    /// <param name="context">What the character must know before the call.</param>
    /// <param name="prompt">Optional opening instruction.</param>
    /// <param name="mode">Whether the mission answers a call (incoming, default) or places one (outgoing).</param>
    /// <param name="targets">Optional JSON array of targets for an outgoing mission, e.g. [{"number":"+393331234567","name":"Mario Rossi"}].</param>
    /// <param name="automaticContext">Whether contact context may be provided during the call (default true).</param>
    /// <returns>The created mission as JSON, or an "Error: ..." message.</returns>
    public string CreateMission(string name, string purpose, string role, string context, string prompt = "", PhoneMissionMode mode = PhoneMissionMode.Incoming, string targets = "", bool automaticContext = true)
    {
        Log.LogStep($"PhoneMissionTool.CreateMission: name='{name}', mode={mode}");
        try
        {
            var modeText = mode == PhoneMissionMode.Outgoing ? nameof(PhoneMissionMode.Outgoing).ToLowerInvariant() : nameof(PhoneMissionMode.Incoming).ToLowerInvariant();
            var result = ErrorAware(PhoneMissionClient.CreateMissionAsync(name, purpose, role, context, prompt, modeText, targets, automaticContext, CancellationToken.None).GetAwaiter().GetResult());
            if (result.StartsWith("Error:", StringComparison.Ordinal)) { Log.LogStep($"PhoneMissionTool.CreateMission: failed — {result}"); return result; }
            Log.LogStep($"PhoneMissionTool.CreateMission: created '{name}'");
            return JsonSerializer.Serialize(new { created = name }, ClientJson);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.CreateMission: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot create mission '{name}' ({ex.Message})";
        }
    }

    /// <summary>
    /// Starts a mission on the running PhoneMission reception: answers the next call with it, or
    /// dials the number when given. Use it for a disposable callback mission created to give a
    /// person an answer.
    /// </summary>
    /// <param name="name">The mission folder name to start.</param>
    /// <param name="number">Optional number to dial (outgoing); omit to answer the next incoming call.</param>
    /// <returns>The PhoneMission reply as JSON, or an "Error: ..." message.</returns>
    public string StartMission(string name, string number = "")
    {
        Log.LogStep($"PhoneMissionTool.StartMission: name='{name}', number='{number}'");
        try
        {
            var result = ErrorAware(PhoneMissionClient.StartMissionAsync(name, number, CancellationToken.None).GetAwaiter().GetResult());
            Log.LogStep($"PhoneMissionTool.StartMission: {result}");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.StartMission: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot start mission '{name}' ({ex.Message})";
        }
    }

    /// <summary>
    /// Stops the session running on the PhoneMission reception: the call is ended cleanly and the
    /// reception stays up, waiting for the next call.
    /// </summary>
    /// <returns>The PhoneMission reply as JSON, or an "Error: ..." message.</returns>
    public string StopMission()
    {
        Log.LogStep("PhoneMissionTool.StopMission: entry");
        try
        {
            var result = ErrorAware(PhoneMissionClient.StopMissionAsync(CancellationToken.None).GetAwaiter().GetResult());
            Log.LogStep($"PhoneMissionTool.StopMission: {result}");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.StopMission: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot stop the running mission ({ex.Message})";
        }
    }

    /// <summary>
    /// Searches the local network for a PhoneMission API and returns its URL. Use it when
    /// PhoneMission runs on another machine and no URL is configured.
    /// </summary>
    /// <param name="timeoutSeconds">How long to wait for an answer, in seconds (default 3).</param>
    /// <returns>JSON {found, url}, or an "Error: ..." message.</returns>
    public string DiscoverPhoneMission(int timeoutSeconds = 3)
    {
        Log.LogStep($"PhoneMissionTool.DiscoverPhoneMission: timeout={timeoutSeconds}s");
        try
        {
            PhoneMissionDiscovery.ResetCache();
            var found = PhoneMissionDiscovery.Find(Math.Max(1, timeoutSeconds) * 1000);
            var result = JsonSerializer.Serialize(new
            {
                found = found != null,
                url = found == null ? null : $"http://{found.Value.host}:{found.Value.port}"
            }, ClientJson);
            Log.LogStep($"PhoneMissionTool.DiscoverPhoneMission: {result}");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.DiscoverPhoneMission: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: the network search failed ({ex.Message})";
        }
    }

    /// <summary>
    /// Returns the PhoneMission status: name, contacts layout, and whether PhoneMission is reached
    /// remotely.
    /// </summary>
    /// <returns>The status as JSON, or an "Error: ..." message.</returns>
    public string GetStatus()
    {
        Log.LogStep("PhoneMissionTool.GetStatus: entry");
        try
        {
            var raw = ErrorAware(PhoneMissionClient.StatusAsync(CancellationToken.None).GetAwaiter().GetResult());
            if (raw.StartsWith("Error:", StringComparison.Ordinal)) return raw;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "PhoneMission";
            var unified = root.TryGetProperty("unifiedContacts", out var u) && u.ValueKind is JsonValueKind.True or JsonValueKind.False && u.GetBoolean();
            var remote = root.TryGetProperty("remote", out var r) && r.ValueKind == JsonValueKind.True;
            var result = JsonSerializer.Serialize(new { name, unifiedContacts = unified, remote }, ClientJson);
            Log.LogStep($"PhoneMissionTool.GetStatus: {result}");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.GetStatus: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot read the PhoneMission status ({ex.Message})";
        }
    }

    /// <summary>
    /// Returns the finished missions (newest last) with their purpose and — when
    /// includeConversation is true — the conversation text of each.
    /// </summary>
    /// <param name="limit">How many of the most recent missions to return (default 10).</param>
    /// <param name="includeConversation">Include the conversation text (default true).</param>
    /// <returns>A JSON array of finished missions, or an "Error: ..." message.</returns>
    public string GetCompletedMissions(int limit = 10, bool includeConversation = true)
    {
        Log.LogStep($"PhoneMissionTool.GetCompletedMissions: limit={limit}, includeConversation={includeConversation}");
        try
        {
            var entries = PhoneMissionClient.GetCompletedAsync(CancellationToken.None).GetAwaiter().GetResult();
            var take = limit <= 0 ? entries.Count : Math.Min(limit, entries.Count);
            var start = Math.Max(0, entries.Count - take);
            var result = new List<object>();
            for (var i = start; i < entries.Count; i++)
            {
                var entry = entries[i];
                string? conversation = null;
                if (includeConversation)
                    conversation = PhoneMissionClient.GetConversationAsync(i, entry, CancellationToken.None).GetAwaiter().GetResult();
                result.Add(new
                {
                    index = i,
                    entry.Mission,
                    entry.Purpose,
                    entry.Started,
                    entry.Ended,
                    entry.CallerTurns,
                    entry.IsBoss,
                    entry.Note,
                    conversation
                });
            }
            var json = JsonSerializer.Serialize(result, ClientJson);
            Log.LogStep($"PhoneMissionTool.GetCompletedMissions: returned {result.Count} mission(s)");
            return json;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool.GetCompletedMissions: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: cannot read the finished missions ({ex.Message})";
        }
    }

    /// <summary>Turns a JSON {"error": "..."} answer into an "Error: ..." return (the checklist
    /// requires failures to start with "Error:"), leaving any other JSON untouched.</summary>
    private static string ErrorAware(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "Error: empty answer from PhoneMission.";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                var detail = doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? " — " + d.GetString() : "";
                return "Error: " + error.GetString() + detail;
            }
        }
        catch (JsonException) { /* not JSON: return as it is */ }
        return json;
    }

    internal static readonly JsonSerializerOptions ClientJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ─────────────────────────────────────────────────────────────
    //  Background poll: finished missions → tasks
    // ─────────────────────────────────────────────────────────────

    /// <summary>Polls the finished missions once, triages the new ones with one sequential LLM call
    /// each and creates/updates the tasks. Returns the number of new missions processed. Never throws.</summary>
    internal static async Task<int> PollAsync(CancellationToken ct)
    {
        try
        {
            await PushCallerContextAsync(ct).ConfigureAwait(false);
            var entries = await PhoneMissionClient.GetCompletedAsync(ct).ConfigureAwait(false);
            if (entries.Count == 0) return 0;
            var processed = LoadProcessed();
            var pendingOutbox = await PhoneMissionClient.GetPendingOutboxAsync(ct).ConfigureAwait(false);
            var count = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var entry = entries[i];
                MaybeNameAgentFromBossMission(entry);
                var key = KeyOf(entry);
                if (processed.Contains(key))
                {
                    if (pendingOutbox.Contains(key)) await PhoneMissionClient.AckOutboxAsync(key, ct).ConfigureAwait(false);
                    continue;
                }

                var conversation = await PhoneMissionClient.GetConversationAsync(i, entry, ct).ConfigureAwait(false);
                string? answer;
                if (TriageOverride != null)
                    answer = await TriageOverride(i, entry, ct).ConfigureAwait(false);
                else
                    answer = TriageWithLlm(entry, conversation);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' triage gave no answer — retried at the next poll");
                    break;
                }
                var triage = ParseTriage(answer);
                if (triage == null)
                {
                    Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' triage answer was not valid JSON — retried at the next poll");
                    break;
                }
                Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' triaged — legitimate={triage.Legitimate}, actionRequired={triage.ActionRequired}, title='{triage.Title ?? ""}'");
                if (triage.Legitimate && triage.ActionRequired)
                    ApplyTriage(entry, triage);
                processed.Add(key);
                SaveProcessed(processed);
                if (pendingOutbox.Contains(key)) await PhoneMissionClient.AckOutboxAsync(key, ct).ConfigureAwait(false);
                count++;
            }
            if (count > 0)
            {
                Log.LogStep($"PhoneMissionTool: poll — {count} new mission(s) processed, {entries.Count} completed listed");
                // The triage may have created or updated tasks: refresh the caller context at once.
                await PushCallerContextAsync(ct).ConfigureAwait(false);
            }
            return count;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: poll failed ({ex.GetType().Name}: {ex.Message})");
            return 0;
        }
    }

    /// <summary>Pushes to PhoneMission the deterministic context of the open tasks, keyed by caller
    /// id and by surname, so a phone mission gives the voice agent the tasks about the person on the
    /// line. Only when the entries changed; never throws.</summary>
    internal static async Task<bool> PushCallerContextAsync(CancellationToken ct)
    {
        try
        {
            // Open tasks created before caller ids existed get them from the address book of their contacts.
            var backfilled = TaskStore.BackfillCallerIds(name =>
                ContactsProvider.FindByNameOrKey(name, null).SelectMany(c => c.Phones).Select(p => p.Number));
            if (backfilled > 0) Log.LogStep($"PhoneMissionTool: caller ids backfilled on {backfilled} task(s)");
            var entries = TaskStore.CallerContextEntries();
            var key = PhoneMissionClient.TargetKey + "|" + JsonSerializer.Serialize(entries);
            if (key == _lastCallerContextKey) return false;
            if (!await PhoneMissionClient.ReplaceCallerContextAsync(entries, ct).ConfigureAwait(false)) return false;
            _lastCallerContextKey = key;
            Log.LogStep($"PhoneMissionTool: caller context pushed to {PhoneMissionClient.TargetKey} — {entries.Count} key(s), {entries.Values.Sum(v => v.Length)} chars");
            return true;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: caller context push failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    internal sealed class TriageResult
    {
        public bool Legitimate { get; set; }
        public bool ActionRequired { get; set; }
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public List<string>? NameOrKeys { get; set; }
        public List<string>? Contacts { get; set; }
    }

    internal static TriageResult? ParseTriage(string answer)
    {
        var json = answer ?? "";
        Utility.RemoveFencesEncapsulationAndFixTrim(ref json);
        try
        {
            var result = JsonSerializer.Deserialize<TriageResult>(json, ClientJson);
            if (result == null) return null;
            if (result.ActionRequired && string.IsNullOrWhiteSpace(result.Title)) return null;
            return result;
        }
        catch (JsonException) { return null; }
    }

    internal static void ApplyTriage(CompletedEntry entry, TriageResult triage)
    {
        var now = DateTime.UtcNow;
        var contacts = triage.Contacts ?? new List<string>();
        var keys = (triage.NameOrKeys ?? new List<string>())
            .Select(k => (k ?? "").Trim()).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        keys = SessionCloseUpdater.StripPersonNames(keys, contacts);

        var source = $"PhoneMission \"{entry.Mission}\" — {entry.Purpose} ({entry.Started})";
        if (entry.IsBoss) source += " — call with the boss";
        var summary = (triage.Summary ?? "").Trim();
        var callerId = PhoneNumbers.Normalize(entry.Caller);
        var existing = TaskStore.LoadAll().FirstOrDefault(t =>
            t.NameOrKeys.Any(k => keys.Any(x => string.Equals(k, x, StringComparison.OrdinalIgnoreCase))));
        if (existing != null)
        {
            existing.Body = (existing.Body.TrimEnd() + "\n\n## Aggiornamento\n" + source + "\n" + summary).Trim();
            existing.Updated = TaskStore.Iso(now);
            foreach (var k in keys)
                if (!existing.NameOrKeys.Any(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase))) existing.NameOrKeys.Add(k);
            if (callerId.Length > 0 && !existing.CallerIds.Any(c => PhoneNumbers.SameNumber(c, callerId))) existing.CallerIds.Add(callerId);
            TaskStore.Save(existing, out _);
            Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' updated task {existing.Id} (caller={(callerId.Length > 0 ? callerId : "none")})");
            return;
        }

        var body = "## Stato attuale\n" + source + "\n\n" + summary + "\n\n## Cosa è stato fatto\n\n## Cosa c'è da fare\n" + summary;
        var task = TaskStore.Create(triage.Title ?? entry.Mission, body, keys, contacts, null, entry.Mission,
            ephemeral: false, requiresSupervisor: false, recurrence: null,
            callerIds: callerId.Length > 0 ? new[] { callerId } : null, out var error);
        if (task == null) Log.LogStep($"PhoneMissionTool: task not created ({error})");
        else Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' created task {task.Id} (caller={(callerId.Length > 0 ? callerId : "none")})");
    }

    /// <summary>
    /// Names the agent from a finished mission where the boss authenticated with the access word:
    /// only while the agent still carries the default name (a later mission never renames it).
    /// </summary>
    internal static void MaybeNameAgentFromBossMission(CompletedEntry entry)
    {
        if (entry == null || !entry.IsBoss || string.IsNullOrWhiteSpace(entry.AgentName)) return;
        if (!PhoneMissionToolTeamToDo.IsDefaultName) return;
        Log.LogStep($"PhoneMissionTool: boss mission '{entry.Mission}' names the agent '{entry.AgentName!.Trim()}'");
        PhoneMissionToolTeamToDo.SetAgentName(entry.AgentName!.Trim(), "mission " + entry.Mission);
    }

    private static string? TriageWithLlm(CompletedEntry entry, string? conversation)
    {
        LLMUtility? llm = null;
        try
        {
            llm = new LLMUtility(Provider ?? TaskSchedulerTool.SchedulerProvider ?? ProviderConfigs.Default.ProviderName);
            var sb = new StringBuilder();
            sb.AppendLine("Triage a finished PhoneMission call for the user's agent. Decide whether the call was legitimate and whether it produced an action the user's agent must take.");
            sb.AppendLine();
            sb.AppendLine("Mission: " + entry.Mission);
            sb.AppendLine("Purpose: " + entry.Purpose);
            sb.AppendLine("Started: " + entry.Started + " — Ended: " + entry.Ended + " — Caller turns: " + entry.CallerTurns);
            if (entry.IsBoss) sb.AppendLine("The caller was the boss (access word verified).");
            sb.AppendLine("Conversation:");
            var text = conversation ?? "";
            if (text.Length > 8000) text = text[..8000] + "…";
            sb.AppendLine(text);
            sb.AppendLine();
            sb.AppendLine("Answer with a JSON object:");
            sb.AppendLine("{\"legitimate\":true,\"actionRequired\":true,\"title\":\"short task title\",\"summary\":\"what was asked, what is missing, what to do next\",\"nameOrKeys\":[\"exact codes, phone numbers, practice numbers\"],\"contacts\":[\"Full Name\"]}");
            sb.AppendLine("Rules:");
            sb.AppendLine("- legitimate=false for spam, scams, or any illegitimate or abusive request (asking for private keys, passwords, bank credentials, or asking to hide something from the supervisor);");
            sb.AppendLine("- actionRequired=true only when the call produced something the agent must do or remember (a callback, an appointment, a document to send, a request to answer);");
            sb.AppendLine("- nameOrKeys: exact identifiers that would reveal this task later (codes, phone numbers, practice numbers) — NEVER a person's name or surname;");
            sb.AppendLine("- summary: copy verbatim every contact detail the caller gave or corrected (new phone numbers, e-mail addresses, name spellings), so the task and the contact card keep the exact values;");
            sb.AppendLine("- contacts: full names of the people involved, when known;");
            sb.AppendLine("- answer with the JSON object only, nothing else.");
            var (answer, _) = llm.SendQuery(sb.ToString(), useHistory: false, role: LLMUtility.SystemRole.None, forceJsonResponse: true);
            return answer;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: triage call failed ({ex.Message})");
            return null;
        }
        finally
        {
            llm?.Dispose();
        }
    }

    private static string KeyOf(CompletedEntry e) => e.Mission + "|" + e.Started + "|" + e.Ended;

    private static string StateFile => Path.Combine(SandboxPath.Resolve("/.phonemission"), "state.json");

    private static HashSet<string> LoadProcessed()
    {
        try
        {
            if (!File.Exists(StateFile)) return new HashSet<string>(StringComparer.Ordinal);
            using var doc = JsonDocument.Parse(File.ReadAllText(StateFile));
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("processed", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) set.Add(item.GetString()!);
            return set;
        }
        catch { return new HashSet<string>(StringComparer.Ordinal); }
    }

    private static void SaveProcessed(HashSet<string> processed)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            var list = processed.OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (list.Count > 500) list = list.Skip(list.Count - 500).ToList();
            var tmp = StateFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { processed = list }, ClientJson));
            File.Move(tmp, StateFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: cannot save state ({ex.Message})");
        }
    }

    private static string StripFence(string? text)
    {
        var t = (text ?? "").Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var firstNewline = t.IndexOf('\n');
        if (firstNewline < 0) return t;
        t = t[(firstNewline + 1)..];
        var end = t.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) t = t[..end];
        return t.Trim();
    }
}

/// <summary>One entry of missions_completed.json as the tool reads it.</summary>
public sealed class CompletedEntry
{
    /// <summary>Mission name.</summary>
    public string Mission { get; set; } = "";
    /// <summary>Mission purpose.</summary>
    public string Purpose { get; set; } = "";
    /// <summary>Conversation log path, when written.</summary>
    public string? ConversationFile { get; set; }
    /// <summary>Start, ISO 8601.</summary>
    public string Started { get; set; } = "";
    /// <summary>End, ISO 8601.</summary>
    public string Ended { get; set; } = "";
    /// <summary>Number of counterparty turns.</summary>
    public int CallerTurns { get; set; }
    /// <summary>True when the access word was verified in the first six counterparty turns.</summary>
    public bool IsBoss { get; set; }
    /// <summary>The name the character played (mission.json agentName or the role's first sentence).</summary>
    public string? AgentName { get; set; }
    /// <summary>Free note.</summary>
    public string? Note { get; set; }
    /// <summary>Counterparty phone number of the call (the caller for an incoming call, the dialled
    /// number for an outgoing one): becomes the caller id of the task the triage creates.</summary>
    public string? Caller { get; set; }
}

/// <summary>The PhoneMission connection: HTTP when the tool's settings file or
/// <see cref="Setup.PhoneMissionUrl"/> sets an address, the local root otherwise.</summary>
internal static class PhoneMissionClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly JsonSerializerOptions JsonOpts = PhoneMissionTool.ClientJson;

    /// <summary>Address from the tool's settings file first, then the legacy global Setup.</summary>
    private static string? ConfiguredUrl => !string.IsNullOrWhiteSpace(PhoneMissionToolSettings.Url)
        ? PhoneMissionToolSettings.Url
        : Setup.PhoneMissionUrl;

    private static string? ConfiguredToken => !string.IsNullOrWhiteSpace(PhoneMissionToolSettings.Token)
        ? PhoneMissionToolSettings.Token
        : Setup.PhoneMissionToken;

    private static bool IsRemote => !string.IsNullOrWhiteSpace(ConfiguredUrl) || DiscoveredUrl() != null;

    /// <summary>Where a push would go (URL or root), part of the unchanged-push cache key.</summary>
    public static string TargetKey => IsRemote ? "url:" + BaseUrl : "root:" + (Root ?? "");
    private static string BaseUrl => !string.IsNullOrWhiteSpace(ConfiguredUrl)
        ? ConfiguredUrl!.TrimEnd('/')
        : (DiscoveredUrl() ?? "").TrimEnd('/');
    private static string? Root => !string.IsNullOrWhiteSpace(Setup.PhoneMissionRoot)
        ? Setup.PhoneMissionRoot
        : Environment.GetEnvironmentVariable("PHONEMISSION_ROOT");

    /// <summary>True when an address or a local root is known (or mDNS already found one): no network call.</summary>
    public static bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ConfiguredUrl) || Root != null || PhoneMissionDiscovery.Cached != null;

    /// <summary>One-line connection state for /toolsetup.</summary>
    public static string ConnectionStatus
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ConfiguredUrl))
                return $"ok — {ConfiguredUrl} (remote)";
            if (Root != null)
                return $"ok — local root {Root}";
            if (PhoneMissionDiscovery.Cached is { } found)
                return $"ok — discovered http://{found.host}:{found.port}";
            return "to be configured — no PhoneMission address (remote API URL and token)";
        }
    }

    /// <summary>Pre-filled URL for the setup form: the saved address, else the discovered one.</summary>
    public static string UrlForSetup()
    {
        if (!string.IsNullOrWhiteSpace(ConfiguredUrl)) return ConfiguredUrl!;
        var found = PhoneMissionDiscovery.Cached ?? PhoneMissionDiscovery.Find(1500);
        return found == null ? "" : $"http://{found.Value.host}:{found.Value.port}";
    }

    /// <summary>Pre-filled token for the setup form.</summary>
    public static string TokenForSetup() => ConfiguredToken ?? "";

    /// <summary>Checks that the API answers at <paramref name="url"/> with <paramref name="token"/>: null when ok, else the reason.</summary>
    public static async Task<string?> TestConnectionAsync(string url, string? token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + "/status");
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.TryAddWithoutValidation("X-PhoneMission-Token", token);
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                Log.LogStep($"PhoneMissionClient: connection test ok — {url}");
                return null;
            }
            var reason = response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? $"PhoneMission refused the token (HTTP 401) at {url}"
                : $"PhoneMission answered HTTP {(int)response.StatusCode} at {url}";
            Log.LogStep($"PhoneMissionClient: connection test failed — {reason}");
            return reason;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionClient: connection test failed at {url} ({ex.GetType().Name}: {ex.Message})");
            return $"cannot reach PhoneMission at {url} ({ex.Message})";
        }
    }

    /// <summary>mDNS fallback: when there is no local root and no configured URL, find the API on
    /// the local network (cached inside <see cref="PhoneMissionDiscovery"/>).</summary>
    private static string? DiscoveredUrl()
    {
        if (Root != null) return null;
        var found = PhoneMissionDiscovery.Find();
        return found == null ? null : $"http://{found.Value.host}:{found.Value.port}";
    }

    public static async Task<string> StatusAsync(CancellationToken ct)
    {
        if (IsRemote) return await GetAsync("/status", ct).ConfigureAwait(false);
        var root = Root;
        var unified = true;
        if (root != null)
        {
            try
            {
                var file = Path.Combine(root, "appsettings.json");
                if (File.Exists(file))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (doc.RootElement.TryGetProperty("PhoneMission", out var s) && s.TryGetProperty("UnifiedContacts", out var u) && u.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        unified = u.GetBoolean();
                }
            }
            catch { }
        }
        return JsonSerializer.Serialize(new { name = "PhoneMission", root, unifiedContacts = unified, remote = false }, JsonOpts);
    }

    public static async Task<string> ListMissionsAsync(CancellationToken ct)
    {
        if (IsRemote) return await GetAsync("/missions", ct).ConfigureAwait(false);
        var root = Root;
        var list = new List<object>();
        if (root != null)
        {
            var dir = Path.Combine(root, "missions");
            if (Directory.Exists(dir))
                foreach (var missionDir in Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var (name, purpose, mode, automatic, agentName) = ReadPlan(missionDir);
                    if (name != null) list.Add(new { name, purpose, agentName, mode, automaticContext = automatic });
                }
        }
        return JsonSerializer.Serialize(list, JsonOpts);
    }

    public static async Task<string> GetMissionAsync(string name, CancellationToken ct)
    {
        if (IsRemote) return await GetAsync("/missions/" + Uri.EscapeDataString(name), ct).ConfigureAwait(false);
        var root = Root;
        var dir = root == null ? null : Path.Combine(root, "missions", SafeSegment(name));
        if (dir == null || !Directory.Exists(dir)) return JsonSerializer.Serialize(new { error = "mission not found" }, JsonOpts);
        var (missionName, purpose, mode, automatic, agentName) = ReadPlan(dir);
        return JsonSerializer.Serialize(new
        {
            name = missionName ?? name,
            purpose,
            agentName,
            role = ReadFile(dir, "role.md"),
            context = ReadFile(dir, "context.md"),
            prompt = ReadFile(dir, "prompt.md"),
            mode,
            automaticContext = automatic
        }, JsonOpts);
    }

    public static async Task<string> CreateMissionAsync(string name, string purpose, string role, string context, string prompt,
        string mode, string targets, bool automaticContext, CancellationToken ct)
    {
        var modeValue = string.IsNullOrWhiteSpace(mode) ? "incoming" : mode.Trim().ToLowerInvariant();
        if (modeValue is not ("incoming" or "outgoing"))
            return JsonSerializer.Serialize(new { error = "mode must be incoming or outgoing" }, JsonOpts);

        List<JsonElement>? targetList = null;
        if (!string.IsNullOrWhiteSpace(targets))
        {
            try
            {
                using var doc = JsonDocument.Parse(targets);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    targetList = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
            }
            catch (JsonException ex)
            {
                return JsonSerializer.Serialize(new { error = "targets is not valid JSON (" + ex.Message + ")" }, JsonOpts);
            }
        }
        if (modeValue == "outgoing" && (targetList == null || targetList.Count == 0))
            return JsonSerializer.Serialize(new { error = "an outgoing mission needs at least one target" }, JsonOpts);

        if (IsRemote)
        {
            var body = JsonSerializer.Serialize(new
            {
                name,
                purpose,
                role,
                context,
                prompt,
                mode = modeValue,
                automaticContext,
                targets = targetList
            }, JsonOpts);
            return await SendAsync(HttpMethod.Post, "/missions", body, ct).ConfigureAwait(false);
        }

        var root = Root;
        if (root == null) return JsonSerializer.Serialize(new { error = "PHONEMISSION_ROOT is not set" }, JsonOpts);
        var dir = Path.Combine(root, "missions", SafeSegment(name));
        if (Directory.Exists(dir)) return JsonSerializer.Serialize(new { error = $"mission '{name}' already exists" }, JsonOpts);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "role.md"), role.Trim() + "\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "context.md"), context.Trim() + "\n", new UTF8Encoding(false));
        if (!string.IsNullOrWhiteSpace(prompt))
            File.WriteAllText(Path.Combine(dir, "prompt.md"), prompt.Trim() + "\n", new UTF8Encoding(false));
        var plan = new Dictionary<string, object?>
        {
            ["mode"] = modeValue,
            ["purpose"] = purpose?.Trim(),
            ["automaticContext"] = automaticContext,
            ["targets"] = targetList
        };
        File.WriteAllText(Path.Combine(dir, "mission.json"), JsonSerializer.Serialize(plan, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }), new UTF8Encoding(false));
        return JsonSerializer.Serialize(new { created = name, path = dir }, JsonOpts);
    }

    public static async Task<string> StartMissionAsync(string name, string number, CancellationToken ct)
    {
        if (IsRemote)
        {
            var path = "/missions/" + Uri.EscapeDataString(name) + "/start" + (string.IsNullOrWhiteSpace(number) ? "" : "?number=" + Uri.EscapeDataString(number.Trim()));
            return await SendAsync(HttpMethod.Post, path, "", ct).ConfigureAwait(false);
        }
        return await SendControlAsync("start " + name + (string.IsNullOrWhiteSpace(number) ? "" : " " + number.Trim()), ct).ConfigureAwait(false);
    }

    public static async Task<string> StopMissionAsync(CancellationToken ct)
    {
        if (IsRemote)
            return await SendAsync(HttpMethod.Post, "/missions/current/stop", "", ct).ConfigureAwait(false);
        return await SendControlAsync("stop", ct).ConfigureAwait(false);
    }

    private static async Task<string> SendControlAsync(string command, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, 5177, ct).ConfigureAwait(false);
            using var stream = client.GetStream();
            stream.Write(Encoding.UTF8.GetBytes(command + "\n"));
            stream.Flush();
            using var reader = new StreamReader(stream);
            var reply = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "";
            return JsonSerializer.Serialize(new { reply }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "no reception control door on 127.0.0.1:5177 (" + ex.Message + ")" }, JsonOpts);
        }
    }

    public static async Task<List<CompletedEntry>> GetCompletedAsync(CancellationToken ct)
    {
        if (IsRemote)
        {
            var json = await GetAsync("/missions/completed", ct).ConfigureAwait(false);
            try { return JsonSerializer.Deserialize<List<CompletedEntry>>(json, JsonOpts) ?? new(); }
            catch { return new(); }
        }
        var root = Root;
        if (root == null) return new();
        var file = Path.Combine(root, "missions_completed.json");
        if (!File.Exists(file)) return new();
        try { return JsonSerializer.Deserialize<List<CompletedEntry>>(File.ReadAllText(file), JsonOpts) ?? new(); }
        catch { return new(); }
    }

    /// <summary>Ids of the finished missions the host's outbox still considers pending (empty when the
    /// host has no outbox endpoint, is not reachable, or is the local root).</summary>
    public static async Task<HashSet<string>> GetPendingOutboxAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!IsRemote) return set;
        try
        {
            var json = await GetAsync("/outbox", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                        set.Add(id.GetString()!);
            if (set.Count > 0)
                Log.LogStep($"PhoneMissionTool: outbox — {set.Count} pending item(s) on {BaseUrl}");
        }
        catch (Exception ex)
        {
            /* no outbox on this host: nothing to acknowledge */
            Log.LogStep($"PhoneMissionTool: outbox poll failed ({ex.GetType().Name}: {ex.Message})");
        }
        return set;
    }

    /// <summary>Tells the host that the agent has processed an outbox item (idempotent; failures are
    /// ignored — the host offers the item again at the next poll).</summary>
    public static async Task AckOutboxAsync(string id, CancellationToken ct)
    {
        if (!IsRemote) return;
        try
        {
            await SendAsync(HttpMethod.Post, "/outbox/" + Uri.EscapeDataString(id) + "/ack", "", ct).ConfigureAwait(false);
            Log.LogStep($"PhoneMissionTool: outbox item '{id}' acked on {BaseUrl}");
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: outbox ack failed for '{id}' ({ex.GetType().Name}: {ex.Message})");
        }
    }

    /// <summary>Replaces the caller context stored on PhoneMission (the open tasks keyed by caller
    /// id and surname) so a mission started later gives the voice agent the tasks about the person
    /// on the line. Remote: PUT /caller-context; local root: the caller-context.json file.</summary>
    public static async Task<bool> ReplaceCallerContextAsync(Dictionary<string, string> entries, CancellationToken ct)
    {
        try
        {
            if (IsRemote)
            {
                var body = JsonSerializer.Serialize(new { entries }, JsonOpts);
                var reply = await SendAsync(HttpMethod.Put, "/caller-context", body, ct).ConfigureAwait(false);
                if (reply.Contains("\"error\"", StringComparison.Ordinal))
                {
                    Log.LogStep($"PhoneMissionTool: caller context refused by {BaseUrl} ({reply})");
                    return false;
                }
                return true;
            }
            var root = Root;
            if (string.IsNullOrWhiteSpace(root)) return false;
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "caller-context.json");
            // A unique temporary name: PhoneMission may write the same file from another process.
            var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var json = JsonSerializer.Serialize(new { updated = DateTimeOffset.UtcNow.ToString("O"), entries }, JsonOpts);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: caller context push failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    public static async Task<string?> GetConversationAsync(int index, CompletedEntry entry, CancellationToken ct)
    {
        if (IsRemote)
        {
            var json = await GetAsync("/missions/completed/" + index, ct).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("conversation", out var c) && c.ValueKind == JsonValueKind.String)
                    return c.GetString();
            }
            catch { }
            return null;
        }
        return entry.ConversationFile != null && File.Exists(entry.ConversationFile)
            ? File.ReadAllText(entry.ConversationFile)
            : null;
    }

    private static async Task<string> GetAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        AddToken(request);
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? text : JsonSerializer.Serialize(new { error = $"HTTP {(int)response.StatusCode}", detail = text }, JsonOpts);
    }

    private static async Task<string> SendAsync(HttpMethod method, string path, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        AddToken(request);
        if (body.Length > 0) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? text : JsonSerializer.Serialize(new { error = $"HTTP {(int)response.StatusCode}", detail = text }, JsonOpts);
    }

    private static void AddToken(HttpRequestMessage request)
    {
        var token = ConfiguredToken;
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.TryAddWithoutValidation("X-PhoneMission-Token", token);
    }

    private static (string? name, string purpose, string mode, bool automaticContext, string? agentName) ReadPlan(string dir)
    {
        var name = Path.GetFileName(dir);
        var role = ReadFile(dir, "role.md");
        var purpose = FirstLine(role);
        var mode = "incoming";
        var automatic = true;
        string? agentName = null;
        var planFile = Path.Combine(dir, "mission.json");
        if (File.Exists(planFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(planFile));
                var root = doc.RootElement;
                if (root.TryGetProperty("purpose", out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                    purpose = p.GetString()!.Trim();
                if (root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String)
                    mode = (m.GetString() ?? "incoming").Trim().ToLowerInvariant();
                if (root.TryGetProperty("automaticContext", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    automatic = a.GetBoolean();
                if (root.TryGetProperty("agentName", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()))
                    agentName = n.GetString()!.Trim();
            }
            catch { return (null, "", "", true, null); }
        }
        return (name, purpose, mode, automatic, agentName ?? ExtractAgentName(role));
    }

    /// <summary>The character's name from the first sentence of the role: "Sei Ambrogio, …" or "You are Ambrogio, …".</summary>
    internal static string? ExtractAgentName(string role)
    {
        var first = FirstLine(role ?? "");
        foreach (var prefix in new[] { "Sei ", "You are " })
        {
            if (!first.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = first[prefix.Length..];
            var end = rest.IndexOfAny(new[] { ',', '.', ';', ':', '—', '-' });
            var name = (end >= 0 ? rest[..end] : rest).Trim();
            var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length is 0 or > 4 || name.Length > 40 || !char.IsUpper(name[0])) return null;
            return name;
        }

        return null;
    }

    private static string ReadFile(string dir, string file)
    {
        var path = Path.Combine(dir, file);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }

    private static string FirstLine(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    private static string SafeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Trim().Length);
        foreach (var c in value.Trim()) sb.Append(invalid.Contains(c) || c is '/' or '\\' ? '_' : c);
        var s = sb.ToString();
        return s is "." or ".." || s.Length == 0 ? "_" : s;
    }
}
