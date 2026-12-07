---
name: uml-safe-mod-lifecycle
description: "Use when planning or, after separate milestone approval, implementing Universal Mod Launcher mod installation, updates, uninstall, backups, ownership journals, conflicts, transactions, or rollback. Requires isolated filesystem fixtures; never authorizes touching real games or starting a new phase."
---

# Safe mod installation and uninstallation

**Phase 4 implemented the isolated BepInEx 5 plugin backend** in
`Launcher.Installers`; C3 composes its supported operations through
`Launcher.Core.Installations.IModInstallationService`; see
[ADR 0006](../../../docs/decisions/0006-bepinex-installer-transactions.md).
The owner accepted C3 on 2026-11-06. C4 adds the separately journaled pinned
BepInEx 5 loader installation and owned-only removal (accepted 2026-11-06);
the C5 sample plugin is accepted too. Owner-approved player features since
then are orchestration over these operations only (steps 8 to 10 below). Do
not add adapters, transaction kinds or a new phase without separate approval.
Read the
[shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates),
[installation security contract](../../../docs/INSTALLATION_SECURITY.md),
[architecture](../../../docs/ARCHITECTURE.md), and
[UMOD v1 format](../../../docs/MOD_FORMAT.md).
Without separate milestone approval, stop at a design/checklist, not code.

## Inputs and preflight

Require an approved adapter, confirmed target installation, authenticated
metadata, validated package, destination plan, and a disposable test root.
Do not infer safety from a filename, successful extraction, or SHA-256 alone.
Stop on unresolved format limits, signing/trust policy, or conflict semantics.

## Transaction workflow

1. Stage outside the game directory. Check authenticated catalog metadata,
   transport policy, declared size, and digest before considering commit.
   Enforce archive limits while reading, not only after decompression.
2. Validate every manifest and archive entry before any game write. Reject
   scripts/install-time execution, unsupported adapters, undeclared entries,
   path escapes, aliases/collisions, and links according to the security
   contract. Use an allowlisted adapter root, never an arbitrary destination.
3. Produce an explicit plan: creates, replacements, affected owners, backups,
   removals, and compatibility warnings. Confirm the selected installation.
   Never silently overwrite another mod or a user-edited file.
4. Create durable ownership/journal records outside the game tree before
   destructive steps. Record installed hashes and original hashes/backups.
   Validate all staged input, recheck containment/reparse points at commit,
   and design for crash recovery rather than only exception rollback.
5. Commit atomically where possible. On failure/cancellation, roll back and
   report the exact outcome. A failed rollback is a visible recovery problem,
   not a successful installation. Keep evidence needed to recover.
6. For update, reconcile old/new ownership without deleting shared or
   unmanaged content. Validate dependency/conflict implications separately.
7. For uninstall, remove only journal-proven owned files whose current hash
   matches the installed hash. Restore verified backups as appropriate.
   If a file changed, ownership is ambiguous, or a backup is invalid, stop
   and ask; never recursively delete a game directory or profile.
8. Verify and repair (owner-approved feature UML-F3, 2026-11-28; one
   transaction since ADR 0013 phase 2, 2026-12-05). "Verify files" is
   read-only: it compares owned files and created folders with the records
   and changes nothing. "Repair" is **one batch transaction** with a single
   `Repair` entry (`IModInstallationService.CheckBatchAsync`, then
   `ApplyBatchAsync`): the installed release is removed and the same version
   and package installed again from the signed catalog under one target lock
   and one ownership commit. It either completes or is rolled back; the mod
   is never left uninstalled. It is never an overwrite and has no force path.
   It has exactly one exception to step 7, for the `Repair` entry only
   ([ADR 0006, amendments of 2026-11-28 and 2026-12-05](../../../docs/decisions/0006-bepinex-installer-transactions.md)):
   an owned file that is provably absent (held parent chain, no entry of
   that name, proved again before the commit) is not a conflict, and the
   batch commit releases its record. A changed, replaced, linked or in-use
   file blocks a repair exactly as it blocks an uninstall. The entry's
   factories (`ModBatchCommandEntry.ForRepair`,
   `ModBatchRequestEntry.ForRepair`) are internal to Core; only
   `ModRepairService` and `BepInExInstallationService` create them. Normal
   Uninstall, Update, a profile switch and "Remove all mods" cannot reach the
   exception. Do not widen it or add a caller without the owner's decision.
   Repair note (UML-F5a, format 2 for a one-transaction repair): before the
   batch `ModRepairService` writes a note through `IRepairRecordStore`
   (`FileRepairRecordStore`, `repairs\` beside the installation database,
   never in a game folder, held open while the repair runs) and removes it
   after the final verification; if it cannot be written or another window
   holds it, nothing is changed. A note left by an ended process shows
   "Repair interrupted" with a read-only "Verify files" and "Dismiss"; it
   grants nothing.
   "Recover now" (ADR 0013, O7): while an unfinished transaction is recorded
   for a game (`CheckRecoveryAsync`, read-only, read when the overview opens
   and after this window's changes), a banner offers "Recover now", which
   runs the existing recovery (`RecoverAsync`); nothing recovers
   automatically. Launch of that game is blocked while a change is recorded,
   while it is recovered and while the state is unknown (not read yet, busy
   or unreadable: fail closed), and Launch reads the state once more
   immediately before the start, from the App view model, never from
   launching. A running recovery blocks that game's install, update,
   uninstall, loader and registration actions (`GameChangeGate.BeginRecovery`).
9. "Remove all mods" (UML-F1, `ManagedModRemoval.cs`):
   `ManagedModRemovalService` runs the normal `UninstallAsync` per recorded
   mod, then the loader uninstall only for a Cryostation-managed loader, in a
   fixed order, against a confirmed plan bound to each game's root (keyed
   digest), records read again before the loader step; it stops at the first
   non-success (`PlanChanged` on any difference) with no retry, skip or force,
   and no step receives a cancellable token. It never reaches the repair
   exception.
10. Named profiles and switching (UML-F4,
   [ADR 0011](../../../docs/decisions/0011-named-profiles.md), owner decisions
   D1 to D10): a profile is a per-game list of pinned releases (mod ID,
   version, package SHA-256) in a separate `profiles.db`
   (`SqliteModProfileStore`: held link-free folder, guard files, exact schema,
   every row validated on read). It grants nothing. `ProfileSwitchService`
   (`ProfileSwitch.cs`) makes every change in one batch transaction
   (`CheckBatchAsync`, then one `ApplyBatchAsync` with `Remove`, `Install` and
   `Change` entries; never a `Repair` entry, never a single-mod install or
   uninstall): signed catalog with the pinned hash, verification of every
   removed or changed mod before the confirmation (changed or missing files
   stop it; strict rule, D3), re-plan after downloads, the batch's advance
   check, records compared again, a durable one-transaction switch record
   (`profiles.db` v2, `format` 2), a per-game lock file. The game is switched
   or unchanged; an interruption is finished or undone as a whole by the
   installer's recovery, and its record offers only Dismiss (ADR 0013, O6).
   Records of the old step-by-step switch keep Finish, Undo and Keep.
   `GameChangeGate` has a switch state that disables that game's change
   actions and Launch, also from another window through the lock probe; any
   other operation of the window on a game disables that game's Launch too
   (`BeginGameOperation(gameId)`, item 32). Profiles do not isolate the
   loader, `BepInEx\config`, runtime files or saves.
11. UML-F6, one atomic multi-mod transaction for repair and profile switch
   ([ADR 0013](../../../docs/decisions/0013-atomic-multi-mod-transaction.md)),
   accepted by the owner on 2026-12-05: phase 1 (the batch backend),
   phase 2 (repair and "Recover now") and phase 3 (the profile switch on one
   batch) are implemented; phase 3 awaits its security review and the owner's
   review. The sequential switch paths are removed (O5); do not add them back.

## Verification and output

Use the [security/testing skill](../uml-installer-security-testing/SKILL.md)
for isolated install/update/conflict/interruption/rollback/uninstall cases.
Assert outside-root and unrelated sentinel files remain byte-identical.
Prove restoration and journal state, not just a success return value.

Report the plan, permission boundary, transaction/recovery invariants, fixtures
and tests run, and unresolved policies. Profiles do not guarantee isolation:
distinguish profile-scoped content from shared game-directory content.

## Existing backend invariants

Changes to `Launcher.Installers` must keep these, with tests in
`tests/Launcher.Installers.Tests`: every filesystem step goes through held,
link-rejecting handles (`IInstallationFileSystem`), never path strings; every
step is journaled before and after it runs, and every undo is idempotent and
proven by recorded file IDs; unfinished transactions are resolved before any
new change, and an unprovable rollback blocks the target (`RecoveryRequired`);
unmanaged files are never adopted; a same-mod update backs up both replaced
and removed files. Crash behavior is proven by killing
`Launcher.Installers.CrashHost`, not only by injected exceptions. The
repair-path exception of step 8 is reachable only through a batch `Repair`
entry (internal factories `ModBatchCommandEntry.ForRepair` and
`ModBatchRequestEntry.ForRepair`, private setters, an exact
`InternalsVisibleTo` list on Core) and pinned by IL tests that name its only
callers; keep those tests exact. The IL tests
`ProfileSwitchIsOneBatchTransactionOfTheInstallationService` and
`ProfilesAndLaunchingDoNotReferenceEachOther` pin the switch the same way.

Mod files have two roots (ADR 0015): `BepInEx\plugins` and, for UMOD v2
`patchers` files, `BepInEx\patchers\<modId>\` (`.dll` only). Records,
journal operations, conflicts and verification findings carry a base
(`plugins` or `bepinex`, the latter always `patchers/...`); planner, resolver,
batch keys and `MinimumWork` compare located paths (base plus path), never the
base-relative text alone. A missing `patchers` and `patchers\<modId>` are
created as owned directories; an existing `patchers` is never recorded; an
existing `patchers\<modId>` must be recorded with the same file ID
(`UnmanagedPatcherFolder` otherwise). A same-name DLL elsewhere in `patchers`
is `DuplicatePatcherElsewhere`; other unmanaged patchers are only counted. A
package with a `patchers` file needs BepInEx 5.4.21 or newer. The store
(schema 6) reads and writes only rows that pass the ADR 0015 base rules.
