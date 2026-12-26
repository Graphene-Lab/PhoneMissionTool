using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Background;
using AIOrchestrator.Tasks;

namespace AIOrchestrator.API;

/// <summary>
/// The PhoneMission plugin: lets the agent see and drive PhoneMission (list missions, read one,
/// create a mission — also remotely — start one on the reception, read the finished missions with
/// their transcript and purpose) and polls finished missions in the background, triaging each
/// transcript into a task (see <see cref="PollAsync"/>).
///
/// The connection is local when PhoneMission runs on this machine (<c>PHONEMISSION_ROOT</c> /
/// <see cref="Setup.PhoneMissionRoot"/>), or remote when <see cref="Setup.PhoneMissionUrl"/> is
/// set (PhoneMission's LAN API, <c>PhoneMission:Api</c>, optional <see cref="Setup.PhoneMissionToken"/>).
/// The background poll is a source of <see cref="BackgroundLoops"/>: it runs only during a quiet
/// period with no agent working, and the triage is one sequential LLM call per mission.
/// </summary>
[ToolPurpose(ToolPurpose.Other)]
public class PhoneMissionTool : BaseAgentTool
{
    /// <summary>Background poll interval in seconds (default 60).</summary>
    public static int PollSeconds { get; set; } = 60;

    /// <summary>Test seam: replaces the LLM triage of a finished mission (index, entry, token) →
    /// raw JSON answer.</summary>
    public static Func<int, CompletedEntry, CancellationToken, Task<string?>>? TriageOverride { get; set; }

    /// <summary>Model provider for the triage (default: the scheduler provider or the configured one).</summary>
    public static string? Provider { get; set; }

    static PhoneMissionTool() => RegisterBackgroundSource();

    /// <summary>Registers the completed-missions poll with <see cref="BackgroundLoops"/>
    /// (idempotent by source name). Hosts may call it at startup; the static constructor calls it
    /// when the plugin type is first loaded.</summary>
    public static void RegisterBackgroundSource()
    {
        if (!Setup.BackgroundLoopsEnabled) return;
        BackgroundLoops.RegisterSource("PhoneMissionTool", PollSeconds, _ => PollAsync(CancellationToken.None));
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
        try { return PhoneMissionClient.ListMissionsAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { return $"Error: cannot list missions ({ex.Message})"; }
    }

    /// <summary>
    /// Returns one mission in full: purpose, role, context, prompt, mode and automaticContext.
    /// </summary>
    /// <param name="name">The mission folder name (as returned by list_missions).</param>
    /// <returns>The mission as JSON, or an "Error: ..." message when not found.</returns>
    public string GetMission(string name)
    {
        try { return PhoneMissionClient.GetMissionAsync(name, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { return $"Error: cannot read mission '{name}' ({ex.Message})"; }
    }

    /// <summary>
    /// Creates a new PhoneMission mission folder (locally or on the remote PhoneMission). Use it for a
    /// mission to make a call in a second time: mode "outgoing" with a target number, an ephemeral
    /// purpose. The mission is created only — call start_mission to run it.
    /// </summary>
    /// <param name="name">Folder name of the mission (letters, digits, dashes).</param>
    /// <param name="purpose">The mission's purpose (recommended; shown with the transcript so the task knows the goal).</param>
    /// <param name="role">The character's role (role.md): who it is and how it speaks.</param>
    /// <param name="context">The context (context.md): what it must know before the call.</param>
    /// <param name="prompt">Optional opening instruction (prompt.md).</param>
    /// <param name="mode">"incoming" (default) or "outgoing".</param>
    /// <param name="targets">Optional JSON array of targets for an outgoing mission, e.g. [{"number":"+393331234567","name":"Mario Rossi"}].</param>
    /// <param name="automaticContext">Whether the bridge may inject deterministic contact context during the call (default true).</param>
    /// <returns>The created mission as JSON, or an "Error: ..." message.</returns>
    public string CreateMission(string name, string purpose, string role, string context, string prompt = "", string mode = "incoming", string targets = "", bool automaticContext = true)
    {
        try
        {
            return PhoneMissionClient.CreateMissionAsync(name, purpose, role, context, prompt, mode, targets, automaticContext, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return $"Error: cannot create mission '{name}' ({ex.Message})";
        }
    }

    /// <summary>
    /// Starts a mission on the running PhoneMission reception (the control door): answers the next
    /// call with it, or dials the number when given. Use it for a disposable callback mission created
    /// to give a person an answer.
    /// </summary>
    /// <param name="name">The mission folder name to start.</param>
    /// <param name="number">Optional number to dial (outgoing); omit to answer the next incoming call.</param>
    /// <returns>The PhoneMission reply as JSON, or an "Error: ..." message.</returns>
    public string StartMission(string name, string number = "")
    {
        try { return PhoneMissionClient.StartMissionAsync(name, number, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { return $"Error: cannot start mission '{name}' ({ex.Message})"; }
    }

    /// <summary>
    /// Stops the session running on the PhoneMission reception (the control door): the call is ended
    /// cleanly and the reception stays up, waiting for the next call.
    /// </summary>
    /// <returns>The PhoneMission reply as JSON, or an "Error: ..." message.</returns>
    public string StopMission()
    {
        try { return PhoneMissionClient.StopMissionAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { return $"Error: cannot stop the running mission ({ex.Message})"; }
    }

    /// <summary>
    /// Searches the local network with mDNS for a PhoneMission LAN API (_phonemission._tcp) and
    /// returns its URL. Use it when PhoneMission runs on another machine and no URL is configured.
    /// </summary>
    /// <param name="timeoutSeconds">How long to wait for an answer, in seconds (default 3).</param>
    /// <returns>JSON {found, url}, or an "Error: ..." message.</returns>
    public string DiscoverPhoneMission(int timeoutSeconds = 3)
    {
        try
        {
            PhoneMissionDiscovery.ResetCache();
            var found = PhoneMissionDiscovery.Find(Math.Max(1, timeoutSeconds) * 1000);
            return JsonSerializer.Serialize(new
            {
                found = found != null,
                url = found == null ? null : $"http://{found.Value.host}:{found.Value.port}"
            }, ClientJson);
        }
        catch (Exception ex)
        {
            return $"Error: mDNS search failed ({ex.Message})";
        }
    }

    /// <summary>
    /// Returns the PhoneMission status: root folder, contacts layout, API address when remote.
    /// </summary>
    /// <returns>The status as JSON.</returns>
    public string GetStatus()
    {
        try { return PhoneMissionClient.StatusAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { return $"Error: cannot read PhoneMission status ({ex.Message})"; }
    }

    /// <summary>
    /// Returns the finished missions recorded in missions_completed.json (newest last), with the
    /// mission purpose and — when includeConversation is true — the conversation text of each.
    /// </summary>
    /// <param name="limit">How many of the most recent missions to return (default 10).</param>
    /// <param name="includeConversation">Include the transcript text (default true).</param>
    /// <returns>A JSON array of finished missions, or an "Error: ..." message.</returns>
    public string GetCompletedMissions(int limit = 10, bool includeConversation = true)
    {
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
                    conversationFile = entry.ConversationFile,
                    conversation
                });
            }
            return JsonSerializer.Serialize(result, ClientJson);
        }
        catch (Exception ex)
        {
            return $"Error: cannot read completed missions ({ex.Message})";
        }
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
            var entries = await PhoneMissionClient.GetCompletedAsync(ct).ConfigureAwait(false);
            if (entries.Count == 0) return 0;
            var processed = LoadProcessed();
            var count = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var entry = entries[i];
                var key = KeyOf(entry);
                if (processed.Contains(key)) continue;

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
                if (triage.Legitimate && triage.ActionRequired)
                    ApplyTriage(entry, triage);
                processed.Add(key);
                SaveProcessed(processed);
                count++;
            }
            return count;
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionTool: poll failed ({ex.GetType().Name}: {ex.Message})");
            return 0;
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
        var json = StripFence(answer);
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
        var existing = TaskStore.LoadAll().FirstOrDefault(t =>
            t.NameOrKeys.Any(k => keys.Any(x => string.Equals(k, x, StringComparison.OrdinalIgnoreCase))));
        if (existing != null)
        {
            existing.Body = (existing.Body.TrimEnd() + "\n\n## Aggiornamento\n" + source + "\n" + summary).Trim();
            existing.Updated = TaskStore.Iso(now);
            foreach (var k in keys)
                if (!existing.NameOrKeys.Any(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase))) existing.NameOrKeys.Add(k);
            TaskStore.Save(existing, out _);
            Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' updated task {existing.Id}");
            return;
        }

        var body = "## Stato attuale\n" + source + "\n\n" + summary + "\n\n## Cosa è stato fatto\n\n## Cosa c'è da fare\n" + summary;
        var task = TaskStore.Create(triage.Title ?? entry.Mission, body, keys, contacts, null, entry.Mission,
            ephemeral: false, requiresSupervisor: false, recurrence: null, out var error);
        if (task == null) Log.LogStep($"PhoneMissionTool: task not created ({error})");
        else Log.LogStep($"PhoneMissionTool: mission '{entry.Mission}' created task {task.Id}");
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
    /// <summary>Free note.</summary>
    public string? Note { get; set; }
}

/// <summary>The PhoneMission connection: HTTP when <see cref="Setup.PhoneMissionUrl"/> is set,
/// the local root otherwise.</summary>
internal static class PhoneMissionClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly JsonSerializerOptions JsonOpts = PhoneMissionTool.ClientJson;

    private static bool IsRemote => !string.IsNullOrWhiteSpace(Setup.PhoneMissionUrl) || DiscoveredUrl() != null;
    private static string BaseUrl => !string.IsNullOrWhiteSpace(Setup.PhoneMissionUrl)
        ? Setup.PhoneMissionUrl!.TrimEnd('/')
        : (DiscoveredUrl() ?? "").TrimEnd('/');
    private static string? Root => !string.IsNullOrWhiteSpace(Setup.PhoneMissionRoot)
        ? Setup.PhoneMissionRoot
        : Environment.GetEnvironmentVariable("PHONEMISSION_ROOT");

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
                    var (name, purpose, mode, automatic) = ReadPlan(missionDir);
                    if (name != null) list.Add(new { name, purpose, mode, automaticContext = automatic });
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
        var (missionName, purpose, mode, automatic) = ReadPlan(dir);
        return JsonSerializer.Serialize(new
        {
            name = missionName ?? name,
            purpose,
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
        if (!string.IsNullOrWhiteSpace(Setup.PhoneMissionToken))
            request.Headers.TryAddWithoutValidation("X-PhoneMission-Token", Setup.PhoneMissionToken);
    }

    private static (string? name, string purpose, string mode, bool automaticContext) ReadPlan(string dir)
    {
        var name = Path.GetFileName(dir);
        var purpose = FirstLine(ReadFile(dir, "role.md"));
        var mode = "incoming";
        var automatic = true;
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
            }
            catch { return (null, "", "", true); }
        }
        return (name, purpose, mode, automatic);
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
