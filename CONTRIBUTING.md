# Contributing to PhoneMissionTool

PhoneMissionTool is a plugin tool of the AIOrchestrator engine: the hosts load it from
`Tools/PhoneMissionTool/` at runtime. [README.md](README.md) covers what the tool does; this file
lists the rules a change must respect.

## AIOrchestrator contract

The plugin must remain compatible with the rules in `AGENT_TOOLS_GUIDE.md` of the AIOrchestrator
project (sibling checkout: `../AIOrchestrator/API/AGENT_TOOLS_GUIDE.md`). Whoever creates or
modifies the tool **must run the checklist** in `TOOL_CHECKLIST.md` of the AIOrchestrator project
(`../AIOrchestrator/API/TOOL_CHECKLIST.md`) point by point and **commit the updated
`CHECKLIST_COMPLIANCE.md` in the same change**. The release workflows (`publish.yml`,
`plugin-release.yml`) fail when the file is missing or older than the last tool source change.

## Rules for this plugin

- The class derives from `BaseAgentTool` and keeps `[ToolPurpose(ToolPurpose.Telephony)]`.
- Public methods and their XML docs **are** the agent's surface: no public method without docs,
  and a public method is never renamed (the model calls it by that name).
- AnyCPU, no `RuntimeIdentifier`, `GenerateDocumentationFile` stays on.
- The plugin folder never carries `AIOrchestrator.dll` or its dependency graph; only the plugin's
  unique dependencies ship with it.
- No state is written into `Tools/PhoneMissionTool/` or next to the host executable; persist under
  the sandbox workspace (e.g. `/.phonemission/state.json`) or the host's `PersistentData\` folders.
- A new metadata goes in a class attribute (or a `virtual` member with a default) — never an
  `abstract` member: the dlls already shipped must keep loading.
- Nested projects (`PhoneMissionTool.Tests/`) stay excluded from the library compile.
- The date-based version (`1.yy.MM.dd`) stays unchanged.
- The connection to PhoneMission is host-side configuration only (`PHONEMISSION_ROOT` /
  `Setup.PhoneMissionRoot`, `Setup.PhoneMissionUrl` + `Setup.PhoneMissionToken`); the token is
  never an agent-facing argument.
- The background poll registers a `BackgroundLoops` source; it runs only during a quiet period
  and makes one LLM call at a time.

## Build and tests

```powershell
dotnet build PhoneMissionTool.csproj
dotnet run --project PhoneMissionTool.Tests/PhoneMissionTool.Tests.csproj
```

`PhoneMissionTool.Tests` is a console application, excluded from the library compile; it uses the
real PhoneMission LAN API in-process on a loopback port and a fake triage, and does not call an
LLM or the network.

## Release

Publish a `v*` tag: `plugin-release.yml` creates the GitHub Release zip for the hosts and
`publish.yml` pushes the `Graphene.PhoneMissionTool` NuGet package (trusted publishing: the policy
on nuget.org must name `Graphene-Lab/PhoneMissionTool` and `publish.yml`). The GitHub Release zip
must exist before any host release that must ship it.
