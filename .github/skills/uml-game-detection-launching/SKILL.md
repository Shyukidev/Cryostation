---
name: uml-game-detection-launching
description: "Use when planning or separately authorized work concerns Universal Mod Launcher Steam library discovery, manual game paths, installation validation, default or selected executables, required-game detection, or launching games/emulators. Detection and launching have different phase gates; never read real game data or start processes merely to validate this skill."
---

# Game detection and launching

Read the [shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates),
[roadmap](../../../ROADMAP.md), [architecture](../../../docs/ARCHITECTURE.md),
and [catalog launch rules](../../../docs/CATALOG_FORMAT.md).
Phase 2 read-only discovery and manual path registration are implemented.
Phase 5 direct launching of a selected executable is implemented and accepted
([ADR 0007](../../../docs/decisions/0007-direct-game-launching.md)). Phase 5.1
added the default executable, and Phase 6 added required-game detection
([ADR 0008](../../../docs/decisions/0008-updates-dependencies-and-required-games.md)).
"Launch through Steam" (owner-approved feature UML-F5, 2026-11-28) is
implemented and headless-verified only
([ADR 0012](../../../docs/decisions/0012-launch-through-steam.md), proposed;
owner decisions O1 to O7 implemented with the recommendation, owner review
open; no real Steam client was started). Starting Shadow Tower Abyss through
PCSX2 is accepted by the owner (2026-12-06,
[ADR 0014](../../../docs/decisions/0014-launch-ps2-games-through-pcsx2.md));
its phase 1 (Core model, rules, planner, service, `launcher.db` v4, headless
tests) is implemented, phase 2 (UI) and phase 3 (one native PCSX2 run, owner's
OK per run) are not. `steam://` URLs and any other emulator remain unapproved;
this skill grants no authorization by itself.

## Read-only detection workflow (when approved)

1. Identify the supported game ID and explicit platform/source. Keep discovery,
   validation, persisted registration, and process launching separate. Shadow
   Tower Abyss is registered by the disc image the user chooses (ADR 0014:
   `.chd` or `.iso`, its folder becomes the root; an older folder-only
   registration stays valid until an image is chosen). Never read an image's
   content, search for images or PCSX2, or configure an emulator.
2. Inspect Steam library/VDF and manifest formats using fixtures first.
   Handle multiple libraries, missing/malformed manifests, relocated games,
   inaccessible roots and Unicode paths. Do not assume one default directory.
3. For current Phase 2 manual registration, require an existing absolute
   directory; optionally accept an existing `.exe` for Inscryption or Skul.
   Keep both explicitly unverified: do not infer identity, compatibility, or
   launch safety. Shadow Tower Abyss is registered by its disc image
   (`GamePathValidator.ValidateDiscImage`, `RegisterManualDiscImage`), never by
   an executable. Future approved phases must define stronger game-specific
   validation separately.
4. For manual paths, surface a precise validation error and require user
   confirmation. Discovery must not install a loader or write inside a game.
   Removing a registration must never delete game files.
5. Model unknown, unsupported and detected states honestly. A folder's
   existence is not compatibility evidence. Do not log user paths.
6. Keep UI updates responsive through the existing library-source/composition
   boundary. Keep Avalonia presentation separate from Steam and persistence
   implementation; use isolated tests and preserve visible error reporting.

## Default executable and required games (Phase 5.1 and 6)

1. The launcher, not the catalog, owns the usual executable names
   (`GameExecutableDefaults`: `Inscryption.exe`, `Skul.exe`). When a game has
   no selected executable, is available, and that file is a regular,
   non-reparse file in the game folder, the installation service fills it in
   and marks it `Detected`. A user selection always wins. Detection grants no
   launch authority: the planner revalidates by handle before every launch.
2. `RequiredGameDetector` (`Launcher.Infrastructure.GameLibrary`) answers
   whether a game a mod requires is on this PC. A library game counts when it
   has an available installation. A prerequisite that is not a library game
   (CloverPit, Steam app 3314790, `SteamPrerequisiteGames`) counts only when
   Steam reports it installed: its appmanifest and install folder both exist.
   An unknown ID or a failed check is unverifiable, and an unverifiable game
   blocks the gate exactly like a missing one.
3. The answer gates Download (and any future Install), never launching, which
   stays mod-agnostic. It is a convenience check, not copy protection, and
   catalog data cannot change how a game is detected. A copy that Steam does
   not report is not recognized.
4. Test with temporary Steam trees and fake detectors. Do not open the real
   Steam libraries or game folders in an automated test, and log only
   exception types, never paths.

## Launch workflow

The Phase 5 design is in ADR 0007 and `docs/INSTALLATION_SECURITY.md`
(*Game launching*). Keep it when changing launch code:

1. Keep models, validation, and error mapping in `Launcher.Core.Launching` and
   process start, probing, and profile persistence in
   `Launcher.Infrastructure.Launching`. Launching must not reference
   `Launcher.Installers`, mods, catalog launch hints, or packages; the
   architecture tests enforce this.
2. Treat the stored executable, arguments, and working directory as untrusted.
   Revalidate immediately before launch: a canonical local `.exe` on a fixed
   drive inside the registered root, opened by handle without following
   reparse points, and an existing working directory inside the root. Refuse
   to launch while the launcher is elevated.
3. Start the process with `UseShellExecute = false` and
   `ProcessStartInfo.ArgumentList`, never a command string, shell, `runas`, or
   verb. Cancellation applies only before process creation.
4. Distinguish cancellation, launch failure, and process state. Report
   Running only after the process is created and Exited once it ends. Never
   stop, kill, inject into, or otherwise control a game; it keeps running when
   the launcher closes. Log only stable error codes, never paths, arguments,
   working directories, command lines, or exception messages.
5. Steam launching is only the ADR 0012 mechanism below. Never accept
   arbitrary catalog URLs, URI schemes, commands, or executable downloads.
6. Shadow Tower Abyss starts only through the ADR 0014 PCSX2 mechanism below;
   any other emulator needs its own approved design. Never alter disc images,
   saves, emulator settings or launch arguments to guess a working setup.

## Launch through Steam (UML-F5, ADR 0012)

Keep these invariants when changing the Steam launch path; the details and
limits are in ADR 0012 and `docs/INSTALLATION_SECURITY.md` (*Launch through
Steam*):

1. **Mechanism.** `steam.exe -applaunch <appid> [arguments]` only, planned by
   `WindowsSteamClientPlanner` and started like a game (`ArgumentList`,
   `UseShellExecute = false`, no verb, refused when elevated). Never a
   `steam://` URL or any other shell-executed string;
   `LaunchingArchitectureTests` forbid the shell, verb and command-string
   members.
2. **Only Steam-discovered installations.** `LaunchMethod` in
   `GameLaunchProfile` (`Direct` default, `Steam`) is honored only when the
   installation's origin is Steam discovery; a manual registration (including
   the test copies) is refused with `SteamLaunchNeedsSteamInstallation`,
   because Steam would start another folder.
3. **Launcher-owned app IDs.** `Launcher.Core.SteamApps` (Inscryption 1092790,
   Skul 1147560, shared with discovery), checked by `IsValidAppId`. No catalog,
   package, mod or stored value supplies one.
4. **Validated client.** `steam.exe` comes from the read-only
   `ISteamRootLocator` (HKLM `InstallPath`, then HKCU `SteamPath`) and is
   validated by handle: canonical local path, regular file on a fixed drive,
   not a reparse point, exactly one hard link, directly in the Steam root's
   final path, held with read-only sharing until the start. Errors
   `SteamBusy`, `SteamClientNotAllowed`, `SteamNotFound`. The publisher
   signature is not checked (O7).
5. **Argument allow-list.** `SteamLaunchArgumentRules`: at most 16 arguments of
   1 to 256 ASCII letters, digits and `- _ . , : = + / \ @ # %`; not
   `-applaunch`, not starting with `steam:`. Checked on save, on read and
   before every launch (`InvalidSteamArguments`). The working directory is
   never passed.
6. **Bounded watch.** `GameLaunchService.StartThroughSteam` notes running
   instances first (`IGameProcessWatcher.SnapshotRunning`, handles kept),
   releases the client's handle at once, and `WindowsGameProcessWatcher` looks
   for the game's executable for at most 120 s with query-limited and
   synchronize rights only, reading the image path through the kept handle.
   Found: Running, then Exited with an unknown code; not found:
   `GameRunState.HandedOff` ("Handed to Steam"). Never stop, signal or inject.
7. **Change gate.** Launch, by either method, is disabled by
   `GameChangeGate.LaunchBlockReason` during a profile switch or repair of that
   game (this or another window) and during "Remove all mods" in this window
   (App view-model state only; launching still references no profile or
   installer type).
8. **Never write Steam.** No Steam file, configuration or registry value is
   written, by code or by a test.

Tests use fakes and temporary folders only (`SteamLaunchRulesTests`,
`GameLaunchServiceSteamTests`, `WindowsSteamClientPlannerTests` with an empty
`steam.exe` that is never started, `WindowsGameProcessWatcherTests` with the
test probe, `SqliteLaunchProfileRepositoryTests`, `LaunchUiTests`). No test
starts Steam or a game; a real-Steam run needs the owner's authorization.

## Launch through PCSX2 (ADR 0014)

Keep these invariants when changing the PCSX2 launch path; details and limits
are in ADR 0014 and `docs/INSTALLATION_SECURITY.md` (*Launch through PCSX2*):

1. **Launch table.** `Launcher.Core.EmulatedGames` (compile-time constants)
   allows `LaunchMethod.Pcsx2` only for `shadow-tower-abyss` and
   `Direct`/`Steam` only for Inscryption and Skul. `GameLaunchPolicy` and
   `GameLaunchProfileRules.Validate` use it on save, read and launch
   (`LaunchMethodNotSupported`). A future PS2 game is one reviewed line there.
2. **User inputs only.** The PCSX2 program is the profile's
   `EmulatorExecutablePath` (per game); the disc image is the registration's
   `DiscImagePath`. A PCSX2 profile has no free arguments, no working directory
   and one instance. No catalog, package, mod or stored value adds anything.
3. **Fixed argument vector.** `Pcsx2LaunchArguments.Build`:
   `[-fullscreen] [-batch] -- <image>`, nothing else ever (no `-datapath`,
   `-portable`, `-elf`, `-statefile`, `-gameargs`, `-logfile`, ...). `--` always
   precedes the image, the image is always last, `ArgumentList` only.
4. **Image rules.** `DiscImagePathRules`: canonical local `X:\` path,
   `.chd`/`.iso` only, never beginning with `-`. `WindowsPcsx2LaunchPlanner`
   opens it by handle with read access and read sharing only, no final reparse
   point, regular non-empty file on a fixed drive, final path rechecked; hard
   links allowed. Never read its content (no hash, header or serial check);
   `LaunchingArchitectureTests.LaunchCodeNeverReadsOrChangesFileContent`.
5. **PCSX2 program rules.** `.exe` path rules plus the name `pcsx2-qt.exe` on the
   chosen and final path; by handle like `steam.exe`: no final reparse point,
   regular file on a fixed drive, exactly one hard link, held with read-only
   sharing until the start; its folder (held) is the working directory. Errors
   `EmulatorNotConfigured`, `EmulatorNotFound`, `EmulatorNotAllowed`, `Pcsx2Busy`.
6. **ADR 0007 start rules unchanged**: no shell, no verb, refused when elevated,
   cancellation only before creation, no job object, no kill. PCSX2 is the
   observed process.
7. **One PCSX2 at a time.** Refuse while the game runs from this launcher
   (`AlreadyRunning`) and while the chosen PCSX2 program runs at all
   (`EmulatorAlreadyRunning`, existing duplicate probe).
8. **Owner data.** Cryostation never reads or writes PCSX2's folders, settings,
   memory cards or save states, and never writes, renames or deletes an image.
   Logs carry game ID, method, outcome, error kind and exit code only.
9. **Storage.** `launcher.db` v4: `manual_game_paths.disc_image_path`; rebuilt
   `launch_profiles` (method CHECK with `Pcsx2`, `emulator_executable_path`,
   `emulator_start_fullscreen`, `emulator_exit_with_game`) in one transaction
   that rolls back on failure.

Tests never start PCSX2, open a real image or read a PCSX2 profile: an empty
`pcsx2-qt.exe` or the test probe copied as `pcsx2-qt.exe` (it records its exact
arguments), fake images of a few bytes (`Pcsx2LaunchRulesTests`,
`WindowsPcsx2LaunchPlannerTests`, `GameLaunchServicePcsx2Tests`,
`GameLaunchServicePcsx2ProcessTests`, `DiscImageRegistrationTests`,
`SqliteLaunchProfileRepositoryTests`). A real PCSX2 run is ADR 0014 phase 3 and
needs the owner's OK for each run.

## Validation and output

Use temporary fixture trees, fake process-launch boundaries, and the harmless
`Launcher.TestProbe` executable copied into a temporary root. Cover malformed
paths/metadata, permission denial, duplicate discoveries, user cancellation,
missing/moved executables, argument boundaries, and process-start failures.
No actual game, emulator or Steam client starts during automated tests.
Report detected-versus-assumed evidence, phase approval, test scope and gaps.
