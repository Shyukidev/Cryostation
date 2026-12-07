# ADR 0012: Launch through Steam

Status: proposed design note, phase 1 implemented and headless-verified on
2026-11-28 (owner-approved feature UML-F5); the lead's security review of the
same day (no critical, high or medium findings) is addressed in *Security review
fixes* below. Open owner decisions O1 to O7 below;
each is implemented with the recommended option, so changing one is a small,
local change. Not verified with a real Steam client: no Steam client, game or
launcher window was started for this work.

## Context

The owner approved "Launch through Steam" on 2026-11-28 in the lead's roadmap
round (with "Verify and repair" and "Named profiles", to be built one after the
other with a security review after each). ADR 0007 deliberately left Steam
launching out: launching starts the user's selected executable directly with
`ProcessStartInfo.ArgumentList`, no shell, no verb, and refuses to run elevated.
ADR 0007 also says "a future Steam or emulator adapter needs its own approval and
design". This note is that design.

Why a player wants it: a Steam game started through Steam gets the Steam overlay,
achievements, cloud saves and Steam Input, and some games refuse to run, or run
without those features, when they are started directly.

Constraints that stay in force:

- Launching never references installers, mods, catalog launch hints or packages
  (`LaunchingArchitectureTests`), and never stops or controls a game.
- A catalog or package never supplies an executable, an argument, an app ID or
  how a game is detected.
- Steam discovery is read-only; Cryostation never writes Steam's files, its
  configuration or its registry values.
- Shadow Tower Abyss is never launched through Steam. (Originally: "not
  launched at all; no emulator is started". Since
  [ADR 0014](0014-launch-ps2-games-through-pcsx2.md), accepted 2026-12-06, it is
  started through PCSX2, its only allowed method.)

## Decision

### 1. What "through Steam" means for each game

| Game | Steam app ID | Through Steam |
|---|---|---|
| Inscryption | 1092790 | offered when the registered installation is the one Steam discovery found |
| Skul: The Hero Slayer | 1147560 | as Inscryption |
| Shadow Tower Abyss | none | never through Steam; started through PCSX2 ([ADR 0014](0014-launch-ps2-games-through-pcsx2.md)) |
| CloverPit (prerequisite only) | 3314790 | never: it is not a library game |

- **A per-game setting**, stored with the launch options: *Start the game
  directly* (default, unchanged behaviour) or *Start through Steam*. It is the
  same panel, the same Save and Reset (`LaunchMethod` in `GameLaunchProfile`).
- **Only for the Steam installation.** Steam can start only the installation it
  manages. A folder the user registered by hand (for example the isolated copies
  in `E:\CryostationTestGames`) is not what Steam would start: mods installed into
  that folder would not be loaded, and the game Steam starts would be another
  folder. So the option is disabled for a manual registration, with that reason,
  and a launch with a stored Steam setting on a manual registration is refused
  with the same reason (`SteamLaunchNeedsSteamInstallation`). (Owner decision O2.)
- **How:** `steam.exe -applaunch <appid> [arguments]`, started like a game:
  `ProcessStartInfo` with `UseShellExecute = false`, `ArgumentList`, no verb, no
  shell. The `steam://rungameid/<appid>` URL is **not** used: a URL can only be
  opened through shell execution, which hands it to whatever program is
  registered for the scheme; that is the shell execution of a string this design
  avoids, and the launch IL tests forbid it.
- **Mod loaders and Doorstop arguments.** The BepInEx 5 loader that Cryostation
  installs uses Unity Doorstop through `winhttp.dll` and `doorstop_config.ini` in
  the game folder (ADR 0006, C4). Doorstop needs **no command-line argument**: it
  loads whenever the game's executable starts from that folder, whoever starts
  it. So nothing loader-specific is passed through Steam, and no catalog or mod
  can add an argument. If a future loader needed arguments, they would be a
  launcher-owned constant per loader, reviewed like the app IDs, never data.
- **Games without Steam:** a manual registration, and any game without an app ID
  in `SteamApps`, keep the direct launch only.

### 2. Finding Steam and the app ID

- **App IDs** are compile-time constants in Core (`Launcher.Core.SteamApps`),
  shared with Steam discovery, which already used the same two numbers. They are
  checked as `^[1-9][0-9]{0,9}$` before use. No catalog, package, mod or stored
  value supplies one.
- **steam.exe** is found with the existing read-only `ISteamRootLocator`, in
  this order: the machine-wide `HKLM\Software\Valve\Steam\InstallPath` (32-bit,
  then 64-bit view; written by Steam's installer, not changeable by a standard
  user), then the per-user `HKCU\Software\Valve\Steam\SteamPath` (changeable by
  any program of the user). The candidate is `<root>\steam.exe`, validated by
  handle immediately before the start like a game executable in ADR 0007:
  canonical local `X:\` path; opened without following a final reparse point;
  a regular file on a fixed drive with **exactly one hard link** (stricter than
  for game executables, which keep ADR 0007's rule because a hard link inside the
  game folder is no way out of it and some tools create them); its final path
  ends in `\steam.exe` directly in the Steam root's final path; held with
  read-only sharing until the process has started. The first root that passes is
  used. When none passes, the error says why: `SteamBusy` when a `steam.exe` is in
  use without read sharing (Steam updating itself; try again),
  `SteamClientNotAllowed` when one exists but fails a check (link, second hard
  link, not on a fixed drive, outside its folder, a folder that is not a
  canonical local path), and `SteamNotFound` only when no candidate has one.
  Nothing is written: not Steam's files, not its configuration, not the
  registry. The publisher signature of `steam.exe` is not checked (owner
  decision O7).

### 3. Arguments: an allow-list

The user's launch arguments of the game are passed after `-applaunch <appid>`.
Steam re-parses its own command line and forwards the rest to the game in a way
that was not verified here, so only arguments that mean the same thing however
they are re-quoted are allowed (owner decision O4):

- at most 16 arguments, each 1 to 256 characters;
- only ASCII letters and digits and `- _ . , : = + / \ @ # %`; no space, tab,
  quote, `&`, `|`, `^`, `<`, `>`, `;`, `(`, `)`, `!`, `$`, `` ` ``, `'`, `"` or any
  other character;
- not `-applaunch` and not starting with `steam:` (any case).

The characters are an allow-list; the argument names are not and cannot be, because
every game defines its own switches (`-screen-width`, `+map` and so on). Only the two
known Steam instructions above are refused by name, so a Steam client switch (for
example `-silent`) after `-applaunch <appid>` is not refused; whether Steam still reads
such a switch there was not verified. This is accepted because the arguments are the
user's own: profiles are not imported or shared. If profiles ever become shareable,
also refuse Steam client switch names and a leading `+` (security review 2026-12-07,
L12).

A profile with the Steam setting is checked against this list when it is saved
and again before every launch (`InvalidSteamArguments`). The working-directory
setting does not apply (Steam starts the game in its own folder): it is disabled
while the Steam setting is on, kept for the direct launch, and never passed.

### 4. When Steam is not running

Starting `steam.exe -applaunch` when Steam is not running starts Steam, which then
starts the game, after a sign-in or an update if Steam needs one. Recommended and
implemented (owner decision O1): start it anyway, and say so while waiting: the
status reads "Starting through Steam…" and an information bar explains that
Steam starts the game and may first ask to sign in or update. Whether Steam was
running is not needed for that text, so the launcher does not probe it.

### 5. Launch state when Steam owns the process

`steam.exe` hands the request to the running Steam client and exits; the game
process is Steam's child, not Cryostation's.

- After `steam.exe` has started, its process handle is released at once; it is
  never waited for and never controlled.
- Before `steam.exe` is started, the processes of the game's executable that
  already run (possible only when several instances are allowed) are noted, and
  their handles are kept for the whole watch, so their process IDs cannot be
  reused; none of them is ever taken for the new game.
- The status is **Starting** while the launcher watches, for at most 120 s
  (owner decision O6), for a live process whose image is the game's executable
  in the registered folder and that was not noted before: the same match as the
  duplicate check (image path, or file identity when the paths differ in form;
  the identity is read only for a canonical local path on a fixed drive, never
  for a UNC or device path a process reports). It is found by opening the
  candidate process with `PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE`,
  reading its image path **through that handle** and keeping that handle, so a
  reused process ID cannot be mistaken for the game.
- Found: the status is **Running**, observed through the kept handle until the
  process ends; then **Exited** with an unknown code (the exit code of a process
  Cryostation did not start is not read; no new native function). The
  quick-exit hint is not shown for it.
- Not found in time: the new status **Handed to Steam**, with an information bar:
  Cryostation handed the start to Steam but did not see the game start; if it
  runs, Steam started it and Cryostation does not track it.
- While the launcher watches, a second launch of the game is refused as "launch
  in progress"; disposing the service (closing the window) ends the watch and
  never affects the game.

### 6. Interaction with the change gate

Launch is disabled (App view-model state only, as in ADR 0011) while any of
these runs, whichever launch method is set (owner decision O5):

- a profile switch of the game, in this or another window (existing);
- a repair of a mod of the game in this window (`GameChangeGate.BeginRepair` now
  names the game) or in another window (the running repair holds its note;
  `IRepairRecordStore.IsRunningElsewhere` probes it read-only, at most every
  500 ms, and a probe that fails counts as running);
- "Remove all mods" in this window (it touches every game).

Each has its own reason text. In the other direction, a repair is not offered or
confirmed while the launcher's own status shows the game starting or running, as
for a profile switch. **Remaining limit:** "Remove all mods" in another window is
not probed (it holds no note or lock file another window can see), so Launch in
this window is not disabled during it; the uninstalls refuse files in use and
roll back, so a game started meanwhile can only make that run stop. The installers still refuse files in use, so a
game started by other means during a change is handled by the steps' own
rollback.

### 7. Security

- No arbitrary arguments from the catalog: none exist; the allow-list of
  section 3 applies to the user's own arguments.
- No shell execution of an untrusted string: no URL, no `UseShellExecute`, no
  verb, no command string; `steam.exe` is validated by handle like a game
  executable; the app ID is a validated launcher constant.
- Refused when the launcher itself is elevated (unchanged; otherwise Steam could
  be started elevated).
- Read-only Steam discovery; nothing is written to Steam's folders, files or
  registry.
- The process watch only opens processes with query-limited and synchronize
  rights; it never terminates, injects into or signals a process. The reviewed
  native-function list of the launch code is unchanged.
- Logs: game ID, launch method, outcome and error kind only; never a path, an
  argument, the Steam root or a process ID.
- A tampered `launcher.db` can set the method to Steam and store arguments; both
  are checked on every read and before every launch, and the method only selects
  between two launcher-owned programs.
- Environment: `steam.exe` is started with the same scrubbed environment as a
  direct launch (no `DOORSTOP_*`, `DOTNET_STARTUP_HOOKS`, `DOTNET_ADDITIONAL_DEPS`,
  `DOTNET_SHARED_STORE`, `DOTNET_ROOT*`, profiler or `MONO_*` variables; see
  INSTALLATION_SECURITY.md, *Game launching*). Steam started this way passes it on
  to the game. When Steam already runs, see *Consequences and limits*.

### 8. Storage

`launcher.db` schema **v3**: `launch_profiles.launch_method TEXT NOT NULL
DEFAULT 'Direct' CHECK (launch_method IN ('Direct', 'Steam'))`, added by an
additive migration of the shared `LauncherDatabase` initializer. A v2 database
is migrated in place; existing profiles keep the direct launch. Consequence: a
launcher build from before this change refuses the v3 database as "created by a
newer version" (the existing rule). No released build exists, so no user can be
affected yet; recorded for the release notes.

## Open owner decisions (implemented with the recommendation)

| | Question | Recommendation (implemented) | Alternative |
|---|---|---|---|
| O1 | Steam not running | start it through `steam.exe -applaunch` and say so while waiting | refuse and ask the user to start Steam first |
| O2 | Manual registrations, test copies | not offered; Steam would start another folder | offer it anyway with a warning |
| O3 | Default method | direct, for every game | through Steam for Steam installations |
| O4 | Arguments | strict allow-list (section 3) | pass every argument the profile rules allow |
| O5 | Launch during a change | blocked during a switch, a repair and "Remove all mods" | only during a switch (before this change) |
| O6 | Watch for the game | 120 s, then "Handed to Steam" | longer, or no watch (status "handed to Steam" at once) |
| O7 | Check the publisher signature of `steam.exe` ("Valve Corp.") with `WinVerifyTrust` before starting it | not now: the HKLM-first folder, the handle checks and the single-link rule already refuse the cheap substitutions; a signature check adds a native trust API, certificate and revocation handling and offline behaviour to the reviewed launch code, and a user who can replace `steam.exe` in Steam's folder can already replace what Steam itself starts. Revisit before a public release | check it, and refuse an unsigned or differently signed client |

**Owner decisions (2026-12-06, asked as multiple choice by the lead): all seven accepted as
implemented.** O1 start Steam with `-applaunch` and say so; O2 not offered for manual
registrations and test copies; O3 direct launch is the default for every game; O4 strict
allow-list; O5 Launch blocked during any operation on the game and while an interrupted change is
recorded (the UML-F6 behaviour, ADR 0013 item 32, which supersedes the narrower row above); O6 a
120 s watch, then "Handed to Steam"; O7 no publisher-signature check now, but it is a required
item before any public release (added to the release goals).

## Consequences and limits

- Verified only against fakes and temporary files; no Steam client was started.
  Unverified: how Steam forwards the arguments after `-applaunch`; whether it
  asks to confirm a launch with arguments; how long a cold Steam start takes;
  Steam's behaviour when another account is signed in or Steam is offline.
- A game that Steam starts through a launcher process with another executable
  name is not seen; it ends as "Handed to Steam".
- The watch matches the registered executable; an alias with another name is not
  seen (the limit of ADR 0007's duplicate check).
- The test copies cannot be started through Steam by design (O2), so a real-game
  check needs the Steam installation itself, which Cryostation never modifies.
- Real-Steam check items (not defects, to observe in the owner-authorised run):
  which client process remains after `-applaunch` (the started `steam.exe` hands
  over to the running client and exits, or becomes the client when none ran);
  whether Steam asks to confirm launch arguments; whether arguments arrive at the
  game unchanged; how long a cold start takes; and that launch options set
  inside Steam are added by Steam and stay invisible to Cryostation.
- The environment scrub does not reach a game Steam starts when Steam was
  already running (fix-round review L3): the started `steam.exe` hands the
  request to the running client, and the game inherits that client's
  environment, set when the user or Windows started Steam. Cryostation neither
  restarts nor inspects Steam to change that. The exposure is same-user only:
  whoever can set Steam's environment can already change the game folder or the
  launch options inside Steam. Only when Steam is not running does the scrubbed
  environment of the client Cryostation starts reach the game.

## Security review fixes (2026-11-28)

The lead's review found no critical, high or medium issue. Fixed:

- **L1** The watch could attach to an instance that already ran: the running
  instances are now noted (handles kept) before the start and skipped
  (`IGameProcessWatcher.SnapshotRunning`, `GameLaunchService.StartThroughSteam`).
- **L2** HKLM before HKCU; a `steam.exe` with a second hard link is refused (Steam
  client only); publisher check recorded as O7.
- **L3** Launch waits for a repair of the game in another window; no repair while
  the game starts or runs; the cross-window "Remove all mods" limit is recorded
  in section 6.
- **I3** The identity fallback of the process match reads only canonical local
  paths on fixed drives.
- **I4** The option's help says the mods load when Steam starts the game from
  this folder and that launch options set inside Steam are not visible here.
- **I5** `SteamBusy` and `SteamClientNotAllowed` next to `SteamNotFound`.
- I1 and I2 concern the repair notes (`docs/INSTALLATION_SECURITY.md` > *Repair
  note*).

## Verification

See `../../PROJECT_STATE.md` > *Launch through Steam* and
`.claude/autodev/STATE.md` > *UML-F5 phase 1*.
