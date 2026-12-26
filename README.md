# PhoneMissionTool

Agent plugin for PhoneMission: list, read, create and start missions, read the finished missions
with their purpose and transcript, and poll the finished missions in the background to triage
each one into a task.

## Connection

- **Local** (PhoneMission on this machine): `PHONEMISSION_ROOT` environment variable (exported by
  PhoneMission) or `Setup.PhoneMissionRoot`. Missions are `missions/<name>/`, finished missions are
  `missions_completed.json` in the root.
- **Remote** (PhoneMission on another machine): `Setup.PhoneMissionUrl` (`http://host:8787`) and
  `Setup.PhoneMissionToken`, matching `PhoneMission:Api` in PhoneMission's `appsettings.json`.
- **mDNS**: with no URL and no local root, the client searches `_phonemission._tcp.local` on the
  local network (`PhoneMissionDiscovery`, answer cached 5 minutes, a miss 30 seconds);
  `DiscoverPhoneMission(timeoutSeconds)` returns the URL found.

Methods: `ListMissions`, `GetMission`, `CreateMission`, `StartMission`, `StopMission`, `GetStatus`,
`GetCompletedMissions`, `DiscoverPhoneMission`.

Team To Do pairing: the tool implements `IToolQrSetup`; `/toolsetup` in the host TUI shows a
minimal pairing code (`ttd-pair://host:port/token`) as an ASCII QR code. The Team To Do app scans
it and posts its identity (userId, display name, public key, router entry point) to the local
pairing listener; the pairing is stored in `/.phonemission/teamtodo.json`.

## Background poll

`PhoneMissionTool` registers a source in `AIOrchestrator.Background.BackgroundLoops` (every 60 s,
only during a quiet period with no agent working). For each new entry of `missions_completed.json`
it reads the transcript, asks the LLM (one sequential call) whether the call was legitimate and
whether it needs an action — an illegitimate or abusive request is rejected and never becomes a
task — and creates or updates the task with the mission name as provenance (`mission`), the
mission purpose in the body, the exact identifiers as `name_or_keys` (never person names) and the
contact names in `contacts`.

The poll is disabled when the host sets `Setup.BackgroundLoopsEnabled = false` (AIOffice).

## Publishing

A plugin update is published as a zip on the GitHub Release of this repository
(`plugin-release.yml`, tag `v*`) before it is used — the AgentBridge update channel reads that
release.
