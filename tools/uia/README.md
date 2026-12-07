# Native UI Automation driver (tools/uia)

`CryoUia.psm1` drives the real Cryostation window (`Launcher.App.exe`) through Windows UI
Automation so that native runtime checks can be scripted and repeated. `Probe-Fixtures.ps1` is a
safe, read-only probe that proves the driver works in development-fixture mode.

Evidence level: **native Windows interaction**. It does not replace the headless UI tests, and a
passing probe accepts no milestone.

## Requirements

- Windows PowerShell 5.1 (`powershell.exe`); uses the .NET Framework `UIAutomationClient`,
  `UIAutomationTypes` and `System.Drawing` assemblies. No package or global tool is installed.
- An existing build of `src\Launcher.App` (`bin\Debug\net10.0` by default). The probe does not
  build.
- At least 6 GB of free physical memory (checked before every run).
- The owner's test monitor (Philips PHL 346B1C) connected, or an allowed fallback that
  `Move-GameWindowToMonitor.ps1 -Query` reports (owner decision 2026-12-07: a listed virtual display,
  else the Remote Desktop screen in an RDP session). `Start-CryoLauncher` opens the window
  directly on it with `--test-window-position X,Y` (physical pixels, from
  `.claude\scripts\Move-GameWindowToMonitor.ps1 -Query` plus a 24 px margin) and **without
  activation**, then confirms the placement with the same helper. Without the monitor it refuses
  to start (owner rule: never test on another screen).

## No focus or input taken from the owner

The owner may be playing on the main monitor while a check runs. The driver therefore never
moves the cursor, never uses `SendInput`/`SendKeys`, never calls `SetFocus` or
`SetForegroundWindow`: it acts only through UI Automation patterns (Invoke, Toggle, Value,
SelectionItem, ScrollItem) and, for the common folder picker, `WM_SETTEXT`/`BM_CLICK` window
messages to the launcher's own process. The launcher window opens without activation
(`ShowActivated = false`), at the right side of the test monitor (`-Placement Right`, default;
game test windows tile from the left), and the placement is confirmed read-only.

Measured 2026-12-05 (20 ms foreground sampler, `Launcher.App` test-window mode): opening the
window, reading, scrolling and screenshots never take the foreground, but every UIA **Invoke** or
**SelectionItem.Select** makes Windows activate the window (the activation arrives through the
app's message loop, not from Avalonia or app code; `WS_EX_NOACTIVATE` and a disabled window do
not prevent it; the driver is not allowed to hand the foreground back). The app's test-window
mode therefore has `TestWindowFocusGuard`: it remembers the last foreground window of another
process and hands the foreground back as soon as the window is activated. With the guard the
sampler saw the launcher in the foreground in 0 samples for Invoke and Select (blip < 20 ms).
Check A2 (two full runs, same day) still saw short blips of about 30 to 50 ms, one of them when
a window opened in every session, and the native folder picker once held the foreground for
about 560 ms; the foreground always went straight back and the cursor never moved. So the guard
reduces focus loss to blips; it does not prevent it.
Known limits: a game started for a launch check (for example Skul via
Steam) activates its own window when it starts, and a modal system dialog (the folder picker)
may hold the foreground briefly; both appear on the test monitor.

## Probe

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\uia\Probe-Fixtures.ps1
# options: -ScratchRoot <folder> -Configuration Debug|Release -GameTitle Inscryption -KeepAppCopy
```

It:

1. checks free memory (>= 6 GB);
2. copies the build output into `<ScratchRoot>\run-<timestamp>\app` (a running launcher would
   otherwise lock the files a build replaces) and checks that `Launcher.App.dll` did not change
   during the copy;
3. starts the copy with `--dev-fixture-catalog catalog\fixtures\development` and
   `--dev-installed-state ...\installed-state.json` in the isolated profile
   `<ScratchRoot>\run-<timestamp>\profile`;
4. selects the game in `GameShortcutList` (or, if the list has no item with that title, invokes the
   `LibraryGrid` tile; the output says which);
5. writes the UIA tree to `out\uia-tree.txt`, checks the expected AutomationIds with their
   control types and patterns, and saves `out\overview.png`;
6. closes only the process it started, checks the real launcher data folder is unchanged, and
   deletes the app copy (unless `-KeepAppCopy`).

Exit code: 0 all required checks passed, 1 a check failed, 2 the probe could not run. IDs that
appear only in states the probe does not create (verify result, repair, interrupted-repair notice)
are reported as `ABSENT` with the condition, not as failures; when present, their type and
patterns are checked.

The probe invokes no action: no Launch, Verify, Repair, Install, Save or Steam option. In fixture
mode game-changing actions are disabled anyway.

## Check A: interrupted repair (real profile, test copy)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\uia\Check-A-InterruptedRepair.ps1 `
  -ScratchRoot <folder> -SnapshotManifest "D:\General Files\Claude Backups\Cryostation-TestGames\snapshots\<id>\manifest.tsv"
# options: -KillPoint Install (default; first file created by the repair's install) | Uninstall
```

The queued check A from `.claude\autodev\STATE.md`, owner-authorised for the copies in
`E:\CryostationTestGames` only. Take a `Cryostation-TestGames` snapshot first and pass its manifest.
It backs up the real data folder, uses the signed catalog URL, refuses every game-changing click
unless the overview Location is the test copy, kills only its own launcher PID (file-watcher
trigger), checks the notice / Verify / note removal after the restart, returns the copy to its
earlier state through the UI and compares it with the manifest. Only then does it restore the
real data folder and verify it by SHA-256. If the copy is not clean, it leaves the live data in
place, because its ownership records are needed to clean the copy through the UI, and exits 2.
Never starts a game or Steam. Exit 0 = every check passed (first passing run 2026-12-05 11:42).

## Check A2: interrupted one-transaction repair and "Recover now" (isolated profile, test copy)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\uia\Check-A2-RecoverNow.ps1 `
  -ScratchRoot <folder> -SnapshotManifest "D:\General Files\Claude Backups\Cryostation-TestGames\snapshots\<id>\manifest.tsv" `
  [-FocusSampler <sampler.ps1> -SamplerSeconds 60] [-KillPoint Install|Uninstall] [-UseRealProfile]
```

The phase 2 flow of ADR 0013 (UML-F6): the repair is one batch transaction. Same safety checks as
check A (Location check before every game-changing click, own PID only, file-watcher kill, snapshot
comparison), but by default in an **isolated profile** (`<run>\profile`); the real data folder is
then only fingerprinted and must be unchanged. After the restart it expects the "An interrupted
change is recorded" banner, Launch disabled with the recovery reason (HelpText), "Recover now"
enabled and the one-transaction "Repair interrupted" notice; invokes Recover now (result, banner
gone, Launch enabled; Launch is only read, never invoked); the notice's Verify files (note removed).
A rollback leaves the plugin missing as before the repair, so the script repairs once more without
an interrupt and requires Verify "All files are intact" and the original SHA-256. The workspace
`<volume>\.cryostation\transactions` is compared with its state before the repair (the loader keeps
its backups of the game's original files there while it is installed). `-UseRealProfile` backs up,
restores and SHA-256-verifies the real data folder as check A does. Exit 0 = every check passed.

## Check A3: interrupted profile switch (isolated profile, test copy)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\uia\Check-A3-InterruptedSwitch.ps1 `
  -ScratchRoot <folder> -SnapshotManifest "D:\General Files\Claude Backups\Cryostation-TestGames\snapshots\<id>\manifest.tsv" `
  [-Game Inscryption|Skul] [-FocusSampler <sampler.ps1> -SamplerSeconds 90]
```

ADR 0013 phase 3 (the profile switch as one batch) and item 32, on the copy check A2 uses
(Inscryption by default), always in an isolated profile. Same safety as A2 (snapshot comparison
before and after, Location check before every game-changing click, own PID only). Before each
session it also refuses to start when a game process runs or another window lies on the right half
of the test monitor.

It installs the loader and the sample mod and saves two profiles, "A3 with mod" and "A3 no mods"
(the mod is uninstalled in between). It starts the switch to "A3 with mod" and kills the launcher
on the first `Created` event in the copy's `BepInEx\plugins`. After the restart it expects:

- the recovery banner, Launch disabled with the recovery reason, and Recover now;
- the note "The switch to "A3 with mod" was interrupted" with the one-transaction text and only
  Dismiss (no Finish, Undo or Keep);
- after Recover now: the banner gone, Launch enabled, and "Current mods match: ..." equal to the
  files on disk;
- after Dismiss: the note gone and no file of the copy changed (compared by SHA-256).

A new session loads the signed catalog only when Browse Mods opens, so the script opens it before
the uninterrupted switches; without it the plan reads "This switch cannot start". Those switches go
back to "A3 with mod" and then to "A3 no mods", and the files and the page are checked after each.

During every switch a background thread samples Launch every ~10 ms (item 32). UIA reads each
property live on the app's UI thread, so one sample can fall across a change. Each sample therefore
reads IsEnabled, HelpText and IsEnabled again. It counts as disabled when the later read is false,
and no sample may read enabled twice while HelpText gives the switch reason. All samples go to
`<run>\launch-samples-*.txt`.

Cleanup goes through the UI (loader uninstalled, path forgotten); on an error the script tries the
same before closing. Exit 0 = every check passed (first passing run 2026-12-05 19:28).

## Check A4: the switch loads the signed catalog, display names, Cancel (isolated profile, test copy)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\uia\Check-A4-SwitchCatalogAndNames.ps1 `
  -ScratchRoot <folder> -SnapshotManifest "D:\General Files\Claude Backups\Cryostation-TestGames\snapshots\<id>\manifest.tsv" `
  [-FocusSampler <sampler.ps1> -SamplerSeconds 300] [-NoSessionSnapshots]
```

ADR 0013 owner decisions D4 and D5 and security item I-3 on the Inscryption copy, always in an
isolated profile, with the same safety checks as A3 (snapshot comparison before and after,
Location check before every game-changing click, own PID only, no game process, right half of
the test monitor free, Launch never invoked). It runs three launcher sessions in one profile and
takes a `Cryostation-TestGames` snapshot before sessions 2 and 3 itself; the caller takes the one
before session 1.

1. Session 1: registers the copy, installs the loader and the sample mod (Browse Mods loads the
   signed catalog), saves "A4 with mod" while that catalog is loaded (D5: the profile keeps the
   display name), uninstalls the mod, saves "A4 no mods", closes normally.
2. Session 2, Browse Mods never opened: Switch to "A4 with mod". A background watcher reads the
   planning caption (`ProfilePlanning`) and, while it reads "Loading the signed catalog…",
   invokes `ProfilePlanningCancelButton` (InvokePattern only). If the cancel lands, it checks no
   plan, no result, Launch and Switch available, no file of the copy changed. If the plan came
   first, or the queued Cancel closed a plan that had just arrived (same command), the cancel is
   recorded as not natively observable; only a plan still shown after the Cancel is a failure.
   Then the switch is planned again if needed: D4 requires a catalog load in the session-2 log
   without Browse Mods, the plan must name "Cryostation Sample Mod" without its ID, Switch now
   must report "Switched to" with the plugin's original SHA-256. Back to "A4 no mods".
3. Session 2 again: the switch to "A4 with mod" is interrupted like A3 (kill on the first
   `Created` in `BepInEx\plugins`).
4. Session 3, catalog not loaded: banner, Launch blocked, no Check again (it belongs to the
   could-not-check notice only), and the note "The switch to "A4 with mod" was interrupted" must
   name the mod "Cryostation Sample Mod (cryostation-sample-mod)": a kept name that does not come
   from the live signed catalog is shown with its ID (LOW-2). Recover now, Dismiss (no file
   changed). If the recovery undid the switch and no cancel was observed yet, a second cancel
   attempt runs.
5. Cleanup through the UI; copies SHA-256 equal to the snapshot; transactions folder empty; real
   data folder fingerprint unchanged; no drive or UNC path in the run's app logs.

D2 (Check again) needs the "could not check" state, which this run cannot produce without
holding the store lock from outside or editing records; it stays headless-only. On an error the
script logs the failing script line, closes plans, presses Recover now if offered, dismisses the
note and cleans up through the UI; if no launcher is running at that moment (for example between
the kill and session 3), it starts a cleanup session in the same profile (after a snapshot).

First passing run 2026-12-06 02:02-02:08 (exit 0). Two earlier attempts on 2026-12-05 stopped on a
script bug: under `Set-StrictMode -Version 2.0`, PowerShell 5.1 throws "The property 'Count'
cannot be found" for `.Count` or any property on a single object or on `$null` (a function that
returns `@()` gives `$null` to its caller). The script now wraps every such result in `@()` and
logs the failing script line. Observed natively: the caption "Loading the signed catalog…" from 71
to 146 ms after Switch; Cancel pressed at 146 ms ended the planning with no plan, no result,
Launch and Switch available, and no file or transaction changed; planning again loaded the catalog
(logged, Browse Mods never opened) and the plan read "Cryostation Sample Mod | Version 1.0.0";
after the restart without a catalog the note read "... Not done: Cryostation Sample Mod
(cryostation-sample-mod)." (the LOW-2 rule); Recover now undid the switch. The 20 ms sampler saw the launcher
in the foreground once (one sample during the cleanup, counted by both overlapping samplers of
sessions 2 and 3); the cursor never moved.

## Check B: launch through Steam (real profile, Steam installation)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\uia\Check-B-SteamLaunch.ps1 -ScratchRoot <folder> -Game Skul [-AlsoWindowed]
```

This is check B from `.claude\autodev\STATE.md`. It only launches the Steam-discovered
installation and refuses to run if the game has a manual registration. It never installs or
registers anything. It needs the test monitor to be connected, and it refuses if a process of
the same game is already running.
- For Skul it runs `Invoke-SkulRegistryGuard.ps1` Pre before the session and Post after it.
- Status changes are recorded with timestamps.
- The game window is moved to the test monitor; if the move script exits 1, the game is closed
  at once.
- Steam windows that appear after Launch are captured in screenshots; nothing in Steam is clicked.
- The game is closed with `CloseMainWindow` (never killed), and the run waits for "Exited".
- The launch options are put back.
- It compares a metadata inventory of the Steam folder before and after the run.
- It restores the real data folder.
- Steam is left running.

The launcher is started without catalog arguments. Since 2026-12-06 (ADR 0009 amendment) that
means the built-in production catalog: the run may request it and its signature from
`shyukidev.github.io`. Launching does not depend on it. Checks A to A4 pass the same address
explicitly with `--catalog-url`, which is treated exactly like the built-in default (a signature
is required for that address).

First passing run: Skul on 2026-12-05.

## Isolation guarantees

- `Start-CryoLauncher` sets `USERPROFILE`, `LOCALAPPDATA`, `APPDATA`, `TEMP` and `TMP` for the
  **child process only** (via `ProcessStartInfo`). Both `USERPROFILE` and `LOCALAPPDATA` are
  moved because the known-folder lookup expands `%USERPROFILE%`; moving `LOCALAPPDATA` alone was
  shown to resolve the real profile (PROJECT_STATE.md, C7 notes).
- The profile root must be a dedicated folder: it is refused if it is the real profile,
  `LocalAppData` or `AppData\Roaming`, lies inside the real `UniversalModLauncher` data folder, a
  `Steam` folder or `E:\CryostationTestGames`, or is a non-empty folder without the
  `.cryo-uia-profile` marker this module writes.
- After the window appears the app must create `UniversalModLauncher` inside the isolated
  `LOCALAPPDATA` within 30 s; otherwise the process is stopped and the run fails (positive proof
  of isolation).
- `Get-CryoRealDataStamp` fingerprints the real `%LOCALAPPDATA%\UniversalModLauncher` (file count,
  bytes, newest write time; metadata only). The probe compares it before and after and fails if
  it changed. A Cryostation instance the user runs at the same time would also trip this check.
- `Stop-CryoLauncher` closes only the PID it started, after checking that the PID still has the
  same start time and process name; it sends `CloseMainWindow` and kills that one process only if
  it has not exited after 10 s.

Not isolated: the app's normal startup **Steam discovery** still reads the current user's Steam
registry key and Steam library manifests (read-only, as in normal use), so Steam-installed games
appear as "Steam installation found". The probe never acts on them. Registry-based settings of
the current user are also shared with the child.

## Module functions

| Function | Purpose |
|---|---|
| `Assert-CryoFreeMemory [-MinimumGB 6]` | Throws below the limit; returns free GB. |
| `Start-CryoLauncher -ExePath -Arguments -ProfileRoot` | Starts the app isolated; returns a session (Process, ProcessId, StartTime, WindowHandle, Root, ProfileRoot, LocalAppData, DataDirectory). |
| `Start-CryoLauncher -ExePath -Arguments -UseRealProfile` | Explicit opt-in for the queued runtime checks that the procedure runs in the real `%LOCALAPPDATA%\UniversalModLauncher`. Refused while another `Launcher.App` runs. Back that folder up first (copy while the app is closed) and restore it afterwards. |
| `Connect-CryoLauncher -ProcessId -ExpectedExePath [-ExpectedStartTime]` | Rebuilds a session for a launcher started earlier (step-by-step scripts); checks name, path and start time. |
| `Select-CryoFolderInPicker -Session -FolderPath [-Title]` | Completes the native folder picker (e.g. after `LocateGameButton`): finds the dialog of that PID (class `#32770`, optional exact title), fills the Folder box (ID 1152) and presses Select Folder (ID 1). The managed UIA client exposes both only as panes, so it uses `WM_SETTEXT`/`BM_CLICK` on their window handles after a same-PID check; never coordinates. |
| `Stop-CryoLauncher -Session [-Immediate]` | Closes only that PID; `-Immediate` kills it at once (for the interrupted-repair check). |
| `Find-CryoElement -Session/-Root -AutomationId [-Name] [-ControlType] [-TimeoutSeconds 10] [-All] [-AllowMissing]` | Polls the descendants; throws when nothing is found unless `-AllowMissing`. `-All` returns every match (for repeated IDs such as `InstalledModVerifyButton`). |
| `Invoke-CryoElement -Element` | InvokePattern; throws if disabled (message includes HelpText) or not invokable. |
| `Set-CryoToggle -Element -State On/Off` | TogglePattern; verifies the new state. |
| `Set-CryoValue -Element -Value` | ValuePattern (for `LaunchArgumentsBox`); verifies the value. |
| `Get-CryoText -Element` | Name, HelpText, ItemStatus, Value, RangeValue, ToggleState, IsEnabled, IsOffscreen. |
| `Select-CryoItem -Item` | ScrollItemPattern (if any), then SelectionItemPattern; verifies IsSelected. |
| `Get-CryoItemLabel -Item` | Visible label of a list item (first Text descendant, else Name). |
| `Get-CryoTree -Session/-Root -Path` | Writes an indented dump (ControlType, AutomationId, Name, HelpText, enabled, offscreen, patterns) and returns the nodes. |
| `Save-CryoScreenshot -Session -Path [-Element] [-Method PrintWindow/Screen]` | DPI-aware PNG at physical pixels, cropped to the DWM frame; with `-Element`, cropped to that element. Rejects blank captures. |
| `Get-CryoRealDataStamp` | Read-only fingerprint of the real launcher data folder. |
| `ConvertTo-CryoArgumentString` | Windows command-line quoting for `-Arguments`. |

Example:

```powershell
Import-Module .\tools\uia\CryoUia.psm1
$s = Start-CryoLauncher -ExePath <copy>\Launcher.App.exe -ProfileRoot <empty folder> -Arguments @()
$verify = Find-CryoElement -Session $s -AutomationId InstalledModVerifyButton -All |
    Where-Object { $_.Current.Name -like '*sample*' } | Select-Object -First 1
Get-CryoText $verify
Save-CryoScreenshot -Session $s -Path <out>\shot.png
Stop-CryoLauncher -Session $s
```

## Limits

- Avalonia list items without an explicit automation name expose the view model's `ToString()`
  as their Name (for example `Launcher.App.ViewModels.GameViewModel`); use `Get-CryoItemLabel`.
- Controls hidden with `IsVisible=false` are not in the UIA tree; wait for them with
  `Find-CryoElement -TimeoutSeconds`.
- `PrintWindow` (default) works for covered windows; `-Method Screen` needs the window visible
  and on top. Minimized windows are refused.
- Tooltips, native file pickers (other than the folder picker above) and Task Manager are outside
  this driver.
- Custom controls without a UIA peer are not in the tree even with an AutomationId: `StatusBadge`
  (`BepInExLoaderStatus`) and the `ModIntegrityPanel` border. Read the neighbouring buttons,
  `BepInExLoaderResult`, `VerificationResult`/`VerificationFindings` instead.
- A repair of the sample mod takes about 50-65 ms from note to removal (check A, 2026-12-05), so
  polling `ModIntegrityProgress` cannot see "Installing"; an interrupt must be triggered by a file
  event (e.g. a `FileSystemWatcher` on the game's `BepInEx\plugins`).
- The driver does not move windows. Game or emulator windows started by the app must go to the
  test monitor with `.claude\scripts\Move-GameWindowToMonitor.ps1` (workspace root) as the
  workspace rules require.
- Runs that use the signed catalog, test-game copies or Steam are not done by the probe; they
  need the lead's scheduling and the steps in `.claude\autodev\STATE.md`.
