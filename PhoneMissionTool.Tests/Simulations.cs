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

/// <summary>
/// Live simulations: a simulated boss (a real Team To Do identity on the cloud router) pairs with the
/// tool through the real pairing listener, the agent connects through the real router, and a series
/// of scenarios covers tasks assigned in Team To Do and tasks born from PhoneMission missions.
/// Run with: dotnet run --project PhoneMissionTool.Tests -- --simulate
/// </summary>
internal static class Simulations
{
    private const string EntryPoint = "server.tc0.it";

    private static int _ok, _fail, _total, _scenario;
    private static TeamToDoServices.TeamToDoService _boss = null!;
    private static TeamToDoServices.ContactCardPayload _agentCard = null!;
    private static string _root = "";
    private static string _sandbox = "";
    private static string _bossDir = "";
    private static string _agentUserId = "";
    private static int _seq;

    private static void Assert(bool condition, string name)
    {
        _total++;
        if (condition) { _ok++; Console.WriteLine($"  OK   {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL {name}"); }
    }

    private static void Scenario(string title)
    {
        _scenario++;
        Console.WriteLine($"\nS{_scenario:00} {title}");
    }

    public static int Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Log.IsEnabled = true;
        Console.WriteLine("PhoneMissionTool — live simulations (Team To Do + PhoneMission)\n");
        var temp = Path.Combine(Path.GetTempPath(), "PhoneMissionTool.Simulations", Guid.NewGuid().ToString("N"));
        _sandbox = Path.Combine(temp, "sandbox");
        _root = Path.Combine(temp, "phonemission");
        _bossDir = Path.Combine(temp, "boss-app");
        Directory.CreateDirectory(_sandbox);
        Directory.CreateDirectory(Path.Combine(_root, "missions"));
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        Directory.CreateDirectory(_bossDir);
        Setup.TrySetDocumentsPath(_sandbox, out _);
        Setup.BackgroundLoopsEnabled = false;
        Setup.PhoneMissionRoot = _root;
        Setup.UnifiedContacts = true;
        Setup.PhoneMissionUrl = null;
        ContactMemory.Configure(_root, true);
        MissionsCompleted.Root = _root;

        // Fresh identities per run: the isolated storage of the assembly would otherwise reuse the
        // key pair of the previous run, whose router session may still be open.
        var run = Guid.NewGuid().ToString("N");
        using (var fresh = TeamToDoServices.IdentityService.Create(EntryPoint, null, "Steward", "agent-sim-" + run))
        {
            Directory.CreateDirectory(Path.Combine(_sandbox, ".phonemission"));
            File.WriteAllText(Path.Combine(_sandbox, ".phonemission", "agent.json"), JsonSerializer.Serialize(new
            {
                passphrase = fresh.Passphrase,
                userId = fresh.UserId,
                publicKey = fresh.PublicKey,
                displayName = "Steward",
                entryPoint = EntryPoint
            }));
        }

        // The simulated boss is a real Team To Do identity on the cloud router.
        using var bossIdentity = TeamToDoServices.IdentityService.Create(EntryPoint, null, "Boss", "boss-sim-" + run);
        File.WriteAllText(Path.Combine(_bossDir, "identity.passphrase"), bossIdentity.Passphrase);
        var bossStore = new TeamToDoServices.JsonStateStore(Path.Combine(_bossDir, "teamtodo-state.json"));
        _boss = new TeamToDoServices.TeamToDoService(bossStore, new Localizer(), () => DateTime.UtcNow);
        _boss.Connect(bossIdentity.CreateTransport(), "Boss");
        _boss.State.Settings.EntryPoint = EntryPoint;
        _boss.SetLanguage(Language.It);
        Console.WriteLine($"Boss {_boss.MeId} — data dir {_bossDir}");
        Wait(() => _boss.IsConnected, 60000);

        var tool = new PhoneMissionTool();
        var code = ((IToolQrSetup)tool).GetSetupCode()!;
        Scenario("Abbinamento con il boss simulato (listener vero, router vero)");
        var agentBefore = Pair(code, _boss, "it");
        Assert(agentBefore != null, "pairing accepted by the real listener");
        _agentCard = agentBefore!;
        _agentUserId = _agentCard.UserId;
        Assert(_agentCard.DisplayName == "Steward", "the agent starts with the default name Steward");
        PhoneMissionToolTeamToDo.Start();
        Console.WriteLine($"  agent {_agentUserId}");

        var main = _boss.CreateTeam("Simulazioni", TeamMode.Workflow);
        _boss.AddAgent(_agentCard);
        _boss.SaveSettings();
        var probe = NewTask(main, "Probe di connessione", _agentUserId);
        var online = Wait(() => BossTask(probe.TaskId).Assignments.Any(a => a.UserId == _agentUserId && a.State != AssignmentState.PendingAcceptance), 90000,
            () => _boss.AddAgent(_agentCard));
        Assert(online, "the agent connects to the router and accepts the first assignment");
        if (!online)
        {
            Console.WriteLine($"  agent status: {PhoneMissionToolTeamToDo.DebugStatus}");
            Console.WriteLine($"  probe assignment: {BossTask(probe.TaskId).Assignments.FirstOrDefault()?.State} task state: {BossTask(probe.TaskId).State} members on boss: {_boss.Members(main.TeamId).Count}");
            Console.WriteLine($"\n{_ok}/{_total} passed, {_fail} failed");
            return 1;
        }

        // S01 — assignment in Team To Do: accepted and mirrored to an AIOrchestrator task.
        Scenario("Task in Team To Do (workflow): accettato e specchiato in un task AIOrchestrator");
        var local = LocalFor(probe.TaskId);
        Assert(local != null && local.Title == "Probe di connessione", "the assignment becomes an AIOrchestrator task");

        // S02 — a finished run posts a progress comment in the app language.
        Scenario("Giro concluso: commento di avanzamento in italiano");
        SimulateRun(local!, "## Stato attuale\nPrima verifica in corso.\n\n## Cosa è stato fatto\nContattato il fornitore.");
        Assert(Wait(() => Comments(probe.TaskId, _agentUserId).Any(c => c.Body.Contains("Aggiornamento dell'agent") && c.Body.Contains("Contattato il fornitore")), 30000),
            "a progress comment in Italian with the task body is posted");

        // S03 — a second save within a minute is deferred, then posted once the window elapses.
        Scenario("Salvataggio ravvicinato: rinviato, poi pubblicato una volta sola");
        var count = Comments(probe.TaskId, _agentUserId).Count;
        SimulateRun(local!, "## Stato attuale\nSecondo salvataggio ravvicinato.");
        Thread.Sleep(6000);
        Assert(Comments(probe.TaskId, _agentUserId).Count == count, "no duplicate comment within the rate window");
        Assert(Wait(() => Comments(probe.TaskId, _agentUserId).Any(c => c.Body.Contains("Secondo salvataggio ravvicinato")), 80000),
            "the deferred update is posted when the window elapses");
        count = Comments(probe.TaskId, _agentUserId).Count;

        // S04 — the boss comments and the comment lands in the local task body (English header).
        Scenario("Commento del boss: copiato nel corpo del task locale, senza eco");
        _boss.AddComment(probe.TaskId, "Aggiungi anche il costo di spedizione.");
        Assert(Wait(() => LocalFor(probe.TaskId)?.Body.Contains("Aggiungi anche il costo di spedizione.") == true, 20000),
            "the boss comment is copied into the local task body");
        Assert(LocalFor(probe.TaskId)!.Body.Contains("## Team To Do comments"), "the section header is the English one");
        Assert(Comments(probe.TaskId, _agentUserId).Count == count, "copying the comment does not echo a progress comment");

        // S05 — completion: outcome comment, note, waiting for the boss approval, then Approved.
        Scenario("Completamento: commento con l'esito, nota, attesa di approvazione e approvazione");
        local = LocalFor(probe.TaskId)!;
        SimulateRun(local, "## Cosa è stato fatto\nFornitore contattato.\n\n## Esito\nConfermato il prezzo di 450 €.", completed: true);
        Assert(Wait(() => BossTask(probe.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval, 30000),
            "the Team To Do task is completed (waiting for the boss approval)");
        var closed = BossTask(probe.TaskId);
        Assert(closed.Comments.Any(c => c.AuthorId == _agentUserId && c.Body.Contains("L'agent ha concluso il task") && c.Body.Contains("450 €")),
            "a completion comment in Italian carries the outcome");
        Assert(closed.Assignments.Any(a => a.UserId == _agentUserId && (a.CompletionNote ?? "").Contains("Confermato il prezzo")),
            "the completion note is the outcome section");
        _boss.ApproveTask(probe.TaskId);
        Assert(Wait(() => BossTask(probe.TaskId).State == TaskState.Approved, 20000), "the boss approves and the task is Approved");

        // S06 — completion is idempotent.
        Scenario("Task già completato: nessuna seconda chiusura");
        var closedComments = Comments(probe.TaskId, _agentUserId).Count;
        SimulateRun(LocalFor(probe.TaskId)!, "## Esito\nConfermato il prezzo di 450 €.", completed: true);
        Thread.Sleep(5000);
        Assert(Comments(probe.TaskId, _agentUserId).Count == closedComments, "no extra comment on an already completed task");

        // S07 — simple team: assignment accepted at once and mirrored.
        Scenario("Task in un team Simple: accettato subito e specchiato");
        var simple = _boss.CreateTeam("Semplice", TeamMode.Simple);
        var t1 = NewTask(simple, "Ordinare i campioni", _agentUserId);
        Assert(Wait(() => LocalFor(t1.TaskId) != null, 30000), "the simple assignment becomes an AIOrchestrator task");

        // S08 — two tasks at once in the same team.
        Scenario("Due task insieme nello stesso team");
        var t2 = NewTask(simple, "Preparare la fattura", _agentUserId);
        var t3 = NewTask(simple, "Chiamare il commercialista", _agentUserId);
        Assert(Wait(() => LocalFor(t2.TaskId) != null && LocalFor(t3.TaskId) != null, 40000), "both tasks are mirrored");

        // S09 — a task assigned to someone else is not taken by the agent.
        Scenario("Task assegnato a un altro membro: l'agent non lo tocca");
        var t4 = NewTask(simple, "Compito del boss", _boss.MeId);
        Thread.Sleep(6000);
        Assert(LocalFor(t4.TaskId) == null, "a task not assigned to the agent is not mirrored");

        // S10 — a team created after pairing includes the agent.
        Scenario("Team creato dopo l'abbinamento: l'agent è già membro");
        var late = _boss.CreateTeam("Ufficio", TeamMode.Workflow);
        Assert(_boss.Members(late.TeamId).Any(m => m.UserId == _agentUserId && m.Status == MembershipStatus.Active),
            "the new team includes the agent as active member");
        var t5 = NewTask(late, "Aggiornare il listino", _agentUserId);
        Assert(Wait(() => LocalFor(t5.TaskId) != null, 40000), "a task assigned in the new team is mirrored");

        // S11 — per-task rate window: another task posts at once.
        Scenario("Secondo task: il commento parte subito (finestra per task)");
        var l5 = LocalFor(t5.TaskId)!;
        SimulateRun(l5, "## Stato attuale\nListino in revisione.");
        Assert(Wait(() => Comments(t5.TaskId, _agentUserId).Any(c => c.Body.Contains("Listino in revisione")), 30000),
            "the other task posts its progress comment right away");

        // S12 — the boss comment round-trips into the next progress comment.
        Scenario("Giro successivo: il commento del boss compare nel corpo e nel commento");
        _boss.AddComment(t5.TaskId, "Ricordati dello sconto rivenditori.");
        Assert(Wait(() => LocalFor(t5.TaskId)?.Body.Contains("Ricordati dello sconto rivenditori.") == true, 20000), "boss comment copied");
        var l5b = LocalFor(t5.TaskId)!;
        // The session-close update writes the body with its own sections, dropping the comments section.
        l5b.Body = "## Stato attuale\nListino in revisione.\n\n## Cosa è stato fatto\nApplicato lo sconto rivenditori.";
        l5b.Updated = TaskStore.Iso(DateTime.UtcNow.AddSeconds(5));
        TaskStore.Save(l5b, out _);
        TaskStore.NotifyRunUpdated(l5b);
        Assert(Wait(() => Comments(t5.TaskId, _agentUserId).Any(c => c.Body.Contains("Applicato lo sconto") && !c.Body.Contains("Ricordati dello sconto")), 90000),
            "the next progress comment carries the new work without echoing the boss comment");
        Assert(Wait(() => LocalFor(t5.TaskId)?.Body.Contains("Ricordati dello sconto rivenditori.") == true &&
                          LocalFor(t5.TaskId)!.Body.Contains("## Team To Do comments"), 15000),
            "the boss comment is put back in the local body after the rewrite");

        // S13 — re-pairing is idempotent: same identity, no duplicate contact or membership.
        Scenario("Ri-abbinamento: stessa identità, nessun contatto o membro duplicato");
        var again = Pair(code, _boss, "en");
        Assert(again != null && again.UserId == _agentUserId, "the re-pairing returns the same agent identity");
        _boss.AddAgent(again!);
        Assert(_boss.Contacts().Count(c => c.UserId == _agentUserId) == 1, "one contact, not two");
        Assert(_boss.Members(simple.TeamId).Count(m => m.UserId == _agentUserId) == 1, "one membership per team");

        // S14 — language switch: the next comment is in English.
        Scenario("Lingua cambiata al ri-abbinamento: commento in inglese");
        var l1 = LocalFor(t1.TaskId)!;
        l1.Body = "## Stato attuale\nCampioni ordinati.";
        l1.Updated = TaskStore.Iso(DateTime.UtcNow.AddSeconds(10));
        TaskStore.Save(l1, out _);
        TaskStore.NotifyRunUpdated(l1);
        Assert(Wait(() => Comments(t1.TaskId, _agentUserId).Any(c => c.Body.Contains("Agent update") && c.Body.Contains("Campioni ordinati")), 30000),
            "the progress comment is in English after pairing in English");

        // S15 — a PhoneMission mission without the access word does not name the agent.
        Scenario("Missione senza parola d'accesso: l'agent resta Steward");
        WriteMission("sollecito", "Sei Marco Bianchi, un venditore della filiale italiana.");
        AppendCompleted("sollecito", isBoss: false, agentName: "Marco Bianchi");
        PhoneMissionTool.TriageOverride = (i, e, ct) => Task.FromResult<string?>(
            """{"legitimate":true,"actionRequired":true,"title":"Richiamare il cliente del sollecito","summary":"Il cliente chiede un richiamo.","nameOrKeys":[],"contacts":[]}""");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "the mission is processed");
        Assert(TaskStore.LoadAll().Any(t => t.Title == "Richiamare il cliente del sollecito" && t.Mission == "sollecito"), "the mission creates a task");
        Thread.Sleep(4000);
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Steward", "a non-boss mission does not name the agent");

        // S16 — a boss mission names the agent and renames the contact in Team To Do.
        Scenario("Missione col boss: l'agent prende il nome della missione e il contatto si rinomina");
        WriteMission("segreteria", "Sei Ambrogio, l'assistente personale di Andrea Bruno.");
        AppendCompleted("segreteria", isBoss: true, agentName: "Ambrogio");
        PhoneMissionTool.TriageOverride = (i, e, ct) => Task.FromResult<string?>(
            """{"legitimate":true,"actionRequired":true,"title":"Preparare il riepilogo per il boss","summary":"Il boss chiede un riepilogo.","nameOrKeys":[],"contacts":[]}""");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "the boss mission is processed");
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Ambrogio", "the agent takes the name of the boss mission");
        var renamed = Wait(() => _boss.Contacts().Any(c => c.UserId == _agentUserId && c.DisplayName == "Ambrogio"), 30000);
        if (!renamed) Console.WriteLine($"  agent status: {PhoneMissionToolTeamToDo.DebugStatus}");
        Assert(renamed, "the Team To Do contact is renamed Ambrogio");
        Assert(Wait(() => _boss.Members(main.TeamId).Any(m => m.UserId == _agentUserId && m.DisplayName == "Ambrogio"), 30000),
            "the team membership carries the new name");

        // S17 — a later boss mission with another name does not rename.
        Scenario("Seconda missione col boss con un altro nome: il nome resta Ambrogio");
        WriteMission("qjmotor", "Sei Marco Bianchi, un venditore della filiale italiana di QJMOTOR.");
        AppendCompleted("qjmotor", isBoss: true, agentName: "Marco Bianchi");
        PhoneMissionTool.TriageOverride = (i, e, ct) => Task.FromResult<string?>(
            """{"legitimate":true,"actionRequired":true,"title":"Preventivo moto per il boss","summary":"Il boss chiede un preventivo.","nameOrKeys":[],"contacts":[]}""");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "the second boss mission is processed");
        Thread.Sleep(4000);
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Ambrogio", "a later boss mission does not rename the agent");

        // S18 — mission.json agentName wins over the role's first sentence.
        Scenario("Campo agentName in mission.json: vince sul role.md");
        WriteMission("assistente", "Sei un assistente amministrativo che telefona per conto della propria azienda.", "Cesare");
        var missionJson = tool.GetMission("assistente");
        Assert(missionJson.Contains("\"agentName\":\"Cesare\""), "GetMission reports agentName from mission.json");

        // S19 — a mission task runs and completes without touching Team To Do (no counterpart).
        Scenario("Task nato da una missione: giro e chiusura senza controparte Team To Do");
        var missionTask = TaskStore.LoadAll().First(t => t.Title == "Preparare il riepilogo per il boss");
        SimulateRun(missionTask, "## Cosa è stato fatto\nRiepilogo preparato.\n\n## Esito\nRiepilogo inviato.", completed: true);
        Thread.Sleep(6000);
        Assert(TaskStore.Load(missionTask.Id)!.Completed != null, "the mission task is closed");
        Assert(_boss.State.Tasks.All(t => t.Comments.All(c => !c.Body.Contains("Riepilogo preparato"))),
            "no Team To Do comment for a mission-only task");

        // S20 — an illegitimate request creates no task.
        Scenario("Richiesta illegittima: nessun task creato");
        WriteMission("sondaggio", "Sei un operatore di sondaggi.");
        AppendCompleted("sondaggio", isBoss: false, agentName: null);
        var before = TaskStore.LoadAll().Count;
        PhoneMissionTool.TriageOverride = (i, e, ct) => Task.FromResult<string?>(
            """{"legitimate":false,"actionRequired":false,"title":"","summary":"Richiesta abusiva.","nameOrKeys":[],"contacts":[]}""");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 1, "the mission is processed");
        Assert(TaskStore.LoadAll().Count == before, "no task is created for an illegitimate request");

        // S21 — the poll watermark: nothing new to process.
        Scenario("Watermark del poll: seconda passata senza novità");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 0, "the second poll processes nothing");

        // S22 — the agent still accepts a task assigned after the rename.
        Scenario("Task assegnato dopo la rinomina: accettato e specchiato come Ambrogio");
        var t6 = NewTask(late, "Chiudere il mese", _agentUserId);
        var mirrored6 = Wait(() => LocalFor(t6.TaskId) != null, 40000);
        if (!mirrored6) Console.WriteLine($"  agent status: {PhoneMissionToolTeamToDo.DebugStatus}");
        Assert(mirrored6, "the task assigned after the rename is mirrored");
        SimulateRun(LocalFor(t6.TaskId)!, "## Stato attuale\nChiusura del mese avviata.");
        Assert(Wait(() => Comments(t6.TaskId, _agentUserId).Any(c => c.Body.Contains("Agent update") && c.Body.Contains("Chiusura del mese avviata")), 30000),
            "the renamed agent posts its progress comment");

        _boss.SaveSettings();
        Console.WriteLine();
        Console.WriteLine($"BOSS_DIR={_bossDir}");
        Console.WriteLine($"{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    // ── helpers ──

    private static TeamToDoServices.ContactCardPayload? Pair(string code, TeamToDoServices.TeamToDoService boss, string language)
    {
        var uri = new Uri(code);
        var payload = JsonSerializer.Serialize(new
        {
            userId = boss.MeId,
            displayName = boss.State.Me?.DisplayName,
            publicKey = boss.State.Me?.PublicKey,
            entryPoint = boss.State.Settings.EntryPoint,
            language
        });
        using var http = new HttpClient();
        using var response = http.PostAsync($"http://127.0.0.1:{uri.Port}/pair?t={uri.AbsolutePath.Trim('/')}",
            new StringContent(payload, Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode) return null;
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("agent", out var agent)) return null;
        return new TeamToDoServices.ContactCardPayload
        {
            UserId = agent.GetProperty("userId").GetString(),
            DisplayName = agent.GetProperty("displayName").GetString(),
            PublicKey = agent.GetProperty("publicKey").GetString()
        };
    }

    private static void Pump(int milliseconds)
    {
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < end)
        {
            _boss.ProcessPending();
            Thread.Sleep(50);
        }
    }

    private static bool Wait(Func<bool> condition, int timeoutMs = 30000, Action? retry = null)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var nextRetry = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < end)
        {
            _boss.ProcessPending();
            if (condition()) return true;
            if (retry != null && DateTime.UtcNow >= nextRetry)
            {
                nextRetry = DateTime.UtcNow.AddSeconds(8);
                retry();
            }

            Thread.Sleep(50);
        }

        _boss.ProcessPending();
        return condition();
    }

    private static TaskItem BossTask(string taskId) => _boss.State.Tasks.First(t => t.TaskId == taskId);

    private static List<Comment> Comments(string taskId, string authorId) =>
        BossTask(taskId).Comments.Where(c => c.AuthorId == authorId).ToList();

    private static TaskRecord? LocalFor(string teamTaskId) =>
        TaskStore.LoadAll().FirstOrDefault(t => t.Mission == "ttd:" + teamTaskId);

    private static TaskItem NewTask(Team team, string title, string assignee)
    {
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        return _boss.CreateTask(team.TeamId, list.ListId, title, "", DateTime.UtcNow.AddDays(1), assigneeIds: new[] { assignee });
    }

    private static void SimulateRun(TaskRecord record, string body, bool completed = false)
    {
        record.Body = body;
        record.Updated = TaskStore.Iso(DateTime.UtcNow.AddSeconds(1));
        if (completed) record.Completed = TaskStore.Iso(DateTime.UtcNow);
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
    }

    private static void WriteMission(string name, string role, string? agentName = null)
    {
        var dir = Path.Combine(_root, "missions", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "role.md"), role + "\n");
        File.WriteAllText(Path.Combine(dir, "context.md"), "Contesto di prova.\n");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "Prompt di prova.\n");
        var plan = new Dictionary<string, object?> { ["mode"] = "incoming", ["purpose"] = role };
        if (agentName != null) plan["agentName"] = agentName;
        File.WriteAllText(Path.Combine(dir, "mission.json"), JsonSerializer.Serialize(plan));
    }

    private static void AppendCompleted(string mission, bool isBoss, string? agentName)
    {
        var conv = Path.Combine(_root, "logs", mission + "-" + (++_seq) + ".md");
        File.WriteAllText(conv, $"# Session {mission}\n\n**Caller:** Buongiorno, chiamo per una richiesta.\n");
        MissionsCompleted.Append(new CompletedMission
        {
            Mission = mission,
            Purpose = mission,
            ConversationFile = conv,
            Started = DateTime.UtcNow.AddMinutes(-5).ToString("O"),
            Ended = DateTime.UtcNow.ToString("O"),
            CallerTurns = 3,
            IsBoss = isBoss,
            AgentName = agentName,
            Note = null
        });
    }
}
