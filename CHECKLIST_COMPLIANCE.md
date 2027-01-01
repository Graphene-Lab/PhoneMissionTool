# PhoneMissionTool — TOOL_CHECKLIST Compliance

Checked 2027-01-01 against `AIOrchestrator/API/TOOL_CHECKLIST.md`.

## Release and layout

- OK — `PhoneMissionTool.csproj` uses the date-based `1.yy.MM.dd` version expression.
- OK — both channels: `publish.yml` packs `Graphene.PhoneMissionTool` on a `v*` tag, `plugin-release.yml` publishes the host plugin zip on the same tag.
- Open — not yet listed in the public store (`Graphene-Lab/AgentBridge-PluginStore`, `v1/plugins.json`): the nuget.org trusted-publishing policy exists and `Graphene.PhoneMissionTool` 1.26.12.27 is pushed; the store entry is added next.
- OK — AIOrchestrator is referenced at sibling level (`..\AIOrchestrator\AIOrchestrator.csproj`, conditional) with the `Graphene.AIOrchestrator` package fallback; nothing is copied. `TeamToDo.Core` follows the same pattern (`..\team-to-do\TeamToDo.Core\TeamToDo.Core.csproj`, conditional, `Graphene.TeamToDo.Core` package fallback).
- OK — `plugin-release.yml` strips the AIOrchestrator closure from the zip; the plugin folder never carries `AIOrchestrator.dll` or its dependency graph (`EncryptedMessaging` and `TeamToDo.Core` are unique dependencies and travel in the zip).
- OK — no state next to the host executable or in `Tools/`: the poll watermark lives in the sandbox (`/.phonemission/state.json`), the Team To Do agent identity in `/.phonemission/agent.json`, its Team To Do state in `/.phonemission/teamtodo-state.json`, the progress mirror state in `/.phonemission/ttd-progress.json`; the connection settings live in the host's `PersistentData\phonemissiontool.json` (token DPAPI-protected); mission files belong to PhoneMission and are not written by the tool; the caller context is pushed to PhoneMission (`PUT /caller-context`, or `<root>/caller-context.json` in local mode — PhoneMission's own file, replaced atomically with a unique temporary name, never the tool's state).
- OK — no process working-directory use: the remote URL and token come from the tool's settings file (`PersistentData\phonemissiontool.json`) first, then the legacy `Setup.PhoneMissionUrl` / `Setup.PhoneMissionToken`; the local root from `PHONEMISSION_ROOT` / `Setup.PhoneMissionRoot`; otherwise mDNS discovery.
- OK — a tool that needs a manual configuration implements `IToolSetup` explicitly (`SetupName`, `IsConfigured`, `SetupStatus`, `GetSetupQuestions` with URL + secret token, `ApplySetup` that checks the URL format and calls `GET /status` with the token before saving, returns the reason on failure and reloads the cached settings and the discovery cache); secrets are stored with `Setup.ProtectSecret` and never logged.
- OK — development mode (`AIOrchestrator.DevMode`): mDNS discovery returns nothing (`PhoneMissionDiscovery.Find`), so only an explicitly configured address is used; the settings file and the sandbox state follow the mode (`PersistentData\dev`, `Documents\.agent-dev`).

## Agent-facing descriptions

- OK — method descriptions state the outcome only (no control door, no mDNS, no file names, no local/remote mechanism).
- OK — descriptions are minimal (one summary line, details only in `<param>`/`<returns>`).
- OK — methods say what they do, not how.
- OK — nothing mentions a sandbox or a virtual path.
- N/A — the tool exposes no file paths to the agent (mission files stay inside PhoneMission; the state file is internal).
- OK — every public method has `<summary>`, `<param>` and `<returns>` covering parameters and errors.
- OK — the class summary is a one-line competency plus the cross-method rule; it does not explain methods.
- OK — no redundancy between summary and parameter docs.
- OK — each XML documentation line is one continuous source line.
- OK — formats are specified: the targets parameter is a JSON array example, timeoutSeconds is in seconds, mission results carry ISO 8601 dates.
- OK — `mode` is the `PhoneMissionMode` enum (`Incoming`, `Outgoing`), converted with `nameof(...)`.
- OK — `name` parameters point at `list_missions`/`create_mission` for the values they expect.
- OK — method references in descriptions use natural names (the analyzer normalizes them).
- OK — runtime errors do not hardcode PascalCase method names.
- OK — every failure starts with `Error:` and says what to fix (`ErrorAware` converts PhoneMission JSON errors).
- N/A — no `[[name]]` dynamic placeholders.

## Surface and file safety

- OK — only the eight agent operations are public; the background registration, poll interval, provider and test seams are internal.
- OK — the connection setup is exposed through `IToolSetup` (implemented explicitly, so its members stay out of the agent-facing surface; the settings file is the host's `PersistentData\phonemissiontool.json`); the Team To Do pairing is exposed through `IToolQrSetup` (implemented explicitly, so its members stay out of the agent-facing surface); the pairing listener is internal and writes only the sandbox state files `/.phonemission/teamtodo.json` and `/.phonemission/agent.json`; the pairing code carries host, port and a one-time token, never a key. The Team To Do client (accepting assigned tasks, creating AIOrchestrator tasks, completing them back) and the progress mirror (comments at the end of each run as plain text without the local task id, completion note, failure reason, boss comments copied into the local task and restored after a session-close rewrite, reopen on a rejected completion, local closure on cancel/archive/transfer/removal, title and scheduling fields normalised to Team To Do, "run ended without changes" note from `TaskSchedulerService.RunCompleted`, files of the local task attached to the Team To Do task once when new or changed, boss chat messages added to the open task or turned into a new task with a short reply, closed progress entries pruned, mirror resting while the router is unreachable, re-sync requested when the router connection changes) are internal background work, not public methods. The mirror listens to `TaskStore.RunUpdated` (session-close outcomes), `TaskSchedulerService.RunFailed` and `TaskSchedulerService.RunCompleted`, not to bookkeeping saves. The caller-context push (open tasks keyed by caller id and surname, `TaskStore.BackfillCallerIds` from the address book for tasks without caller ids, debounced push on `TaskStore.Saved` when background loops are enabled, push on every poll) is internal background work, not a public method. The Team To Do mirror also copies the task reference contacts into the local task contacts, links the Team To Do id onto the matching contact cards (`SyncTeamToDoIds`), and answers a Team To Do chat only from the paired boss or from a known contact (its card carries the Team To Do id), a non-boss message concerning only that person's tasks; an unknown sender is ignored.
- OK — the paths the tool resolves are its own state files, through `SandboxPath.Resolve("/.phonemission")`, and — read-only, for the attachments — the files named in the local task through `SandboxPath.TryResolve` (rejected when they escape the sandbox).
- OK — no public method exposes credentials, configuration or host paths (status, create and completed results carry no host path; the API token is never a parameter).

## Code and conventions

- OK — class `PhoneMissionTool`, package `Graphene.PhoneMissionTool`.
- OK — public methods are declared directly on the class; the only inherited public member is `LoadSkill`.
- OK — every public method calls `Log.LogStep` on entry and on outcome/failure, and each decision or state transition the tool makes for the agent (settings loaded/saved, setup rejected or connection test failed, outbox pending items and acks, triage outcome and the caller id attached from the call, mission-to-task create/update, caller-context push and backfill, push failures) has its own line, so the log reconstructs what the agent was doing.
- OK — derives from `BaseAgentTool`; `IFileTool` is not implemented (no file handling).
- OK — `[ToolPurpose(ToolPurpose.Telephony)]` declares the telephone-call work; `ToolPurpose.Telephony` was added to `API/ToolPurpose.cs` and to the list in `AGENT_TOOLS_GUIDE.md` in the same change.
- OK — `GenerateDocumentationFile=True`; the XML file travels beside the assembly.

## Standardized support

- N/A — the tool does not describe or preview file content, so `FileManager.GetFileInfo` is not applicable.
- N/A — no public method creates or modifies a sandbox file (the internal background poll and Team To Do client write the watermark, the agent state and the task store through `TaskStore`), so `GitSupport.Snapshot` is not applicable.
- N/A — no sandbox file operation, so no `FileEvents.Raise`.
- N/A — no file is created or modified by a method, so there is no path to return.
- OK — the LLM triage answer is cleaned with `Utility.RemoveFencesEncapsulationAndFixTrim` before parsing.
- N/A — no HTML or SVG output.
- N/A — no language detection.
- OK — the state path is resolved with `SandboxPath.Resolve`; mission paths stay inside PhoneMission and are never returned.

## Completion

- OK — this repository-root file records every TOOL_CHECKLIST point and is kept current: `publish.yml` and `plugin-release.yml` fail when it is missing or older than the last tool source change.
