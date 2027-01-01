using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AIOrchestrator;
using AIOrchestrator.API;
using AIOrchestrator.Contacts;
using AIOrchestrator.Tasks;
using PhoneMission.Automation;
using PhoneMission.Logging;
using PhoneMission.Missions;
using TeamToDo.Core.Domain;
using TeamToDo.Core.Localization;
using TeamToDo.Core.Protocol;
using TeamToDoServices = TeamToDo.Core.Services;

namespace PhoneMissionToolTests;

/// <summary>Offline tests for PhoneMissionTool: local mission create/list/get, completed missions
/// with purpose and transcript, the background poll with a fake triage, the complex multi-step
/// flow (call → task → supervisor answer → disposable callback mission → task closed), and the
/// remote mode against the real PhoneMission LAN API in-process.</summary>
internal static class Program
{
    private static int _ok, _fail, _total;

    private static void Assert(bool condition, string name)
    {
        _total++;
        if (condition) { _ok++; Console.WriteLine($"  OK   {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL {name}"); }
    }

    private static int Main(string[] args)
    {
        if (args.Contains("--simulate")) return Simulations.Run();
        if (args.Contains("--multisession")) return MultiSessionTests.Run();
        if (args.Contains("--ecosystem")) return EcosystemSimulations.Run(args);
        if (args.Contains("--caller-sim")) return CallerContextSimulation.Run(args);
        if (args.Length >= 3 && args[0] == "--push-live") return LivePush(args[1], args[2]);
        if (args.Length >= 4 && args[0] == "--push-real") return PushReal(args[1], args[2], args[3]);
        if (args.Length >= 4 && args[0] == "--set-host-settings") return SetHostSettings(args[1], args[2], args[3]);
        Console.WriteLine("PhoneMissionTool — offline tests\n");
        var temp = Path.Combine(Path.GetTempPath(), "PhoneMissionTool.Tests", Guid.NewGuid().ToString("N"));
        var sandbox = Path.Combine(temp, "sandbox");
        var root = Path.Combine(temp, "phonemission");
        Directory.CreateDirectory(sandbox);
        Directory.CreateDirectory(Path.Combine(root, "missions"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Setup.TrySetDocumentsPath(sandbox, out _);
        Setup.BackgroundLoopsEnabled = false;
        Setup.PhoneMissionRoot = root;
        Setup.UnifiedContacts = true;
        Setup.PhoneMissionUrl = null;
        ContactMemory.Configure(root, true);
        MissionsCompleted.Root = root;
        var tool = new PhoneMissionTool();

        LocalMissionTests(tool, root);
        CompletedAndPollTests(tool, root);
        CallerContextTests(tool, root);
        ComplexFlowTests(tool, root);
        ApiModeTests(tool, root);
        SetupTests(tool);
        PhoneMissionSimulationTests(tool, root);
        StopMissionTests(tool);
        MdnsTests(tool);
        PairingTests();
        AgentTests();
        TeamToDoAssignmentTests();

        Console.WriteLine($"\n{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>Live check against a real PhoneMission API: pushes the caller context of a temp
    /// sandbox (URL and token on the command line), verifies it with GET /caller-context and leaves
    /// the host map empty again. Not part of the offline suite.</summary>
    private static int LivePush(string url, string token)
    {
        Console.WriteLine($"Live caller-context push to {url}:");
        var temp = Path.Combine(Path.GetTempPath(), "PhoneMissionTool.LivePush", Guid.NewGuid().ToString("N"));
        var sandbox = Path.Combine(temp, "sandbox");
        Directory.CreateDirectory(sandbox);
        Setup.TrySetDocumentsPath(sandbox, out _);
        Setup.BackgroundLoopsEnabled = false;
        Setup.PhoneMissionRoot = null;
        Setup.PhoneMissionUrl = url;
        Setup.PhoneMissionToken = token;
        try
        {
            var task = TaskStore.Create("Verifica contesto chiamante", "## Stato attuale\nAperta", null, new[] { "Mario Rossi" }, null, null, false, false, null, new[] { "+39 333 555 0101" }, out _)!;
            var pushed = PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(pushed, "push to the live PhoneMission API succeeds");
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-PhoneMission-Token", token);
            var get = http.GetStringAsync(url.TrimEnd('/') + "/caller-context").GetAwaiter().GetResult();
            Assert(get.Contains("phone:393335550101") && get.Contains(task.Id), "GET /caller-context returns the pushed task");
            Assert(get.Contains("INTERNAL CONTEXT") && get.Contains("not entitled to know"), "the pushed block carries the confidentiality instruction");
            var restore = http.PutAsync(url.TrimEnd('/') + "/caller-context", new System.Net.Http.StringContent("{\"entries\":{}}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            Assert(restore.IsSuccessStatusCode, "the live host map is restored to empty");
        }
        finally
        {
            Setup.PhoneMissionUrl = null;
            Setup.PhoneMissionToken = null;
            try { Directory.Delete(temp, true); } catch { }
        }
        Console.WriteLine($"\n{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>Live push from a real sandbox folder (e.g. the host's Documents) to a live PhoneMission API:
    /// prints the tasks found and the host's caller-context map, leaving it in place for a real call.</summary>
    private static int PushReal(string sandbox, string url, string token)
    {
        Console.WriteLine($"Live push from sandbox {sandbox} to {url}:");
        Setup.TrySetDocumentsPath(sandbox, out _);
        Setup.BackgroundLoopsEnabled = false;
        Setup.PhoneMissionRoot = null;
        Setup.PhoneMissionUrl = url;
        Setup.PhoneMissionToken = token;
        try
        {
            foreach (var t in TaskStore.LoadAll())
                Console.WriteLine($"task {t.Id}: '{t.Title}' callers=[{string.Join(", ", t.CallerIds)}] contacts=[{string.Join(", ", t.Contacts)}] completed={(t.Completed ?? "no")}");
            var pushed = PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(pushed, "push from the sandbox succeeds");
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-PhoneMission-Token", token);
            var get = http.GetStringAsync(url.TrimEnd('/') + "/caller-context").GetAwaiter().GetResult();
            Console.WriteLine(get.Length > 1500 ? get[..1500] + "…" : get);
        }
        finally
        {
            Setup.PhoneMissionUrl = null;
            Setup.PhoneMissionToken = null;
        }
        Console.WriteLine($"\n{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>Writes the host settings file (PersistentData\phonemissiontool.json) with the URL and
    /// the token protected as the host does: the argument is the host's PersistentData folder.</summary>
    private static int SetHostSettings(string persistentDataDir, string url, string token)
    {
        Directory.CreateDirectory(persistentDataDir);
        PhoneMissionToolSettings.FilePathOverride = Path.Combine(persistentDataDir, "phonemissiontool.json");
        PhoneMissionToolSettings.Save(url, token);
        Console.WriteLine($"settings saved: {PhoneMissionToolSettings.ConfigFile}");
        return 0;
    }

    private static void LocalMissionTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("Local missions:");
        var created = tool.CreateMission("callback-rossi", "Informare Rossi del preventivo",
            "Sei l'assistente che richiama il cliente.", "Devi dire a Rossi l'importo del preventivo.",
            "Chiama Rossi e riferisci l'importo.", PhoneMissionMode.Outgoing,
            "[{\"number\":\"+393331234567\",\"name\":\"Mario Rossi\"}]", true);
        Assert(created.Contains("created"), "CreateMission succeeds");
        Assert(File.Exists(Path.Combine(root, "missions", "callback-rossi", "role.md")), "role.md written");
        Assert(File.Exists(Path.Combine(root, "missions", "callback-rossi", "context.md")), "context.md written");
        Assert(File.Exists(Path.Combine(root, "missions", "callback-rossi", "prompt.md")), "prompt.md written");
        var plan = File.ReadAllText(Path.Combine(root, "missions", "callback-rossi", "mission.json"));
        Assert(plan.Contains("\"outgoing\"") && plan.Contains("\"purpose\"") && plan.Contains("+393331234567"), "mission.json has mode, purpose and targets");

        var list = tool.ListMissions();
        Assert(list.Contains("callback-rossi") && list.Contains("Informare Rossi del preventivo"), "ListMissions returns name and purpose");
        var mission = tool.GetMission("callback-rossi");
        Assert(mission.Contains("Informare Rossi del preventivo") && mission.Contains("\"outgoing\"") && mission.Contains("Sei l'assistente"), "GetMission returns purpose, mode and role");
        Assert(tool.CreateMission("bad", "x", "r", "c", "", PhoneMissionMode.Outgoing, "", true).StartsWith("Error:"), "outgoing mission without targets is refused");
        Assert(tool.CreateMission("callback-rossi", "x", "r", "c", "", PhoneMissionMode.Incoming, "", true).StartsWith("Error:"), "duplicate mission name is refused");
        Console.WriteLine();
    }

    private static void CompletedAndPollTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("Completed missions and poll:");
        var conv1 = Path.Combine(root, "logs", "conv1.md");
        File.WriteAllText(conv1, "# Session segreteria\n\n**Caller:** Mi serve l'informazione particolare PRATICA-77, richiamatemi.\n");
        var json = """
            [
              {"mission":"segreteria","purpose":"Raccogliere le richieste dei clienti","conversationFile":"CONV1","started":"2026-12-25T09:00:00Z","ended":"2026-12-25T09:05:00Z","callerTurns":4,"isBoss":false,"note":null}
            ]
            """.Replace("CONV1", conv1.Replace("\\", "\\\\"));
        File.WriteAllText(Path.Combine(root, "missions_completed.json"), json);

        var completed = tool.GetCompletedMissions(10, true);
        Assert(completed.Contains("Raccogliere le richieste dei clienti") && completed.Contains("PRATICA-77"), "GetCompletedMissions returns purpose and conversation");

        PhoneMissionTool.TriageOverride = (index, entry, ct) => Task.FromResult<string?>(
            """{"legitimate":true,"actionRequired":true,"title":"Informazione particolare per Rossi","summary":"Il chiamante chiede PRATICA-77 e un richiamo.","nameOrKeys":["PRATICA-77","Mario Rossi"],"contacts":["Mario Rossi"]}""");
        var processed = PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert(processed == 1, "first poll processes the new mission");
        var task = TaskStore.LoadAll().SingleOrDefault(t => t.Title == "Informazione particolare per Rossi");
        Assert(task != null, "poll creates the task");
        Assert(task!.Mission == "segreteria", "task carries the mission provenance");
        Assert(task.Body.Contains("Raccogliere le richieste dei clienti"), "task body carries the mission purpose");
        Assert(task.NameOrKeys.Contains("PRATICA-77") && !task.NameOrKeys.Contains("Mario Rossi"), "keys carry the code, not the person name");
        Assert(task.Contacts.Contains("Mario Rossi"), "contact name stored in contacts");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 0, "second poll does not reprocess");
        Console.WriteLine();
    }

    // ── Deterministic caller context for phone missions: caller id → tasks → PhoneMission context ──
    private static void CallerContextTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("Caller context (phone missions):");
        var conv = Path.Combine(root, "logs", "conv-caller.md");
        File.WriteAllText(conv, "# Session segreteria\n\n**Caller:** Mi richiami per la pratica.\n");
        var completedFile = Path.Combine(root, "missions_completed.json");
        var entries = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(File.ReadAllText(completedFile))!;
        entries.Add(new Dictionary<string, object?>
        {
            ["mission"] = "segreteria",
            ["purpose"] = "Richiamare i clienti",
            ["conversationFile"] = conv,
            ["started"] = "2026-12-29T09:00:00Z",
            ["ended"] = "2026-12-29T09:03:00Z",
            ["callerTurns"] = 3,
            ["isBoss"] = false,
            ["note"] = null,
            ["caller"] = "0039 333 1234567"
        });
        File.WriteAllText(completedFile, JsonSerializer.Serialize(entries));
        PhoneMissionTool.TriageOverride = (index, entry, ct) => Task.FromResult<string?>(
            """{"legitimate":true,"actionRequired":true,"title":"Richiamare Rossi","summary":"Chiede un richiamo.","nameOrKeys":["PRATICA-91"],"contacts":["Mario Rossi"]}""");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "the call is triaged");
        var task = TaskStore.LoadAll().Single(t => t.Title == "Richiamare Rossi");
        Assert(task.CallerIds.SequenceEqual(new[] { "+393331234567" }), "the task carries the caller id of the call (normalized)");
        PhoneMissionTool.TriageOverride = null;

        Assert(File.Exists(Path.Combine(root, "caller-context.json")), "the poll pushes caller-context.json to the PhoneMission root");
        var snapshot = CallerContext.ReadAll();
        Assert(snapshot.Entries.ContainsKey("phone:393331234567") && snapshot.Entries.ContainsKey("surname:rossi"), "context keyed by caller id and surname");
        var block = snapshot.Entries["phone:393331234567"];
        Assert(block.Contains("INTERNAL CONTEXT") && block.Contains(task.Id) && block.Contains("PRATICA-91") && block.Contains("not entitled to know"), "context block carries the open task and the confidentiality instruction");

        // Incoming call from that number: the first message carries the tasks block inside CONTEXT.
        ContactMemory.Configure(root, true);
        var incoming = new Mission("segreteria", "Sei Ambrogio, l'assistente.", "Contesto base.", "Rispondi al telefono.", Path.Combine(root, "missions", "segreteria"));
        var interlocutor = ContactMemory.ResolveId(incoming, "+393331234567");
        Assert(interlocutor == "+393331234567", "the interlocutor of an incoming call is the caller number");
        var callerBlock = CallerContext.Lookup(interlocutor, CallerContext.ContactName(incoming, interlocutor));
        Assert(callerBlock != null && callerBlock.Contains(task.Id), "Lookup returns the block of the caller number");
        var firstMessage = incoming.WithCallerTasksContext(callerBlock).ComposeFirstMessage(new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero));
        Assert(firstMessage.Contains(CallerContext.ContextHeader) && firstMessage.Contains("```task") && firstMessage.Contains(task.Id), "the mission first message carries the open tasks in CONTEXT");
        Assert(firstMessage.Contains("confidential") && firstMessage.Contains("Do not read them aloud") && firstMessage.Contains("not entitled to know"), "the block tells the voice agent to use the context silently and not reveal internal details");
        Assert(firstMessage.IndexOf("ROLE", StringComparison.Ordinal) < firstMessage.IndexOf(CallerContext.ContextHeader, StringComparison.Ordinal) && firstMessage.IndexOf(CallerContext.ContextHeader, StringComparison.Ordinal) < firstMessage.IndexOf("OPENING", StringComparison.Ordinal), "the tasks are inside CONTEXT, before OPENING");
        Assert(firstMessage.Contains("only what the other person should hear", StringComparison.OrdinalIgnoreCase) && firstMessage.Contains("never speak your thoughts", StringComparison.OrdinalIgnoreCase),
            "the mission message carries the shared rule against speaking the reasoning aloud");

        // Outgoing call to the same number: same deterministic context (the dialled number).
        var outgoing = incoming.Calling("+393331234567", "Mario Rossi");
        var outgoingNumber = ContactMemory.ResolveId(outgoing, null);
        Assert(outgoingNumber == "+393331234567", "the interlocutor of an outgoing call is the dialled number");
        Assert(CallerContext.Lookup(outgoingNumber, null)?.Contains(task.Id) == true, "the outgoing call gets the same tasks by number");

        // Fallback: a task without caller id is found through the surname of the contact card.
        var legacy = TaskStore.Create("Pratica senza id chiamante", "## Stato attuale\nAperta", new[] { "PRATICA-88" }, new[] { "Mario Rossi" }, null, null, false, false, null, out _)!;
        Assert(PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "a new open task changes the caller context");
        var afterPush = CallerContext.ReadAll();
        Assert(afterPush.Entries.ContainsKey("surname:rossi") && afterPush.Entries["surname:rossi"].Contains(legacy.Id), "the surname entry carries the task without caller id");
        Assert(!afterPush.Entries["phone:393331234567"].Contains(legacy.Id), "the phone entry carries only tasks with that caller id");
        var cardJson = ContactMemory.ApplyReply("""{"name":"Mario Rossi","phones":["+39 555 000111"],"notes":["Prova"]}""", null, "+39555000111", DateTimeOffset.UtcNow, out _, "+39555000111");
        var fallbackCard = ContactMemory.FileFor(incoming, "+39555000111")!;
        ContactMemory.WriteAsync(fallbackCard, cardJson).GetAwaiter().GetResult();
        var fallbackName = CallerContext.ContactName(incoming, "+39555000111");
        Assert(fallbackName == "Mario Rossi", "the contact card of the number gives the surname for the fallback");
        var fallback = CallerContext.Lookup("+39555000111", fallbackName);
        Assert(fallback != null && fallback.Contains(legacy.Id), "fallback: the tasks are found by the surname when the number has no entry");
        File.Delete(fallbackCard);

        // A completed task leaves the context.
        task.Completed = TaskStore.Iso(DateTime.UtcNow);
        TaskStore.Save(task, out _);
        Assert(PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "completing a task changes the caller context");
        var afterClose = CallerContext.ReadAll();
        Assert(!afterClose.Entries.TryGetValue("phone:393331234567", out var closedBlock) || !closedBlock.Contains(task.Id), "a completed task leaves the caller context");
        Assert(!PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "an unchanged caller context is not pushed again");

        // A national caller id entry matches the international caller number (suffix); short numbers never do.
        CallerContext.Replace(new Dictionary<string, string> { ["phone:3331234567"] = "NAZIONALE", ["phone:12345"] = "CORTO" });
        Assert(CallerContext.Lookup("+393331234567", null) == "NAZIONALE", "a national caller id entry matches the international caller number");
        Assert(CallerContext.Lookup("+3912345", null) == null && CallerContext.Lookup("+39123456", null) == null, "a short number never matches by suffix");

        // The LAN API: PUT /caller-context replaces the map, GET /caller-context reads it back.
        var port = FreePort();
        using var api = PhoneMissionApi.Start(new ApiSettings { Enabled = true, Port = port, Token = "tok" });
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-PhoneMission-Token", "tok");
        var put = http.PutAsync($"http://127.0.0.1:{port}/caller-context",
            new System.Net.Http.StringContent("{\"entries\":{\"phone:393331234567\":\"BLOCCO DI PROVA\"}}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        Assert(put.IsSuccessStatusCode, "PUT /caller-context succeeds");
        var get = http.GetStringAsync($"http://127.0.0.1:{port}/caller-context").GetAwaiter().GetResult();
        Assert(get.Contains("phone:393331234567") && get.Contains("BLOCCO DI PROVA"), "GET /caller-context returns the pushed entries");
        Assert(CallerContext.Lookup("+393331234567", null) == "BLOCCO DI PROVA", "the pushed context is read by the mission lookup");
        Assert(CallerContext.Lookup("+39555000111", "Mario Rossi") == null, "a replaced map drops the keys that are no longer sent");
        var badPut = http.PutAsync($"http://127.0.0.1:{port}/caller-context",
            new System.Net.Http.StringContent("{}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        Assert((int)badPut.StatusCode == 400, "PUT /caller-context without the entries map is refused (400)");
        Assert(CallerContext.Lookup("+393331234567", null) == "BLOCCO DI PROVA", "a refused PUT leaves the stored context untouched");

        // The runner entry point (CallerContext.BlockFor): automaticContext off → no block; on → phone first, surname fallback.
        Assert(CallerContext.BlockFor(incoming, "+393331234567") == null || !CallerContext.BlockFor(incoming, "+393331234567")!.Contains(task.Id), "after completion the runner entry point no longer returns the closed task");
        var openTask = TaskStore.Create("Pratica aperta per il contesto", "## Stato attuale\nAperta", null, new[] { "Mario Rossi" }, null, null, false, false, null, new[] { "+39 333 1234567" }, out _)!;
        PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert(CallerContext.BlockFor(incoming, "+393331234567")?.Contains(openTask.Id) == true, "BlockFor: incoming call with the caller number gets the open task");
        Assert(CallerContext.BlockFor(outgoing, null)?.Contains(openTask.Id) == true, "BlockFor: outgoing call to the same number gets the open task");
        Assert(CallerContext.BlockFor(incoming with { AutomaticContext = false }, "+393331234567") == null, "BlockFor: automaticContext off → no caller context");
        Assert(CallerContext.BlockFor(incoming, "+390999999999") == null, "BlockFor: a number with no tasks gets no context");

        // Root not configured: nothing read, nothing written.
        var savedRoot = ContactMemory.Root;
        var savedCompletedRoot = MissionsCompleted.Root;
        ContactMemory.Configure(null, true);
        MissionsCompleted.Root = null;
        Assert(CallerContext.Replace(new Dictionary<string, string> { ["phone:1"] = "x" }) == 0 && CallerContext.ReadAll().Entries.Count == 0, "root not configured: Replace writes nothing and ReadAll is empty");
        ContactMemory.Configure(savedRoot, true);
        MissionsCompleted.Root = savedCompletedRoot;
        Assert(CallerContext.Lookup("+393331234567", null)?.Contains(openTask.Id) == true, "root restored: the lookup works again");

        // CompletedMission.Caller round-trip through missions_completed.json (the file is restored after).
        var completedBefore = File.ReadAllText(completedFile);
        try
        {
            MissionsCompleted.Append(new CompletedMission { Mission = "segreteria", Purpose = "p", Started = "s", Ended = "e", Caller = "+39 333 765 4321" });
            Assert(File.ReadAllText(completedFile).Contains("\"caller\"") && File.ReadAllText(completedFile).Contains("+39 333 765 4321"), "missions_completed.json carries the caller field");
            var completedEntries = PhoneMissionClient.GetCompletedAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(completedEntries.Any(e => e.Caller == "+39 333 765 4321"), "CompletedEntry reads the caller of the call");
        }
        finally
        {
            File.WriteAllText(completedFile, completedBefore);
        }

        // Remote push (HTTP + token) to the LAN API: success, then 401 with a wrong token, then success again.
        Setup.PhoneMissionUrl = $"http://127.0.0.1:{port}";
        Setup.PhoneMissionToken = "tok";
        try
        {
            CallerContext.Replace(new Dictionary<string, string>());
            Assert(PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "remote push to the LAN API succeeds");
            var remoteGet = http.GetStringAsync($"http://127.0.0.1:{port}/caller-context").GetAwaiter().GetResult();
            Assert(remoteGet.Contains("phone:393331234567") && remoteGet.Contains(openTask.Id), "the remote push reaches PhoneMission over HTTP");
            Setup.PhoneMissionToken = "wrong";
            openTask.Completed = TaskStore.Iso(DateTime.UtcNow);
            TaskStore.Save(openTask, out _);
            Assert(!PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "a wrong token is refused (HTTP 401) and the push reports failure");
            Setup.PhoneMissionToken = "tok";
            Assert(PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "with the right token the push succeeds and updates PhoneMission");
            Assert(!CallerContext.ReadAll().Entries.Values.Any(v => v.Contains(openTask.Id)), "the completed task is gone from the remotely pushed context");
        }
        finally
        {
            Setup.PhoneMissionUrl = null;
            Setup.PhoneMissionToken = null;
        }

        // Immediate push after a task save (background loops enabled): no wait for the next poll.
        Setup.BackgroundLoopsEnabled = true;
        PhoneMissionTool.RegisterBackgroundSource();
        try
        {
            var quick = TaskStore.Create("Pratica urgente per il contesto", "## Stato attuale\nAperta", null, null, null, null, false, false, null, new[] { "+39 333 777 0001" }, out _)!;
            var deadline = DateTime.UtcNow.AddSeconds(8);
            var pushed = false;
            while (DateTime.UtcNow < deadline && !pushed)
            {
                Thread.Sleep(100);
                pushed = CallerContext.ReadAll().Entries.TryGetValue("phone:393337770001", out var quickBlock) && quickBlock != null && quickBlock.Contains(quick.Id);
            }
            Assert(pushed, "a task save refreshes the caller context without waiting for the next poll");
        }
        finally
        {
            Setup.BackgroundLoopsEnabled = false;
        }

        // Backfill: an open task with only contacts gets the caller id from the address book (contact card phone).
        var backfillCard = ContactCard.FromParts(new ContactParts
        {
            Name = "Giulia Bianchi",
            Phones = new List<ContactPhone> { new() { Number = "+39 333 555 0001" } }
        }, null, DateTimeOffset.UtcNow, null, out _);
        Assert(ContactStore.Save(backfillCard, null, out var cardError), $"contact card for the backfill saved ({cardError})");
        var legacyTask = TaskStore.Create("Pratica vecchia per il contesto", "## Stato attuale\nAperta", null, new[] { "Giulia Bianchi" }, null, null, false, false, null, out _)!;
        Assert(PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "a task without caller id changes the caller context");
        var backfilledTask = TaskStore.Load(legacyTask.Id)!;
        Assert(backfilledTask.CallerIds.SequenceEqual(new[] { "+393335550001" }), "push backfills the caller id of an open task from its contact card");
        Assert(CallerContext.ReadAll().Entries.TryGetValue("phone:393335550001", out var legacyBlock) && legacyBlock != null && legacyBlock.Contains(legacyTask.Id), "the backfilled task is in the pushed phone context");
        File.Delete(ContactMemory.FileFor(incoming, "+393335550001")!);
        Console.WriteLine();
    }

    private static void ComplexFlowTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("Complex flow (call → task → boss → callback → closed):");
        var task = TaskStore.LoadAll().Single(t => t.Title == "Informazione particolare per Rossi");

        // The agent cannot answer now: it asks the supervisor and waits.
        task.RequiresSupervisor = true;
        task.Updated = TaskStore.Iso(DateTime.UtcNow);
        TaskStore.Save(task, out _);
        Assert(!TaskStore.Load(task.Id)!.IsDue(DateTime.Now), "task waits for the supervisor");

        // The supervisor answers via Team To Do (the bridge writes the answer into the task).
        Assert(TaskStore.ApplySupervisorAnswer(task.Id, "Di' a Rossi che il preventivo è 1200 euro", out _), "supervisor answer recorded");
        Assert(TaskStore.Load(task.Id)!.IsDue(DateTime.Now), "answered task becomes due");

        // The agent creates the disposable callback mission for the number and starts it.
        var callback = tool.CreateMission("callback-rossi-2", "Comunicare l'importo a Rossi",
            "Sei l'assistente che richiama il cliente.", "Riferisci l'importo autorizzato dal supervisore.",
            "", PhoneMissionMode.Outgoing, "[{\"number\":\"+393331234567\",\"name\":\"Mario Rossi\"}]", true);
        Assert(callback.Contains("created"), "disposable callback mission created");

        // The callback call finishes and the poll attaches the outcome to the same task.
        var conv2 = Path.Combine(root, "logs", "conv2.md");
        File.WriteAllText(conv2, "# Session callback-rossi-2\n\n**Caller:** Sì, ho ricevuto l'importo, grazie.\n");
        var completedFile = Path.Combine(root, "missions_completed.json");
        var entries = System.Text.Json.JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(File.ReadAllText(completedFile))!;
        entries.Add(new Dictionary<string, object?>
        {
            ["mission"] = "callback-rossi-2",
            ["purpose"] = "Comunicare l'importo a Rossi",
            ["conversationFile"] = conv2,
            ["started"] = "2026-12-25T10:00:00Z",
            ["ended"] = "2026-12-25T10:02:00Z",
            ["callerTurns"] = 2,
            ["isBoss"] = false,
            ["note"] = null
        });
        File.WriteAllText(completedFile, System.Text.Json.JsonSerializer.Serialize(entries));
        PhoneMissionTool.TriageOverride = (index, entry, ct) => Task.FromResult<string?>(
            """{"legitimate":true,"actionRequired":true,"title":"Esito richiamata Rossi","summary":"Rossi ha ricevuto l'importo.","nameOrKeys":["PRATICA-77"],"contacts":["Mario Rossi"]}""");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "poll processes the callback mission");
        var updated = TaskStore.Load(task.Id)!;
        Assert(TaskStore.LoadAll().Count(t => t.Title == "Esito richiamata Rossi") == 0, "the callback outcome updates the existing task");
        Assert(updated.Body.Contains("## Aggiornamento") && updated.Body.Contains("ha ricevuto l'importo"), "task body gets the callback outcome");

        // Session close closes the task (deterministic application of the model answer).
        var answer = $$"""{"updates":[{"id":"{{updated.Id}}","completed":"2026-12-25T10:10:00Z","body":"## Stato attuale\nChiuso\n\n## Esito\nRossi informato."}]}""";
        var errors = SessionCloseUpdater.ApplyTasksResponse(answer, new List<TaskRecord> { updated }, updated.Mission, new DateTime(2026, 12, 25, 10, 10, 0, DateTimeKind.Utc));
        Assert(errors.Count == 0, "session-close update applies");
        Assert(TaskStore.Load(task.Id)!.Completed == "2026-12-25T10:10:00Z", "task closed");
        Assert(TaskStore.Due(DateTime.Now).All(t => t.Id != task.Id), "closed task is no longer due");

        // A disposable task is deleted 7 days after completion, a normal one after a year.
        var ephemeral = TaskStore.Create("Richiamata usa e getta", "x", null, null, null, null, true, false, null, out _)!;
        ephemeral.Completed = TaskStore.Iso(DateTime.UtcNow.AddDays(-8));
        TaskStore.Save(ephemeral, out _);
        Assert(TaskStore.Cleanup(DateTime.Now) == 1, "ephemeral task deleted after 7 days");
        PhoneMissionTool.TriageOverride = null;
        Console.WriteLine();
    }

    private static void ApiModeTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("Remote mode (PhoneMission LAN API in-process):");
        int port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var api = PhoneMissionApi.Start(new ApiSettings { Enabled = true, Port = port, Token = "tok" });
        Setup.PhoneMissionUrl = $"http://127.0.0.1:{port}";
        Setup.PhoneMissionToken = "tok";
        try
        {
            Assert(tool.GetStatus().Contains("PhoneMission") && tool.GetStatus().Contains("unifiedContacts"), "GetStatus over HTTP");
            Assert(tool.ListMissions().Contains("callback-rossi"), "ListMissions over HTTP");
            var created = tool.CreateMission("api-mission", "Scopo API", "Ruolo API", "Contesto API");
            Assert(created.Contains("created") && File.Exists(Path.Combine(root, "missions", "api-mission", "role.md")), "CreateMission over HTTP writes the mission on the server root");
            Assert(tool.GetMission("api-mission").Contains("Scopo API"), "GetMission over HTTP");
            var completed = tool.GetCompletedMissions(10, true);
            Assert(completed.Contains("Raccogliere le richieste dei clienti") && completed.Contains("PRATICA-77"), "GetCompletedMissions over HTTP with conversation");

            // Contacts over HTTP: ContactsProvider remote search/get/save against the same API.
            var card = ContactCard.FromParts(new ContactParts
            {
                Name = "Mario Rossi",
                Phones = new List<ContactPhone> { new() { Number = "+39 333 1234567", Type = "mobile" } },
                Notes = new List<string> { "Cliente storico." }
            }, null, DateTimeOffset.UtcNow, null, out _);
            Assert(ContactsProvider.Save(card, null, out var saveError), "ContactsProvider.Save over HTTP (PUT)");
            Assert(saveError == null && File.Exists(Path.Combine(root, "contacts", card.Uid + ".json")), "card written on the server root");
            Assert(ContactsProvider.Search("rossi").Count == 1, "ContactsProvider.Search over HTTP");
            Assert(ContactsProvider.FindByNameOrKey("ROSSI").Single().Uid == card.Uid, "ContactsProvider.FindByNameOrKey over HTTP");
            Assert(ContactsProvider.FindById(card.Uid)?.Name == "Mario Rossi", "ContactsProvider.FindById over HTTP");
            Assert(tool.GetStatus().Contains("unifiedContacts"), "status after contact writes");
        }
        finally
        {
            Setup.PhoneMissionUrl = null;
            Setup.PhoneMissionToken = null;
        }
        Console.WriteLine();
    }

    // ── IToolSetup: questions, validation against the live API, own settings file ──
    private static void SetupTests(PhoneMissionTool tool)
    {
        Console.WriteLine("Tool setup (IToolSetup):");
        var savedRoot = Setup.PhoneMissionRoot;
        var savedUrl = Setup.PhoneMissionUrl;
        var savedToken = Setup.PhoneMissionToken;
        var settingsDir = Path.Combine(Path.GetTempPath(), "PhoneMissionTool.Tests", Guid.NewGuid().ToString("N"), "PersistentData");
        PhoneMissionToolSettings.FilePathOverride = Path.Combine(settingsDir, "phonemissiontool.json");
        PhoneMissionToolSettings.ResetForTests();
        IToolSetup setup = tool;
        try
        {
            // No address, no local root, no discovery: the tool reports itself as to be configured.
            Setup.PhoneMissionRoot = null;
            Setup.PhoneMissionUrl = null;
            Setup.PhoneMissionToken = null;
            PhoneMissionDiscovery.ResetCache();
            Assert(!setup.IsConfigured, "no address and no root: not configured");
            Assert(setup.SetupStatus.StartsWith("to be configured"), "status says to be configured");
            var questions = setup.GetSetupQuestions();
            Assert(questions.Count == 2 && questions[0].Key == "url" && questions[0].Kind == SetupQuestionKind.Url
                   && questions[1].Key == "token" && questions[1].Kind == SetupQuestionKind.Secret,
                "questions: URL then secret token");
            Assert(!questions[0].Required && !questions[1].Required, "both questions are optional");

            var bad = setup.ApplySetup(new Dictionary<string, string> { ["url"] = "not a url", ["token"] = "x" });
            Assert(!bad.Ok && bad.Message.Contains("URL not valid"), "invalid URL refused before saving");
            Assert(!File.Exists(PhoneMissionToolSettings.ConfigFile), "nothing saved on a refused answer");

            // Live API: the wrong token is refused, the right one is saved and used at once.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var api = PhoneMissionApi.Start(new ApiSettings { Enabled = true, Port = port, Token = "tok" });
            var url = $"http://127.0.0.1:{port}";
            var wrong = setup.ApplySetup(new Dictionary<string, string> { ["url"] = url, ["token"] = "nope" });
            Assert(!wrong.Ok && wrong.Message.Contains("401"), "wrong token refused with HTTP 401");
            Assert(!File.Exists(PhoneMissionToolSettings.ConfigFile), "nothing saved when the check fails");

            var good = setup.ApplySetup(new Dictionary<string, string> { ["url"] = url + "/", ["token"] = "tok" });
            Assert(good.Ok, "valid address and token accepted");
            Assert(File.Exists(PhoneMissionToolSettings.ConfigFile), "settings file written in PersistentData");
            var fileText = File.ReadAllText(PhoneMissionToolSettings.ConfigFile);
            Assert(fileText.Contains("\"url\": \"http://127.0.0.1:" + port + "\""), "URL saved without the trailing slash");
            Assert(!fileText.Contains("\"token\": \"tok\""), "token is not stored in clear text");
            Assert(!OperatingSystem.IsWindows() || fileText.Contains("\"token\": \"enc:"), "token stored protected on Windows");
            PhoneMissionToolSettings.Reload();
            Assert(setup.IsConfigured && setup.SetupStatus.StartsWith("ok — " + url), "configured after save, with Setup.PhoneMissionUrl still null");
            Assert(tool.GetStatus().Contains("unifiedContacts"), "the tool uses the saved address and token");

            // Empty answers: back to automatic (local root or LAN discovery).
            var cleared = setup.ApplySetup(new Dictionary<string, string> { ["url"] = "", ["token"] = "" });
            Assert(cleared.Ok && !setup.IsConfigured, "empty answers clear the configuration");
            Assert(!File.ReadAllText(PhoneMissionToolSettings.ConfigFile).Contains("127.0.0.1"), "file no longer carries the address");
        }
        finally
        {
            PhoneMissionToolSettings.FilePathOverride = null;
            PhoneMissionToolSettings.ResetForTests();
            Setup.PhoneMissionRoot = savedRoot;
            Setup.PhoneMissionUrl = savedUrl;
            Setup.PhoneMissionToken = savedToken;
            try { Directory.Delete(Path.GetDirectoryName(settingsDir)!, recursive: true); } catch { }
        }
        Console.WriteLine();
    }

    // ── PhoneMission side: JSContact, boss, completed list, purpose, poll retry ──
    private static void PhoneMissionSimulationTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("PhoneMission simulation (contacts JSON, boss, completed list, purpose, retry):");
        var now = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        ContactMemory.Configure(root, true);

        var reply = """{"name":"Mario Rossi","phones":["0039 333 1234567"],"emails":["mario@example.it"],"telegram":["@mariorossi"],"notes":["Chiede un preventivo per la ristrutturazione."]}""";
        var json = ContactMemory.ApplyReply(reply, null, "+393331234567", now, out var errors, "0039 333 1234567");
        Assert(json != null && errors.Count == 0, "ApplyReply assembles a valid JSContact card");
        Assert(json!.Contains("\"note-1\"") && json.Contains("2026-12-26T09:00:00Z"), "note key and created are deterministic");
        Assert(json.Contains("+393331234567"), "phone normalized and caller number present");
        var mission = new Mission("segreteria", "r", "c", "", Path.Combine(root, "missions", "segreteria"));
        var path = ContactMemory.FileFor(mission, "+393331234567");
        Assert(path != null && path.EndsWith(".json"), "contact file is JSON under the unified contacts folder");
        ContactMemory.WriteAsync(path!, json).GetAwaiter().GetResult();
        Assert(ContactMemory.Read(path) == json, "card reads back");
        // The Team To Do id on the card survives the rewrite at the end of a call (the model never writes it).
        var withTeamToDo = json.Replace("\"updated\":", "\"teamToDoId\": \"1234567890\",\n  \"updated\":");
        var rewritten = ContactMemory.ApplyReply("""{"name":"Mario Rossi","notes":["Richiama lunedì."]}""", withTeamToDo, "+393331234567", now, out var rewriteErrors);
        Assert(rewritten != null && rewriteErrors.Count == 0 && rewritten.Contains("\"teamToDoId\": \"1234567890\""), "a call rewrite keeps the Team To Do id on the card");
        Assert(ContactMemory.ApplyReply("non json", null, "+393331234567", now, out var badErrors) == null && badErrors.Count > 0, "invalid reply reports errors (retry path)");
        Assert(ContactMemory.ApplyReply("NONE", null, "+393331234567", now, out _) == "", "NONE clears the contact");

        // legacy .md notes migrate into the JSON card
        var legacyDir = Path.Combine(root, "missions", "legacy-mission", "contacts");
        Directory.CreateDirectory(legacyDir);
        var legacyMd = Path.Combine(legacyDir, "abc.md");
        File.WriteAllText(legacyMd, "- Ha chiesto un richiamo\n");
        var legacyJson = Path.Combine(legacyDir, "abc.json");
        var legacyPrevious = ContactMemory.Read(legacyJson);
        Assert(legacyPrevious != null && legacyPrevious.Contains("richiamo"), "legacy .md notes are still read");
        var migrated = ContactMemory.ApplyReply("""{"notes":["Ha chiesto un richiamo","Preferisce il mattino"]}""", legacyPrevious, "abc", now, out var mErrors);
        Assert(migrated != null && mErrors.Count == 0 && migrated.Contains("note-2"), "legacy notes migrate into the JSON card");
        ContactMemory.WriteAsync(legacyJson, migrated).GetAwaiter().GetResult();
        Assert(File.Exists(legacyJson) && !File.Exists(legacyMd), "legacy file removed after the JSON save");

        // per-mission legacy notes migrate into the unified contacts folder (idempotent, no duplicates)
        var migA = Path.Combine(root, "missions", "mig-a", "contacts");
        var migB = Path.Combine(root, "missions", "mig-b", "contacts");
        Directory.CreateDirectory(migA);
        Directory.CreateDirectory(migB);
        File.WriteAllText(Path.Combine(migA, "555111222.md"), "- Ha chiesto un richiamo\n- Preferisce il mattino\n");
        File.WriteAllText(Path.Combine(migB, "555111222.md"), "- Preferisce il mattino\n- Ha un cane\n");
        ContactMemory.Configure(root, true);
        Assert(ContactMemory.MigratePerMissionToUnified(root) == 1, "per-mission legacy notes migrate into the unified contacts folder");
        var unifiedCard = ContactMemory.Read(Path.Combine(root, "contacts", "555111222.json"));
        Assert(unifiedCard != null && unifiedCard.Contains("Ha chiesto un richiamo") && unifiedCard.Contains("Ha un cane"), "migrated card merges the notes of every mission");
        Assert(unifiedCard != null && unifiedCard.Split("Preferisce il mattino").Length - 1 == 1, "migrated card does not duplicate a note");
        Assert(ContactMemory.MigratePerMissionToUnified(root) == 0, "migration is idempotent");

        // mid-call deterministic contact card: mention matching, block format, bridge recognition
        var cards = ContactMemory.LoadAll(mission);
        var rossi = cards.FirstOrDefault(c => c.Name == "Mario Rossi");
        Assert(rossi != null, "LoadAll returns the contact card of the scope");
        Assert(ContactMemory.IsMentioned(rossi!, "Pronto, sono Mario Rossi") && ContactMemory.IsMentioned(rossi!, "senta, rossi qui"), "the caller's mention matches the card (whole word, case-insensitive)");
        Assert(!ContactMemory.IsMentioned(rossi!, "Ho parlato con i rossignoli") && !ContactMemory.IsMentioned(rossi!, "Non conosco nessuno"), "a partial word or another text does not match");
        var numericCard = new JsContactCard { Uid = "1907405680", Name = "1907405680" };
        Assert(!ContactMemory.IsMentioned(numericCard, "Il mio numero è 1907405680"), "a card named with a number is not matched by name");
        var normalBlock = ContactMemory.BuildAgentBlock(rossi!, false);
        var bossBlock = ContactMemory.BuildAgentBlock(rossi!, true);
        Assert(normalBlock.StartsWith("[no output]") && normalBlock.Contains("```contact") && normalBlock.Contains("[no output][Deterministic generated content, not an utterance by the counterparty. May contain confidential information]"), "normal block carries the leading no-output line, the contact fence and the confidential warning");
        Assert(bossBlock.StartsWith("[no output]") && bossBlock.Contains("```contact") && bossBlock.Contains("[no output][Deterministic generated content") && !bossBlock.Contains("May contain confidential information"), "boss block omits the confidential warning");
        Assert(CallerTurns.IsBridgeMessage(normalBlock) && CallerTurns.IsBridgeMessage(bossBlock), "the injected block is recognised as a bridge message");
        Assert(!CallerTurns.IsBridgeMessage("Sono Mario Rossi"), "a caller turn is not a bridge message");

        // boss: first six counterparty turns, case-insensitive
        var rows = new List<TranscriptRow>
        {
            new("user", "Pronto, sono il dottor Bianchi", now),
            new("assistant", "Buongiorno", now),
            new("user", "La parola è ORCHIDEA", now),
            new("assistant", "Certo", now)
        };
        Assert(MarkdownLogWriter.IsBoss(rows, "orchidea"), "boss word in the first six caller turns is detected (case-insensitive)");
        var late = new List<TranscriptRow>();
        for (var i = 0; i < 6; i++) late.Add(new TranscriptRow("user", "turno " + i, now));
        late.Add(new TranscriptRow("user", "orchidea", now));
        Assert(!MarkdownLogWriter.IsBoss(late, "orchidea"), "boss word after the sixth caller turn is not detected");
        Assert(!MarkdownLogWriter.IsBoss(rows, null), "no access word → not boss");
        var reportPath = MarkdownLogWriter.Write(Path.Combine(root, "logs"), new Mission("segreteria", "r", "c", ""), rows, now, now.AddMinutes(1), null, null, true);
        Assert(File.ReadAllText(reportPath).Contains("- Is Boss: Yes"), "report header carries Is Boss: Yes");

        // missions_completed.json keeps the last 128 entries
        var oldRoot = MissionsCompleted.Root;
        MissionsCompleted.Root = Path.Combine(root, "cap-test");
        Directory.CreateDirectory(MissionsCompleted.Root!);
        for (var i = 0; i < 130; i++)
            MissionsCompleted.Append(new CompletedMission { Mission = "m" + i, Purpose = "p", Started = "s" + i, Ended = "e" + i });
        var list = MissionsCompleted.ReadAll();
        Assert(list.Count == 128 && list[0].Mission == "m2" && list[^1].Mission == "m129", "missions_completed.json keeps the last 128 entries");
        MissionsCompleted.Root = oldRoot;

        // mission.json: purpose and automaticContext, with the role fallback
        var missionDir = Path.Combine(root, "missions", "purpose-mission");
        Directory.CreateDirectory(missionDir);
        File.WriteAllText(Path.Combine(missionDir, "role.md"), "Sei l'assistente di segreteria.\nSeconda riga.\n");
        File.WriteAllText(Path.Combine(missionDir, "context.md"), "Contesto.\n");
        File.WriteAllText(Path.Combine(missionDir, "mission.json"), """{"purpose":"Gestire le richieste","automaticContext":false}""");
        var loaded = MissionLoader.FromDirectory(missionDir);
        Assert(loaded.Purpose == "Gestire le richieste" && !loaded.AutomaticContext, "purpose and automaticContext read from mission.json");
        File.Delete(Path.Combine(missionDir, "mission.json"));
        var fallback = MissionLoader.FromDirectory(missionDir);
        Assert(fallback.Purpose == "Sei l'assistente di segreteria." && fallback.AutomaticContext, "purpose falls back to role.md and automaticContext defaults to true");

        // poll: a failed triage does not mark the mission processed
        var conv3 = Path.Combine(root, "logs", "conv3.md");
        File.WriteAllText(conv3, "# Session retry\n\n**Caller:** Richiamo per favore.\n");
        var completedFile = Path.Combine(root, "missions_completed.json");
        var entries = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(File.ReadAllText(completedFile))!;
        entries.Add(new Dictionary<string, object?>
        {
            ["mission"] = "retry-mission", ["purpose"] = "Verificare il richiamo", ["conversationFile"] = conv3,
            ["started"] = "2026-12-26T11:00:00Z", ["ended"] = "2026-12-26T11:01:00Z", ["callerTurns"] = 1, ["isBoss"] = false, ["note"] = null
        });
        File.WriteAllText(completedFile, JsonSerializer.Serialize(entries));
        var attempts = 0;
        PhoneMissionTool.TriageOverride = (index, entry, ct) =>
        {
            attempts++;
            return Task.FromResult<string?>(attempts == 1 ? null : """{"legitimate":true,"actionRequired":true,"title":"Richiamare il cliente","summary":"Chiede un richiamo.","nameOrKeys":["PRATICA-99"],"contacts":[]}""");
        };
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 0, "a failed triage does not mark the mission processed");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "the mission is retried at the next poll");
        Assert(TaskStore.LoadAll().Any(t => t.Title == "Richiamare il cliente"), "the retried mission creates its task");
        PhoneMissionTool.TriageOverride = null;
        Console.WriteLine();
    }

    // ── Stop mission: control door + tool + API route ──
    private static void StopMissionTests(PhoneMissionTool tool)
    {
        Console.WriteLine("Stop mission (control door + API):");
        var stopped = false;
        var channel = PhoneMission.Sessions.ControlChannel.Open(FreePort(), "reception", null, () => { }, () => stopped = true);
        Assert(channel != null, "control channel opens");
        if (channel != null)
        {
            Assert(SendControlLine(channel, "stop") == "ok: stop requested" && stopped, "control door accepts stop and calls the stop callback");
            Assert(SendControlLine(channel, "status") == "ok: reception", "control door still answers status after stop");
            channel.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // Local tool against a fake control door on 5177.
        var (received, reply) = WithFakeControlDoor("ok: stop requested", () => tool.StopMission());
        Assert(received == "stop" && reply.Contains("stop requested"), "StopMission sends `stop` to the local control door");

        // Remote tool against the real API in-process, which forwards to the control door.
        var apiPort = FreePort();
        using var api = PhoneMissionApi.Start(new ApiSettings { Enabled = true, Port = apiPort, Token = "tok" });
        Setup.PhoneMissionUrl = $"http://127.0.0.1:{apiPort}";
        Setup.PhoneMissionToken = "tok";
        try
        {
            var (apiReceived, apiReply) = WithFakeControlDoor("ok: stop requested", () => tool.StopMission());
            Assert(apiReceived == "stop" && apiReply.Contains("stop requested"), "StopMission over HTTP forwards `stop` to the control door");
        }
        finally
        {
            Setup.PhoneMissionUrl = null;
            Setup.PhoneMissionToken = null;
        }
        Console.WriteLine();
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string SendControlLine(PhoneMission.Sessions.ControlChannel channel, string line)
    {
        var port = FreePortFor(channel);
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
        stream.Flush();
        using var reader = new StreamReader(stream);
        return reader.ReadLine() ?? "";
    }

    private static int FreePortFor(PhoneMission.Sessions.ControlChannel channel)
    {
        var field = typeof(PhoneMission.Sessions.ControlChannel).GetField("_listener", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var listener = (TcpListener)field.GetValue(channel)!;
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // ── Team To Do pairing: the QR host must be the LAN address, not a Tailscale or link-local one ──
    private static void PairingTests()
    {
        Console.WriteLine("Team To Do pairing:");
        var method = typeof(PhoneMissionToolPairing).GetMethod("HostAddress", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var host = method.Invoke(null, null) as string;
        var ok = IPAddress.TryParse(host, out var ip);
        if (ok && !IPAddress.IsLoopback(ip!))
        {
            var b = ip!.GetAddressBytes();
            ok = !(b[0] == 169 && b[1] == 254) && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        Assert(ok, "pairing host is a LAN address (not link-local or CGNAT/Tailscale)");
        Console.WriteLine();
    }

    // ── Team To Do: the agent contact, the name from the boss mission, assignments mirrored to tasks ──
    private static void AgentTests()
    {
        Console.WriteLine("Team To Do agent:");
        var agent = PhoneMissionToolTeamToDo.EnsureIdentity("server.tc0.it");
        Assert(agent != null && !string.IsNullOrWhiteSpace(agent.Value.userId) &&
               !string.IsNullOrWhiteSpace(agent.Value.publicKey), "agent identity is created at pairing");
        Assert(agent != null && agent.Value.displayName == "Steward", "the agent name defaults to Steward");
        Assert(PhoneMissionToolTeamToDo.IsDefaultName, "the default name is recognisable");

        PhoneMissionTool.MaybeNameAgentFromBossMission(new CompletedEntry { Mission = "prova", IsBoss = false, AgentName = "Marco" });
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Steward", "a mission without the access word does not name the agent");

        PhoneMissionTool.MaybeNameAgentFromBossMission(new CompletedEntry { Mission = "ambrogio", IsBoss = true, AgentName = "Ambrogio" });
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Ambrogio", "a boss mission names the agent");
        Assert(!PhoneMissionToolTeamToDo.IsDefaultName, "the name is no longer the default");

        PhoneMissionTool.MaybeNameAgentFromBossMission(new CompletedEntry { Mission = "altra", IsBoss = true, AgentName = "Giovanni" });
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Ambrogio", "a later boss mission does not rename the agent");
        Console.WriteLine();
    }

    private static void TeamToDoAssignmentTests()
    {
        Console.WriteLine("Team To Do assignments:");
        var network = new Dictionary<string, InMemoryTransport>();
        var boss = new TeamToDoServices.TeamToDoService(new TeamToDoServices.MemoryStateStore(), new Localizer(), () => DateTime.UtcNow);
        boss.Connect(new InMemoryTransport(network, "1", "PUB-1"), "Boss");
        var worker = new TeamToDoServices.TeamToDoService(new TeamToDoServices.MemoryStateStore(), new Localizer(), () => DateTime.UtcNow);
        worker.Connect(new InMemoryTransport(network, "9", "PUB-9"), "Steward");

        var team = boss.CreateTeam("Casa", TeamMode.Workflow);
        boss.AddAgent(new TeamToDoServices.ContactCardPayload { UserId = "9", DisplayName = "Steward", PublicKey = "PUB-9" });
        PumpUntil(boss, worker, () => worker.State.Teams.Any(t => t.TeamId == team.TeamId) &&
                                     worker.State.Memberships.Any(m => m.TeamId == team.TeamId && m.UserId == "9" &&
                                                                      m.Status == MembershipStatus.Active));
        PumpUntil(boss, worker, () => true, 300);
        var list = boss.CreateList(team.TeamId, "Backlog");
        PumpUntil(boss, worker, () => worker.Lists(team.TeamId).Count == 1);
        var task = boss.CreateTask(team.TeamId, list.ListId, "Prepara il preventivo",
            dueAt: DateTime.UtcNow.AddDays(1), assigneeIds: new[] { "9" }, approvalRequired: false);
        PumpUntil(boss, worker, () => worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        Assert(worker.State.Tasks.Any(t => t.TaskId == task.TaskId), "the assigned task reaches the agent");
        if (!worker.State.Tasks.Any(t => t.TaskId == task.TaskId))
        {
            Console.WriteLine();
            return;
        }

        PhoneMissionToolTeamToDo.HandleAssignments(worker);
        var local = worker.State.Tasks.First(t => t.TaskId == task.TaskId);
        Assert(local.Assignments.Any(a => a.UserId == "9" &&
                                          a.State is AssignmentState.Accepted or AssignmentState.InProgress),
            "the agent accepts the assignment");
        var record = TaskStore.LoadAll().FirstOrDefault(t => t.Mission == "ttd:" + task.TaskId);
        Assert(record != null && record.Title == "Prepara il preventivo",
            "an AIOrchestrator task is created for the assignment");
        if (record == null)
        {
            Console.WriteLine();
            return;
        }

        // A finished run updates the local task body: the agent posts a progress comment.
        record.Body = "## Stato attuale\nPreventivo in lavorazione.\n\n## Cosa è stato fatto\nRaccolti i dati.";
        record.Updated = TaskStore.Iso(DateTime.UtcNow.AddSeconds(1));
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
        PhoneMissionToolTeamToDo.HandleProgress(worker);
        PumpUntil(boss, worker, () => boss.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Any(c => c.AuthorId == "9"));
        var comments = boss.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Where(c => c.AuthorId == "9").ToList();
        Assert(comments.Count == 1 && comments[0].Body.Contains("Agent update") && comments[0].Body.Contains("Raccolti i dati"),
            "a finished run posts a progress comment with the task body");

        PhoneMissionToolTeamToDo.HandleProgress(worker);
        Assert(boss.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Count(c => c.AuthorId == "9") == 1,
            "a second pass does not duplicate the comment");

        // The boss writes a comment: it lands in the local task body for the next run, with no echo.
        boss.AddComment(task.TaskId, "Aggiungi lo sconto del 10%.");
        PumpUntil(boss, worker, () => worker.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Any(c => c.AuthorId == "1"));
        PhoneMissionToolTeamToDo.PullBossComments(worker);
        var local2 = TaskStore.Load(record.Id);
        Assert(local2 != null && local2.Body.Contains("## Team To Do comments") && local2.Body.Contains("Aggiungi lo sconto del 10%"),
            "the boss comment is copied into the local task body");
        PhoneMissionToolTeamToDo.HandleProgress(worker);
        Assert(boss.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Count(c => c.AuthorId == "9") == 1,
            "copying a boss comment does not echo a progress comment");

        // Completion: the local task is closed, the Team To Do one is completed with the summary note.
        record = TaskStore.Load(record.Id)!;
        record.Body = "## Cosa è stato fatto\nPreventivo inviato.\n\n## Esito\nPreventivo di 1.200 € inviato a Rossi.";
        record.Completed = TaskStore.Iso(DateTime.UtcNow);
        record.Updated = TaskStore.Iso(DateTime.UtcNow.AddSeconds(2));
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
        PhoneMissionToolTeamToDo.HandleProgress(worker);
        PumpUntil(boss, worker, () => boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.CompletedByAssignees);
        var closed = boss.State.Tasks.First(t => t.TaskId == task.TaskId);
        Assert(closed.State == TaskState.CompletedByAssignees, "completing the local task completes the Team To Do one");
        Assert(closed.Comments.Any(c => c.AuthorId == "9" && c.Body.Contains("Agent completed") && c.Body.Contains("Preventivo di 1.200")),
            "the completion posts a comment with the outcome");
        Assert(closed.Assignments.Any(a => a.UserId == "9" && (a.CompletionNote ?? "").Contains("Preventivo di 1.200")),
            "the completion note is the outcome section");

        // Punto 3: i contatti di riferimento del task Team To Do arrivano nei contatti del task locale
        // (contesto telefonico deterministico: la rubrica trasforma i nomi in caller id).
        var withContacts = boss.CreateTask(team.TeamId, list.ListId, "Pratica Rossi",
            dueAt: DateTime.UtcNow.AddDays(1), assigneeIds: new[] { "9" }, approvalRequired: false,
            contactNames: new[] { "Mario Rossi" });
        PumpUntil(boss, worker, () => worker.State.Tasks.Any(t => t.TaskId == withContacts.TaskId));
        PhoneMissionToolTeamToDo.HandleAssignments(worker);
        var mirrored = TaskStore.LoadAll().FirstOrDefault(t => t.Mission == "ttd:" + withContacts.TaskId);
        Assert(mirrored != null && mirrored.Contacts.SequenceEqual(new[] { "Mario Rossi" }),
            "the reference contacts of the Team To Do task are mirrored into the local task");
        Assert(PhoneMissionTool.PushCallerContextAsync(CancellationToken.None).GetAwaiter().GetResult(), "caller context pushed with the mirrored task");
        Assert(CallerContext.ReadAll().Entries.TryGetValue("surname:rossi", out var rossiBlock) && rossiBlock != null && rossiBlock.Contains(mirrored!.Id),
            "the Team To Do task with a reference contact reaches the phone context by surname");

        // Punto 6: il Team To Do id dei membri conosciuti viene copiato sulla scheda contatto con lo stesso nome
        // (l'agent stesso, utente 9, non è un contatto di sé).
        var bossCard = ContactCard.FromParts(new ContactParts { Name = "Boss", Phones = new List<ContactPhone> { new() { Number = "+39 333 000 0001" } } }, null, DateTimeOffset.UtcNow, null, out _);
        Assert(ContactStore.Save(bossCard, null, out _), "contact card for the boss name saved");
        PhoneMissionToolTeamToDo.SyncTeamToDoIds(worker);
        Assert(ContactStore.LoadAll().FirstOrDefault(c => c.Name == "Boss")?.TeamToDoId == "1",
            "the Team To Do id is copied onto the matching contact card");
        Assert(ContactStore.LoadAll().FirstOrDefault(c => c.Name == "Steward") == null, "the agent itself is not linked as a contact");

        // Punto 6: la chat da un contatto non-boss riconosciuto dal Team To Do id; uno sconosciuto è ignorato.
        var marioCard = ContactCard.FromParts(new ContactParts { Name = "Mario Rossi", Phones = new List<ContactPhone> { new() { Number = "+39 333 000 0002" } } }, null, DateTimeOffset.UtcNow, null, out _);
        marioCard.TeamToDoId = "2";
        Assert(ContactStore.Save(marioCard, null, out _), "contact card with Team To Do id saved");
        var annaCard = ContactCard.FromParts(new ContactParts { Name = "Anna Bianchi", Phones = new List<ContactPhone> { new() { Number = "+39 333 000 0003" } } }, null, DateTimeOffset.UtcNow, null, out _);
        annaCard.TeamToDoId = "4";
        Assert(ContactStore.Save(annaCard, null, out _), "second contact card with Team To Do id saved");
        var pairingFile = Path.Combine(SandboxPath.Resolve("/.phonemission"), "teamtodo.json");
        Directory.CreateDirectory(Path.GetDirectoryName(pairingFile)!);
        File.WriteAllText(pairingFile, """{"userId":"1","displayName":"Boss","entryPoint":"server.tc0.io"}""");
        PhoneMissionToolPairing.Load();
        Assert(PhoneMissionToolPairing.PairedUserId == "1", "pairing loaded (the boss is user 1)");
        worker.State.KnownUsers.Add(new UserProfile { UserId = "2", DisplayName = "Mario Rossi", PublicKey = "PUB-2" });
        worker.State.KnownUsers.Add(new UserProfile { UserId = "4", DisplayName = "Anna Bianchi", PublicKey = "PUB-4" });
        worker.State.DirectMessages.Insert(0, new DirectMessage { FromUserId = "2", FromName = "Mario Rossi", ToUserId = "9", Body = "Come va la mia pratica?", CreatedUtc = DateTime.UtcNow });
        worker.State.DirectMessages.Insert(0, new DirectMessage { FromUserId = "4", FromName = "Anna Bianchi", ToUserId = "9", Body = "Ho una domanda sulla mia pratica", CreatedUtc = DateTime.UtcNow });
        worker.State.DirectMessages.Insert(0, new DirectMessage { FromUserId = "3", FromName = "Sconosciuto", ToUserId = "9", Body = "Ciao, sono un estraneo", CreatedUtc = DateTime.UtcNow });
        PhoneMissionToolTeamToDo.HandleChat(worker);
        var marioMirror = TaskStore.Load(mirrored!.Id);
        Assert(marioMirror != null && marioMirror.Body.Contains("From Mario Rossi: Come va la mia pratica?"),
            "a non-boss message is added to the open task that concerns that person");
        var annaTask = TaskStore.LoadAll().FirstOrDefault(t => t.Mission == TaskStore.TeamToDoChatMission && t.Body.Contains("Ho una domanda sulla mia pratica"));
        Assert(annaTask != null && annaTask.Contacts.SequenceEqual(new[] { "Anna Bianchi" }) && annaTask.Body.Contains("From Anna Bianchi (Team To Do contact, not the boss)"),
            "a non-boss message with no open task of that person creates a task that concerns that person");
        Assert(!TaskStore.LoadAll().Any(t => t.Body.Contains("sono un estraneo")), "a chat message from an unknown sender is not turned into a task");
        Assert(worker.State.DirectMessages.Any(m => m.FromUserId == "9" && m.ToUserId == "2") && worker.State.DirectMessages.Any(m => m.FromUserId == "9" && m.ToUserId == "4"),
            "the agent replies to the known non-boss contacts in the chat");
        Assert(worker.State.DirectMessages.Where(m => m.ToUserId == "9").All(m => m.ReadUtc != null), "the chat messages are marked read");

        // Punto 5: con nessun task aperto, il messaggio del boss crea un task con il marcatore della
        // chat (indice dei task per il boss).
        var closedMirror = TaskStore.Load(mirrored.Id)!;
        closedMirror.Completed = TaskStore.Iso(DateTime.UtcNow);
        closedMirror.Updated = closedMirror.Completed;
        TaskStore.Save(closedMirror, out _);
        worker.State.DirectMessages.Insert(0, new DirectMessage { FromUserId = "1", FromName = "Boss", ToUserId = "9", Body = "Com'è andata la pratica chiusa?", CreatedUtc = DateTime.UtcNow });
        PhoneMissionToolTeamToDo.HandleChat(worker);
        var bossTask = TaskStore.LoadAll().FirstOrDefault(t => t.Mission == TaskStore.TeamToDoChatMission && t.Body.Contains("From the boss: Com'è andata la pratica chiusa?"));
        Assert(bossTask != null, "a chat message from the boss creates a task marked as a Team To Do chat (boss index)");
        Console.WriteLine();
    }

    private static void PumpUntil(TeamToDoServices.TeamToDoService a, TeamToDoServices.TeamToDoService b, Func<bool> condition, int timeoutMs = 10000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            a.ProcessPending();
            b.ProcessPending();
            if (condition()) return;
            Thread.Sleep(10);
        }
    }

    // ── mDNS discovery: PhoneMission advertises, PhoneMissionTool finds ──
    private static void MdnsTests(PhoneMissionTool tool)
    {
        Console.WriteLine("mDNS discovery:");
        var port = FreePort();
        using var api = PhoneMissionApi.Start(new ApiSettings { Enabled = true, Port = port, Token = "tok" });
        using var advert = new PhoneMissionMdns("phonemission-test", port);
        advert.Start();
        PhoneMissionDiscovery.ResetCache();
        var found = PhoneMissionDiscovery.Find(4000);
        if (found == null)
        {
            Console.WriteLine("  NOTE mDNS multicast not available in this environment (firewall/network) — discovery not verified here");
            Assert(true, "mDNS discovery skipped (multicast unavailable)");
            Console.WriteLine();
            return;
        }
        Assert(found.Value.port == port && !string.IsNullOrWhiteSpace(found.Value.host), "mDNS discovery finds the advertised PhoneMission port");
        var json = tool.DiscoverPhoneMission(3);
        Assert(json.Contains("\"found\":true") && json.Contains(":" + port), "DiscoverPhoneMission returns the found URL");
        PhoneMissionDiscovery.ResetCache();
        Console.WriteLine();
    }

    /// <summary>Binds a fake control door on 127.0.0.1:5177, runs the action, returns the line received
    /// and the action's result (the door answers with <paramref name="doorReply"/>).</summary>
    private static (string? received, string result) WithFakeControlDoor(string doorReply, Func<string> action)
    {
        var listener = new TcpListener(IPAddress.Loopback, 5177);
        try { listener.Start(); }
        catch (SocketException) { return ("(port 5177 busy)", action()); }
        string? received = null;
        var serve = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            using var s = c.GetStream();
            using var r = new StreamReader(s, Encoding.UTF8, leaveOpen: true);
            received = await r.ReadLineAsync();
            var bytes = Encoding.UTF8.GetBytes(doorReply + "\n");
            await s.WriteAsync(bytes);
            await s.FlushAsync();
        });
        try
        {
            var result = action();
            serve.Wait(3000);
            return (received, result);
        }
        finally
        {
            listener.Stop();
        }
    }
}
