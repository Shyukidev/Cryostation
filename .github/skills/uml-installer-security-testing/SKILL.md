---
name: uml-installer-security-testing
description: "Use when designing or testing Universal Mod Launcher installer security, package/catalog trust boundaries, archive validation, containment, ownership, rollback or uninstall safety. Also use for isolated regression-test planning at these boundaries. Not authorization to implement installers, test on real games, migrate runners or perform public releases."
---

# Installer security and automated testing

Read the [shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates),
[security contract](../../../docs/INSTALLATION_SECURITY.md),
[UMOD v1 format](../../../docs/MOD_FORMAT.md), and
[safe lifecycle skill](../uml-safe-mod-lifecycle/SKILL.md).
The Phase 4 BepInEx backend is composed through the Core service contract in
C3. C4 adds a separate pinned BepInEx 5 loader installer and ownership tables;
it uses the same journaled transaction executor but never adopts external
loader files. Only unchanged, recorded loader files may be removed. Isolated
tests cover the pinned archive, migration, ownership, crash recovery and UI.
Both backends use temporary filesystem fixtures. Tests are in
`tests/Launcher.Installers.Tests` (lifecycle, validation, conflicts,
transaction fault injection, and real process-kill crash recovery through
`Launcher.Installers.CrashHost`), service/UI tests, and handle-level tests in
`tests/Launcher.Infrastructure.Tests/Installations`. These tests use temporary
filesystems; they do not prove behavior against a real game. Any new adapter
or transaction kind (including UML-F6, approved for a design note only) needs
separate owner approval and its own tests.

## Test design

1. Name the trust boundary and measurable invariant. Use a disposable temporary
   root and sibling sentinel tree, synthetic bytes and fake network/process
   boundaries. Never use a discovered game directory, save, emulator or live
   catalog as an automated fixture.
2. Map each requirement to a positive case, rejection case and assertion about
   side effects. Design numeric limits and policy explicitly before testing;
   do not invent or label unspecified limits as implemented.
3. For each failed operation, assert error reporting, no success state, no
   outside-root writes/deletes, unchanged unrelated files and recoverable
   journal/backup state. A thrown exception alone does not prove containment.
4. Add fault injection around journal writes, backup, staging, each commit
   step, rollback, and cleanup. Model interruption/restart, not only exceptions
   caught inside one process.

## Minimum future security matrix

| Boundary | Cases to cover |
|---|---|
| Metadata trust | Untrusted/revoked key, malformed signature, expiry, rollback/replay, wrong digest/size, unsupported schema; no hash-only authenticity claim |
| Network | HTTPS/redirect policy, timeouts, retries, cancellation, truncated/oversized streams; local fakes, no live download needed |
| Archive shape | Missing/duplicate root manifest, unknown fields, undeclared entries, explicit directory entries, unsupported adapter/version |
| Containment | `..`, absolute/drive/UNC paths, ADS, unsafe separators, reserved/ambiguous names, trailing dot/space, case/normalization collisions |
| Filesystem | Symlinks, hard links, junctions/reparse points, containment changes between validation and commit, access denial, disk-full and locked files |
| Resource limits | Actual vs declared compressed/uncompressed bytes, per-file size, entry count, ratio limits, cancellation during extraction |
| Lifecycle | Fresh install, update, conflict, interrupted commit, crash recovery, rollback failure, repeat uninstall and corrupt/missing journal/backup |
| Ownership | User edits, another mod's file, shared dependency, invalid original hash; preserve/stop instead of deleting on uncertainty |
| Verify and repair (UML-F3) | Verify changes nothing (IL walk plus fixture snapshot, no workspace creation, no catalog request); absent owned file released only on the repair path and only when provably absent (junction or file above it, directory in place, case-only alias, pending deletion, modified or hard-linked sibling all refuse; something appearing before the commit rolls back); flag unreachable from Uninstall, Update and "Remove all mods"; changed file blocks and stays untouched; advance install check fails (package, manifest required game, loader constraint, catalog changed during the download) and nothing is uninstalled; reinstall failure leaves the mod uninstalled and says so; busy game and a second installer between the two steps; no downgrade |
| Repair note (UML-F5a) | Note written after every check and before the uninstall; not writable or held by another window: nothing uninstalled; removed on every end, a note left behind reported; held = running, released = interrupted (new store over the same folder); damaged content, wrong name, folder, link, second hard link or junction folder refused and never removed; no folder created by looking; no ID, name or path in the file name or logs |
| Preloader patchers (ADR 0015) | Both roots in every lifecycle path: `patchers` missing (created, recorded, removed when empty), present (used, never recorded), junction or file (conflict, nothing changed); unrecorded or replaced `patchers\<modId>`; same-name DLL elsewhere (any depth, case-insensitive) and twice in one batch; unmanaged count with links and unopenable entries never followed; plugins folder named `patchers` does not collide; update moving a file between roots; strict uninstall conflicts; verify findings with base; repair's seven absent-file refusals in `patchers`; loader floor 5.4.20 refused; store rows outside `patchers/<modId>`, non-`.dll`, other case, long-s, `..` and other mod refused on read and write; 5 to 6 migration fail-closed; crash-host P1 to P5 |
| Profiles (UML-F4) | `profiles.db` newer schema left byte for byte, garbage/truncated file or unexpected layout, extra trigger/view/index, every invalid field, revision conflicts between two store instances, per-game lock across instances, link/junction/hard-link/WAL-SHM refusal, reset only of damaged content, byte scan for root path, user and machine name; switch: changed, missing, replaced, hard-linked or in-use files stop it before any change; unsigned/fixture catalog or other hash changes nothing; records re-read before each step; tampered entry cannot install an unsigned package |

Craft malicious fixtures locally; do not fetch executable malware or run
package code. Unsupported safe-handle/race defenses are blockers to claim
production safety, not gaps hidden behind lexical path checks.

Verify and repair (owner-approved 2026-11-28) are covered by
`ModVerificationAndRepairTests` and `LoaderVerificationTests` (Installers),
`ModRepairServiceTests` (Core), `ModIntegrityTests` (App) and the IL tests in
`LaunchingArchitectureTests`. The repair-path exception to the strict
uninstall conflicts is described in the
[ADR 0006 amendment](../../../docs/decisions/0006-bepinex-installer-transactions.md);
a test that needs a missing owned file to be accepted anywhere else is a
finding, not a fixture problem. The repair note is covered by
`FileRepairRecordStoreTests` (Infrastructure), the note cases of
`ModRepairServiceTests` and `ModVerificationAndRepairTests`, and
`InterruptedRepairNoticeTests` (App). Profiles are covered by
`ProfileRulesTests`, `ModProfileServiceTests`, `ProfileSwitchServiceTests`
(Core), `SqliteModProfileStoreTests` (Infrastructure), `ProfileSwitchTests`
(Installers, real services on a fixture game), `ProfilesUiTests` (App) and the
two profile IL tests in `LaunchingArchitectureTests`. "Remove all mods" is
covered by `ManagedModRemovalTests`, `ManagedModRemovalServiceTests` and
`RemoveAllModsTests`. Exact counts belong in `docs/INSTALLATION_SECURITY.md`
and `PROJECT_STATE.md`, not here.

**Negative checks** prove that a guard is what makes its tests pass: remove or
weaken one guard, rebuild, run the named tests and record which fail; then
restore the file byte-identically (compare SHA-256 with the original) and
rebuild with `dotnet build UniversalModLauncher.sln --no-incremental` before
the final run, so no mutated binary survives. A guard whose removal fails no
test is a missing test, not a passing feature.

## Existing .NET test conventions

Use the [documented commands](../../../docs/DEVELOPMENT_RESOURCES.md#validation-and-test-commands).
The routine installer run (`--filter "Category!=Slow"`, see
[Fast feedback](../../../docs/DEVELOPMENT_RESOURCES.md#fast-feedback)) leaves out
only the Install and Update rows of `KillAtEveryBoundary_IsRecoveredByANewProcess`.
Any change to journal, recovery, transaction, signature, hash, download,
`InstallationPlanner` or `WindowsInstallationFileSystem` code needs the full
unfiltered suite, and so does every handoff.
Inspect configuration before choosing VSTest/MTP syntax; the current .NET 10
solution uses xUnit v3 with VSTest command mode, not native MTP mode.
For uncertain classification consult [platform-detection](../platform-detection/SKILL.md).
Do not migrate the test platform to make a command work.

Pure tests use the repository's xUnit conventions. Any test creating Avalonia
objects must use `[AvaloniaFact]` / `[AvaloniaTheory]`. Dispose windows,
streams and fixtures; clean only explicitly owned temporary paths.
For assertion-depth review, consult [assertion-quality](../assertion-quality/SKILL.md);
honor its missing optional-reference fallback and judge concrete behaviors,
not assertion counts.

## Handoff

Report exact runner/filter, executed/passed/failed/skipped counts, fixture
isolation, covered invariants and missing adversarial cases. Tests passing is
not proof that an unimplemented installer or trust system is secure.
