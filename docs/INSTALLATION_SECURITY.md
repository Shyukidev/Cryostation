# Installation security design

Phase 3 implements the catalog reader, HTTPS retrieval, the package
downloader, and UMOD package inspection described in the
[catalog format](CATALOG_FORMAT.md) and [UMOD format](MOD_FORMAT.md).
Phase 4 adds the BepInEx 5 plugin installer backend
(`Launcher.Installers`, [ADR 0006](decisions/0006-bepinex-installer-transactions.md)),
tested only against temporary directory trees. The owner accepted it on
2026-11-02 after Phase 4.1 remediation; its four file-symbolic-link security
tests run and pass. C3 composes it behind Core's `IModInstallationService`
through Infrastructure; App references only that contract. No patcher or
other installer adapter exists; BepInEx preloader patcher DLLs of a UMOD v2
package are placed files of the same adapter (ADR 0015, *Preloader patchers*
below). Install and update require a current signed
catalog; safe ownership-based uninstall is available offline. Fixture and
unsigned catalogs never authorize game-file changes.

## Threat model and trust

Catalogs, redirects, packages, manifests, paths, local game contents, and
concurrent filesystem changes can be malicious or stale. HTTPS is mandatory for
remote metadata and packages, including every redirect. Verify a downloaded
package's SHA-256 and declared size against authenticated catalog metadata
before extraction or installation. A matching hash cannot authenticate a
catalog that an attacker also replaced.

Remote catalogs are authenticated by a detached ECDSA P-256 signature checked
against public keys built into the launcher, with expiry, a 5-minute
clock-skew allowance, a revision cap (the signed revision may not exceed the
signature's issue time in Unix seconds), and a monotonic revision/rollback
check backed by a durable per-key record shared by all catalog addresses
(ADR 0009, security review 2026-12-07; the format and policy are in
[catalog format](CATALOG_FORMAT.md#trust-and-signing)). Only a current signed
catalog from the built-in production address grants installation authority;
any other `--catalog-url` address is always treated as unsigned. The local
development fixture is for browsing and download tests only; it cannot
authorize a game-file change. The private key stays passphrase-encrypted and
offline on the owner's PC. Rotation adds a new key in a launcher update before
it is used; revocation removes a key in a launcher update. Until a user
installs that update, the launcher accepts every signature the key makes: a
thief who has the key can keep issuing new, currently valid signatures, so
signature expiry (at most 400 days, 90 by default) limits only the replay of
old signatures, never a stolen key. The revision cap only prevents a stolen key
from locking out later genuine catalogs with a huge revision. Removing a key
needs a launcher update. Owner decisions (2026-12-07): a second, offline backup
key (`cryostation-backup-1`) is built in as a trust root before it is needed
(pending: the owner generates it with the signer's `keygen` and supplies the
public key); a key-removal update is announced through a security notice on
the GitHub Releases page and the catalog site, which also carry the new setup
(no in-app update check). This build trusts the production key `cryostation-prod-1`; the live
signed catalog (revision 3) was checked in the native N2 run. Do not treat
unsigned remote metadata or local test fixtures as authority to modify a real
game.

## Filesystem and archive safety

- Stage downloads and installations outside the game directory. Enforce
  streaming compressed/uncompressed byte limits, file counts, per-file size,
  compression ratios, timeouts, cancellation, and bounded retries.
- Reject malformed manifests, unexpected archive entries, traversal, absolute
  paths, drive/UNC paths, alternate streams, unsafe separators, symlinks,
  reparse points, ambiguous names, and duplicate or conflicting destinations.
- Resolve each destination against an explicitly validated root, check
  filesystem-specific case/normalization collisions, and revalidate at commit
  time. Use safe handles/operations to mitigate reparse-point and race attacks;
  simple string-prefix checks alone are insufficient.
- Never execute downloaded scripts or generic executable installers, require
  administrator privileges for ordinary installation, bypass DRM/anti-cheat,
  or distribute game files or assets without permission.

### Multi-user assumption (security review 2026-12-07, L2)

Cryostation assumes one Windows account per launcher data folder and per
installation workspace. The workspace `<volume root>\.cryostation` holds
staging, backups and journals outside the game directory. A volume root other
than the system drive usually lets every authenticated user create folders,
and a folder created there used to inherit that access, so another local user
could have prepared or changed it. A new workspace is therefore created in one
step with an explicit, protected DACL (owner: the current user; full control,
inherited by everything inside, for the current user, SYSTEM and
Administrators; nothing inherited from the volume root). An existing
workspace is used only when its owner is the current user, Administrators or
SYSTEM (Administrators own what an elevated process creates when the token's
default owner is the Administrators group); otherwise installation is refused
with a message that the folder belongs to, or can be changed by, another
Windows user, and nothing is changed.

A workspace created by an earlier build may still have inherited permissions
(security review 2026-12-07 follow-up). When the current user owns it, the
launcher rewrites its DACL to the same protected private DACL through a handle
re-opened relative to the volume root and checked against the held object's ID
(nothing is propagated through links), then walks everything inside without
following reparse points: an entry owned by another user refuses the workspace,
a file with a second hard link refuses it too (a file's DACL is shared by all
its names, so rewriting it would change the file wherever its other names are;
the link count is read through the handle the DACL is read and written with,
security review 2026-12-07, diff L1), and an entry whose DACL allows any other
principal anything gets the private DACL, protected, so the inherited entries
of the old open DACL are removed. Nothing is moved, recreated or deleted, so
staging files and journals needed for crash recovery stay intact. A workspace
owned by Administrators or SYSTEM cannot be rewritten by a standard launcher;
it is refused when any allow entry, also an inherit-only one, gives a principal
other than the current user, SYSTEM and Administrators write, append, delete,
delete-child, write-attribute, WRITE_DAC or WRITE_OWNER rights (or the DACL is
missing); entries inside it that give such rights to others are rewritten when
the launcher may, and otherwise refused. A workspace deeper than 64 levels or
with more than 100,000 entries is refused rather than partly checked. Two Windows users who install mods into games on the same drive are
not supported; the second user is refused instead of sharing the first user's
workspace.

Only the workspace provider creates a `VerifiedWorkspace` (its constructor is
internal): the checked folder's path and object ID. `BepInExInstaller`,
`BepInExLoaderInstaller` and the transaction session accept nothing else, and
the session refuses the workspace when the folder at that path is another
object by the time it is opened ("changed after it was checked"). The read-only
checks (install, batch and recovery check) run through
`BepInExInstallationChecker`, which has no workspace and no method that changes
a game folder (security review 2026-12-07, sharp-edges M3).

Names opened relative to a directory handle are refused when they are a Win32
device name (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `CLOCK$`,
`COM0`-`COM9`, `LPT0`-`LPT9` and the superscript-digit ports, also with an
extension or spaces before the dot): such an entry could be created through the
native API but not opened or deleted by Win32 tools (security review
2026-12-07, L9). Package paths were already refused upstream by `PackagePath`.

## Ownership, backup, and transaction

Before changing game files, show a clear plan and warning; confirm the selected
game installation. Detect conflicts and explain them. For direct game-directory
changes, keep a durable installation journal and ownership manifest outside the
game directory. Record hashes and ownership for every target, and back up every
pre-existing file before replacement. Stage and validate all inputs before
commit; use atomic operations where available and roll back on failure.

On uninstall, delete an installed file or restore an original **only** when the
journal proves ownership and the current file still matches the recorded
installed hash. If a file changed, is missing unexpectedly, or another mod
claims it, stop and ask the user instead of deleting or overwriting it. Test
installation, update, conflicts, interruption, rollback, and uninstall using
isolated temporary trees, never real game installations.

Profiles must state which data is isolated and which game-directory changes
are shared. Do not claim isolation that the loader cannot provide.

**Single changes have the batch's guards (security review 2026-12-07, V12,
V13).** A single installation is bound to the mod's installed state its advance
check saw: the check reports the installed release (or none), the confirmation
passes it back, and under the target lock the installation is refused
(`PlanChanged`, nothing changed) when another window installed, updated or
removed the mod in between. An uninstall from the mod list is bound to the
release the row showed the same way; "Remove all mods" removes whatever is
installed. A single installation also needs the batch's free space (its new
files plus the reserve on the game's drive) before anything is staged. The
request types are created only by the installation service
(`ModInstallationRequest` has an internal constructor), and a catalog load
result cannot be copied with another trust (`CatalogLoadResult` has no public
constructor or settable property); a `GameLaunchPlan` is created only by the
launch planners.

### Phase 4 backend status

**Accepted by the owner (2026-11-02) after the Phase 4.1 remediation.**
The previously reproduced SQLite
junction-workspace, modified-backup recovery, and unowned-directory recovery
regressions have been repaired and their tests pass. Recovery validates file
identity, size, link count, and SHA-256; created-directory identity is
journaled before the directory moves into the plugin tree and compared again
when it is reopened there, so a swapped directory is never adopted. Workspace,
database, journal, and lock paths are protected by held secure filesystem
handles, with SQLite truncate journaling and unexpected WAL/SHM sidecars
rejected. A target is the game root's file identity, so two game IDs for one
folder share its lock, ownership, and recovery gate. The workspace must be on
the game's volume and must not equal, contain, or lie inside the game root,
compared by held-handle file identities. The database is in stable app data,
separate from the same-volume workspace. The drive-root handle must resolve to
the actual volume root, not a mapped subdirectory that would omit ancestors;
failure to query that handle rejects the root. After a commit, workspace
cleanup deletes a file only while it still has the journaled file ID and
size. Unexpected entries are preserved and leave cleanup visibly pending;
recovery returns `RecoveryRequired`, without undoing committed game changes.
The Phase 4.1 Release suite had 2,025 passed, 0 failed, and 0 skipped; all
four file-symbolic-link security tests were executed and passed. See
`../PROJECT_STATE.md` > *Phase 4.1 remediation* and ADR 0006.

Below an opened root, the BepInEx backend opens path components relative to a held parent
handle on a local fixed NTFS volume and rejects reparse points instead of
following them; held directories cannot be moved during an operation. Files
are identified by file ID, and hard links are detected by link count. Only
declared package files are written, below `BepInEx\plugins` (or, for a
UMOD v2 `patchers` file, below `BepInEx\patchers\<modId>`), after the package
is rechecked against the caller's expected size and SHA-256 and inspected
again. Unmanaged files are never adopted. A SQLite journal outside the game
records ownership and every step; staging and backups live in a same-volume
workspace. Interrupted transactions are rolled back or completed before
further change; tests terminate a separate process at transaction boundaries
and restart recovery. Uninstall
removes only owned files whose content and file ID still match and stops
otherwise. Crash recovery depends on both the workspace and the app-data
database surviving. The store marker makes a missing database fail visibly if
the marker remains; if the entire app-data store, including the marker, is
removed, a later run cannot distinguish that from a first run and surviving
backups may be orphaned. The workspace is at the target volume root and the
database is under `%LOCALAPPDATA%\UniversalModLauncher\installations`.
Limitations: no ReFS, removable,
network, or UNC volumes;
per-directory case sensitivity is not detected, except for the `BepInEx\patchers`
listing (q76 L1) and a `BepInEx` folder in which `patchers` would be created (q81); hard links can be detected
but not prevented, and an extra hard link to a backup made during an
operation keeps the old content outside the launcher's control. The volume-root
guard was tested on actual volume, temporary-directory, and invalid handles,
not by creating a `subst` or `DefineDosDevice` mapping. Live device-namespace
remapping, in-place reparse-tag changes to held ancestors and NTFS file-ID reuse
remain unverified. Since 2026-11-28 a mod with missing files can be repaired
by reinstalling it (see *Verify files and repair*); a modified owned file
still blocks updates, uninstallation and repair, and the loader has no repair;
power loss was not tested. The remediation tests used temporary roots; C7
later used the authorized Inscryption test copy for app-driven installation
and attempted runtime verification. Previous test-only
`gameId:rootId` journals are not migrated to identity-only keys and must not be
reused for recovery with this version.

#### Hot journal after a crash (2026-12-05)

A native runtime check found that a launcher process killed inside an ownership-store write
transaction leaves `installations.db-journal` as a hot rollback journal. SQLite rolls a hot
journal back on the first read of the next connection, before `journal_mode = TRUNCATE` can take
effect, and in the default delete mode it then deletes the journal. The store already holds the
journal as a guard file (read and write sharing, no delete sharing), so the delete failed, every
start reported a disk I/O error, the records stayed unavailable and all installation actions
were disabled. `profiles.db` used the same guards and was affected the same way (reported as
"refused"); `launcher.db` holds no guards and was not affected.

Fix: both stores now run `PRAGMA locking_mode = EXCLUSIVE` as the very first statement of a new
connection, then an explicit first read (`PRAGMA schema_version`). That read guarantees that a
hot journal is rolled back in exclusive mode, whichever of the later pragmas would or would not
read the database in a given SQLite version; then come the existing pragmas (`journal_mode = TRUNCATE`, full synchronisation, and for
profiles `trusted_schema` off and `quick_check`), then `PRAGMA locking_mode = NORMAL`; the next
read releases the lock. In exclusive locking mode SQLite finishes a rolled-back journal in place
(its header is zeroed) instead of deleting it, so the rollback completes while the database and
journal guards stay held. Every result is checked; a failure fails the open closed (for profiles
as "refused", never as damaged content that could be renamed aside). A `journal_mode` other than
`truncate` is also "refused" for profiles (before 2026-12-05 it was classified as damaged).

The profiles store reads the SQLite header itself before SQLite opens, so that a newer file is
left untouched. There is one exception: when that header looks newer (or damaged) and a hot
journal carrying the SQLite magic is present, SQLite rolls the journal back, writing to the
file, before the newer verdict is given; the rollback only restores the file's own last committed
pages. A killed writer can leave page 1 torn while the committed page 1 is in the hot
journal; that header then looks damaged or newer although the rollback would repair it. An
existing journal is therefore held through its guard before the header is judged, opened as an
existing file only (`ISecureDirectory.OpenGuardFile`, never created; a missing journal is still not
created before the header passed); when the header looks damaged or newer and the guarded
journal starts with the SQLite journal magic, the verdict waits until SQLite has rolled the
journal back, and the header is checked again. Any failure on that path is "refused", never
"damaged" (a lock held by another process stays "in use", so the user can try again), so "Start with empty profiles" is not offered for a file the journal could repair; a
header that is still newer after the rollback is reported as newer. The ownership store has no
pre-read of the header: the SQLite open is its first read, so it needs no such step.

Security review (2026-12-05, `security-reviewer`): acceptable, no critical, high or medium
finding. Its low findings are fixed: unreadable records no longer show "No updates" or "Nothing to
update" (the update count is unknown, the Updates card shows "Updates unknown", and the Library
summary hides both totals and reads "installed mods unknown" and "update status unknown"); the
torn-header case above; and the journal-mode classification.

Alternatives rejected:

- **Delete sharing on the journal guard.** Windows (POSIX delete semantics on NTFS) would remove
  the name while the guard still holds the old file. SQLite, or another program, could then
  create a new journal under that name that no guard anchors, so the guard would no longer pin
  the journal's identity, link count or reparse state; without POSIX semantics the delete-pending
  name would instead block the next journal. Either way the guard's purpose is lost.
- **Recovering before the guards are taken** (check the journal, let SQLite roll back and delete
  it, then take the guards). This opens a window in which the journal is opened by name without
  a held handle: it could be swapped for a link or another file between the check and SQLite's
  open. The exclusive-mode rollback has no such window.

Verified by `SqliteHotJournalRecoveryTests` (Launcher.Installers.Tests): the crash host holds an
uncommitted write transaction that has spilled rewritten pages into the database file and is
then killed; the test checks the journal is hot (SQLite journal magic) and the database file
changed, then that the next store open succeeds, the database is byte for byte the committed
one, the journal is no longer hot, ownership records and unfinished installation transactions
equal their committed values, and the interrupted uninstall in the journal is still rolled back
by recovery to the exact installed tree. The same is checked for `profiles.db`, and
`ProfilesFile_WithATornHeaderAndAHotJournal_IsRestoredNotReportedDamaged` repeats it with page 1
journaled and then torn (header zeroed, or `user_version` set far above the current version):
the committed profiles come back, the file is byte for byte the committed one and no reset is
offered. With the fixes removed the tests fail (disk I/O error; "refused"; "damaged"; "newer").
`AJournalModeOtherThanTruncateIsRefusedNeverTreatedAsDamagedContent` covers the classification.
When the profiles store finds a journal with the magic before it opens and the journal is no
longer hot afterwards, it logs one Information line without a path or name ("The profiles file was
rolled back from a hot journal left by an interrupted write", with whether the header verdict was
deferred). The ownership store has no logger (it is constructed from a directory only), so it logs
nothing; adding one would change its constructor and composition and was left out.
`ProfilesFile_DeferredRecoveryBlockedByALock_IsBusyNotRefused` holds SQLite's pending byte during a
deferred recovery ("in use", then recovered once the lock is gone), and
`ADamagedFileWithAnInvalidJournalCarryingTheMagicIsRefusedAndNeverReset` plants a journal with
the magic that cannot be replayed beside a damaged file: every open is "refused", no reset is
offered and both files stay unchanged; without the journal the file is reported as damaged.
When records are unavailable, the game overview's Installed Mods card shows "Installation records
unavailable" with "Install and uninstall are disabled to protect existing files.", the counts read
"Mods unknown" and "Updates unknown", and the Updates card shows "Updates unknown" instead of
"Nothing to update" (`InstalledRecordsUnavailableUiTests`, headless).

#### Batch transaction (UML-F6 phase 1, 2026-12-05)

Backend only ([ADR 0013](decisions/0013-atomic-multi-mod-transaction.md), accepted with O1 to O9
as recommended). No caller, service implementation or UI uses it yet; the Core
`IModInstallationService.ApplyBatchAsync` and `CheckBatchAsync` refuse by default. Reviewed by
`security-reviewer` (no critical, high or medium finding); its low and informational items are
fixed as described below (ADR 0013 implementation notes 13 to 19).

- **One transaction, one lock.** `BepInExInstaller.ApplyBatch` holds one `TargetSession` from the
  recovery of unfinished rows to the end of cleanup. Entries: `Remove`, `Install`, `Change`, and
  `Repair` (only through `ModBatchRequestEntry.ForRepair` / `ModBatchCommandEntry.ForRepair`, alone
  in its batch). At most 128 entries, unique stable mod IDs, so neither the loader nor the batch
  owner ID can be an entry.
- **Everything checked before the first change.** Loader verified once; every package opened with
  read sharing only, held until the batch ends, and checked for size, SHA-256, manifest and policy
  (including the loader constraint); records read once and every recorded entry's version and
  package SHA-256 compared with what the caller confirmed (`Install` must not be recorded); then
  one combined plan (`InstallationPlanner.PlanBatch`). Any conflict in any entry, a limit (8,192
  operations, 2 GiB staged) or too little free space on the workspace volume (staged bytes +
  256 MiB, a failed query refuses) refuses the whole batch before anything is journaled. Records
  that no longer match what the caller confirmed (or an `Install` of a mod recorded by now) are
  the typed outcome `PlanChanged`. The records are compared before any package is read, and an
  early bound (recorded files of every `Remove`, then each entry's minimum backups and
  placements after its package is verified, before the next is read) refuses over the limits
  before any owned file is opened; the exact check on the plan stays.
- **Planning rules.** Every moved owned file is proven (file ID, one link, size, SHA-256) and held;
  the absent-file rule applies only to a `Repair` entry; an owned destination is accepted only when
  the same batch moves that file away first (or, for the repair's own mod, released it as absent);
  an unmanaged entry is a conflict; two entries placing one destination (also differing only in
  case) are `DuplicateDestinationInBatch`; a file/directory change of one path is
  `PathKindChangeInBatch` (O9). Conflicts carry `EntryModId`.
- **Journal format 2, schema v4.** One `transactions` row (`kind = 'Batch'`, owner
  `@cryostation:batch`, `format = 2`), one `transaction_mods` row per entry, every operation's
  `mod_id`. The v3 to v4 migration is additive and runs in one SQLite transaction; a failure leaves
  v3, and an unfinished v3 row stays format 1 and is recovered by the unchanged resolver. Older
  launchers refuse a v4 database ("created by a newer version").
- **Execution.** Stage every placement, `Staged` (cancellation honoured until here, O8), then all
  directory creations, all backups, all placements (each journaled before and after, backups
  re-verified immediately before their move), link check, `BeforeCommit`, the absence re-proof for
  released paths that the batch does not place again, and for a released path that its own mod
  placed again the proof that the held parent has the staged file (by file ID) at that name and
  no other entry at the recorded name or the upper- or lower-case forms (a case-sensitive folder;
  mixed-case forms are not asked for, as for the absence proof), then **one** `CommitBatch`.
  Cleanup after the commit goes through the resolver's shape check.
- **Commit.** Refused unless the row is an applying format-2 batch whose mods and operations read
  exactly and have the batch shape, and the commit changes exactly its journaled mods, each in its
  role and journaled release, and the records still say what was journaled; never touches the
  loader tables. `Commit` and `CommitLoader` refuse a batch row; `Commit` also refuses a loader row.
  `CreateTransaction` accepts only a stable mod ID or the loader owner ID, and a single-mod install
  request needs a stable mod ID.
- **One journal shape** (`BatchJournalShape`, Core) for the writer, the commit and the resolver:
  only directory creations and placements for an installing role and backups for a recorded role;
  never a restore of a retained original, a retained backup or a reference to another
  transaction's workspace.
- **Recovery.** Unchanged rollback and completion per operation; a malformed row (format, owner,
  kind, mods, operations, or any stored value that does not parse exactly, which loads as
  `MalformedFormat` instead of throwing) is `RecoveryRequired` and kept exactly as found, state
  included. Batch rows roll back relative to `BepInEx\plugins`.

Evidence (temporary fixture games only): `BatchTransactionTests`, `BatchCrashTests` (process
kill at every boundary of the five batches of ADR 0013, 108 kill points in all),
`BatchJournalTests`, `SqliteInstallationStoreBatchTests`,
`WindowsInstallationFileSystemTests.AMoveNeverReplacesAnExistingFileOrDirectoryOfTheExactName` and
two IL tests; seven negative checks, and eleven more for the review fixes (L1 to L5, I1, I4).
Details, counts and the decisions made in code: ADR 0013 > *Implementation notes (phase 1)*.
Power loss and real-copy runs are not verified.

### C3 application wiring

The production composition stores `installations.db` and its marker under
`%LOCALAPPDATA%\UniversalModLauncher\installations`; the hidden `.cryostation`
transaction workspace is created at the root of each target volume. The store
fails closed when the database is missing but its marker remains. If the
entire app-data store, including the marker, is deleted, the next run cannot
distinguish that from a first run; the workspace and orphaned backups may then
remain without a journal.

Install and update require a currently trusted signed catalog, a completed
download matching the signed release, a registered supported game root, and
eligibility evaluated over the union of catalog and UMOD `requiredGameIds`.
Development installed-state previews are presentation-only and disable all
game-changing actions. Uninstall deliberately does not require the catalog or
required games to be available: it is limited to journal-owned files whose
identity and content still match. Modified, missing, shared, or unowned files
remain protected by the Phase 4 backend.

### C4 pinned BepInEx loader

The loader is a separate installation responsibility, not a catalog or UMOD
operation. The service accepts only Inscryption and Skul, selecting a pinned official
Windows BepInEx 5.4.23.6 ZIP by game architecture. Inscryption uses the x86
archive (641,457 bytes, SHA-256
`a4024dafaca5d3784097e34b3c2921415030c0b461e52f30053ed8914be9622d`); Skul
uses the x64 archive (642,076 bytes, SHA-256
`6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`).
Retrieval uses the existing HTTPS-only bounded client. The installer checks
the exact package digest and size, archive entry allowlist, duplicate names,
path shape, per-entry and total expansion limits, and hashes every entry
before staging. Only the allowlisted loader files are installed; release
notes are not copied.

Loader ownership is recorded in separate schema-v3 tables, migrated from
schema v2, and uses a reserved transaction owner ID. A detected external
BepInEx 5 install is used as-is,
never adopted or overwritten. Uninstall removes only the complete set of
recorded files whose file IDs, sizes, link counts and SHA-256 values still
match; changed or unowned files and created directories are preserved.
Interrupted work uses the shared journal and root-relative recovery. For an
in-use directory, recovery retries up to 19 times with 100 ms between
attempts; a persistent lock or unprovable identity remains visibly
`RecoveryRequired`. The app asks for explicit confirmation before install or
uninstall. Automated loader tests use temporary roots. C7 subsequently
verified BepInEx and sample startup on both approved copies, followed by
app-driven removal and SHA-256 restoration of all 610 original game files.
Generated unowned logs/configuration/cache files remain. No Steam source
installation was written by those operations. See
[PROJECT_STATE.md](../PROJECT_STATE.md#c7-skul-configuration-migration-and-restored-copies-verified-2026-11-07)
for runtime evidence, shared-profile effects, and the remaining acceptance
gates; this is not broader gameplay or clean-machine verification.

On 2026-11-07, the owner approved a scoped path for pre-existing files at
pinned loader destinations. Schema v3 adds verified original-file backup
metadata, migrated from earlier schemas. The installer may transactionally
back up and replace only a safe regular file with a link count of one; reparse
points, directories, hard-linked files, and other unsafe entries remain
conflicts. The backup is recorded by transaction, workspace name, file ID,
size, and SHA-256. Uninstall restores that original only while both the
launcher-installed replacement and retained backup still match their recorded
identity and content. Backup and restore operations use the shared journal, so
rollback and process-crash recovery preserve both versions or fail closed.
Changed or missing replacements/backups are never overwritten or deleted.
These behaviors are covered by isolated temporary-root lifecycle, migration,
and process-crash tests. C7 applied and removed the architecture-matched
loader through the app on both approved copies.

**Existing Mono search-path preservation (2026-11-07):** C7 identified a
configuration regression: replacing Skul's legacy Doorstop file discarded
its explicit `2020.3.34` library-directory setting. The libraries were already
present; replacing game assemblies was unnecessary. The installer now reads
the securely held original configuration with a **16,384-byte** limit and
strict UTF-8 decoding (optional BOM). It recognizes only
`[UnityDoorstop] dllSearchPathOverride` or
`[UnityMono] dll_search_path_override`; duplicate active definitions are
rejected. Section-header comments are accepted; malformed headers or
unexplained trailing content fail instead of silently hiding a setting.
Matching surrounding quotes are accepted. A nonempty setting must
name one existing directory below the held game root, validated with the
shared package-path rules and held secure directory handles. Absolute/UNC
paths, traversal, lists, environment expansion, comment ambiguity, links,
missing directories, unsupported encoding, and an incompatible pinned
configuration layout fail before game writes. Empty/absent settings leave
the pinned configuration untouched; a directory's presence alone never
invents a setting.

The official ZIP's original size/digest, entries, and hashes are validated
**before** deriving only its configuration entry in memory. The journal,
staging checks, and ownership record use the generated file's actual SHA-256
and size; the package identity remains the authenticated original pin. Other
package bytes/settings, including the loader entrypoint, are unchanged.
Existing library files are not copied, adopted, or included in ownership.
The original configuration retains its verified backup and file identity.
Editing the generated file still blocks uninstall; rollback and crash
recovery use the same journal guarantees. Existing owned installations remain
idempotent: applying the migration requires normal verified removal and
reinstall, not manual config/database edits. Boundary, rejection, lifecycle,
tamper, and before/after-commit crash tests cover this path.

### C5 sample plugin fixture

The C5 sample is one BepInEx plugin DLL that writes a fixed line to the BepInEx
log. Its build uses the pinned, hash-checked BepInEx 5.4.23.6 assembly and
declares no game-specific assets or mod dependencies. The development catalog
and package are unsigned, so they cannot authorize installation. The launcher
only downloads and inspects the DLL as package data; it does not load or
execute it during browsing. Under C7, the sample was installed on the approved
Inscryption and Skul test copies, and diagnostic logs verified the exact load
marker and chainloader completion on both. The Skul preloader failure was
resolved by preserving the existing Mono search path, not by replacing game
assemblies. Broader gameplay compatibility remains unverified. C5 itself
does not modify or launch a game.

### Remove all mods (2026-11-27)

"Remove all mods" on the Installed Mods page restores every managed game by
running the existing uninstall operations in sequence. It is not a new way to
delete files.

- **Only orchestration.** `ManagedModRemovalService` (Core) calls
  `IModInstallationService.UninstallAsync` for each recorded mod of a game and
  then `IBepInExLoaderService.UninstallAsync` when the loader service reports a
  Cryostation-managed loader for that game. Every target validation, lock,
  ownership and hash check, journal entry, backup restoration, rollback and
  crash-recovery rule is the one documented above. External loaders are never
  touched; unowned files are never removed.
- **Order.** Games in the order their installations are listed; within a game the mods by ID, then the
  loader (the mod uninstall needs the plugin folder the loader created). The
  loader state is read again after the game's mods are gone.
- **Stop and report.** The first uninstall that returns anything but success
  ends the run. The result names the game, the step (mod or loader) and the
  uninstall's own outcome, and lists what the ownership records still contain,
  read again after the stop. There is no retry, repair, skip or force option.
  A loader state that is unavailable, incompatible or recovery-required also
  ends the run, because the game cannot be shown to be restored.
- **State after a stop.** Earlier games are fully restored. In the failing
  game, mods uninstalled before the failure stay uninstalled; the failing mod
  or loader is left exactly as its uninstall left it (a refused conflict
  changes nothing and keeps its ownership records; a failure inside a
  transaction is rolled back or marked for recovery by the installer as
  before). Later games are untouched.
- **Confirmation is binding** (security review 2026-11-27). The run receives
  the plan the user confirmed and compares it with the records before it
  removes anything: game IDs, mod lists, loader flags and, for every game, the
  folder. Each plan entry carries a keyed digest (HMAC-SHA-256, key random per
  service instance) of the normalised root path instead of the path, so a
  registration that was moved to another folder with the same mod list is a
  different plan. Every uninstall of the run goes to the root that was read
  with that plan. On any difference nothing is removed (`PlanChanged`).
- **Loader step.** A loader is uninstalled only when the confirmed entry
  listed a managed loader or a recorded interrupted operation (the
  confirmation row then says that the loader may be removed). If the loader
  turns out to be Cryostation-managed only during the run, the run stops with
  `PlanChanged` and the loader stays.
- **Records are read again** after a game's mods and before its loader step
  or before the game counts as restored. A mod listed then was installed in
  the meantime and never confirmed: the run stops with `PlanChanged`, the mod
  and the loader stay. Records that cannot be read again stop the run as
  failed. `PlanChanged` during a run keeps the uninstalls already done and is
  reported with their counts.
- **Unknown loader state.** A supported game whose loader state is
  unavailable or incompatible is listed as a target even without recorded
  mods (the state can hide a recorded loader). The confirmation shows the
  note, and the run stops at that game unless the state can be read by then.
  Such a game is never dropped, so the result is never "nothing to remove" or
  "all mods removed" while it exists.
- **Cancellation** ("Stop after this step") is honoured only between steps.
  An uninstall that has started never receives the run's token
  (`CancellationToken.None`); it finishes, or fails and rolls back, by its
  own rules. The loader status read is not cancelled either, because the
  loader service reports a cancelled read as "unavailable".
- **Other actions during a run.** The App closes a shared `GameChangeGate`
  for the duration of a run: per-game Install/Update, Uninstall and the loader
  actions are disabled with the reason, and open confirmations are withdrawn.
  The gate works in both directions (review of 2026-11-28): it counts the
  per-game install, update, uninstall and loader operations that are in
  flight, and while the count is above zero "Remove all mods" can be neither
  requested nor confirmed and says why; an open confirmation stays and waits.
  Each side reads the other's state and sets its own on the UI thread without
  an await in between, so the check and the start cannot be interleaved; the
  per-game mod uninstall also reads the gate itself, not only its button
  state. The gate changes its state before it notifies anyone. If a listener
  fails while the gate closes, the run does not start (the service is not
  called) and is reported as failed; the gate is reopened and the action
  returns to idle in every case, including a result that cannot be described.
  This covers only this launcher process; the record re-read above and the
  per-target lock are the checks that do not depend on the UI.
- **Summary.** When the records cannot be read again after a run that stopped
  early, nothing is listed and the summary says so ("Open each game to check
  what is still installed") instead of pointing at an empty list.
- **Unavailable.** Without an installation service, with a development
  preview, or with unreadable records the action is disabled with the reason;
  the service refuses a preview snapshot itself.
- **Known limits.** Records of a game whose folder is no longer registered or
  available are not listed and not removed. A user file placed inside a folder
  the launcher created keeps that folder and its created-directory record (the
  existing uninstall rule). A per-game operation of this launcher process that
  is in flight blocks the request and the confirmation; an operation that
  another launcher process or another program runs is not seen by the gate,
  and there the per-target lock makes the loser report "busy", which stops
  the run. A plan read while a per-game operation was in flight (the request
  itself is blocked then, but an operation may start while the plan is being
  read or while the confirmation is open) can be out of date; the run's own
  comparison with the confirmed list decides. Between the record re-read and
  the loader uninstall there is still a short window for changes from outside
  this process; the loader uninstall's own checks apply there. A plan is
  valid only for the service instance that produced it.

Tests: `ManagedModRemovalTests` (Installers, 11: real services, handle-based
file system and SQLite store on temporary fixture games: Inscryption with a
managed loader and two mods, Skul with an external loader and two mods) cover
full restoration by SHA-256 with empty ownership tables and preserved unowned
files, a failing second game, a changed managed loader, a stop during a step
(that uninstall completes, the loader stays), a cancelled token before the
start, a confirmed list that no longer matches, an install that completes
between two steps (run stops, new mod and loader stay), a registration moved
to a second copy with the same mods (nothing removed from either copy), a
game whose loader state cannot be read, the unowned-file-in-a-mod-folder case
and the empty state. `ManagedModRemovalServiceTests` (Core, 12: scripted
records, registrations and services) cover the loader-step rule, the root
binding, the recovery entry, unknown loader states, stops during mod and
loader uninstalls (no uninstall receives a cancellable token), the record
re-read and unreadable records. Negative check: without the root comparison
and the loader-step rule, 4 Core tests and 1 Installers test fail. App tests
(`RemoveAllModsTests`, `ModStatusUiTests`) cover the two-way gate: a mod
installation, a mod uninstall and a loader removal that stay in flight each
disable the request with the reason and release it when they end with
success, cancellation, rollback, conflict or an exception; an operation that
starts while the confirmation is open disables confirming (view model and
headless view); overlapping operations; a failing gate listener; a result
that cannot be described; and the summary wording when the records cannot be
read afterwards. Negative check: with the game-operation guard switched off,
3 App tests fail. It has not been run against the real game copies.

### Verify files and repair (2026-11-28)

"Verify files" compares what the ownership records list with what is in the
game folder. "Repair" reinstalls one damaged mod through the existing
operations. Owner-approved feature (UML-F3). Verified against temporary fixture
games and headlessly; not run against a real game copy.

**Verify (read-only).**

- **What is compared.** For one recorded mod: every owned file (it exists, is
  a regular file, is the recorded object by file identity, has exactly one
  link, the recorded size and the recorded SHA-256) and every folder created
  for it (it exists, is a directory, is the recorded object). For the
  Cryostation-managed loader: its owned files, and the original game files it
  keeps in the workspace for uninstall. These are the checks the uninstall
  applies, so the result says what an uninstall would find. An external loader
  has no record and is not verified.
- **Classes.** Intact; modified (other content or size, or another file at
  the place); missing; unexpected (a link or junction at the entry or above
  it, a folder in place of a file or the reverse, a second hard link, a file
  in use, an entry that cannot be read). A created folder is intact, missing
  or unexpected (a link, a file, another folder).
- **It changes nothing.** `BepInExInstallationVerifier` (Installers) opens
  entries through the held, link-rejecting handles, reads them and closes
  them. It creates, writes, moves and deletes nothing, changes no record and
  never recovers an interrupted operation; it reports that one is recorded
  and leaves it to the next install or uninstall. It never creates a
  workspace: `BepInExVerificationService` does not ask the workspace provider
  (which creates the folder) but only works out where the workspace is and
  opens it; a workspace that does not exist makes the saved originals count
  as missing. It has no network code. Files are opened with read access
  only (`ISecureDirectory.OpenFileForRead`: no DELETE and no write access),
  not with the open the installer uses to move a file.
- **The offer check is read-only too** (security review of 2026-11-28). For
  a damaged mod the button also asks whether a repair can be offered
  (`IModRepairService.CheckAsync`). That check reads only the catalog this
  session has already loaded (`ICatalogService.LoadedResult`; it never calls
  `LoadAsync`, which contacts the source on a session's first call), the
  download list and the ownership records. It asks no loader or installation
  service, so it cannot create the workspace folder. Without a loaded signed
  catalog no repair is offered and the text says to load the catalog.
  `LaunchingArchitectureTests.VerificationCodeOnlyReadsFilesAndRecords`
  follows every method reachable from the verifier, the verification service
  and `CheckAsync` through the IL and pins the contract members they call to
  ten file and record reads, the per-target lock, the loaded catalog and the
  download list.
- **Lock.** The comparison holds the per-target lock (a lock file in the
  launcher's data folder, not in the game), so an install or uninstall of the
  same folder cannot run in the middle of it. Whoever comes second gets
  "busy".
- **Target.** The folder must be the registered folder of the game by file
  identity. A folder that is a link or junction, or another folder, is
  refused and nothing behind it is read.
- **Report and log.** The report holds the counts per class and every item
  that is not intact, with its path relative to the plugin folder (mod) or
  the game folder (loader). The UI shows it. The local log receives the game
  ID, the mod ID (or "loader"), the status and the counts, never a path.

**Repair.**

Since UML-F6 phase 2 (2026-12-05) a repair is **one batch transaction**
(ADR 0013); see *Repair as one transaction and "Recover now"* below. That
replaces the uninstall-then-install sequence of 2026-11-28: the bullets on the
advance check, the two steps, the table, "No downgrade", cancellation and the
known limits below describe that earlier design where they speak of an
uninstall and an install, and are kept as history.

- **Only the existing operations.** `ModRepairService` (Core) calls
  `IModInstallationService.CheckBatchAsync` and then `ApplyBatchAsync` with
  one `ModBatchCommandEntry.ForRepair` entry for the installed version (until
  2026-12-05: `UninstallAsync`, then `InstallAsync`). It has no file-system,
  store or installer reference of its own. The installing part is the normal
  one: a current signed catalog, the release listed for the game, a completed
  download that matches the signed release, package size, SHA-256 and format,
  eligibility, target validation, journal and rollback.
- **One exception to the strict conflicts.** In a repair an owned file that is
  provably absent is not a conflict: nothing is backed up for it, its record is
  released, and the batch places it again (proved by file ID before the
  commit). The rule, its proof of absence and its callers are in
  [ADR 0006, amendment of 2026-11-28](decisions/0006-bepinex-installer-transactions.md#amendment-2026-11-28-repair-path-exception-owner-approved-feature-uml-f3)
  and ADR 0013. Since phase 2 only a batch `Repair` entry can ask for it; the
  single-mod uninstall no longer has the rule at all. A normal Uninstall, an
  Update and "Remove all mods" cannot reach it.
- **Changed files stay untouched.** A changed, replaced, linked or in-use
  owned file blocks the repair. There is no overwrite and no force. The
  repair is then not offered and the explanation names the files and says
  what the user can do: delete them, after which they are missing and a
  repair puts the originals back. If a file is changed after the check, the
  uninstall itself refuses and nothing is changed.
- **Offered only for the installed release.** The service verifies again
  itself and repairs only a mod that was compared and found damaged. Before
  the uninstall it requires: a signed catalog already loaded in this session
  (never a request to the source, never an unsigned or fixture catalog) that
  lists the installed version for this game with the package SHA-256
  recorded at installation, usable ownership records (never a development
  preview), and the release's eligibility judged without the mod itself.
  Otherwise nothing is changed and the reason is shown. The same version
  number with another package hash is not the installed release.
- **Bound to what was confirmed** (security review of 2026-11-28). The repair
  command carries the version and package SHA-256 the user saw. When the
  fresh verification finds another version or package, nothing is done. The
  App drops an offer and an open confirmation as soon as the installation
  records change.
- **Checked again after the wait, then checked in advance.** Waiting for the
  package has no upper bound, so afterwards the service verifies and plans
  again and requires the same version, package and download request.
  Immediately before the uninstall it calls
  `IModInstallationService.CheckInstallAsync`, which runs everything the
  install checks before it changes anything, with the mod itself treated as
  not installed: signed catalog, completed download, the package's bytes,
  size, SHA-256 and manifest, eligibility over the union of the catalog's and
  the manifest's required games, the loader and the package's loader
  constraint, and the destinations. It changes nothing: it requests no
  workspace, creates no transaction and reports an interrupted operation
  instead of recovering it
  (`LaunchingArchitectureTests.TheAdvanceCheckOfAnInstallationOnlyReads`).
  When it refuses, nothing is uninstalled and its message is shown. A service
  without such a check refuses by default.
- **Package.** The completed download of exactly that release from this
  session is used. If there is none, the release is queued through the normal
  download queue (HTTPS, size, SHA-256, format, cache) and the repair waits
  for it before it changes anything; a failed download ends the repair.
- **Stop and report.** The uninstall runs once. The install runs once, except
  that a "busy" answer, which changes nothing by contract, is tried again for
  a bounded time (20 tries, half a second apart). Nothing else is retried,
  and nothing is skipped or forced.
- **No downgrade.** The repair's install carries "the mod must not be
  recorded"; the installer decides that under the target lock. If something
  else installed the mod after the repair's uninstall, the install refuses,
  that installation stays exactly as it is, and the summary says that the mod
  was installed by something else during the repair.

  | Where it stops | State of the game |
  |---|---|
  | A check or the download fails, or the user cancels before the uninstall | Unchanged |
  | The uninstall refuses a file (conflict), is busy or is rejected | Unchanged; the conflict lists the files |
  | The uninstall fails inside its transaction | Rolled back by the installer: files and records as before, including the record of an absent file; or marked for recovery by the installer as for every uninstall |
  | The advance check of the installation refuses | Unchanged; the check's own message is shown |
  | The install fails after the uninstall | The mod is uninstalled: its files are gone, the records no longer list it, and an install that failed inside its transaction was rolled back. The summary says so and tells the user to install the mod again |
  | Something else installed the mod between the steps | That installation is untouched; the summary says so and asks for a new verification |
  | Everything succeeds | The mod is installed again; a final verification decides between "repaired" and "installed again, but not everything is intact" |

  After the last step the service verifies once more and reports what it
  finds; when that check fails, no state is claimed.
- **Cancellation.** A repair can be stopped while it checks or obtains its
  package. The uninstall and the install never receive the caller's token:
  each finishes, or fails and rolls back, by its own rules.
- **Gate and lock.** The App's `GameChangeGate` has a repair state. While a
  repair runs, the per-game Install/Update, Uninstall and loader actions and
  "Verify files" are disabled with the reason, and "Remove all mods" can be
  neither requested nor confirmed. A repair can be neither requested nor
  confirmed while "Remove all mods" runs or another per-game operation is in
  flight, and a verification counts as such an operation. The check and the
  start happen on the UI thread without an await in between. This covers
  only this launcher process; between the uninstall and the install of a
  repair the per-target lock is free, as it is between the steps of "Remove
  all mods".
- **Known limits.** The uninstall and the install are two transactions (a
  single repair transaction is an open owner decision, see the ADR 0006
  amendment). Between them the per-target lock is free. Another launcher
  process or another program can act there; the install's own checks then
  decide, a game that stays busy longer than the bounded retry leaves the mod
  uninstalled, and a version installed by someone else is kept, not
  downgraded. Since the re-review of 2026-11-28 the gate also covers what a
  run depends on: while "Remove all mods" or a repair runs, the catalog is
  not refreshed ("Refresh", "Check for updates"), no finished download is
  removed from the list, and no game folder or executable is registered,
  changed or removed; each control is disabled with the reason and its
  command checks the gate itself. Still not covered: launching a game, a
  second launcher, and other programs. The package file is not held open
  between the advance check and the install (that would need a handle that
  lives across two service calls; recorded, not built), so a program that
  rewrites or deletes the cached package in that window makes the install
  fail; the mod is then uninstalled and the summary says so. A cleanup that
  fails after the uninstall's commit has the same effect: the uninstall
  result carries `CleanupPending`, the install is refused until the cleanup
  works, and the repair summary says that temporary files are still there.
  The summary says "repaired" or "still differences" only about files the
  final check compared; when that check could not compare, it says that the
  mod was installed again and that its files were not checked. If the launcher process ends
  between the two steps, the mod stays uninstalled and nothing says so at the
  next start, because no record of an unfinished repair exists (a "repair
  interrupted" notice is a follow-up idea, not built). The loader panel does
  not read the loader state while the gate is closed, because that read takes
  the game's lock; it reads it when the gate opens. Only mods are repaired:
  the loader is verified but not repaired.
  A mod whose installed version is no longer in the signed catalog cannot be
  repaired. A folder the launcher created that was replaced by another folder
  does not block a repair; the uninstall leaves the other folder alone.

Tests: `ModVerificationAndRepairTests` (Installers, 44: real services,
handle-based file system and SQLite store on a temporary fixture game with a
scripted catalog and download queue) cover intact, modified, replaced and
missing files, a deleted created folder, a junction in place of a created
folder and of the game folder, a hard link, a folder in place of a file,
another folder than the registered one, a mod without a record, the lock and
an interrupted operation, the path-free log line, repairs of a missing file,
of a deleted created folder and of a mod whose files are all gone (every hash
equals the installed state), an intact mod, a modified file before and after
the check, the seven catalog cases in which the installed release is not
granted, a loader that cannot take a mod, a package fetched through the
queue, a failed download, cancellation, a game that becomes busy, an
uninstall that rolls back, three ways the reinstall fails (the game is then
as it was before the mod was installed), and the absent-file rule (see the
ADR). `LoaderVerificationTests` (Installers, 5) cover the managed loader, its
saved originals, a missing workspace that is not created and an external
loader. `ModRepairServiceTests` (Core, 36) cover the order of calls, the
repair command, the tokens, every uninstall outcome, exceptions and the final
check with scripted services. `ModIntegrityTests` (App, 30) cover the result
texts, the offer, the confirmation, each repair outcome, the gate in both
directions and the real game overview with headless clicks. The IL tests are
`VerificationCodeOnlyReadsFilesAndRecords`,
`TheReachabilityWalkSeesTheWritesOfAnUninstall`,
`OnlyTheRepairPathCanAskForTheAbsentFileRule` and
`RepairIsOrchestrationOverTheExistingInstallAndUninstall`
(`LaunchingArchitectureTests`), plus
`InstallerIsolationTests.TheAppCannotAskForTheRepairOnlyUninstallRuleItself`.
Negative checks: with the absence proof weakened 3 tests fail, with the flag
applied to every uninstall 2 fail, without the package-hash comparison 1
fails.

Security review of 2026-11-28 (one medium, five low findings, all fixed).
The new tests were written first and failed against the code as reviewed (9
of 9): a repair whose reinstall cannot work never starts the uninstall
(package corrupted or deleted after the download completed, a required game
named only in the manifest, an external loader outside the package's
constraint, the catalog replaced while the package downloads); a version
installed by another installer handle between the steps is not downgraded;
verifying and checking a damaged mod asks the workspace provider nothing and
the catalog source nothing; something that appears where an absent file was
released rolls the repair's uninstall back. Since then
`ModVerificationAndRepairTests` has 60 tests, `ModRepairServiceTests` 52 and
`ModIntegrityTests` 34; `WindowsInstallationFileSystemTests` covers the
read-only handle and `CatalogServiceTests` the loaded result. The re-review
(four low items) added the gate for refresh, download removal and
registration, the `CleanupPending` flag, the "state not confirmed" outcome
and the texts for a rolled-back uninstall and for files named by the advance
check (Core 5 tests, Installers 1, App 2).

#### Repair as one transaction and "Recover now" (UML-F6 phase 2, 2026-12-05)

ADR 0013 phase 2, owner decisions O1 to O9 as recommended. Evidence: build and
automated tests on temporary fixture games and headless UI tests; no real game
copy, no native window.

- **Service.** `BepInExInstallationService` implements `CheckBatchAsync` and
  `ApplyBatchAsync`: one catalog result for the whole batch (`LoadAsync` with
  `refresh: false`), every installing entry prepared like a single install
  (signed catalog that grants install authority, the release listed for the
  game with exactly the confirmed package SHA-256, the completed download of
  that release, eligibility), then one installer call. A batch that only
  removes needs no signed catalog. An empty batch, an unsigned or fixture
  catalog, a download that does not match, or a release that is not listed
  refuses before the installer is called.
- **Repair.** `ModRepairService`: verify, plan, fetch the package, verify and
  plan again (same version, package and download request), `CheckBatchAsync`
  (read-only: no workspace, no transaction; an unfinished journal is reported,
  not recovered), write the note, one `ApplyBatchAsync`, final verification,
  remove the note. A busy answer, which changes nothing, is tried again (20
  tries, half a second apart); nothing else is retried. The outcomes are
  repaired, repaired with findings, repaired but not confirmed, not offered,
  package unavailable, cancelled, blocked (a conflict) and repair failed; a
  repair failure is one of rolled back (the mod as it was), refused before any
  change, recovery required, or an unexpected exception (nothing claimed).
  "Uninstalled after a repair", `ReinstallFailed` and `ReplacedDuringRepair`
  no longer exist (O5: the sequential paths are removed, not kept beside the
  batch). A batch result `PlanChanged` (the records no longer list the
  confirmed release) is "not offered: installed version changed".
- **Cancellation (O8).** The caller's token reaches the batch, which honours
  it until its files are staged and rolls back; afterwards it runs to its end.
  The App shows "Cancel" only before the change starts.
- **Repair note (O6 A).** Kept as the cross-window and next-start record. The
  note is written in format 2 (`IsOneTransaction`); a format-1 note of an
  earlier two-step repair is still read. An interrupted format-2 note says
  that the mod is never half repaired and points to "Recover now".
- **"Recover now" (O7 B).** Two new Core members with refusing defaults:
  `IModInstallationService.CheckRecoveryAsync` (read-only:
  `NothingRecorded`, `InterruptedChangeRecorded`, `Busy`, `Unavailable`; the
  registered folder only, no workspace created, nothing recovered) and
  `RecoverAsync` (the existing recovery that every install, uninstall and
  batch runs first, under the target lock). The game overview reads the state
  when it opens and after this window's game-changing operations end, never
  at launcher start and never while the gate is closed; nothing recovers
  automatically. While a change is recorded, a Warning banner is shown and
  Launch of that game is disabled (view-model state). "Recover now" counts as
  a game operation in `GameChangeGate`, is disabled with the reason while the
  game runs or another operation runs, and its result is read again from the
  records afterwards. `RecoveryRequired` keeps Launch blocked.
- **Unknown state and the launch-path read (security review M1, M2, L1).**
  Until a read has given a definite answer the state is *unknown*, and an
  unknown state blocks Launch as well (fail closed): "checking" while the read
  is pending or in flight, "could not check" with a Warning notice when the
  first read was busy, unavailable or failed. An overview opened while this
  window changes another game keeps its read request; the read follows when
  those changes end (before the fix it was dropped and Launch stayed enabled).
  A request made while a read is in flight is read once more afterwards.
  Launch itself reads the state again through `CheckRecoveryAsync`
  immediately before the game is started (`GameLaunchViewModel.LaunchPrecheck`,
  set by `MainWindowViewModel` to `InstallationRecoveryViewModel.CheckBeforeLaunchAsync`);
  only `NothingRecorded` lets the launch go ahead. A recorded change (for
  example one that another launcher window left since the overview read the
  state), a busy game, an unavailable state and a failing read keep the game
  from starting; the page then shows the banner or the "could not check"
  notice and Launch is disabled with the reason. The check is App view-model
  state: launching references no installation type
  (`LaunchingArchitectureTests`). A running recovery of a game blocks that
  game's install, update, uninstall, loader and registration actions with
  its reason (`GameChangeGate.BeginRecovery`, `BlocksGameActionsFor`), as a
  repair does; other games' actions and the catalog refresh stay available.
  Known limit: after a "could not check" answer nothing reads again on a
  timer; the state is read again when this window's changes of games end or
  when the game is opened again, as the notice says. A state that stays
  unreadable (for example damaged ownership records) keeps Launch of that
  game blocked in Cryostation.
- **Store hardening (security follow-up of phase 1).** `Commit`,
  `CommitLoader` and `CommitBatch` read the row's target, owner, kind and
  state by storage class and refuse a malformed row with
  `InvalidOperationException` instead of another exception type. The resolver
  accepts a format-1 row only when its owner is a stable mod ID or the
  loader's owner ID.
- **Architecture.** The App references no installer type; the IL tests pin
  that only `ModRepairService` creates a `ModBatchCommandEntry.ForRepair` and
  only `BepInExInstallationService` a `ModBatchRequestEntry.ForRepair`; both
  factories are `internal` (security review L2), and Core's
  `InternalsVisibleTo` list is exactly `Launcher.Infrastructure`,
  `Launcher.Core.Tests`, `Launcher.Installers.Tests` and
  `Launcher.Installers.CrashHost`; that
  the repair calls only `CheckBatchAsync` and `ApplyBatchAsync`, and that
  `CheckRecoveryAsync` and `CheckBatchAsync` never ask for the workspace.

Details, counts and negative checks: ADR 0013 > *Implementation notes (phase 2)*.

#### Repair note: "Repair interrupted" (UML-F5a, 2026-11-28)

Until 2026-12-05 a repair was two transactions with the per-target lock free in
between, so the launcher process could end after the uninstall and before the
reinstall (the amendment's known limit). Since UML-F5a the next start says so.
Since UML-F6 phase 2 the note is format 2 and describes one transaction (see
above); the rest of this section still applies.

- **The note.** Immediately before the repair's uninstall (after every check
  and the advance check have passed) `ModRepairService` writes a note through
  `IRepairRecordStore`; it is removed after the final verification, on every
  way the repair ends. If it cannot be written, nothing is uninstalled
  (`RecordUnavailable`); if another launcher window holds the note of the same
  mod, nothing is uninstalled either (`RunningElsewhere`). A note that cannot
  be removed is reported (`RecordLeft`) and changes no outcome.
- **Where and what.** `%LOCALAPPDATA%\UniversalModLauncher\repairs\`, beside
  the installation database and never in a game folder
  (`FileRepairRecordStore`). One file per game and mod, named by two truncated
  SHA-256 hashes (game ID; game and mod ID), so the name carries no ID, name or
  path. Content: one JSON line (format 1, game ID, mod ID, version, package
  SHA-256, the catalog display name if it can be shown as it is, start time in
  whole UTC seconds) and the SHA-256 of that line. No path, folder identity,
  user or machine name.
- **Running or interrupted.** The running repair creates the file exclusively
  (no sharing) through the held, link-free folder handle of the installation
  file system, writes it, flushes it and keeps it open. Reading it while a
  repair runs fails with a sharing violation, which means "running" (here or in
  another window). A note that can be opened is one no repair holds: the
  launcher that wrote it ended before the repair reported back. The end of a
  process closes the handle without removing the file, which is what the note
  is for. The note is removed through the handle that holds it (POSIX delete).
- **Checks on read.** The handle that is read must describe a plain file with
  one link (not only the name a moment before). At most 4 KiB; the hash must match; strict JSON with
  exactly the seven properties; stable IDs, canonical SemVer, lowercase SHA-256,
  name rules (no control, format, direction-override, private-use or unassigned
  characters, no unpaired surrogate, at most 128 characters), the game of this
  overview, and the file name must be the one derived from the content. Content
  that fails any check is shown as damaged: "a repair of a mod of this game was
  interrupted, but its note could not be read" (no Verify action, only Dismiss).
  A folder, a link or a file with a second hard link under a note's name is an
  *unexpected entry*: "an unexpected entry is in Cryostation's repairs folder";
  it is never removed, and "Dismiss" hides the message until the launcher starts
  again.
  A notes folder that is a link or junction is refused (nothing is written or
  read through it). The hash detects accidents, not a deliberate edit; a note
  grants nothing: its only action is the normal, read-only verification.
- **Notice.** Shown on the game overview when it opens: "Repair interrupted"
  with the mod name and version, "Verify files" (the normal read-only
  verification of that mod, shown in the file-check panel; it obeys the change
  gate) and "Dismiss". When the verification compared the files, or the records
  show the mod is no longer installed, the panel says what is true now and the
  note is removed; otherwise (busy, recovery pending, unreadable) it stays.
  When the notice's verification finds a recorded interrupted operation
  (recovery pending), the panel says what to do next (since 2026-12-05):
  install the mod again from its Details page, which first completes or rolls
  back the recorded step, then verify again. A verification started anywhere
  else keeps the general message.
  "Dismiss" removes only the note that was shown, only while no repair holds it,
  after reading it again through a handle that denies writing.
- **Other windows and the game.** Another window sees a running repair of a game
  by probing its note (opened for reading, shared, closed at once; a sharing
  violation means running; never creates anything; a folder that cannot be
  checked counts as running) and disables that game's Launch. A repair is not
  offered or confirmed while the launcher's own status shows the game starting or
  running.
- **Profile switches** already had a durable record (ADR 0011) and the
  "interrupted" notice with Finish, Undo and Keep; since ADR 0013 phase 3 a
  switch is one transaction and its record offers Dismiss (see *Named
  profiles* below).
- **Known limits.** A real process kill between the steps was not run; the
  installer test releases the note without removing it, which is what the end
  of a process does to it, and a new store over the same folder reports it. The
  notice appears on the game overview, not on the library or Installed Mods
  page. A window that is open while another window's repair is interrupted
  shows the notice the next time that game's overview opens.

Tests: `ModRepairServiceTests` (Core, +20: order of note and steps, refusal
when it cannot be written or is held elsewhere, removed on every end, a note
that cannot be removed, nothing written for a repair that ends before the
uninstall, rules); `FileRepairRecordStoreTests` (Infrastructure, 24: held and
removed, released and reported, refused twice, replaced, 13 damaged contents,
another mod's name, dismissing only what was shown, junction, folder and hard
link, no folder created by looking, invalid notes never written, no name or
path in the file name or log); `ModVerificationAndRepairTests` (Installers, +3,
real services: held between the steps and seen as running by a new store, an
end between the steps reported by a new store and verified as not installed,
a note that cannot be written stops the repair before the uninstall);
`InterruptedRepairNoticeTests` (App, 10) and 6 catalogue shots.

### Named profiles (2026-11-28)

A profile is a named, per-game list of pinned releases (mod ID, version, package SHA-256);
switching applies the difference through the existing uninstall and install. Owner-approved
feature (UML-F4), decisions in [ADR 0011](decisions/0011-named-profiles.md). Verified against
temporary fixture games and headlessly; not run against a real game copy.

- **A profile grants nothing.** It is local data the user can edit. Every release a switch
  installs must be listed by the current signed catalog for this game with exactly the pinned
  package hash (the same version with another hash is not the release; nothing is substituted),
  be eligible against the target set, and pass every check of the normal install. Unsigned and
  development-fixture catalogs never enable a switch. A switch that only removes needs no
  catalog, like a normal uninstall.
- **One transaction (ADR 0013, phase 3, 2026-12-05).** `ProfileSwitchService` (Core) makes
  every change in one `ApplyBatchAsync` of the installation service: `Remove` entries (recorded
  version and package hash), `Install` entries (an addition; a mod recorded meanwhile refuses the
  batch) and `Change` entries (update, downgrade or other package of the same version). Never the
  repair-only entry (`ForRepair` stays internal to Core), never a single-mod install or uninstall
  (IL test `ProfileSwitchIsOneBatchTransactionOfTheInstallationService`). The batch's own checks
  apply unchanged: one per-target lock for the whole switch, every entry compared with the
  records under that lock (`PlanChanged`, nothing changed), packages held and verified, journal,
  rollback, recovery. The token is honoured until staging (O8); there is no force, skip or
  overwrite.
- **Order and checks.** Removals, then version changes, then additions, each by mod ID. Before
  the confirmation every mod the switch removes or changes is verified; any changed, missing,
  replaced, linked, in-use or unexpected file stops the switch (the strict ADR 0006 rule,
  decision D3) and the files are named. After the confirmation the switch takes a per-game lock
  file, plans again (records, folder, catalog revision, steps and package requests must equal
  what was confirmed), downloads missing packages through the normal queue, plans again, runs
  the batch's read-only advance check (`CheckBatchAsync`), reads the records again (they must
  still be the plan's "before" list, which also covers mods the switch keeps), writes its record,
  and only then changes anything, in one transaction. A busy answer is tried again for a bounded
  time.
- **Never half switched.** The transaction commits, changes nothing (refused, rolled back,
  cancelled before staging), or, after a process exit or power loss, is finished or undone as a
  whole by the installer's recovery before the next change ("Recover now"). The record
  (`profile_switches`: state, the lists before and target, an outcome code, `format` 2; no path,
  no folder identity) is closed as `Completed`, `NotApplied` or `Cancelled`, and stays open only
  when the transaction needs recovery or ended with an exception. A transaction that committed is
  always closed as `Completed`, also when others changed the records afterwards (last outcome
  `PlanChanged`; reported in the result, never as an open switch). An open one-transaction record shows "interrupted; Cryostation finishes or undoes
  it" with the records-based summary and offers only "Dismiss". Records of the earlier
  step-by-step switch (before 2026-12-05, `format` 1) keep "Finish switch", "Undo" and "Keep
  current mods".
- **Profiles file.** `%LOCALAPPDATA%\UniversalModLauncher\profiles\profiles.db` (schema v2 since
  2026-12-05: v1 plus `profile_switches.format`, migrated in one SQLite write transaction
  (`BEGIN IMMEDIATE`) that reads the version and layout again under its lock, so a second
  launcher process that found the same file unmigrated uses it as the first one left it and
  never creates or alters it twice; a current file is only read; the layout check accepts
  exactly v1 or v2; a format other than 1 or 2 makes the record damaged) with
  a `locks` folder: separate from `installations.db` and `launcher.db`, so a damaged or newer
  file disables only profiles. The folder is opened as a held root through the installation file
  system (no link or junction, local fixed NTFS); the database and its journal are held as guard
  files (one link, no reparse point) for the life of every connection; a WAL or SHM sidecar is
  refused. The SQLite header is read directly first, so a newer file is left byte for byte. Then
  exclusive locking for the first read (a hot journal is rolled back in place under the guards; see
  *Hot journal after a crash (2026-12-05)*), then
  `trusted_schema` off, truncate journal, full synchronisation, `quick_check`, and `sqlite_master`
  must equal the expected schema exactly (no trigger, view or extra index). Every row is checked
  when read (identifier, game, name rules, name key, revision, times, entries; a damaged profile
  can only be deleted). Edits carry the revision they were made for. A file that cannot be used
  is reported as damaged, in use (try again) or refused (a link, a second hard link, a sidecar,
  or a state that cannot be told apart). The file is never deleted; "Start with empty profiles"
  renames only damaged content aside, after checking the folder and the file for links again.
- **Other windows and the game.** The switch lock file per game is held for the whole switch.
  Another launcher window sees it per game: it refuses its own switch of that game, and that
  game's install, uninstall, loader, verify, repair, registration, profile actions and Launch
  are disabled with the reason; "Remove all mods" waits for any such switch. The probe opens the
  lock file for reading, shared with other probes, closes it at once and never creates it; a
  folder at the lock path or any other failure counts as a running switch (fail closed, that
  game only: a denial of service on one's own PC, documented). "Keep current mods" takes the
  lock and closes nothing while a switch holds it; a switch record advances only while it is
  running. A switch is not offered while the launcher starts or sees the game running, and
  Launch of that game is disabled during a switch and, since ADR 0013 item 32, during any other
  operation of the window on that game (App view-model state only; other games unaffected).
- **Privacy.** Profiles and switch records hold no path, folder identity, user or machine name,
  or catalog text. Logs carry the game ID, counts and outcome codes, never a profile name or a
  path. Profiles are not part of the diagnostics export.
- **Known limits.** Mod settings, runtime files, saves, PlayerPrefs, the loader and Steam data
  are shared by every profile. The lock-file probe of other windows runs at most every 500 ms;
  a button can look enabled until the next state change, but its command reads the gate when it
  runs. The close-window confirmation and the Installed Mods badge of ADR 0011 were not built. A
  second launcher process was not tested (two store instances were). The switch's own batch was
  killed in the crash host at `BeforeCommit` and `Committed` beside an open switch record
  (Installers `ProfileSwitchTests`); power loss and a real game copy were not tested.

Tests: `ProfileSwitchServiceTests`, `ProfileRulesTests`, `ModProfileServiceTests` (Core, 83);
`SqliteModProfileStoreTests` (Infrastructure, 22) and the IL tests
`ProfileSwitchIsOrchestrationOverTheExistingInstallAndUninstall` and
`ProfilesAndLaunchingDoNotReferenceEachOther`; `ProfileSwitchTests` (Installers, 17: real
services on a temporary fixture game, every hash compared with a fresh installation of the
target); `ProfilesUiTests` (App, 29) and 36 catalogue shots. Negative checks: without the file
check, the per-step records re-read, the package-hash comparison, the entry check on read, or the
gate's switch state, 7, 2, 2, 3 and 2 tests fail. (Counts as of 2026-11-28. Phase 3 of ADR 0013
replaced the IL test by `ProfileSwitchIsOneBatchTransactionOfTheInstallationService`, rewrote
`ProfileSwitchServiceTests` and `ProfileSwitchTests` (19) for the one transaction, including a
crash-host kill of the switch's batch, and recorded its own negative checks in ADR 0013 >
*Implementation notes (phase 3)*.)
After the security review of 2026-11-28 (L1 to L8, I2, I3; ADR 0011 > *Security review fixes*)
the store has 36 tests, `ProfilesUiTests` 35, and every fix has a negative check that fails.

### Preloader patchers (ADR 0015 phase 2, 2026-12-07)

A UMOD v2 package may declare files with `root: "patchers"`; each is a `.dll` inside
`BepInEx\patchers\<modId>\`. Evidence level: build and automated tests on temporary directory
trees and databases (including crash-host kills); no game, game copy or app was started, and no
signed catalog lists such a package yet (ADR 0015 phase 4).

- **Trust.** A preloader patcher runs earlier and with more reach than a plugin: inside the game
  process, before the game's assemblies load, it can rewrite them in memory. Cryostation places it
  only from a signed catalog entry, like every other mod file; it never loads, runs or inspects
  the DLL. The confirmation text for the user is phase 3.
- **Where.** Only below the held `BepInEx` handle: `patchers` is opened (or created) relative to
  it and must be a plain folder (a link, a file or an unopenable entry is a conflict and nothing
  changes). A missing `patchers` and `patchers\<modId>` are created and recorded as owned
  directories; an existing `patchers` is used, never recorded or removed. An existing
  `patchers\<modId>` must be recorded as created for this target with the same file ID, otherwise
  `UnmanagedPatcherFolder`.
- **Other patchers.** Before install, update, repair and batches the planner lists `patchers`
  read-only through held, link-rejecting handles (`ISecureDirectory.ListNames`, at most 4,096
  entries, depth 16; more refuses the change). A file with the same name (ASCII case-insensitive)
  as a planned patcher DLL anywhere else is `DuplicatePatcherElsewhere`; so are two planned
  patcher DLLs of the same name. A listed file counts as "not elsewhere" only when it is a file the
  plan holds (kept or moved away), proven by its file ID at that file's own path compared ordinally
  (for the advance check also the mod's own recorded file, by recorded file ID and path); collision
  keys are never used for this, and a name with a non-ASCII character is always elsewhere (q76 L1).
  Other unmanaged `.dll` files and links are counted (`InstallationResult.UnmanagedPatcherEntries`),
  never followed, adopted, moved or deleted. Since q81 (L2) "`.dll` file" means every name BepInEx 5
  may load: its `Directory.GetFiles(dir, "*.dll", AllDirectories)` also matches 8.3 short names, so
  a name counts when the first three characters of its extension, spaces left out, are each the
  matching letter of `dll` (ASCII case-insensitive) or non-ASCII (`Foo.dllx`, `Foo.dll_old`,
  `Foo.d ll`); for the same-name check such a name is compared as its stem plus `.dll`. Short names
  are not read (they can be missing and can be generated or changed later).
- **Refusals of the listing (q76 L1, L3).** A case-sensitive `patchers` or folder in it
  (`ISecureDirectory.IsCaseSensitive`, read-only query of `FileCaseSensitiveInfo` on the held
  handle; a failed query also refuses) and an entry that cannot be listed, inspected or opened
  (access denied, in use, deletion pending, unsafe name, malformed listing) refuse the change:
  `Rejected`, nothing changed, a fixed message without a path. When the plan already has
  conflicts, it is refused by them and they are reported instead; the refusal is kept on the plan
  (`ListingRefusal`), and the advance check, which drops the conflicts at the mod's own paths,
  refuses with it when no other conflict is left (q81 L1). A missing `patchers` is not created in a
  case-sensitive `BepInEx` (read-only query on the held `BepInEx` handle; a failed query also
  refuses), because every later listing would refuse it (q81). A plugin-only package is not
  affected. The listing runs when the change is planned, under the target lock but not under a
  lock of `patchers` itself: a file that another program adds to `patchers` after the listing is
  treated like one added after the installation (it is found by the next change's listing, never
  adopted); that gap is accepted. The listing buffer parser
  (`ParseFullDirectoryBuffer`) accepts a record only inside the buffer, with a non-empty name of
  whole UTF-16 characters and a next offset that is 0 or forward, 8-byte aligned, past its own
  name and within the buffer, and reads a bounded number of records per buffer.
- **Loader.** A package with a `patchers` file needs BepInEx 5.4.21 or newer ("This mod needs
  BepInEx 5.4.21 or newer for its preloader patcher."). The C4 loader is unchanged: it does not
  create `patchers`, and its uninstall does not touch mod records or mod-created folders.
- **Records.** `installations.db` schema 6: rows carry a base (`plugins` or `bepinex`); a
  `bepinex` path is `patchers` (directory), `patchers/<modId>[/...]` (directory) or
  `patchers/<modId>/.../<name>.dll` (file of that mod), validated as a package path after the
  `patchers/` prefix, ordinal. The store refuses to read or write any other row; the 5 to 6
  migration runs in one transaction and refuses a v5 database that already holds a non-`plugins`
  row. A build that reads only schema 5 refuses a schema-6 database.
- **Remove all mods** keeps its order (mods first, then the loader); mod-created patcher folders
  are removed with the last mod that used them, if empty and unchanged.
- **Verify and repair** report each item with its root (`VerificationFinding.Base`); a repair
  restores a provably absent patcher file under the same seven refusals as for plugins.
- **Batch** keys compare located paths, so a plugins path and a `patchers` path never collide;
  `CommitBatch` refuses patcher rows of an unlisted or other mod.

## Game launching (Phase 5)

Phase 5 starts a supported PC game's selected executable directly; see
[ADR 0007](decisions/0007-direct-game-launching.md). Launching is independent
of installation:

- It never references the installer, catalog, downloads, or packages, which
  IL architecture tests check.
- Catalog launch hints are not read.

Only Inscryption and Skul can be launched directly. (Since
[ADR 0014](decisions/0014-launch-ps2-games-through-pcsx2.md), Shadow Tower Abyss
starts through PCSX2 instead; see *Launch through PCSX2* below.) The user selects the executable
and the per-game options: an argument list, a working directory, and whether
more than one instance may run. Since Phase 5.1, a game with no selected
executable uses its usual file (`Inscryption.exe` or `Skul.exe`) when that
file is a regular, non-link file in the game folder. The names belong to the
launcher, and finding the file grants nothing: the planner validates the file
again, by handle, before every launch.

**Inputs and validation**

- Stored launch profiles in `launcher.db` are treated as untrusted. A
  malformed or invalid profile blocks the launch until the user saves or
  resets it.
- `LaunchPathRules` accepts only canonical local drive paths. It rejects UNC,
  device, and namespace prefixes; relative segments; a trailing dot or space;
  alternate data streams; reserved device names; and non-`.exe` executables.
- Immediately before the start, the planner opens the game root, the
  executable, and the working directory by handle:
  - The root handle resolves the registered root and is then released.
  - The executable must not be a final reparse point. It must be a regular
    file on a fixed drive, its final path must be inside the root's final
    path, and it stays open with read-only sharing until the process starts.
  - The working directory must be inside the root.

**Process start**

- `ProcessStartInfo.ArgumentList` with `UseShellExecute = false` and no verb.
  No shell, command string, or variable expansion.
- No `runas` or elevation. The launch is refused if the launcher is elevated
  or elevation cannot be determined.
- The game inherits the launcher's environment without the variables that make
  a runtime load code the launcher did not check (security review 2026-12-07,
  L7): `DOORSTOP_*`, `DOTNET_STARTUP_HOOKS`, `COR_ENABLE_PROFILING`,
  `COR_PROFILER*`, `CORECLR_*` and `MONO_*`, and since the fix-round review
  (L3) `DOTNET_ADDITIONAL_DEPS`, `DOTNET_SHARED_STORE` and `DOTNET_ROOT*`
  (names compared without case). `DOTNET_ROOT*` only chooses the runtime a
  framework-dependent .NET apphost loads: Unity games (Mono or IL2CPP) never
  read it, self-contained .NET games ignore it, and a framework-dependent one
  falls back to the registered machine-wide runtime. `UNITY_*` variables are
  kept: no documented one makes the Windows player load code (Mono and
  Doorstop are covered above), and some are legitimate diagnostics such as
  `UNITY_MIXED_CALLSTACK`. A mod
  loader is configured only through its files in the game folder: per the Unity
  Doorstop documentation (checked 2026-12-07 for the current upstream release,
  not for the exact Doorstop build in BepInEx 5.4.23.6), Doorstop on Windows
  reads `doorstop_config.ini` and `--doorstop-*` command-line switches and, of
  the environment, only `DOORSTOP_DISABLE`, so loading BepInEx is unaffected.
  The user's own launch arguments can still contain `--doorstop-*` switches
  (they are not filtered; see *Residual risks*).

**After start**

- The launcher waits for the exit only. It never injects into, stops, or kills
  a game and uses no job object, so games keep running when the launcher
  closes.
- Cancellation applies only before process creation.
- Duplicate launches are refused unless multiple instances are allowed. Tracked
  processes are counted, and same-name process candidates are compared by image
  path or file identity, which also catches same-name hard-link aliases.

**Residual risks**

- `CreateProcess` re-resolves the path, so a non-ancestor link component can be
  retargeted between validation and start. The executable and working-directory
  handles are held until start completes; the root handle is not.
- Hard links into the game folder are allowed.
- Processes whose image cannot be queried are not counted as duplicates.
- The user's launch arguments are passed as given, so a `--doorstop-*` switch
  there overrides `doorstop_config.ini` for that launch. They are the user's own
  (profiles are not imported or shared); refuse such switches if profiles ever
  become shareable.
- Differently named aliases are not enumerated by the duplicate probe.
  Single-flight launching is per game in one service instance, not a
  cross-launcher process lock.
- A monitoring failure reports an unknown exit code.
- A kill-on-close job object in a parent host would also end the game.
- Through Steam, the scrub covers only what the launcher starts: a Steam
  client it starts itself (Steam not running) gets the scrubbed environment and
  passes it on to the game; when Steam already runs, `steam.exe -applaunch`
  hands the request to the running client and the game inherits that client's
  environment, which Cryostation does not control (ADR 0012, *Consequences and
  limits*). Changing it would need the same user's access, which can already
  change the game folder.

**Testing** used only temporary folders and a harmless test executable. No
real game was launched.

### Launch through Steam (UML-F5, 2026-11-28)

Design and open owner decisions: [ADR 0012](decisions/0012-launch-through-steam.md).
A per-game setting in the launch options, off by default.

- **Only the Steam installation.** Offered and accepted only when the registered
  installation is the one Steam discovery found; a folder registered by hand
  (the test copies, for example) is never started through Steam, because Steam
  would start another folder.
- **No URL, no shell.** `steam.exe -applaunch <appid>` through the same
  `ProcessStartInfo` path as a game (`ArgumentList`, `UseShellExecute = false`,
  no verb). `steam://` is not used. The launch is refused when the launcher is
  elevated.
- **steam.exe** comes from the read-only Steam root (HKLM `InstallPath` first,
  then HKCU `SteamPath`) and is validated by handle like a game executable:
  canonical local path, regular file on a fixed drive, not a link, exactly one
  hard link, named `steam.exe`, directly in the Steam folder's final path, held
  with read-only sharing until the start. Errors: busy, not verified, not
  allowed, not found. Nothing is written to Steam's files, configuration or
  registry.
- **Publisher signature (ADR 0012, O7, 2026-12-08).** Through the held handle
  (no second open by path), `WinVerifyTrust` with the Authenticode policy, no
  UI, no revocation check and cache-only URL retrieval (no network request,
  works offline), then the leaf subject of the primary signer, read from
  wintrust's state and parsed as a distinguished name, must have exactly one O
  and one CN, both exactly `Valve Corp.`. The CA is not pinned; a timestamped
  signature with an expired leaf passes. Anything else refuses the launch with
  `SteamClientNotVerified` (repair or reinstall Steam); only the error kind is
  logged.
- **App IDs** are launcher constants (`SteamApps`, shared with discovery),
  checked as decimal numbers; no catalog, package, mod or stored value supplies
  one.
- **Arguments.** The user's own arguments only, after the app ID, and only from
  an allow-list: at most 16, each 1 to 256 characters of ASCII letters, digits
  and `- _ . , : = + / \ @ # %`; not `-applaunch`, not starting with `steam:`.
  The characters are an allow-list, the names are not (each game has its own
  switches), so a Steam client switch after the app ID is not refused; accepted
  because the arguments are the user's own and profiles are not shared (ADR 0012,
  section 3). Checked on save, on read and before every launch. The working-directory
  setting is not used through Steam.
- **The game's process** belongs to Steam. The game's executable is planned and
  checked for a running instance first, as for a direct launch; instances that
  already run are noted with their handles kept and never taken for the new
  game. After the Steam client has started (its handle is released at once),
  the launcher looks for the game's executable for up to 120 s, opening candidates with
  query-limited and synchronize rights only and reading the image path through
  the handle it keeps. Found: "Running", then "Exited" with an unknown code.
  Not found: "Handed to Steam". It never stops, signals or injects into a
  process; the watch added no native function (the O7 check added the three
  `wintrust.dll` functions above).
- **Change gate.** Launch, by either method, is disabled during a switch or a
  repair of that game (this or another window) and during "Remove all mods" in
  this window; "Remove all mods" in another window is not seen (ADR 0012,
  section 6).
- **Storage.** `launcher.db` schema v3 adds `launch_profiles.launch_method`
  (`Direct` or `Steam`, checked on read). A build from before v3 refuses the
  migrated database ("created by a newer version").
- **Not verified:** no Steam client, game or launcher window was started. How
  Steam forwards the arguments and whether it asks to confirm them is unknown.

Tests: `SteamLaunchRulesTests` (Core), `GameLaunchServiceSteamTests` (fake
process starter, Steam planner and watcher), `WindowsSteamClientPlannerTests`
(temporary folders with an empty `steam.exe`, never started, and a fake
publisher check), `WindowsSteamClientPublisherVerifierTests` (real
`WinVerifyTrust` on unsigned, Microsoft-signed and tampered copies in a private
scratch folder, and read-only on the installed `steam.exe`, never started),
`WindowsGameProcessWatcherTests` (the harmless test probe started outside the
launcher), `SqliteLaunchProfileRepositoryTests` (v2 to v3 migration, round trip,
tampered values), `LaunchUiTests` (App) and catalogue shots.

### Launch through PCSX2 (ADR 0014 phase 1, 2026-12-06)

Design and owner decisions: [ADR 0014](decisions/0014-launch-ps2-games-through-pcsx2.md)
(accepted 2026-12-06, D1-D3 and O1-O9 as recommended). Phase 1 is the headless
backend only: the app does not offer the PCSX2 launch yet (phase 2, UI), so no
user can start it from the window today.

- **Which games.** `EmulatedGames` (Core, compile-time constants like
  `SteamApps`) allows `Pcsx2` only for `shadow-tower-abyss` and `Direct`/`Steam`
  only for Inscryption and Skul. Checked in code on save, on every read and
  before every launch (`LaunchMethodNotSupported`), never by the database.
- **Inputs are the user's only.** The PCSX2 program is a per-game path in the
  launch profile; the disc image is the game's registration
  (`manual_game_paths.disc_image_path`; the image's folder is the root). No
  catalog, package, mod or stored value supplies a program, an argument or an
  image. A PCSX2 profile has no free arguments, no working directory and one
  instance; a stored row that breaks this is an invalid profile.
- **Argument vector** (`Pcsx2LaunchArguments.Build`, a pure function):
  `[-fullscreen] [-batch] -- <image>`, nothing else ever. `--` always directly
  before the image, the image always last, passed through `ArgumentList`.
- **Disc image rules** (`DiscImagePathRules`): canonical local `X:\` path of at
  most 259 characters (no UNC, device, namespace, relative, ADS, reserved-name or
  trailing-dot form), extension `.chd` or `.iso` only (never `.bin`/`.cue`,
  `.elf`, compressed formats), never beginning with `-` (kept as its own rule).
  Before the start the planner opens the image **by handle with read access and
  read sharing only** (nobody can write, move or delete it while held), without
  following a final reparse point; it must be a regular, non-empty file on a
  fixed drive whose final path passes the rules again. Hard links are allowed.
  PCSX2 receives the final path. **The content is never read**: no hash, header
  or serial check (`LaunchingArchitectureTests.LaunchCodeNeverReadsOrChangesFileContent`
  forbids every `File`/`FileInfo`/`FileStream`/`RandomAccess` read or write in
  the launching namespaces). Errors: not configured, invalid path, unsupported
  type, not found, not allowed, in use (another program is writing it).
- **PCSX2 program**: `LaunchPathRules.CheckExecutablePath` plus the file name
  `pcsx2-qt.exe` (any case) on the chosen and on the final path; validated by
  handle like `steam.exe`: not a final reparse point, a regular file on a fixed
  drive, **exactly one hard link**, directly in its folder's final path, held
  with read-only sharing until the start; its folder is the working directory
  and is held too. Errors: not configured, not found, not allowed, busy (in use
  without read sharing). The publisher signature is not checked (ADR 0014, O5:
  required before any public release).
- **Process start** unchanged from ADR 0007: no shell, no verb, no command
  string, `ArgumentList`, environment inherited without the code-injection
  variables (see *Game launching*), refused when the launcher is
  elevated or elevation cannot be determined; cancellation only before process
  creation; no job object, no kill. PCSX2 is the started process and is
  observed like a game (Starting, Running, Exited (code N), Failed).
- **One PCSX2 at a time.** All PS2 games share the owner's normal PCSX2 profile
  (D2), so the launch is refused while the game runs from this launcher
  (`AlreadyRunning`) and while the chosen PCSX2 program runs at all, whoever
  started it (`EmulatorAlreadyRunning`, the existing query-limited duplicate
  probe; no native function added). A second PCSX2 installation in another
  folder is not detected.
- **Owner data.** Cryostation never reads or writes PCSX2's folders, settings,
  memory cards or save states, and never writes, renames or deletes an image.
  No `-datapath`, `-portable`, `-statefile`, `-logfile`, `-elf` or `-gameargs`.
- **Logging**: game ID, method `Pcsx2`, outcome, error kind and exit code only;
  never the PCSX2 path, the image path or name, the arguments or the working
  directory.
- **Storage.** `launcher.db` schema v4 adds `manual_game_paths.disc_image_path`
  and rebuilds `launch_profiles` in the migration's one write transaction (new
  `CHECK (launch_method IN ('Direct', 'Steam', 'Pcsx2'))`,
  `emulator_executable_path`, `emulator_start_fullscreen` default 0,
  `emulator_exit_with_game` default 1); every row is kept with its method. A
  failure (for example a tampered row that breaks the constraints) rolls back
  and leaves v3 unchanged. Builds from before v4 refuse the migrated database
  ("created by a newer version"); a v5 file is refused by this build.
- **Not verified:** no PCSX2 was started, no real disc image opened and no PCSX2
  profile read (phase 3, only with the owner's OK per run). Whether PCSX2 2.8.2
  accepts `-batch`/`-fullscreen` with `-- <chd>` and the normal profile is
  unverified.

Tests: `Pcsx2LaunchRulesTests` (Core), `WindowsPcsx2LaunchPlannerTests`
(temporary folders: an empty `pcsx2-qt.exe`, fake images of a few bytes, a
directory named `x.chd`, an empty file, a second hard link, junctions, a file
held without read sharing, a writer on the image, the wrong file name),
`GameLaunchServicePcsx2Tests` (fakes), `GameLaunchServicePcsx2ProcessTests`
(the harmless test probe copied as `pcsx2-qt.exe` records the exact argument
vector it receives), `DiscImageRegistrationTests`,
`SqliteLaunchProfileRepositoryTests` (v3 to v4, failed migration rolls back,
tampered rows) and `LaunchingArchitectureTests`.

## Update checks, dependencies, and required games (Phase 6)

Phase 6 compares installed versions with the catalog, resolves dependencies,
reports compatibility, and gates downloads on required games; see
[ADR 0008](decisions/0008-updates-dependencies-and-required-games.md). The
Phase 6 milestone itself was install-free; the separately authorized C3
milestone later adds installation actions.

**Trust**

- Update status, dependencies, compatibility, and `requiredGameIds` are
  authenticated only when the catalog has a current trusted signature. An
  unsigned catalog may be browsed and downloaded, but cannot authorize an
  installation.
- A catalog or manifest never supplies how a game is detected: no app ID, path,
  or registry key. The launcher decides.
- Installed mods are exposed to presentation through a read-only contract with
  no paths. Production reads the installer's ownership database.
  `--dev-installed-state` loads a bounded (256 entries, 64 KiB), strictly
  parsed preview from a regular, non-link file; the UI labels it a preview and
  disables install/uninstall. A bad file yields an empty source and a logged
  problem without a path.

**Required games**

- A library game is present when the launcher has an available installation. A
  prerequisite game (CloverPit, Steam app 3314790) is present only when Steam
  reports it installed: its appmanifest and install folder exist. Anything the
  launcher cannot detect, and any failed check, is unverifiable.
- Missing and unverifiable both block Download and Install. The gate never
  fails open. Launching is not blocked, because it is mod-agnostic.
- The installation service evaluates `ModEligibilityEvaluator` on the union of
  the catalog and manifest `requiredGameIds`, again at install time.
  `BepInExInstaller.ValidatePolicy` independently checks each non-target
  requirement with the launcher's detector before changing files.
- Dependency resolution is bounded (depth 8, 32 dependencies), has no
  backtracking, and downloads nothing. An unresolved dependency and a release
  marked incompatible block Download.

**Residual risks**

- A convenience gate, not copy protection. It shows that a game is installed,
  not owned. Downloads from unsigned catalogs cannot authorize installation;
  Install/Update require a current signature that authenticates the
  `requiredGameIds` used for the operation. A user could still place files by
  hand.
- Detection is Steam-only. A copy that Steam does not report is not recognized.
- The check runs when the catalog loads or Browse Mods opens, so a game removed
  afterwards is noticed on the next check. Retrying a failed download from the
  Downloads page is not gated because the queue has no catalog knowledge;
  installation independently rechecks catalog trust, package identity and
  eligibility before changing files.
- A game's version cannot be read, so a game-version range is shown as
  unconfirmed.
- Required-game check failures are logged by exception type only, never with
  paths.
- One active profile per game: mods are not isolated from each other.

**Testing** used only temporary folders, fixtures, and fake detectors. The
native screenshots used an isolated launcher whose Steam discovery read the
owner's real Steam libraries without writing; no game folder was opened by hand.

## Privacy and observability

Logs are local by default. Never log tokens, credentials, secret-bearing URLs,
or unnecessary personal paths. Launch logs record the game ID, outcome, error
kind, and exit code; they never include executable paths, arguments, working
directories, command lines, or exception messages. Network telemetry or
diagnostic sending would require informed opt-in and separate authorization;
neither is implemented. The later owner-approved ADR 0009 explicitly
authorizes automatic **local-only**, path-free crash reports (C6), not automatic
sending. It refines the bootstrap's generic crash-reporting opt-in wording.
Errors must be visible and actionable, including failure to write logs or
crash reports. Real game testing, publishing, and global tool installation
each require owner approval.

### Diagnostics export

Settings > Export diagnostics writes one zip file that the user asks for and
places. It is local: the Diagnostics code has no network dependency, and
nothing is sent.

- **Allowlist, not exclusion.** Sources are only regular files directly inside
  `%LOCALAPPDATA%\UniversalModLauncher\logs` named
  `launcher-<8 digits>[_<3-5 digits>].jsonl` and inside `...\crashes` named
  `crash-<32 hex digits>.json`, at most the 7 newest logs and 20 newest
  reports. Databases, downloads, the catalog cache, game files, subfolders and
  any other file name are never opened. The bundle adds `environment.json`
  (application version, OS, architecture, .NET runtime), `installed-mods.json`
  (game ID, mod ID, version; marks a development preview) and `manifest.json`.
- **Links.** A source folder that is, or lies below, a reparse point is
  refused and noted in the manifest. After the folder is opened, the final
  path of its handle must equal `\\?\` plus the requested full path (case
  ignored); anything else, including a substituted drive or a short 8.3
  spelling, is refused as a reparse point (fail closed). Each file is opened
  without following a link (`FILE_FLAG_OPEN_REPARSE_POINT`) and read only from
  that handle after it proved to be a regular, single-link file whose final
  path is directly inside the held folder; linked, hard-linked, relocated,
  oversized (over 2 MiB) or exclusively locked files are left out with a
  reason. The folders are checked again after reading; a change fails the
  export. A source folder whose listing fails after it was opened is closed
  at once, so no handle that denies renaming or deleting it outlives a
  failed export.
- **Shared reading.** Files are opened with read/write/delete sharing, so the
  launcher's own active log is included and stays writable.
- **Redaction** (best effort; revised after the security review of
  2026-11-27). Before storage, the text of every source file is redacted:
  - *Paths.* The user profile path becomes `%USERPROFILE%`
    (`%USERPROFILE%/<path>` for anything below it; a folder that only starts
    like the profile, such as `C:\Users\tim` in `C:\Users\timothy`, is a
    plain `<path>`). Recognised and replaced by `<path>`: drive paths, UNC
    paths, `\\?\` and `\\.\` device forms (also before `UNC`, `Volume{GUID}`
    or a drive), `//host/share`, `file://host/share`, and paths that start
    with an environment variable such as `%LOCALAPPDATA%`, each with single
    backslashes, JSON-escaped backslashes or slashes. A path directly after a
    quote (`'` or `"`) runs to the closing quote, so a last name with spaces
    is covered; a JSON string value that is one path from start to end is
    replaced as a whole. In a list such as `C:\a;D:\b c\d` or `C:\a,D:\b`
    the last name of a path ends before the next drive, so every path is
    found and the `;` or `,` between them stays (`<path>;<path>`).
  - *URLs.* The user information, the query and the fragment of a URL become
    `<redacted>` (`https://<redacted>@host/path?<redacted>`). The user
    information runs to the last `@` before the path, so a password that
    contains `@` or a backslash is covered; the query and the fragment run to
    the next white space or quote and may contain backslashes.
  - *Names.* The user name and the profile folder name become `<user>`, the
    machine name `<machine>`. A name of any length is replaced only where it
    stands alone, never directly beside an ASCII letter or digit, so a short
    name is not cut out of ordinary words ("Timestamp" for Tim,
    "MaxBundleBytes" for Max). The name list is de-duplicated (the user wins
    when the machine has the same name).
  - *Property names.* JSON (one document, or one per line as in the logs) is
    parsed, redacted per string in decoded form and written back as valid
    JSON. Property names keep their spelling: paths in them are replaced,
    names never. Half a surrogate pair written as an escape (`\uD800` alone),
    which cannot be decoded, is replaced with `�` first, so such a line
    is still redacted as JSON. Only text that does not parse (for example
    the unfinished last line of the active log) is redacted as plain text
    with its escapes still in place; there a path or a name is also
    recognised directly after an escape such as `\n` or `'`. A file
    whose redaction fails or times out is omitted as `redaction-failed`, and
    the other files are still bundled.
  - *Placeholders are immune.* While a text is processed each placeholder is
    a private-use character, so a user called "User" or "path" cannot rewrite
    a placeholder, and redacting an already redacted text changes nothing.
  - *Generated documents.* `manifest.json`, `environment.json` and
    `installed-mods.json` are written with their own property names and fixed
    words untouched; only values that come from the system or the ownership
    records (OS, runtime and informational version, game ID, mod ID, version)
    are redacted individually.
  - *Limits.* E-mail addresses, personal names other than the account,
    profile-folder and machine name, Steam IDs and other account identifiers
    are not recognised. A name that equals a whole ordinary word is replaced
    wherever that word stands alone, which can reveal it. A path that is not
    in quotes and not a whole JSON value still ends at the first space of its
    last name; in a list of paths only the first one can be the quoted one
    (`'C:\a;D:\b\c d'` leaves ` d'`), and a list is not a whole-value path
    (the JSON value `C:\a;D:\b c\x y` leaves ` y`). A list entry that does
    not start with a drive (a UNC path, `%VAR%`) is taken into the path
    before it. Text after a space is not part of a URL, so
    `?file=C:\Secret Stuff\x` leaves ` Stuff\x`. User information that
    contains an unencoded `/`, `?` or `#` (not valid in a URL) is not
    recognised: `https://u:pa/ss@host/x` stays as it is, and with `?` or `#`
    the part before that character stays. In plain-text fallback an escape
    such as `\n` or `\u0027` after a path reads as one more separator, so the
    path can take the following words with it (too much is removed). A drive
    letter directly after a letter or digit is a path start only where the
    path before it ended (`C:\aD:\b`), not after other text (`xC:\a`). Non-ASCII
    letters beside a name do not count as part of a word. Redaction is a
    safety net behind the rule that logs and reports contain no paths; the
    user is told to review the file.
- **Size.** At most 10 MiB of uncompressed content in total, newest file
  first; once a file does not fit, it and all older files are omitted. The
  manifest lists every omitted file with its reason and sets `truncated`.
- **Entry names** are generated: a fixed prefix plus the sanitized source name
  (ASCII letters, digits, `.`, `_`, `-`; no separators, no `..`, no leading
  dot), unique and flat.
- **Writing.** The destination comes from the save dialog and must be a file
  in an existing folder outside the launcher's data folder
  (`%LOCALAPPDATA%\UniversalModLauncher`, including the log and crash-report
  folders: a bundle there would count as a log, use up report capacity or sit
  beside the databases). The folder is compared as written and by the final
  path of its opened handle with each protected folder, so a junction or
  another alias into them is refused; a folder whose final path cannot be
  read is refused. `\\?\` and `\\.\` destinations are refused. A network
  name of this PC keeps a network final path that no text comparison can
  match, so two more checks apply (review of 2026-11-28). First, the file
  identity (volume serial number and 128-bit file ID, read from the opened
  handle with the existing `GetFileInformationByHandleEx` call) of the
  destination folder and of every folder above it on the path as written is
  compared with the identity of each protected folder; a match is refused
  whatever host name, address or drive mapping led there. Second, a
  destination whose final path is a share of this PC is refused altogether:
  host equal to the machine name (alone or as the first label of a full
  name), `localhost` or a name below it, `wsl$`, or a loopback address
  (`127.x.x.x`, `[::1]` and its `ipv6-literal.net` spelling, IPv4-mapped
  forms); the host is compared as text and nothing is resolved. Other
  locations, including network shares of other computers, removable drives
  and cloud-synced folders, are the user's choice and are allowed. Not
  covered: a share whose root lies strictly inside the data folder (not the
  data, log or crash-report folder itself or a folder above them) reached
  through a name of this PC that the host rule does not know, such as its
  LAN address or a DNS alias; a file system that reports no file IDs
  contributes no identity. The zip is written to a
  create-new temporary file beside it, flushed, and moved into place; its
  size is read before the move, so a written bundle is never reported as
  failed. An existing file is replaced only when the save dialog confirmed
  it; otherwise it is left untouched. Cancellation or any failure, including
  an unexpected exception, deletes the temporary file and is reported as
  failed or cancelled. The chosen path is never logged.

Tests (`DiagnosticsExportTests` 161, `DiagnosticsExportUiTests`, temporary
data roots) cover the content allowlist, redaction in JSON log lines and stack
traces, the path forms and URLs above, nine short or ordinary names (Tim, Per,
Max, Ted, Cat, Main, pat, User, profile) against a Serilog-style line and a
full export (no placeholder beside a letter or digit, property names
unchanged, redacting twice is stable), undecodable JSON text, an unexpected
exception, the size and retention limits, entry names, junction,
symbolic-link and hard-link sources, the final-path comparison, the active
log, an exclusively locked log, overwrite consent, cancellation and failure
without a partial file, unusable destinations, junction aliases into the
source folders and the data folder as destination. Since the review of
2026-11-28 they also cover path lists (text and JSON, redacting twice is
stable), URL passwords with `@` or a backslash and queries with backslashes
(also in JSON-escaped text), paths and names directly after `\n` and
`'` in fallback text, half surrogate pairs through the JSON path, the
five private-use characters as raw input (nothing hidden, none left, valid
JSON), an input of more than 500 KiB built against the patterns (each of five
forms finishes in under 2.5 s; about 0.9 s in total on the development PC,
and an eightfold input took about six times as long), the host rule for
shares of this PC (40 final paths), the folder identity through a junction,
and a source folder that stays renamable after a failed listing. With the
administrative share of the temporary drive reachable through `localhost`
(true on the development PC; the test is skipped otherwise), a real loopback
share is refused as destination under `localhost`, `127.0.0.1`, the machine
name and `[::1]`, and the identity of the data folder read through the share
equals the local one. Negative check: with the old substring name rule 17
tests fail, without the undecodable-text fallback 1 test fails, and without
the next-drive rule 10 tests fail. Not exercised: the native save dialog, a
share of another computer as destination, a share of this PC under its LAN
address or a DNS alias, a data folder on a substituted drive.

### Local crash reports (C6)

- Location: `%LOCALAPPDATA%\UniversalModLauncher\crashes`, separate from logs,
  launcher databases, packages and game files. No uploader, endpoint,
  telemetry dependency, consent dialog or background sending is added.
  Players review and share a report themselves, if they choose.
- JSON schema 1 allows only schema version, UTC timestamp, a fixed origin
  (`MainLoop`, `Dispatcher`, `BackgroundThread`, `UnobservedTask`), numeric
  application/runtime versions, application module GUID, platform/architecture,
  and up to eight exceptions. Each exception has its parent index, an exact
  framework-type category (custom/derived types become `Other`), HResult,
  truncation flags and up to 16 metadata frames. Frames contain only module
  GUID, method token and IL offset; unavailable frames are counted.
  Build-specific metadata can be resolved offline against the matching binary,
  but reports do not contain method/type/assembly names or source locations.
- Never read or serialize exception `Message`, `ToString`, `StackTrace`,
  `Data`, `Source`, `HelpLink`, file-name properties, command line, arguments,
  environment variables, user/machine identity, URLs or game paths. This is
  allowlisting, not a redaction regex. Exception text remains excluded even
  when custom accessors throw or names contain private data.
- Maximum 32 KiB per report and 20 directory entries, excluding the temporary
  writer lease. Existing/foreign/incomplete entries count against capacity;
  no report is automatically overwritten or deleted. A per-instance lock and
  an exclusive create-new, delete-on-close file lease serialize writes and
  reject a competing process. Existing lease files are not opened or removed.
  Serialization precedes I/O; unique create-new `.tmp` files are flushed to
  disk and renamed without overwrite to `.json` only after a complete write.
  Failed writes may leave an incomplete `.tmp`, counted against the limit.
- Absolute local directories only; Windows drive types must be fixed,
  removable or RAM (mapped network/unknown/unavailable drives are rejected).
  UNC/device paths and existing reparse-point
  ancestors are rejected before creating the directory and rechecked after.
  This is app-data storage, not the held-handle installer sandbox: a malicious
  same-user process can still race directory replacement. The directory uses
  normal inherited per-user permissions, not encryption or administrator
  isolation. No stronger filesystem or privacy guarantee is claimed.
- At most one fatal report and one unobserved-task report per session. A
  fatal write completes before another fatal callback can let the runtime
  terminate; handlers never mark a dispatcher exception handled or continue
  a failed UI. Unobserved tasks are GC-dependent and remain nonfatal under
  .NET's normal policy; not every failed task is unobserved or reaches
  finalization before exit.
- Startup storage checks and failed writes surface in Settings/the shell;
  fatal notices distinguish saved from unsaved reports using fixed text.
  No raw exception is logged by these handlers. Availability failure is
  latched for the session; after correcting space/permissions or removing old
  reports, restart to refresh status. There is no automatic deletion UI.
- Last-chance reporting is best effort, not a guarantee under `FailFast`,
  stack overflow, severe memory exhaustion, native access violations,
  process killing, power loss, unavailable/full/read-only storage, or a
  concurrent writer. Runtime/OS crash output (for example Windows Error
  Reporting or redirected .NET stderr) is separate and is not sanitized or
  configured by this feature. Do not share that output as though it were a
  path-free Cryostation report.

Tests cover hostile exception accessors, exact schema, bounds, unique
concurrent writes, capacity without deletion, blocked storage/lease,
linked directories, real isolated process failure paths and UI status.
No memory dumps, real game failures or personal data are used as fixtures.
