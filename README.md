# PhoneMissionTool

Agent plugin for PhoneMission: list, read, create and start missions, read the finished missions
with their purpose and transcript, and poll the finished missions in the background to triage
each one into a task.

This plugin is one half of the loop **PhoneMission ↔ PhoneMissionTool ↔ AIOrchestrator ↔ Team To
Do** (a finished call becomes a task for the agent, the agent works on it and reports back to
Team To Do). The cross-repo map is in the sibling PhoneMission repo: `docs/ecosystem.md` (plain
words, with a diagram) and `docs/ecosystem-technical.md` (files, endpoints, rules, limits); how the
ecosystem works as a basic MES (Manufacturing Execution System) run by the AI is in `docs/mes.md`;
the agent side is `AIOrchestrator/docs-dev/CONTACTS_TASKS_EMAIL.md`, the task side
`team-to-do/docs/architecture.md`. **A change to the loop updates all of these documents in the
same change** (see [AGENTS.md](AGENTS.md), non-negotiable 8).

## Connection

- **Local** (PhoneMission on this machine): `PHONEMISSION_ROOT` environment variable (exported by
  PhoneMission) or `Setup.PhoneMissionRoot`. Missions are `missions/<name>/`, finished missions are
  `missions_completed.json` in the root.
- **Remote** (PhoneMission on another machine): the tool's own settings file
  `PersistentData\phonemissiontool.json` in the host folder (never touched by an update):
  `{ "url": "http://host:8787", "token": "enc:…" }`, the token protected with `Setup.ProtectSecret`
  (DPAPI on Windows) and matching `PhoneMission:Api` in PhoneMission's `appsettings.json`. The
  legacy `Setup.PhoneMissionUrl` / `Setup.PhoneMissionToken` (global `%LocalAppData%\<host>\setup.json`)
  still work as a fallback; a value in the tool's file wins.
- **mDNS**: with no URL and no local root, the client searches `_phonemission._tcp.local` on the
  local network (`PhoneMissionDiscovery`, answer cached 5 minutes, a miss 30 seconds);
  `DiscoverPhoneMission(timeoutSeconds)` returns the URL found.
- **Development mode** (`AIOrchestrator.DevMode`, on in a Debug host run): mDNS discovery returns
  nothing, so only an explicitly configured address is used; the settings file and the sandbox
  state follow the mode automatically (`PersistentData\dev\phonemissiontool.json`,
  `Documents\.agent-dev\.phonemission\`).

Connection setup from the host TUI: the tool implements `IToolSetup` (explicitly). `/toolsetup`
lists it as `to be configured` or `ok`; the form asks **PhoneMission API URL** (pre-filled with the
saved or discovered address, empty = local or LAN discovery) and **PhoneMission API token** (masked,
empty = no token). `ApplySetup` checks the URL format and calls `GET /status` with the token before
saving, returns the reason when the check fails (for example HTTP 401), and reloads the cached
settings and the discovery answer without a restart. The host warns at startup when the tool is
active and not configured.

Methods: `ListMissions`, `GetMission`, `CreateMission`, `StartMission`, `StopMission`, `GetStatus`,
`GetCompletedMissions`, `DiscoverPhoneMission`.

Team To Do pairing: the tool implements `IToolQrSetup`; `/toolsetup` in the host TUI (action
"Show QR code") shows a minimal pairing code (`ttd-pair://host:port/token`) as a QR code. The Team To Do app scans
it and posts its identity (userId, display name, public key, router entry point) to the local
pairing listener; the pairing is stored in `/.phonemission/teamtodo.json`.

## Team To Do agent

The tool is itself a Team To Do member: it owns an identity (key pair from a passphrase in
`/.phonemission/agent.json`) and answers the pairing with it, so the app adds it as a contact and
as an active member of the user's teams. The contact is named like the role the agent plays toward
the boss: default **Steward**, set from the first finished mission where the boss authenticated
with the access word (`isBoss`), reading `agentName` in mission.json or the first sentence of
`role.md` («Sei Ambrogio, …»); once set it is not renamed by later missions.

A background client (every 3 s, Team To Do state in `/.phonemission/teamtodo-state.json`) keeps
the connection to the router, asks for a snapshot on connect, accepts the tasks assigned to the
agent and creates one AIOrchestrator task per assignment (`mission` = `ttd:<taskId>`), with the
Team To Do title and description in the body.

The task mirrors back into Team To Do (`/.phonemission/ttd-progress.json` remembers what was
posted): at the end of every scheduled run it posts a comment with the task body as plain text
(headings without markdown markers, no copy of the boss comments, at most one every 60 s and none
when the content did not change), on completion it posts the outcome and completes the Team To Do
task with the `## Esito` section as note, and a failed run posts its reason. The comments are
written in the language the app sent at pairing and carry only the localised header. Comments the
boss writes on the task are copied into the local task body under the English header
`## Team To Do comments`, so the next run reads them; the section is restored after a session-close
rewrite of the body. Team To Do owns the lifecycle: the local task is closed when the boss
cancels, archives, transfers or removes the agent, reopened (with the rejection reason) when the
boss rejects the completion, and its title is kept equal to the Team To Do title; the model cannot
pause, rename or recur a mirrored task. A send that fails keeps the update queued for the next
tick, and completion is posted once. A task created during a Team To Do session (same `ttd:`
mission) is not mirrored. A run that ends without saving the task still posts a short "run ended
without changes" note. The files of the local task (`files:` in the frontmatter, up to 4 MB each)
are attached to the Team To Do task the first time they are seen and again only when they change.
A chat message from the paired boss is added to the open mirrored task (or becomes a new task when
none is open) and gets a short reply in the user's language. A Team To Do task can carry
**reference contacts** (full names, `contactNames`): they are copied into the local task's
`contacts`, so the address book turns them into caller ids and the task reaches the deterministic
phone context of that person (and the agent's chats). The Team To Do user id of the team members
and known contacts whose display name matches a contact card is copied onto the card
(`teamToDoId`, `SyncTeamToDoIds`): a chat message from such a contact (not the boss) becomes or
extends a task that concerns only that person, and an unknown sender is ignored (Team To Do is
privacy-first; only the boss may ask the agent about everything). The task created from a chat
message carries the marker mission `team-todo-chat`: the scheduler gives the boss chat the index
of all open tasks and of the last two closed ones, and a non-boss contact only the tasks that
concern that person. While the router is unreachable the mirror rests and keeps the pending
updates queued; progress entries of closed tasks are pruned.

## Background poll

`PhoneMissionTool` registers a source in `AIOrchestrator.Background.BackgroundLoops` (every 60 s,
only during a quiet period with no agent working). For each new entry of `missions_completed.json`
it reads the transcript, asks the LLM (one sequential call) whether the call was legitimate and
whether it needs an action — an illegitimate or abusive request is rejected and never becomes a
task — and creates or updates the task with the mission name as provenance (`mission`), the
mission purpose in the body, the exact identifiers as `name_or_keys` (never person names), the
contact names in `contacts` and the counterparty number as `caller_ids` (`caller` of the completed
entry).

Every poll also pushes the caller context of the open tasks to PhoneMission (`PUT /caller-context`
remote, `<root>/caller-context.json` local; sent only when it changed, again right after a triage
that changed a task): one entry per key, `phone:<digits>` for every `caller_ids` and
`surname:<surname>` for every `contacts` name, with the task files inside a ```` ```task ```` fence
and the instruction to use them silently without revealing internal details. A mission started later
gives the voice agent the open tasks about the person on the line: the caller number first, the
surname only as a fallback.

When the host exposes its outbox (`GET /outbox`), a mission already processed is acknowledged
with `POST /outbox/{id}/ack` right away, and a newly processed one after its task is saved — so
the host stops retrying it; a failed triage leaves the item pending for the next poll. Hosts
without the endpoint are ignored.

The poll is disabled when the host sets `Setup.BackgroundLoopsEnabled = false` (AIOffice): no poll,
no caller-context push and no Team To Do tick — the tool lives in AgentBridge, where the loops are
enabled.

The task created by a Team To Do chat message (`mission = team-todo-chat`) is a chat task: the
scheduler gives the boss the index of every open task and of the last two closed ones (journal,
`TaskStore.JournalPath`), so the boss can ask how a task was handled or how to close one; a
non-boss contact gets only the tasks that concern that person.

## Publishing

A plugin update is published as a zip on the GitHub Release of this repository
(`plugin-release.yml`, tag `v*`) before it is used — the AgentBridge update channel reads that
release.
