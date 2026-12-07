# ADR 0007: Direct game launching and process status

Status: implemented for Phase 5 (2026-11-02); accepted by the owner on
2026-11-04. [ADR 0008](0008-updates-dependencies-and-required-games.md) amends
the executable rule (Phase 5.1). [ADR 0012](0012-launch-through-steam.md) adds
the owner-approved launch through Steam (2026-11-28) as a second, per-game
launch method; the direct launch described here is unchanged.
[ADR 0014](0014-launch-ps2-games-through-pcsx2.md) (accepted 2026-12-06) lifts
the exclusion of emulator and Shadow Tower Abyss launching below: Shadow Tower
Abyss starts in PCSX2 with the same start rules (no shell, `ArgumentList`,
refused when elevated, no kill). The lines below that exclude it, say it has no
launch status or options, and ask for a future emulator design are kept as the
Phase 5 history.

## Context

The owner authorized Phase 5 on 2026-11-02 after accepting Phase 4. Its scope:

- Start a supported PC game's selected executable directly.
- Per-game arguments, working directory, and a multiple-instance setting.
- Show whether the game is starting, running, exited, or failed.

Out of scope:

- Mod installation and launching with mods.
- Loader installation and installer registration.
- Steam URI and emulator launching, and Shadow Tower Abyss launching.
- Stopping or controlling a game, and playtime tracking.
- The sample-mod workflow and publishing.

Launching and installation must stay independent. Catalog data, packages, and
mods must never supply an executable or arguments.

## Decisions

### Placement and dependencies

- `Launcher.Core.Launching` holds the models, contracts, rules, and status
  transitions. `Launcher.Infrastructure.Launching` holds planning, process
  start and monitoring, duplicate detection, elevation checks, and profile
  persistence. The app adds `GameLaunchViewModel` and the overview's launch
  options panel.
- No production project or NuGet dependency was added.
  `tests/Launcher.TestProbe` is a new harmless test executable project
  referenced only by the infrastructure tests.
- IL-level architecture tests enforce the boundaries:
  - Launching code references no installation, installer, catalog, or
    download types, and installation code references no launching types.
  - `Launcher.Installers` references no `Process` APIs.
  - The app registers no installer.

### What can be launched

- **Games:** only `inscryption` and `skul` (`GameLaunchPolicy`).
- **Executable:** the one the user selected for a registered, available
  installation. Phase 5.1 added a fallback: when no executable is selected and
  the game's usual file (`Inscryption.exe`, `Skul.exe`) is a regular file in the
  game folder, it is used and marked as detected. Without a selection or a
  match, the game reports "not configured". See ADR 0008.
- **Profiles:** `GameLaunchProfileRules` limits a profile to:
  - At most 32 arguments of at most 256 characters.
  - Empty arguments and tabs allowed; other control characters and unpaired
    surrogates rejected.
  - An optional working directory inside the game folder.
  - The multiple-instance setting, off by default.
- **Paths:** `LaunchPathRules` accepts only canonical `X:\` paths. It rejects
  UNC, device, and namespace prefixes; relative or `.`/`..` segments; a
  trailing dot or space; alternate data streams; reserved device names; and
  non-`.exe` executables.

### Profile storage

- Profiles live in the existing `launcher.db`, in the `launch_profiles` table,
  added by the additive schema v2 migration of the shared `LauncherDatabase`
  initializer. A v1 database is migrated in place; a newer version is refused.
- Stored rows are untrusted. A malformed or invalid stored profile blocks the
  launch with an "invalid launch options" message; the panel stays editable
  so that the user can save or reset it.

### Validation immediately before start

`WindowsGameLaunchPlanner` validates by handle, immediately before the
process starts:

- The game root opens to a directory that is not a drive root. Its handle is
  released after resolving the root; it is not retained by the launch plan.
- The executable opens without following a final reparse point. It must be a
  regular file on a fixed drive, its final path must be an `.exe` strictly
  inside the root's final path, and it stays open with read-only sharing until
  the process has started.
- The working directory, by default the executable's folder, is opened and
  held, and must be inside the root.

### Process start

`WindowsGameProcessLauncher` uses `ProcessStartInfo` with `ArgumentList`,
`UseShellExecute = false`, and no verb. There is no command string, shell, or
expansion, and no `runas` or elevation. If the launcher itself is elevated, or
elevation cannot be determined, the launch is refused. Win32 errors map to
`GameLaunchError` values with fixed localized messages; raw exception text is
never shown.

### Status and duplicates

`GameLaunchService` provides:

- Single-flight launching per game.
- Duplicate checks, unless multiple instances are allowed:
  - Tracked instances.
  - A process probe that filters candidates by executable name, then compares
    image paths or file identities. This also catches same-name hard-link
    aliases, but not aliases with a different executable name.
- The statuses Stopped, Starting, Running, Exited (code N), and Failed.
  Running is shown only while a tracked process is alive.
- Cancellation, which is honored only before the process is created.

After the start, the launcher only waits for the exit. It never injects into,
stops, or kills a game, and uses no job object; disposing the service or
closing the launcher leaves games running. An exit within 10 seconds shows a
quick-exit hint.

### Logging

Logs record the game ID, outcome, error kind, and exit code only. They never
include executable paths, arguments, working directories, command lines, or
exception messages: exceptions are reduced to their type and HRESULT.

### UI

The game overview gains:

- A run-status badge.
- The existing Launch Game button, with a "Starting…" state and an
  explanatory tooltip when launching is unavailable.
- Error and quick-exit info bars.
- A **LAUNCH OPTIONS** panel built from the design system's new form-control
  styles; see [DESIGN_SYSTEM.md](../DESIGN_SYSTEM.md). Shadow Tower Abyss has
  no launch status or options.

## Consequences

- Each game's executable and options are under the user's control; no catalog
  data can make the launcher run anything. A future Steam or emulator adapter
  needs its own approval and design.
- Residual risks, documented and accepted for this phase:
  - `CreateProcess` re-resolves the executable path. A link component that is
    not an ancestor of the opened file can be retargeted between validation
    and start; the held executable and working-directory handles narrow but
    do not close this race. The root handle is not held for process creation.
  - Hard links into the game folder are allowed, and only `DRIVE_FIXED`
    volumes are accepted.
  - The duplicate probe ignores processes whose image cannot be queried and
    does not enumerate differently named aliases. Single-flight launching is
    per game in one service instance, not a cross-launcher process lock.
  - A monitoring failure is reported as exited with an unknown code.
  - A kill-on-close job object in a parent host would also end the game,
    because no breakaway is requested.
- Launch profiles persist in `launcher.db`. They contain user-selected paths
  and arguments, which stay local and are never logged.

## Verification

See `../../PROJECT_STATE.md` > *Phase 5 launching and process status*:

- Automated tests use only temporary folders and copies of the test probe.
- Native screenshots used an isolated profile and probe copies.
- No real game was launched or modified.
