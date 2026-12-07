# Roadmap

The owner's bootstrap specification is the primary requirements source.
Milestones below do not authorize touching a real game or publishing anything.

## Phase 0: audit

Inspect the workspace, existing work, Git status, SDKs, and tools; preserve
existing files; document the initial project graph and decisions.

**Status:** completed locally on 2026-11-01; see `PROJECT_STATE.md`.

## Phase 1: compiling foundation

- Avalonia MVVM shell with Library, Catalog, Downloads, and Settings
  placeholders; dependency injection and local structured rolling logs.
- Unit and headless UI tests; Windows CI; architecture and security documents.
- Acceptance: full build and tests pass, app starts and navigation works, and no
  game files are touched. Clean-machine behavior must be independently verified.

**Status:** complete by owner acceptance on 2026-11-01. Initial full build,
15 tests, and native Windows navigation passed locally. Clean-machine and
hosted CI verification remain open; acceptance does not claim those checks
passed.

**UI redesign (owner-requested, within Phase 1 scope):** the shell now has
Library, Browse Mods, Downloads, Installed Mods, and Settings pages, a game
overview, a token-based design system, and original placeholder art; see ADR
0003. No product features were added. Build, 98 tests (including the Library
re-activation regression), and screenshot review passed locally on
2026-11-01. Native mouse/Enter/Space return from game overviews was verified.
Real-pointer hover, Windows 10, and high-contrast checks remain open.
The owner has reviewed and approved this visual baseline; future UI work must
follow `uml-ui-ux-baseline` and `docs/DESIGN_SYSTEM.md`, not redesign it.

**Cryostation arctic visual identity (owner-requested, 2026-11-06):** the
approved layout and components were restyled with the arctic palette, glass,
backdrop and an original generated brand icon, without behavior changes; see
ADR 0010. A pre-existing artwork raster bug on scaled displays was fixed with a
regression test. Release build, 2,767 tests, guards and native screenshots at
several widths passed locally. The same day, a reference restyle after the
owner's painted Settings mockup (the ADR's amendment) added an original painted
backdrop, lit glass panels, section headings, a crystal-blade selection, the
bundled Exo 2 display font (SIL OFL) and a larger centered logo. Release build,
2,771 tests, guards and native screenshots passed locally. Both await owner
review.

**Development guidance:** two official .NET and eight project Agent Skills
plus reviewed references are documented in `docs/DEVELOPMENT_RESOURCES.md`.
Future-phase skills are preparation only, not permission to start phases beyond
the current approved Phase 6.

## Phase 2: local game library

Model games and installations; add read-only Steam discovery and manual
directory/executable selection with SQLite persistence. Steam discovery covers
the supported Steam games and multiple Steam libraries. Executable selection
is available for Inscryption and Skul only. Shadow Tower Abyss is registered
as a user-selected directory only; ISO and emulator configuration are out of
scope. (Historical Phase 2 scope. Since
[ADR 0014](docs/decisions/0014-launch-ps2-games-through-pcsx2.md), accepted
2026-12-06, Shadow Tower Abyss is registered by its disc image and started
through PCSX2; see the ADR for its phases and status.) Test path validation and Steam library parsing. Adding or removing a
registration must not delete or modify game files.

**Status:** implemented and automatically verified locally: locked restore,
Release rebuild (zero warnings/errors), 114 tests, telemetry-import guard, and
NuGet vulnerability audit all pass. No vulnerable direct or transitive package
was reported; direct dependency licenses declare MIT or Apache-2.0. Native
Steam discovery has since run on the owner's machine through `Run-Launcher.cmd`,
but its results were not reviewed; OS pickers were not exercised.
The owner accepted Phase 2 and authorized Phase 3 on 2026-11-01.

## Phase 3: catalog and downloads

Finalize the catalog and UMOD v1 contracts, start with local fixtures, then add
HTTPS catalog retrieval and bounded, cancellable downloads with SHA-256
verification. Test bad hashes/manifests, cancellation, and network failures.
No installation occurs in this phase.

**Status:** implemented and automatically verified locally on 2026-11-02:
locked restore, the telemetry-import guard, Debug and Release builds (zero
warnings/errors), the NuGet vulnerability audit, and the fixture check pass;
1,877 tests passed and 2 symbolic-link tests were skipped because this machine
could not create file links then; both later ran and passed (2026-11-02, with
Developer Mode enabled). Browse Mods and Downloads were reviewed in
screenshots with the development fixtures. No real catalog host has been
tested, and catalog v1 is unsigned. Awaiting owner review; see
[ADR 0005](docs/decisions/0005-catalog-and-downloads.md). This does not
authorize installation, extraction into a game, launching, or publishing.
The owner authorized Phase 4 on 2026-11-02, describing the Phase 2 and 3
functionality as completed.

## Phase 4: first installer

Implement a narrowly scoped BepInEx adapter with declared files, ownership,
backups, conflict detection, transactional rollback, and safe uninstall. Test
only against temporary directory trees.

**Status:** **accepted** by the owner on 2026-11-02 after the Phase 4.1
remediation, with its documented limitations; the backend stays test-only.
The previously reproduced SQLite-workspace, modified-backup recovery, and
unowned-directory recovery regressions have been repaired. With Developer Mode
enabled, the four file-symbolic-link security tests that had been skipped ran
and passed. The Phase 4.1 remediation of the acceptance-review findings
(directory identity after its move, root-identity targets, workspace overlap,
verified post-commit cleanup, and documented recovery and hard-link
limitations) has a full Release suite of 2,025
passed, 0 failed, and 0 skipped. See `PROJECT_STATE.md` >
*Phase 4.1 remediation*.
The final pass also rejects incomplete ancestor chains at the drive-root
handle boundary and keeps cleanup failures visibly pending without undoing
committed game files.
`Launcher.Installers`
remains limited to dependency-free BepInEx 5 plugin packages for Windows Unity
Mono games (Inscryption and Skul), using handle-based NTFS operations, a SQLite
ownership journal, and recoverable transactions; see
[ADR 0006](docs/decisions/0006-bepinex-installer-transactions.md). The backend
is not registered in the app and has no UI; unsigned catalogs grant no
installation authority. No real game was touched.

## Phase 5: launching and process status

Add configurable launching and process status. Manual testing against a
separately backed-up real game requires explicit owner approval after the
automated safety checks pass.

**Status:** **accepted** by the owner on 2026-11-04 (implemented under the
2026-11-02 authorization); see `PROJECT_STATE.md` > *Phase 5 launching and
process status* and
[ADR 0007](docs/decisions/0007-direct-game-launching.md). **Phase 5.1**
(2026-11-04) added the owner's follow-up: a Steam-found game starts without a
manual selection when its usual executable is in the game folder
([ADR 0008](docs/decisions/0008-updates-dependencies-and-required-games.md)).
Inscryption and Skul start their selected or automatically found executable
directly, with per-game arguments, working directory, and a multiple-instance
setting; the overview shows Stopped, Starting, Running, Exited (code N), or
Failed. Launching is
independent of the installer, catalog, and downloads, and never stops or
controls a game. Steam URI, emulator, and Shadow Tower Abyss launching,
stop/kill, and playtime tracking are excluded. (Phase 5 scope as accepted.
Launching through Steam was added later by
[ADR 0012](docs/decisions/0012-launch-through-steam.md), and Shadow Tower Abyss
launching through PCSX2 by
[ADR 0014](docs/decisions/0014-launch-ps2-games-through-pcsx2.md); stop/kill and
playtime stay excluded.) The tests used only temporary
folders and a harmless test executable; no real game was launched. Final
local verification on 2026-11-02: Release build of 12 projects with 0
warnings and errors; 2,326 tests passed, 0 failed, 0 skipped; telemetry
guard, vulnerability audit, and fixture check passed. The
sample-mod install-launch-uninstall workflow from the bootstrap specification
is a separate future milestone that needs explicit approval, as does manual
testing against a real game.

## Phase 6: updates, dependencies, and profiles

Add version/update handling, dependency resolution, compatibility reporting,
and only the profile isolation that the loader and game actually support.

**Status:** **accepted** by the owner on 2026-11-05 (implemented under the
2026-11-04 authorization); see `PROJECT_STATE.md` > *Phase 5.1 and Phase 6*
and [ADR 0008](docs/decisions/0008-updates-dependencies-and-required-games.md).
The Phase 6 milestone itself was install-free. C3 is a separate, later
milestone under ADR 0009 and now wires installation actions.

- **Updates:** installed versions are compared with the catalog's latest
  release by SemVer precedence, and the library, game overviews, and Browse
  Mods show which mods have updates. Production reads installer ownership
  records; a development-only preview file remains display-only.
- **Dependencies:** a deterministic, bounded resolver with cycle and conflict
  detection and clear failure reporting; an unresolved dependency blocks
  Download.
- **Compatibility and changelogs:** a mod's details page shows its required
  games, dependencies, compatibility, and releases with changelogs.
- **Required games:** `requiredGameIds` (optional, added in place to catalog v1
  and UMOD v1) blocks Download and Install while a game that the mod uses is
  not installed on the PC. CloverPit is detected through Steam only. This is a
  convenience gate, not copy protection.
- **Profiles:** one active set of installed mods per game, with no isolation.
  Profile switching or isolation needs the loader/game support the
  specification asks for and a separate design and approval.

Not part of Phase 6: installing, updating, or uninstalling mods from the
launcher; registering the Phase 4 backend; the sample-mod workflow; signed
catalogs (Phase 7); and testing against a real game. C3 subsequently adds
signed-catalog-gated actions without changing the historical Phase 6 scope.

## Phase 7: public beta readiness

Complete signed metadata, publishing, Windows packaging/code-signing plans,
privacy/security documentation, dependency license review, and clean-machine
install/upgrade/uninstall tests. Publishing requires explicit owner approval.

**Status:** authorized on 2026-11-05 together with the sample-mod workflow,
under the name **Cryostation**; see
[ADR 0009](docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md)
(milestones C0 to C10). C3 wires the existing BepInEx 5 plugin backend;
installing the pinned BepInEx loader is C4, accepted on 2026-11-06. C5 is
implemented and verified as an unsigned local fixture for Inscryption and
Skul; it does not install or launch either game and is accepted by the owner.
C6 local, path-free crash reports were accepted on 2026-11-06; no diagnostic
sending or network telemetry was added. C7 was authorized the same day. With the owner's explicit approval, Inscryption
and Skul were copied from their Steam installations to isolated test roots and
every copied file was verified against its source by SHA-256 (610 files total).
No game was launched during the copy, catalog, or pre-install checks. On
2026-11-06 the owner published a sample-only catalog and package on GitHub
Pages. The live catalog signature verified against the embedded production
key, and the package size/hash matched; revision 2 uses the correct package
URL. The isolated profile registers only the Inscryption copy. The app-driven
BepInEx install initially failed closed on the pre-existing
`doorstop_config.ini` and `winhttp.dll` conflicts. The owner then approved the
scoped transactional backup/restore change for safe regular single-link
destination files. Its lifecycle, migration, and crash-recovery tests passed
on temporary roots; the earlier attempt left both copies unchanged. An
earlier launch overriding only `LOCALAPPDATA` initialized an empty database
in the standard Windows profile; no game files or pre-existing game-library
database were changed.

**Current C7 status (2026-11-07): technically verified; owner acceptance
pending.** Both copies have logged the sample marker and chainloader
completion, and app-driven uninstall has restored all 610 original file
hashes. Nine unowned runtime files are preserved. The Skul search-path
migration fix and full Release validation (2,884 passing tests) are recorded
below and in [PROJECT_STATE.md](PROJECT_STATE.md#c7-skul-configuration-migration-and-restored-copies-verified-2026-11-07).
The preceding setup notes and following failed attempts are historical.
C8-C10 remain; installing Inno Setup and public publishing still require
their explicit approvals.

**C7 app-driven installation verified; Inscryption loader architecture mismatch
identified at that stage (2026-11-07):** in the isolated profile, Cryostation downloaded
the 5,038-byte signed-catalog sample
UMOD (SHA-256
`532b545220e52e6ffb8e921882338dfc764c411c82daae14426427bc4be931a9`) and
installed BepInEx 5.4.23.6 plus `cryostation-sample-mod` 1.0.0 on the
registered Inscryption copy only. The app and SQLite ownership store report
the installations complete; the installed plugin DLL matches the archive
entry. The original loader-destination backups match their saved baseline
hashes. The post-install Inscryption inventory is 244 files versus 224 at
baseline (20 additions, one changed file, zero missing files, no reparse
points). The unregistered Skul copy remains unchanged at 386/386 files. One
separately approved launch attempt was made through Cryostation. The app
reported `Exited (code 0)` shortly after start. A subsequent read-only process
check found an `Inscryption.exe` process running from the Steam installation,
not the approved test copy; the cause is unknown. No process remained under
the test-copy path, and no `BepInEx\LogOutput.log` or game-root `.log` file
was present. The sample plugin log entry was not verified. The user asked
that the Steam process be left running for them to close; they later confirmed
it was closed, and a subsequent read-only process check found no Inscryption
process. Whether the game or its profile wrote files is unknown; no file-write
comparison was made. A later authorized search of only the expected Unity
profile `Player.log` for the exact sample marker found no marker; no other
contents or timestamp were inspected. The launcher starts the resolved executable directly
with `UseShellExecute = false`. A read-only check found no `steam_appid.txt`
beside the test-copy executable. Steamworks documents that
`SteamAPI_RestartAppIfNecessary` can relaunch via `steam://run/<AppId>` from
the Steam library installation; when `steam_appid.txt` is present, the API
returns false instead. This is consistent with the observed process but does
not prove Inscryption called the API or that the missing file caused it
([official reference](https://partner.steamgames.com/doc/api/steam_api)).
After fresh approval, a `steam_appid.txt` containing only App ID `1092790`
was added to the approved test copy and the executable was launched once
through Cryostation. Read-only checks about 20 and 35 seconds later found a
process from the test copy still running and no Steam-install process. The
test-copy BepInEx log was absent, so the sample plugin load remains
unverified. The user later confirmed the test-copy process was closed; a
read-only check found no Inscryption process, and only the diagnostic file was
removed. Rehashing against the 224-file pre-install baseline found the
expected 20 loader/plugin additions and one changed file (`winhttp.dll`),
zero missing files, and no reparse points. No unexpected game-root changes
were found. Whether Steam or profile data was written remains unknown; neither
was inspected or compared. Read-only inspection after the process closed
found Doorstop enabled and targeting the present
`BepInEx\core\BepInEx.Preloader.dll`; the sample DLL is present with the UMOD
hash, but no generated `BepInEx.cfg` or `BepInEx\LogOutput.log` was present.
These checks do not establish whether the loader ran. The game copy contains
`Assembly-CSharp.dll`, `mscorlib.dll`, the Mono runtime, and `UnityPlayer.dll`,
but no `GameAssembly.dll` or IL2CPP metadata; this layout is consistent with
the BepInEx 5 Unity Mono target, but does not prove the preloader ran. No
further launch, uninstall, or restoration was performed at that point.
After fresh approval, a third Cryostation launch with a temporary
`steam_appid.txt` remained in the test copy at 30 seconds; no BepInEx log or
sample marker appeared. The user closed it, no process remained, and only
the diagnostic file was removed. No post-launch inventory comparison was
performed, so other test-copy writes are unknown. With separate
authorization, only the expected Unity profile `Player.log` was searched
for the exact sample marker. The file exists, but the marker was not found;
no other contents were inspected and its association with this launch is
unknown. Read-only source tracing confirms the plugin logs the expected
marker, the fixture declares the installed plugin destination, and the
launch planner defaults the working folder to the executable's directory.
No obvious source/package/working-directory mismatch was found. A fourth,
separately approved Cryostation launch inspected process modules. The approved
Inscryption executable is x86, while its installed pinned BepInEx `winhttp.dll`
is x64; `Skul.exe` is x64. Repeated module snapshots did not show the test-copy
proxy loaded and reported no enumeration errors. No BepInEx configuration,
preloader log, BepInEx log, or game-root Unity output log was generated. The
expected Unity profile `Player.log` was updated but had no targeted
Doorstop/BepInEx/preloader/error lines. This architecture mismatch explains
why Doorstop cannot load into Inscryption. The user closed the test-copy
process; only the temporary `steam_appid.txt` was removed. No post-launch
inventory comparison was performed, so other game-copy writes are unknown.
At that stage, x86 loader support and replacing the installed loader still
required owner approval; runtime loading, uninstall, and restoration remained
unverified and separately gated. The unsigned C5 fixture cannot authorize
installation, and signature checks must not be bypassed.

The Browse Mods Download and Details buttons were fully visible on the
primary display; earlier second-monitor clipping was not reproduced. A
headless bounds regression passes at 1280, 900, and 760 px; the second-monitor
case remains unverified. Publishing, creating the repository, and installing
Inno Setup each need owner approval at that step. Do not register or expose
the concrete installer backend to the App layer. Clean-machine tests are
deferred until just before the public beta.

**Earlier Inscryption startup verification (2026-11-07):** Following owner approval, the pinned x86
loader was installed on the approved Inscryption copy through Cryostation.
After a separately approved launch through the verified test-copy executable,
`BepInEx\LogOutput.log` recorded BepInEx 5.4.23.6 startup and
`Cryostation Sample Mod loaded.` After the user confirmed the process had
closed, a read-only check found no Inscryption process and only the temporary
`steam_appid.txt` containing App ID `1092790` was removed. No process was
stopped, and no post-launch inventory comparison was made at that stage.
Its subsequent uninstall/restoration has now been independently reverified
against all 224 original hashes.

**Skul blocker resolved and C7 cleanup verified (2026-11-07):** the original
Doorstop configuration already pointed to the baseline's 79 alternate
`2020.3.34` libraries. Installing the modern pinned configuration erased
that setting, causing the `GetPEKind` preloader failure. The bounded installer
migration now preserves the explicit safe relative directory, journals the
derived configuration hash, and retains exact original-file restoration.
No Unity library was installed/replaced and no ownership record was edited
manually. Full Release build: zero warnings/errors; tests: **2,884 passed**,
including 175 installer cases.

The owner authorized these sequential C7 repair/trial/cleanup steps without
further prompts. After normal app-driven loader removal/reinstall, one
bounded Cryostation launch ran the verified copy, loaded its proxy, and logged
`Cryostation Sample Mod loaded.` plus `Chainloader startup complete`.
The exact owned process closed normally with code 0; temporary App ID and
log-redirection arguments were removed. All 13 shared preference values were
restored transactionally; saves and existing Player logs were unchanged.
Unity's four-file analytics-cache rotation was preserved, so this is not a
claim of full profile/network isolation.

App-driven sample/loader uninstall leaves **224/224 Inscryption** and
**386/386 Skul** original file hashes intact, no missing files/reparse points,
and zero mod/loader ownership rows. Four and five unowned runtime files
respectively remain. No game or diagnostic launcher process remains.
C7 technical acceptance criteria are met; owner acceptance is pending.
Next is C8 packaging under its existing approval gate, not Phase 8.

**C8 prepared (2026-11-27); setup.exe built, silently installed/uninstalled and started once on the dev PC on 2026-11-27 (Inno Setup 6.7.3, owner-approved); owner acceptance pending.** The Inno Setup 6 script `packaging/Cryostation.iss` (per-user,
framework-dependent, Windows x64), the publish script
`tools/packaging/Publish-Cryostation.ps1` and the readable
`THIRD-PARTY-NOTICES.txt` (MIT license and the full Exo 2 OFL 1.1 text) exist.
The publish ran locally; build and tests passed (2,925 passed, 1 opt-in skip,
0 failed). Compiling, installing and uninstalling the setup, the
per-user/per-machine choice and a security review remain; see
`docs/RELEASE_PROCESS.md`.

**Verify files and repair (2026-11-28): implemented and headless-verified;
owner review pending.** An owner-approved player feature outside the milestone
order (UML-F3): "Verify files" compares an installed mod, or the
Cryostation-managed loader, with the ownership records without changing
anything; "Repair" reinstalls a damaged mod through the existing uninstall and
the existing signed-catalog install of the same version. A file the user
changed is never overwritten. It needed one exception to the strict uninstall
conflicts, recorded as an amendment to
[ADR 0006](docs/decisions/0006-bepinex-installer-transactions.md). Tested
against temporary fixture games only (3,384 tests pass, 1 opt-in skip, after
the fixes for the security review and re-review of 2026-11-28); not run against the real
game copies. See `PROJECT_STATE.md` > *Verify files and
repair*.

**Named profiles (2026-11-28): phase 1 implemented and headless-verified; owner review
pending.** An owner-approved player feature outside the milestone order (UML-F4,
[ADR 0011](docs/decisions/0011-named-profiles.md), decisions D1 to D10 taken by the owner on
2026-11-28): a named list per game of pinned releases (version and package SHA-256), created
from the current mods; switching runs the existing uninstall and install one step after
another, checked in advance, with a recorded and shown half-switched state (Finish, Undo,
Keep). A changed or missing file stops the switch; nothing is substituted for a release that
is not exactly in the signed catalog; the loader is never switched. Tested against temporary
fixture games only (3,608 tests pass, 1 opt-in skip); not run against the real game copies;
the security review's findings are fixed. See `PROJECT_STATE.md` > *Named profiles*.

**Repair interrupted and launch through Steam (2026-11-28): implemented and headless-verified;
security review and owner review pending.** Owner decisions of 2026-11-28 (evening): the ADR 0006
repair-path amendment is accepted; build, in this order, "Repair interrupted" (UML-F5a: a durable
note in the launcher data folder while a repair runs, and a notice with a read-only "Verify files"
at the next start), "Launch through Steam" (UML-F5,
[ADR 0012](docs/decisions/0012-launch-through-steam.md): `steam.exe -applaunch` for the Steam
installation only, no URL or shell, an argument allow-list, open owner decisions O1 to O6), and
later an atomic multi-mod transaction for repair and profile switch (UML-F6, design note first,
not started). No Steam client or game was started. See `PROJECT_STATE.md` > *Repair interrupted
and launch through Steam*.


## Phase 8: expansion

Evaluate file-overlay and narrowly specified reversible patch adapters; support
additional owned mods and games. Consider Linux only after platform-specific
boundaries and actual Linux testing are in place.
