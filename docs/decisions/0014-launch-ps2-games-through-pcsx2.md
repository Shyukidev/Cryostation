# ADR 0014: Launch PS2 games through PCSX2

Status: **accepted by the owner 2026-12-06** (D1-D3 and O1-O9 as recommended, asked as multiple choice by the lead); **phase 1 implemented 2026-12-06, build and automated tests only** (see *Implementation notes (phase 1)*); **phase 2 (UI) and the q58 review fixes implemented 2026-12-06, build, automated tests and headless visual catalogue only** (see *Implementation notes (phase 2 and q58 review fixes)*); phase 3 (native check) not started and needs the owner's OK per run. Original status line: **proposed** (2026-12-06). Design note only: nothing is implemented, no
code, build or test exists for it yet. The owner's three decisions of 2026-12-06
(*Owner decisions* below) are recorded; the open decisions O1 to O9 carry a
recommendation and need the owner's answer before or during phase 1. No PCSX2
instance was started, no disc image was opened and no PCSX2 configuration was
read for this note.

## Context

The owner reported on 2026-12-06 that Shadow Tower Abyss (a PS2 game) cannot be
started from Cryostation, because launching only accepts a Windows `.exe`
(`PROJECT_STATE.md` > *Owner acceptance (2026-12-06)*). Until now emulator
launching was excluded on purpose:

- ADR 0004 registers Shadow Tower Abyss as a directory only and forbids
  inspecting an ISO or emulator.
- ADR 0007 excludes "Steam URI and emulator launching, and Shadow Tower Abyss
  launching" and says "a future Steam or emulator adapter needs its own approval
  and design".
- ADR 0008 repeats the exclusion; ADR 0012 lifted it for Steam only and keeps
  "Shadow Tower Abyss is not launched at all; no emulator is started".
- `GameLaunchPolicy` allows `inscryption` and `skul` only;
  `GamePathValidator.ValidateExecutable` refuses `shadow-tower-abyss`.

This note is the emulator design ADR 0007 asks for. It mirrors ADR 0007 (direct
start, validation by handle, process status) and ADR 0012 (a second launch
method chosen per game, a launcher-owned program, owner decisions).

Constraints that stay in force:

- Launching never references installers, mods, catalog launch hints or packages
  (`LaunchingArchitectureTests`), and never stops, signals or controls a process.
- A catalog, package or mod never supplies an executable, an argument, a disc
  image or an emulator setting.
- Cryostation never writes PCSX2's files, settings, memory cards or save states,
  and never writes, patches, renames or deletes a disc image.

## Owner decisions (2026-12-06, asked as multiple choice by the lead)

| | Decision |
|---|---|
| D1 | Cryostation may start PS2 games through PCSX2. This lifts the "no emulator launching" exclusion for Shadow Tower Abyss (ADR 0004, 0007, 0008, 0012; see *Amendments*). |
| D2 | PCSX2 runs with the owner's **normal** PCSX2 profile: no `-datapath`, no `-portable`. His settings, BIOS, memory cards and save states are used as usual. PCSX2 itself writes them; Cryostation never does. |
| D3 | The default image is the translated CHD the owner plays. The original ISO stays an option. (Generic rule: the user chooses one image file; nothing is detected or bundled.) |

## Decision

### 1. Scope

- **In scope:** starting a registered PS2 game in PCSX2 with a disc image the
  user chose. First and only game: Shadow Tower Abyss (`shadow-tower-abyss`).
- **Generic method, one game now.** The method is "PS2 via PCSX2", not an STA
  special case. A Core table owned by the launcher (`EmulatedGames`, compile-time
  constants like `SteamApps`) maps a game ID to its platform and allowed launch
  methods: Inscryption and Skul allow `Direct` and `Steam`; Shadow Tower Abyss
  allows `Pcsx2` only. A future PS2 game is one reviewed line there plus its
  library entry; no catalog or stored value can add one.
- **Out of scope:** installing PS2 mods (a BPS-patched copy of the image plus a
  `.pnach` file in PCSX2's cheats folder) is a separate, future ADR. It writes
  files, touches PCSX2's folders and needs the transaction and ownership rules of
  ADR 0006/0013; this note only launches. Also out: other emulators, other
  platforms, detecting PCSX2 or images, configuring PCSX2, BIOS handling, save
  states, PINE or any live memory access, stopping the emulator, playtime.

### 2. Data model

The Inscryption/Skul split is kept: the **registration** says what the game is
(folder plus executable there; for a PS2 game, the disc image), the **launch
profile** says how it starts (options there; for a PS2 game, the PCSX2 program
and two toggles).

- **Registration (`manual_game_paths`).** For a PS2 game the user registers by
  choosing the **disc image**. The row stores `disc_image_path` (new column) and
  `root_path` = the image's containing folder, so `root_path` keeps its meaning
  "the folder that must exist for the game to be available" and the library's
  available/unavailable logic is unchanged. `executable_path` stays NULL for a
  PS2 game. `GameInstallation` gains `DiscImagePath` (null for PC games).
  An existing folder-only Shadow Tower Abyss registration stays valid and shown;
  it is "not configured: choose the disc image" until an image is chosen, which
  then replaces the root with the image's folder (open decision O4).
- **Launch profile (`launch_profiles`).** `LaunchMethod` gains `Pcsx2`. For a
  profile with `Pcsx2`:
  - `EmulatorExecutablePath`: the PCSX2 program the user chose, per game (D2
    says "his normal PCSX2"; a per-game path keeps the model simple and lets a
    later PS2 game reuse the same picker);
  - `StartFullscreen` (bool, default off, O2) and `ExitWithGame` (bool, default
    on, O1);
  - `Arguments` must be empty, `WorkingDirectory` must be null and
    `AllowMultipleInstances` must be false; a stored row that breaks this is an
    "invalid launch options" row, as today.
  The method is allowed only for a game whose `EmulatedGames` entry allows it,
  and `Direct`/`Steam` are refused for a PS2 game (`LaunchMethodNotSupported`).
  The default profile of a PS2 game has method `Pcsx2`.
- **Why `Pcsx2` and not `Emulator`.** The stored value selects one reviewed,
  launcher-owned argument builder. A generic `Emulator` value would need a second
  field saying which emulator, and every emulator has its own command line and
  trust questions; a future emulator gets its own value and its own review.

### 3. Path rules

**PCSX2 program** (chosen with the existing `.exe` picker rules, then validated
by handle immediately before every start, like `steam.exe` in ADR 0012 §2):

- `LaunchPathRules.CheckExecutablePath`: canonical local `X:\` path, no UNC,
  device or namespace prefix, no `.`/`..`, trailing dot or space, alternate data
  stream or reserved device name, `.exe`.
- File name `pcsx2-qt.exe` (any case), on selection and on the final path
  (open decision O8; the 2.x releases use this name, the local 2.8.2 is
  `pcsx2-qt.exe`).
- Opened without following a final reparse point; a regular file on a fixed
  drive; **exactly one hard link** (the ADR 0012 rule for `steam.exe`: PCSX2 is
  not inside a game folder, so ADR 0007's reason for allowing hard links does
  not apply); held with read-only sharing until the process has started. Its
  final parent folder is the plan's root and working directory (held too).
- `Pcsx2Busy` when the file is in use without read sharing (PCSX2 updating
  itself), `EmulatorNotAllowed` when a check fails, `EmulatorNotConfigured`
  when no path is stored, `EmulatorNotFound` when it is gone.

**Disc image** (new `DiscImagePathRules` in Core, mirroring `LaunchPathRules`):

- Canonical local `X:\` path by `LaunchPathRules.IsCanonicalLocalPath` (max 259
  characters), so no UNC, device, namespace, relative, ADS (`game.chd:x`),
  reserved-name or trailing-dot form.
- Extension in the allow-list **`.chd`, `.iso`** (case-insensitive; open
  decision O3). Not allowed: `.bin`/`.cue` (a `.cue` names further files by
  relative path, which PCSX2 would open without Cryostation having validated
  them), `.elf` (an executable, not a disc), `.gz`, `.cso`, `.zso`, `.mdf`.
- The path never begins with `-`. A canonical `X:\` path cannot, and the image
  always follows `--` (section 4); the rule is kept explicitly so a future change
  of either cannot turn the image into an option.
- Immediately before the start the image is **opened by handle, read access
  only, share mode read** (writes and deletion by others are refused while it is
  held), without following a final reparse point; it must be a regular file on
  a fixed drive, not a directory, with a size above zero; its final path must
  still end in an allowed extension. The handle is released after the process
  has started; PCSX2 then opens the file itself. Hard links are allowed (the
  image is data; a link gives no way out of anything).
- Cryostation **never reads the image's content**: no hash, no header sniff, no
  serial or CRC check. A path is not proof of the game's identity (ADR 0004);
  a wrong image fails inside PCSX2, which is the user's own program.
- Errors: `DiscImageNotConfigured`, `InvalidDiscImagePath`,
  `UnsupportedDiscImageType`, `DiscImageNotFound`, `DiscImageNotAllowed`
  (link, not a regular file, not on a fixed drive, empty).

### 4. Argument vector

Built only by the launcher (`Pcsx2LaunchArguments.Build` in Core, a pure
function), in this fixed order:

```
[-fullscreen] [-batch] -- <image>
```

- `-fullscreen` only when `StartFullscreen` is on. Off means "pass nothing":
  PCSX2's own *Start Fullscreen* setting then applies (D2). `-nofullscreen` is
  not offered (open decision O2).
- `-batch` only when `ExitWithGame` is on (default on, open decision O1).
- `--` always, immediately before the image, which is always the last element.
- Nothing else: no free-text arguments, no `-datapath`, `-portable`, `-elf`,
  `-bios`, `-disc`, `-statefile`, `-state`, `-gameargs`, `-logfile`, `-nogui`,
  `-bigpicture`, `-fastboot`/`-slowboot`, `-debugger`, `-setupwizard`,
  `-testconfig`, `-help`/`--help` or `-version`. Boot speed and every other
  emulator setting come from the owner's profile.
- Passed through `ProcessStartInfo.ArgumentList`, one element each, so spaces
  and brackets in the image name need no quoting by hand.

**Evidence for the PCSX2 command line:**

| Fact | Level |
|---|---|
| Synopsis `pcsx2-qt [parameters] [--] [boot filename]`; `--` ends the options and the rest is the filename | Documented: Debian man page `pcsx2-qt(6)`, https://manpages.debian.org/testing/pcsx2/pcsx2-qt.6.en.html (page text says pcsx2 2.6.3; the package is 2.8.2) |
| `-batch`: "exits after shutting down"; `-nogui`: hides the main window and implies batch; `-fullscreen`: full screen at once; `-portable`: data in the program folder | Documented, same man page. **Not verified locally** on 2.8.2. |
| PCSX2 2.8.2 boots the translated Shadow Tower Abyss CHD given as the last argument (`-datapath <dir> "<game>.chd"`), and keeps the CHD unchanged (hash equal before and after) | **Local evidence**, the owner's STA map-mod project notes (isolated profile, 2026-10/11). |
| PCSX2 2.8.2 boots an ISO after `--` (`-datapath <profile> -fastboot -- <iso>`) | **Local evidence**, same notes. |
| `-- <chd>` without `-datapath`, with `-batch` and/or `-fullscreen`, and with the owner's normal profile | **Unverified**; to observe in phase 3. |
| `pcsx2-qt.exe --help` opens the GUI on 2.8.2 instead of printing and exiting | **Local evidence**, same notes. Never use `--help` (or `-version`) to probe PCSX2; Cryostation never starts PCSX2 to detect anything. |
| Whether PCSX2 with `-batch` exits after a failed boot (missing BIOS, bad image) | **Unverified.** |
| PCSX2's handling of non-ASCII image paths | **Unverified.** |

### 5. Process start

Unchanged from ADR 0007: `WindowsGameProcessLauncher`, `UseShellExecute =
false`, `ArgumentList`, no verb, no command string, no shell, environment
inherited unchanged. Refused when Cryostation is elevated or elevation cannot be
determined (otherwise PCSX2 would run elevated with the owner's profile). An
`ERROR_ELEVATION_REQUIRED` from `CreateProcess` maps to an error, never to
`runas`. Cancellation is honored only before process creation. No job object,
no kill: closing Cryostation leaves PCSX2 running.

### 6. Run state

PCSX2 is started by Cryostation, so it is the game process and the ADR 0007
monitor applies as is: **Starting**, **Running** while the process lives,
**Exited (code N)** when it ends, **Failed** when it could not start.

- With `-batch` (default) PCSX2 should exit when the game shuts down, so
  Running matches "playing". Without it, PCSX2 stays open on its game list and
  the status stays Running until the PCSX2 window is closed; the toggle's help
  text says so.
- The quick-exit hint (exit within 10 s) is shown with a PCSX2 text: "PCSX2
  closed right after starting. Check PCSX2's BIOS setup and the disc image in
  PCSX2 itself."
- No watch window like ADR 0012 §5 is needed.

### 7. Duplicates: one PCSX2 at a time

All PS2 games share one PCSX2 profile (D2), so two PCSX2 instances would share
the same memory cards and settings. Recommended (open decision O7):

- `AllowMultipleInstances` is forced off for `Pcsx2` profiles (not shown).
- Before the start, the existing `IRunningProcessProbe` checks for a running
  process of the **chosen PCSX2 program** (name filter, then image path or file
  identity), whatever game it runs and whoever started it. Found:
  `EmulatorAlreadyRunning`, "PCSX2 is already running. Close it, then launch
  the game from here."
- Single-flight per game in one service instance, as today.
- **Limit:** a second PCSX2 installation in another folder that uses the same
  default user data folder is not detected (the ADR 0007 alias limit).

### 8. Change gate

`GameChangeGate.LaunchBlockReason(gameId)` applies unchanged (ADR 0013 item 32,
owner decision O5 of ADR 0012): Launch is disabled during a profile switch,
repair or other operation of that game and during "Remove all mods" in this
window. Shadow Tower Abyss has no installer, loader or mod operation today, so
in practice only "Remove all mods" (which blocks every game) can disable it.
Launching still references no profile, installer or mod type.

### 9. UI

- **Library.** The Shadow Tower Abyss entry stops being directory-only: its
  registration action becomes "Choose disc image…" (file picker, filter
  "PS2 disc images (*.chd, *.iso)", CHD first; hint: "Choose the image you play,
  for example your translated CHD."). A folder-only registration shows "Choose
  the disc image to launch this game" (O4).
- **Game page, LAUNCH OPTIONS** (the existing panel; ADR 0007's "Shadow Tower
  Abyss has no launch status or options" ends):
  - method line "Starts in PCSX2" (no method choice: PCSX2 is the only one);
  - "PCSX2 program" with a picker (filter "PCSX2 (pcsx2-qt.exe)") and the chosen
    file name, never the full path in a status text;
  - "Disc image" with Change… (same picker as the library);
  - toggles "Start in full screen" (off; help: "Off uses PCSX2's own setting.")
    and "Close PCSX2 when the game shuts down" (on);
  - an information bar: "PCSX2 uses your normal PCSX2 settings, memory cards and
    save states. Cryostation does not change them.";
  - Save and Reset as today; no arguments or working-directory fields.
- **Status texts:** "Not configured: choose PCSX2", "Not configured: choose the
  disc image", "Starting PCSX2…", "Running in PCSX2", "Exited", plus one fixed
  message per error kind of sections 3 and 7.
- Unavailable actions are disabled with the reason (ADR 0003/0010 rules,
  tokens only, no new colours); visible work goes through `game-visual-design`
  and `visual-qa-loop`.

### 10. Detection

None. Cryostation does not search for PCSX2, does not read PCSX2's INI, game
list or registry keys, and does not search for disc images. Suggesting common
PCSX2 install folders in the picker's start location is out of scope; if added
later it must be read-only and carry no launch authority (ADR 0008's rule for
detected executables).

### 11. Security

- **No untrusted source of programs or arguments.** PCSX2 path and image are
  chosen by the user only; the argument vector is a launcher-owned function of
  two booleans and one validated path. No catalog, package, mod or stored value
  can add an argument.
- **Argument injection.** `ArgumentList` (no command string), `--` before the
  image, the image always last, and a path that cannot start with `-`. No
  `-gameargs` (it would pass text into the emulated game), no `-elf` (code
  outside the disc), no `-statefile`/`-datapath`/`-logfile` (they name further
  files PCSX2 would read or write).
- **Path validation** as section 3, by handle immediately before the start;
  stored paths are untrusted and rechecked on every read and launch.
- **Image read-only.** Opened only with read access and read sharing to
  validate; never written, hashed, parsed or moved. PCSX2 opens it itself.
  After the q58 review (L1) the handle is kept after the start until PCSX2
  exits or 60 s pass, so the image cannot be replaced, moved or deleted while
  PCSX2 opens it. **L3 (accepted):** the parent files of a delta CHD are opened
  by PCSX2 only and are not checked or held by Cryostation.
- **Owner data.** Nothing under PCSX2's folders or its user data folder is read
  or written by Cryostation. PCSX2 writes memory cards, settings and save states
  as when the owner starts it himself (D2).
- **PCSX2 binary trust.** Like `steam.exe` (ADR 0012 O7): handle checks and the
  single-link rule refuse cheap substitutions, but the publisher signature is
  not checked (open decision O5). Whether official PCSX2 Windows builds carry an
  Authenticode signature is **unverified**; if they do not, the pre-release
  check becomes "the file is unchanged since the user chose it" (file identity
  and size/last-write recorded at selection, a confirm prompt on change) rather
  than a signature check.
- **Parsing risk.** PCSX2 parses an image the user chose; a malicious image is
  the same risk as the user opening it in PCSX2 directly. Cryostation never
  downloads or supplies images.
- **Process rights.** The duplicate probe opens processes with query-limited
  rights only; nothing is terminated, injected or signalled. The native function
  list of the launch code does not grow.
- **Launch lock squatting (q64 N2, accepted).** The named mutex
  `Local\Cryostation.Pcsx2Launch` (q58 L2) can be created or held by any process
  running as the same user in the same Windows session. Such a process can make
  every PCSX2 launch wait and then fail with `EmulatorLaunchInProgress`. This is
  denial of service only: holding the mutex gives no access to the plan, the
  image, the arguments or the started process, and a process running as the
  same user can already stop PCSX2 or the launcher directly.
- A `security-reviewer` pass is required after phase 1 and after phase 2.

### 12. Logging

Game ID, launch method (`Pcsx2`), outcome, error kind and exit code only. Never
the PCSX2 path, the image path or file name, the argument vector, the working
directory or a process ID; exceptions reduced to type and HRESULT (ADR 0007).

### 13. Storage: `launcher.db` schema v4

The next free `launcher.db` version (v4 at the time of writing; if another change
takes v4 first, this becomes the next one), migrated by the shared
`LauncherDatabase` initializer in its write transaction:

- `ALTER TABLE manual_game_paths ADD COLUMN disc_image_path TEXT NULL;`
- `launch_profiles` is **rebuilt** (SQLite cannot change a `CHECK` constraint in
  place): create the v4 table with `launch_method ... CHECK (launch_method IN
  ('Direct', 'Steam', 'Pcsx2'))`, `emulator_executable_path TEXT NULL`,
  `emulator_start_fullscreen INTEGER NOT NULL DEFAULT 0 CHECK (... IN (0, 1))`,
  `emulator_exit_with_game INTEGER NOT NULL DEFAULT 1 CHECK (... IN (0, 1))`;
  copy every row (existing rows keep their method; the new columns take the
  defaults); drop the old table; rename. A failure rolls the transaction back
  and leaves v3 intact.
- Which method a game may use is checked in code on read and before launch, not
  in SQL, so a future PS2 game needs no migration.
- A launcher build from before this change refuses the v4 database as "created
  by a newer version" (the existing rule). No released build exists; recorded
  for the release notes, as in ADR 0012 §8.

### 14. Tests (automated, no real emulator)

- Core: `Pcsx2LaunchArguments` (exact vectors for all four toggle combinations;
  `--` directly before the image; image last; nothing else), `DiscImagePathRules`
  (allowed and refused extensions, UNC, `\\?\`, `\\.\`, relative, `..`, ADS,
  trailing dot/space, reserved names, leading `-`, length), `EmulatedGames`
  (method allowed per game), profile rules for `Pcsx2`.
- Infrastructure: planner tests with temporary folders only: `Launcher.TestProbe`
  copied as `pcsx2-qt.exe` (it records its exact argv, which proves the vector
  that arrives), fake image files written by the test (a few bytes, named
  `.chd`/`.iso`; never a real image), a directory named `x.chd`, an empty file, a
  second hard link, a junction in the path, a file held without read sharing
  (`Pcsx2Busy`), the wrong file name. Service tests with fakes: elevation
  refusal, `EmulatorAlreadyRunning`, method not allowed for the game,
  single-flight, Exited code, quick-exit hint. Migration tests v3 to v4 (rows
  kept, defaults), a failed rebuild rolls back, v5 refused.
- Architecture tests: unchanged rules hold for the new types; no shell, verb or
  command-string member.
- App: headless UI tests for the panel states, pickers' filters and the
  disabled reasons.
- No automated test starts PCSX2, opens a real disc image or reads a PCSX2
  profile.

### 15. Native check (phase 3, needs the owner's OK per run)

One real start of Shadow Tower Abyss in PCSX2 from Cryostation, window on the
test monitor (`Move-GameWindowToMonitor.ps1`). Because D2 means the **owner's
normal PCSX2 profile**, this run touches his real settings and memory cards
(PCSX2 may also update its own INI and game-list cache just by starting). It is
not a test-copy launch, so the CLAUDE.md waiver does not cover it: the owner's
explicit OK is needed for each run, ideally with him present. Observe: boot with
`-- <chd>` and no `-datapath`; `-batch` exits PCSX2 after shutdown; status
Starting/Running/Exited; the duplicate refusal with PCSX2 already open; no save
action is taken by the tester. Optional, with the owner's OK: hash his memory
cards before and after (read-only) to show an unchanged result when no save was
made.

Also observe (added after the q58 review): PCSX2 opens the image while
Cryostation still holds it read-only with read sharing (L1, up to 60 s after the
start), and boots normally. **L3 (q58):** a delta (child) CHD makes PCSX2 open
its parent `.chd` files as well, which are normally in the same folder.
Cryostation checks and holds only the chosen image; parent files are not
checked, held or listed. That is accepted for a single-user local launcher: the
folder and files are the owner's own. Note in the run whether the owner's image
is a delta CHD.

## Open owner decisions (recommendation first)

**Answered 2026-12-06 (multiple choice): all nine as recommended.** O1 `-batch` on by default, per-game toggle; O2 full-screen toggle, off by default (off passes nothing); O3 `.chd` and `.iso` only; O4 registering Shadow Tower Abyss means choosing the disc image (no folder); O6 one image per game, switched with Change...; O5, O7, O8, O9 accepted as written (publisher check before any public release; one PCSX2 at a time; only `pcsx2-qt.exe`; PCSX2 path per game with a suggestion). The image path lives in the registration (`manual_game_paths`), as section 2 proposes.

| | Question | Recommendation | Alternative |
|---|---|---|---|
| O1 | `-batch` (close PCSX2 when the game shuts down) | **On by default**, per-game toggle: Running then means "the game runs", and a closed game does not leave a PCSX2 window behind | off: PCSX2 stays on its game list and the status stays Running until it is closed |
| O2 | Full screen | **Toggle, off by default; off passes nothing**, so PCSX2's own *Start Fullscreen* setting applies (D2) | on by default; or a three-way choice (PCSX2 setting / full screen / window via `-nofullscreen`) |
| O3 | Image types | **`.chd` and `.iso` only** (the owner's two files) | add `.cso`/`.zso` (single-file compressed images, low risk) on request; never `.bin`/`.cue`, `.elf`, `.gz` |
| O4 | Does Shadow Tower Abyss still need a folder? | **No: registering = choosing the disc image**; the folder is derived from the image; an old folder-only registration is kept and becomes launchable once an image is chosen. The map-mod folder idea returns with the PS2 mod ADR | keep the folder registration and add the image as a separate field (two pickers) |
| O5 | PCSX2 publisher/trust check timing | **Not now; required before any public release** (same as ADR 0012 O7); first verify whether official builds are signed, else use the "unchanged since chosen" check of §11 | check now and refuse an unsigned build (may refuse every official build if they are unsigned) |
| O6 | Translated CHD and original ISO side by side | **One image per game**; switching = choosing the other file (Change…) | two named image slots with a choice on the Launch button |
| O7 | Several PCSX2 instances | **Refuse while the chosen PCSX2 runs** (shared memory cards) | allow, with a warning |
| O8 | Require the file name `pcsx2-qt.exe` | **Yes** (guards against choosing the wrong program; not a security check) | any `.exe` |
| O9 | PCSX2 path per game or one for all PS2 games | **Per game** (as briefed), the picker suggests the path already chosen for another PS2 game | one global PCSX2 setting in Settings |

## Phases

1. **Model, rules, planner, service (headless).** `EmulatedGames`,
   `LaunchMethod.Pcsx2`, profile fields and rules, `DiscImagePathRules`,
   `Pcsx2LaunchArguments`, `GameInstallation.DiscImagePath`,
   `GamePathValidator.ValidateDiscImage`, the PCSX2 planner, service changes,
   `GameLaunchPolicy` driven by `EmulatedGames`, the v4 migration, error kinds
   and messages; tests of §14. Build and full suite; `security-reviewer` pass.
2. **UI.** Library registration by image, the LAUNCH OPTIONS panel, status
   texts, headless UI tests, native screenshots of Cryostation (no PCSX2
   needed); `visual-qa-loop`; `security-reviewer` pass on the pickers and
   persistence.
3. **Native check** of §15, only with the owner's OK per run.

Each phase is reported with its evidence level (build, automated tests, headless
UI, native Windows interaction, real PCSX2 run, owner acceptance).

## Amendments needed once accepted

These texts state the old exclusion and must be updated when this ADR is
accepted (not changed by this note):

- ADR 0004, "Shadow Tower Abyss is directory-only ... do not inspect an ISO or
  emulator" and "emulator support remain[s] outside Phase 2": add a pointer to
  this ADR (historical scope stays).
- ADR 0007, out-of-scope bullet "Steam URI and emulator launching, and Shadow
  Tower Abyss launching", UI line "Shadow Tower Abyss has no launch status or
  options", and the consequence "A future Steam or emulator adapter needs its own
  approval and design": status line pointer to ADR 0014.
- ADR 0008, out-of-scope list ("emulator launching, Shadow Tower Abyss
  launching"): pointer, historical scope unchanged.
- ADR 0012, constraint "Shadow Tower Abyss is not launched at all; no emulator is
  started" and table row "Shadow Tower Abyss | none | never (not launched at all,
  ADR 0007)": "never through Steam; started through PCSX2 (ADR 0014)".
- `ROADMAP.md` Phase 2 ("ISO and emulator configuration are out of scope") and
  Phase 5 ("Steam URI, emulator, and Shadow Tower Abyss launching ... are
  excluded").
- `.github/skills/uml-game-detection-launching/SKILL.md`: the "emulator and
  Shadow Tower Abyss launching remain unapproved" sentence, read-only workflow
  step 1/3 ("directory-only", "do not inspect or configure an ISO or emulator"),
  launch workflow item 6; add a "Launch through PCSX2" invariants section.
- `GameLaunchPolicy` XML comment ("emulator launching is outside the launcher's
  scope") and `GamePathValidator` (STA refusal stays for `.exe`; new image
  validation).
- `README.md` ("Shadow Tower Abyss uses a user-selected directory only";
  "Steam and emulator launching are not supported"), `PROJECT_STATE.md` scope
  lines, `docs/INSTALLATION_SECURITY.md` > *Game launching* (new subsection
  "Launch through PCSX2"), `docs/ARCHITECTURE.md` (new Core/Infrastructure
  types).

**Done in phase 1 (2026-12-06):** ADR 0004, 0007, 0008 and 0012, `ROADMAP.md`,
the `uml-game-detection-launching` skill (`.github` source, wrappers synced and
checked), `README.md`, `docs/INSTALLATION_SECURITY.md` (*Launch through PCSX2*)
and `docs/ARCHITECTURE.md`, plus the `GameLaunchPolicy` and `GamePathValidator`
code comments. **Left for the lead:** the `PROJECT_STATE.md` scope lines.

## Implementation notes (phase 1)

Implemented 2026-12-06 by an implementer agent for the lead. Evidence level:
**build and automated tests only.** No PCSX2 was started, no real disc image was
opened, no PCSX2 configuration was read, and no Cryostation window was opened.
The app does not offer the PCSX2 launch yet (phase 2), so no user can start it.

### What exists

- **Core.** `EmulatedGames` and `GamePlatform` (`Launcher.Core`): Inscryption and
  Skul `Windows` with `Direct`, `Steam`; `shadow-tower-abyss` `PlayStation2` with
  `Pcsx2` only; lists are read-only. `LaunchMethod.Pcsx2`.
  `GameLaunchProfile` gains `EmulatorExecutablePath`, `StartFullscreen`
  (default off) and `ExitWithGame` (default on), part of equality;
  `CreateDefault` uses the table's default method (`Pcsx2` for Shadow Tower
  Abyss). `GameLaunchProfileRules.Validate`: a launchable game takes only its
  allowed methods (`LaunchMethodNotSupported`); a PCSX2 profile has no
  arguments, no working directory and one instance (`InvalidProfile`) and, when
  set, a program path that passes `Pcsx2LaunchArguments.CheckExecutablePath`
  (`EmulatorNotAllowed`); a Direct or Steam profile carries no emulator fields.
  `DiscImagePathRules` (canonical local path of at most 259 characters, `.chd`
  or `.iso`, `BeginsLikeAnOption` kept as its own rule). `Pcsx2LaunchArguments`
  (`Build`, the name rule `pcsx2-qt.exe`). `IPcsx2LaunchPlanner`.
  `GameInstallation.DiscImagePath` (never together with an executable);
  `IGameInstallationService.RegisterManualDiscImage`; new error kinds of
  sections 3 and 7.
- **Infrastructure.** `WindowsPcsx2LaunchPlanner` (section 3, reusing
  `WindowsGameLaunchPlanner.ResolveRoot`, `OpenExecutable(requireSingleLink:
  true)` and `OpenWorkingDirectory`); `LaunchFileSystem.GetSize`.
  `GameLaunchService` sends a PS2 game to `StartInPcsx2`: elevation check,
  installation available, stored or default profile must be a PCSX2 one,
  `DiscImageNotConfigured`, `EmulatorNotConfigured`, `AlreadyRunning` when the
  game runs from this launcher, plan, `EmulatorAlreadyRunning` from the existing
  `IRunningProcessProbe`, then the unchanged `WindowsGameProcessLauncher`; plan
  handles released after the start. `GameLaunchPolicy` is driven by
  `EmulatedGames`. `GamePathValidator.ValidateDiscImage` and
  `GameInstallationService.RegisterManualDiscImage` (the image's folder is the
  root; replaces a folder-only registration; a later folder registration
  replaces the image). `GetSnapshot` rejects a stored image on a non-PS2 game,
  next to an executable, or failing the path rules, and marks a registration
  unavailable when its image is gone.
- **`launcher.db` v4** (`LauncherDatabase.MigrationToVersion4Sql`), in the
  existing write transaction: `ALTER TABLE manual_game_paths ADD COLUMN
  disc_image_path`, then `launch_profiles` rebuilt as section 13 says (create
  `launch_profiles_v4`, copy every row with its method, drop, rename). A failure
  leaves the transaction uncommitted, so v3 stays unchanged; v5 and above are
  refused as before. The repositories read and write the new columns and check
  them on read.
- **App (minimum to compile, no visible change).** One message per new error
  kind (`AppStrings`, `Strings.resx`), three registration error messages, and
  `GameLaunchViewModel.IsSupported` stays false for a disc-image game until the
  phase 2 panel exists, so the existing Direct/Steam options panel is never
  shown for, or saved to, Shadow Tower Abyss.

### Tests (section 14) and negative checks

New: `Pcsx2LaunchRulesTests` (Core, 101 cases), `WindowsPcsx2LaunchPlannerTests`,
`GameLaunchServicePcsx2Tests`, `GameLaunchServicePcsx2ProcessTests` and
`DiscImageRegistrationTests` (69 together), 16 new cases in
`SqliteLaunchProfileRepositoryTests` (v3 to v4 with rows kept and defaults, a
failed migration rolls back with the file's schema and rows byte-for-byte equal,
PCSX2 round trip, tampered v4 rows) and two architecture tests
(`ThePcsx2LaunchStaysInsideTheLaunchingRules`,
`LaunchCodeNeverReadsOrChangesFileContent`). The process test copies
`Launcher.TestProbe` as `pcsx2-qt.exe`; the probe records the exact vector for
all four toggle combinations. `ProbeGame` cleanup now touches only processes
whose image is inside its own temporary folder, so a probe named like PCSX2 can
never wait for or end a real PCSX2. Existing tests changed where the old
exclusion was asserted (Shadow Tower Abyss was "not supported"; v3 was the
current version; tampered-row tests moved to a constraint-free v4 file, since a
tampered v3 row now fails the migration instead).

Negative checks (each rule mutated alone, focused tests failed, file restored
and its SHA-256 compared equal): no `--`; `.cue` allowed; the leading-`-` rule
off; the `pcsx2-qt.exe` name rule off (Core tests fail; the planner still
refuses through its final-path name check, and fails only when both are off);
arguments allowed in a PCSX2 profile; `Direct` allowed for Shadow Tower Abyss;
hard links allowed for PCSX2; the image opened with write sharing; empty images
allowed; directory/reparse check off (masked by the size check for directories
and junctions, which have size 0; fails when both are off); the final image path
not used; the `EmulatorAlreadyRunning` probe removed; the PCSX2 path before the
elevation check; the image path logged; the `Pcsx2` CHECK value removed; a failed
v4 step swallowed; the planner reading the image; the registration's image rules
off. 22 runs in total: 20 failed as expected at once; the two that passed were
the layered checks named above, which then failed with the Core test project or
when mutated together with their second layer.

Verification (repository root, sequential, no Launcher.App running, 16.9 GB
free): `tools\Assert-NoBuildTelemetry.ps1` passed; `dotnet build
UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors; `dotnet test
UniversalModLauncher.sln` **4,452 passed, 1 opt-in skip, 0 failed** (Core 727,
Catalog 1,411, Infrastructure 1,138, App 777 + 1 skip, Installers 399; baseline
4,265 + 1, so +187: 188 new cases, one Shadow Tower Abyss "not supported" case
removed).

### Deviations and decisions

- **`DiscImageInUse` added.** Section 3 has no error for an image another
  program has open for writing (the read-only hold then fails with a sharing
  violation). Reporting it as `DiscImageNotAllowed` ("a link, a directory,
  empty...") would be misleading, so it has its own kind and message.
- **`EmulatorAlreadyRunning` is a failed launch** (status Failed with the
  message), not an abandoned one like the per-game `AlreadyRunning`: the game
  itself is not running, so the reason must stay visible.
- **Access denied** on PCSX2 or the image maps to the existing `AccessDenied`,
  not to the PCSX2/image kinds.
- **PCSX2 receives the image's final path** (resolved through the held handle),
  so a junction on the way is resolved once, by the check, not again by PCSX2.
- **Folder registration of Shadow Tower Abyss still works** in phase 1 (the app
  still offers only the folder picker until phase 2; O4's old registrations
  stay valid). An image at a drive root is accepted, like a folder registration
  of a drive root today.
- **The method check in the profile rules applies to launchable games only**;
  a game without a table entry is refused by the launch policy
  (`LaunchNotSupported`) as before.
- **Validation of a chosen image at registration** reads metadata only
  (`FileInfo`: exists, not a directory or reparse point, size above zero).
- The PCSX2 program's folder may be reached through a junction; the final paths
  are checked and used (as for `steam.exe`).

### Open for later phases

(Status after phase 2: see *Implementation notes (phase 2 and q58 review
fixes)* below. Everything in the phase 2 item is done except the O9
suggestion; the phase 1 review was run as q58.)

- **Phase 2 (UI):** library "Choose disc image..." (picker filter
  `*.chd;*.iso`, CHD first, hint text), calling `RegisterManualDiscImage` through
  `GameLibrarySource`/`ILibrarySource` (not yet on the App interface); the
  LAUNCH OPTIONS panel for PCSX2 (method line, PCSX2 picker with the name
  filter, image Change..., the two toggles with help texts, the information bar,
  Save/Reset, no arguments or working directory); remove the
  `IsSupported` gate in `GameLaunchViewModel`; PCSX2 status texts
  ("Starting PCSX2...", "Running in PCSX2") and the PCSX2 quick-exit hint; the
  O9 suggestion of another PS2 game's PCSX2 path; replace the "folder
  registration only" text for Shadow Tower Abyss; headless UI tests,
  `visual-qa-loop`, then a `security-reviewer` pass on pickers and persistence.
- **Before phase 2:** the `security-reviewer` pass this ADR requires after
  phase 1 has not been run by this implementation.
- **Phase 3:** the native check of section 15, with the owner's OK per run.

## Implementation notes (phase 2 and q58 review fixes)

Implemented 2026-12-06 (queue item q59). Evidence level: **built, unit-tested,
headless UI-tested and rendered in the headless visual catalogue**. PCSX2 was
not started, no disc image of the owner was opened, and the app was not run
natively.

### q58 review fixes

- **L1, image hold after the start.** `WindowsPcsx2LaunchPlanner` opens the
  image into a separate hold that the plan carries as a *retained hold*
  (`GameLaunchPlan.TakeRetainedHold`). `GameLaunchService` keeps it after a
  successful start until PCSX2 exits, `DiscImageHoldTime` (60 s) passes, the
  exit monitor is cancelled, or the service is disposed, whichever comes first.
  A failed start releases it at once.
- **L2, one PCSX2 start at a time across launcher windows.** A named mutex
  `Local\Cryostation.Pcsx2Launch` is held from before planning until the start
  returns, so the duplicate probe and the start are one step. An abandoned
  mutex (a launcher that ended while holding it) is taken over and logged as a
  warning. If the mutex is not free within 15 s the launch fails with the new
  kind **`EmulatorLaunchInProgress`**. Cancelling while waiting starts nothing.
  The mutex is per Windows session (`Local\`).
- **L3, delta CHD parents.** Accepted and documented in sections 11 and 15. No
  code.
- **I1, drive type.** Registration refuses an image that is not on a fixed
  drive, with the new kind **`GamePathOperationError.DiscImageNotOnFixedDrive`**,
  before the file is touched. The library snapshot asks for the drive type of
  the drive root only (`DriveInfo`), and a saved image that is no longer on a
  fixed drive is reported as unavailable without checking the folder or file,
  so a network path is not touched on every snapshot.
- **I2, drive root.** The Core rule (`Pcsx2LaunchArguments.CheckExecutablePath`)
  refuses `pcsx2-qt.exe` directly in a drive root (`EmulatorNotAllowed`).
- **I3/I4, stored rows.** `GameInstallationService` treats a PS2 row that has an
  executable, and an image row whose folder is not `root_path`, as invalid data.

### Phase 2 UI (section 9)

- **Registration.** For a PS2 game the overview shows **Choose Disc Image...**
  instead of Locate (picker filter `*.chd` and `*.iso`, taken from
  `DiscImagePathRules.AllowedExtensions`). It calls `RegisterManualDiscImage`
  through `IGameLibrarySource` (a default method that refuses, implemented by
  `GameLibrarySource`; the preview source reports persistence unavailable). The
  INSTALLATION section shows the image's file name, and for an old folder-only
  registration a note that the image must still be chosen.
- **LAUNCH OPTIONS for PCSX2.** The method line, the PCSX2 program (picker
  filtered to `pcsx2-qt.exe`, checked against the Core rule when chosen; a
  refusal shows a message without the path), the image with **Change...**, the
  two toggles **Start in full screen** (off by default) and **Close PCSX2 when
  the game shuts down** (`-batch`, on by default) with help texts, the
  information bar about the owner's PCSX2 settings, and Save/Reset. Arguments
  and working directory are not offered. The choices are saved per game profile.
- **Launching.** The `IsSupported` gate is removed, so the overview's Launch
  goes through `GameLaunchService` for the PS2 game. The PCSX2 status texts
  ("Starting PCSX2...", "Running in PCSX2"), the PCSX2 quick-exit hint, and a
  disabled Launch with an explanation for each missing piece (no image, image
  unavailable, folder-only registration, no PCSX2 chosen, options loading,
  already running) are in place.
- **Errors.** Every launch error kind that can occur for PCSX2 (13 kinds,
  including `EmulatorLaunchInProgress`) and `DiscImageNotOnFixedDrive` map to
  texts in `Strings.resx` that contain no paths. A test checks each mapping.
- **Not done: O9** (suggesting another PS2 game's PCSX2 path). There is only one
  PS2 game in the table, so there is nothing to suggest yet.
- No new tokens, brushes or controls. The view uses existing components
  (InfoBar, CheckBox, the setting-row pattern, `Icon.FileText`, `Icon.Gamepad`).

### Tests and negative checks

New tests: `Pcsx2LaunchUiTests` and `VisualCatalogPcsx2Tests` (App,
`[AvaloniaFact]`/`[AvaloniaTheory]`), lock, hold and drive tests in
`GameLaunchServicePcsx2Tests`, `GameLaunchServicePcsx2ProcessTests` and
`DiscImageRegistrationTests` (Infrastructure), and drive-root cases in
`Pcsx2LaunchRulesTests` (Core). Updated: `LaunchUiTests` (every library game,
the PS2 game included, now offers launching) and `ShellUiTests` (the PS2
overview offers the image picker, not the folder picker).

Each negative check: one rule was broken, the solution built, the focused tests
were run and failed, the file was restored, and its SHA-256 matched the
original.

| Mutation | Caught |
|---|---|
| L1: service releases the image at the start | yes |
| L1: hold timer off | yes |
| L1: planner puts the image into the start hold | yes |
| L2: no launch lock | yes (3 tests) |
| L2: abandoned mutex not handled | yes |
| I1: drive rule off at registration | yes |
| I1: drive rule off in the snapshot | yes |
| I2: drive-root program allowed | yes |
| I3: PS2 row with an executable allowed | yes |
| I4: image folder not compared with root_path | yes |
| B1: `IsSupported` gate for PS2 put back | yes (every PCSX2 error test) |
| B2: image picker also offers `*.*` | yes |
| B3: PCSX2 picker offers `*.exe` | yes |
| B4: default full screen on (Core profile default) | yes (Core and App) |
| B5: default `-batch` off (Core profile default) | yes (Core and App) |

The first B4/B5 attempt changed only the view model's field initialisers and
was **not** caught: those values were overwritten by the loaded profile. The
view model now takes both values from `GameLaunchProfile.CreateDefault` in its
constructor, so the Core default is the only source, and the mutation was
re-aimed there.

Commands (run from the repo folder):
`dotnet build UniversalModLauncher.sln --no-incremental`: 0 warnings, 0 errors.
`dotnet test UniversalModLauncher.sln`: 4,650 passed, 1 opt-in skip, 0 failed
(Core 729, Catalog 1,411, Infrastructure 1,200, App 911 + 1 skip, Installers
399), against the earlier 4,551 + 1.

Visual catalogue: `CRYOSTATION_VISUAL_CATALOG=1`,
`CRYOSTATION_VISUAL_CATALOG_LABEL=adr0014-phase2`, filter
`VisualCatalogPcsx2Tests`: 41 shots in
`.claude/visual/catalog/20261206-234255-adr0014-phase2/`. They cover
unregistered, folder-only, image unavailable, no PCSX2, configured, starting,
running and quick exit at 1280, 1000 and 760 wide, and every error kind at 1280
(the two longest also at 1000 and 760). No layout problem was found (no
clipping or overlap; long file names are trimmed). Stored baselines were not
changed.

### q64 review fixes

Implemented 2026-12-07. Evidence level: **built and unit-tested**. PCSX2 was not
started, no disc image of the owner was opened, and the app was not run.

- **L-A, registration sees the final path.** `GamePathValidator.ValidateDiscImage`
  still checks the typed drive letter first, without touching the file. It then
  opens the image through `DiscImageFileProbe`. The probe uses the planner's open
  (`LaunchFileSystem.Open`, no final reparse point followed) but asks only for
  attribute access, shares everything and does not keep the handle. The file
  must be a regular, non-empty disk file. Its final path from
  `GetFinalPathNameByHandle` must be a drive-letter path (otherwise
  `DiscImageNotOnFixedDrive`), must pass the canonical-path and image rules
  (otherwise `InvalidDiscImage`), and must be on a fixed drive (otherwise
  `DiscImageNotOnFixedDrive`). This refuses a folder link to a network share or
  to another drive that is not fixed. It also refuses a volume mounted in a
  folder whenever `GetFinalPathNameByHandle` gives that volume no drive-letter
  path. The library snapshot is unchanged: it opens no handle and checks only the
  typed drive letter. The probe is injectable; tests use fakes that return no
  final path or a final path on another drive.
- **L-B, failure after the start.** In `StartInPcsx2`, a failure after
  `_processLauncher.Start` has returned (taking the image hold, releasing the
  plan's start-time handles or the launch lock) now releases the image hold and
  the process handle at once. It logs the exception type and HRESULT only and
  reports `StartFailed`. PCSX2 is not stopped, and the running check refuses a
  second one.
- **T1.** A process test shows that while the image is held, its folder cannot
  be moved (`Directory.Move` fails), and that it can be moved after PCSX2 exits.
- **N1, drive root.** An image directly in a drive root is refused at
  registration, before the file is touched, with the new kind
  **`GamePathOperationError.DiscImageInDriveRoot`**. It maps to a path-free text
  in `Strings.resx`. A stored image row whose image is directly in a drive root
  is invalid data in the snapshot, like the q58 I3/I4 rows. The planner does not
  enforce this rule; it applies to the library's root path only.
- **N2.** Documented in section 11 (launch lock squatting, denial of service
  only).

| Mutation | Caught |
|---|---|
| L-A: final path's drive not checked (typed drive checked again) | yes (4 tests) |
| L-A: missing final path accepted (typed path used) | yes |
| L-A: final path rules off | yes (5 tests) |
| L-A: probe bypassed (`FileInfo` metadata only) | yes (11 tests) |
| L-B: no cleanup after a post-start failure | yes |
| T1: image hold released at the start | yes (4 tests, T1 included) |
| N1: registration rule off | yes (2 tests) |
| N1: snapshot rule off | yes (2 tests) |
| N1: UI mapping removed | yes |

In each negative check, the file was restored and its SHA-256 matched the
original. `dotnet build UniversalModLauncher.sln --no-incremental`: 0 warnings,
0 errors. `dotnet test UniversalModLauncher.sln`: 4,688 passed, 1 opt-in skip,
0 failed (Core 729, Catalog 1,411, Infrastructure 1,225, App 924 + 1 skip,
Installers 399), against the earlier 4,664 + 1.

### q69 review fixes

Implemented 2026-12-07. Evidence level: **built and unit-tested**. PCSX2 was not
started, no disc image of the owner was opened, the app was not run, and no
volume was mounted.

- **Low 1, volume mounted into a folder.** A removable, virtual or
  network-backed volume can be mounted into a folder of a fixed drive (for
  example `C:\Mounts\USB`) without a letter of its own; its final path still
  starts with `C:\`, so asking the drive letter's type was not enough. The new
  Infrastructure helper `FixedVolumeRule` asks `GetVolumePathNameW` for the
  final path's mount point. The drive letter must be fixed in every case; when
  the mount point is longer than `X:\`, `GetVolumeNameForVolumeMountPointW`
  resolves it to the volume GUID path and `GetDriveTypeW` on that path must
  report a fixed drive. Anything that cannot be resolved is refused. The
  64-bit volume serial of `FILE_ID_INFO` is not compared with the 32-bit one.
  Both the PCSX2 planner (image: `DiscImageNotAllowed`) and the registration
  (`DiscImageNotOnFixedDrive`) use the helper on the final path. The planner
  also applies it to the final path of `pcsx2-qt.exe` (`EmulatorNotAllowed`);
  its folder and working directory are the program's own folder, so they lie on
  the same volume. The shared start check `OpenExecutable` used for game
  executables (ADR 0007) and `steam.exe` (ADR 0012) is unchanged: changing it
  would change accepted rules for every game, which this review did not ask
  for. The Windows queries are injectable (`IVolumeQueries`); the typed-path
  pre-check and the library snapshot still ask only the drive letter and open
  nothing.
- **Low 2, image check off the UI thread.** `GameViewModel.RegisterManualDiscImageAsync`
  runs the library registration (which opens the image by handle) with
  `Task.Run` and applies the result on the UI thread. While it runs,
  `IsCheckingDiscImage` is true, every registration button (Choose Disc
  Image..., Change..., Remove, Select Executable) is disabled with the path-free
  explanation `DiscImageChecking` as tooltip and help text, and a caption shows
  the same text in the INSTALLATION section. A second choice during the check
  is not started. An unexpected failure logs the exception type only and shows
  the persistence error.
- **Info, failure after a direct or Steam start.** The direct start now follows
  the PCSX2 pattern: a failure after `Start` has returned (releasing the plan's
  handles) releases the process handle, logs the exception type and HRESULT
  only, and reports `StartFailed`. Through Steam, the same applies to the
  client's handle, and the snapshot of instances that ran before (with their
  handles) is released too; the client's handle is released first. Neither the
  game nor Steam is stopped.
- **L-B extra case.** Taking the retained image hold goes through an internal
  seam (`GameLaunchService.TakeRetainedHold`, always `plan.TakeRetainedHold`
  in the app). A test makes it throw: the hold, still in the plan, is released
  with the plan, the process handle is released, the launch reports
  `StartFailed`, and the launch lock is free again.

Not verified: how `GetFinalPathNameByHandle` reports a file on a volume that is
mounted only into a folder (whether it gives the `C:\Mounts\...` path or a
volume GUID path, which the probe already refuses). No real mount was tested;
an admin-only VHD test was not run. The unit tests script both answers.
Since the q71 fixes this question no longer matters for safety: the volume is
read from the open handle as a volume GUID path, whatever drive-letter form the
final path takes (see "q71 review fixes").

| Mutation | Caught |
|---|---|
| Low 1: mounted volume's type not asked (rule) | yes (24 tests) |
| Low 1: planner image checks the drive letter only | yes (5 tests) |
| Low 1: planner program volume check removed | yes (4 tests) |
| Low 1: registration checks the final drive letter only | yes (5 tests) |
| Low 2: check runs on the UI thread | yes |
| Low 2: busy state does not disable the buttons | yes |
| Info: direct start keeps the process handle after a post-start failure | yes |
| Info: Steam start keeps the client handle after a post-start failure | yes |
| Info: Steam start keeps the snapshot after a post-start failure | yes |
| L-B: cleanup only when the hold was taken | yes (the new test only) |

In each negative check, the solution built, the focused tests failed, the file
was restored and its SHA-256 matched the original. The launching architecture
test's list of reviewed native functions now includes the two read-only volume
queries `GetVolumePathNameW` and `GetVolumeNameForVolumeMountPointW`.

`dotnet build UniversalModLauncher.sln --no-incremental`: 0 warnings, 0 errors.
`dotnet test UniversalModLauncher.sln`: 4,760 passed, 1 opt-in skip, 0 failed
(Core 729, Catalog 1,411, Infrastructure 1,272, App 949 + 1 skip, Installers
399), against the earlier 4,711 + 1.

### q71 review fixes

Implemented 2026-12-07. Evidence level: **built and unit-tested**. PCSX2 was not
started, no disc image of the owner was opened, the app was not run, and no
volume was mounted.

- **Low 1, volume read from the held handle.** The q69 rule asked
  `GetVolumePathNameW` and `GetVolumeNameForVolumeMountPointW` for the final
  path after the file had been opened, so an administrator remounting a volume
  between the open and the question could change the answer. `FixedVolumeRule`
  now takes the open handle: `GetFinalPathNameByHandleW` with `VOLUME_NAME_GUID`
  gives the file's path on its volume GUID path, the `\\?\Volume{GUID}\` root
  is cut off (strict shape: 36-character GUID, closing brace, separator) and
  `GetDriveTypeW` on that root must report `DRIVE_FIXED`. The drive letter of
  the drive-letter final path must still be fixed as well. Anything that cannot
  be read or has another shape is refused. The PCSX2 planner applies it to the
  held image handle (`DiscImageNotAllowed`) and to the held `pcsx2-qt.exe`
  handle (`EmulatorNotAllowed`; the shared `OpenExecutable` got an overload
  that also returns the handle, its checks are unchanged). The registration's
  `DiscImageFileProbe` asks the rule while its handle is still open and reports
  the answer in `DiscImageProbeResult.IsOnFixedVolume`; `GamePathValidator`
  refuses with `DiscImageNotOnFixedDrive` when it is false. The typed
  drive-letter pre-check before the open is unchanged. `GetVolumePathNameW`
  and `GetVolumeNameForVolumeMountPointW` are no longer used: their imports and
  their entries in the launching architecture test's list of reviewed native
  functions were removed. The queries stay injectable (`IVolumeQueries`); a
  real-system test runs the rule on a file of the test build on the
  repository's drive.
- **Low 2, saved change with a failing reload.** In `GameLibrarySource`, a
  registration change that the service reports as saved stays successful when
  the following `GetSnapshot()` throws: the reload has its own `try`/`catch`,
  logs the exception type only, and keeps the previous snapshot until the next
  successful reload. Before, the exception reached the view model, which showed
  `PersistenceUnavailable` for an image that was saved. The same applies to the
  directory, executable and removal changes, which shared the pattern.
- **Info.** `GameLibrarySource._snapshot` is published and read with
  `Volatile.Write`/`Volatile.Read`, because the disc image registration runs off
  the UI thread.
- **Accepted limit: what "fixed" means.** The rule trusts the drive type
  Windows reports. External USB hard disks and attached VHD/VHDX files usually
  report `DRIVE_FIXED`, so an image or PCSX2 on them is accepted. The rule keeps
  out network shares, removable media, optical drives and RAM disks, not every
  volume that can be detached.

| Mutation | Caught |
|---|---|
| Low 1: rule does not ask the handle's volume | yes (32 tests) |
| Low 1: planner image volume check removed | yes (5 tests) |
| Low 1: planner program volume check removed | yes (4 tests) |
| Low 1: probe does not ask the handle's volume | yes (10 tests) |
| Low 1: validator ignores the probe's volume answer | yes (9 tests) |
| Low 2: reload not isolated from the saved change | yes (4 tests) |

In each negative check, the solution built, the focused tests failed, the file
was restored and its SHA-256 matched the original. The `Volatile` change has no
negative check: a missing barrier cannot be shown reliably by a test.

`dotnet build UniversalModLauncher.sln --no-incremental`: 0 warnings, 0 errors.
`dotnet test UniversalModLauncher.sln`: 4,903 passed, 1 opt-in skip, 0 failed
(Core 729, Catalog 1,497, Infrastructure 1,316, App 953 + 1 skip, Installers
408), against the earlier 4,897 + 1.

### Open

- **Security review** of the phase 2 pickers and persistence and of the q58
  fixes (section 11 requires a pass after phase 2).
- **Phase 3** (section 15), with the owner's OK per run: a native PCSX2 start;
  whether PCSX2 opens the image while Cryostation holds it with read sharing;
  `-batch` behaviour; the duplicate refusal; whether the owner's image is a
  delta CHD (L3).
- O9 once a second PS2 game exists.

### q75 hardening (2026-12-07, from the q74 review's info notes)

- **Bounded final path query.** The `GetFinalPathNameByHandleW` buffer loop is now one
  shared helper, `FinalPathQuery.Read`. It is used for the handle's volume GUID path
  (`FixedVolumeRule`), the drive-letter final path (`LaunchFileSystem.GetFinalPath`,
  used by the launch planners and the disc image probe), and the diagnostics source
  files. The loop stops after 3 passes (`MaxPasses`), so a path that keeps growing
  between calls (a rename race) can't keep it running. No answer means "cannot be
  resolved", and every caller refuses.
- **Critical log for unreadable registrations.** When reloading the library after a
  saved change fails with `InvalidDataException`, `GameLibrarySource` logs it as
  `Critical`: the saved registrations themselves can't be read back, and the next start
  will hit the same problem. Other reload failures stay `Error`. Only the exception
  type is logged, as before.
- **Accepted residual: both drive-type questions name the volume** (corrected after
  the q104 review). The rule asks `GetDriveTypeW` for the drive letter of the final
  path, and for the `\\?\Volume{GUID}\` root whose GUID comes from the held handle.
  Both are names, resolved through the user's DOS device namespace. Code running as
  the same user could redirect either one with `DefineDosDevice` (the GUID name
  included, so it could point at a fixed volume), and a file on removable media
  would then pass. This was inferred and not tested. Code with that much access can
  already change the launcher's data directly, so this is accepted. A purely
  handle-based check (`IOCTL_STORAGE_QUERY_PROPERTY` on the volume for
  `RemovableMedia`/`BusType`) would remove it and is not planned.
- **Logging wiring.** `AppComposition` calls `AddLauncherLogging`, which calls
  `AddLogging()`. That registers `ILogger<>`, so the container passes a real logger to
  `GameLibrarySource` and its optional `ILogger<GameLibrarySource>` parameter (checked
  by reading the code).

## Phase 3 result (native check, 2026-12-07, owner OK per run)

Script `tools/uia/Check-P3-Pcsx2Launch.ps1` (UI Automation; file pickers driven by window
messages to Cryostation's own dialog through `Select-CryoFileInPicker`; no cursor or simulated
input). PCSX2 2.8.2, translated Shadow Tower Abyss CHD, fullscreen off, batch on.

- **Run 1 (isolated Cryostation profile, evidence `.claude/visual/native/p3-20261207-072623/`):**
  registration by image and the PCSX2 path accepted; command line `pcsx2-qt.exe -batch -- <image>`
  (no `-datapath`, no `-fullscreen`, parent = launcher); status Starting, Running, Exited; Launch
  disabled with "The game is already running in PCSX2." while PCSX2 ran; no paths in the log.
  PCSX2 showed its first-run setup wizard, because a child process inherits the isolated user
  folders, so it created a fresh data folder there and never used the owner's settings. No boot.
- **Run 2 (owner's real Cryostation profile with backup and SHA-256-verified restore, evidence
  `.claude/visual/native/p3-20261207-073124/`):** same arguments; the game **booted** and played
  its intro movie with the English fan-translation subtitles (lead reviewed the 30 s screenshot);
  the window was moved to the test monitor; the duplicate launch was refused; closing the window
  gave PCSX2's "Confirm Shutdown" (Save State For Resume unticked), Yes shut the VM down and PCSX2
  exited by itself within about 8 s (`-batch`), not killed. Cryostation's launcher data was restored
  (15 of 15 files equal by SHA-256).
- **Run 3 (2026-12-07 12:25, owner OK, real profile with backup, `p3-20261207-122526-exited-rdp`):**
  the first run on the Remote Desktop fallback screen (owner decision 2026-12-07). The status went
  Stopped, then Starting PCSX2 (+0.015 s), then Running in PCSX2 (+0.29 s), then **Exited (code 0)**
  (+41.6 s). PCSX2 used Direct3D 12 over RDP at 60 FPS, and its render window showed the intro
  movie with the English subtitle. The arguments were again exactly `-batch -- <image>`, and Launch
  was disabled while PCSX2 ran. CloseMainWindow led to "Confirm Shutdown" with Save State for
  Resume off; Yes was invoked through UIA, and PCSX2 exited 0.9 s later without being killed.
  After the exit, Launch was enabled again with no error bar. The launcher data was restored
  (15 of 15 files equal by SHA-256), and no paths appeared in the logs.
  The script's one failure was its own check: after Forget Path it waited for the badge to read
  "Not configured", but a finished run keeps "Exited (code 0)" by design (`RunStatusText`; "Not
  configured" applies only to Stopped). Screenshot 08 shows the registration removed (Disc image
  "Not chosen", Launch disabled, no Forget Path button). The check now accepts that state; the fix
  only parses so far and has not been run.
- **Not observed:** whether the CHD is a delta CHD (no other `.chd` sits next to it); whether PCSX2
  changed its own files (not inspected, by rule).

Evidence level: native Windows interaction and a real PCSX2 boot of the owner's image. Not owner
acceptance.
