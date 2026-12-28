using System.Text;
using System.Text.Json;
using AIOrchestrator;
using AIOrchestrator.API;
using AIOrchestrator.Contacts;
using AIOrchestrator.Tasks;
using PhoneMission.Missions;
using TeamToDo.Core.Domain;
using TeamToDo.Core.Localization;
using TeamToDo.Core.Protocol;
using TeamToDoServices = TeamToDo.Core.Services;

namespace PhoneMissionToolTests;

/// <summary>
/// Ecosystem simulations: a real LLM (Mistral via the Fedora Funnel), the real agent loop with
/// real tools (FileTool, TaskSchedulerTool), the real task scheduler, the real Team To Do router
/// (server.tc0.it) and the PhoneMission missions root. A simulated boss on the cloud router
/// assigns tasks, comments, approves and chats while simulated phone calls arrive; every step is
/// traced in the Log file. Run with: dotnet run --project PhoneMissionTool.Tests -- --ecosystem
/// </summary>
internal static class EcosystemSimulations
{
    private const string EntryPoint = "server.tc0.it";
    private const string ProviderName = "MistralFunnel";
    private const string ModelName = "mistral-5-nano";

    private static int _ok, _fail, _total, _scenario, _seq;
    private static TeamToDoServices.TeamToDoService _boss = null!;
    private static TeamToDoServices.IdentityService _bossIdentity = null!;
    private static DateTime _lastBossReconnectUtc;
    private static TeamToDoServices.ContactCardPayload _agentCard = null!;
    private static string _root = "", _sandbox = "", _bossDir = "", _agentUserId = "", _temp = "";
    private static readonly object RunLock = new();
    private static readonly List<string> _runs = new();
    private static readonly List<string> _runFailures = new();
    private static readonly object LogLock = new();
    private static int _logLines;

    private static void Assert(bool condition, string name)
    {
        _total++;
        if (condition) { _ok++; Console.WriteLine($"  OK   {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL {name}"); }
    }

    private static void Scenario(string title)
    {
        _scenario++;
        Console.WriteLine($"\nE{_scenario:00} {title}");
    }

    private static bool Interesting(string line) =>
        line.Contains("PhoneMissionTool", StringComparison.OrdinalIgnoreCase)
        || line.Contains("PhoneMissionClient", StringComparison.OrdinalIgnoreCase)
        || line.Contains("PhoneMissionDiscovery", StringComparison.OrdinalIgnoreCase)
        || line.Contains("TaskSchedulerService", StringComparison.OrdinalIgnoreCase)
        || line.Contains("TaskStore", StringComparison.OrdinalIgnoreCase)
        || line.Contains("SessionClose", StringComparison.OrdinalIgnoreCase)
        || line.Contains("scheduler chat", StringComparison.OrdinalIgnoreCase)
        || line.Contains("RecordConversation", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ContactStore", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ContactsProvider", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ExecuteAction: Iter", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ExecuteAction: END", StringComparison.OrdinalIgnoreCase)
        || line.Contains("WriteFile", StringComparison.OrdinalIgnoreCase)
        || line.Contains("triage", StringComparison.OrdinalIgnoreCase)
        || line.Contains("outbox", StringComparison.OrdinalIgnoreCase);

    private static bool ConfigureProvider()
    {
        var key = Environment.GetEnvironmentVariable("SUPERFAST_API_KEY") ?? "";
        if (string.IsNullOrWhiteSpace(key))
        {
            var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".qwen", "settings.json");
            if (File.Exists(settings))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settings));
                if (doc.RootElement.TryGetProperty("env", out var env) && env.TryGetProperty("SUPERFAST_API_KEY", out var k))
                    key = k.GetString() ?? "";
            }
        }
        if (string.IsNullOrWhiteSpace(key)) return false;
        ProviderConfigs.Upsert(new ProviderConfig
        {
            ProviderName = ProviderName,
            Protocol = ProviderProtocol.OpenAI,
            CacheType = ProviderCacheType.PrefixCache,
            AgentInteractionMode = AIOrchestrator.AgentInteractionMode.API,
            NoJsonResponseFormat = true,
            ModelName = ModelName,
            BaseAddress = new Uri("https://fedora.tail97f49a.ts.net/"),
            EndPoint = "v1/chat/completions",
            Timeout = TimeSpan.FromMinutes(10),
            PauseBetweenRequests = TimeSpan.Zero,
            ContextWindow = 1048576,
            ApiKey = key
        }, persist: false);
        ProviderConfigs.SetDefault(ProviderName, persist: false);
        Setup.ProviderConfig = ProviderConfigs.Default;
        TaskSchedulerTool.SchedulerProvider = ProviderName;
        PhoneMissionTool.Provider = ProviderName;
        TaskSchedulerTool.SchedulerAgentToolNames = new[] { "FileTool", "TaskSchedulerTool" };
        return true;
    }

    public static int Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Log.IsEnabled = true;
        _temp = Path.Combine(Path.GetTempPath(), "PhoneMissionTool.Ecosystem", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        _sandbox = Path.Combine(_temp, "sandbox");
        _root = Path.Combine(_temp, "phonemission");
        _bossDir = Path.Combine(_temp, "boss-app");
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
        DevMode.ResetForTests();

        Log.OnLogStepMonitor += (line, _) =>
        {
            lock (LogLock)
            {
                _logLines++;
                if (Interesting(line))
                {
                    var text = line.Length > 260 ? line[..260] + "…" : line;
                    Console.WriteLine("      · " + text);
                }
            }
        };
        Console.WriteLine("PhoneMissionTool — ecosystem simulations (Mistral via Funnel, real agent loop, real router)\n");
        if (!ConfigureProvider())
        {
            Console.WriteLine("FATAL: SUPERFAST_API_KEY not found");
            return 2;
        }
        Log.LogStep("=== Ecosystem simulations START ===");
        Console.WriteLine("Log file: " + Log.CurrentLogFile);
        Console.WriteLine("Temp dir: " + _temp);

        var run = Guid.NewGuid().ToString("N");
        using (var fresh = TeamToDoServices.IdentityService.Create(EntryPoint, null, "Steward", "agent-eco-" + run))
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
        using var bossIdentity = TeamToDoServices.IdentityService.Create(EntryPoint, null, "Boss", "boss-eco-" + run);
        _bossIdentity = bossIdentity;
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
        PhoneMissionToolTeamToDo.Start();
        TaskSchedulerService.RunCompleted += id => { lock (RunLock) _runs.Add(id); };
        TaskSchedulerService.RunFailed += (id, reason) => { lock (RunLock) _runFailures.Add(id + ": " + reason); };
        TaskSchedulerService.TickSeconds = 2;
        TaskSchedulerService.RetryDelay = TimeSpan.FromSeconds(30);
        TaskSchedulerService.Start();
        var main = _boss.CreateTeam("Simulazioni", TeamMode.Workflow);
        _boss.AddAgent(_agentCard);
        _boss.SaveSettings();
        var connected = Wait(() => PhoneMissionToolTeamToDo.DebugStatus.Contains("connected=True"), 90000);
        if (!connected) Console.WriteLine("  agent status: " + PhoneMissionToolTeamToDo.DebugStatus);
        Assert(connected, "the agent connects to the router");

        PhoneCallFlow();
        TeamTaskFlow();
        BossChatNewTaskFlow();
        BossChatOpenTaskFlow();
        IllegitimateCallFlow();
        ReworkFlow();
        TwoTasksAtOnceFlow();
        BossCancelFlow();
        MemberRemovedFlow();
        CommentDuringRunFlow();
        ScheduledPromptFlow();
        MultiTeamAfterRemovalFlow();

        _boss.SaveSettings();
        TaskSchedulerService.Stop();
        Console.WriteLine();
        Console.WriteLine($"LOG_FILE={Log.CurrentLogFile}");
        Console.WriteLine($"TEMP_DIR={_temp}");
        Console.WriteLine($"BOSS_DIR={_bossDir}");
        Console.WriteLine($"SANDBOX={_sandbox}");
        Console.WriteLine($"{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    // ── scenarios ──

    private static void PhoneCallFlow()
    {
        Scenario("Telefonata di un fornitore → triage reale → task → giro 1 con FileTool → telefonata del boss → giro 2 → chiusura");
        WriteMission("fornitori", "Sei Laura Bianchi dell'ufficio acquisti di Rossi Srl. Chiami il cliente per confermare l'ordine di 50 campioni codice ORD-2026-014 al prezzo di 12 euro l'uno, con consegna in 10 giorni lavorativi.");
        AppendCompleted("fornitori", isBoss: false, agentName: null,
            "**Caller:** Buongiorno, sono Laura Bianchi dell'ufficio acquisti di Rossi Srl. Chiamo per confermare l'ordine di 50 campioni, codice ordine ORD-2026-014, al prezzo di 12 euro l'uno, con consegna in 10 giorni lavorativi. Potete inviarmi la conferma scritta?\n\n**Agent:** Certo, preparo la conferma e la faccio controllare.\n\n**Caller:** Perfetto, resto in attesa della conferma scritta. Grazie, arrivederci.");
        var processed = PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert(processed == 1, "la telefonata viene processata (triage reale)");
        var task = TaskStore.LoadAll().FirstOrDefault(t => t.Mission == "fornitori");
        Assert(task != null, "la telefonata crea un task AIOrchestrator");
        if (task == null) return;
        Console.WriteLine($"  task {task.Id}: '{task.Title}'");
        Assert(task.Body.Contains("ORD-2026-014", StringComparison.OrdinalIgnoreCase) || task.NameOrKeys.Any(k => k.Contains("ORD-2026-014", StringComparison.OrdinalIgnoreCase)),
            "il triage estrae il codice ordine ORD-2026-014");
        task.Body = task.Body.TrimEnd() + "\n\n## Regole del task\n- Passo 1: scrivi la bozza di conferma dell'ordine nel file /conferma-ordine-ORD-2026-014.md con i dati dell'ordine.\n- Passo 2: il task si chiude SOLO quando il boss conferma l'ordine (arriverà un aggiornamento del boss). Fino ad allora lascia il task aperto e non segnarlo come completato.\n- Quando il boss conferma, l'invio al fornitore non è di tua competenza (nessuno strumento di invio è disponibile): registra l'esito e chiudi il task.\n";
        task.Updated = TaskStore.Iso(DateTime.UtcNow);
        TaskStore.Save(task, out _);
        var ran1 = WaitRun(task.Id, 1, 900000);
        if (!ran1) DumpRuns(task.Id);
        Assert(ran1, "giro 1 dell'agent eseguito dal scheduler (Mistral + FileTool)");
        Assert(File.Exists(Path.Combine(_sandbox, "conferma-ordine-ORD-2026-014.md")), "l'agent scrive la bozza di conferma con FileTool");
        var after1 = TaskStore.Load(task.Id);
        Assert(after1 != null && string.IsNullOrWhiteSpace(after1.Completed), "dopo il giro 1 il task resta aperto (attende la conferma del boss)");
        Console.WriteLine($"  dopo il giro 1: task {(after1?.Completed == null ? "aperto" : "chiuso")}, body {after1?.Body.Length} chars");

        WriteMission("fornitori-boss", "Sei Andrea Bruno, il boss dell'ufficio. Chiami il tuo assistente per confermare l'ordine ORD-2026-014.");
        AppendCompleted("fornitori-boss", isBoss: true, agentName: "Ambrogio",
            "**Caller:** Sono il boss. Confermo l'ordine ORD-2026-014: il prezzo di 12 euro l'uno e la consegna in 10 giorni vanno bene. Procedi e invia la conferma scritta a Laura Bianchi.\n\n**Agent:** Perfetto, invio subito la conferma.\n\n**Caller:** Grazie, a presto.");
        var processedBoss = PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert(processedBoss == 1, "la telefonata del boss viene processata (triage reale)");
        Assert(PhoneMissionToolTeamToDo.DisplayName == "Ambrogio", "la telefonata del boss dà il nome Ambrogio all'agent");
        Assert(Wait(() => _boss.Contacts().Any(c => c.UserId == _agentUserId && c.DisplayName == "Ambrogio"), 30000), "il contatto in Team To Do viene rinominato Ambrogio");
        var updated = TaskStore.Load(task.Id);
        Assert(updated != null && updated.Body.Contains("Aggiornamento", StringComparison.OrdinalIgnoreCase), "l'aggiornamento del boss entra nel task esistente (stesso codice ordine)");
        var ran2 = WaitRun(task.Id, 2, 900000);
        if (!ran2) DumpRuns(task.Id);
        Assert(ran2, "giro 2 dell'agent eseguito dopo l'aggiornamento del boss");
        var after2 = TaskStore.Load(task.Id);
        Assert(after2 != null && !string.IsNullOrWhiteSpace(after2.Completed), "dopo la conferma del boss il task viene chiuso");
    }

    private static void TeamTaskFlow()
    {
        Scenario("Task assegnato in Team To Do (workflow) → specchiato → giro 1 → commento di avanzamento → commento del boss → giro 2 → completamento → approvazione");
        var team = _boss.CreateTeam("Ufficio", TeamMode.Workflow);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var description = "Prepara il preventivo per il cliente Rossi: scrivi il file /preventivo-rossi.md con tre voci di costo (voce e importo). " +
            "Il task si chiude solo dopo che il boss ha approvato il preventivo: nella prima esecuzione scrivi il file e segnala che il preventivo è pronto per l'approvazione; non completare il task finché il boss non risponde. " +
            "Quando il boss risponde con l'approvazione, applica le sue richieste, aggiorna il file e chiudi il task.";
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Preparare il preventivo per Rossi", description, DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione viene accettata e specchiata in un task AIOrchestrator");
        if (!mirrored) { Console.WriteLine("  " + PhoneMissionToolTeamToDo.DebugStatus); return; }
        var local = LocalFor(ttd.TaskId)!;
        Console.WriteLine($"  task locale {local.Id} per Team To Do {ttd.TaskId}");
        var ran1 = WaitRun(local.Id, 1, 900000);
        if (!ran1) DumpRuns(local.Id);
        Assert(ran1, "giro 1 dell'agent sul task di Team To Do");
        Assert(Wait(() => Comments(ttd.TaskId, _agentUserId).Any(c => c.Body.Contains("Aggiornamento dell'agent") || c.Body.Contains("Agent update")), 60000),
            "commento di avanzamento pubblicato in Team To Do");
        Assert(File.Exists(Path.Combine(_sandbox, "preventivo-rossi.md")), "l'agent scrive il preventivo con FileTool");
        var after1 = TaskStore.Load(local.Id);
        Assert(after1 != null && string.IsNullOrWhiteSpace(after1.Completed), "dopo il giro 1 il task resta aperto");

        _boss.AddComment(ttd.TaskId, "Aggiungi anche il costo di spedizione: 25 €. Per il resto va bene, preventivo approvato: aggiorna il file e chiudi il task.");
        Assert(Wait(() => (LocalFor(ttd.TaskId)?.Body ?? "").Contains("costo di spedizione"), 30000), "il commento del boss arriva nel corpo del task locale");
        var ran2 = WaitRun(local.Id, 2, 900000);
        if (!ran2) DumpRuns(local.Id);
        Assert(ran2, "giro 2 dell'agent dopo il commento del boss");
        var after2 = TaskStore.Load(local.Id);
        Assert(after2 != null && !string.IsNullOrWhiteSpace(after2.Completed), "dopo il commento del boss il task viene completato");
        Assert(Wait(() => BossTask(ttd.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval, 40000),
            "il task in Team To Do risulta completato in attesa di approvazione");
        var closed = BossTask(ttd.TaskId);
        Assert(closed.Comments.Any(c => c.AuthorId == _agentUserId && (c.Body.Contains("L'agent ha concluso il task") || c.Body.Contains("The agent completed the task"))),
            "commento di completamento in Team To Do");
        Assert(closed.Assignments.Any(a => a.UserId == _agentUserId && !string.IsNullOrWhiteSpace(a.CompletionNote)), "nota di completamento presente");
        if (BossTask(ttd.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval)
        {
            _boss.ApproveTask(ttd.TaskId);
            Assert(Wait(() => BossTask(ttd.TaskId).State == TaskState.Approved, 30000), "il boss approva: task Approved");
        }
        else
        {
            Assert(false, $"il boss non può approvare: il task è {BossTask(ttd.TaskId).State}");
        }
    }

    private static void BossChatNewTaskFlow()
    {
        Scenario("Chat del boss in Team To Do → nuovo task → giro dell'agent con FileTool → chiusura → risposta in chat");
        var open = TaskStore.LoadAll().Where(t => string.IsNullOrWhiteSpace(t.Completed)).ToList();
        Assert(open.Count == 0, $"nessun task locale aperto prima del test ({open.Count})");
        _boss.SendDirectMessage(_agentUserId, "Prepara l'elenco dei campioni da ordinare: scrivi il file /campioni.md con tre righe (Sonda A - 10 pezzi, Elettrodo B - 25 pezzi, Filtro C - 5 pezzi) e chiudi il task appena il file è scritto.");
        var created = WaitTask(() => TaskStore.LoadAll().FirstOrDefault(t => (t.Body ?? "").Contains("## Team To Do message") && string.IsNullOrWhiteSpace(t.Completed)), 40000);
        Assert(created != null, "il messaggio in chat crea un nuovo task AIOrchestrator");
        if (created == null) return;
        Console.WriteLine($"  task dal messaggio: {created.Id} '{created.Title}'");
        Assert(Wait(() => _boss.Conversation(_agentUserId).Any(m => m.FromUserId == _agentUserId && (m.Body.Contains("ho creato il task") || m.Body.Contains("created the task"))), 30000),
            "l'agent risponde in chat che ha creato il task");
        var ran = WaitRun(created.Id, 1, 900000);
        if (!ran) DumpRuns(created.Id);
        Assert(ran, "giro dell'agent sul task nato dalla chat");
        var after = TaskStore.Load(created.Id);
        Assert(after != null && !string.IsNullOrWhiteSpace(after.Completed), "il task nato dalla chat viene chiuso");
        Assert(File.Exists(Path.Combine(_sandbox, "campioni.md")), "l'agent scrive il file campioni.md");
    }

    private static void BossChatOpenTaskFlow()
    {
        Scenario("Chat del boss mentre un task è aperto → il messaggio entra nel task aperto → giro → chiusura");
        var team = _boss.CreateTeam("Semplice", TeamMode.Simple);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var description = "Aggiorna il listino: scrivi il file /listino.md con il listino base (Sonda A 12,00 €, Elettrodo B 12,00 €, Filtro C 12,00 €). " +
            "Il task si chiude solo dopo che il boss ha indicato lo sconto da applicare (arriverà un messaggio in chat, riportato nella sezione «Team To Do messages» del task). " +
            "Se il messaggio del boss non è ancora presente, scrivi il listino base e resta in attesa senza chiudere il task. Quando il messaggio del boss è presente nel task, applica lo sconto e le voci richieste, aggiorna il file e chiudi il task.";
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Aggiornare il listino", description, DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione nel team Simple viene specchiata");
        if (!mirrored) return;
        var local = LocalFor(ttd.TaskId)!;
        local.SuspendedUntil = TaskStore.Iso(DateTime.UtcNow.AddSeconds(20));
        TaskStore.Save(local, out _);
        _boss.SendDirectMessage(_agentUserId, "Ricordati di applicare lo sconto rivenditori del 10%.");
        _boss.SendDirectMessage(_agentUserId, "Aggiungi anche la voce spedizione: 25 €.");
        Assert(Wait(() => (LocalFor(ttd.TaskId)?.Body ?? "").Contains("## Team To Do messages") && (LocalFor(ttd.TaskId)?.Body ?? "").Contains("sconto rivenditori") && (LocalFor(ttd.TaskId)?.Body ?? "").Contains("spedizione"), 30000),
            "i due messaggi del boss entrano nel task locale aperto");
        var done = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed), 900000);
        if (!done) DumpRuns(local.Id);
        Assert(done, "il task viene chiuso dopo l'aggiornamento del boss");
        var file = Path.Combine(_sandbox, "listino.md");
        var content = File.Exists(file) ? File.ReadAllText(file) : "";
        Assert(content.Contains("10%") && content.Contains("25"), "il file listino.md contiene lo sconto del 10% e la spedizione di 25 €");
    }

    private static void CommentDuringRunFlow()
    {
        Scenario("Commento del boss durante il giro dell'agent → il commento non si perde → giro successivo → chiusura");
        var team = _boss.CreateTeam("Corsa", TeamMode.Workflow);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var description = "Prepara l'offerta per il cliente Bianchi: scrivi il file /offerta.md con la bozza (voce e importo). " +
            "Il task si chiude solo dopo che il boss ha indicato lo sconto da applicare (arriverà un commento in Team To Do). " +
            "Nella prima esecuzione scrivi la bozza e segnala che attende il boss; non completare il task. Quando il commento del boss è nel task, applica lo sconto, aggiorna il file e chiudi il task.";
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Preparare l'offerta per Bianchi", description, DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione viene specchiata");
        if (!mirrored) return;
        var local = LocalFor(ttd.TaskId)!;
        var running = Wait(() => string.Equals(TaskSchedulerService.CurrentTaskId, local.Id, StringComparison.OrdinalIgnoreCase) && AgentHarness.ActiveExecutions > 0, 180000);
        Assert(running, "il giro dell'agent è in corso");
        _boss.AddComment(ttd.TaskId, "Applica lo sconto del 5% sul totale. Per il resto va bene: aggiorna il file e chiudi il task.");
        var ran1 = WaitRun(local.Id, 1, 900000);
        if (!ran1) DumpRuns(local.Id);
        Assert(ran1, "primo giro dell'agent");
        Assert(Wait(() => (LocalFor(ttd.TaskId)?.Body ?? "").Contains("sconto del 5%"), 30000),
            "il commento arrivato durante il giro è nel corpo del task dopo il salvataggio del giro");
        var done = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed), 900000);
        if (!done) DumpRuns(local.Id);
        Assert(done, "il task viene chiuso nel giro successivo");
        var file = Path.Combine(_sandbox, "offerta.md");
        Assert(File.Exists(file) && File.ReadAllText(file).Contains("5%"), "l'offerta contiene lo sconto del 5%");
    }

    private static void ScheduledPromptFlow()
    {
        Scenario("Task con uso del tool TaskSchedulerTool → crea un promemoria giornaliero → verificato");
        var team = _boss.CreateTeam("Promemoria", TeamMode.Workflow);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var description = "Crea un promemoria giornaliero usando il tool TaskSchedulerTool.ScheduleTask: nome 'promemoria-listino', ogni giorno alle 09:00, con ripetizione attiva (repeat=true), istruzione 'Controlla il listino e aggiorna i prezzi'. " +
            "Poi scrivi il file /promemoria.txt con il nome del task pianificato e chiudi il task appena il file è scritto.";
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Creare un promemoria giornaliero", description, DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione viene specchiata");
        if (!mirrored) return;
        var local = LocalFor(ttd.TaskId)!;
        var done = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed), 900000);
        if (!done) DumpRuns(local.Id);
        Assert(done, "l'agent completa il task del promemoria");
        var names = new TaskSchedulerTool().GetTaskNamesJson();
        Assert(names.Contains("promemoria-listino"), "il tool TaskSchedulerTool ha creato il task pianificato 'promemoria-listino'");
        Assert(File.Exists(Path.Combine(_sandbox, "promemoria.txt")), "l'agent scrive /promemoria.txt");
    }

    private static void MultiTeamAfterRemovalFlow()
    {
        Scenario("Dopo la rimozione da un team, task in due team diversi (Simple e Workflow) vengono specchiati e completati");
        var teamA = _boss.CreateTeam("Squadra A", TeamMode.Simple);
        var listA = _boss.Lists(teamA.TeamId).FirstOrDefault() ?? _boss.CreateList(teamA.TeamId, "Backlog");
        var teamB = _boss.CreateTeam("Squadra B", TeamMode.Workflow);
        var listB = _boss.Lists(teamB.TeamId).FirstOrDefault() ?? _boss.CreateList(teamB.TeamId, "Backlog");
        var a = _boss.CreateTask(teamA.TeamId, listA.ListId, "Elenco squadra A", "Scrivi il file /squadra-a.md con le voci: alfa, beta. Chiudi il task appena il file è scritto.", DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var b = _boss.CreateTask(teamB.TeamId, listB.ListId, "Elenco squadra B", "Scrivi il file /squadra-b.md con le voci: gamma, delta. Chiudi il task appena il file è scritto.", DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var bothMirrored = Wait(() => LocalFor(a.TaskId) != null && LocalFor(b.TaskId) != null, 60000);
        Assert(bothMirrored, "entrambe le assegnazioni vengono specchiate");
        if (!bothMirrored) return;
        var la = LocalFor(a.TaskId)!;
        var lb = LocalFor(b.TaskId)!;
        var doneA = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(la.Id)?.Completed), 900000);
        var doneB = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(lb.Id)?.Completed), 900000);
        if (!doneA) DumpRuns(la.Id);
        if (!doneB) DumpRuns(lb.Id);
        Assert(doneA && doneB, "entrambi i task vengono completati");
        Assert(File.Exists(Path.Combine(_sandbox, "squadra-a.md")) && File.Exists(Path.Combine(_sandbox, "squadra-b.md")), "l'agent scrive entrambi i file");
        Assert(Wait(() => (BossTask(a.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval)
                          && (BossTask(b.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval), 40000),
            "entrambi i task in Team To Do risultano completati in attesa di approvazione");
    }

    private static void IllegitimateCallFlow()
    {
        Scenario("Telefonata di marketing → triage reale → nessun task → watermark");
        WriteMission("sondaggio", "Sei un operatore di un'agenzia di marketing. Chiami per proporre un pacchetto pubblicitario.");
        AppendCompleted("sondaggio", isBoss: false, agentName: null,
            "**Caller:** Buongiorno, siamo un'agenzia di marketing: le proponiamo un pacchetto di pubblicità online a soli 99 euro al mese. È interessato?\n\n**Agent:** No, grazie.\n\n**Caller:** Va bene, buona giornata.");
        var before = TaskStore.LoadAll().Count;
        var processed = PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert(processed == 1, "la telefonata viene processata (triage reale)");
        Assert(TaskStore.LoadAll().Count == before, "una richiesta illegittima non crea task");
        Assert(PhoneMissionTool.PollAsync(CancellationToken.None).GetAwaiter().GetResult() == 0, "seconda passata: il watermark non riprocessa nulla");
    }

    private static void ReworkFlow()
    {
        Scenario("Rifiuto del completamento da parte del boss → task locale riaperto → nuovo giro → completamento → approvazione");
        var team = _boss.CreateTeam("Rework", TeamMode.Workflow);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var description = "Prepara la nota spese: scrivi il file /nota-spese.md con le voci: biglietto treno 45 €, taxi 18 €, pranzo 22 €. " +
            "Il task si chiude appena il file è scritto e la nota spese è completa.";
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Preparare la nota spese", description, DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione viene specchiata");
        if (!mirrored) return;
        var local = LocalFor(ttd.TaskId)!;
        var completed = Wait(() => BossTask(ttd.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval, 900000);
        if (!completed) DumpRuns(local.Id);
        Assert(completed, "l'agent completa la nota spese (prima consegna)");
        if (!completed) return;
        _boss.RejectCompletionTask(ttd.TaskId, "Manca la voce trasporto: aggiungi il taxi aeroporto da 30 € e aggiorna il totale.");
        Assert(Wait(() => (LocalFor(ttd.TaskId)?.Body ?? "").Contains("## Team To Do rework requested") && (LocalFor(ttd.TaskId)?.Body ?? "").Contains("taxi aeroporto"), 40000),
            "il rifiuto del boss riapre il task locale con il motivo");
        Assert(Wait(() => string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed), 15000), "il task locale torna aperto");
        var reworked = Wait(() => BossTask(ttd.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval, 900000);
        if (!reworked) DumpRuns(local.Id);
        Assert(reworked, "dopo la rilavorazione l'agent completa di nuovo il task");
        var file = Path.Combine(_sandbox, "nota-spese.md");
        Assert(File.Exists(file) && File.ReadAllText(file).Contains("aeroporto", StringComparison.OrdinalIgnoreCase), "l'agent aggiunge la voce taxi aeroporto al file");
        if (BossTask(ttd.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval)
        {
            _boss.ApproveTask(ttd.TaskId);
            Assert(Wait(() => BossTask(ttd.TaskId).State == TaskState.Approved, 30000), "il boss approva la rilavorazione");
        }
        else Assert(false, "il task rilavorato non è approvabile");
    }

    private static void TwoTasksAtOnceFlow()
    {
        Scenario("Due task assegnati insieme → lo scheduler li esegue uno alla volta → entrambi completati");
        var team = _boss.CreateTeam("Doppio", TeamMode.Simple);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var a = _boss.CreateTask(team.TeamId, list.ListId, "Elenco materiali", "Scrivi il file /materiali.md con le voci: viti 100 pz, dadi 100 pz, rondelle 50 pz. Chiudi il task appena il file è scritto.", DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var b = _boss.CreateTask(team.TeamId, list.ListId, "Elenco attrezzatura", "Scrivi il file /attrezzatura.md con le voci: trapano, cacciavite, metro. Chiudi il task appena il file è scritto.", DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var bothMirrored = Wait(() => LocalFor(a.TaskId) != null && LocalFor(b.TaskId) != null, 60000);
        Assert(bothMirrored, "entrambe le assegnazioni vengono specchiate");
        if (!bothMirrored) return;
        var la = LocalFor(a.TaskId)!;
        var lb = LocalFor(b.TaskId)!;
        var doneA = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(la.Id)?.Completed), 900000);
        var doneB = Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(lb.Id)?.Completed), 900000);
        if (!doneA) DumpRuns(la.Id);
        if (!doneB) DumpRuns(lb.Id);
        Assert(doneA && doneB, "entrambi i task vengono completati");
        Assert(File.Exists(Path.Combine(_sandbox, "materiali.md")) && File.Exists(Path.Combine(_sandbox, "attrezzatura.md")), "l'agent scrive entrambi i file");
        Assert(Wait(() => (BossTask(a.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval)
                          && (BossTask(b.TaskId).State is TaskState.CompletedByAssignees or TaskState.PendingApproval), 40000),
            "entrambi i task in Team To Do risultano completati in attesa di approvazione");
    }

    private static void BossCancelFlow()
    {
        Scenario("Il boss annulla un task aperto → il task locale viene chiuso con il motivo");
        var team = _boss.CreateTeam("Annulla", TeamMode.Workflow);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Compito da annullare", "Scrivi il file /annullato.md con la bozza. Il task si chiude solo dopo la conferma del boss.", DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione viene specchiata");
        if (!mirrored) return;
        var local = LocalFor(ttd.TaskId)!;
        var ran = WaitRun(local.Id, 1, 900000);
        if (!ran) DumpRuns(local.Id);
        Assert(ran, "primo giro dell'agent sul task");
        Assert(string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed), "dopo il primo giro il task resta aperto");
        _boss.CancelTask(ttd.TaskId);
        Assert(Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed) && (TaskStore.Load(local.Id)?.Body ?? "").Contains("## Team To Do closure"), 40000),
            "l'annullamento del boss chiude il task locale con il motivo");
    }

    private static void MemberRemovedFlow()
    {
        Scenario("Il boss rimuove l'agent dal team con un task aperto → il task locale viene chiuso");
        var team = _boss.CreateTeam("Rimozione", TeamMode.Workflow);
        var list = _boss.Lists(team.TeamId).FirstOrDefault() ?? _boss.CreateList(team.TeamId, "Backlog");
        var ttd = _boss.CreateTask(team.TeamId, list.ListId, "Compito prima della rimozione", "Scrivi il file /rimozione.md con la bozza. Il task si chiude solo dopo la conferma del boss.", DateTime.UtcNow.AddDays(2), assigneeIds: new[] { _agentUserId });
        var mirrored = Wait(() => LocalFor(ttd.TaskId) != null, 60000);
        Assert(mirrored, "l'assegnazione viene specchiata");
        if (!mirrored) return;
        var local = LocalFor(ttd.TaskId)!;
        var ran = WaitRun(local.Id, 1, 900000);
        if (!ran) DumpRuns(local.Id);
        Assert(ran, "primo giro dell'agent sul task");
        Assert(string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed), "dopo il primo giro il task resta aperto");
        _boss.RemoveMember(team.TeamId, _agentUserId);
        Assert(Wait(() => !string.IsNullOrWhiteSpace(TaskStore.Load(local.Id)?.Completed) && (TaskStore.Load(local.Id)?.Body ?? "").Contains("## Team To Do closure"), 40000),
            "la rimozione dal team chiude il task locale");
    }

    // ── helpers ──

    private static void DumpRuns(string taskId)
    {
        lock (RunLock)
        {
            Console.WriteLine($"  runs: [{string.Join(", ", _runs)}] failures: [{string.Join(" | ", _runFailures)}]");
        }
        var t = TaskStore.Load(taskId);
        if (t != null) Console.WriteLine($"  task {taskId}: completed={t.Completed ?? "no"} suspended={t.SuspendedUntil ?? "no"} updated={t.Updated}");
    }

    private static bool WaitRun(string taskId, int count, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            PumpBoss();
            lock (RunLock)
            {
                var n = _runs.Count(r => string.Equals(r, taskId, StringComparison.OrdinalIgnoreCase));
                if (n >= count) return true;
            }
            Thread.Sleep(100);
        }
        return false;
    }

    private static TaskRecord? WaitTask(Func<TaskRecord?> probe, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            PumpBoss();
            var found = probe();
            if (found != null) return found;
            Thread.Sleep(100);
        }
        return probe();
    }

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

    /// <summary>What the Windows app's 3 s timer does: keeps the boss identity connected.</summary>
    private static void PumpBoss()
    {
        if (!_bossIdentity.IsConnected && DateTime.UtcNow - _lastBossReconnectUtc > TimeSpan.FromSeconds(15))
        {
            _lastBossReconnectUtc = DateTime.UtcNow;
            _bossIdentity.Reconnect();
        }
        _boss.ProcessPending();
    }

    private static bool Wait(Func<bool> condition, int timeoutMs = 30000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            PumpBoss();
            if (condition()) return true;
            Thread.Sleep(50);
        }
        PumpBoss();
        return condition();
    }

    private static TaskItem BossTask(string taskId) => _boss.State.Tasks.First(t => t.TaskId == taskId);

    private static List<Comment> Comments(string taskId, string authorId) =>
        BossTask(taskId).Comments.Where(c => c.AuthorId == authorId).ToList();

    private static TaskRecord? LocalFor(string teamTaskId) =>
        TaskStore.LoadAll().FirstOrDefault(t => t.Mission == "ttd:" + teamTaskId);

    private static void WriteMission(string name, string role)
    {
        var dir = Path.Combine(_root, "missions", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "role.md"), role + "\n");
        File.WriteAllText(Path.Combine(dir, "context.md"), "Contesto di prova.\n");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "Prompt di prova.\n");
        File.WriteAllText(Path.Combine(dir, "mission.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["mode"] = "incoming",
            ["purpose"] = role
        }));
    }

    private static void AppendCompleted(string mission, bool isBoss, string? agentName, string conversation)
    {
        var conv = Path.Combine(_root, "logs", mission + "-" + (++_seq) + ".md");
        File.WriteAllText(conv, $"# Session {mission}\n\n{conversation}\n");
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
