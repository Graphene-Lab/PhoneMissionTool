using System.Diagnostics;
using System.Reflection;
using System.Text;
using AIOrchestrator;
using AIOrchestrator.API;
using AIOrchestrator.Tasks;
using TeamToDo.Core.Domain;
using TeamToDo.Core.Localization;
using TeamToDo.Core.Protocol;
using TeamToDoServices = TeamToDo.Core.Services;

namespace PhoneMissionToolTests;

/// <summary>
/// Compressed-time multi-session simulations of the Team To Do mirror: an in-memory router, a
/// controlled clock (a day passes with a single assignment) and the real PhoneMissionTool mirror
/// functions driven tick by tick. Each scenario covers a lifecycle situation of a task: runs on
/// different days, boss comments, rejection, cancellation, transfer, removal, offline sends.
/// Run with: dotnet run --project PhoneMissionTool.Tests -- --multisession
/// </summary>
internal static class MultiSessionTests
{
    private static int _ok, _fail, _total, _scenario;
    private static DateTime _now;
    private static Dictionary<string, InMemoryTransport> _net = new();
    private static TeamToDoServices.TeamToDoService _boss = null!;
    private static TeamToDoServices.TeamToDoService _worker = null!;
    private static InMemoryTransport _workerTransport = null!;
    private static Team _team = null!;
    private static TaskList _list = null!;

    private static void Assert(bool condition, string name)
    {
        _total++;
        if (condition) { _ok++; Console.WriteLine($"  OK   {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL {name}"); }
    }

    private static void Scenario(string title)
    {
        _scenario++;
        Console.WriteLine($"\nMS{_scenario:00} {title}");
    }

    public static int Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("PhoneMissionTool — multi-session simulations (compressed time, in-memory router)\n");
        Setup.BackgroundLoopsEnabled = false;
        Setup.UnifiedContacts = true;
        Setup.PhoneMissionUrl = null;

        MultiDayLifecycle();
        RateWindowAndDuplicates();
        RejectionReopens();
        CancellationClosesLocally();
        TransferClosesLocally();
        RemovalFromTeamClosesLocally();
        SameInstantComments();
        FollowUpTaskIsNotMirrored();
        ModelCannotPauseOrRename();
        OfflineCompletionIsRetried();
        OverdueBeforeAcceptance();
        ClosedTaskCannotBeReassigned();
        FailureComment();
        StaleEntryIsDropped();
        RunWithoutChanges();
        BossCommentWhileRunning();
        AttachmentsMirror();
        ChatWithTheBoss();
        ProgressEntriesArePruned();

        PhoneMissionToolTeamToDo.UtcNow = () => DateTime.UtcNow;
        Console.WriteLine($"\n{_ok}/{_total} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    // ── scenarios ──

    private static void MultiDayLifecycle()
    {
        Scenario("Task su tre giorni: due giri, commento del boss, completamento e approvazione");
        NewWorld();
        var task = NewTask("Preventivo per Rossi", dueInDays: 10);
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var local = LocalFor(task.TaskId);
        Assert(local != null && local.Title == "Preventivo per Rossi", "il task locale nasce dall'assegnazione");
        Assert(_worker.State.Tasks.First(t => t.TaskId == task.TaskId).Assignments.Any(a => a.UserId == "9" && a.State == AssignmentState.InProgress),
            "l'agent accetta e avvia il task");
        var localId = local!.Id;

        Advance(TimeSpan.FromMinutes(5));
        Run(localId, "## Stato attuale\nIn corso\n\n## Cosa è stato fatto\nRaccolti i dati del fornitore.");
        var agentComments = AgentComments(task.TaskId);
        Assert(agentComments.Count == 1 && agentComments[0].Body.Contains("Agent update") && agentComments[0].Body.Contains("Raccolti i dati del fornitore"),
            "giorno 1: commento di avanzamento col lavoro fatto");
        Assert(!agentComments[0].Body.Contains("## ") && !agentComments[0].Body.Contains(localId),
            "il commento è testo semplice, senza cancelletto markdown e senza l'id locale");

        Advance(TimeSpan.FromDays(1));
        _boss.AddComment(task.TaskId, "Aggiungi il costo di spedizione.");
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Any(c => c.AuthorId == "1"));
        MirrorTick();
        Assert(LocalFor(task.TaskId)!.Body.Contains("Aggiungi il costo di spedizione."), "giorno 2: il commento del boss entra nel corpo locale");

        Run(localId, "## Stato attuale\nIn corso\n\n## Cosa è stato fatto\nAggiunto il costo di spedizione.\n\n## Cosa c'è da fare\nInviare il preventivo.");
        agentComments = AgentComments(task.TaskId);
        Assert(agentComments.Count == 2 && agentComments[0].Body.Contains("Aggiunto il costo di spedizione"),
            "giorno 2: secondo commento con il nuovo lavoro");
        Assert(!agentComments[0].Body.Contains("Aggiungi il costo di spedizione."),
            "il commento dell'agent non ripete le parole del boss");
        Assert(LocalFor(task.TaskId)!.Body.Contains("## Team To Do comments") && LocalFor(task.TaskId)!.Body.Contains("Aggiungi il costo di spedizione."),
            "dopo la riscrittura del corpo la sezione dei commenti del boss resta");

        Advance(TimeSpan.FromDays(1));
        Run(localId, "## Cosa è stato fatto\nInviato il preventivo.\n\n## Esito\nPreventivo di 1.200 € inviato a Rossi.", completed: true);
        agentComments = AgentComments(task.TaskId);
        Assert(agentComments.Count == 3 && agentComments[0].Body.Contains("Agent completed the task") && agentComments[0].Body.Contains("1.200 €"),
            "giorno 3: commento di completamento con l'esito");
        var bossTask = _boss.State.Tasks.First(t => t.TaskId == task.TaskId);
        Assert(bossTask.State == TaskState.PendingApproval, "il task Team To Do attende l'approvazione del boss");
        Assert(bossTask.Assignments.Any(a => a.UserId == "9" && (a.CompletionNote ?? "").Contains("Preventivo di 1.200")),
            "la nota di completamento è la sezione Esito");
        _boss.ApproveTask(task.TaskId);
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Approved);
        Assert(_boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Approved, "il boss approva");
        Assert(LocalFor(task.TaskId)!.Completed != null, "il task locale resta chiuso");
    }

    private static void RateWindowAndDuplicates()
    {
        Scenario("Finestra di 60 s a tempo compresso e corpo identico senza commento doppio");
        NewWorld();
        var task = NewTask("Ordine cancelleria");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nPasso uno.");
        Assert(AgentComments(task.TaskId).Count == 1, "primo commento pubblicato");
        Advance(TimeSpan.FromSeconds(10));
        Run(localId, "## Cosa è stato fatto\nPasso due.");
        Assert(AgentComments(task.TaskId).Count == 1, "salvataggio ravvicinato rinviato");
        Advance(TimeSpan.FromSeconds(55));
        MirrorTick();
        Assert(AgentComments(task.TaskId).Count == 2 && AgentComments(task.TaskId)[0].Body.Contains("Passo due"),
            "allo scadere della finestra il commento rinviato parte una volta sola");
        Advance(TimeSpan.FromMinutes(2));
        Run(localId, "## Cosa è stato fatto\nPasso due.");
        Assert(AgentComments(task.TaskId).Count == 2, "un giro con lo stesso corpo non aggiunge commenti");
        Advance(TimeSpan.FromMinutes(2));
        Run(localId, "## Cosa è stato fatto\nPasso tre.");
        Assert(AgentComments(task.TaskId).Count == 3 && AgentComments(task.TaskId)[0].Body.Contains("Passo tre"),
            "un corpo nuovo torna a commentare");
    }

    private static void RejectionReopens()
    {
        Scenario("Rifiuto del completamento in workflow: il task locale riapre e l'agent riprende");
        NewWorld();
        var task = NewTask("Fattura di dicembre");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nFattura preparata.\n\n## Esito\nFattura pronta.", completed: true);
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval);
        _boss.AddComment(task.TaskId, "Manca la firma del commercialista.");
        _boss.RejectCompletionTask(task.TaskId, "Firma mancante");
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Rejected);
        MirrorTick();

        var reopened = LocalFor(task.TaskId)!;
        Assert(reopened.Completed == null, "il task locale è di nuovo aperto");
        Assert(reopened.Body.Contains("rework requested") && reopened.Body.Contains("Firma mancante"),
            "il corpo dice che il boss ha chiesto una revisione, col motivo");
        Assert(reopened.Body.Contains("Manca la firma del commercialista."), "il commento del boss arriva nel corpo");
        var workerTask = _worker.State.Tasks.First(t => t.TaskId == task.TaskId);
        Assert(workerTask.State == TaskState.InProgress && workerTask.Assignments.Any(a => a.UserId == "9" && a.State == AssignmentState.InProgress),
            "l'agent riapre e riavvia il task in Team To Do");

        Advance(TimeSpan.FromDays(1));
        Run(localId, "## Cosa è stato fatto\nFirma chiesta e ottenuta.\n\n## Esito\nFattura firmata e inviata.", completed: true);
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval);
        var completions = AgentComments(task.TaskId).Count(c => c.Body.Contains("Agent completed the task"));
        Assert(completions == 2, "due commenti di completamento: il primo e quello dopo la revisione");
        var note = _boss.State.Tasks.First(t => t.TaskId == task.TaskId).Assignments.First(a => a.UserId == "9").CompletionNote ?? "";
        Assert(note.Contains("Fattura firmata"), "la nota finale è l'esito nuovo");
        _boss.ApproveTask(task.TaskId);
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Approved);
        Assert(_boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Approved, "il boss approva il secondo invio");
    }

    private static void CancellationClosesLocally()
    {
        Scenario("Il boss annulla il task: il task locale si chiude senza commenti di completamento");
        NewWorld();
        var task = NewTask("Pulizia magazzino");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;
        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nPrimo passo.");
        var before = AgentComments(task.TaskId).Count;

        _boss.CancelTask(task.TaskId);
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Cancelled);
        MirrorTick();
        var record = LocalFor(task.TaskId)!;
        Assert(record.Completed != null && record.Body.Contains("Team To Do closure"), "il task locale è chiuso e lo dice");
        Assert(!record.IsDue(_now.AddDays(1)), "il task locale non è più dovuto");
        Assert(AgentComments(task.TaskId).Count == before, "nessun commento di completamento per una chiusura non fatta dall'agent");

        // A save on the closed local task (a stray run) posts nothing.
        record.Body += "\n\n## Cosa è stato fatto\nPasso tardivo.";
        record.Updated = TaskStore.Iso(_now);
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
        MirrorTick();
        Assert(AgentComments(task.TaskId).Count == before, "nessun commento dopo la chiusura");
    }

    private static void TransferClosesLocally()
    {
        Scenario("Il task viene trasferito a un altro membro: il task locale si chiude");
        NewWorld();
        var task = NewTask("Controllo scadenze");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!;

        _boss.UpdateTeam(_team.TeamId, null, TeamMode.Workflow, null, new TeamPolicy { AssigneeCanTransfer = true });
        PumpUntil(() => _worker.State.Teams.Any(t => t.TeamId == _team.TeamId && (t.Policy?.AssigneeCanTransfer ?? false)));
        _worker.TransferTask(task.TaskId, "1");
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).Assignments.Any(a => a.UserId == "9" && a.State == AssignmentState.Rejected));
        MirrorTick();
        Assert(LocalFor(task.TaskId)!.Completed != null, "il task locale è chiuso dopo il trasferimento");
        Assert(AgentComments(task.TaskId).All(c => !c.Body.Contains("Agent completed the task")), "nessun completamento specchiato");
    }

    private static void RemovalFromTeamClosesLocally()
    {
        Scenario("L'agent viene rimosso dal team: il task locale si chiude");
        NewWorld();
        var task = NewTask("Rinnovo contratto");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        Assert(LocalFor(task.TaskId)!.Completed == null, "task locale aperto prima della rimozione");

        _boss.RemoveMember(_team.TeamId, "9");
        PumpUntil(() => _worker.State.Memberships.Any(m => m.TeamId == _team.TeamId && m.UserId == "9" && m.Status != MembershipStatus.Active));
        MirrorTick();
        Assert(LocalFor(task.TaskId)!.Completed != null, "il task locale è chiuso dopo la rimozione");
    }

    private static void SameInstantComments()
    {
        Scenario("Commenti del boss nello stesso istante: nessuno viene saltato");
        NewWorld();
        var task = NewTask("Riepilogo settimanale");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        _boss.AddComment(task.TaskId, "Primo commento.");
        _boss.AddComment(task.TaskId, "Secondo commento.");
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Count(c => c.AuthorId == "1") == 2);
        MirrorTick();
        var body = LocalFor(task.TaskId)!.Body;
        Assert(body.Contains("Primo commento.") && body.Contains("Secondo commento."), "entrambi i commenti con lo stesso orario arrivano nel corpo");

        _boss.AddComment(task.TaskId, "Terzo commento.");
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Count(c => c.AuthorId == "1") == 3);
        MirrorTick();
        body = LocalFor(task.TaskId)!.Body;
        Assert(body.Contains("Terzo commento.") && body.Split("Primo commento.").Length == 2 && body.Split("Secondo commento.").Length == 2,
            "anche il terzo commento con lo stesso orario viene aggiunto, senza duplicare i precedenti");
    }

    private static void FollowUpTaskIsNotMirrored()
    {
        Scenario("Un sotto-task nato nella sessione (stessa mission) non viene specchiato");
        NewWorld();
        var task = NewTask("Preparare offerta");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        var followUp = TaskStore.Create("Chiamare il cliente", "## Stato attuale\nDa fare.", null, null, null,
            "ttd:" + task.TaskId, false, false, null, out _)!;
        var before = AgentComments(task.TaskId).Count;
        followUp.Body = "## Cosa è stato fatto\nChiamato il cliente.";
        followUp.Updated = TaskStore.Iso(_now.AddMinutes(1));
        TaskStore.Save(followUp, out _);
        TaskStore.NotifyRunUpdated(followUp);
        MirrorTick();
        Assert(AgentComments(task.TaskId).Count == before, "il giro del sotto-task non commenta il task del boss");

        Advance(TimeSpan.FromMinutes(2));
        followUp = TaskStore.Load(followUp.Id)!;
        followUp.Body = "## Esito\nCliente chiamato.";
        followUp.Completed = TaskStore.Iso(_now);
        followUp.Updated = TaskStore.Iso(_now);
        TaskStore.Save(followUp, out _);
        TaskStore.NotifyRunUpdated(followUp);
        MirrorTick();
        Assert(AgentComments(task.TaskId).Count == before, "nemmeno il completamento del sotto-task tocca il task del boss");
        Assert(_boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.InProgress, "il task del boss resta In corso");
        Assert(LocalFor(task.TaskId)!.Id == localId, "il task principale resta quello specchiato");
    }

    private static void ModelCannotPauseOrRename()
    {
        Scenario("Il modello non può fermare né rinominare un task di Team To Do");
        NewWorld();
        var task = NewTask("Verifica magazzino");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        Advance(TimeSpan.FromMinutes(1));
        var record = TaskStore.Load(localId)!;
        record.Body = "## Cosa è stato fatto\nFatto un passo.";
        record.Title = "Titolo inventato dal modello";
        record.RequiresSupervisor = true;
        record.Recurrence = "daily";
        record.SuspendedUntil = TaskStore.Iso(_now.AddDays(30));
        record.Updated = TaskStore.Iso(_now);
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
        MirrorTick();

        var after = TaskStore.Load(localId)!;
        Assert(!after.RequiresSupervisor, "requires_supervisor viene azzerato");
        Assert(string.IsNullOrWhiteSpace(after.Recurrence), "la ricorrenza locale viene tolta");
        Assert(after.Title == "Verifica magazzino", "il titolo torna quello del boss");
        Assert(after.IsDue(_now.AddHours(2)), "la sospensione lunga viene riportata a un'attesa breve");
        Assert(AgentComments(task.TaskId).Any(c => c.Body.Contains("Fatto un passo")), "il giro viene comunque commentato");
    }

    private static void OfflineCompletionIsRetried()
    {
        Scenario("Router irraggiungibile: il completamento resta in coda e parte una volta sola al ritorno");
        NewWorld();
        var task = NewTask("Pagamento fornitore");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        _workerTransport.SetConnected(false);
        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nPagamento disposto.\n\n## Esito\nBonifico inviato.", completed: true);
        Assert(AgentComments(task.TaskId).All(c => !c.Body.Contains("Agent completed")), "offline nessun commento parte");

        _workerTransport.SetConnected(true);
        MirrorTick();
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval);
        var completions = AgentComments(task.TaskId).Count(c => c.Body.Contains("Agent completed the task"));
        Assert(completions == 1, "al ritorno il completamento parte una volta sola");
        Assert(_boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval, "il task Team To Do è completato");
        MirrorTick();
        Assert(AgentComments(task.TaskId).Count(c => c.Body.Contains("Agent completed the task")) == 1, "un giro successivo non duplica");
    }

    private static void OverdueBeforeAcceptance()
    {
        Scenario("Task scaduto prima dell'accettazione: l'agent lo accetta e lo lavora lo stesso");
        NewWorld();
        var task = NewTask("Sollecito scaduto", dueInDays: 0, dueInHours: 1);
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        Advance(TimeSpan.FromHours(2));
        _boss.Tick();
        _worker.Tick();
        Pump();
        Assert(_worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Overdue, "il task è scaduto");
        MirrorTick();
        var workerTask = _worker.State.Tasks.First(t => t.TaskId == task.TaskId);
        Assert(workerTask.Assignments.Any(a => a.UserId == "9" && a.State == AssignmentState.InProgress),
            "l'agent accetta e avvia nonostante la scadenza");
        Assert(LocalFor(task.TaskId) != null, "il task locale viene creato");
    }

    private static void ClosedTaskCannotBeReassigned()
    {
        Scenario("Task approvato: la riassegnazione all'agent viene rifiutata, nessun doppione locale");
        NewWorld();
        var task = NewTask("Chiuso e approvato", dueInDays: 10);
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;
        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nFatto.\n\n## Esito\nConsegnato.", completed: true);
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval);
        _boss.ApproveTask(task.TaskId);
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Approved);

        var refused = false;
        try { _boss.AssignTask(task.TaskId, new[] { "9" }); }
        catch (DomainException ex) { refused = ex.Error == DomainError.InvalidTransition; }
        Assert(refused, "riassegnare un task approvato viene rifiutato");
        MirrorTick();
        Assert(TaskStore.LoadAll().Count(t => t.Mission == "ttd:" + task.TaskId) == 1, "un solo task locale per il task del boss");
    }

    private static void FailureComment()
    {
        Scenario("Giro fallito: il motivo arriva come commento in Team To Do");
        NewWorld();
        var task = NewTask("Elaborazione dati");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        var onFailed = typeof(PhoneMissionToolTeamToDo).GetMethod("OnRunFailed", BindingFlags.NonPublic | BindingFlags.Static)!;
        onFailed.Invoke(null, new object[] { localId, "provider timeout" });
        MirrorTick();
        var comments = AgentComments(task.TaskId);
        Assert(comments.Count == 1 && comments[0].Body.Contains("Agent stopped") && comments[0].Body.Contains("provider timeout"),
            "il commento di fallimento riporta il motivo");
    }

    private static void StaleEntryIsDropped()
    {
        Scenario("File locale cancellato: l'assegnazione viene specchiata di nuovo");
        NewWorld();
        var task = NewTask("Task da ricreare");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var first = LocalFor(task.TaskId)!;
        TaskStore.Delete(first.Id);
        MirrorTick();
        var second = LocalFor(task.TaskId);
        Assert(second != null && second.Completed == null && second.Body.Contains("## Team To Do task"),
            "un nuovo task locale prende il posto di quello cancellato");
    }

    private static void RunWithoutChanges()
    {
        Scenario("Giro concluso senza salvare il task: il boss vede comunque un commento");
        NewWorld();
        var task = NewTask("Verifica archivio");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;
        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nPrimo controllo.");
        Assert(AgentComments(task.TaskId).Count == 1, "primo giro commentato");

        // The scheduler signals the end of a run that did not save the task (RunUpdated not raised).
        Advance(TimeSpan.FromMinutes(2));
        TaskSchedulerService.NotifyRunCompletedForTests(localId);
        MirrorTick();
        var comments = AgentComments(task.TaskId);
        Assert(comments.Count == 2 && comments[0].Body.Contains("Agent update") && comments[0].Body.Contains("without changes"),
            "un giro senza modifiche produce un commento che lo dice");

        Advance(TimeSpan.FromMinutes(2));
        MirrorTick();
        Assert(AgentComments(task.TaskId).Count == 2, "lo stesso avviso non si ripete");
    }

    private static void BossCommentWhileRunning()
    {
        Scenario("Commento del boss mentre il task è in esecuzione: tirato dopo la fine del giro");
        NewWorld();
        var task = NewTask("Preparare riunione");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        _boss.AddComment(task.TaskId, "Invita anche Bianchi.");
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).Comments.Any(c => c.AuthorId == "1"));
        TaskSchedulerService.SetCurrentTaskIdForTests(localId);
        try
        {
            MirrorTick();
            Assert(!LocalFor(task.TaskId)!.Body.Contains("Invita anche Bianchi."),
                "durante il giro il commento non viene copiato nel corpo");
        }
        finally
        {
            TaskSchedulerService.SetCurrentTaskIdForTests(null);
        }

        MirrorTick();
        Assert(LocalFor(task.TaskId)!.Body.Contains("Invita anche Bianchi."),
            "finito il giro il commento entra nel corpo");
    }

    private static void AttachmentsMirror()
    {
        Scenario("File del task: allegati in Team To Do una volta, solo se nuovi o cambiati");
        NewWorld();
        var task = NewTask("Preparare preventivo");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        var docs = Path.Combine(SandboxPath.Root, "preventivi");
        Directory.CreateDirectory(docs);
        var file = Path.Combine(docs, "preventivo.pdf");
        File.WriteAllBytes(file, new byte[] { 0x25, 0x50, 0x44, 0x46, 1, 2, 3 });

        Advance(TimeSpan.FromMinutes(1));
        var record = TaskStore.Load(localId)!;
        record.Files = new List<string> { "preventivi/preventivo.pdf" };
        record.Body = "## Cosa è stato fatto\nPreparato il preventivo in PDF.";
        record.Updated = TaskStore.Iso(_now);
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
        MirrorTick();
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).Attachments.Count == 1);
        var bossTask = _boss.State.Tasks.First(t => t.TaskId == task.TaskId);
        Assert(bossTask.Attachments.Count == 1 && bossTask.Attachments[0].FileName == "preventivo.pdf" &&
               bossTask.Attachments[0].FileType == "pdf", "il PDF arriva tra gli allegati del task");
        Assert(bossTask.Attachments[0].ContentBase64 != null &&
               Convert.FromBase64String(bossTask.Attachments[0].ContentBase64).Length == 7, "il contenuto arriva intero");

        Advance(TimeSpan.FromMinutes(2));
        Run(localId, "## Cosa è stato fatto\nPreventivo rivisto con il cliente.");
        Assert(_boss.State.Tasks.First(t => t.TaskId == task.TaskId).Attachments.Count == 1,
            "lo stesso file non viene riallegato al giro dopo");

        Advance(TimeSpan.FromMinutes(2));
        File.WriteAllBytes(file, new byte[] { 0x25, 0x50, 0x44, 0x46, 9, 9, 9, 9 });
        File.SetLastWriteTimeUtc(file, _now.AddSeconds(1));
        Run(localId, "## Cosa è stato fatto\nPreventivo corretto e salvato.");
        Assert(_boss.State.Tasks.First(t => t.TaskId == task.TaskId).Attachments.Count == 2,
            "un file cambiato viene allegato di nuovo");
    }

    private static void ChatWithTheBoss()
    {
        Scenario("Chat del boss: il messaggio entra nel task aperto e l'agent risponde");
        NewWorld();
        var teamtodo = Path.Combine(SandboxPath.Resolve("/.phonemission"), "teamtodo.json");
        Directory.CreateDirectory(Path.GetDirectoryName(teamtodo)!);
        File.WriteAllText(teamtodo, "{\"userId\":\"1\",\"displayName\":\"Boss\",\"publicKey\":\"PUB-1\",\"entryPoint\":\"server.tc0.io\",\"language\":\"en\"}");
        PhoneMissionToolPairing.Load();

        var task = NewTask("Ordine cancelleria");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;

        _boss.SendDirectMessage("9", "Aggiungi anche le cartelline blu.");
        PumpUntil(() => _worker.UnreadFrom("1") == 1);
        PhoneMissionToolTeamToDo.HandleChat(_worker);
        PumpUntil(() => _boss.UnreadFrom("9") == 1);
        Assert(LocalFor(task.TaskId)!.Body.Contains("Aggiungi anche le cartelline blu."),
            "il messaggio entra nel corpo del task aperto");
        Assert(_boss.Conversation("9").Any(m => m.FromUserId == "9" && m.Body.Contains("Ordine cancelleria")),
            "l'agent risponde indicando il task");
        Assert(_worker.UnreadFrom("1") == 0, "il messaggio del boss è segnato letto");

        // No open task: the message becomes a new local task and the reply says so.
        Advance(TimeSpan.FromMinutes(2));
        Run(localId, "## Cosa è stato fatto\nOrdine fatto.\n\n## Esito\nOrdinato.", completed: true);
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval);
        _boss.SendDirectMessage("9", "Prepara il riepilogo mensile.");
        PumpUntil(() => _worker.UnreadFrom("1") == 1);
        PhoneMissionToolTeamToDo.HandleChat(_worker);
        PumpUntil(() => _boss.Conversation("9").Count == 4);
        Assert(TaskStore.LoadAll().Any(t => t.Title.Contains("riepilogo mensile") && t.Mission == null),
            "senza task aperti il messaggio crea un nuovo task");
        Assert(_boss.Conversation("9").Any(m => m.FromUserId == "9" && m.Body.Contains("created the task")),
            "la risposta dice che il task è stato creato");
    }

    private static void ProgressEntriesArePruned()
    {
        Scenario("Dopo l'approvazione la voce di progresso viene potata");
        NewWorld();
        var task = NewTask("Chiudere il mese");
        PumpUntil(() => _worker.State.Tasks.Any(t => t.TaskId == task.TaskId));
        MirrorTick();
        var localId = LocalFor(task.TaskId)!.Id;
        Advance(TimeSpan.FromMinutes(1));
        Run(localId, "## Cosa è stato fatto\nChiusura avviata.\n\n## Esito\nChiuso.", completed: true);
        PumpUntil(() => _boss.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.PendingApproval);
        MirrorTick();
        var progressFile = Path.Combine(SandboxPath.Resolve("/.phonemission"), "ttd-progress.json");
        Assert(File.ReadAllText(progressFile).Contains(localId), "in attesa di approvazione la voce resta");
        _boss.ApproveTask(task.TaskId);
        PumpUntil(() => _worker.State.Tasks.First(t => t.TaskId == task.TaskId).State == TaskState.Approved);
        MirrorTick();
        Assert(!File.ReadAllText(progressFile).Contains(localId), "dopo l'approvazione la voce viene tolta");
    }

    // ── world and helpers ──

    private static void NewWorld()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PhoneMissionTool.MultiSession", Guid.NewGuid().ToString("N"));
        var sandbox = Path.Combine(temp, "sandbox");
        Directory.CreateDirectory(sandbox);
        Setup.TrySetDocumentsPath(sandbox, out _);
        _now = new DateTime(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);
        PhoneMissionToolTeamToDo.UtcNow = () => _now;
        // Each scenario starts with a fresh sandbox whose task ids restart from 0001.
        typeof(PhoneMissionToolTeamToDo).GetField("_runUpdatedTaskId", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);

        _net = new Dictionary<string, InMemoryTransport>();
        _boss = new TeamToDoServices.TeamToDoService(new TeamToDoServices.MemoryStateStore(), new Localizer(), () => _now);
        _boss.Connect(new InMemoryTransport(_net, "1", "PUB-1"), "Boss");
        _worker = new TeamToDoServices.TeamToDoService(new TeamToDoServices.MemoryStateStore(), new Localizer(), () => _now);
        _workerTransport = new InMemoryTransport(_net, "9", "PUB-9");
        _worker.Connect(_workerTransport, "Steward");

        _team = _boss.CreateTeam("Ufficio", TeamMode.Workflow);
        _boss.AddAgent(new TeamToDoServices.ContactCardPayload { UserId = "9", DisplayName = "Steward", PublicKey = "PUB-9" });
        PumpUntil(() => _worker.State.Teams.Any(t => t.TeamId == _team.TeamId) &&
                         _worker.State.Memberships.Any(m => m.TeamId == _team.TeamId && m.UserId == "9" && m.Status == MembershipStatus.Active));
        _list = _boss.CreateList(_team.TeamId, "Backlog");
        PumpUntil(() => _worker.Lists(_team.TeamId).Count == 1);
    }

    private static TaskItem NewTask(string title, int dueInDays = 2, int dueInHours = 0) =>
        _boss.CreateTask(_team.TeamId, _list.ListId, title, "", _now.AddDays(dueInDays).AddHours(dueInHours),
            assigneeIds: new[] { "9" });

    private static void Advance(TimeSpan delta) => _now = _now.Add(delta);

    private static void Pump()
    {
        _boss.ProcessPending();
        _worker.ProcessPending();
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Pump();
            if (condition()) return;
            Thread.Sleep(5);
        }

        Pump();
    }

    /// <summary>One tick of the mirror, as the periodic timer does.</summary>
    private static void MirrorTick()
    {
        _worker.Tick();
        _boss.ProcessPending();
        PhoneMissionToolTeamToDo.HandleAssignments(_worker);
        PhoneMissionToolTeamToDo.PullBossComments(_worker);
        PhoneMissionToolTeamToDo.HandleProgress(_worker);
        PhoneMissionToolTeamToDo.NormalizeMappedTasks(_worker);
        _boss.ProcessPending();
    }

    /// <summary>A finished agent run: the session-close update writes the body and signals it.</summary>
    private static void Run(string localId, string body, bool completed = false)
    {
        var record = TaskStore.Load(localId)!;
        record.Body = body;
        record.Updated = TaskStore.Iso(_now);
        if (completed) record.Completed = TaskStore.Iso(_now);
        TaskStore.Save(record, out _);
        TaskStore.NotifyRunUpdated(record);
        TaskSchedulerService.NotifyRunCompletedForTests(localId);
        MirrorTick();
    }

    private static TaskRecord? LocalFor(string teamTaskId) =>
        TaskStore.LoadAll().FirstOrDefault(t => t.Mission == "ttd:" + teamTaskId);

    private static List<Comment> AgentComments(string teamTaskId) =>
        _boss.State.Tasks.First(t => t.TaskId == teamTaskId).Comments.Where(c => c.AuthorId == "9").ToList();
}
