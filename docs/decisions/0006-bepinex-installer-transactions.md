# ADR 0006: BepInEx installer transactions

Status: accepted for Phase 4 (test-only backend) by the owner on 2026-11-02,
after the Phase 4.1 remediation, with the limitations recorded below.

## Phase 4.1 remediation

The acceptance review found five issues. The owner-approved remediation
reopens a created directory after its move and rejects it unless its file ID
equals the journaled staged ID (a `DirectoryMovedBeforeReopen` checkpoint
separates the two steps); keys targets by the game root's identity alone;
rejects a workspace that equals, contains, or lies inside the game root, or
that does not hold the database, by comparing held-handle file IDs; and
deletes post-commit workspace files only while their file ID and size match
the journal. A drive-root handle must represent the actual volume root to
avoid an incomplete ancestor chain from a mapped subdirectory. Unexpected
cleanup entries are preserved with visible pending recovery, not silently
completed. Recovery depending on the workspace surviving, and extra hard
links to backups, are recorded as consequences below. The Release suite has
2,025 passed, 0 failed, and 0 skipped. See `../../PROJECT_STATE.md` >
*Phase 4.1 remediation*.

## Verification correction

The prior follow-up reproduced three defects across four regression cases:
SQLite followed a junction workspace; recovery accepted modified backups for
both replaced and removed files after process death; and recovery deleted a
foreign directory after an interrupted create intent. The repairs now hold
guarded handles for the workspace/database/journal/locks, use SQLite truncate
journaling, validate identity/size/link count/hash during recovery, and stage
new directories so their IDs are journaled before moving them into the plugin
tree. The four regression cases now pass, including actual process-kill and
restart scenarios.

Final Release verification: 11 projects build with zero warnings/errors;
2,009 tests pass, 0 fail, and 0 skip. The four file-symbolic-link tests were
skipped in the first run (2,005 passed, 4 skipped) because that Windows
environment could not create the links; they ran and passed after the owner
enabled Developer Mode, with no test, skip-condition, or implementation
change. Reparse-point junctions, hard links, ancestor swaps, concurrent
operations, and process termination are also covered by passing tests. The
owner accepted Phase 4 after the Phase 4.1 remediation above. See
`../../PROJECT_STATE.md` > *Phase 4 remediation verification* for the commands
and results.

## Context

Phase 4 adds the first installer: a narrowly scoped backend that installs,
updates, and uninstalls BepInEx 5 plugin packages for Windows Unity Mono
games. The owner approved it on 2026-11-02 with these conditions: handle-based
filesystem security tested against reparse points, hard links, ancestor swaps,
and concurrent changes; crash recovery tested by killing a real process at
transaction boundaries; an isolated backend with no production registration
or Install button; no installation authority for unsigned catalogs; and a
rollback of a same-mod update that restores both replaced and removed files.
Loader installation, patchers, the file-overlay adapter, dependency
resolution, launching, real games, and publishing remain out of scope.

## Decisions

- **Isolated backend.** `Launcher.Installers` references only
  `Launcher.Core` and `Launcher.Catalog`. `Launcher.App` does not reference it,
  `AppComposition` registers no installer, installation store, or installation
  file system, and no view model has an install command;
  `InstallerIsolationTests` checks all three. The caller supplies the trust
  decision, and an installation request carries no authority by itself.
- **Scope.** Only `bepinex-plugin` packages for the `inscryption` and `skul`
  game IDs are supported. The game root must contain `UnityPlayer.dll` and
  `MonoBleedingEdge` and must not contain `GameAssembly.dll` (IL2CPP).
  `BepInEx\core\BepInEx.dll` must be an assembly named `BepInEx` with a 5.x
  version, read from metadata and never loaded or executed. BepInEx 6 markers
  are rejected. `BepInEx\plugins` must already exist; the installer never
  installs or creates the loader.
- **Fail closed.** A package must list the game with the `*` constraint (the
  game version cannot be verified), declare no mod dependencies, and declare
  no requirement other than `bepinex`, whose constraint must be satisfied by
  the detected loader version. The package is held open against writes,
  checked against the caller's expected size and SHA-256, and inspected again
  with `UmodPackageInspector`. Only declared files are written, and only
  below `BepInEx\plugins`.
- **Handle-based filesystem.** `IInstallationFileSystem` (Core) is
  implemented by `WindowsInstallationFileSystem` (Infrastructure). Roots must
  be fully qualified directories on a local fixed NTFS volume and not links.
  Every path component is opened relative to a held parent handle with
  `NtCreateFile` without following reparse points, which are rejected.
  Renames and deletions act on handles relative to held directories. Held
  directories deny delete sharing, so an ancestor cannot be moved or replaced
  during an operation. Files are identified by volume serial number and
  128-bit file ID; hard links are detected by link count.
- **Separate ownership store.** `SqliteInstallationStore` uses its own
  database, not the game-path database, with `synchronous=FULL` and a
  rollback journal. It records installed mods, owned files (path, mod,
  SHA-256, size, file ID), created directories (path, file ID), and a journal
  of transactions and operations. A target is identified by the game root's
  file identity (volume serial number and file ID), not by its path or game
  ID; the game ID only selects the supported-game policy, so two game IDs
  naming one folder share its lock, ownership, and journal. An exclusive lock
  file per
  target in the store's `locks` folder allows one operation per target across
  processes; others return `Busy`.
  The earlier test-only `gameId:rootId` records are not migrated; older test
  workspaces must not be reused for recovery with this version. There is no
  production store or data migration in this phase.
- **Transactions.** The planner checks every destination before anything
  changes. The operations are journaled, then each new file is staged in an
  exclusively held file in `workspace\transactions\<id>` (the workspace must
  be on the game's volume, must hold the database, and must not equal,
  contain, or lie inside the game root, compared by held-handle file IDs),
  flushed, and its hash proven. Applying creates directories (each reopened
  after its move and rejected unless its file ID is the journaled one),
  moves each existing owned file to a backup in the workspace,
  and moves each staged file into place, journaling every step before and
  after it. After a link-count check, ownership is committed in a single
  SQLite transaction, and backups are removed afterwards, each only while its
  file ID and size still match the journal. Mismatches or unexpected entries
  preserve the committed journal, report cleanup pending, and block further
  target operations with `RecoveryRequired` until safe cleanup is possible.
- **Rollback and recovery.** A failure before commit undoes the applied
  steps in reverse order, using recorded file IDs as evidence; each undo is
  idempotent. A committed transaction is completed instead. Unfinished
  transactions are resolved before any further change to a target. When a
  rollback cannot be proven safe, for example because a foreign file now
  occupies a restore path, the result is `RecoveryRequired` and the target is
  blocked until recovery succeeds. A same-mod update backs up both replaced
  and removed files, so a rollback restores both with their original file IDs.
- **Strict conflicts.** Unmanaged files are never adopted, even with
  identical content. Files of another mod, modified or missing owned files,
  reparse points, unexpected files or directories, hard links, and files in
  use are conflicts, reported relative to `BepInEx\plugins` without absolute
  paths. Uninstall fails closed on any of them; there is no repair. (For the
  repair path only, a provably absent owned file is treated differently since
  2026-11-28; see the amendment at the end.)
- **Evidence.** Tests use temporary directory trees only. A separate
  `Launcher.Installers.CrashHost` process is killed at every Staged,
  operation, BeforeCommit, and Committed boundary of an install, update, and
  uninstall, during a rollback, and during recovery, and a new process then
  recovers.

## Consequences

- The launcher still cannot install mods. Exposing the backend requires a
  later, separately approved phase and authenticated (signed) catalog
  metadata.
- Supported only on local fixed NTFS volumes; ReFS, removable, network, and
  UNC locations are rejected. Per-directory case sensitivity is not detected.
- Hard links cannot be prevented, only detected before commit and when
  updating or uninstalling. An extra hard link to a backup made during an
  operation is not rechecked at commit: the launcher removes only its own
  workspace link, so the other link keeps the old content at a path the
  launcher neither owns nor deletes. A rollback still requires a link count
  of 1 and returns `RecoveryRequired` otherwise.
- Crash recovery depends on the workspace and its `installations.db`
  surviving. If either is removed or replaced after a crash, evidence may be
  lost or disconnected; a missing database is recreated empty and can report
  nothing to recover even if backups remain. Production
  wiring, which needs separate approval, must use a stable workspace location
  and fail visibly when the expected store is missing.
- The overlap check uses the held ancestor chain. `GetFinalPathNameByHandleW`
  with `VOLUME_NAME_NONE` verifies that the drive-root handle resolves to
  the volume-relative root (`\`), not a mapped subdirectory. Query failure
  rejects the root. Real volume, temporary-directory, and invalid handles
  exercise the guard without creating device mappings. Actual `subst` and
  `DefineDosDevice` integration, live device-namespace remapping, in-place
  reparse-tag changes to held ancestors, and NTFS file-ID reuse are unverified.
- If a created directory is swapped before it is reopened, the foreign
  directory is preserved and the target needs recovery after it is removed;
  the directory that was moved away is left empty and untracked.
- A missing or modified owned file blocks updates and uninstallation until
  the user restores it; there is no repair or forced removal. (Amended on
  2026-11-28 for a missing file on the repair path only; see the end.)
- A directory's identity is journaled before it moves from the transaction
  workspace into the plugin tree. If process death occurs before that
  identity is journaled, recovery does not infer ownership of an entry; the
  ambiguous staged entry is preserved rather than deleted. A directory
  created by a rolled-back transaction that now contains foreign files is
  left in place, untracked.
- Durability beyond NTFS metadata journaling and SQLite `FULL`
  synchronization is not guaranteed; power loss was not tested.
- File symbolic-link tests skip on machines that cannot create such links; an
  acceptance run must show them executed.
- No real game has been tested.

## Amendment 2026-11-28: repair-path exception (owner-approved feature UML-F3)

Status: implemented and verified against temporary fixture games on
2026-11-28; **accepted by the owner on 2026-11-28** (evening, relayed by the
lead session): a provably absent owned file does not stop the repair's
uninstall. Real-copy verification is still open. On 2026-11-28 the owner approved the feature
"check an installed mod's files against the recorded hashes and offer a clean
reinstall if something was changed or deleted" and was told that it needs this
exception. The owner can still overrule it; the last paragraph says how to
withdraw it.

**Context.** "Verify files" (read-only) and "Repair" were added. A repair is
the existing uninstall followed by the existing install of the same release.
Under the strict-conflict rule above, a missing owned file blocks every
uninstall, so a deleted file could never be put back.

**Decision.** This amendment changes one rule, for one caller.

- `InstallationPlanner.PlanUninstall` takes an opt-in flag, off by default.
  With it, an owned file that is **provably absent** gets no operation instead
  of a `MissingOwnedFile` conflict.
- Provably absent means: every folder above the file is opened as a held,
  plain directory, or is itself absent below one, and the held parent has no
  entry of that name (its upper- and lower-case forms are asked for as well).
  Everything else is not proof and falls through to the unchanged conflict
  rules, which refuse: a link or junction anywhere above the file, a file
  where a folder is expected, a directory or a link at the file's place, a
  changed, replaced or hard-linked file, a file in use or whose deletion is
  pending, and an entry that cannot be inspected (access denied or any other
  error).
- Nothing is written, moved or deleted for an absent file, and it has no
  backup step. Its ownership record is released by the uninstall's normal
  commit, in the same database transaction as the mod's other records. A
  rollback before the commit keeps the record. Journal, rollback and crash
  recovery are unchanged; the transaction simply has fewer operations.
- Immediately before that commit the absence of every released file is proved
  again, against the directories that are still held (security review of
  2026-11-28). If something is there by then, nothing is committed and the
  uninstall rolls back; the record is never released over an entry that
  exists.
- The flag can be set only through `ModUninstallCommand.ForRepair` and
  `ModUninstallationRequest.ForRepair` (Core); the setter is private to the
  two records. Only `ModRepairService` calls the first, and only
  `BepInExInstallationService.UninstallAsync` calls the second, when the
  command carries the flag. A normal Uninstall, an Update (planned by
  `PlanInstall`), "Remove all mods" and the loader's uninstall never set it
  and keep the strict conflicts unchanged.
- There is no overwrite and no force path. A modified owned file blocks a
  repair exactly as it blocks an uninstall. The user may delete such a file;
  it is then missing, and a repair can put the original back.
- A mod never replaces an existing game file (unmanaged files are never
  adopted), so a mod uninstall has no original to restore and plans no
  `RestoreOriginalFile` step. That step belongs to the loader, whose uninstall
  is unchanged and has no repair.

**Consequences.**

- The repair path takes absence as proof that there is nothing to remove. A
  file the user moved elsewhere is forgotten by the launcher and never
  touched.
- Per-directory case sensitivity is still not detected. The upper- and
  lower-case probes see the usual aliases in a case-sensitive directory; a
  mixed-case alias there is not seen. Such a file is neither removed nor
  overwritten.
- If something appears at an absent path after planning, the uninstall does
  not touch it and the install that follows refuses the occupied destination;
  the mod then stays uninstalled.
- Evidence (temporary directory trees only): `ModVerificationAndRepairTests`
  in the installer tests cover the release of absent files, seven refused
  cases (junction above the file, file above the file, directory in place,
  name differing only in case, pending deletion, modified sibling, hard-linked
  sibling), a rollback in the middle of a repair uninstall, and a normal
  uninstall, an update and "Remove all mods" that still refuse a missing file.
  `LaunchingArchitectureTests.OnlyTheRepairPathCanAskForTheAbsentFileRule`
  checks the callers from the IL. The existing
  `Uninstall_WithMissingOwnedFile_IsAConflict` and
  `Uninstall_WithModifiedOwnedFile_IsAConflict` are unchanged and pass. With
  the absence proof weakened, three tests fail; with the flag ignored, two
  fail, one of them the existing missing-file test.
- No crash test kills the process during a repair uninstall. Its operations
  are the same backup steps as in every uninstall, which the existing crash
  tests cover.

**Open follow-up: one transaction instead of two (owner's decision; not
built).** A repair is still two transactions, the uninstall and the install,
with the per-target lock free in between. Since the security review of
2026-11-28 the repair checks the installation in advance, immediately before
the uninstall (`IModInstallationService.CheckInstallAsync`: package bytes and
hash, manifest policy including required games, loader and its version
constraint, destinations), verifies and plans again after the wait for the
package, retries a busy install step for a bounded time, and lets the install
refuse when the records list the mod again. That closes the cases in which
the uninstall committed although the install was bound to fail. It does not
make the two steps atomic: a process exit, a power loss, another program
that changes the game between the steps, or a cleanup that fails after the
uninstall's commit can still leave the mod uninstalled. In the last case the
uninstall has succeeded but could not remove its temporary files (for example
because a foreign file is in its transaction folder); its result carries
`CleanupPending`, the install that follows tries the cleanup first and is
refused with "recovery required" while it does not work, and the repair
result reports the pending cleanup.
The structural alternative is a single journaled repair transaction under one
target session, in which an absent or damaged-but-provably-owned file is a
`PlaceFile` operation and the existing files are kept; a failure would then
roll back to the state before the repair. It would be a new transaction kind
in the accepted backend with its own planning, recovery and crash tests, so it
needs the owner's decision and is deliberately not implemented here.

**Follow-up 2026-11-28 (UML-F5a).** The end of the launcher process between
the two steps is now reported: the repair writes a durable note to the
launcher's data folder before the uninstall and removes it after the final
verification, and the next start shows "Repair interrupted" with a read-only
"Verify files" (`docs/INSTALLATION_SECURITY.md` > *Repair note*). It does not
make the steps atomic. The owner approved building an atomic multi-mod
transaction for repair and profile switch later (UML-F6), design note first.

**Withdrawing the exception.** Remove `ReleaseAbsentFiles` and `ForRepair` from
the two Core records and the `releaseAbsentFiles` parameter and
`IsProvablyAbsent` from the planner. A repair then stops at the uninstall's
refusal for a missing file, as it does for a modified one; "Verify files" is
not affected.

## Amendment 2026-12-05: hot journal after a crash

A launcher process killed inside an ownership-store write transaction leaves a hot
rollback journal. SQLite rolls it back on the next connection's first read, before
`journal_mode = TRUNCATE` applies, and in delete mode then deletes the journal; the
journal guard held since the Phase 4.1 remediation denies delete sharing, so every
later start failed with a disk I/O error and the records stayed unavailable. The
same applied to `profiles.db` (ADR 0011).

Decision: the guards stay as they are. Each store connection runs
`PRAGMA locking_mode = EXCLUSIVE` first, so a hot journal is rolled back and finished
in place (zeroed header) while the database and journal guards are held, then sets the
truncate journal and returns to `locking_mode = NORMAL`. Delete sharing on the journal
guard was rejected because it lets the name be unlinked or replaced while the guard
pins only the old file; recovering before taking the guards was rejected because it
opens a check-then-open window on the journal name. The installation journal's own
recovery (`TransactionResolver`) is unchanged and is exercised after the SQLite
rollback by `SqliteHotJournalRecoveryTests`. Details and test evidence:
`../INSTALLATION_SECURITY.md` > *Hot journal after a crash (2026-12-05)*.

**Review follow-up (2026-12-05).** The security review found no critical, high or
medium issue. An explicit first read (`PRAGMA schema_version`) now follows the
exclusive-mode pragma, so the rollback cannot slip to a later statement. In the
profiles store a header that looks torn or newer while the held journal carries
the SQLite journal magic is judged only after the rollback, and failures on that
path are refused rather than reported as damaged; a journal mode other than
truncate is refused as well. The ownership store reads no header before SQLite.

## Pointer 2026-12-05: batch transaction (ADR 0013)

The owner accepted [ADR 0013](0013-atomic-multi-mod-transaction.md) on 2026-12-05 (O1 to O9 as
recommended). It adds a transaction kind to this backend: `Batch`, journal format 2, schema v4 of
`installations.db`, one ownership commit for several mods under one target lock. Phase 1 (backend
only, no caller) is implemented; the repair-path exception above keeps its scope and proof and is
reachable in a batch only through a `Repair` entry. Single-mod transactions, the loader's
transactions and the resolver's rollback and completion rules are unchanged; the resolver now
refuses malformed rows of either format. Details: ADR 0013 > *Implementation notes (phase 1)*
and `../INSTALLATION_SECURITY.md` > *Batch transaction*. The open follow-up "one transaction
instead of two" above is closed for the repair only when phase 2 moves `ModRepairService` onto
the batch.

## Amendment 2026-12-05: the batch `Repair` entry is the only caller of the absent-file rule

ADR 0013 phase 2 moved the repair onto the batch transaction. Since then the repair-path
exception above has exactly one caller: a batch entry with the role `Repair`.

- The single-mod uninstall can no longer ask for the rule: `ModUninstallCommand.ForRepair`,
  `ModUninstallationRequest.ReleaseAbsentFiles` and the `releaseAbsentFiles` parameter of
  `InstallationPlanner.PlanUninstall` were removed. Inside the planner only the private
  `CollectUninstall` takes the flag, and the batch plan passes it only for a `Repair` entry.
- A `Repair` entry is made only by `ModBatchCommandEntry.ForRepair` (Core) and
  `ModBatchRequestEntry.ForRepair` (installer request). Both factories are `internal` since the
  phase 2 security review (finding L2): Core makes its internals visible only to
  `Launcher.Infrastructure` (whose `BepInExInstallationService` turns the Core entry into the
  installer's entry), `Launcher.Core.Tests`, `Launcher.Installers.Tests` and the installer crash
  host. The App, launching and the installers cannot reference them. `ModRepairService` is the
  only creator of the Core entry and `BepInExInstallationService` the only creator of the request
  entry; `LaunchingArchitectureTests.OnlyTheRepairPathCanAskForTheAbsentFileRule` checks both by
  IL, that the factories are internal, and the exact `InternalsVisibleTo` list.
- The proof of absence, the refusals and the commit rules above are unchanged. "Remove all mods",
  the loader and the profile switch never reach the rule.

Withdrawing the exception now means: remove `ModBatchEntryRole.Repair` with its two factories
and the `releaseAbsentFiles` handling in the batch plan, and `IsProvablyAbsent` from the planner.

## Amendment 2026-12-07: preloader patcher files (ADR 0015 phase 2)

ADR 0015 (accepted 2026-12-06) lets a UMOD v2 package place `.dll` files below
`BepInEx\patchers\<modId>\`. Phase 2 (installer) amends three decisions above; everything else is
unchanged.

- **Scope.** `BepInEx\plugins` must still exist and is still never created. `BepInEx\patchers`
  may be missing (a loader that has never run has none): a package with a `patchers` file then
  creates it, and `patchers\<modId>`, as owned created directories. An existing `patchers` folder
  is used as it is, never recorded and never removed. An existing `patchers\<modId>` is used only
  when the records list it as created for this target with the file ID of the folder there now;
  otherwise the conflict is `UnmanagedPatcherFolder` (owner decision O4).
- **Fail closed.** Files are written only below `BepInEx\plugins` or below
  `BepInEx\patchers\<modId>`, through the held `BepInEx` handle and held, link-rejecting handles
  below it. Records and journal operations carry a base (`plugins` or `bepinex`); a `bepinex` path
  is always `patchers/...`, and the store reads and writes only rows whose base and path pass the
  ADR 0015 rules (schema 6). A file root the installer does not know is refused, never mapped to
  plugins. A package with a `patchers` file also needs BepInEx 5.4.21 or newer.
- **Strict conflicts.** Unchanged rules, applied in both roots. A conflict names its root
  (`InstallationConflict.Base`) and a path relative to it (`patchers/...` for the `BepInEx` root).
  Two more refusals exist: `UnmanagedPatcherFolder` and `DuplicatePatcherElsewhere` (a file of the
  same name as a planned patcher DLL elsewhere below `patchers`, O5). Other unmanaged `.dll` files
  and links there are counted, not blocking (O6).

Details, decisions and negative checks: ADR 0015 > *Phase 2 implementation notes*.
