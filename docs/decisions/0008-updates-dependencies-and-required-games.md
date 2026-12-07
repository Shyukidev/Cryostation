# ADR 0008: Update checks, dependencies, required games, and the default executable

Status: implemented for Phase 5.1 and Phase 6 (2026-11-04); accepted by the owner on 2026-11-05.

The install-free decisions below describe Phase 6 as authorized and accepted.
The owner later authorized C3 under [ADR 0009](0009-cryostation-sample-mod-and-beta-readiness.md),
which separately wires the existing installer. C3 does not change Phase 6's
historical scope or its required-game policy.

## Context

The owner accepted Phase 5 on 2026-11-04 with two follow-ups, then authorized
Phase 6.

1. **Phase 5.1.** The launcher found a Steam installation but could not start
   the game until the user selected the executable by hand.
2. **Required games.** The owner's InscryptionXCloverPit mod uses CloverPit
   assets, so it must not be downloaded or installed on a PC that lacks either
   game.
3. **Phase 6.** Show which installed mods have updates, resolve dependencies,
   show compatibility, and give the user a profile concept. The owner chose an
   install-free MVP.

Owner decisions that shape this ADR:

- Add `requiredGameIds` in place to catalog v1 and UMOD v1, because the field is
  optional and additive.
- Stay install-free: no installer is wired into the launcher and no Install,
  Update, or Uninstall button exists.
- Show installed mods and updates from a development-only preview file while no
  installer exists.
- Detect CloverPit through Steam only.
- Block Download and Install while a required game is missing. Launching stays
  mod-agnostic.
- Offer one active profile per game.

Out of scope, unchanged from Phase 5: mod installation and launching with mods,
loader installation, installer registration, Steam URI and emulator launching,
Shadow Tower Abyss launching, stop/kill, playtime tracking, the sample-mod
workflow, publishing, and a signed catalog. (Historical scope, unchanged:
Steam launching was added later by [ADR 0012](0012-launch-through-steam.md),
and Shadow Tower Abyss launching through PCSX2 by
[ADR 0014](0014-launch-ps2-games-through-pcsx2.md).)

## Decisions

### Default executable (Phase 5.1)

- `GameExecutableDefaults` in Core maps `inscryption` to `Inscryption.exe` and
  `skul` to `Skul.exe`. The names belong to the launcher; a catalog, package, or
  mod cannot supply or change them.
- `GameInstallationService` fills in the executable of an available
  installation that has none selected, when that file is a regular, non-link
  file in the game folder. The installation is marked
  `GameExecutableSource.Detected`. This covers Steam detections, manual
  registrations, and the fallback after removing a manual registration.
- A user's selection always wins. Detection carries no launch authority: the
  Phase 5 planner validates the file again, by handle, immediately before every
  launch. A file that fails validation leaves Launch Game disabled with its
  explanation.

### Update checks

- `ModUpdateEvaluator` compares the installed version with the catalog's
  `latestVersion` by SemVer precedence (build metadata ignored; a prerelease is
  lower than its release). The catalog decides what is latest, so the launcher
  never offers a prerelease on its own.
- A mod is `NotInstalled`, `UpToDate`, `UpdateAvailable`, `NewerThanCatalog`,
  or `ReleaseUnknown`.
- The launcher is honest about what it does not know. While the catalog loads or
  is unavailable, the library summary says "checking for updates" or "update
  status unknown" instead of showing zero.
- The launcher loads the catalog at startup only when mods are installed. In
  production none are, so Browse Mods loads it the first time it is opened.

### Installed mods

- `IInstalledModsSource` is a read-only contract. It returns `GameId`, `ModId`,
  and `Version`, with no paths and no installation authority. The snapshot is
  read once at startup.
- Production uses `EmptyInstalledModsSource` because no installer is wired in.
- `--dev-installed-state <json>` loads a development preview:
  `{ "schemaVersion": 1, "installedMods": [ { "gameId", "modId", "version" } ] }`,
  at most 256 entries and 64 KiB, read by `InstalledStateDocumentReader` with
  the same strict rules as the other documents. A missing, linked, oversized, or
  invalid file yields an empty source and a logged problem without a path.
  The UI labels the data a development preview. `Run-Launcher.cmd --fixtures`
  passes the option together with the fixture catalog.

### Dependencies

`DependencyResolver` plans the `separate` dependencies of a release. It is
deterministic and bounded, and it downloads and installs nothing.

- One version per mod. It keeps an installed version that satisfies the
  constraint, otherwise the highest satisfying stable release, and a prerelease
  only when no stable release satisfies it. A release marked incompatible with
  the game is skipped.
- Limits: depth 8, at most 32 dependencies.
- It reports a missing mod, a mod that does not support the game, no matching
  release, a version conflict, a cycle, and an exceeded limit. There is no
  backtracking, so disjoint ranges for one dependency are a conflict.
- `bundled` dependencies ship in the package and need nothing separate.
- An unresolved dependency blocks Download. The details page lists each
  dependency with its resolved version and install state.

### Compatibility

`ModEligibilityEvaluator` turns a release's compatibility entry for the target
game into an issue:

| Entry | Result |
|---|---|
| `incompatible` | Blocking |
| `unknown`, or no entry | Warning |
| `verified` for any game version | None |
| `verified` for a game-version range | Warning: an installation does not reveal the game's version, so the range cannot be confirmed |

A mod that does not list the game in `supportedGameIds` is blocked.

### Required games

- `requiredGameIds` is optional on a catalog release and on a UMOD manifest:
  at most 8 unique stable IDs, including the target game when it is needed. A
  launcher built before Phase 6 rejects a document that contains the field,
  because readers reject unknown properties; publish such a catalog only to
  launchers that include this change.
- The launcher alone decides whether a game is present
  (`RequiredGameDetector`):
  - A library game is present when the launcher has an available installation
    for it.
  - A prerequisite game is present only when Steam reports it installed: its
    appmanifest exists and its install folder exists. CloverPit is Steam app
    3314790, held in `SteamPrerequisiteGames`. It is not a library tile and is
    never launched.
  - An ID the launcher does not know, or a failed check, is `Unverifiable`.
    Missing and unverifiable both block: the gate never fails open.
- Nothing in a catalog or package supplies an app ID, a path, or any other
  detection input.
- Where it applies:
  - **Browse Mods and the details page** disable Download and say which game is
    missing.
  - **The game overview** warns when an installed mod's required game is
    missing. Launching is not blocked, because launching is mod-agnostic.
  - **The Downloads queue** is mod-agnostic and has no catalog knowledge, so
    retrying a failed download there is not gated. A cached package is inert
    until an installer exists.
  - **Any future installer** must run `ModEligibilityEvaluator` on the union of
    the catalog and manifest `requiredGameIds` before it changes anything.
    Until then, `BepInExInstaller.ValidatePolicy` rejects a package that
    requires a game other than its target, because the adapter cannot verify
    another game.
- Assessment runs off the UI thread. The newest pass wins, and without an
  assessment every mod stays blocked.

### Profiles

One active set of installed mods per game, with no isolation between profiles.
There is no profile switching and no profile storage. The game overview states
the limitation. Real profiles need their own design and approval.

### UI

The approved design system is unchanged; Phase 6 reuses its tokens, badges, and
info bars. See [DESIGN_SYSTEM.md](../DESIGN_SYSTEM.md).

- The library summary shows installed mods, updates, and detected installations.
- Browse Mods rows show update and blocked states. A new mod details page
  describes the mod and lists its required games, dependencies, compatibility,
  and its ten newest releases with their changelogs.
- The game overview lists installed mods and updates, the required-game
  warning, the single-profile note, and the development-preview banner.
- Installed Mods shows per-game counts; update details are on each game's page.
- The App has no command whose name contains "Install", and
  `InstallerIsolationTests` forbid references to installation types.

## Consequences

- **A convenience gate, not copy protection.** The check shows that a game is
  installed on this PC, not that the user owns it. An unsigned catalog can omit
  `requiredGameIds`, so the gate is as trustworthy as the catalog until a signed
  catalog exists. A player could also copy the files by hand.
- **Steam only.** A CloverPit copy that Steam does not report, such as a
  non-Steam release, is not recognized and blocks the mod. The app ID is fixed
  in the launcher; if Steam changes how it records installations, update
  `SteamPrerequisiteGames`.
- **Checked when the catalog loads or Browse opens.** A game removed after a
  check is noticed on the next check. This is acceptable while nothing installs;
  an installer must evaluate eligibility again at install time.
- **No game versions.** The launcher cannot read a game's version, so version
  ranges are shown as unconfirmed.
- **Installed state is a snapshot.** Nothing refreshes it while the launcher
  runs, and production has none to show.
- **Browse position.** The Browse scroll position resets after returning from a
  details page.
- Dependency resolution, update status, and compatibility come from an
  unsigned catalog. They inform the user and gate the launcher's own actions, and
  they grant no installation authority.

## Verification

See `../../PROJECT_STATE.md` > *Phase 5.1 and Phase 6: updates, dependencies, and
required games*:

- Automated tests cover the evaluators, readers, detector, assessment, and view
  models. Headless UI tests cover the blocked, unverifiable, update, and
  development-preview states.
- Native screenshots used an isolated launcher with the fixture catalog and the
  fixture installed-state file.
- No real game was launched or modified, and no installer was registered.
