# ADR 0011: Named mod profiles per game

Status: **Accepted 2026-11-28** by the owner, who decided D1 to D10 as recommended (see
*Decisions* below). Phase 1 was implemented and headless-verified on 2026-11-28 (see
*Phase 1 implementation* at the end); the security review of the same day found no critical, high or medium issue and its
low findings were fixed (see *Security review fixes*); owner review is pending. **Since 2026-12-05 a switch
is one batch transaction (ADR 0013, phase 3); see *Amendment by ADR 0013, phase 3* at the end,
which narrows sections 2, 4 and 6.** The owner approved the feature
"Named profiles" on 2026-11-28 (goal UML-F4 in `.claude/autodev/GOALS.md`). This note narrows the
"Profiles" sections of ADR 0008 and `docs/ARCHITECTURE.md` (`ModProfile`) and does not change
ADR 0006.

## Decisions (owner, 2026-11-28)

Each point at the end of this note was decided as recommended:

- **D1** A: a separate `profiles.db` under `%LOCALAPPDATA%\UniversalModLauncher\profiles`.
- **D2** C: a sequential switch with a recorded half-switched state and Finish/Undo/Keep now; an
  atomic multi-mod transaction later, together with the single-transaction repair.
- **D3** A: missing owned files stop the switch and point to Repair; no second ADR 0006 amendment.
- **D4** A: the switch is not offered and the unavailable entries are named; never substitute.
- **D5** A: downgrades are allowed when the pinned release is signed and listed, marked "Older
  version".
- **D6** A: a profile is a snapshot; it changes only by "Save current mods".
- **D7** A: profiles are created only from the current mods (create, rename, save-current,
  delete).
- **D8** the proposed limits: names of 1 to 40 characters with the character rules, 20 profiles
  per game, 64 mods per profile.
- **D9** A: Finish, Undo (only when its own plan passes) and Keep, plus an explicit "Start with
  empty profiles" that renames a damaged file aside.
- **D10** A: a per-game lock file probed by other launcher windows; no switch while the launcher
  sees the game running; Launch disabled during a switch.

## Context

Today each game has exactly one set of installed mods, the one in the ownership records of
`installations.db` (ADR 0008, *Profiles*; the game overview shows `SingleProfileNote`). Players
want to keep several named sets ("Vanilla+", "Challenge run") and switch between them.

What already exists and is reused unchanged:

- `IModInstallationService.InstallAsync` (install, and in place an update to any other version:
  the installer plans an `Update` transaction when the mod is recorded with another version or
  package; it does not compare version precedence), `UninstallAsync` (strict conflicts: a
  modified, replaced, linked, in-use **or missing** owned file is refused), and
  `CheckInstallAsync` (every install check in advance, read-only, with the mod's own recorded
  paths left out).
- `IInstallationVerificationService.VerifyModAsync` (read-only; says what an uninstall would
  find).
- The orchestration pattern of `ManagedModRemovalService` (UML-F1: confirmed plan with a root
  binding, records read again between steps, stop at the first failure, no cancellable token
  inside a step) and of `ModRepairService` (UML-F3: signed catalog with the pinned package hash,
  download through the normal queue, advance check, bounded retry of a busy step, final
  verification).
- `GameChangeGate` in the App (Remove all mods and repair states, two-way blocking).

Facts that shape the design: one registered folder per game ID (`GameInstallationService`); a
target is identified by the folder's file identity; each install, update or uninstall is its own
journaled transaction under the per-target lock, and the lock is free between two calls; the
installer refuses packages with mod dependencies, so every installable mod is dependency-free
today; the catalog has no "yanked" flag: a release is available exactly while the current signed
catalog lists it.

## Decision (proposed)

### 1. What a profile is

A profile is a **named, per-game list of pinned releases**. It is a wish list, not ownership
evidence and not authority: switching to it still needs everything a normal install needs.

Stored per profile:

| Field | Rule |
|---|---|
| `id` | Random 128-bit identifier generated locally (UUID v4, lowercase). Not derived from the machine, the user or the folder. Used in logs instead of the name. |
| `gameId` | A known game ID (`GamePathValidator.KnownGameIds`) that the installation service supports (Inscryption, Skul today). |
| `name` | See limits below. Unique per game, compared case-insensitively after NFC normalisation. |
| `entries` | 0 to 64 items `{ modId, version, packageSha256 }`: a stable mod ID, a SemVer version as the catalog writes it, and the 64-character lowercase hex SHA-256 of the package. Unique `modId` per profile. |
| `revision` | Integer, incremented on every change; used for optimistic concurrency. |
| `createdUtc`, `updatedUtc` | UTC, whole seconds. |

Never stored: absolute or relative paths of any kind (game folder, package cache, workspace),
the folder's file identity or volume serial number, user names, machine names, account or
Steam data, mod display names or other catalog text (shown from the current catalog, or the mod
ID when the catalog no longer lists it), mod configuration files, saves, the loader. An empty
profile (zero entries) is allowed and means "no Cryostation-managed mods for this game"; it does
not remove the loader.

**Limits (proposed, owner decision D8).** Name: 1 to 40 UTF-16 code units after trimming and NFC
normalisation; letters, digits, combining marks, the space and `- _ . , ' ( ) & + ! #`; no control
or format characters (this excludes bidirectional overrides and zero-width characters, which
could make two names look alike in a confirmation), no line breaks, no leading or trailing space,
no two spaces in a row. At most 20 profiles per game, 64 entries per profile. A switch therefore
has at most 128 steps (64 removals plus 64 installs). Values outside these limits are refused on
save and on read.

**Which profile is "current".** Not stored. A profile matches when the current ownership records
of the game (mod ID, version, package SHA-256) equal its entries exactly. The overview shows the
matching profile, or "Current mods match no profile". Installing or uninstalling a mod never
changes a profile (owner decision D6); "Save current mods to this profile" does, explicitly.

**What is not isolated (statement required by `INSTALLATION_SECURITY.md`).** A profile switches
only the files Cryostation owns for the listed mods inside `BepInEx\plugins`. Shared between all
profiles and never touched: the BepInEx loader and `BepInEx\config` (mod settings), files that
mods or the game create at runtime, saves, Unity PlayerPrefs and the registry, Steam data. A mod
that wrote settings under one profile finds them again under another.

### 2. Switching

**Difference.** Current = the ownership records of the registered folder of the game, read from
the SQLite source (never a development preview; a preview disables switching). Target = the
profile entries. Per mod ID:

| Current | Target | Step |
|---|---|---|
| recorded | not listed | **Remove**: `UninstallAsync` (normal command, never `ForRepair`) |
| not recorded | listed | **Add**: `InstallAsync` with `RequireNotInstalled = true` |
| other version, higher target | listed | **Update**: `InstallAsync` (one `Update` transaction) |
| other version, lower target | listed | **Downgrade**: `InstallAsync` (one `Update` transaction; owner decision D5) |
| same version, other package hash | listed | **Replace package**: `InstallAsync` (one `Update` transaction) |
| same version and hash | listed | Keep, no step |

**Only the existing paths.** A new Core orchestration service (`ProfileSwitchService`, contract
`IProfileSwitchService`) makes every change through `IModInstallationService`. It has no
file-system, store or installer reference, never asks for the repair-path rule, never forces,
skips or overwrites. The ownership, journal, rollback, recovery and conflict rules are exactly
those of each operation. An IL test pins this like `RepairIsOrchestrationOverTheExistingInstallAndUninstall`.

**Phases of a switch.**

1. *Plan (read-only, before the confirmation).* Read the records, the profile, the catalog this
   session has loaded (`ICatalogService.LoadedResult`; if none, the confirmation says to load the
   catalog), the download list. Verify every mod that will be removed, updated, downgraded or
   replaced (`VerifyModAsync`). Judge every target entry: listed in the current signed catalog for
   this game with exactly the pinned package hash, and eligible by `ModEligibilityEvaluator`
   judged against the **target** set (required games, dependencies). Read the loader status. The
   plan carries a binding like UML-F1's: game ID, keyed root digest (HMAC, key per service
   instance), the records it was computed from, the catalog revision, the entries with hashes.
2. *Confirmation.* Lists every change (see UI). Nothing changes before "Switch now".
3. *Packages.* Releases without a completed download in this session are queued through the
   normal download queue (HTTPS, size, SHA-256, format, cache); the switch waits. Cancel is
   possible; nothing has changed. A failed download ends the switch with nothing changed.
4. *Check again.* Plan again from scratch and require the identical plan (records, root digest,
   catalog revision, download requests); otherwise nothing is changed (`PlanChanged`, confirm
   again). Then the **advance check** of every Add/Update/Downgrade/Replace with
   `CheckInstallAsync`. A conflict whose `OwnerModId` is a mod this switch removes is expected to
   clear and is accepted at this point; any other refusal stops the switch with nothing changed
   and shows the check's message. (The existing check is enough: it reports `OwnerModId`, and for
   an update it leaves the mod's own paths out; the verification in step 1 covers those.)
5. *Record the switch* (durably, see storage). If the record cannot be written, nothing changes.
6. *Steps*, one after another: all removals (mod ID order), then updates, downgrades and
   replacements (mod ID order), then additions (mod ID order). Removals first free the paths that
   additions may need and do not depend on the catalog. Before each step the records are read
   again and compared with the state the plan predicts after the previous steps; any difference
   stops the switch (`PlanChanged`). A `Busy` answer, which changes nothing by contract, is tried
   again for a bounded time (20 tries, 0.5 s apart, as in a repair); nothing else is retried. Each
   step runs with `CancellationToken.None`.
7. *Final check.* Verify the mods that were added or changed (read-only) and read the records
   once more. The result says "switched" only when the records equal the profile; "switched, but
   n mods have differences" only for files that were compared; otherwise "switched, files not
   checked".

**When a step refuses midway (half-switched state).** The step itself leaves the game as its own
result describes (a refused conflict changes nothing; a failure inside its transaction is rolled
back or marked for recovery by the installer). The steps before it stay done. Nothing after it is
attempted. There is no silent partial success:

- *Recorded:* the switch record keeps state `Failed` (or `Stopped` after "Stop after this step"),
  the before list, the target list, the number of steps done and the last outcome code (an enum
  value, never a message or a path). It is not the source of truth: what is installed is always
  read from the ownership records.
- *Shown:* a Warning (Danger when a step needs recovery) `InfoBar` on the game overview: "The
  switch to "<name>" was not finished: 3 of 5 changes were made", with the done and not-done
  changes computed from the current records against the before and target lists, and the
  reason. The Installed Mods row of that game shows a Warning `StatusBadge` "Switch not
  finished". It stays until the user resolves it, also after a restart.
- *Resumed or undone:* "Finish switch" starts a new switch to the target list; "Undo" starts a new
  switch to the before list; "Keep current mods" closes the record and changes nothing. Finish and
  Undo are full switches with their own plan, checks and confirmation, computed from the current
  records, so they are idempotent and never repeat a step blindly. Undo is offered only when its
  own plan passes (every removed release still listed in the signed catalog with its hash and
  eligible); otherwise it is disabled with the reason. The first confirmation already says which
  removed mods could not be put back by an undo.

**Can the switch be all-or-nothing with the current design? No.** Each step is its own
transaction, each one atomic and rolled back by itself, and the per-target lock is free between
two steps. With the plan, the re-plan after the downloads and the advance check of every
installation, a switch normally fails before its first change, not halfway. It can still end
halfway when: the launcher process ends or the PC loses power between steps; another launcher
process or another program changes the game, the package cache or the catalog between steps;
the signed catalog expires during the switch; a file becomes in use (the game is started); disk
space runs out; or a step's cleanup stays pending after its commit (`CleanupPending`, which makes
the next step refuse with "recovery required"). A truly atomic switch needs a new multi-mod
transaction kind in the accepted backend (one target session, one journal transaction with all
operations, one ownership commit for several mods, its own recovery and crash tests). That is
the same structural alternative as the open single-transaction repair in the ADR 0006 amendment
and needs the owner's decision (D2); this note does not propose building it in phase 1.

### 3. Files, catalog, downloads, loader, eligibility

- **Modified, replaced, linked, in-use or unexpected owned files** of a mod that the switch
  would remove or change: the strict ADR 0006 rule stops the switch in phase 1, before anything
  changes. The confirmation is replaced by a Warning `InfoBar` "This switch cannot start: files
  of 2 mods were changed" and, per mod, the relative paths and states from the verification (the
  repair's findings template, at most 12 rows per mod, then "and n more"), with the advice: use
  "Verify files" on that mod; delete a changed file and run "Repair", or uninstall the mod by
  hand. If a file changes after the check, that step's uninstall refuses it; the switch stops
  there (half-switched as above) and the file is untouched.
- **Missing owned files** also stop the switch (the normal uninstall refuses them); the advice is
  "Repair" first. Using the repair-path absent-file exception for a switch would be a second
  amendment to ADR 0006 (owner decision D3; not recommended).
- **Mods that a profile keeps** are not verified and not touched.
- **Not in the signed catalog, other package hash, unsupported game, not eligible:** a target
  entry that is not exactly available is listed as "not available: <reason>" and the switch is
  not offered (owner decision D4). Removals never need the catalog, but a switch is all its steps,
  so it is not offered in part. The same version number with another hash is not the pinned
  release. Unsigned and development-fixture catalogs never enable a switch.
- **Packages not downloaded yet:** listed in the confirmation with their total size ("2 packages,
  1.4 MB will be downloaded"); queued only after "Switch now"; verified by the normal queue.
- **Loader:** never installed, removed or switched by a profile. Every addition needs a BepInEx 5
  loader that satisfies the package's constraint (the advance check reads it). Without a loader
  the switch is not offered and the text points to the loader panel. Loader state unavailable,
  incompatible or recovery-required: not offered.
- **Eligibility:** judged for the target set, as the install judges it, by the same evaluator;
  the install re-checks at each step. Recovery-required or an unfinished transaction for the
  game: not offered until the next operation has recovered it.
- **Running game:** a switch is not offered while the launcher's own process status shows the
  game running, and Launch for that game is disabled during a switch (App view-model state only;
  the Launching namespaces keep no reference to profiles or installation). A game started by
  other means makes files "in use", which the steps refuse and roll back.

### 4. Gate, cancellation, exit

- **Gate: a third state.** `GameChangeGate` gets a switch state next to Remove all mods and
  repair (likely as one "exclusive run" kind with its own reason text: "A profile switch is
  running for <game>."). While it runs: per-game Install/Update, Uninstall, loader actions,
  Verify, Repair, Remove all mods, catalog Refresh and Check for updates, removing finished
  downloads and changing registrations are disabled with the reason and each command checks the
  gate itself; profile create, rename, save-current and delete are disabled for that game; Launch
  for that game is disabled. A switch can be neither requested nor confirmed while any of those
  runs or a per-game operation is in flight; check and start happen on the UI thread without an
  await in between. Reusing the repair state as is would show the wrong reason, so a distinct
  state is proposed.
- **Second launcher process.** The App gate covers one process. The switch holds an exclusive
  lock file per game in the profiles folder for its whole duration; a second process cannot
  start a switch for that game and disables its own per-game actions for it with "A profile
  switch is running in another Cryostation window" (a short lock probe before each per-game
  command; owner decision D10). The per-step record re-read and the per-target lock stay the
  checks that do not depend on the UI.
- **Cancellation points.** Before "Switch now": anything. During planning, downloads and the
  advance checks: "Cancel", nothing has changed. During the steps: "Stop after this step"; the
  current step finishes or rolls back by its own rules; the record becomes `Stopped` with Finish,
  Undo and Keep offered.
- **Crash or exit midway.** The interrupted step is recovered by the installer's journal at the
  next operation on that game, as today. At the next start the record is still `Running` while
  its lock file is free: the overview shows "The switch to "<name>" was interrupted" with Finish,
  Undo and Keep, computed from the records. Closing the window during a switch asks for
  confirmation and, if confirmed, stops after the current step before the window closes (bounded
  wait); a forced kill falls back to the record.

### 5. Storage

Proposed (owner decision D1): **a separate SQLite file**
`%LOCALAPPDATA%\UniversalModLauncher\profiles\profiles.db`, with a `locks\` folder beside it,
not inside `installations.db` and not inside `launcher.db`.

- *Why not `installations.db` schema v4:* the store refuses a database created by a newer version,
  so a launcher downgrade after a profile migration would block every uninstall and recovery; and
  profile code would sit inside the security-critical ownership store with its guards and marker.
- *Why not `launcher.db` schema v3:* the same refusal would block the game library after a
  downgrade, and launch settings and profiles have different failure handling.
- *Why not JSON with a hash:* a hash beside local data detects accidents, not tampering, and
  atomic replace plus cross-process locking would be hand-written; SQLite gives both.

Schema v1: `profiles` (`id` PK, `game_id`, `name`, `name_key`, `revision`, `created_utc`,
`updated_utc`, unique `(game_id, name_key)`), `profile_entries` (`profile_id` FK, `mod_id`,
`version`, `package_sha256`, PK `(profile_id, mod_id)`), `profile_switches` (`id`, `game_id`,
`profile_id` nullable, `state`, `steps_total`, `steps_done`, `last_outcome`, `started_utc`,
`updated_utc`; at most one open switch per game by a partial unique index) and
`profile_switch_entries` (`switch_id`, `side` before/target, `mod_id`, `version`,
`package_sha256`). `PRAGMA user_version`, `synchronous=FULL`, a rollback journal
(`TRUNCATE`), parameterised SQL, every edit in one transaction. The switch record references no
folder: Finish and Undo recompute everything against the currently registered folder.

- **Integrity and trust.** The file is local data the user can edit, so every row is validated
  on read (ID formats, SemVer, hash format, name rules, limits, foreign keys); `PRAGMA
  quick_check` at open. A profile grants nothing: a tampered file can only propose a switch to
  signed, listed releases, which the user confirms.
- **Concurrency.** SQLite locking with a 5 s busy timeout; rename, save-current and delete carry
  the expected `revision` and are refused with "This profile was changed in another window" on a
  mismatch; the list reloads. Switch exclusivity by the per-game lock file (section 4).
- **Corruption.** A file that cannot be opened, fails `quick_check`, or has a newer schema: the
  Profiles section shows a Danger `InfoBar` "Profiles could not be read" and offers no profile
  action; install, uninstall, repair and Remove all mods are unaffected. The file is never
  deleted or rewritten automatically. An invalid single profile is listed as damaged and can
  only be deleted. Whether to offer "Start with empty profiles" (renames the file aside, keeps
  it) is owner decision D9's companion; proposed: yes, explicit, with confirmation.
- **Folder safety.** The profiles folder, the database and the lock files are opened with link
  and junction rejection, as the installation store's guards do; a WAL or SHM sidecar fails
  closed.
- **Not exported.** Diagnostics export keeps its allowlist; profiles and their names (user text
  that may contain personal data) are not added. Logs carry the profile ID, counts and outcome
  codes, never the name or a path.

### 6. UI sketch (existing components only)

On the **game overview**, a new section between "Installed mods" and "Updates", replacing
`SingleProfileNote`:

- `StackPanel.sectionheading` with `Icon.Layers`, "PROFILES"; one `Border.panel`.
- *Header row:* caption "Current mods match: <name>" or "Current mods match no profile"; a
  `Button.Secondary` "Save as new profile…".
- *Empty:* inline `EmptyState` "No profiles yet" with "Save the mods installed now as a profile
  to switch back to them later."
- *Profile rows* (one per profile, settings-style): name (`title3`), "n mods · updated <date>"
  (`caption secondary`), a Success `StatusBadge` "Current" on the matching one; actions
  `Button.Secondary` "Switch…" and `Button.Ghost` "Rename", "Save current mods", "Delete". At
  760 px the actions wrap under the name (`WrapPanel`).
- *Create and rename:* an inline `StackPanel.field` with a `TextBox`, `fieldhelp` with the rules,
  the validation message under it, "Save" (`Button.Secondary`) and "Cancel" (`Button.Ghost`).
  Creating always takes the current records; a development preview or unreadable records disable
  it with the reason.
- *Delete:* inline Warning `InfoBar` "Delete "<name>"? Installed mods are not changed." with the
  destructive `Button.Secondary` style used by Remove all mods and `Button.Ghost` "Cancel".
- *Switch confirmation:* a Warning `InfoBar` "Switch <game> to "<name>"?" whose message says that
  changed files are never overwritten and what happens if a step fails; then grouped rows with
  `StatusBadge`s: "Remove" (Warning), "Install" (Info), "Update to x" (Info), "Older version x"
  (Warning), "Other package of x" (Warning), "Unchanged" collapsed into a count; downloads with
  total size; mods an undo could not put back; then the destructive-styled "Switch now" and
  `Button.Ghost` "Cancel". When the switch is not possible, the same area shows the reason
  (changed files with the findings template, unavailable releases, missing loader, catalog not
  loaded) and only "Close".
- *Progress:* caption "Removing <mod> (step 2 of 5)", a determinate `ProgressBar` over the steps
  (downloads show the existing download progress text), `Button.Ghost` "Cancel" before the first
  change and "Stop after this step" afterwards.
- *Result:* `InfoBar` Success "Switched to <name>", Warning for stopped, refused or changed plan
  with the done and not-done lists and Finish / Undo / Keep, Danger for recovery required,
  Neutral for cancelled before any change.
- Unavailable actions are disabled with the reason as tooltip and
  `AutomationProperties.HelpText`; new automation IDs follow the `Profile*` prefix. No new token,
  icon or control.

### 7. Security considerations

- No new way to write, move or delete a game file; no use of the repair-only rule; no force,
  skip or overwrite. Every change passes the signed catalog, completed verified download,
  package size/hash/format, eligibility, target validation, per-target lock, journal and
  rollback of the existing operation.
- Profiles grant no authority (tampering at most proposes a signed release); unsigned and
  fixture catalogs never enable a switch.
- Confirmation is binding (records, root digest, catalog revision, entries and hashes);
  re-planned after the downloads; records re-read before every step.
- Input from `profiles.db` is bounded and validated; names reject control, format and
  bidirectional characters (spoofing in confirmations); SQL is parameterised.
- Privacy: no paths, identities or machine data in profiles or switch records; names never
  logged or exported.
- The remaining windows (between steps, other processes, package cache, catalog expiry) are the
  same class as UML-F1 and UML-F3 and are stated in the result instead of being hidden.
- Phase 1 gets a `security-reviewer` pass (orchestration, gate, store, lock file, App commands).

### 7a. Test plan

- **Core unit (scripted services):** name and entry validation theories (length bounds,
  NFC, case-insensitive duplicates, control/format/bidi characters, spaces, hash and SemVer
  formats, 20/64 limits); the difference table including downgrade and replace-package; step
  order; plan binding and `PlanChanged` at confirmation, after downloads and before each step;
  conflicts with a to-be-removed owner accepted, every other advance-check refusal stops before
  any change; busy retry bounds; no step receives a cancellable token; stop after a step;
  every step outcome mapped to a result; record lifecycle (not written means no change; update
  failure stops after the step); Finish and Undo recomputed from records; listener failures;
  unexpected exceptions; IL tests: orchestration only, no `ForRepair`, Launching references no
  profile type, profile store references no installer.
- **Infrastructure:** `profiles.db` create, open, refuse newer schema, garbage and truncated
  file, failing `quick_check`, each invalid field, foreign keys, revision conflicts between two
  store instances, the per-game lock file across two instances, link and junction refusal for
  the folder, WAL/SHM sidecar refusal, and a byte scan of the file for the fixture root path,
  user name and machine name (none present).
- **Installers fixtures with real services** (handle-based file system, SQLite stores, temporary
  fixture games, scripted signed catalog and download queue, as `ModVerificationAndRepairTests`):
  switch A to B with remove, add, update, downgrade and replace; every SHA-256 equals the
  expected state and unowned files are preserved; modified, missing, replaced, hard-linked and
  in-use files stop the switch before any change and stay untouched; a file modified after the
  plan stops at its step (half-switched record, rest unchanged); release not in the catalog,
  other hash, ineligible, unsigned or fixture catalog: nothing changes; packages fetched through
  the queue, failed download; missing loader; destination owned by a removed mod succeeds,
  unmanaged destination refuses; a second installer handle between steps gives `PlanChanged`;
  Finish after a stop reaches the target, Undo restores the before hashes; a crash-host process
  killed between two steps leaves a consistent ownership store, the record reads as interrupted
  at the next start and Finish completes; a tampered `profiles.db` entry cannot install an
  unsigned package.
- **App (`[AvaloniaFact]`/`[AvaloniaTheory]`):** profiles list, create, rename, save-current,
  delete with validation and revision-conflict texts; confirmation lists every change; disabled
  states with reasons; gate in both directions with Remove all mods, repair, verify, per-game
  operations, refresh, registration and Launch; second-window lock text; progress, stop,
  results, interrupted banner with Finish/Undo/Keep; headless clicks on the real overview;
  layout assertions (no text leaves the panel, nothing cut off).
- **Visual catalogue** at 1280 x 800, 1000 x 700 and 760 x 540: empty, list with current
  match, create with validation error, delete confirmation, switch confirmation (all change
  kinds and a download), blocked by changed files, blocked by unavailable release, progress,
  success, stopped half-switched, interrupted after restart, profiles unreadable (about 12
  states, 36 shots); the stored baseline shots of the overview will change (section replaces
  the note) and are refreshed only after owner review.
- **Negative checks** (restored byte-identically afterwards): without the verification
  preflight, without the per-step record re-read, without the hash comparison; each must make
  named tests fail.
- **Real copy** (after owner review): one switch with a removal and an addition of the sample
  mod on `E:\CryostationTestGames`, hashes compared before and after, then Undo.

## Phase 1 effort estimate

For the recommended options (sequential switch, separate `profiles.db`, strict files, no
hand-editing): about **twice the size of UML-F3**. Roughly: Core service, models and
validation 900 to 1,200 lines; profile store and lock 500 to 700; App view models, views and
strings 1,000 to 1,400; tests 2,500 to 3,500 lines with about 220 to 280 new tests and about
36 catalogue shots; docs. In practice two or three implementer sessions, one `security-reviewer`
round with its fixes, and one re-review: about 2 to 3 working days at the pace of UML-F3, plus
the owner review and the real-copy run. An atomic multi-mod transaction (D2 option B) would add
about one more UML-F3-sized block (new transaction kind, planner and commit for several mods,
recovery, crash-host kills at every boundary, an ADR 0006 amendment): about 1.5 to 2 days more.

## Owner decisions before phase 1

- **D1 Storage.** (A) separate `profiles.db` under `%LOCALAPPDATA%\UniversalModLauncher\profiles`;
  (B) new tables in `installations.db` (schema v4); (C) new tables in `launcher.db` (schema v3).
  Recommendation: A, because a corrupt or newer profiles file then disables only profiles and
  can never block uninstall, recovery or the game library.
- **D2 All-or-nothing.** (A) sequential switch, checked in advance, with a recorded half-switched
  state and Finish/Undo/Keep; (B) build a new atomic multi-mod transaction in the installer
  backend first; (C) A now, B later together with the single-transaction repair. Recommendation:
  C.
- **D3 Missing owned files.** (A) stop the switch and point to Repair (strict ADR 0006 rule);
  (B) let the switch's uninstall use the repair-path absent-file exception (second ADR 0006
  amendment). Recommendation: A.
- **D4 Unavailable releases** (not in the signed catalog, other package hash, not eligible).
  (A) the switch is not offered and the entries are named; (B) offer an explicit "switch without
  these n mods"; (C) substitute the newest listed version. Recommendation: A (C never).
- **D5 Downgrades.** (A) allowed when the pinned release is signed and listed, marked "Older
  version" in the confirmation; (B) refused. Recommendation: A.
- **D6 Profile after manual changes.** (A) a profile is a snapshot; it changes only by "Save
  current mods"; (B) the matching profile follows every install and uninstall. Recommendation: A.
- **D7 Editing.** (A) profiles are created only from the current mods (create, rename,
  save-current, delete); (B) also pick mods and versions from the catalog into a profile without
  installing them. Recommendation: A for phase 1.
- **D8 Limits.** Name 1 to 40 characters with the character rules above, 20 profiles per game,
  64 mods per profile; or other values. Recommendation: these values.
- **D9 Unfinished switch and damaged profiles file.** (A) Finish, Undo (only when its own plan
  passes) and Keep, plus an explicit "Start with empty profiles" that renames a damaged file
  aside; (B) Finish only, and a damaged file is left for manual handling. Recommendation: A.
- **D10 Other windows and the running game.** (A) per-game lock file probed by other launcher
  windows, switch not offered while the launcher sees the game running, Launch disabled during
  a switch; (B) rely only on the per-step checks and in-use conflicts. Recommendation: A.

## Phase 1 implementation (2026-11-28)

Implemented and verified headlessly on 2026-11-28 by an implementer session for the lead;
**not reviewed by the owner, not covered by a `security-reviewer` pass, not run against the real
game copies.** No project, package, lock file or project reference was added; nothing was
committed; fixtures were temporary folders only; the visual baseline was not refreshed.

**What exists.** `Launcher.Core.Profiles` (`ProfileModels.cs`: rules, models, `IModProfileStore`,
`IInstalledReleasesSource`; `ModProfileService.cs`; `ProfileSwitch.cs`: plan, result and
`ProfileSwitchService`), `Launcher.Infrastructure.Profiles.SqliteModProfileStore`,
`SqliteInstalledModsSource.GetReleases`, the registration in `AddLauncherInstallations`,
`GameProfilesViewModel` and the Profiles section of `GameOverviewView`, the switch state of
`GameChangeGate`, and `GameLaunchViewModel.LaunchBlockedReason`.

**Where the implementation differs from the text above** (decided in the implementer session,
for the owner's and the lead's review):

- *Binding to the folder.* The plan keeps the registered folder path in memory (never stored)
  and every step requires the registration to be that folder; there is no keyed digest, because
  the plan never leaves the process.
- *Loader.* The loader state is not read separately; the advance check of each installation
  reads it as the install does. With every package already downloaded, that check runs before
  the confirmation; otherwise it runs after the downloads and before the first change.
- *Undo.* "Undo" plans the switch back to the earlier mods; when that plan is not possible the
  confirmation area shows why. The button is not disabled in advance.
- *Not built:* the "Switch not finished" badge on the Installed Mods page (the banner is on the
  game overview only) and the close-window confirmation during a switch (a closed window leaves
  the record running, which the next start shows as interrupted).
- *Other windows.* The gate probes the other windows' switch locks at most every 500 ms; every
  game-changing command reads the gate when it runs, but a button can look enabled until the
  next state change.

**Verified** (Debug, repository root, 2026-11-28): `.\tools\Assert-NoBuildTelemetry.ps1`
passed; `dotnet build UniversalModLauncher.sln` 0 warnings, 0 errors; `dotnet test
UniversalModLauncher.sln`: Core 524, Catalog 1,411, Infrastructure 830, App 538 (+1 opt-in skip),
Installers 270 = **3,573 passed, 1 skipped, 0 failed** (before 3,384; +189). One run before the
last showed `WindowsGameProcessLauncherTests.DisposingTheProcessOrCancellingTheWaitLeavesTheGameRunning`
failing once; it passed alone and in the final full run (launching code, not touched here).
New tests: Core `ProfileRulesTests`, `ModProfileServiceTests`, `ProfileSwitchServiceTests` (83);
Infrastructure `SqliteModProfileStoreTests` (22) and two IL tests
(`ProfilesAndLaunchingDoNotReferenceEachOther`,
`ProfileSwitchIsOrchestrationOverTheExistingInstallAndUninstall`); Installers
`ProfileSwitchTests` (17: real services, file system and stores on a temporary fixture game);
App `ProfilesUiTests` (29) and `VisualCatalogProfileTests` (36 shots); `InstallerIsolationTests`
extended. Negative checks, each restored byte-identically (SHA-256 compared) and rebuilt: without
the file check before the confirmation 4 Core and 3 Installers tests fail; without the records
re-read before each step 1 + 1 fail; without the package-hash comparison 1 + 1 fail; without the
entry check when the profiles file is read 3 Infrastructure tests fail; with the gate ignoring a
running switch 2 App tests fail. Visual catalogue run
`.claude/visual/catalog/20261128-141746-profiles-20261128` (101 PNGs, 36 new
`shell-overview-profiles-*`); compare run: 6 failed, 104 passed, the six shots known since
2026-11-27.

**Not verified:** a real switch on the test game copies; a real download during a switch; a
process killed between two steps (the state it leaves was reproduced directly and is covered);
a second launcher process (two store instances in one process were tested); the controls in a
native window (tooltips, keyboard, screen reader); per-directory case sensitivity.

## Security review fixes (2026-11-28)

The lead's `security-reviewer` pass found no critical, high or medium issue and eight low ones
(L1 to L8) plus five informational items (I1 to I5); verdict "ready for owner review after small fixes". All
of L1 to L8, I2 and I3 were fixed on 2026-11-28. The tests were written with the fixes; a
negative check per fix (below) shows that they fail without it.

| Finding | Fix |
|---|---|
| L1 a folder that is no longer registered read as "everything removed" | `ProfileSwitchService.Ended` maps the "not registered" answer to "records unknown" (null), as the final check does; the view then says the records cannot be read |
| L2 "Start with empty profiles" renamed after any open failure | The store tells damaged content (SQLite header missing, `quick_check` not ok, unexpected schema, SQLite CORRUPT or NOTADB) from a file in use (sharing violation, SQLite BUSY or LOCKED: new state "in use, try again") and from a refused location (link, junction, second hard link, WAL or SHM sidecar, anything that cannot be told apart: new state "refused"). Only damaged content can be reset; the folder and the file are checked for links again immediately before the move |
| L3 a switch in another window blocked every game and not Launch | The other-window probe is per game (`GameChangeGate.IsSwitchRunningElsewhere(gameId)`, `BlocksGameActionsFor`, `BlockedReasonFor`, `CurrentBlockedReasonFor`); every game-specific action (install, uninstall, loader, verify, repair, registration, profiles) reads it for its own game, "Remove all mods" waits for any game, and Launch of that game is disabled with its own reason (App view-model state only). The probe opens the lock file for reading, shared with other probes, and closes it at once; it never creates the file; a folder at the lock path or any other failure counts as "running" (fail closed, that game only) |
| L4 a launch that was still starting did not stop a switch | The switch reads `Launch.IsStarting` as well as the run state |
| L5 a record could be closed under a running switch, and a closed one advanced | "Keep current mods" takes the game's switch lock and closes nothing while it is held (the view says so); `UpdateSwitch` changes only a record that is still running |
| L6 links at the profiles file | The folder is opened as a held root through the installation file system (no link or junction, local fixed NTFS); `profiles.db` and `profiles.db-journal` are held as guard files (one link, no reparse point) for the whole life of every connection, as the installation store does |
| L7 invisible characters in names | Names refuse the Unicode Default_Ignorable code points (including U+034F, the variation selectors, U+E0100 to U+E01EF, U+180B to U+180F, U+17B4/U+17B5 and the Hangul fillers), a leading combining mark, and names without a letter or digit |
| L8 extra objects in the schema | `PRAGMA trusted_schema = OFF`; `sqlite_master` must equal, row for row (type, name, table and SQL), the schema built in memory from the same script; a trigger, view, extra index or changed definition makes the file unreadable |
| I2 a newer file was touched before it was recognised | The SQLite header is read directly before any pragma and before the journal guard is created; a `user_version` above 1 is left byte for byte, with no file created beside it |
| I3 a cancel after the record and before the first step read "stopped, 0 of n" | It is recorded and reported as cancelled (new closed state `Cancelled`) |

Recorded only, no change:

- **I1** The plan is bound to the registered folder path held in memory, compared as text before
  every step. Acceptable for this phase; a possible hardening is to compare the folder's file
  identity as well, as the installation store does.
- **I4** Closed switch records keep the profile name they were started with. Proposed follow-up:
  prune closed records (for example keep the last ten per game) or drop the name when a record
  is closed.
- **I5** Functional limits: profiles belong to a game ID, not to a folder (a moved registration
  applies them to the new folder); mod settings, runtime files, saves, PlayerPrefs, the loader
  and Steam data are shared; no "switch without these mods" option; the download queue is per
  session; the installer refuses packages with mod dependencies, so a switch has no dependency
  order to keep; a switch has at most 128 steps.

Negative checks (each mutation restored byte-identically, SHA-256 compared):
L1 without the mapping 1 Core test fails; L2 with a reset allowed after any failure 1
Infrastructure test fails (a hard-linked journal was renamed; the junction, sidecar and in-use
cases were still refused by the later checks: the link check before the move, the sidecar check
and a move that fails on a held file); L3 with the elsewhere-block global again 2 App tests; L4
without `IsStarting` 1 App test; L5 without `state = 'Running'` 1 Infrastructure test; L6 with
the journal unguarded 2 Infrastructure tests (hard link and symbolic link); L7 without the
ignorable set 4 Core tests; L8 comparing tables only 3 Infrastructure tests (trigger, view,
index); I2 with the header read after the journal guard 2 Infrastructure tests; I3 without the
cancelled branch 1 Core test.

Verified after the fixes (Debug, repository root): `.\tools\Assert-NoBuildTelemetry.ps1`
passed; `dotnet build UniversalModLauncher.sln` 0 warnings, 0 errors; `dotnet test
UniversalModLauncher.sln`: Core 539, Catalog 1,411, Infrastructure 844, App 544 (+1 opt-in skip),
Installers 270 = **3,608 passed, 1 skipped, 0 failed** (before the fixes 3,573; +35:
`SqliteModProfileStoreTests` now 36, `ProfileRulesTests` +13 rows, `ProfileSwitchServiceTests` +2,
`ProfilesUiTests` now 35). Catalogue run
`.claude/visual/catalog/20261128-151749-profiles-fixes-20261128` (101 PNGs): against the previous
profiles run, 91 are byte-identical and 10 differ by at most two levels per channel (the known
one-level noise at the sidebar seam, nothing visible); compare run 6 failed, 104 passed, the six
shots known since 2026-11-27. During the negative checks (not the final verification) a Skul
timing test was running on the PC; see `.claude/autodev/STATE.md`.

## Amendment by ADR 0013, phase 3 (2026-12-05)

Owner decision D2 named the atomic switch as the later step; ADR 0013 (accepted 2026-12-05,
O1 to O9 as recommended) is that step, and its phase 3 is implemented (headless and fixture
tests only; security and owner review open). It narrows section 2, section 4 and the UI sketch:

- **One transaction.** The difference table is unchanged, but the steps are now the entries of
  one batch: Remove (recorded version and hash), Install (an addition; a mod recorded meanwhile
  refuses the batch), Change (update, downgrade, other package). `CheckBatchAsync` replaces the
  per-installation advance check; one `ApplyBatchAsync` replaces the steps. The per-step records
  re-read is replaced by one comparison of the records with the plan before the record is
  written, plus the batch's own comparison of every entry under the game's lock (`PlanChanged`,
  nothing changed).
- **No half-switched state.** A switch is switched, unchanged (refused, rolled back, cancelled
  before staging) or, after an interruption, finished or undone as a whole by the installer's
  recovery ("Recover now"). "When a step refuses midway", "Stop after this step" and the
  `Stopped` outcome no longer occur for new switches; the "can it be all-or-nothing? No."
  paragraph is answered by ADR 0013.
- **Record.** `profiles.db` v2 marks records with `format` 2 (one transaction). Such a record
  left open by an interruption is shown as "interrupted; Cryostation finishes or undoes it before
  the next change" with the records-based summary and offers only "Dismiss" (O6). Records
  written by the step-by-step switch keep Finish, Undo and Keep (D9).
- **Cancellation.** "Cancel" during checking and downloading; from the transaction on it is not
  shown (ADR 0013 O8 honours it only until staging). The progress caption names the phase; the
  bar is indeterminate while the transaction runs.
- **Launch.** Besides a switch, any operation of this window on the game now disables that game's
  Launch (ADR 0013 item 32).
