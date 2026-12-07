# ADR 0013: Atomic multi-mod transaction for repair and profile switch

Status: **Accepted** by the owner on 2026-12-05 with decisions O1 to O9 as recommended (answer to
the lead's multiple-choice question in the Claude Code session); phase 1 (backend only) started
the same day. Written as a design note on 2026-12-05. The owner approved goal UML-F6 on 2026-11-28
(evening, relayed by the lead session): "an atomic multi-mod transaction for repair and profile
switch, design note first". This note is that design. **Phase 1 (backend only) was implemented on
2026-12-05**; see *Implementation notes (phase 1)* at the end. **Phase 2 (repair on one batch and
"Recover now") was implemented the same day**; see *Implementation notes (phase 2)*. The
`security-reviewer` pass found two medium and two low issues, fixed the same day (see the review
follow-up in those notes); the owner has not reviewed phase 2 yet. **Phase 3 (the profile switch
on one batch, and item 32 of the phase 2 follow-up) was implemented the same day**; see
*Implementation notes (phase 3)*; its security review and owner review are open. The owner
decisions O1 to O9 are at the end, each with its recommendation (all accepted as recommended). Accepting this note would
amend ADR 0006 (a new transaction kind in the accepted backend) and narrow ADR 0011 section 2
and decision D2; neither is changed until the owner accepts it.

## Context

Two owner-approved features change several mod installations of one game in one user action:

- **Repair** (UML-F3, ADR 0006 > *Amendment 2026-11-28*): the existing uninstall with the
  repair-only absent-file rule, then the existing install of the same release.
- **Profile switch** (UML-F4, ADR 0011 section 2): up to 64 removals and 64 installs, updates,
  downgrades or package replacements, one after another.

Each step is its own journaled transaction (`BepInExInstaller.Execute`, one
`IInstallationStore.CreateTransaction` row, one `IInstallationStore.Commit`) under its own
`TargetSession`, and the per-target lock is released between two steps. ADR 0006's amendment
records "one transaction instead of two" as an open follow-up, and ADR 0011 decision D2 chose
"sequential now, atomic later together with the single-transaction repair". UML-F5a added a
durable repair note so that an interrupted repair is at least reported.

### What exists today (code references)

All references are to files read for this note on 2026-12-05.

| Piece | Where | What it does |
|---|---|---|
| Target session | `src/Launcher.Installers/InstallationTransactions.cs` > `TargetSession.Open` | Opens the game root and the workspace as held roots, checks same volume and no overlap by file ID, takes `IInstallationStore.AcquireTargetLock(root.Id)`. Disposed at the end of every `Install`, `Uninstall`, `Recover`. |
| Install / update | `BepInExInstaller.Install` | `RecoverUnfinished`, `BepInExPluginDirectory.Open(verifyLoader: true)`, package opened with `FileShare.Read` (`OpenPackage`), size, SHA-256 and manifest (`VerifyPackage`), `ValidatePolicy`, `RequireNotInstalled` decided under the lock, `InstallationPlanner.PlanInstall`, then `Execute`. |
| Advance check | `BepInExInstaller.CheckInstall` | Read-only: same checks with the mod's own records left out and conflicts at the mod's own paths ignored; reports an unfinished journal instead of recovering it. |
| Uninstall | `BepInExInstaller.Uninstall` | `InstallationPlanner.PlanUninstall` (with `releaseAbsentFiles` only from `ModUninstallationRequest.ForRepair`), then `Execute` with an empty commit. |
| Plan | `InstallationPlanner.PlanInstall`, `PlanUninstall`, `AddOperations` | Operations per transaction in the order CreateDirectory, BackupFile, PlaceFile; every owned file to be moved is proven by `VerifyOwnedFile` (file ID, one link, size, SHA-256) and stays held; unmanaged entries are conflicts; `IsProvablyAbsent` / `FindNoLongerAbsent` implement the repair-only rule. |
| Transaction | `BepInExInstaller.Execute` | `CreateTransaction` (state `Preparing`), stage every placement in `workspace\transactions\<id>` and journal its file ID (`Stage`), checkpoint `Staged`, state `Applying`, `Apply` each operation with `Started`/`Done` journal writes around it, `VerifySingleLinks`, checkpoint `BeforeCommit`, `VerifyReleasedFilesAreStillAbsent`, `Commit`, checkpoint `Committed`, `TransactionResolver.Complete` (cleanup); a cleanup failure returns success with `CleanupPending = true`. |
| Recovery | `TransactionResolver.Resolve`, `RollBack`, `Complete` | Committed rows are completed; anything else is rolled back in reverse sequence order from journaled evidence (file ID, size, link count, SHA-256); unprovable undo means `RecoveryRequired`, which blocks the target. `RollBack` picks the game root or `BepInEx\plugins` as the base of the paths by comparing `transaction.ModId` with `IBepInExLoaderStore.TransactionOwnerId`. |
| Store | `src/Launcher.Infrastructure/Installations/SqliteInstallationStore.cs` | Schema v3 (`CurrentSchemaVersion = 3`; v1 tables, v2 loader tables, v3 retained-backup columns). `transactions(id, target_id, mod_id, kind, from_version, to_version, state)`, `transaction_operations(transaction_id, sequence, kind, path, workspace_name, object_id, sha256, size_bytes, status, retain_backup, source_transaction_id, source_workspace_name)`. `Commit` refuses a commit that touches any mod other than the transaction's `mod_id`. A database with a higher `user_version` is refused ("created by a newer version"). `LoadUnfinishedTransactions` parses `kind` and `state` with `Enum.Parse`. |
| Service | `src/Launcher.Infrastructure/Installations/BepInExInstallationService.cs` | `PrepareInstallAsync`: registered folder by file identity, `catalogService.LoadAsync(refresh: false)` with `GrantsInstallAuthority`, release listed for the game, completed download equal to `PackageDownloadRequest.FromRelease`, manifest, records, eligibility; then a new `BepInExInstaller` per call. |
| Repair | `src/Launcher.Core/Installations/ModRepair.cs` > `ModRepairService.RepairAsync`, `RunStepsAsync`, `InstallAsync` | Verify, plan, fetch package, verify and plan again, `CheckInstallAsync`, write the repair note (`BeginRecord`), `UninstallAsync(ModUninstallCommand.ForRepair(...), CancellationToken.None)`, then `InstallAsync` with `RequireNotInstalled = true`, retried on `Busy` up to `BusyInstallAttempts` times `BusyInstallDelay` (0.5 s) apart, then a final verification. |
| Repair note | `src/Launcher.Infrastructure/Installations/FileRepairRecordStore.cs`, `src/Launcher.Core/Installations/RepairRecords.cs` | Held file in `%LOCALAPPDATA%\UniversalModLauncher\repairs\`; held = running, openable = interrupted (`docs/INSTALLATION_SECURITY.md` > *Repair note*). |
| Profile switch | `src/Launcher.Core/Profiles/ProfileSwitch.cs` > `ProfileSwitchService.SwitchAsync`, `RunStepAsync` | Switch lock per game, plan twice, downloads, `CheckInstallsAsync`, `IModProfileStore.BeginSwitch`, then one `UninstallAsync` or `InstallAsync` per change with a records re-read before each (`RecordsMatch`) and `UpdateSwitch` after each; outcomes `StepFailed`, `PlanChanged`, `Stopped`, `ProgressNotRecorded`. |
| Gate | `src/Launcher.App/ViewModels/GameChangeGate.cs` | App-level two-way blocking for Remove all mods, repair and switch, plus other-window probes of the switch lock and the repair note. |
| Crash tests | `tests/Launcher.Installers.Tests/BepInExInstallerCrashTests.cs`, `tests/Launcher.Installers.CrashHost/Program.cs` | `CrashHost.KillAtAsync` starts the crash host with `--block <Checkpoint>[:<sequence>]`, waits for `BLOCKED ...`, kills the process tree, waits until the roots are released; `KillAtEveryBoundary_IsRecoveredByANewProcess` does that for every `Staged`, `OperationStarted`, `DirectoryStagedBeforeIdentity`, `DirectoryMovedBeforeReopen`, `OperationApplied`, `OperationRecorded`, `BeforeCommit` and `Committed` point of an install, update and uninstall, recovers in a new process and compares the tree (kind, SHA-256, file IDs) and the ownership tables; plus kill during rollback, kill during recovery, modified backup after process death, foreign directory after a create intent, busy target from another process, independent targets in parallel. |

### The failure windows

The windows below are the ones the current design cannot close, because the target lock is free
and nothing is journaled across the two steps. Inside each step the existing journal already
guarantees "all or nothing" for that one mod.

**Repair** (`ModRepairService.RunStepsAsync`):

| # | Window | Cause | State left | Today's mitigation |
|---|---|---|---|---|
| R1 | after `UninstallAsync` returned success, before `InstallAsync` commits | **process exit** (crash, kill, closed window, sign-out) | mod uninstalled: its files gone, its records gone | the repair note survives; next start shows "Repair interrupted" with a read-only "Verify files" (UML-F5a) |
| R2 | same | **power loss** | as R1; the uninstall's own commit is durable as far as SQLite `synchronous=FULL` and NTFS metadata journaling reach (power loss never tested, ADR 0006 consequences) | as R1, if the note's flush reached the disk (unverified) |
| R3 | between the two `TargetSession`s | **another launcher window or another program** takes the lock or changes the folder: installs the mod (`RequireNotInstalled` refuses), places an unmanaged file at a destination (conflict), holds the lock longer than 20 x 0.5 s (`Busy`), deletes or rewrites the cached package (the package is not held between `CheckInstallAsync` and `InstallAsync`), the signed catalog expires (`PrepareInstallAsync` refuses) | mod uninstalled, or installed by someone else | result texts say so; nothing is retried except `Busy` |
| R4 | after the uninstall's `Commit`, in `TransactionResolver.Complete` | **pending cleanup**: a workspace entry that is not the journaled object (`DeleteJournaledWorkspaceFile`, `RemoveTransactionDirectory` returns `NotEmpty`) | uninstall reports success with `CleanupPending`; the install's `RecoverUnfinished` tries the cleanup again, fails, and returns `RecoveryRequired`: mod uninstalled, target blocked until the cleanup works | the repair result reports the pending cleanup |

**Profile switch** (`ProfileSwitchService.SwitchAsync`, loop over `plan.Changes`): the same four
classes, once between every pair of steps (up to 127 gaps for 128 steps):

| # | Window | Cause | State left |
|---|---|---|---|
| S1 | between steps k and k+1 | process exit | k of n changes made; record `Running` with a free lock reads as interrupted |
| S2 | same | power loss | as S1, durability of the record and the journal unverified |
| S3 | same | another window or program: records differ (`PlanChanged`), a file becomes in use (game started outside the launcher), busy longer than the bounded retry, package cache changed, catalog expired | k of n changes, record `Failed` |
| S4 | after step k's commit | `CleanupPending`: step k+1 is refused with `RecoveryRequired` | k of n, record `Failed`, target blocked |
| S5 | after step k succeeded | `UpdateSwitch` fails | k of n, outcome `ProgressNotRecorded`; the record says fewer steps than were made |

Both features handle these windows honestly (records, banners, Finish/Undo/Keep), but the game
can end in a state the user never chose. That is what this note proposes to remove.

## Decision (proposed)

### 1. A batch transaction

A new transaction kind **`Batch`**: one journaled transaction under **one `TargetSession`**
(one per-target lock, held from planning to the end of cleanup), with the operations of several
mods, **one ownership commit** in one SQLite transaction, and the existing recovery. A batch is
made of entries:

| Entry | Meaning | Planned as |
|---|---|---|
| `Remove(modId)` | uninstall a recorded mod | `PlanUninstall` with the strict rules (never the absent-file rule) |
| `Install(modId, version, package)` | add a mod that is not recorded (`RequireNotInstalled` implied) | `PlanInstall` |
| `Change(modId, version, package)` | update, downgrade or replace the package of a recorded mod | `PlanInstall` against the mod's records (the existing `Update` planning, `Kept` files stay held) |
| `Repair(modId, version, package)` | the repair of one damaged mod (owner decision O2) | `PlanUninstall(releaseAbsentFiles: true)` plus `PlanInstall` of the same release, in one transaction |

Rules for a batch:

- **Two shapes only.** A repair batch has exactly one `Repair` entry and nothing else. A switch
  batch has only `Remove`, `Install` and `Change` entries. A batch never contains the loader
  (`IBepInExLoaderStore.TransactionOwnerId` is never an entry), and "Remove all mods"
  (`ManagedModRemovalService`) keeps its sequential uninstalls; moving it to a batch is not
  proposed here.
- **Unique mod IDs.** At most one entry per mod ID. Limits: owner decision O4.
- **`Repair` is reachable only from `ModRepairService`**, through a factory with a private
  setter as `ModUninstallCommand.ForRepair` is today; the IL test
  `LaunchingArchitectureTests.OnlyTheRepairPathCanAskForTheAbsentFileRule` is extended to the
  batch command, and `ProfileSwitchService` can create only the other three kinds.

### 2. Planning: the whole batch is validated before the first change

Inside the one `TargetSession`, before `CreateTransaction`:

1. `RecoverUnfinished(session)`; any result other than success refuses the batch (unchanged
   rule: unfinished transactions are resolved before any further change to a target).
2. `BepInExPluginDirectory.Open(session.Root, verifyLoader: true)` **once**; the loader version
   it reads is the one every package's `bepinex` constraint is judged against
   (`ValidatePolicy`), and it cannot change through the launcher while the lock is held.
3. **Every package opened and held** with `FileShare.Read` (`OpenPackage`) for the whole
   batch, then size, SHA-256 and manifest checked (`VerifyPackage`) and the policy checked
   (`ValidatePolicy`). This closes the R3 gap "the package is not held between the advance check
   and the install".
4. Records read once (`LoadTarget`); every `Remove` must be recorded, every `Install` must not
   be, every `Change` and `Repair` must be recorded with the version and package SHA-256 the
   caller confirmed (a mismatch refuses the batch: `PlanChanged`, nothing changed).
5. **Combined plan** (new `InstallationPlanner.PlanBatch`, built from the existing
   `PlanUninstall`, `PlanInstall` and `VerifyOwnedFile`, sharing one `DirectoryHandles` so that
   every directory is opened once and held):
   - Every owned file a `Remove`, `Change` (replaced or dropped file) or `Repair` moves away
     is proven unchanged and held, exactly as today.
   - A destination of an `Install`, `Change` or `Repair` that is **currently owned** is accepted
     only when the batch itself backs that file up first (its owner is removed, or its owner is
     changed and the new release no longer has that path, or it is the repaired mod's own file).
     Otherwise it is `OwnedByOtherMod`, as today. This generalises the filter that
     `BepInExInstaller.CheckInstall` already applies to the mod's own paths.
   - A destination that is **unmanaged** (exists, not owned) is a conflict, as today.
   - Two entries that place the same destination (by `RelativePaths.Key`, i.e. the package
     collision key) are a conflict (new kind, for example `DuplicateDestinationInBatch`).
   - A path that would change from a file of one mod to a directory of another in the same
     batch is refused in phase 1 (owner decision O9).
   - Directories: a created directory is planned once for the batch, with the same
     stage-journal-move-reopen sequence as today; created-directory records stay target-level
     (`created_directories` has no mod column) and are cleaned up after the commit by the
     existing `RemoveEmptyCreatedDirectories`.
6. **All or nothing before the first change:** any conflict, rejection or limit in any entry
   refuses the whole batch with every conflict listed per mod; nothing is journaled, staged or
   moved. A modified owned file therefore stops a switch or a repair before anything changes,
   never halfway.

### 3. Journal format and versioning

Proposed **schema v4** of `installations.db` (owner decision O3), applied by
`SqliteInstallationStore.InitializeSchema` in one SQLite transaction, like v2 and v3:

```sql
ALTER TABLE transactions ADD COLUMN format INTEGER NOT NULL DEFAULT 1;
ALTER TABLE transaction_operations ADD COLUMN mod_id TEXT NULL;
CREATE TABLE transaction_mods (
    transaction_id INTEGER NOT NULL REFERENCES transactions (id),
    mod_id TEXT NOT NULL,
    role TEXT NOT NULL,                 -- Remove | Install | Change | Repair
    from_version TEXT NULL,
    from_package_sha256 TEXT NULL,
    to_version TEXT NULL,
    to_package_sha256 TEXT NULL,
    release_absent INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (transaction_id, mod_id)
);
PRAGMA user_version = 4;
```

- **Format 1** is every row written before v4 and every single-mod transaction written after it
  (install, update, uninstall, loader): unchanged columns, `mod_id` of the operations NULL,
  resolved by the existing `TransactionResolver` without any change.
- **Format 2** is a batch: `transactions.kind = 'Batch'`, `transactions.mod_id` is a reserved
  owner ID such as `@cryostation:batch` (it cannot collide with a mod: `StableId.Pattern` is
  `^[a-z0-9]+(?:-[a-z0-9]+)*$`, so `@` and `:` never occur in a mod ID; it must also differ from
  `@cryostation:bepinex-loader`, because `TransactionResolver.RollBack` dispatches on that value
  to choose the root instead of `BepInEx\plugins`), `from_version`/`to_version` NULL, one
  `transaction_mods` row per entry, and every operation carries the `mod_id` it belongs to.
  Sequences are unique across the whole batch, so the existing workspace names (`d<n>.dir`,
  `b<n>.bak`, `s<n>.stage`) do not collide.
- The resolver needs no batch-specific undo: rollback and completion are per operation and in
  reverse sequence order already. What it gains is validation: a format-2 row whose
  `transaction_mods` is missing, whose operations name a mod not listed, or whose owner ID is
  not the reserved one, is `RecoveryRequired` (fail closed, journal kept).
- `IInstallationStore` gains `CreateBatchTransaction(targetId, entries, operations)` and
  `CommitBatch(transactionId, BatchCommit)`. `CommitBatch` refuses unless the row is a format-2
  `Applying` transaction and the commit changes **exactly** the mods in `transaction_mods`,
  each in its role (a `Remove` leaves no `installed_mods` or `owned_files` row; `Install`,
  `Change` and `Repair` leave exactly one `installed_mods` row with the journaled `to_version`
  and `to_package_sha256` and only `owned_files` rows of that mod). It never touches the loader
  tables. The existing `Commit` keeps its "own mod only" rule for format 1.

**Migration of existing journals.** v3 to v4 is additive; no existing row is rewritten.
An interrupted v3 transaction (any state, any checkpoint) stays format 1 and is recovered by the
unchanged resolver on the next operation, exactly as before the upgrade. The migration itself
runs inside one SQLite transaction under the existing guards (held database and journal files,
truncate journal, `synchronous=FULL`), so a crash during it leaves v3.

**Downgrade.** A launcher built before v4 refuses a v4 database ("created by a newer version")
and therefore refuses every install, uninstall and recovery until the newer launcher is used
again. That is explicit and fails closed. The alternative (stay at v3 and only add the table and
the `Batch` kind) would let an older launcher work while no batch is unfinished, but an
unfinished batch would then fail only by accident (`Enum.Parse` of `Batch` in
`LoadUnfinishedTransactions` throws, which the service maps to a generic refusal). See O3.

### 4. Staging, order of operations, commit

`Execute` is generalised (or a sibling `ExecuteBatch` added) with the same structure:

1. `CreateBatchTransaction` (state `Preparing`), transaction folder created.
2. **Staging of every placement of every entry** in that folder, each in an exclusively held
   file, flushed, hashed again, its file ID journaled (`Stage`, unchanged). Checkpoint `Staged`.
   Nothing in the game has changed yet; a failure or a cancellation here (owner decision O8)
   rolls back to "nothing changed". Free space for the staged bytes is checked before staging
   (O4); today no free-space check exists (no `GetDiskFreeSpace` or `AvailableFreeSpace` call in
   `src/`).
3. State `Applying`. Operations in one sequence: **all CreateDirectory, then all BackupFile of
   every entry, then all PlaceFile of every entry**, each journaled `Started` before and `Done`
   after as today (`Apply`, unchanged, including the re-verification of every backup's file ID,
   size, link count and SHA-256 immediately before it moves). Removals therefore free every path
   before any addition is placed, which is the order ADR 0011 section 2 step 6 uses between
   transactions.
4. `VerifySingleLinks` over every staged, kept and backed-up file of the batch. Checkpoint
   `BeforeCommit`.
5. **Absence re-proof, adjusted.** `VerifyReleasedFilesAreStillAbsent` applies only to released
   absent paths that the batch does **not** place again. For a repair, the absent paths are placed
   again by the same batch, so at `BeforeCommit` they hold the launcher's staged files; their
   proof is the `PlaceFile` move itself, which does not replace an existing entry (the native
   rename in `WindowsInstallationFileSystem` clears its `FILE_RENAME_INFORMATION` buffer and does
   not set `ReplaceIfExists`: read in code for this note, to be pinned by a test in phase 1),
   plus the journaled file ID and the link check of step 4. Something that appeared at such a
   path makes the move fail and the batch roll back.
6. **One ownership commit** (`CommitBatch`): every mod's rows replaced, removed or inserted, the
   created directories recorded, the state set to `Committed`, in one SQLite transaction.
   Checkpoint `Committed`.
7. Cleanup (`TransactionResolver.Complete`, unchanged). A failure leaves the batch committed with
   `CleanupPending = true`: the game is in the target state for every mod; only temporary files
   remain, and the next operation retries the cleanup (and returns `RecoveryRequired` while it
   still cannot), as for every transaction today. **The half-done state of R4 and S4 disappears**:
   a pending cleanup no longer leaves a mod missing.

### 5. Recovery rules

Unchanged, now over one transaction:

- **Backward** (rollback): any state before `Committed` (`Preparing`, `Applying`,
  `RollingBack`, `RecoveryRequired` retried). Every `Started` or `Done` operation is undone in
  reverse sequence order from journaled evidence; a placement is taken back only while it is the
  journaled object; a backup is restored only while it is the journaled object with the
  journaled hash; a created directory is removed only while it is empty and the journaled object.
  Result: every mod of the batch exactly as before, records untouched (the commit never ran).
- **Forward** (completion): `Committed`. Only cleanup; game and records are already the target
  state for every mod.
- **Unprovable** (a foreign file at a restore path, a changed backup, an unreadable entry):
  `RecoveryRequired`, journal kept, target blocked for every further change, as today. This is
  not a silent half state: nothing is committed and the user sees that recovery is required.
- **When it runs:** as today, at the start of the next install, uninstall, loader operation or
  batch on that target (`RecoverUnfinished`). Until then the folder may physically hold a partly
  applied batch, exactly as it may hold a partly applied single transaction today. Owner decision
  O7 proposes making that visible and recoverable on demand.

### 6. Per-target lock and other processes

The batch holds `TargetSession` (and with it `AcquireTargetLock`, the held game root and the held
workspace) from `RecoverUnfinished` to the end of cleanup. Another launcher window gets `Busy`
for the whole batch, never between two of its mods; the bounded `Busy` retry of the callers
remains only for the start of the batch, where `Busy` still means "nothing changed". Other
programs cannot be locked out (they do not use the lock file), but every entry they could touch
is held (owned files to move, kept files, every directory on a path) or checked by a move that
does not replace; what is not held (for example a new unmanaged file in a directory the batch
only reads) is found by the plan or by the failing move, and the batch rolls back.

### 7. Interaction with the loader transaction

- The loader keeps its own transactions (`BepInExLoaderInstaller`, owner ID
  `@cryostation:bepinex-loader`, format 1) on the same journal and the same per-target lock.
  A loader operation and a batch therefore never interleave on one target.
- `RecoverUnfinished` resolves unfinished rows oldest first whatever their owner; a batch row is
  rolled back relative to `BepInEx\plugins` (its owner ID is not the loader's).
- A batch requires the loader state that `BepInExPluginDirectory.Open(verifyLoader: true)`
  requires today; the loader status shown by `BepInExLoaderInstaller.GetStatus` is
  `RecoveryRequired` while a batch row is unfinished, as for any unfinished row.

### 8. Callers: repair and profile switch

**Core contract.** `IModInstallationService` gains `ApplyBatchAsync(ModBatchCommand, ...)` and a
read-only `CheckBatchAsync` (the advance check, generalising `CheckInstallAsync`: everything the
batch checks before it changes anything; no workspace, no transaction, an unfinished journal is
reported, not recovered). As with `CheckInstallAsync`, the default interface implementation
refuses. `BepInExInstallationService` prepares every installing entry with the existing
`PrepareInstallAsync` logic, but with **one** catalog result for the whole batch (one
`LoadAsync(refresh: false)`), eligibility judged against the batch's resulting set of mods, and
one installer call.

**Repair** (`ModRepairService`): verify, plan, fetch, verify and plan again, `CheckBatchAsync`,
then one `ApplyBatchAsync` with one `Repair` entry, then the final verification. R1 to R4 are
closed: an interruption leaves either the damaged-but-installed mod (rolled back) or the repaired
mod (completed); "mod uninstalled after a repair" is no longer an outcome. The outcomes
`ReinstallFailed` and `ReplacedDuringRepair` become unreachable for a batch repair and are
removed with it. *(Phase 2: removed; the failed transaction is the one outcome `RepairFailed`,
told apart by the batch result: rolled back, refused, recovery required, or an unexpected
exception. See Implementation notes (phase 2).)*

**Profile switch** (`ProfileSwitchService`): plan, downloads, plan again, `CheckBatchAsync`,
record, one `ApplyBatchAsync` with every change, final verification. S1 to S5 are closed: the
result is "switched" or "nothing changed" (or `RecoveryRequired`). The per-step records re-read,
`StepsDone`, `Stopped` ("Stop after this step"), `StepFailed` and `ProgressNotRecorded` lose
their meaning; see O6 for the record and the UI.

**`GameChangeGate`** stays: it keeps the launcher's own buttons from producing `Busy` answers
and keeps Launch disabled for the game during a repair or switch. Its repair and switch states
are unchanged; the time during which the target lock is held now covers the whole change.

**Repair note and switch record.** They are no longer needed to describe a half-done state,
because there is none after recovery. They still have two jobs that the journal does not do:
other windows probe them to disable that game's actions and Launch, and they let the next start
say that an operation was interrupted before any recovery has run. Owner decision O6.

### 9. Security invariants that must not weaken

Each is a review item and a test item for every phase:

- **Signed catalog:** every installing entry needs a current signed catalog listing that release
  for the game with exactly the confirmed package SHA-256; unsigned and development-fixture
  catalogs never authorize a batch (`GrantsInstallAuthority`). A batch that only removes needs no
  catalog, as an uninstall does not.
- **Package:** completed download equal to the signed release, size, SHA-256, format and manifest
  checked under the lock, package held open until the batch ends.
- **Ownership:** only files the records list for the entry's mod are moved; unmanaged files are
  never adopted, even with identical content; a destination owned by a mod that the batch does
  not back up is a conflict.
- **Unchanged-file proof:** every moved owned file is proven by file ID, one link, size and
  SHA-256 at planning and again immediately before its move; kept files are held to the commit;
  link counts are checked before the commit.
- **Absent-file rule scope:** only a `Repair` entry, only from `ModRepairService`, only in a
  repair batch; never for `Remove` or `Change`, never in a switch (ADR 0011 D3), never in "Remove
  all mods", never for the loader. The proof of absence (`IsProvablyAbsent`) is unchanged.
- **No force, skip, overwrite or partial batch:** any conflict refuses the whole batch; there is
  no "continue without this mod"; no move replaces an existing entry.
- **Containment:** held, link-rejecting handles below `BepInEx\plugins`; workspace on the game's
  volume, outside the game root, holding the database; local fixed NTFS only.
- **Records:** one commit changes exactly the journaled mods in their journaled roles; the loader
  tables are never touched by a batch.
- **Privacy:** journal rows hold relative paths below the plugin folder, mod IDs, versions and
  hashes, as today; no absolute path, no user or machine name; logs keep game ID, counts and
  outcome codes.

The phase 1 implementation gets a `security-reviewer` pass before the owner review.

### 10. Compatibility with interrupted old-format journals

- A v3 database with **no** unfinished transaction migrates to v4 and behaves as before.
- A v3 database with an **unfinished** single-mod or loader transaction at any checkpoint
  migrates to v4 without touching that row; the next operation resolves it with the unchanged
  resolver, and only then can a batch start (`RecoverUnfinished` first).
- The repair note (format 1 of `RepairRecordRules`) and the `profile_switches` rows written by the
  sequential implementations keep their meaning for interruptions that happened before the
  upgrade: a `Running` switch record whose lock is free still shows "interrupted" with the
  records-based done/not-done lists, and an openable repair note still shows "Repair interrupted".
  Records written by a batch caller carry a marker (for example a new switch state value or a
  record format 2) so the UI can tell the two apart (O6).
- The test-only `gameId:rootId` journals of before Phase 4.1 are still not migrated (ADR 0006).

### 11. Test plan

Crash tests must reach at least the level of `BepInExInstallerCrashTests`: a real crash-host
process killed at every boundary, recovery in a new process, the game tree compared by kind,
SHA-256 and file ID, and the ownership tables compared.

- **Crash host.** A `batch` command in `tests/Launcher.Installers.CrashHost/Program.cs` with
  repeated `--entry` arguments (`remove:<mod>`, `install:<mod>:<version>:<sha256>:<size>:<package>`,
  `change:...`, `repair:...`), the same `--block` and `--fail` options, and the
  `HostObserver` unchanged.
- **Kill at every boundary** (the eight checkpoint kinds of `Boundaries`, every sequence) for at
  least these batches on temporary fixture games, each recovered by a new process: B1 a repair
  with a missing file and an intact file; B2 a repair of a mod whose files are all gone and whose
  created folder was deleted; B3 a switch with one remove, one update, one downgrade, one package
  replacement and one add; B4 a switch whose add places a path freed by its remove; B5 two adds
  only. Before `Committed`: tree, file IDs and records exactly as before, workspace clean after
  recovery, and a retried batch reaches the reference state. At `Committed`: tree and records
  equal a reference state produced by an uninterrupted batch. Heavy rows carry `Category=Slow`;
  one batch row stays in the routine run, as the uninstall row does today.
- **Rollback and recovery:** kill during the rollback of a batch (`--fail BeforeCommit`, block at
  `UndoApplied`); kill during recovery and resume by another process; a backup of mod A modified
  after process death while mod B's files are placed: `RecoveryRequired`, nothing deleted; a
  foreign directory after a create intent; a foreign file placed at a restore path; cleanup
  pending after the commit (every mod in the target state, `CleanupPending` reported, next
  operation retries).
- **Planning (no process kill needed):** every conflict class in one entry refuses the whole batch
  with nothing staged; a destination owned by a mod the batch keeps; a destination freed by a
  remove; two entries with the same destination (also differing only in letter case); a
  file-to-directory change (O9); `RequireNotInstalled` and the confirmed version/hash for each
  entry; limits (O4); free-space refusal; the loader constraint per package; a `Repair` entry in a
  switch batch and a `Remove` with the absent-file flag both impossible (IL and unit).
- **Store and migration:** v3 to v4 with an unfinished format-1 transaction at each checkpoint
  (produced by killing the crash host, then the database rebuilt to the v3 schema and
  `user_version = 3` by the test, then opened by v4 and recovered); a failure injected inside the
  migration leaves v3; a v4 database refused by a store limited to v3 (simulated); `CommitBatch`
  refuses an unlisted mod, a wrong role, a wrong version or hash, a non-`Applying` row, a format-1
  row; a malformed format-2 row is `RecoveryRequired`.
- **Concurrency:** a batch in one process makes the target `Busy` for another process for the
  whole batch (`StartBlockedAsync` at a `PlaceFile` of the second mod); independent targets in
  parallel.
- **Callers:** `ModRepairServiceTests`, `ProfileSwitchServiceTests` (scripted services) and
  `ModVerificationAndRepairTests`, `ProfileSwitchTests` (real services) rewritten for one batch
  call: no outcome leaves a mod uninstalled after a repair or a profile half switched; the IL
  tests `RepairIsOrchestrationOverTheExistingInstallAndUninstall` and
  `ProfileSwitchIsOrchestrationOverTheExistingInstallAndUninstall` adjusted to the batch call;
  App tests for the changed texts and states; catalogue shots for the changed result and
  interrupted states.
- **Negative checks** (each mutation restored byte-identically and compared by SHA-256): batch
  commit allowed to touch an unlisted mod; freed-path rule applied without the backup in the same
  batch; absent-file flag accepted for a switch entry; packages not held; absence re-proof dropped
  for released paths that are not placed again; resolver dispatch using the loader base for a
  batch row. Each must make named tests fail.
- **Real copy** (after owner acceptance and the security review, on `E:\CryostationTestGames`
  only): one repair of a deleted sample-mod file and one switch with a removal and an addition,
  hashes compared before and after.

## Alternatives considered

| Alternative | Gains | Costs and risks | Verdict |
|---|---|---|---|
| **A. Keep two (or n) transactions plus notes** (today, with the UML-F5a repair note and the ADR 0011 switch record) | Built, reviewed and tested; no change to the accepted backend; each step is the proven single-mod transaction | R1 to R4 and S1 to S5 stay; the user can end with a mod missing after a repair or a half-switched game, and must resolve it by Verify, Repair, Finish, Undo or Keep | Fallback if O1 is "no" |
| **B. One session, several journal transactions** (hold one `TargetSession` and its lock across the existing per-mod transactions, one commit each) | Small change; closes the "another launcher window" and `Busy` part of R3/S3; reuses `Execute` unchanged | Does not close process exit, power loss or pending cleanup (R1, R2, R4, S1, S2, S4); still several commits | Not enough for the owner's goal |
| **C. Per-mod transactions with compensations** (a saga: on failure, undo the earlier steps by reinstalling removed mods and uninstalling added ones) | No new transaction kind in the installer | Compensations need the removed releases to be still signed, listed and downloaded, which is not guaranteed (no yanked flag, catalog expiry); a compensation is itself a transaction that can fail or be interrupted, so a saga journal and its own recovery are needed anyway; not atomic, only "eventually undone, if possible"; the window between a step and its compensation stays | Rejected |
| **D. Full-game (or plugin-folder) snapshot and restore** | Conceptually simple | Restoring overwrites or deletes files the launcher cannot prove it owns or that changed after the snapshot, which ADR 0006 forbids; doubles disk use for large folders; links, hard links and in-use files; a Volume Shadow Copy needs administrator rights, which ordinary installation must not require | Rejected |
| **E. Batch transaction (this note)** | One commit; process exit, power loss (to the extent the journal is durable), other launcher windows and pending cleanup can no longer leave a half state; packages held for the whole change; one catalog snapshot; repair and switch lose their half-done outcomes | A new transaction kind, schema v4, a combined planner, crash tests for several batches, rewritten callers and UI states; larger staging footprint; a long-held lock for big switches | Recommended |

## Phases

1. **Phase 0 (this note):** owner decisions O1 to O9; acceptance of the note.
2. **Phase 1, backend only:** schema v4 and migration, `CreateBatchTransaction`, `CommitBatch`,
   resolver validation of format 2, `InstallationPlanner.PlanBatch`, batch execution in
   `BepInExInstaller`, crash-host `batch` command, every test in section 11 except the callers.
   No caller and no UI change; nothing in the App can reach the batch yet. ADR 0006 amendment
   text drafted. `security-reviewer` pass.
3. **Phase 2, repair:** `IModInstallationService.ApplyBatchAsync` and `CheckBatchAsync`,
   `BepInExInstallationService` implementation, `ModRepairService` on one batch, the repair note
   per O6, App texts and catalogue shots, IL tests, docs (`INSTALLATION_SECURITY.md`, ADR 0006
   amendment). `security-reviewer` pass; owner review.
4. **Phase 3, profile switch:** `ProfileSwitchService` on one batch, switch record and banner per
   O6, removal of the per-step outcomes, App and catalogue, ADR 0011 update. `security-reviewer`
   pass; owner review.
5. **Phase 4:** real-copy runs on the isolated test copies, `PROJECT_STATE.md` and vault update.

**Effort.** ADR 0011 estimated the atomic transaction at "about one more UML-F3-sized block ...
about 1.5 to 2 days more". With the migration, the combined planner, five crash-test batches and
two callers, this note estimates about **2 to 3 working days** of implementer sessions plus two or
three security-review rounds and the owner reviews (an estimate, not measured). The crash tests
add run time: each boundary of each batch costs one killed and one recovering process, so B3
alone (about a dozen operations) is on the order of fifty process pairs; actual times are
unmeasured.

## Consequences

- A repair or a profile switch either happens completely or not at all, after recovery. What can
  still go wrong is visible and blocking (`RecoveryRequired`), never a silent partial state.
- The backend gains a transaction kind that every future installer change must keep covered by
  crash tests; `installations.db` moves to schema v4, which older launchers refuse.
- A large switch holds the target lock longer and stages every package before the first change:
  more temporary disk space on the game's volume (bounded by O4) and a longer time in which other
  windows get `Busy` for that game.
- The sequential orchestration code in `ModRepairService` and `ProfileSwitchService` is replaced,
  not kept beside the batch (O5).
- "Remove all mods" stays sequential and keeps its documented stop-and-report behaviour.

## Not verified for this note

- **Power loss.** Durability of a batch across power loss rests on SQLite `synchronous=FULL`,
  truncate journaling, the staged-file `Flush` and NTFS metadata journaling; the existing
  transactions were never tested for power loss (ADR 0006), and this design does not change
  that.
- **Rename without replace.** Read in `WindowsSecureFile.MoveTo` / `WindowsSecureDirectory.MoveTo`
  (the buffer is cleared and `ReplaceIfExists` is not set in the lines read); not run for this
  note. Phase 1 must pin it with a test because the repair's absence proof relies on it.
- **Resource use of a 128-entry batch.** Held handles (kept files, backups, directories, packages:
  potentially thousands under the package limit of 2,048 entries per package) and staging size
  (up to 1 GiB uncompressed per package) were not measured; the limits in O4 are proposals.
- **Eligibility against the target set.** ADR 0011 says the switch judges eligibility against the
  target set; the batch preparation would reuse that rule. The current implementation of that
  judgement in `ProfileSwitchService` was not re-read for this note.
- **App behaviour at start with an unfinished batch.** How the overview learns of an unfinished
  journal without the loader status read (which takes the target lock) is a proposal (O7), not
  checked against the current view models.
- Crash-test run times and the effort estimate.

## Open owner decisions

- **O1 Build it.** (A) build the batch transaction in phases 1 to 3 as described; (B) keep the
  current sequential design with the repair note and the switch record (alternative A);
  (C) build only phase 1 and the repair (phase 2), keep the sequential switch. Recommendation: A.
- **O2 Shape of a repair.** (A) the existing repair uninstall (absent-file rule unchanged) and the
  existing install of the same release in one batch: every file is backed up and placed again;
  the amended rule keeps its exact scope and proof; (B) a new "repair plan" that keeps intact
  files and places only the missing ones: fewer moves, but the amended rule changes form (an
  absent file's record is replaced instead of released) and needs a second ADR 0006 amendment.
  Recommendation: A.
- **O3 Journal versioning.** (A) schema v4 with explicit refusal by older launchers; (B) additive
  changes at v3, so an older launcher keeps working unless a batch is unfinished (then it fails by
  accident, not by design). Recommendation: A (no launcher version has been released yet, so a
  downgrade is hypothetical, and an explicit refusal is testable).
- **O4 Limits.** Proposed: at most 128 entries (ADR 0011 D8: 64 removals plus 64 installs), at
  most 8,192 operations, at most 2 GiB of staged bytes, and free space on the game's volume of at
  least the staged bytes plus 256 MiB, checked before staging; a batch beyond a limit is refused
  with the reason and nothing changed. Recommendation: these values, revisited after phase 1
  measurements.
- **O5 Sequential fallback.** (A) no fallback: a batch that cannot be planned is refused with its
  reasons, and the sequential code paths are removed; (B) keep the sequential switch as an
  explicit, warned "switch step by step" option for batches over the limits. Recommendation: A.
- **O6 Repair note and switch record.** (A) keep both as UI and cross-window records: written
  before the batch, held while it runs (other windows' probes and Launch blocking unchanged),
  removed or closed after it; after an interruption they show "interrupted; Cryostation will undo
  or finish it at the next change" with the records-based result, and the switch's Finish and Undo
  are replaced by Dismiss for batch records; (B) drop both and rely on the journal alone.
  Recommendation: A.
- **O7 Recovery trigger.** (A) unchanged: recovery runs at the next operation on that game only;
  (B) the game overview also shows "An interrupted change is recorded" with "Recover now" (calls
  the existing recovery through a new Core contract) and Launch of that game is disabled (App
  view-model state only, as for a switch) while an unfinished journal exists; no recovery runs
  automatically at launcher start. Recommendation: B, because a partly applied folder should not
  be launched.
- **O8 Cancellation.** (A) "Cancel" is honoured until staging has finished (`Staged`), which rolls
  back with nothing changed; afterwards the batch runs to its end; (B) no cancellation after the
  confirmation. Recommendation: A.
- **O9 A path that changes kind inside one batch** (a removed mod's file where an added mod needs
  a directory, or the reverse). (A) refuse in phase 1 with a named conflict; (B) order backups
  before directory creation and plan freed paths as absent, with its own crash tests.
  Recommendation: A (rare; the single-mod update already refuses the same case).

### Owner decisions after the native checks (2026-12-05, asked as multiple choice by the lead)

- **D1 (items 26, 33):** an unknown or unreadable recovery state keeps Launch blocked with the
  "could not check" notice. Confirmed as built.
- **D2 (item 26, known limit):** add a "Check again" button to the "could not check" notice
  that reads the state again on demand. No timer re-read. Built 2026-12-05 (notes below).
- **D3 (item 35):** a Danger or "not recovered" result stays until a read finds nothing
  recorded; only the Success result clears at the next operation. Confirmed as built.
- **D4 (native check A3):** a profile switch that needs the signed catalog loads and verifies it
  itself (same pipeline and signature checks as Browse Mods; nothing weakened) instead of asking
  the user to open Browse Mods. Built 2026-12-05 (notes below).
- **D5 (native check A3):** a switch note names mods by their display name even when the catalog
  is not loaded (the profile keeps each mod's display name). Built 2026-12-05 (notes below).
- **D6 (item 31):** the cross-window gap between the launch-path read and the start is accepted.
- **D7 (phase 3 notes):** a `profiles.db` written by a newer version disables profiles only;
  install, repair and launch keep working and nothing is overwritten. Confirmed as built.

### Implementation notes for D2, D4 and D5 (2026-12-05, implementer session)

Evidence level: build and automated headless tests only, plus headless catalogue renders at
1280 x 800, 1000 x 700 and 760 x 540; no native capture, no app launch, no game. Not reviewed by
`security-reviewer` yet; not accepted by the owner.

**D2, Check again (built).** `InstallationRecoveryViewModel` gains `CheckAgainCommand`,
`CanCheckAgain`, `CheckAgainHelp`, `IsCheckingAgain` and `CheckAgainRunningText`. A click runs
one more read through `ReadInTurnAsync` (numbered results, the 15 s limit, the UI-thread check), so
an older answer can never replace a newer one. The button is disabled while any read of this
window is queued or running (`_readsInFlight`), while a recovery runs, while records cannot be
read, and while the gate blocks the game; the reason is its tooltip and help text. Only a definite
NothingRecorded removes the notice and enables Launch; busy or unreadable keeps it; Recorded shows
the "An interrupted change is recorded" banner. No timer. View: the uncertain `InfoBar` plus a
`WrapPanel` with `Button.Secondary` "Check again" (`InstallationRecoveryCheckAgainButton`) and a
`caption secondary` (`InstallationRecoveryCheckAgainProgress`). Tests:
`InstallationRecoveryTests.CheckAgainReadsOnceMoreAndOnlyNothingRecordedReleasesLaunch` (4 cases:
busy then nothing recorded, busy again, unreadable again, recorded),
`CheckAgainIsDisabledWhileAReadIsInFlightOrTheGateBlocksTheGame`,
`TheCouldNotCheckNoticeHasCheckAgainAndAClickThatFindsNothingEnablesLaunch` (headless click);
render `shell-overview-recovery-check-again-running-*`. Negative checks: removing the in-flight
guard failed 1 test; making the command a no-op failed 6; both restored with matching SHA-256.

**D4, the switch loads the signed catalog (built).** `ProfileSwitchService.BuildPlanAsync` reports
the new phase `LoadingCatalog` and calls `ICatalogService.LoadAsync(refresh: false)` when a switch
that installs finds no catalog loaded: the same service, download, signature verification, trust
roots and cache as Browse Mods. The snapshot is used only when `Trust.GrantsInstallAuthority()`
and a snapshot exists, the rule of the installer. What decides is the trust of the result, not how
it was obtained: a catalog kept from the cache after a failed refresh is refused only when it is
not currently signed; one that is still signed plans, exactly as the installer accepts it. Anything
else (offline, signature that does not verify, rollback, a cache after a failure that is not
signed, unsigned, fixture, no source, an unexpected exception) gives `SignedCatalogRequired` with the load result in `ProfileSwitchPlan.CatalogLoad`, before any
check, download, switch record or transaction. A cancellation of the caller is passed on. A switch
that only removes never loads the catalog. Nothing in the catalog pipeline, its URL, its trust
roots or its cache changed. The App shows "Loading the signed catalog…" as the planning caption
and, for a failed load, "This switch installs mods, which needs the signed catalog, and Cryostation
could not load it: <catalog failure text> Check for Updates tries to load it again." Tests:
`ProfileSwitchServiceTests.ASwitchThatInstallsLoadsTheSignedCatalogItselfWhenNoneIsLoaded`,
`ASwitchWhoseCatalogLoadGivesNoSignedCatalogIsRefusedAndChangesNothing` (7 kinds);
`ProfileSwitchCatalogLoadTests` (Infrastructure, the real `CatalogService` against an in-process
stub server and a test ECDSA key: impostor key, expired, malformed and offline refused with no
installer call, download or store write; a valid signature plans); `ProfilesUiTests.WhileTheSwitchLoadsTheSignedCatalogTheCaptionSaysSo`,
`ASwitchWhoseCatalogLoadFailedSaysWhyAndCannotBeConfirmed` (5 kinds); renders
`shell-overview-profiles-switch-loading-catalog-*` and `-switch-catalog-failed-*`. Negative checks:
dropping the trust check failed 4 Core and 2 Installers tests; not loading failed 8 Core and 5
Infrastructure tests; both restored with matching SHA-256.

**D5, display names without the catalog (built).** No existing store kept display names, so
`profiles.db` moves to version 3 with one added table `mod_names (game_id, mod_id, display_name,
PRIMARY KEY (game_id, mod_id))`. The migration follows item 34: the version is read again under
BEGIN IMMEDIATE with the exact layout of each version (1, 2, 3) and applied once (0 creates 1 to 3,
1 runs 2 and 3, 2 runs 3); a file above version 3 is a newer file and disables profiles only (D7).
Names come only from a catalog that grants install authority: `ProfileSwitchService` keeps the
names of the record's before and target mods with the switch record in the same transaction
(`IModProfileStore.BeginSwitch(record, modNames)`; other mods are dropped), and
`ModProfileService` keeps the names of a created or re-saved profile's mods from the session's
already loaded signed catalog (`RememberModNames`, best effort: a failure leaves the saved profile
saved; it never loads the catalog). Each name follows the repair note's mod-name rule (1 to 128
characters, no control, format or direction characters, no unpaired surrogate, no edge spaces) on
write and again on read, a mod ID must be a stable ID, and at most 2048 names are kept per game.
`GameProfilesViewModel.Title` shows the session catalog's name, else the kept name, else the ID,
in change rows, the unfinished-switch note, progress, blocked and result texts. Names are display
text only: never part of a path, an entry, the plan binding or any comparison. Tests:
`SqliteModProfileStoreTests.AVersionTwoFileIsMigratedToVersionThreeAndKeepsItsProfilesAndRecords`,
`TwoStoresThatBothFindTheFileUnmigratedCreateOrMigrateItOnceAndBothStayUsable` (now from versions
0, 1 and 2), `AVersionThreeFileWithoutTheNamesTableOrAVersionTwoFileWithItIsUnreadable`,
`ASwitchRecordKeepsTheNamesOfItsOwnModsAndLaterNamesReplaceThem`,
`ANameThatFailsItsChecksWhenReadIsLeftOut` (4 tampers), `TheNamesOfAGameAreLimited`; the newer-file
test now uses version 4; `ProfileSwitchServiceTests.TheSwitchRecordKeepsTheSignedCatalogsNamesOfItsOwnModsOnly`,
`ACatalogThatIsNotSignedGivesTheSwitchRecordNoNames` (2); `ModProfileServiceTests.ASavedProfileKeepsTheSignedCatalogsNamesOfItsMods`,
`NoNamesAreKeptWithoutASignedCatalogOrASavedProfile` (4), `ANameThatCannotBeKeptDoesNotFailTheSavedProfile`,
`TheKeptNamesArePassedOnWithTheProfiles`; `ProfilesUiTests.TheInterruptedSwitchNoteNamesItsModsWithTheKeptNamesWithoutACatalog`
(step by step and one transaction), `TheSwitchPlanNamesItsModsWithTheKeptNamesWithoutACatalog`
(with and without catalog titles); render `shell-overview-profiles-interrupted-transaction-kept-names-*`.
Negative checks (each restored with matching SHA-256): no migration from version 2 failed 2
tests; keeping names of other mods with the record failed 1; no name check on read failed 2;
no kept-name fallback in the view model failed 4.

**Open for the owner.** (a) D4: a failed load is not retried by the switch; the message points to
Check for Updates, which refreshes. (b) D5: names are kept only from a signed catalog (a fixture or
unsigned catalog never writes names) and only when a switch starts or a profile is saved, so a
profile saved before version 3 shows IDs until it is saved again or switched to. (c) D5: names are
a per-game table, not columns on the profile entries, so the entry equality used for matching is
unchanged. (d) The order of named mods in a note follows the mod IDs, not the names.

Final checks: `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln`: 4,232 passed and 1 opt-in skip (Core 625, Catalog 1,411, Infrastructure 1,038, App 759 + 1 skip, Installers 399; baseline before these decisions 4,171 + 1 skip).

### Security review of D2/D4/D5 (2026-12-05)

`security-reviewer` found no critical, high or medium finding in D4 (the switch loads the signed
catalog) and D5 (`profiles.db` v3 `mod_names`). The low and informational findings are fixed
(implementer session; evidence level: build and automated headless tests plus headless catalogue
renders; no native capture, no app launch, no game, no network; not accepted by the owner).

- **LOW-1, names above U+FFFF.** `RepairRecordRules.IsValidModName` (also `ProfileRules.IsValidModName`,
  so repair notes and kept names share it) skipped every check for a surrogate pair, so tags
  (U+E0001, U+E0020 to U+E007F), musical format characters (U+1D173 to U+1D17A), the other
  supplementary format characters, private use of planes 15 and 16, and unassigned code points
  passed. It now decodes each code point with `Rune.DecodeFromUtf16` (an unpaired surrogate is
  rejected, never replaced) and rejects the categories Control, Format, LineSeparator,
  ParagraphSeparator, PrivateUse, Surrogate and OtherNotAssigned, and every default-ignorable code
  point of `ProfileRules.IsDefaultIgnorable` (Hangul fillers U+115F, U+1160, U+3164, U+FFA0,
  variation selectors, and the rest of that set), so a name with an invisible filler is refused
  too. Consequence: a catalog name with a variation selector (for example an emoji written with
  U+FE0F) is no longer kept or written into a repair note; the ID or the catalog's live name is
  shown instead. Tests: `ModRepairServiceTests.TheNoteKeepsOnlyANameThatCanBeShownAsItIsAndWholeSecondsInUtc`
  (six more refused names, one accepted name with U+1F600),
  `SqliteModProfileStoreTests.ANameThatFailsItsChecksWhenReadIsLeftOut` (U+E0041, U+1D173,
  U+F0000, U+3164 added), `ANameWithAnInvisibleOrUnassignedCodePointIsNotWritten` (8 code points,
  through a switch record and a saved profile). Negative checks: skipping code points above
  U+FFFF failed 1 Core and 9 Infrastructure tests; dropping the default-ignorable check failed 1
  Core and 3 Infrastructure tests.
- **LOW-2, a tampered kept name.** A changed `mod_names` row could give mod B the name of mod A in
  the switch confirmation. Now (a) every name that does not come from the live signed catalog is
  shown with its ID, "Name (mod-id)" (`ProfileModNameWithId`), in the change rows, the
  not-restorable note, the interrupted-switch note, blocked, unavailable and result texts;
  (b) the profiles section's delegate is now `SignedCatalogTitle` in `MainWindowViewModel`, which
  returns a name only when the loaded result's `Trust.GrantsInstallAuthority()`; an unsigned or
  fixture catalog never replaces a kept name. That delegate was used only by the profiles section,
  so no other page changed (Installed Mods, details and repair notices keep their own titles);
  (c) `GameProfilesViewModel` asks "does the signed catalog list this mod" explicitly (the delegate
  returns null when not), so a catalog name equal to the ID no longer falls through to a kept
  name; (d) when two different mods of one plan, note or result would show the same text (equal
  after NFKC and upper-casing, or a name equal to another mod's ID), both are shown with their
  IDs. Tests: `ProfilesUiTests.ARemovalOnlyPlanShowsATamperedKeptNameWithItsId` (2 cases),
  `OnlyASignedLoadedCatalogNamesTheModsOfASwitch` (unsigned, fixture, signed, through
  `MainWindowViewModel`), `ASignedCatalogNameEqualToTheIdIsNotReplacedByAKeptName`,
  `TwoModsWithTheSameNameAreBothShownWithTheirIds`; the two D5 kept-name tests and the catalogue
  shot `shell-overview-profiles-interrupted-transaction-kept-names-*` now expect "Frostbound Trials
  (new-mod)". Negative checks: kept names without the ID failed the 4 D5 kept-name cases and
  the removal case where mod A is not in the plan (where both are in the plan, the duplicate rule
  still adds the IDs); accepting an unsigned catalog failed 2; the old fall-through
  failed 1; no duplicate check failed 1.
- **I-1, ADR wording and parity.** The D4 note above now says that a cache after a failure is
  refused only when it is not currently signed. Test:
  `ProfileSwitchServiceTests.ACachedCatalogThatIsStillSignedLetsTheSwitchPlan` (a signed
  `CachedAfterFailure` plans, is checked and switches). Negative check: refusing every
  `CachedAfterFailure` failed it.
- **I-3, planning had no cancellation.** Planning (including the catalog load) held
  `BeginGameOperation` with `CancellationToken.None`. It now has its own token; the planning
  caption gets a `Button.Ghost` "Cancel" (`ProfilePlanningCancelButton`, help text
  `ProfilePlanningCancelHelp`), bound to `CancelSwitchCommand`, enabled by `CanCancelPlanning`. A
  cancel ends the planning with no plan and no result, writes nothing, ends the game's operation
  (Launch and the other actions return); the service already rethrows the caller's
  `OperationCanceledException`, and a plan that arrives after the cancel is discarded. Tests:
  `ProfilesUiTests.CancelWhileTheSwitchLoadsTheCatalogChangesNothingAndReleasesTheGame` (headless
  click, `MainWindowViewModel`), `CancelDuringPlanningEndsTheGamesOperation` (gate); the
  loading-catalog catalogue shot asserts the enabled button and checks the planning area for
  clipping. Negative check: passing `CancellationToken.None` again failed both.
- **I-4, the swallowed load exception.** `LoadCatalogAsync` returned a failed result without any
  trace. Core has no logger (no logging dependency in `Launcher.Core`), so the exception's type
  name travels as `ProfileSwitchPlan.CatalogLoadExceptionType`, as `ProfileSwitchResult.ExceptionType`
  does, and `GameProfilesViewModel` logs "Loading the signed catalog for a profile switch of
  {GameId} failed with {ExceptionType}": the type only, no message, no path. Test: the "throws"
  case of `ASwitchWhoseCatalogLoadGivesNoSignedCatalogIsRefusedAndChangesNothing` asserts the type
  (and null for every other kind). Negative check: dropping the type failed it.
- **Memory, an oversized `mod_names` row.** `ReadModNames` now selects
  `CASE typeof(x) WHEN 'text' THEN substr(x, 1, max + 1) END` for the mod ID (65) and the name
  (129): a text value is cut by SQLite before it becomes a .NET string and still fails its check;
  any other type is read as NULL (never converted to text; a large blob is not materialized
  either). Test: `AnOversizedNameRowIsLeftOutWithoutReadingItWhole` (a 16,000,000-character row is
  left out and one `Load` allocates under 8 MB on the test thread). Negative check: reading the
  name unbounded failed it. SQLite itself still reads the stored value into native memory; only
  the managed copy is bounded.
- **Transaction mode.** Microsoft.Data.Sqlite 10.0.14's `BeginTransaction()` without arguments
  starts `BEGIN IMMEDIATE` (deferred only with `deferred: true`), so the write lock is taken when
  `BeginSwitch` and `RememberModNames` begin, and two stores cannot both count below the 2,048
  cap and insert. No `deferred: false` is needed. Verified empirically rather than from the
  documentation (Context7 had no entry for the package):
  `SqliteModProfileStoreTests.ATransactionWithoutArgumentsTakesTheWriteLockWhenItBegins` (a second
  connection's `BeginTransaction()` is `SQLITE_BUSY` while the first holds one); changing the test
  to `deferred: true` makes it fail, so it guards the default against a package update.

Each mutated file was restored and matched its SHA-256 from before the negative checks.

Final checks: `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln`: 4,256 passed and 1 opt-in skip (Core 626, Catalog 1,411,
Infrastructure 1,052, App 768 + 1 skip, Installers 399; before this review 4,232 + 1 skip).

## Implementation notes (phase 1)

Implemented on 2026-12-05 (implementer session); reviewed by `security-reviewer` the same day (no
critical, high or medium finding; the low and informational items are fixed, items 13 to 19);
not accepted by the owner. Evidence level: build and automated tests on temporary fixture games only;
no native, real-copy or power-loss check. Nothing in the App or in any caller reaches the batch.

**What exists.**

| Piece | Where |
|---|---|
| Kind, roles, limits, journal and commit records, request and command entries | `src/Launcher.Core/Installations/BatchTransactions.cs` (`ModBatchEntryRole`, `ModBatchLimits`, `BatchTransactionMod`, `BatchModCommit`, `BatchCommit`, `ModBatchRequestEntry`, `ModBatchRequest`, `ModBatchCommandEntry`, `ModBatchCommand`); `InstallationTransactionKind.Batch`; `InstallationOperation.ModId`; `InstallationTransaction.Format` / `BatchMods` |
| Store contract | `IInstallationStore.BatchTransactionOwnerId` (`@cryostation:batch`), `CreateBatchTransaction`, `CommitBatch` |
| Core service contract | `IModInstallationService.ApplyBatchAsync`, `CheckBatchAsync`: default interface members that refuse (as `CheckInstallAsync`); `BepInExInstallationService` does not implement them yet |
| Conflicts | `InstallationConflictKind.DuplicateDestinationInBatch`, `PathKindChangeInBatch`; `InstallationConflict.EntryModId` names the entry a conflict was found for |
| Schema v4 | `SqliteInstallationStore.InitializeSchema` (v3 to v4 in one SQLite transaction, exactly the SQL of section 3), `CreateBatchTransaction`, `CommitBatch`, `LoadUnfinishedTransactions` (reads `format`, `transaction_mods`, operation `mod_id`) |
| Plan | `InstallationPlanner.PlanBatch`; the uninstall collection moved from `PlanUninstall` into the private `CollectUninstall`, used by `PlanUninstall` and `PlanBatch` |
| Execution | `BepInExInstaller.ApplyBatch`, `CheckBatch`, `PrepareBatch`, `RequireBatchLimits`, `ExecuteBatch`; `Stage` split so that one staging loop serves one archive or several |
| Recovery | `TransactionResolver.Resolve` + `IsWellFormed` (format validation); rollback and completion unchanged |
| Crash host | `batch` command with repeated `--entry` (`tests/Launcher.Installers.CrashHost/Program.cs`, `BatchEntries.Parse`) |

**Decisions made in code (the safer option where the note was open).**

1. **Core contracts in phase 1.** The lead asked for `ApplyBatchAsync` / `CheckBatchAsync` now.
   They are added as refusing default members only; the service implementation (one catalog
   snapshot, downloads, eligibility against the resulting set) stays in phase 2, so no caller can
   reach the batch yet.
2. **Confirmed release for every recorded entry.** Section 2 step 4 asks for the confirmed version
   and package SHA-256 for `Change` and `Repair`. `Remove` carries them too, and a mismatch refuses
   the batch. Since the review fixes (L5, below) the refusal is the typed outcome
   `InstallationOutcome.PlanChanged`, also for an `Install` entry whose mod is recorded by now.
3. **Loader.** `BepInExPluginDirectory.Open(verifyLoader: true)` once for every batch, as written,
   also for a batch that only removes (a single uninstall does not verify the loader).
4. **Malformed rows.** The resolver returns `RecoveryRequired` for a row whose format, owner, kind,
   batch mods or operation owners do not fit together, **without writing its state**: a committed
   but malformed row must never become a row that a later resolver would roll back. Format 1 is
   refused when it carries the batch kind, owner, `transaction_mods` rows or operation mod IDs;
   format 2 when the owner is not `@cryostation:batch`, the kind is not `Batch`, no mod is listed,
   a mod is listed twice or is the loader, `release_absent` is set on anything but a lone `Repair`,
   or an operation has no mod or an unlisted one; any other format is refused.
5. **Commit checks beyond the note.** `CommitBatch` also requires that the records still say what
   was journaled under the lock (`from_version` and `from_package_sha256` for recorded roles, no
   record for `Install`); it deletes every journaled mod's rows before inserting any, so a path
   freed by one mod can be recorded for another in the same commit. The format-1 `Commit` and
   `CommitLoader` refuse a batch row (an empty single-mod commit could otherwise have marked a
   batch committed); `CreateTransaction` refuses the `Batch` kind, the batch owner ID and
   operations with a mod ID. `CreateBatchTransaction` validates the journaled mods (stable IDs,
   unique, at most 128, role-consistent from/to fields, a repair keeps its release) and that every
   operation names a listed mod with a unique sequence.
6. **Free space (O4).** Queried through `DriveInfo` for the workspace path's root (the workspace is
   at the game volume's root by `WindowsInstallationWorkspaceProvider`); the batch needs staged
   bytes + 256 MiB; a failed query refuses. The query is an injectable constructor parameter of
   `BepInExInstaller` for tests. Limits are checked by `ApplyBatch` and `CheckBatch` after planning,
   before anything is journaled.
7. **Cancellation (O8).** Honoured until the `Staged` checkpoint (rolls back, "cancelled ... every
   change was rolled back"); afterwards the token is not consulted. The single-mod `Execute` is
   unchanged and still checks between operations.
8. **Path kind changes (O9).** `PathKindChangeInBatch` for: an owned file that the batch removes
   where another entry needs a directory; an existing directory with files the batch removes below
   it where another entry needs a file; a file of one entry where another entry needs a directory.
   An existing unrelated file or directory keeps the old kinds (`UnexpectedFile`,
   `UnexpectedDirectory`, `UnmanagedFile`).
9. **Shared directories.** A directory needed by several entries is created once; its operation
   carries the mod ID of the first entry (in request order) that needs it. Created-directory
   records stay target-level.
10. **A file kept by a `Change` that another entry also places** is a `DuplicateDestinationInBatch`
    (both manifests declare it), not a silent keep.
11. **Absence re-proof (section 4 step 5).** `FindNoLongerAbsent` takes the files the batch placed
    (path, placing mod, staged file ID). A released path that **its own mod** placed again is
    proved by `HoldsOnlyThePlacedFile` (review fixes L3 and I1, below); every other released path
    is still proved absent before the commit. With O2 (A) a repair places every recorded file
    again, so for a normal repair every released path takes the placed-file proof.
12. **Repair (O2 A).** Intact files are backed up and placed again (new file IDs, same content).

**Review fixes (2026-12-05, after the phase-1 `security-reviewer` pass: no critical, high or
medium finding; these are its low and informational items).**

13. **L1, unreadable rows.** `LoadUnfinishedTransactions` reads every stored value by storage class
    and parses every enum exactly (`TryParseExact`: a defined member written exactly as its name, so
    `'3'`, `'Install,Uninstall'`, `'install'` and `'Bogus'` are refused where `Enum.Parse` accepted
    or threw). A row with an unreadable header (`kind`, `state`, `format` other than integer 1 or 2,
    `mod_id`), batch mod (`role`, `release_absent`, a NULL role) or operation (`sequence`, `kind`,
    `status`, `size_bytes`, `retain_backup`, a BLOB in a text column) is returned with
    `Format = InstallationTransaction.MalformedFormat` (0) instead of throwing, so the resolver keeps
    it as found (`RecoveryRequired`, nothing written) and the verifier, the loader status and every
    install, uninstall and batch see an unfinished row. `Commit`, `CommitLoader` and `CommitBatch`
    read `format` the same way.
14. **L2, early bound.** `PrepareBatch` reads the records once, compares them with the confirmed
    releases, then bounds the work before planning: the recorded files of every `Remove` first, then,
    after each package is verified and before the next is read, `MinimumWork` of that entry (every
    declared file is placed except a `Change`'s file that the mod already owns at that path with the
    same SHA-256 and size; every recorded file of a `Change` that is not kept so is backed up; a
    repair's backups are not counted). `RequireBatchBound` refuses over 8,192 operations or 2 GiB
    before `PlanBatch` opens or hashes any owned file. For a conflict-free batch the bound equals the
    plan's backups and placements, so it refuses nothing that the exact check (`RequireBatchLimits`,
    kept unchanged after planning) would accept.
15. **L3 and I1, placed-again proof.** For a released path that its own mod placed again,
    `HoldsOnlyThePlacedFile` requires, in the held parent: the placed name is a plain file with the
    staged file ID; the recorded name and the upper- and lower-case forms of both names are absent
    or that same file. In a folder that distinguishes letter case (`fsutil file setCaseSensitiveInfo`,
    possible without elevation on a folder the user owns; the test makes one) an entry at such a
    variant fails the proof and the batch rolls back. A placement by another mod never replaces the
    absence proof. *Limit:* as for the absence proof (`HasNoEntry`), only these case forms are asked
    for; a mixed-case variant (for example `ReadMe.TXT` beside `readme.txt`) in a case-sensitive
    folder is not detected, because `ISecureDirectory` has no enumeration.
16. **L4, one shape for writer and resolver.** `BatchJournalShape.AreValidMods` and
    `AreValidOperations` (Core) are used by `CreateBatchTransaction`, `CommitBatch` (which now also
    reads the operations in its SQLite transaction) and `TransactionResolver.IsWellFormed`: only
    `CreateDirectory` and `PlaceFile` for an installing role, `BackupFile` for a recorded role,
    never `RestoreOriginalFile`, never `retain_backup`, no source transaction or workspace, a
    non-empty path, unique sequences, plus the stable-ID and from/to rules of the mods.
17. **L5, typed plan change.** `InstallationOutcome.PlanChanged` (new, last member) from
    `InstallationPlanChangedException`, for a recorded entry whose release differs and for an
    `Install` of a mod that is recorded by now; `ApplyBatch` and `CheckBatch` alike. Existing App
    switches over `InstallationOutcome` cannot receive it (no caller reaches the batch).
18. **Cleanup after the commit goes through `Resolve`**, so the batch's own cleanup never acts on a
    committed row that no longer has the batch shape (it stays committed, `CleanupPending`).
19. **I4 (pre-existing paths, low risk).** `BepInExInstaller.ValidateRequest` requires a stable mod
    ID (so no owner ID such as the loader's or the batch's) before the package is opened;
    `CreateTransaction` refuses a mod ID that is neither a stable ID nor the loader owner ID (the
    loader creates its rows through it, so it cannot refuse the loader ID itself); the mod `Commit`
    refuses a loader-owned row, which commits only through `CommitLoader`.

**Tests (all on temporary fixture games).** `BatchTransactionTests` (45, in process: the five
batches, fault injection at every journaled point of each batch, commit failure, advance check,
every conflict class, limits, free space, cancellation before and after staging, packages held,
something appearing at a repaired absent path, cleanup pending, recovery first);
`BatchCrashTests` (12: kill at every boundary of B1 to B5, B1 to B4 `Category=Slow`; kill during
rollback; kill during recovery; modified backup of one mod; foreign file at a restore path;
foreign directory after a create intent; busy target for the whole batch; independent targets);
`BatchJournalTests` (13: v3 journal killed at every boundary of an update (Slow) and an uninstall,
rebuilt to v3, migrated untouched and recovered; nine malformed batch rows; a format-1 row with
batch evidence; rollback base is the plugin folder); `SqliteInstallationStoreBatchTests` (36);
`WindowsInstallationFileSystemTests.AMoveNeverReplacesAnExistingFileOrDirectoryOfTheExactName`
(pins "Rename without replace" from *Not verified for this note*); the IL tests
`OnlyTheRepairPathCanAskForTheAbsentFileRule` (extended) and
`TheBatchAdvanceCheckChangesNothingAndTheBatchItselfIsSeenToWrite` (new). Kill points per batch
(each a killed and a recovering process): B1 18, B2 22, B3 40, B4 9, B5 19. Existing tests
adjusted: the newer-schema test now writes `user_version = 5`; the v1 migration fixture also
drops the v4 additions.

**Negative checks** (each mutation built, the named tests failed, the file restored and compared
by SHA-256 as identical): commit of an unlisted mod allowed (1 test failed); owned destination
accepted without a backup in the batch (1); absent-file rule for every entry (1); packages opened
with write sharing (1); absence re-proof skipped for every released path (1); batch rows rolled
back relative to the game root (7); format validation off (10).

**Review-fix tests and negative checks (same day).** `BatchTransactionTests` 45 to 55 (L3:
case-variant in a case-sensitive fixture folder rolls the repair back, and the same repair without
it commits; L2: records alone over the limit refused with no conflict and no free-space query,
bound checked after each manifest before the next package is hashed, bound limits, minimum work
equals the conflict-free plan; I4: four non-stable mod IDs refused first; the placed-again unit test
rewritten for I1); `BatchJournalTests` 13 to 32 (the malformed-row theory gained 12 unreadable
values and 7 shape violations, and now also asserts `CheckBatch`, the verifier, the loader status
and an uninstall answer without throwing, and that every stored value of the row is unchanged);
`SqliteInstallationStoreBatchTests` 36 to 63 (8 more invalid batches, a repair with every operation
kind it has, 16 unreadable values load as `MalformedFormat` and cannot be committed, written values
load with their format, I4 store rules). Negative checks, each restored and SHA-256 identical:
exact enum parse removed (3 store, 1 installer tests failed); unknown role throws again (3, 4);
early bound removed (2); case variants not checked (1); placement by any mod accepted (1); any
operation shape accepted (7, 5); plan change reported as `Rejected` (4); single-mod install without
the stable-ID check (4); store accepts any mod ID and a loader row in the mod commit (1);
`CommitBatch` ignores the operations (6); resolver without the shared shape (10).

**Still open after phase 1.** Phase 2 and 3 (service implementation, callers, O6 records, O7
banner, UI); `security-reviewer` pass; power loss; resource use of a 128-entry batch; real-copy
runs. Phase 2 is below.

## Implementation notes (phase 2)

Implemented on 2026-12-05 (implementer session) with O1 to O9 as recommended. Not reviewed by
`security-reviewer`, not accepted by the owner. Evidence level: build, automated tests on temporary
fixture games, headless Avalonia tests and headless catalogue renders. No app launch, no native
window, no real game copy, no power loss.

**What exists.**

| Piece | Where |
|---|---|
| Batch service | `BepInExInstallationService.ApplyBatchAsync`, `CheckBatchAsync`, `PrepareBatchAsync` (Infrastructure): one `LoadAsync(refresh: false)` for the batch; every installing entry prepared like a single install (signed catalog granting install authority, the release listed for the game with the confirmed SHA-256, the completed download of that release, eligibility); a remove-only batch needs no catalog; one installer call. `CheckBatchAsync` never asks for the workspace. |
| Recovery contract (O7) | `IModInstallationService.CheckRecoveryAsync` (`InstallationRecoveryState`: `NothingRecorded`, `InterruptedChangeRecorded`, `Busy`, `Unavailable`) and `RecoverAsync`, both refusing default members; `BepInExInstaller.CheckRecovery` reads the journal of the registered folder under the lock without recovering; `RecoverAsync` runs the existing `Recover`. |
| Repair | `ModRepairService`: verify, plan, fetch, verify and plan again, `CheckBatchAsync`, the note, one `ApplyBatchAsync` (busy retried 20 times, 500 ms apart), the final verification. `ModRepairStep` is `Checking`, `FetchingPackage`, `Repairing`, `Verifying`; `ModRepairOutcome` lost `ReinstallFailed` and `ReplacedDuringRepair` and gained `RepairFailed`; `ModRepairResult.Batch` replaces the uninstall and install results. |
| Absent-file rule (O5) | Only a batch `Repair` entry. `ModUninstallCommand.ForRepair`, `ModUninstallationRequest.ReleaseAbsentFiles` and the `releaseAbsentFiles` parameter of `PlanUninstall` are removed. |
| Repair note (O6 A) | `RepairRecord.IsOneTransaction`; `FileRepairRecordStore` writes format 2 and still reads format 1; `RepairRecordRules.Create(..., oneTransaction: true)`. |
| App | `InstallationRecoveryViewModel` (banner, "Recover now", result, `LaunchBlockReason`) owned by `GameModsViewModel.Recovery`; `GameOverviewView` area `InstallationRecoveryArea`; `MainWindowViewModel` adds the reason to the Launch block chain; `InstallationResultTexts` (one switch over every `InstallationOutcome`, `PlanChanged` included) shared by the repair and recovery texts; `ModIntegrityViewModel.ShowRepairFailed`; `InterruptedRepairNoticeViewModel` text for a format-2 note. |
| Store hardening | `SqliteInstallationStore.Commit`, `CommitLoader`, `CommitBatch` read `target_id`, `mod_id`, `kind` and `state` by storage class (`TryText`) and refuse a malformed row with `InvalidOperationException`; `TransactionResolver.IsWellFormed` accepts a format-1 row only for a stable mod ID or the loader owner ID. |

**Decisions made in code.**

20. **PlanChanged in a repair** (the records no longer list the confirmed release, from the
    advance check or the transaction) is `NotOffered` with `InstalledVersionChanged`: nothing
    changed and the offer is withdrawn, as for the existing re-verification.
21. **`RepairFailed` is one outcome.** The App tells its cases apart by `ModRepairResult.Batch`:
    `RolledBack` (Warning, "the mod is installed as it was before the repair"), `RecoveryRequired`
    (Danger, points to "Recover now"), `Rejected`, `Busy` after the retries, `Cancelled`,
    `Conflict`, `PlanChanged` (Warning, "nothing was changed"), and an exception (Danger, nothing
    claimed). Every switch over `InstallationOutcome` in the App names every member and throws for
    an unknown value instead of a default branch.
22. **Cancellation (O8).** The caller's token is passed to the batch, which honours it until
    `Staged`. The App's "Cancel" is hidden from the `Repairing` step on (it may no longer be
    honoured), as before for the uninstall.
23. **When the recovery state is read (O7).** When a game's overview opens and when this window's
    game-changing operations end; never at launcher start, never while the gate is closed (the
    read takes the target lock), and nothing recovers automatically. `Busy` or `Unavailable` keep
    the last definite state, so a recorded change keeps Launch blocked. "Recover now" counts as a
    game operation in `GameChangeGate`, so "Remove all mods", a repair and a switch cannot start
    meanwhile; it is disabled with the reason while the game runs. Only Launch is blocked by a
    recorded change; the other mod actions already recover first and stay as they are.
    *(Amended by the security review follow-up below: an unknown state blocks Launch too, a read
    that had to wait for the gate is not dropped, Launch reads again before the start, and a
    running recovery blocks its game's actions.)*
24. **Profile switch untouched.** `GameProfilesViewModel` keeps its own `RecoveryRequired` check;
    `ProfileSwitchService` still uses the single-mod steps (phase 3).

**Tests (all on temporary fixture games or headless).** Core `ModRepairServiceTests` rewritten for
the batch (call order verify, verify, check, apply, verify; busy retries; every non-committed
outcome; exceptions; the format-2 note). Installers `ModVerificationAndRepairTests` (real services:
repair through the batch, busy bounded retries, commit failure rolled back, package gone or catalog
revoked refused, cleanup pending then `CheckRecoveryAsync` / `RecoverAsync`, `PlanChanged` when
another program updates, every not-provably-absent case refused with its conflicts named for the
entry); `BepInExInstallationServiceTests` +4 (remove-only batch without catalog; five refusals of an
installing batch; repair entry checked and applied for the confirmed release only; recovery state
read without recovering and "Recover now" on the registered folder only); `BatchTransactionTests`
+1 (exactly 8,192 recorded operations pass the early bound and reach the exact plan);
`BatchJournalTests` +6 (format-1 owner not a stable ID, five owners; a stable ID still recovers)
and 3 more malformed rows (BLOB in `transactions.mod_id` and `transaction_mods.mod_id`, sequence
above `int.MaxValue`); `BepInExLoaderInstallerTests` +3 (loader install and uninstall refused while a
malformed batch row exists). Infrastructure `SqliteInstallationStoreBatchTests` +15 (5 more
unreadable values: BLOBs in the three `mod_id` columns, two sequences above `int.MaxValue`; 10
commit cases of `Commit`, `CommitLoader`, `CommitBatch` refusing a BLOB target, owner, kind or
state); `FileRepairRecordStoreTests` (format 2 written, format 1 still read). App
`InstallationRecoveryTests` (new), `ModIntegrityTests`, `InterruptedRepairNoticeTests`,
`LaunchUiTests` (+1), `StringsTests`, catalogue shots `overview-recovery-recorded`, `-running`,
`-failed`, `-done`, `overview-repair-rolled-back`, `overview-repair-recovery-required`,
`overview-repair-interrupted-one-transaction` at three widths. IL tests:
`OnlyTheRepairPathCanAskForTheAbsentFileRule` (rewritten), `RepairIsOrchestrationOverTheBatchTransaction`
(renamed), `TheRecoveryStateAndTheBatchCheckAreReadWithoutChangingAnything` (new),
`InstallerIsolationTests` (the App builds no repair entry).

**Negative checks** (each mutation built, the named tests failed, the file restored and compared by
SHA-256 as identical): the format-1 stable-ID rule removed from `IsWellFormed` (5 of the 6
`BatchJournalTests.AFormat1Row*` cases failed); `TryText` decoding a BLOB as text (14 of 78
`SqliteInstallationStoreBatchTests` failed); a repair `PlanChanged` reported as `RepairFailed` (1
Core, 1 Installers); a recorded change not blocking Launch (14 of 48 App recovery, launch and
catalogue tests).

**Security review follow-up (2026-12-05, implementer session).** The `security-reviewer` pass of
phase 2 found two medium and two low issues; all four are fixed. Evidence level: build, automated
tests and headless renders only (no app launch, no native window, no game copy).

25. **M1: a read that waits for the gate is kept.** `InstallationRecoveryViewModel.ReloadAsync`
    returned before it marked the overview as read when this window was changing a game, and the
    end of that change re-read only overviews already read: opening game B while another
    operation ran never read B, and Launch of B stayed enabled. The request is now recorded
    first (`_readRequested`), and the end of this window's changes reads it. A request made while
    a read is in flight is read once more afterwards (`_readAgain`).
26. **M2: unknown is not "nothing recorded", and Launch reads again.** The state has three values:
    unknown, nothing recorded, recorded. Unknown blocks Launch: "checking"
    (`RecoveryLaunchChecking`, tooltip only, no banner, because the read is normally immediate)
    until a definite answer, and "could not check" (`RecoveryLaunchUncertain`) with a Warning
    notice (`InstallationRecoveryUncertain`) when the first read was busy, unavailable or failed.
    A game this service cannot change, or that has no folder, is not blocked. Launch itself reads
    the state again immediately before the game is started: `GameLaunchViewModel.LaunchPrecheck`
    (an App-level `Func<Task<string?>>`, no installation type) is set by `MainWindowViewModel` to
    `InstallationRecoveryViewModel.CheckBeforeLaunchAsync`, which calls the Core
    `CheckRecoveryAsync`. Only `NothingRecorded` lets the launch go ahead; recorded, busy,
    unavailable and an exception withhold it, and the page shows the banner or the notice.
    After that read, what blocks Launch (gate, other windows) is evaluated once more before the
    launch service is called. Launching references no installation type; the
    `LaunchingArchitectureTests` pass unchanged. Known limit: after "could not check" nothing
    reads again on a timer; the end of this window's changes or opening the game again does.
27. **L1: a running recovery blocks its game's actions.** `GameChangeGate.BeginRecovery(gameId)`
    counts a game operation and records the game; `BlocksGameActionsFor(gameId)` is true and
    `BlockedReasonFor` gives `RecoveryBlocksActions` for that game only. Mod details (install,
    update), the installed-mod rows (uninstall), the loader panel and the registration actions
    already read `BlocksGameActionsFor` and now wait; other games and the catalog refresh do not
    (the recovery uses no catalog data).
28. **L2: the repair-entry factories are internal.** `ModBatchCommandEntry.ForRepair` and
    `ModBatchRequestEntry.ForRepair` are `internal`; `Launcher.Core.csproj` grants
    `InternalsVisibleTo` to exactly `Launcher.Infrastructure`, `Launcher.Core.Tests`,
    `Launcher.Installers.Tests` and `Launcher.Installers.CrashHost`. The IL test checks that both
    factories are internal, still have exactly one creator each, and the exact
    `InternalsVisibleTo` list; the App test checks by metadata that the App never names
    `ForRepair`. The ADR 0006 amendment of 2026-12-05 names the batch `Repair` entry as the only
    caller of the absent-file rule.
29. **Tidy.** "Recover now" and a result bar are now 16 px apart (the spacing of the page's other
    stacked bars; the notice and its button stay 8 px apart). A repair result or a verification
    that says "Use Recover now on this page" asks the page to scroll the banner into view once it
    is shown (`ModIntegrityViewModel.RecoveryPointedTo`, `InstallationRecoveryViewModel.AttentionRequested`,
    `GameOverviewView` calls `BringIntoView`). The stale `treatModAsAbsent` and `CheckInstallAsync`
    comments of `BepInExInstallationService` now name the profile switch as the caller.

Tests added or changed: App `InstallationRecoveryTests` (+5 facts, +1 theory of 3: overview opened
while an operation runs, first read busy/unavailable/throwing, read in flight and re-read, recovery
blocks its game at gate level and through the main window, banner brought into view at 760 x 540),
`LaunchUiTests` (+1 theory of 4, +1 fact: launch-path read for recorded, busy, unavailable, nothing
recorded and a throwing read; two tests now read the state first, one asserts the new "checking"
state), `ProfilesUiTests` (two tests read the other game's state first), `ModIntegrityTests` (the
repair needs recovery result raises `RecoveryPointedTo` once), `InstallerIsolationTests` (string
name), catalogue shots `overview-recovery-checking` and `-uncertain` at three widths; Core
`ModRepairServiceTests` and Infrastructure `LaunchingArchitectureTests` (internal factories, exact
`InternalsVisibleTo`). Test doubles: `HeldInstallationService` answers `NothingRecorded`;
`RecoveringInstallationService` can hold or fail a read; `RecoveryStates.Read` reads the state of
games whose overview a test does not open.

Negative checks (each mutation built, the named tests failed, the file restored and compared by
SHA-256 as identical): M1, the read request recorded only after the gate check (1 of 1:
`AnOverviewOpenedWhileAnotherOperationRunsIsReadWhenTheOperationEnds`); M2 unknown state, the
"checking"/"could not check" reason removed (16 of 67 recovery, launch and catalogue tests);
M2 launch path, the `LaunchPrecheck` wiring removed (5 of 5 launch-path cases); L1, the recovery
term removed from `BlocksGameActionsFor` (2 of 2).

Final run: `dotnet build UniversalModLauncher.sln --no-incremental` (0 warnings, 0 errors) and the
unfiltered `dotnet test UniversalModLauncher.sln`: 4,099 passed, 1 opt-in skip (Core 601, Catalog
1,411, Infrastructure 1,015, App 675 + 1 skip, Installers 397).

**Security re-check follow-up (2026-12-05, implementer session).** The `security-reviewer`
re-check of fixes 25 to 29 found one low issue, fixed here, and two limits, recorded here.
Evidence level: build and automated headless tests only (no app launch, no native window, no
game copy).

30. **A stale read no longer overwrites a newer answer.** An overview read that started before
    the launch path's read could end after it with `NothingRecorded` and replace the launch path's
    `Recorded`, `Busy` or `Unavailable`, enabling Launch again; and two reads side by side contend
    for the game's lock, so one of them could report `Busy` and show a spurious "could not
    check". `InstallationRecoveryViewModel` now queues every read of this window behind the
    previous one (`ReadInTurnAsync`: one read at a time, ending in the order they started), and
    each read gets a number when it is queued: a result is applied only if no newer one was
    applied (`_newestApplied`). "Recover now" marks every read queued before it as older than its
    own result. The launch path waits for a read in flight and then reads afresh; it lets the game
    start only for its own applied `NothingRecorded` (fail closed as before). A value of
    `InstallationRecoveryState` that the contract does not define counts as `Unavailable` and is
    logged, instead of throwing out of the read.
31. **Accepted residual risk: cross-process gap between the launch-path read and the start.**
    The launch path reads the state immediately before `IGameLaunchService.LaunchAsync`, but does
    not hold the game's lock across the start: another launcher window (another process) can begin
    a batch, install or uninstall of the same game in that gap, and the game then starts while that
    change runs. Closing it would need the game lock held across the process start, which would
    make launching reference the installer's lock (ADR 0007: launching never references
    installation) and keep the lock while an external process starts. Accepted: the gap is the
    time between one read and the start call within this window; the other window's own
    transaction is journaled and recoverable, and the next read in either window shows it.
32. **Done in phase 3 (2026-12-05): every operation of this window on a game disables that
    game's Launch** (see *Implementation notes (phase 3)*). As written before that change: **Not
    changed: an operation of this window that has not yet taken the game's lock does not
    block Launch.** `GameChangeGate.LaunchBlockReason(gameId)` blocks Launch for a switch or a
    repair of the game and for "Remove all mods", but an install, update, uninstall, loader action
    or verification of the same game only counts in `BeginGameOperation()`, which records no game
    ID. While such an operation holds the lock, the launch-path read reports `Busy` and the game
    is not started; before it takes the lock (preparing, downloading, confirming), the read finds
    nothing recorded and Launch proceeds. Making Launch wait here needs the game ID on every
    `BeginGameOperation` caller (`ModDetailsViewModel`, `BepInExLoaderViewModel`,
    `GameProfilesViewModel`, `ModIntegrityViewModel`, `MainWindowViewModel`) and a per-game term in
    `LaunchBlockReason`; blocking Launch of every game whenever any operation runs would also
    disable unrelated games. Both are outside this follow-up and are left for a decision; until the lock
    is taken, Launch behaves as it did before phase 2.
33. **A read that never ends no longer holds up every later read (2026-12-05, from a security
    look at item 30).** The queue of item 30 made each read wait for the previous one, and a read
    passed `CancellationToken.None` to `CheckRecoveryAsync` (which runs the file work in
    `Task.Run`). A read whose file I/O hung therefore held up every later read of the window,
    including the launch path's: Launch stayed pending with no message (still fail closed, but
    unusable). Each read in `InstallationRecoveryViewModel.ReadAsync` now has a time limit
    (`ReadTimeLimit`, default `DefaultReadTimeLimit` 15 s; internal and settable, so tests use a
    short one; zero or less is rejected). The read gets a token that is cancelled at the limit and
    is awaited with `WaitAsync` on that token, so a read that ignores the token is abandoned as
    well. Expiry is logged and counts as `Unavailable`: Launch waits with "could not check"
    (`RecoveryLaunchUncertain`), as for a failed read. The read's turn then ends, so the next
    queued read starts; the abandoned read's late result is never returned to `Apply`, and a
    later fault of it is observed so it is not reported as unobserved. The abandoned file work may
    still hold the game's lock for a moment, in which case the next read reports `Busy` (also
    "could not check"). Second, the single-caller-thread assumption behind the queue and the
    sequence numbers is now enforced: `ReloadAsync` and `CheckBeforeLaunchAsync` call
    `Dispatcher.UIThread.VerifyAccess()` before anything else and throw `InvalidOperationException`
    synchronously (not inside the returned task) when called off the UI thread. Every test that
    reaches the view model is now an `[AvaloniaFact]` or `[AvaloniaTheory]`: the 13 tests of
    `NavigationTests` were plain `[Fact]`/`[Theory]` and reach `ReloadAsync` through
    `MainWindowViewModel.SetGame`; they were converted (attributes only), because otherwise the
    thread check depended on which thread ran them (one full run before the conversion failed the 9
    navigation tests that open a game with "The calling thread cannot access this object"). Tests added (App): `LaunchUiTests`
    `ALaunchPathReadThatNeverEndsBlocksLaunchAfterTheTimeLimitAndTheNextReadStillWorks`;
    `InstallationRecoveryTests` `AnOverviewReadThatNeverEndsCountsAsCouldNotCheckAndDoesNotHoldUpTheNextRead`,
    `AReadTimeLimitThatIsNotPositiveIsRejected` (theory of 2) and
    `TheReadEntryPointsRefuseCallsOffTheUiThread`. Negative checks (mutation built, the recovery,
    launch and profiles tests run, 122 tests, the file restored and compared by SHA-256 as
    identical): the read awaited without `WaitAsync` (2 of 122 failed: both never-ending-read
    tests); the two `VerifyAccess` calls removed (1 of 122: `TheReadEntryPointsRefuseCallsOffTheUiThread`).
    Final run: `dotnet build UniversalModLauncher.sln --no-incremental` (0 warnings, 0 errors) and
    the unfiltered `dotnet test UniversalModLauncher.sln`: 4,158 passed, 1 opt-in skip (Core 607,
    Catalog 1,411, Infrastructure 1,022, App 719 + 1 skip, Installers 399).
    Evidence level: build and automated headless tests only. Not changed: a "could not check"
    state is still not read again on a timer (see *Still open*).
35. **The "recovered" result no longer stays for the rest of the session (q35, 2026-12-05, from a
    native check).** After "Recover now" succeeded, the Success bar "The interrupted change was
    recovered ... Launch is available again" was still shown after a later repair and after the
    path was forgotten or another location chosen. `InstallationRecoveryViewModel` now withdraws a
    result (only the result: what is recorded, the reads, the "could not check" state and Launch
    blocking are unchanged) when: the overview opens again (`ReloadAsync(clearResult: true)` from
    `MainWindowViewModel.SetGame`, as before, now covered by a test); the registered folder
    differs from the one the recovery ran on (`Refresh`, which the registration change reaches
    through `GameModsViewModel.RefreshInstallationAvailability`; a re-registration of the same
    folder keeps it); and, for the Success result only, when the next operation of this window on
    the game starts (`GameChangeGate.GameOperationGamesChanged` with `IsGameOperationRunningFor`,
    so also a repair or other operation whose game is not known; an operation of another game and
    the recovery's own operation do not). A Danger or "not recovered" result stays until a read
    finds nothing recorded, as before. Tests added (App, `InstallationRecoveryTests`):
    `TheRecoveredResultIsWithdrawnWhenTheNextOperationOfThisGameStarts` (theory of 4: operation,
    repair, repair of an unknown game, switch; also checks the bar is still shown right after the
    recovery and after another game's operation), `AFailedRecoveryResultIsNotWithdrawnByTheNextOperation`,
    `TheRecoveredResultIsWithdrawnWhenTheGamesLocationChanges` (theory of 2: another location,
    forget path; result bar and recovery area no longer visible in the window),
    `TheRecoveredResultStaysWhenTheRegisteredFolderIsUnchanged`,
    `TheRecoveredResultIsWithdrawnWhenTheOverviewIsOpenedAgain`. Negative checks (mutation built,
    `InstallationRecoveryTests` run, the file restored and compared by SHA-256 as identical): the
    `GameOperationGamesChanged` subscription removed (4 failed: the operation theory); the folder
    comparison in `Refresh` disabled (2: the location theory); `clearResult: false` in `SetGame`
    (1: the overview test). No visible state was added (the withdrawn state is the overview
    without the bar); the `shell-overview-recovery-*` headless renders were re-rendered and the
    `-done` frames reviewed. Final run: `dotnet build UniversalModLauncher.sln --no-incremental`
    (0 warnings, 0 errors) and the unfiltered `dotnet test UniversalModLauncher.sln`: 4,171
    passed, 1 opt-in skip (Core 607, Catalog 1,411, Infrastructure 1,024, App 730 + 1 skip,
    Installers 399). The first unfiltered run had one intermittent failure outside this change,
    `Launcher.Infrastructure.Tests.Launching.WindowsGameProcessLauncherTests.DisposingTheProcessOrCancellingTheWaitLeavesTheGameRunning`
    (225 ms; passed alone three times and in the second full run; cause not known).
    Evidence level: build and automated headless tests only; no native capture.

Tests added: App `LaunchUiTests` +4 facts and +1 theory of 2
(`ALaunchPathReadWithAnUndefinedValueDoesNotStartTheGame`,
`ALaunchPrecheckThatThrowsNeverCallsTheLaunchService` at once and after an await,
`AnOlderOverviewReadThatEndsLastDoesNotReleaseLaunchAfterTheLaunchPathFoundARecordedChange`,
`TheLaunchPathReadWaitsForAReadInFlightInsteadOfFindingTheGameBusy`), `InstallationRecoveryTests`
+1 theory of 2 (`ARecoveryWhoseGateListenerThrowsLeavesNothingCounted`, when the recovery starts
and when it ends). `RecoveringInstallationService` gained a per-read script, a simulated lock
(`ReadsTakeTheLock`: a read beside another reports `Busy`) and `MaxConcurrentChecks`.

Negative checks (each mutation built, the focused recovery, launch and profiles tests run, the
file restored and compared by SHA-256 as identical): reads no longer queued (1 of 97 failed:
`TheLaunchPathReadWaitsForAReadInFlightInsteadOfFindingTheGameBusy`; the numbering alone still
kept the stale result out); reads not queued and the numbering removed (2 of 97 failed, adding
`AnOlderOverviewReadThatEndsLastDoesNotReleaseLaunchAfterTheLaunchPathFoundARecordedChange`); an
undefined value not mapped to `Unavailable` (1 of 97: `ALaunchPathReadWithAnUndefinedValueDoesNotStartTheGame`).

Final run: `dotnet build UniversalModLauncher.sln --no-incremental` (0 warnings, 0 errors) and the
unfiltered `dotnet test UniversalModLauncher.sln`: 4,106 passed, 1 opt-in skip (Core 601, Catalog
1,411, Infrastructure 1,015, App 682 + 1 skip, Installers 397).

**Still open.** A `security-reviewer` look at fix 30; owner review of phase 2; power loss; resource use of a 128-entry batch; real-copy runs; a native capture
of the new states; whether a "could not check" state should be read again on a timer.

## Implementation notes (phase 3)

**Phase 3 (the profile switch on one batch) was implemented on 2026-12-05**, headless and against
temporary fixture games only. Not yet reviewed by the `security-reviewer` or the owner. Item 32
of the phase 2 follow-up was decided and built in the same change (below).

**Service.** `ProfileSwitchService.SwitchAsync`: switch lock, plan again, downloads, plan again,
then `BatchFor` builds one `ModBatchCommand` from the plan (`Remove` with the recorded version
and package SHA-256, `Install` for an addition, `Change` for an update, a downgrade or another
package of the same version; never `ForRepair`, which stays internal to Core), then
`CheckBatchAsync` (read-only), then the records are read again and must still be the plan's
"before" list (a mod the switch keeps is not an entry of the batch, so the batch would not see
it change), then the record is written, then **one** `ApplyBatchAsync` with the caller's token
(honoured until the files are staged, O8). A `Busy` answer, which changes nothing, is tried
again (`BusyAttempts` 20, `BusyDelay` 0.5 s, as for a repair). `PlanAsync` checks the whole
batch in advance when every package is already downloaded (`InstallCheckFailed`, with
`CheckFailureModId` only when the refusal names exactly one entry). `CheckInstallAsync`,
`InstallAsync` and `UninstallAsync` are no longer called; the per-step re-read, `StepsDone`,
`Stopped`, `StepFailed`, `ProgressNotRecorded` and `ProfileSwitchStepFailure` are removed (O5).
`ProfileSwitchProgress` is now `(Phase, Total)`; `ProfileSwitchResult` carries the transaction's
`InstallationResult` (`Batch`) and `GameWasChanged` is "the transaction committed".

| Transaction result | Switch outcome | Record |
|---|---|---|
| `Succeeded`, records afterwards equal the target | `Switched` / `SwitchedWithFindings` / `SwitchedUnconfirmed` | `Completed` |
| `Succeeded`, records afterwards differ (changed by others) | `PlanChanged`, `GameWasChanged` true | `Completed`, last outcome `PlanChanged` (was `Failed`; item 34) |
| `PlanChanged` (explicitly handled) | `PlanChanged`, nothing changed | `NotApplied` |
| `Cancelled` | `Cancelled` | `Cancelled` |
| `Rejected`, `Conflict`, `Busy` (after the retries), `RolledBack` | `SwitchFailed`, nothing changed | `NotApplied` |
| `RecoveryRequired` | `SwitchFailed` | `Failed` (stays open until recovered) |
| an exception | `SwitchFailed` with `ExceptionType`, nothing claimed | `Failed` (stays open) |
| an undefined value | throws (no default branch) | |

**Record and banner (O6 A).** `profiles.db` schema v2 adds `profile_switches.format`
(`1` step by step, `2` one transaction; a v1 file is migrated in its own SQLite transaction and
its records read as step by step; the layout check knows both versions exactly; any other format
value makes the record damaged; a v3 file is "newer" and disables only profiles).
`ProfileSwitchRecord.IsOneTransaction` and the closed state `ProfileSwitchState.NotApplied` are
new. A one-transaction record that is still open after a restart shows "The switch is one
change, so the game is never left half switched: Cryostation finishes or undoes it before the
next change to this game (or with Recover now, when this page shows it). By the records now:
…" and offers only **Dismiss** (closes the record, changes nothing; `ShowDismiss`,
`ProfileDismissButton`). Finish and Undo stay for records of the old step-by-step switch.

**App.** Progress per phase; while the transaction runs the bar is indeterminate and the caption
is "Making all n changes together…". **Cancel is hidden from the transaction on** (checking and
downloading only), as for a repair (phase 2 decision 22): O8 honours the token only until
staging, so a visible Cancel could not promise anything. Results are one exhaustive switch over
`ProfileSwitchOutcome` and, for `SwitchFailed`, over `InstallationOutcome`; an undefined value
throws (decision 21). The installer's message comes first (`InstallationResultTexts.Message`),
then: rolled back "The mods are installed as they were before the switch." (Warning); refused
"Nothing was changed." (Warning); recovery required "Use Recover now on this page." (Danger); an
exception "The switch was not finished" (Danger; whether the transaction committed is unknown).
**The old `== RecoveryRequired` check** in `GameProfilesViewModel` (Danger only for exactly that
step outcome, Warning for every other failure, including an exception without a result) is
replaced by that switch; recovery required and an unknown failure also raise
`RecoveryPointedTo`, which scrolls to "Recover now" (`GameModsViewModel`), as the repair does. A
commit followed by records that differ is "Switched to x, then changed again" with the
records-based done and not-done text and the mods others added ("Also installed now: …").

**Item 32 (done).** `GameChangeGate.BeginGameOperation(gameId)` now requires the game ID at every
caller (`ModDetailsViewModel`, `BepInExLoaderViewModel` ×3, `GameProfilesViewModel`,
`ModIntegrityViewModel`, `MainWindowViewModel`), counts operations per game
(`IsGameOperationRunningFor`) and raises `GameOperationGamesChanged` when a game starts or stops
having one; `MainWindowViewModel` refreshes Launch of every game on it. `LaunchBlockReason(gameId)`
returns "Cryostation is changing or checking the mods of this game in this window. Launch the
game when that has finished." while any operation of this window runs on that game (after the
switch, repair and Remove-all reasons); other games stay launchable. A repair begun without a
game ID still blocks every game's Launch. A listener that throws leaves nothing counted (begin)
or the operation ended (end), as before.

**Crash test.** The crash host runs the switch's own batch (Remove, Change, Install) beside an
open one-transaction switch record and is killed at `BeforeCommit` and at `Committed`; a new
store reports the record as interrupted and one-transaction, no switch is offered before
recovery, recovery in a new process restores the exact previous hashes or reaches the target
hashes, and Dismiss changes nothing.

**Tests.** Core `ProfileSwitchServiceTests` rewritten for the batch (one apply, entry roles and
recorded hashes, never `Repair`, the caller's token, record before the transaction and of
format 2, every transaction outcome to outcome and record state, exception without its message,
cancellation before the record and between record and transaction, bounded busy retries, a kept
mod changed after the check, a commit followed by other changes, an unregistered folder after
the commit, progress phases, undo); `ProfileTestDoubles.ScriptedMods` scripts the batch.
Infrastructure: `SqliteModProfileStoreTests` +3 facts and 4 tamper rows (format read back,
v1-to-v2 migration with an old open record, a v2 layout without the column and a v1 layout with
it refused, format 3, 0, 2.5 and text damaged), the newer-version test moved to v3;
`LaunchingArchitectureTests.ProfileSwitchIsOneBatchTransactionOfTheInstallationService`
(replaces `ProfileSwitchIsOrchestrationOverTheExistingInstallAndUninstall`: `ApplyBatchAsync`,
`CheckBatchAsync` and the three public entry factories are called; `InstallAsync`,
`UninstallAsync`, `CheckInstallAsync`, the single-mod commands and `ForRepair` are not).
Installers `ProfileSwitchTests` (19: real services; a file edited after the last check makes the
transaction change nothing; another window removing an entry's mod gives `PlanChanged` with
nothing changed; another window adding an unrelated mod is reported after the commit; the crash
theory above). App: `ProfilesUiTests` (outcome theory of 19 rows with messages and the recovery
pointer, the transaction phase without Cancel, Dismiss for a one-transaction record, a failing
recovery listener, the mods added by others), `LaunchUiTests` +3 (item 32 both directions, a
failing listener, a held verification in the main window disabling only that game's Launch),
`BeginGameOperation(gameId)` in the recovery, integrity and Remove-all tests, and
`VisualCatalogProfileTests` with six new shots (`switch-downloading`, `switch-rolled-back`,
`switch-recovery`, `switch-changed-after`, `interrupted-transaction`, the progress shot now the
transaction) at 1280 x 800, 1000 x 700 and 760 x 540, reviewed as PNGs; `switch-stopped` is gone.

**Negative checks** (each mutation built, the named test classes run, the file restored and
compared by SHA-256 as identical): recovery required shown as Warning (2 failed:
`EveryOutcomeIsShownWithoutClaimingMoreThanHappened` row, `AFailingRecoveryListenerDoesNotHideTheResult`);
no per-game Launch term (2: `AnyOperationOfThisWindowOnAGameDisablesLaunchOfThatGameOnly`,
`LaunchOfAGameWaitsForAVerificationOfItsModsInThisWindowAndOtherGamesAreUnaffected`); record
format not read back (4: the store test, both crash rows, the commit-then-changed installer
test); transaction `PlanChanged` mapped to `SwitchFailed` (2: the Core outcome row and the
installer `PlanChanged` test); Cancel shown during the transaction (5: both phase rows, the
overview click test, the catalogue progress rows); removals dropped from the transaction
(14 across Core, Installers and the IL test).

**Final run.** `dotnet build UniversalModLauncher.sln --no-incremental` (0 warnings, 0 errors) and the
unfiltered `dotnet test UniversalModLauncher.sln`: 4,153 passed, 1 opt-in skip (Core 607, Catalog
1,411, Infrastructure 1,022, App 714 + 1 skip, Installers 399); no intermittent failure.

**Not verified.** No native capture, no real-copy run (owner paused runtime testing), no second
real launcher process, no power loss. The indeterminate bar is rendered headless as a static
frame. The `security-reviewer` pass and the owner review of phase 3 are open.

### Phase 3 follow-up (security review, 2026-12-05)

The `security-reviewer` pass of phase 3 found three low-risk items; all are fixed, headless and
against temporary fixtures only.

34. **Security review of phase 3: migration race, committed switch left open, begin rollback.**
    - **L1, two processes migrating one file.** `InitializeSchema` read `user_version` and the
      layout before any write lock, so two launcher processes that both found the same v1
      `profiles.db` both ran `ALTER TABLE`; the second got SQLite error 1 (duplicate column),
      which `Classify` maps to `Refused`, and profiles stayed unavailable in that process until
      reopened (the same for two processes creating an empty file). Now a current (v2) file is
      only read, as before; a new or v1 file takes the write lock first (`BEGIN IMMEDIATE`,
      `BeginTransaction(deferred: false)`), reads the version and the exact layout again under
      it (`ReadKnownSchemaVersion`), and creates or migrates only what it then finds, so a file
      another process migrated meanwhile is used as it is. Every check of the read before
      (newer version, unexpected objects, exact layout) is repeated under the lock. The opening
      sequence of ADR 0006's amendment (held root and guard files, header read before SQLite,
      exclusive locking for the first read, hot journal rolled back in place, truncate journal,
      `quick_check`) is unchanged and runs before this step. Internal
      `BeforeSchemaWriteLock` (test seam, unset in the app) runs between the two reads.
      Test: `SqliteModProfileStoreTests.TwoStoresThatBothFindTheFileUnmigratedCreateOrMigrateItOnceAndBothStayUsable`
      (v1 with an old open record, and an empty file): a second store migrates or creates the
      file from inside the first store's gap; both load `Available`, the file is v2 with one
      `format` column, the old record reads back intact as step by step, and both stores write
      and see each other's profiles.
    - **L2, a committed switch left open.** A switch whose transaction committed but whose
      records then differed (changed by others, or the folder no longer registered) was written
      as `Failed`, which is an open state; after a restart the page said Cryostation "finishes or
      undoes" a switch that had nothing left to finish. The record is now closed as `Completed`
      with last outcome `PlanChanged` whenever the transaction committed; the in-session result
      ("Switched to x, then changed again", the records-based text and "Also installed now") is
      unchanged. Tests: Core `RecordsChangedByOthersAfterTheCommitAreReportedNotHidden` (record
      state and last outcome, `RecordClosed`, no open or damaged record on reload) and
      `AFolderThatIsNoLongerRegisteredAfterTheCommitIsReportedAsUnknownNotAsDone`; Installers
      `AnotherInstallerAddingAModOutsideTheSwitchIsReportedAfterTheCommitNotHidden` (a new
      store and `ModProfileService` on the same file: no open switch, not damaged,
      `IsInterrupted` false, so no banner; the stored row is `Completed/PlanChanged/2`).
    - **L3, a listener not told the begin was undone.** When a `GameOperationsChanged` listener
      had heard "started" and a `GameOperationGamesChanged` listener then threw, the counters
      were rolled back but the first listener never heard that nothing runs. `BeginOperation` now
      tells, after the rollback, every event it had already raised (`GameOperationsChanged`
      when no operation is left, `GameOperationGamesChanged` when the game has none left), once,
      never from inside that telling (a listener that begins and fails again does not recurse),
      and a listener that throws then does not replace the original exception, which the caller
      still receives. Tests: `LaunchUiTests.AListenerToldThatAnOperationStartedIsToldItEndedWhenALaterListenerFails`,
      `ABeginUndoneWhileTellingAnEarlierUndoDoesNotRecurse`. Accepted residual: a listener that
      begins a new operation from inside that telling and fails again is not told a second time
      (it can read `IsGameOperationRunning`, which is correct).
    - **Intermittent App failure seen once.** `ModIntegrityTests.AChangedFileBlocksTheRepairAndTheExplanationNamesItAndSaysWhatTheUserCanDo`
      (1 ms; passed alone three times). It is an `[AvaloniaFact]`; the only plain `[Fact]` of its
      class (`TheGateCountsARepairAsAGameOperationAndReleasesBothEvenWhenAListenerFails`) creates
      only a `GameChangeGate`, which references no Avalonia type and no dispatcher, so no test
      was converted. Not reproduced; the cause is not known.

    **Negative checks** (each mutation built, the named classes run, the file restored and
    compared by SHA-256 as identical): migration using the version read before the lock (2
    failed: both rows of the race theory); the committed-then-changed record written as `Failed`
    again (3: the two Core tests above and the Installers test); the re-telling after an undone
    begin removed (2: both new `LaunchUiTests`); the recursion guard removed (1:
    `ABeginUndoneWhileTellingAnEarlierUndoDoesNotRecurse`).

    **Final run.** `dotnet build UniversalModLauncher.sln --no-incremental` (0 warnings, 0 errors)
    and the unfiltered `dotnet test UniversalModLauncher.sln`: 4,162 passed, 1 opt-in skip (Core
    607, Catalog 1,411, Infrastructure 1,024, App 721 + 1 skip, Installers 399); no intermittent
    failure. Not verified: a second real launcher process, a native capture, a real-copy run
    (runtime testing paused by the owner).

## Amendment 2026-12-07: patcher files in a batch (ADR 0015 phase 2)

- **Section 3 (resolver dispatch):** the dispatch on the owner ID is unchanged: the loader owner
  rolls back relative to the game root; every other row (single-mod or batch) is rolled back below
  the held `BepInEx` folder, and each operation is located by its own base (`plugins` below
  `BepInEx\plugins`, `bepinex` below `BepInEx`, always `patchers/...`). A journal operation whose
  base does not fit its owner (a loader operation not in `plugins`, a patcher operation outside
  `patchers/<modId>` of its mod) is malformed and is kept for recovery, never guessed.
- **Section 7 (keys):** batch destination keys, `MinimumWork` and the "same path" comparisons use
  the located path, so a plugins path and a `patchers` path never collide, even with the same
  base-relative text. Two entries that place patcher DLLs of the same name are refused
  (`DuplicatePatcherElsewhere`); destinations of two entries cannot be equal, because each mod is
  confined to `patchers/<modId>`.
- **Section 9:** *Containment*: held, link-rejecting handles below `BepInEx\plugins` and
  `BepInEx\patchers`, through the held `BepInEx` handle; the read-only listing of `patchers` is
  bounded (4,096 entries, depth 16) and never follows a link. *Privacy*: journal rows hold the base
  and a relative path below it; nothing else changes. `CommitBatch` still changes exactly the
  journaled mods: a patcher row of an unlisted mod, or of another mod, is refused.

Details: ADR 0015 > *Phase 2 implementation notes*.
