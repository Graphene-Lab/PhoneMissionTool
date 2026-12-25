using System.Net;
using System.Net.Sockets;
using AIOrchestrator;
using AIOrchestrator.API;
using AIOrchestrator.Contacts;
using AIOrchestrator.Tasks;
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
}
