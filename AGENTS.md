# PhoneMissionTool — notes for coding agents

> Read this file first. Respect [CONTRIBUTING.md](CONTRIBUTING.md): its rules apply to every change.
> This repo is one tool plugin of the AIOffice solution: it is compiled on its own and loaded by the
> hosts from `Tools/PhoneMissionTool/` at runtime.

## What this is

The PhoneMission companion for the agent: list, read, create and start PhoneMission missions, read
the finished missions with their purpose and transcript, and poll `missions_completed.json` in the
background to triage each finished call into a task of AIOrchestrator.

## Read before you edit

| If you touch… | Read first |
|---|---|
| any change | [CONTRIBUTING.md](CONTRIBUTING.md) — the rules developers must respect; the agent must follow them |
| anything | [PLUGIN-GUARDRAILS](../AIOrchestrator/docs-dev/PLUGIN-GUARDRAILS.md) — the contract shared by the plugins; the file lives in the sibling AIOrchestrator repo, reachable from the solution checkout |
| a tool method or its XML docs | [AGENT_TOOLS_GUIDE](../AIOrchestrator/API/AGENT_TOOLS_GUIDE.md) |
| the PhoneMission side (missions, contacts, missions_completed.json, LAN API) | the sibling `PhoneMission` repo (`README.md`, `src/PhoneMission.Core/Missions/`) |
| the contacts, tasks, email poll and background loops of AIOrchestrator | [CONTACTS_TASKS_EMAIL](../AIOrchestrator/docs-dev/CONTACTS_TASKS_EMAIL.md) |
| the ecosystem loop as a whole (call → task → Team To Do, caller/contact context, task index, journal) | the cross-repo map in the sibling PhoneMission repo: `docs/ecosystem.md` (plain words), `docs/ecosystem-technical.md` (technical) and `docs/mes.md` (the ecosystem as a basic AI-run MES); the team side in `team-to-do/docs/architecture.md` |

## Non-negotiables

0. **Before creating or modifying the tool, run [TOOL_CHECKLIST](../AIOrchestrator/API/TOOL_CHECKLIST.md)
   point by point and update [CHECKLIST_COMPLIANCE.md](CHECKLIST_COMPLIANCE.md) in the same commit.**
   The release workflows fail when the file is missing or older than the last tool source change.
1. The class derives from `BaseAgentTool` and keeps `[ToolPurpose(ToolPurpose.Telephony)]`.
2. Public methods and their XML docs **are** the agent's surface: no public method without docs,
   and a public method is never renamed (the model calls it by that name).
3. AnyCPU, no `RuntimeIdentifier`, `GenerateDocumentationFile` stays on.
4. The plugin folder never carries `AIOrchestrator.dll`; no state is written into `Tools/`.
5. The connection to PhoneMission is host-side configuration only: `PHONEMISSION_ROOT` /
   `Setup.PhoneMissionRoot` (local) or `Setup.PhoneMissionUrl` + `Setup.PhoneMissionToken` (LAN
   API). The token is never an agent-facing argument.
6. The background poll registers itself as a `BackgroundLoops` source and runs only during a
   quiet period; never start a second LLM call in parallel.
7. A new metadata goes in a class attribute (or a `virtual` member with a default) — never an
   `abstract` member: the dlls already shipped must keep loading.
8. **The ecosystem documentation lives in six repositories and changes in all of them
   together**: PhoneMission `docs/ecosystem.md` + `docs/ecosystem-technical.md` (the cross-repo
   map) + `docs/mes.md` (the ecosystem as a basic AI-run MES), AIOrchestrator
   `docs-dev/CONTACTS_TASKS_EMAIL.md`, this `README.md` (poll, triage, caller
   context, Team To Do mirror and chat), team-to-do `docs/architecture.md` + user guides,
   OperatorPanelTool `README.md` + `CHECKLIST_COMPLIANCE.md`, Operator-Panel `README.md` +
   `project.md`. A change to the loop — a finished call becoming a task, the caller/contact
   context, the Team To Do mirror or chat, the task index, the journal, a production job on a
   station — updates every one of them in the same change. A loop change documented in one
   repository only is an unfinished change.

## Where things are

- `PhoneMissionTool.cs` — the tool class, its public methods and the background poll
- `PhoneMissionTool.Tests/` — nested test project, excluded from the library compile

## Shipping

Publishes a GitHub release zip **and** a NuGet package on a `v*` tag. Publish the `v*` tag
(GitHub Release zip) before any host release that must ship it. Before pushing the tag, check on
https://www.nuget.org/account/trustedpublishing that this repo's policy is **Active** (not pending
activation): a policy in its 7-day window expires without a publish and the tag then fails at
`NuGet/login` ("policy has expired"), so the package is not published.
