using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AIOrchestrator;
using AIOrchestrator.API;
using AIOrchestrator.Contacts;
using AIOrchestrator.Tasks;
using PhoneMission.Automation;
using PhoneMission.Logging;
using PhoneMission.Missions;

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

    private static int Main()
    {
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
        ComplexFlowTests(tool, root);
        ApiModeTests(tool, root);
        PhoneMissionSimulationTests(tool, root);

        Console.WriteLine($"\n{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    private static void LocalMissionTests(PhoneMissionTool tool, string root)
    {
        Console.WriteLine("Local missions:");
        var created = tool.CreateMission("callback-rossi", "Informare Rossi del preventivo",
            "Sei l'assistente che richiama il cliente.", "Devi dire a Rossi l'importo del preventivo.",
            "Chiama Rossi e riferisci l'importo.", "outgoing",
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
        Assert(tool.CreateMission("bad", "x", "r", "c", "", "outgoing", "", true).Contains("error"), "outgoing mission without targets is refused");
        Assert(tool.CreateMission("callback-rossi", "x", "r", "c", "", "incoming", "", true).Contains("error"), "duplicate mission name is refused");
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
            "", "outgoing", "[{\"number\":\"+393331234567\",\"name\":\"Mario Rossi\"}]", true);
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
}
