# C10 final verification: proposed plan

**Status: criteria accepted by the owner 2026-12-09** (A1-A12; Windows 11 only, see A8; the owner
enables Windows Sandbox for E1). ADR 0009 names C10 "Final verification" without criteria; this
document defines them. Nothing here authorizes Phase 8, a release, or catalog publishing.

## What C10 has to show

C1-C9 were verified on the development PC, in automated suites, in headless UI tests and on the
isolated game copies; since 2026-12-08 the suite also runs on a hosted Windows runner. Four things
have never been checked:

1. a **clean Windows machine** (no SDK, no .NET runtime, no development state, no test data);
2. **Windows 10** (the bootstrap specification targets Windows 10 and 11; only Windows 11 was used);
3. **accessibility** beyond the automated checks: keyboard-only use, high contrast, a screen reader;
4. the **installed setup end to end** against the live signed catalog on such a machine.

## Test environments

| Id | Environment | Provides | Who sets it up |
|---|---|---|---|
| E1 | Windows Sandbox on the dev PC (Windows 11 Pro feature "Windows Sandbox", off today) | a throwaway clean Windows 11, no .NET, reset at close | owner enables the feature (admin, reboot) |
| E2 | Windows 10 22H2 x64 VM or spare PC, fresh install, Steam installed with at least one supported game | Windows 10, real Steam discovery | owner |
| E3 | the dev PC, owner's normal account | real use, assistive tech already configured | exists |

E1 covers most clean-machine checks without new hardware. Steam and games cannot be tested in E1:
the sandbox has no Steam library, and nothing may be copied into it from a Steam installation.
E2 is therefore needed for Steam discovery on a clean machine and for Windows 10. If no Windows 10
system is available, C10 could accept Windows 11 only and record Windows 10 as unverified; that
is an owner decision (see "Decisions for the owner").

## Proposed acceptance criteria

Evidence levels follow the project's terms: automated, scripted runtime, native interaction,
owner-reported.

| # | Criterion | Environment | Evidence |
|---|---|---|---|
| A1 | Release build and full unfiltered suite pass on the C10 commit, and the hosted CI run for that commit is green | dev PC + GitHub | automated: command output + run URL |
| A2 | Setup on a machine **without** the .NET 10 runtime explains the requirement and, by default, does not install; a silent install aborts | E1 | scripted runtime: setup exit code + screenshot of the message |
| A3 | After installing the .NET 10 Desktop/Runtime x64 from Microsoft, setup installs per-user, Cryostation starts, shows the built-in signed catalog and reports it as verified | E1 | scripted runtime + screenshot |
| A4 | Upgrade from the previous setup (1.0.0.0, as in C8; there is no public release yet) keeps settings and data; uninstall removes the program and keeps user data as documented | E1 | scripted runtime (Check-C8-Setup subset) |
| A5 | No Steam installed: the Library shows no Steam games and offers manual selection without errors | E1 | native interaction + screenshot |
| A6 | Steam installed with one or more libraries: the supported games are discovered read-only, and nothing in the Steam folders changes (before/after hash list) | E3 (E2 not available) | scripted runtime: hash comparison |
| A7 | Manual game selection and the folder/file pickers work and the chosen path survives a restart | E1 for the pickers, E3 for Steam games | native interaction |
| A8 | Windows 10: A2-A7 pass on Windows 10 22H2. **Owner decision 2026-12-09: not verified in C10**; recorded as unverified until a Windows 10 machine is available | E2 | - |
| A9 | Keyboard only: every page (Library, Mod Catalog, Downloads, Settings, game page) can be reached and every action triggered, with a visible focus indicator | E3 | owner-reported, with the checklist below |
| A10 | High contrast (Windows contrast themes "Aquatic" and "Desert"): text and controls stay readable, no information is carried by colour alone | E3 | screenshots reviewed by the owner |
| A11 | Narrator: navigation items, buttons and status messages are announced with meaningful names | E3 | owner-reported |
| A12 | 200% text scaling and a 1280x720 window: no clipped text or unreachable actions | E3 | screenshots |

## How the checks run

- **E1 script.** A `.wsb` configuration maps one read-only folder holding the setup, the .NET
  runtime installer from Microsoft (SHA-512 checked against `releases.json`) and a check script,
  and an output folder for results. The script runs A2-A5 unattended where possible
  (`/VERYSILENT`, process and file checks, screenshots); A5 and the picker part of A7 need a short
  manual pass inside the sandbox. No network access is needed except the catalog fetch in A3.
- **E2 hash comparison.** Before and after, list each Steam library folder with SHA-256 per file
  (read-only); the two lists must be identical.
- **E3 checklist.** A one-page checklist per page: Tab order, Enter/Space on each action, Escape
  closes dialogs, focus visible, Narrator name of each control. The owner fills it in; Claude
  turns the results into fixes.

Claude prepares the scripts, the `.wsb` file and the checklist, runs A1, and runs E1 once the
feature is enabled. The owner provides E2, enables E1 and does A9-A11, because they rely on his
own judgement and assistive technology settings.

## Owner decisions (2026-12-09)

1. Criteria A1-A12 accepted as written.
2. Windows 10: no E2 machine; C10 verifies Windows 11 and records Windows 10 (A8) as unverified.
   A6 and the Steam part of A7 run read-only on the dev PC (E3).
3. Windows Sandbox: the owner enables it
   (`Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All`, then a
   reboot); Claude then prepares the `.wsb` file and the E1 check script.
4. Setup version: 1.0.1 (`c64458ef...6aa3`) unless a newer build exists when E1 runs.
