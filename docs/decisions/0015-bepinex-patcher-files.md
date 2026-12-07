# ADR 0015: BepInEx preloader patcher files in UMOD packages

Status: **accepted by the owner 2026-12-06** (O1-O9 as recommended; MIT copyright holder "Shyukidev"; asked as multiple choice by the lead). Phase 1 (format and store) implemented 2026-12-07, see *Phase 1 implementation notes*; phase 2 (installer) implemented 2026-12-07, see *Phase 2 implementation notes*; phase 3 (app) implemented 2026-12-07, see *Phase 3 implementation notes*; phase 4 native check N2 run 2026-12-07 (passed, see *Phase 4: native check N2*); the phase-2 and phase-3 `security-reviewer` passes are open. Original status: **Proposed** (2026-12-06). Design note only: nothing is implemented, no schema, code,
test or other document has been changed. It needs the owner's acceptance of the decisions at the
end before phase 1 starts.

Owner decision that started it (2026-12-06, multiple choice "Allow patchers folder", relayed by
the lead session): a UMOD package may also place files under `BepInEx\patchers\<modId>\`, so that
the Skul co-op mod can ship its Mono.Cecil preloader `Skul4PlayerCoop.Preloader.dll` through
Cryostation. In the same answer the owner chose MIT as the licence for his own mod code; the
Skul mod keeps the OnlineCoopBeta MIT notice (see *Licence and notices*).

## Context

### What the Skul mod needs

The Skul co-op mod (`E:\Copilot Proj\Skul-Coop`, read for this note only) is two assemblies:

- `Skul4PlayerCoop.dll`, a normal BepInEx plugin, packaged under
  `BepInEx/plugins/Skul4PlayerCoop/` (`tools/Package-Mod.ps1`).
- `Skul4PlayerCoop.Preloader.dll`, a BepInEx 5 preloader patcher, packaged under
  `BepInEx/patchers/Skul4PlayerCoop/`. Its class `PlayerContextPreloader`
  (`Source/Skul4PlayerCoop.Preloader/PlayerContextPreloader.cs`) declares
  `TargetDLLs => { "Assembly-CSharp.dll" }` and `Patch(ref AssemblyDefinition)`. It adds the type
  `Skul4PlayerCoop.Injected.PlayerExecutionContext` to the in-memory `Assembly-CSharp` and
  rewrites every `Level.LevelManager.get_player` call to `PlayerExecutionContext.Resolve`. Its
  comment says the installed game files are not modified. The runtime plugin reads the injected
  constant `RewrittenCallSites` to verify the rewrite before it enables co-op, so the plugin is
  useless without the patcher (`packaging/README.md`: "both are required").

The Skul project distributes it today as a Thunderstore ZIP that depends on
`BepInEx-BepInExPack_Skul-5.4.2100` (`packaging/README.md`, `tools/Package-Mod.ps1`).

### What Cryostation allows today

- UMOD v1 (`docs/MOD_FORMAT.md`, `catalog/umod.schema.json`): `schemaVersion` is exactly `1`;
  every `files[].destination` is relative to the root the adapter allows; unknown properties
  are rejected (`UmodManifestReader` reads `schemaVersion` with the bounds 1..1 and every object
  with a closed property list).
- The `bepinex-plugin` backend (ADR 0006) resolves every destination below a held
  `BepInEx\plugins` handle. `BepInExPluginDirectory.Open` holds `BepInEx` and `BepInEx\plugins`
  and requires both to exist; `InstallationPlanner`, `DirectoryHandles` and `InstallationPlan`
  are rooted at the plugins handle; `owned_files`, `created_directories` and
  `transaction_operations` store paths relative to the plugins folder;
  `TransactionResolver.RollBack` opens `BepInEx\plugins` for every transaction whose owner is not
  the loader; `BepInExInstallationVerifier` prefixes every mod path with `BepInEx/plugins`.
- The pinned loader (C4, `BepInExLoaderRelease`) installs only the allowlisted files of the
  official BepInEx 5.4.23.6 ZIP and creates `BepInEx\plugins` as a loader-owned directory. The
  ZIP has no `BepInEx/patchers` entry (`ArchiveEntries` in `BepInExLoaderRelease.cs`).

### Two different things called "patcher"

`installer.type = "patcher"` is reserved in UMOD v1 for a future launcher-side adapter that would
change game files itself, with "exact patch format and provenance, verified inputs, explicit
backup, a reversible plan" (`docs/MOD_FORMAT.md` > *Adapter semantics*;
`docs/BOOTSTRAP_SPECIFICATION.md`, installer types). **This note does not touch that type.** It
stays reserved and rejected. A BepInEx preloader patcher is a DLL that Cryostation only places,
exactly like a plugin DLL; BepInEx loads it inside the game process at start-up and it changes
assemblies in memory. Cryostation never loads, runs or inspects its code. To keep the two apart,
this note and the UI call the new files "preloader patchers" and the manifest calls their root
`patchers` (a folder name), never an installer type.

## BepInEx facts and their evidence

| # | Fact | Evidence | Level |
|---|---|---|---|
| E1 | BepInEx 5 looks for patchers in `<BepInEx root>/patchers` (`Paths.PatcherPluginPath = Path.Combine(BepInExRootPath, "patchers")`). | BepInEx source, tag `v5.4.23.6`, `BepInEx/Paths.cs` (raw.githubusercontent.com, fetched 2026-12-06). Official guide: "Place the DLL in `BepInEx/patchers`" (https://docs.bepinex.dev/articles/dev_guide/preloader_patchers.html, via Context7). | Source + docs |
| E2 | The preloader calls `AssemblyPatcher.AddPatchersFromDirectory(Paths.PatcherPluginPath)`, which returns at once when the folder does not exist (`if (!Directory.Exists(directory))`). | `v5.4.23.6`, `BepInEx.Preloader/Preloader.cs` and `BepInEx.Preloader/Patching/AssemblyPatcher.cs`. | Source |
| E3 | The scan is **recursive**: `TypeLoader.FindPluginTypes` enumerates `Directory.GetFiles(Path.GetFullPath(directory), "*.dll", SearchOption.AllDirectories)`. So `patchers/<modId>/X.dll` is found. Same call in tag `v5.4.21`. The patcher scan passes no cache name, so no patcher type cache is written. | `v5.4.23.6` and `v5.4.21`, `BepInEx/Bootstrap/TypeLoader.cs`; `AssemblyPatcher.cs` call without a cache name. | Source |
| E4 | Only `*.dll` files are scanned for patchers. A patcher is any type with a public static `TargetDLLs` (`IEnumerable<string>`) and a public static void `Patch(AssemblyDefinition)` or `Patch(ref AssemblyDefinition)`; optional `Initialize()` and `Finish()`. | `AssemblyPatcher.ToPatcherPlugin` (`v5.4.23.6`); BepInEx wiki "Writing preloader patchers" and docs.bepinex.dev (Context7). | Source + docs |
| E5 | The preloader's assembly resolver also searches `patchers` and **all its subfolders** for a referenced `<Name>.dll` (`Utility.TryResolveDllAssembly`, `Directory.GetDirectories(directory, "*", SearchOption.AllDirectories)`; registered by `Entrypoint` for `Paths.PatcherPluginPath`). | `v5.4.23.6`, `BepInEx/Utility.cs`, `BepInEx.Preloader/Entrypoint.cs`. | Source |
| E6 | Neither the preloader nor the Doorstop entry point creates `patchers`. `Chainloader.Start` creates `BepInEx\plugins` and `BepInEx\patchers` when they are missing (`if (!Directory.Exists(Paths.PatcherPluginPath)) Directory.CreateDirectory(...)`), i.e. after the preloader has already run. | `v5.4.23.6`, `BepInEx/Bootstrap/Chainloader.cs`, `Preloader.cs`, `Entrypoint.cs`. | Source |
| E7 | Consequence of E2 and E6: on a fresh pinned install that has never started, `BepInEx\patchers` does not exist; it appears at the first start. Both isolated test copies show it: `E:\CryostationTestGames\{Inscryption,Skul}\BepInEx\patchers` exist, are empty, and were created during the first BepInEx start of C7 (2026-11-07, timestamps within two seconds of `config` and `cache`). They are not in the loader's records. | Local, read-only listing of the test copies on 2026-12-06. | Local file |
| E8 | The preloader stage runs on the Skul test copy under 5.4.23.6: `BepInEx\LogOutput.log` there reads "BepInEx 5.4.23.6 - Skul", "Preloader started", "1 patcher plugin loaded", "Patching [UnityEngine.CoreModule] with [BepInEx.Chainloader]", "Preloader finished", then the sample plugin loaded. | Local file (C7 run of 2026-11-07). | Native, built-in patcher only |
| E9 | A third-party patcher loaded from a **subfolder** of `patchers` on the Skul copy under 5.4.23.6, and `Skul4PlayerCoop.Preloader.dll` (built against the BepInExPack_Skul assemblies) loading there with the Mono.Cecil of 5.4.23.6, were **not verified** when this ADR was written. | Native check N1, 2026-12-06 (Skul test copy, loader installed through Cryostation, preloader 0.1.6 placed by hand): "Loaded 1 patcher method from [Skul4PlayerCoop.Preloader 0.1.6.0]", "2 patcher plugins loaded", "Patching [Assembly-CSharp] with [Skul4PlayerCoop.Preloader.PlayerContextPreloader]", "Rewrote 390 LevelManager.player reads ...", "Preloader finished", no exception; copy restored 619/619 by SHA-256 (3 pre-existing BepInEx log/cache files rewritten). Evidence `.claude/visual/native/n1-20261206-225645/`. | Verified (real-game copy, BepInEx behaviour; not N2, not gameplay) |
| E10 | BepInExPack_Skul 5.4.2100 is BepInEx 5.4.21 repackaged for Skul. | Thunderstore version naming only. | Inferred, unverified |

The BepInEx configuration options of the preloader (for example assembly dumping) were not
checked for this note; they do not change the placement design.

## Decision (proposed)

### 1. Manifest: UMOD schema version 2 with a per-file `root`

- **`schemaVersion: 2`** is added. A v2 manifest is a v1 manifest plus one optional property on
  each `files[]` entry: **`root`**, `"plugins"` (the default when absent) or `"patchers"`.
  `destination` stays relative to that root. Nothing else changes in v2.
- `root` is allowed only with `installer.type = "bepinex-plugin"`; with `file-overlay` it is
  rejected.
- The launcher reads both versions. Authoring rule: a package without a `patchers` file is
  written as v1, so older launchers can still install it; the authoring tooling emits v2 only when
  a file needs it. A v2 manifest without any `patchers` file is valid but discouraged.
- **Older launchers fail closed.** Every launcher before this change rejects `schemaVersion: 2`
  (bounds 1..1) and would also reject the unknown `root` property, during inspection, before any
  installation step. A v2 package therefore shows "package not supported" in an older launcher
  and is never placed below `BepInEx\plugins\patchers\...`. Rejected alternatives:
  - *A destination prefix such as `patchers/...` under v1*: an older launcher would accept it and
    install the patcher below `BepInEx\plugins\patchers\`, where BepInEx loads it as a plugin
    folder only (misinstall). Rejected.
  - *A requirement flag such as `requirements: [{ "id": "bepinex-patchers" }]` under v1*: older
    backends refuse non-`bepinex` requirements, but only by policy after download, and the
    meaning of the destinations would still depend on a side flag. Rejected.
  - *Adding `root` to v1 as ADR 0008 added `requiredGameIds`*: possible because no signed catalog
    or package is published yet (`PROJECT_STATE.md`, owner note of 2026-12-06), but a version
    number states the contract change explicitly and gives a clear message. Rejected (see O1).
- **Catalog:** no change. A catalog release still names only the package URL, size and SHA-256;
  the catalog reader rejects unknown fields, so a catalog flag would break older launchers
  entirely. An older launcher downloads a v2 package and then refuses it at inspection, which is
  safe.
- `catalog/umod.schema.json` gets a v2 branch (either `oneOf` on `schemaVersion` with a shared
  `$defs`, or a sibling `umod.v2.schema.json`; implementer's choice, documented in
  `MOD_FORMAT.md`). The inspector (`UmodPackageInspector`, `UmodManifestReader`) stays
  authoritative.

Illustrative v2 manifest for the Skul mod (hashes and sizes are placeholders; the mod ID is the
owner's choice, see O7):

```json
{
  "schemaVersion": 2,
  "modId": "skul4playercoop",
  "version": "0.1.6",
  "installer": { "type": "bepinex-plugin" },
  "games": [{ "gameId": "skul", "versionConstraint": "*" }],
  "dependencies": [],
  "requirements": [{ "id": "bepinex", "versionConstraint": ">=5.4.21 <6.0.0" }],
  "files": [
    { "source": "plugins/Skul4PlayerCoop.dll", "destination": "Skul4PlayerCoop/Skul4PlayerCoop.dll", "sizeBytes": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" },
    { "source": "notices/THIRD_PARTY_NOTICES.md", "destination": "Skul4PlayerCoop/THIRD_PARTY_NOTICES.md", "sizeBytes": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" },
    { "source": "notices/LICENSE", "destination": "Skul4PlayerCoop/LICENSE", "sizeBytes": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" },
    { "source": "patchers/Skul4PlayerCoop.Preloader.dll", "root": "patchers", "destination": "skul4playercoop/Skul4PlayerCoop.Preloader.dll", "sizeBytes": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" }
  ]
}
```

### 2. Allowed destination shape under `patchers`

A file with `root: "patchers"` must satisfy all of the following; any violation rejects the whole
package at inspection (and again in the installer, which re-inspects):

1. **Package path rules unchanged** (`MOD_FORMAT.md` > *Path and archive requirements*): relative,
   forward slashes, 1 to 240 printable ASCII characters, 1 to 16 components of at most 128
   characters, no `.` or `..`, no backslash, colon, quote, `< > | ? *`, no leading space or
   trailing dot/space, no reserved device name, no `~` plus digit. These exclude traversal,
   absolute, drive, UNC and alternate-stream paths.
2. **Mod-scoped folder:** at least two components, and the first component equals the manifest's
   `modId` exactly (ordinal; `modId` is lowercase ASCII by the stable-ID pattern). So the only
   possible on-disk shape is `BepInEx\patchers\<modId>\...`. Nothing can be placed directly in
   `patchers`, and no package can write into another mod's patcher folder.
3. **DLLs only:** the last component ends in `.dll` (ASCII case-insensitive). BepInEx scans only
   `*.dll` there (E3, E4); notices, licences, configuration and documentation go below the
   `plugins` root. A non-patcher helper DLL (a dependency of the patcher) is allowed, because the
   resolver searches the subfolders (E5).
4. **Limits:** at most 16 `patchers` files per package (a conservative bound; the package limits of
   2,047 files, 256 MiB per file and 1 GiB in total still apply to the whole package).
5. **Uniqueness per root:** destinations are unique ignoring case **within** a root (the collision
   key of `(root, destination)`); a `plugins` destination and a `patchers` destination with the
   same text are different files. The "file at a path also used as a directory" rule applies per
   root.
6. **Case and normalization:** unchanged from plugins. Package paths are ASCII; collisions rely on
   NTFS case-insensitive lookup; per-directory case sensitivity is still not detected (ADR 0006
   consequence), except for the `BepInEx\patchers` listing (q76 L1) and a `BepInEx` folder in
   which `patchers` would be created (q81). The probes for an absent file on the repair path ask for the upper- and
   lower-case forms, as for plugins.

The installer keeps every other v1 rule: only `bepinex-plugin`, only `inscryption` and `skul`,
game constraint `*`, no mod dependencies, only the `bepinex` requirement.

### 3. The `BepInEx\patchers` folder: existence, creation, ownership, removal

- `BepInEx\plugins` keeps its current role: it **must** exist (it is the proof that a loader was
  installed or has run) and a mod transaction never creates or removes it.
- `BepInEx\patchers` **may be missing** (E6, E7: the pinned ZIP has no such entry and BepInEx
  creates it only in `Chainloader.Start`). A mod transaction that places a `patchers` file and
  finds it missing **creates it** with the existing directory sequence: staged in the transaction
  workspace, its file ID journaled, moved into place, reopened and rejected unless the reopened ID
  equals the journaled one (ADR 0006, Phase 4.1). It is recorded as a target-level created
  directory, like every directory a mod transaction creates today. The same applies to
  `patchers\<modId>`.
- If `BepInEx\patchers` exists, it must be a plain directory opened through the held `BepInEx`
  handle; a reparse point, a file or an unopenable entry there is a conflict and nothing is
  changed. An existing `patchers` folder is used, never recorded as created and never removed.
- `patchers\<modId>` must either not exist (then it is created and recorded) or be a directory
  that the records list as created for this target. An **unrecorded existing**
  `patchers\<modId>` folder (for example from a manual or Thunderstore-style copy) is a conflict,
  `UnmanagedPatcherFolder`: "BepInEx\patchers already has a folder for this mod that Cryostation
  did not create. Remove the earlier copy of the mod first." This is stricter than for plugins on
  purpose: a stale copy of the same preloader in that folder would run a second time (O4).
- **Removal:** unchanged rule. After a commit `RemoveEmptyCreatedDirectories` removes a created
  directory only while it is empty and its file ID matches the record; otherwise it is left in
  place, untracked. So `patchers\<modId>` and a `patchers` folder that Cryostation created go away
  with the last mod that used them, unless BepInEx or the user put something in them. BepInEx
  recreates an empty `patchers` at the next start (E6); that folder is unowned and harmless.
- The **loader** is not changed: it does not create `patchers`, its allowlist and records stay the
  same, and its uninstall does not touch mod records or mod-created directories. "Remove all mods"
  keeps its order (mods first, then the loader), so mod-created patcher folders are removed before
  the loader.

### 4. Storage: `installations.db` schema v5 with a path base

Today every mod path in the store is relative to `BepInEx\plugins`. A patcher path cannot be
expressed that way (it is outside that folder), and a pure prefix would collide (a plugin folder
may itself be named `patchers`).

Proposed **schema v5** (O2), applied by `SqliteInstallationStore.InitializeSchema` in one SQLite
transaction under the existing guards, like v2 to v4:

- New column **`base`** (`TEXT NOT NULL DEFAULT 'plugins'`, values `plugins` or `bepinex`) on
  `owned_files`, `created_directories` and `transaction_operations`.
  - `plugins`: the path is relative to `BepInEx\plugins` (every existing row, every new plugin
    file and plugin directory; meaning unchanged).
  - `bepinex`: the path is relative to the `BepInEx` folder and its first component is exactly
    `patchers` (collision key). Used for `patchers`, `patchers/<modId>` and every patcher file.
    A `bepinex` row with any other first component is invalid and makes the store or the resolver
    fail closed.
- The primary keys of `owned_files` and `created_directories` become
  `(target_id, base, path_key)`. SQLite cannot alter a primary key, so these two tables are
  rebuilt (create new, copy every row with `base = 'plugins'`, drop old, rename) inside the same
  transaction; values are copied unchanged. `transaction_operations` gets the column only.
- `loader_owned_files` and loader transactions are unchanged (their paths are relative to the game
  root and the resolver dispatches on the loader's owner ID).
- **Interrupted journals:** a v4 database with an unfinished single-mod, loader or batch
  transaction at any checkpoint migrates without changing what its rows mean (all mod operations
  get `base = 'plugins'`), and the next operation recovers it as before.
- **Downgrade:** a launcher limited to v4 refuses a v5 database ("created by a newer version") and
  therefore refuses every install, uninstall and recovery until the newer launcher is used again.
  That is explicit and fails closed, the same choice as ADR 0013 O3.
- **Privacy:** rows still hold only relative paths, mod IDs, versions and hashes.

Rejected: rewriting every existing mod path to be relative to `BepInEx` (`plugins/...`). It
changes the meaning of rows in interrupted journals and touches every row, against the additive
migration precedent of v2 to v4.

### 5. Planner, transactions, recovery

- `BepInExPluginDirectory` (or a renamed layout type) already holds `BepInEx`; it exposes it next to
  `Plugins`, and a `Patchers` handle when the folder exists. All handles are opened relative to
  their held parent without following reparse points, and held directories deny delete sharing,
  so neither `plugins` nor `patchers` can be swapped during an operation.
- The planner works on `(base, path)` pairs. Implementation choice for phase 1: one
  `DirectoryHandles` rooted at the held `BepInEx` handle, with `plugins` rows addressed as
  `plugins/<path>` internally and never created or removed, and `bepinex` rows as stored. Internal
  base-relative paths can be one component and 8 characters longer than a package path; they are
  never re-validated against the package path limits, only built from validated parts.
- Every existing rule applies to patcher files and directories without exception: plan everything
  before the first change; stage and hash in the workspace; journal every step before and after;
  link-count check before the commit; one SQLite commit; backups removed after the commit only
  while their file ID and size match; rollback in reverse order using recorded file IDs;
  `RecoveryRequired` when a rollback cannot be proven safe.
- `TransactionResolver.RollBack` and `Complete` choose the directory per operation: the loader's
  owner ID keeps the game root; otherwise `base = 'plugins'` opens `BepInEx\plugins` and
  `base = 'bepinex'` opens `BepInEx`. An operation whose base is unknown, or a `bepinex` operation
  whose path does not start with `patchers`, is `RecoveryRequired` (journal kept).
- The batch (ADR 0013) compares destinations by `(base, key)`; the "destination freed by a remove
  in the same batch" and "duplicate destination in batch" rules, the file-to-directory refusal
  (O9 of ADR 0013) and `CommitBatch`'s "exactly the journaled mods" check include patcher rows.
- Conflicts are reported relative to the root they are in: plugin conflicts as today (relative to
  `BepInEx\plugins`), patcher conflicts as `patchers/<modId>/...` (relative to `BepInEx`). Never
  an absolute path.

### 6. Every lifecycle path handles both roots identically

| Path | Behaviour with patcher files |
|---|---|
| Install | Plans and places plugin and patcher files in one transaction; creates `patchers` and `patchers/<modId>` when needed (section 3). |
| Update / Change | The existing update planning per `(base, path)`: kept files stay held, replaced and dropped files are backed up, moved files across roots are one removal plus one placement. |
| Uninstall | Removes only owned, unchanged patcher files (file ID, one link, size, SHA-256), then empty created directories. Strict conflicts unchanged. |
| Verify files | `BepInExInstallationVerifier` checks patcher files and created patcher folders with the same checks; report items carry their root (`patchers/...`). |
| Repair | The batch `Repair` entry and its absent-file rule (ADR 0006 amendment) apply to patcher files with the same proof of absence through held directories. |
| Remove all mods | Unchanged sequence; each mod's uninstall covers both roots. |
| Profiles / switch | Profiles store mod ID, version and package hash only; the batch switch places and removes patcher files like plugin files. No profile format change. |
| Loader install / uninstall | Unchanged (section 3). |
| Recovery, "Recover now", repair note | Unchanged rules; the resolver dispatch of section 5. |

### 7. Loader versions: pinned 5.4.23.6 and an existing user BepInEx

- The detected loader must satisfy the package's `bepinex` constraint (unchanged) **and**, when the
  package has a `patchers` file, a launcher-side floor of **`>=5.4.21`** (O3): the two tags whose
  patcher scan and resolver were read in source (E3; 5.4.21 is what the Skul project ships with,
  E10). An older BepInEx 5 is refused with "This mod needs BepInEx 5.4.21 or newer for its
  preloader patcher."
- **Cryostation-managed 5.4.23.6:** supported once the native check below passes. Before it passes
  the feature stays behind the gate of phase 4 (no signed catalog entry for a patcher package).
- **Existing user BepInEx 5** in the game folder: used as-is, never adopted or changed (C4 rule).
  Its version is read from `BepInEx\core\BepInEx.dll` metadata as today. If it has never run,
  `patchers` is missing and Cryostation creates it (section 3). A BepInEx 6 or IL2CPP game stays
  refused.
- A Thunderstore or r2modman **profile folder** is not the game folder and is never touched.

### 8. Unmanaged files in `patchers`

- Unmanaged files are never adopted, moved or deleted, even with identical content (unchanged).
- An unmanaged file at a planned destination is a conflict (unchanged rule; with the mod-scoped
  folder it can only occur inside an unrecorded `patchers/<modId>`, which section 3 already
  refuses).
- **Same-name preloader elsewhere (O5):** before install, update and repair, the planner lists
  `patchers` read-only through held, link-rejecting handles (bounded: 4,096 entries, depth 16) and
  refuses when a file with the same name (ASCII case-insensitive) as one of the package's
  `patchers` DLLs exists anywhere else under `patchers`, because BepInEx would load both
  (E3). Conflict `DuplicatePatcherElsewhere`, reported as a relative path. A listed file is "not
  elsewhere" only when it is a file the plan holds, by file ID at its own path compared ordinally,
  never by collision key (q76 review, L1; see *q76 review fixes*).
- **Other unmanaged patchers (O6):** the same listing counts other unmanaged `.dll` files and
  links below `patchers`. They do not block; the confirmation names the count ("BepInEx\patchers
  also contains 2 files that Cryostation does not manage. They run as well and may conflict with
  this mod."). A link or junction found there is reported, never followed.
- **Incomplete listing:** an entry that cannot be listed, inspected or opened (access denied, in
  use, deletion pending, unsafe name, malformed listing), and a case-sensitive `patchers` or folder
  in it, refuse the change; nothing is changed (q76 review, L1 and L3).

### 9. Security impact and trust model

What changes for the user's PC:

- A preloader patcher runs **earlier and with more reach** than a plugin: inside the game process,
  before the game's assemblies load, it can rewrite any target assembly in memory (here
  `Assembly-CSharp`) for the whole session, which affects the game and every other mod. A crash in
  it can stop the game from starting at all, where a broken plugin usually only fails to load.
- It runs with the **same privileges** as a plugin: the user's account, inside the game process,
  no administrator rights. A BepInEx plugin can already read and write files, use the network and
  patch any method at run time with Harmony, so a malicious plugin can already do what a malicious
  patcher can. The patcher adds earlier timing and in-memory IL rewriting, not a new privilege
  boundary.
- BepInEx rewrites assemblies in memory; game files on disk are not changed by BepInEx's patching
  (the Skul patcher's own comment says the same). A patcher's own code could still write files,
  exactly like a plugin's.

Why the trust model does not change:

- Cryostation still only **places declared bytes**. It never loads, executes, reflects over or
  disassembles a package DLL during browsing, download, inspection, installation, verification or
  uninstallation (`MOD_FORMAT.md`: package DLLs are content, never an installation mechanism).
- Installation authority still comes only from a **current signed catalog** listing that release
  with the exact package size and SHA-256 (ADR 0009, `INSTALLATION_SECURITY.md`); unsigned and
  development-fixture catalogs never authorize a placement. The signer (the owner) vouches for the
  package as before; a patcher package is a stronger claim of trust, so the release checklist gets
  a line for it (section *Docs to amend*).
- Containment, ownership, journal, rollback, crash recovery, link and reparse-point rejection and
  hard-link detection are unchanged and apply to the new root.
- What would change the model, and is **not** proposed: the launcher patching game files itself
  (the reserved `patcher` installer type), placing files outside `BepInEx\plugins` and
  `BepInEx\patchers\<modId>`, or any patcher without a signed catalog.

What the UI says (existing confirmation, no new component; texts in `AppStrings`/resx, final wording
in phase 3 with `uml-ui-ux-baseline`):

- Install and update confirmation, when the package has `patchers` files: **"This mod includes a
  preloader patcher. BepInEx runs it before the game's code loads, and it changes that code in
  memory each time the game starts. Game files on disk are not changed. Uninstalling the mod
  removes it."**
- When unmanaged patchers exist (section 8): the count sentence above.
- Mod details and Verify report: patcher files are labelled with their root ("Preloader patcher:
  patchers/skul4playercoop/Skul4PlayerCoop.Preloader.dll").
- Refusals use the existing disabled-with-explanation pattern; texts for `UnmanagedPatcherFolder`,
  `DuplicatePatcherElsewhere` and the version floor.

The decision whether to show the notice comes from the inspected manifest of the completed
download, which install and update already require before confirmation (C3). The catalog carries
no patcher flag (section 1).

Logs and diagnostics: the local log gets the game ID, mod ID, the number of patcher files and
outcome codes, never a path. A diagnostics export may add a "has preloader patcher" boolean per
installed mod; nothing else. Crash reports are unchanged.

The phase 1 and phase 2 diffs get a `security-reviewer` pass before the owner review.

### 10. Licence and notices

The owner chose MIT for his own mod code; the Skul mod keeps the OnlineCoopBeta MIT notice
(`PROVENANCE_AUDIT.md` category B/C: the derived files, including `PlayerContextPreloader.cs`, may
remain under the verified MIT terms with the notice preserved). For a UMOD package that means the
package itself must carry `THIRD_PARTY_NOTICES.md` and the mod's `LICENSE`; both go below the
`plugins` root (section 2 allows only DLLs under `patchers`). This note does not invent the
copyright holder's name for the owner's MIT licence (O8). Changing the Skul repository's licence
file or packaging script is Skul-Coop work, outside this repository.

## Test plan

Automated, temporary directory trees only (as ADR 0006 and 0013):

- **Manifest and inspector** (`Launcher.Catalog.Tests`): v1 still accepted, v1 with `root`
  rejected; v2 with and without patchers; `root` with `file-overlay` rejected; patchers path with
  one component, first component different from `modId` (also case-different, `modId` prefix like
  `<modId>x`), non-DLL extension, `.DLL` accepted, more than 16 patchers files, duplicate
  destinations within a root (case-insensitive) rejected and across roots accepted; schema file
  and reader agree (the existing schema-conformance tests extended); `schemaVersion: 3` rejected.
- **Planner and lifecycle** (`Launcher.Installers.Tests`): install with `patchers` missing (created
  and recorded), present and plain (used, not recorded), a junction, a file, an unreadable entry
  (conflict, nothing changed); unrecorded existing `patchers/<modId>` (conflict); same-name DLL
  elsewhere in `patchers` (conflict); other unmanaged DLLs (count only); update moving a file from
  plugins to patchers and back; uninstall with a modified, hard-linked, missing patcher file
  (strict conflicts); empty created folders removed, non-empty left in place; Remove all mods;
  version floor (5.4.20 refused, 5.4.21 and 5.4.23 accepted); a plugin folder named `patchers`
  below `plugins` does not collide with the patchers root.
- **Verify and repair** (`ModVerificationAndRepairTests`): patcher file deleted, modified, replaced
  by a link; repair restores a provably absent patcher file; the seven refused absent-file cases
  repeated for the patchers root.
- **Batch and profiles**: B3-style switch with one patcher mod added and one removed; duplicate
  destination across two entries in `patchers` (impossible by mod scoping, asserted); `CommitBatch`
  refuses a commit whose patcher rows belong to an unlisted mod.
- **Store migration** (`Launcher.Infrastructure.Tests`): v4 to v5 with no unfinished transaction;
  with an unfinished single-mod, loader and batch transaction at each checkpoint (produced by
  killing the crash host, database rebuilt to v4 by the test), then recovered by v5; a failure
  injected inside the migration leaves v4; a v5 database refused by a store limited to v4
  (simulated); invalid `base` values and a `bepinex` row outside `patchers` refused.
- **Crash host** (`tests/Launcher.Installers.CrashHost`): fixture packages with plugin and patcher
  files; kill at every boundary of the eight checkpoint kinds for (P1) an install that creates
  `patchers` and `patchers/<modId>`, (P2) an uninstall that removes both, (P3) an update moving a
  file between roots, (P4) a repair batch with a missing patcher file, (P5) a switch batch adding a
  patcher mod; recovery in a new process; tree compared by kind, SHA-256 and file ID, ownership
  tables compared. Heavy rows `Category=Slow`, one P1 row in the routine run.
- **Negative checks** (each mutation restored byte-identically, compared by SHA-256): resolver
  ignores `base` (always plugins); modId-scope check removed; DLL-only rule removed; v2 reader
  accepts `root` with `file-overlay`; unrecorded `patchers/<modId>` accepted; same-name check
  removed; created `patchers` not reopened and compared. Each must make named tests fail.
- **Architecture**: the existing isolation tests stay green; no package DLL is loaded by the App,
  Catalog or Installers (an IL/reference test that `Launcher.Installers` never calls
  `Assembly.Load*` on package content, if not already covered).

## Native check plan (Skul test copy)

Purpose: confirm E9, that a patcher in `BepInEx\patchers\<modId>\` runs under the pinned
BepInEx 5.4.23.6 on the isolated Skul copy, and later that Cryostation installs and removes it
cleanly. Test-copy launches need no approval (owner decision 2026-11-27); the Steam installation
is never touched; one game at a time, sequenced by the lead.

**N1, BepInEx behaviour (before any implementation; independent of the installer).**

1. Workspace snapshot: `python -I .claude\backup\claude_backup.py snapshot --project
   Cryostation-TestGames --reason "ADR 0015 N1"` from the workspace root; check that no other game
   or emulator runs.
2. Install the pinned loader on `E:\CryostationTestGames\Skul` through Cryostation (as in C7) with
   an isolated launcher profile/data folder.
3. Copy only `Skul4PlayerCoop.Preloader.dll` (Release build of the Skul project, no debug info)
   to `E:\CryostationTestGames\Skul\BepInEx\patchers\skul4playercoop\`. This is a manual test
   placement on the copy, not a Cryostation installation; record its SHA-256.
4. `Invoke-SkulRegistryGuard.ps1 -Phase Pre` (exit 0 required), start `Skul.exe` from the copy,
   then `Move-GameWindowToMonitor.ps1 -ProcessId <pid>` (exit 1: monitor missing, stop).
5. After the main menu, close the game; `Invoke-SkulRegistryGuard.ps1 -Phase Post -PreFile <pre>`.
6. Pass criteria in `BepInEx\LogOutput.log`: "BepInEx 5.4.23.6 - Skul"; a "Loaded 1 patcher
   method from [Skul4PlayerCoop.Preloader ...]" line; "2 patcher plugins loaded"; a "Patching
   [Assembly-CSharp] with [...PlayerContextPreloader]" line; the patcher's own "Rewrote <n>
   LevelManager.player reads ..." with n > 0; "Preloader finished"; no exception. The expected
   line forms are inferred from the C7 log format (E8), not verified.
7. Remove the manual DLL and its folder, uninstall the loader through Cryostation, compare the copy
   with the snapshot by SHA-256 (generated BepInEx logs/config/cache are known leftovers, as in C7).

Optionally the runtime plugin `Skul4PlayerCoop.dll` is placed as well (manually, below
`plugins`) to see its rewrite check pass; real co-op play is not part of this check.

**N2, end to end through Cryostation (after phases 1 to 3).** Needs a v2 Skul package listed in a
**signed** catalog (O9): the development fixture cannot authorize it. Install through the UI on
the Skul copy (confirmation shows the patcher notice), repeat steps 4 to 6, then Verify files,
Repair after deleting the patcher file, Uninstall, and SHA-256 comparison with the snapshot; the
isolated launcher profile and data folder as in the `tools/uia` checks.

Evidence levels stay separate: N1 is "real-game copy, BepInEx behaviour"; N2 is "real-game copy,
launcher lifecycle"; neither is gameplay, clean-machine or Steam multiplayer verification.

## Alternatives considered

| Alternative | Verdict |
|---|---|
| Ship the preloader below `plugins` | BepInEx 5 does not load patchers from `plugins` (E1 to E3). Not possible. |
| Allow any path below `BepInEx` | Opens `core`, `config` and the loader's files to packages. Rejected. |
| A new installer type (for example `bepinex-patcher`) with its own package | Two packages and two transactions for one mod that needs both DLLs; no atomic install. Rejected. |
| Allow `patchers/<anything>` without mod scoping | Packages could write into each other's or the user's patcher folders and shadow assemblies (E5). Rejected. |
| Require `patchers` to exist (no creation) | A freshly installed pinned loader has none until the game starts once (E6, E7); the user would have to start the game first. Rejected in favour of creating it as an owned directory (O4 keeps the alternative open). |
| Let the loader create `patchers` | Changes the accepted C4 loader set and does not help an existing user BepInEx or existing Cryostation loader installs. Rejected. |

## Phases

1. **Phase 0 (this note):** owner decisions O1 to O9, acceptance. **N1** may run right after
   acceptance (it is independent of the code).
2. **Phase 1, format and store:** UMOD v2 reader, inspector rules, schema file, `MOD_FORMAT.md`;
   `installations.db` v5 and migration with tests. No installer change yet; v2 packages are
   inspected but the installer still refuses `patchers` files. `security-reviewer` pass.
3. **Phase 2, installer:** layout with the `BepInEx` handle, planner, transactions, resolver,
   verifier, batch and repair handling, version floor, same-name and unmanaged listing, crash-host
   cases P1 to P5, negative checks. `security-reviewer` pass.
4. **Phase 3, app:** confirmation notice, refusal texts, labels in details and Verify report,
   catalogue shots and App tests; diagnostics boolean.
5. **Phase 4, real copy:** N2 after the owner signs a catalog entry for a v2 Skul package;
   `PROJECT_STATE.md` and vault update.

Effort (estimate, not measured): phase 1 about half a day, phase 2 about one to one and a half
days including crash tests, phase 3 about half a day, plus review rounds.

## Open owner decisions (with recommendations)

**Answered 2026-12-06: all as recommended; O8 copyright line "Shyukidev".**

- **O1 Manifest versioning.** (a) `schemaVersion 2` with a per-file `root` (recommended: explicit,
  fail-closed with a clear message); (b) add `root` to v1 (still fail-closed through the unknown
  property, possible because nothing is published, but hides a contract change).
- **O2 Store change.** (a) schema v5 with a `base` column and the primary-key rebuild of two tables
  (recommended); (b) rewrite every mod path to be relative to `BepInEx` (rejected above).
- **O3 Loader version floor for patcher packages.** (a) `>=5.4.21` (recommended; source-checked,
  matches the Skul ecosystem); (b) only `>=5.4.23` until another version is checked natively.
- **O4 Patchers folders.** (a) create `patchers` and `patchers/<modId>` as owned directories when
  missing, refuse an unrecorded existing `patchers/<modId>` (recommended); (b) require `patchers`
  to exist (user must start the game once after a fresh loader install).
- **O5 Same-name DLL elsewhere in `patchers`.** (a) refuse (recommended: avoids a second copy of
  the same preloader running); (b) warn only.
- **O6 Other unmanaged patchers.** (a) show their count in the confirmation, do not block
  (recommended); (b) say nothing; (c) block.
- **O7 Skul mod ID and folder.** The UMOD `modId` (for example `skul4playercoop`) fixes the patcher
  folder name `patchers/<modId>`; the plugin folder may keep `Skul4PlayerCoop`. Recommended:
  `skul4playercoop`. Note that the Thunderstore layout uses `patchers/Skul4PlayerCoop`, which is
  the same folder on NTFS (case-insensitive) and would therefore be refused as unrecorded by O4 (a)
  if a manual copy is still there; that is intended.
- **O8 Licence holder.** The copyright line of the owner's MIT licence (name or handle) and whether
  `LICENSE` ships inside the package as proposed in section 10. Recommended: ship both files below
  the plugin folder; the owner supplies the name.
- **O9 Signed catalog entry for N2.** Whether and when the owner signs a catalog containing a v2
  Skul package for the real-copy check (signing and publishing catalog data are approval gates).
  Recommended: after phase 3 and the security reviews, a separate signed test entry used only on
  the isolated copy.

## Docs to amend once accepted

- `docs/MOD_FORMAT.md`: title and intro (v1 and v2), the manifest table rows `schemaVersion` and
  `files`, the paragraph "Any extension requires a new schema version", *Adapter semantics*
  (`bepinex-plugin`: two roots; `patcher` still reserved and distinct from preloader patchers),
  *Path and archive requirements* (the patchers rules of section 2).
- `catalog/umod.schema.json`: the v2 branch (section 1).
- `docs/decisions/0006-bepinex-installer-transactions.md`: Decisions "Scope" (line 72,
  "`BepInEx\plugins` must already exist") and "Fail closed" (line 80, "only below
  `BepInEx\plugins`"), "Strict conflicts" (reported relative to the root), plus a pointer
  amendment to this ADR.
- `docs/decisions/0013-atomic-multi-mod-transaction.md`: section 3 (line 182, resolver dispatch),
  section 7 (line 284), section 9 "Containment" and "Privacy" (lines 345, 349), plus a pointer.
- `docs/INSTALLATION_SECURITY.md`: line 11 ("No patcher or other installer adapter exists":
  clarify), *Phase 4 backend status* (line 104, "below `BepInEx\plugins`"), *C4 pinned BepInEx
  loader* (the loader does not create `patchers`; E6, E7), *Remove all mods* (line 412, order
  unchanged, mod-created patcher folders), *Verify files and repair* (line 573, report paths per
  root), *Batch transaction*, and a new *Preloader patchers* section with the trust text of
  section 9.
- `docs/decisions/0011-named-profiles.md`: a one-line note that profiles are unaffected.
- `docs/CATALOG_FORMAT.md`: a note that the catalog is unchanged and older launchers refuse v2
  packages at inspection.
- `docs/RELEASE_PROCESS.md`: a release-checklist line for packages with preloader patchers (signer
  review of the patcher's targets and behaviour, notices present).
- `docs/BOOTSTRAP_SPECIFICATION.md`: a clarifying note at the `patcher` installer type that BepInEx
  preloader patchers are placed files, not that adapter (only if the owner wants the spec touched).
- `.github/skills/uml-umod-authoring/SKILL.md` (v1 only, "do not add extension fields") and
  `.github/skills/uml-safe-mod-lifecycle/SKILL.md` (roots), then the Claude skill sync script.
- `PROJECT_STATE.md`, `ROADMAP.md` and the vault hub after each phase, with verified state only.

## Phase 1 implementation notes

Implemented 2026-12-07 (queue item q57, phase 1 only). Evidence level: build and automated tests on
temporary directories and databases. No game, game copy or app was started; no installer placement
under `patchers` exists yet. The `security-reviewer` pass of section 9 is still open.

**What phase 1 contains**

- `UmodManifestReader` reads `schemaVersion` 1 or 2 (`PackageLimits.MaxSchemaVersion = 2`). A v1
  manifest is read exactly as before (same closed property list, so `root` is still an unsupported
  property at `$.files[i]`); only the out-of-range message changed from "between 1 and 1" to
  "between 1 and 2". v2 adds the optional file `root` (`UmodFileRoot.Plugins` default,
  `UmodFileRoot.Patchers`), with every rule of section 2: `root` only with `bepinex-plugin` (also
  `"plugins"` is refused with `file-overlay`), a patchers destination is a file inside the folder named
  exactly like `modId` (ordinal), it ends in `.dll` (ASCII case-insensitive), at most 16 patchers files
  (`PackageLimits.MaxPatcherFiles`), destinations unique ignoring case per root. The reserved-installer
  message names the manifest version ("not supported by UMOD v2"). `UmodPackageInspector` needed no
  rule change: it calls the reader and keeps every archive check.
- `UmodFile` gained a trailing `Root` parameter defaulting to `Plugins`, so every existing caller and
  the loader installer are unchanged.
- Schema file: the implementer's choice of section 1 is the **sibling file**
  `catalog/umod.v2.schema.json`. A root-level `oneOf` on `schemaVersion` would make the test
  validator report every error at `$`, which would void the location checks of the existing
  schema-consistency tests. `umod.schema.json` (v1) is byte-for-byte unchanged. The v2 schema
  expresses the root values, the two-component shape and the `.dll` ending; the `modId` folder, the
  16-file bound, uniqueness per root and the `file-overlay` rule are reader-only and named in its
  description. A test requires the two schema files to differ only by the version constant, the file
  `root` and the file `oneOf` (descriptions aside).
- Installer: one refusal, not a placement. `BepInExInstaller.VerifyPackage` (shared by Install,
  CheckInstall, Update and every batch entry of CheckBatch/ApplyBatch) calls
  `RejectUnsupportedFileRoots` right after inspection: a package with any `patchers` file is
  `Rejected` with "This package includes a BepInEx preloader patcher, which this version of the
  installer cannot place yet." before any journal row, staging or directory exists. Without this
  refusal the reader change alone would have let the planner place `patchers` files below
  `BepInEx\plugins` (the misinstall of section 1). A v2 package with only plugins files installs
  exactly like v1 (test compares tree and records).
- `installations.db` schema v5 exactly as section 4: `base TEXT NOT NULL DEFAULT 'plugins'` with
  `CHECK (base IN ('plugins', 'bepinex'))` on `owned_files`, `created_directories` and
  `transaction_operations`; the first two rebuilt (`*_v5` tables, every value copied with
  `base = 'plugins'`, old table dropped, new one renamed) with primary keys
  `(target_id, base, path_key)`; one SQLite transaction after the v3-to-v4 step, so a fresh database
  also reaches v5 through it. `loader_owned_files` is unchanged; loader operations get the default
  `plugins`, which the resolver ignores for the loader owner ID (unchanged dispatch). Every write
  names `base = 'plugins'` explicitly; the `ON CONFLICT` target of `created_directories` and
  `RemoveCreatedDirectory` include the base.

**Decision the ADR left open (phase 1 store reads):** the Core records (`OwnedFile`,
`CreatedDirectory`, `InstallationOperation`) carry no base yet, and handing a `bepinex` row to code
that treats every path as relative to `BepInEx\plugins` would misplace it. So in phase 1 the store
classifies each row (`SqliteInstallationStore.ClassifyBase`: `plugins`; `bepinex` with first
component `patchers` by collision key; anything else invalid, including another storage class or
case) and accepts **only** `plugins`:

- `LoadTarget` throws `InvalidDataException` for an ownership row with an invalid base ("An
  installation record has an invalid path base.") and also for a valid patchers row ("... belongs to
  a BepInEx preloader patcher, which this version cannot manage yet."). Every reader of the records
  already treats that exception as unavailable records (fail closed, nothing changed). No path is in
  either message.
- `LoadOperations` marks a journal row unreadable for any base other than `plugins`, so the
  transaction is `MalformedFormat` and the resolver keeps it as found (`RecoveryRequired`), as for
  every other damaged journal value.

Phase 2 replaces the second refusal with a base carried through the records and the resolver
dispatch of section 5; the invalid-base refusal stays.

**Changed existing tests (expected, they encode the version numbers):** the v1 case
`schemaVersion-2` became `schemaVersion-0` and `schemaVersion-3` (`between 1 and 2`), and the
check-order case uses 3; the "newer schema refused" test sets `user_version = 6`; the two v3
migration tests (Infrastructure and `BatchJournalTests`) first undo v5 (`RebuildAsVersion4Sql`) to
build a faithful v3 database and now expect v5 after migration. `SchemaConsistencyTests` exposes its
three assertion helpers as `internal` for the v2 tests.

**New tests:** `ManifestV2Cases` and `UmodManifestV2Tests` (Catalog: reader cases, schema
agreement, roots, v1 still rejects `root`, inspector), `SqliteInstallationStoreSchemaV5Tests`
(Infrastructure: fresh v5 layout, v4 migration with installed mods and an unfinished single-mod,
loader and batch row, failure inside the migration leaves v4 schema and rows identical, newer
version refused, tampered ownership and journal bases, `ClassifyBase` table, base-scoped directory
removal), `PatcherPackagePhase1Tests` (Installers: refusal for install, check, update and batch with
nothing changed; v2 without patchers equals v1; crash-host kill at every boundary of a single-mod
journal and of a two-add batch, database rebuilt to v4, migrated and recovered by a new process) and
`AnInterruptedLoaderJournalOfAVersion4Store_IsMigratedAndRecovered` (loader killed before and after
its commit, migrated, recovered).

**Negative checks** (each mutation built, the named tests run, the file restored and its SHA-256
compared with the original; all three files identical afterwards, then `--no-incremental` rebuild):

| # | Guard removed | Failing tests |
|---|---|---|
| N1 | patchers folder must equal `modId` | 6 (`UmodManifestV2Tests` reader cases, inspector case) |
| N2 | patchers file must end in `.dll` | 3 (reader cases) |
| N3 | `root` refused with `file-overlay` | 2 (reader cases) |
| N4 | at most 16 patchers files | 1 (reader case) |
| N5 | patchers destinations unique ignoring case | 1 (reader case) |
| N6 | v1 rejects `root` | 1 (`A_v1_manifest_still_rejects_root...`) |
| N7 | installer refuses `patchers` files | 3 (`PatcherPackagePhase1Tests` install, update, batch) |
| N8 | `bepinex` base valid only under `patchers` | 10 (`ClassifiesEveryStoredBase`, tampered ownership rows) |
| N9 | ownership rows read without base check | 14 (tampered ownership rows) |
| N10 | journal operations read without base check | 4 (tampered journal rows) |
| N11 | migration copies rows as `plugins` | 2 (migration and failed-migration tests) |
| N12 | migration in one transaction | 1 (`AFailureInsideTheMigrationLeavesVersion4Intact`) |
| N13 | `RemoveCreatedDirectory` scoped to the base | 1 (`RemovingACreatedDirectoryTouchesOnlyThePluginsBase`) |

Not a guard and therefore not mutated: the explicit `base = 'plugins'` in each INSERT (the column
default gives the same value).

**What phase 2 needs from here:** a base on the Core records and journal operations (or a separate
patcher record type), lifting the "cannot manage yet" refusal in `LoadTarget`/`LoadOperations` and
`RejectUnsupportedFileRoots`, the store writing `bepinex` rows, then sections 3, 5 to 8 (layout with
the held `BepInEx` handle, planner on `(base, path)`, resolver dispatch, verifier, repair, batch
keys, version floor, same-name and unmanaged listing) and crash-host cases P1 to P5. The docs listed
in *Docs to amend* other than `MOD_FORMAT.md` (ADR 0006, ADR 0013, `INSTALLATION_SECURITY.md`,
`CATALOG_FORMAT.md`, `RELEASE_PROCESS.md`, the two skills) are not updated yet.

## Phase 2 implementation notes

Implemented 2026-12-07 (queue item q57, phase 2, with the phase-1 review findings L1 to L3 of q73).
Evidence level: build and automated tests on temporary directory trees and databases, including
crash-host kills. No game, game copy or app was started; no signed catalog lists a v2 package. The
`security-reviewer` pass of phase 2 is still open. UI texts are phase 3.

**Decisions taken while implementing (ordinary technical decisions, logged here)**

- **Base on the Core records.** `InstallationPathBase { Plugins, BepInEx }` is a trailing optional
  member of `OwnedFile`, `CreatedDirectory`, `InstallationOperation`, `InstallationConflict` and
  `VerificationFinding` (default `Plugins`), not a separate patcher record type: every existing
  caller stays valid and every new caller must state the base. `IInstallationStore.RemoveCreatedDirectory`
  takes the base.
- **Located paths.** The mod layout is rooted at the held `BepInEx` handle
  (`BepInExPluginDirectory.BepInEx`, borrowed with the held `plugins` handle by
  `DirectoryHandles.ForMods`; borrowed handles are never released by the plan). The planner, Apply,
  rollback, created-folder removal, verifier and batch keys work on located paths
  (`plugins/<path>` or `patchers/...`, `ModLayout.Locate`/`Unlocate`); records and the journal keep
  base plus base-relative path. Conflicts are converted back to base plus path at the end of a
  mod plan. The loader plan keeps game-root paths and accepts only the `Plugins` base.
- **Root dispatch (L2).** `ModLayout.Locate(UmodFile)` switches explicitly on `Root`; an unknown
  root is refused (`InstallationRejectedException`), never mapped to plugins. The phase-1
  `RejectUnsupportedFileRoots` refusal is removed; everything else of phase 1 stays.
- **O4.** An existing `patchers/<modId>` is used only when a `bepinex` created-directory record
  with that path has the file ID of the folder opened now; otherwise `UnmanagedPatcherFolder`
  (also for another letter case of the mod ID, and for a recorded folder that was replaced).
  `patchers` itself is used when it is a plain folder and created (and recorded) when missing.
- **O5/O6 listing.** New read-only `ISecureDirectory.ListNames(maxEntries)` lists the children of
  an already held directory handle (`GetFileInformationByHandleEx`, full-directory classes 15 then
  14; it opens nothing, needs no write, delete or create access, returns at most `maxEntries + 1`
  names, skips `.` and `..`, and throws on a malformed buffer). The planner walks `patchers` with
  it, opening each subfolder relative to its held parent (4,096 entries, depth 16; more refuses).
  Links are reported and never followed. (Phase 2 also reported entries that could not be
  inspected; since the q76 review fixes they refuse the change, see *q76 review fixes*.) A same-name file (ASCII case-insensitive) outside the planned
  destinations and the files the plan moves away or releases is `DuplicatePatcherElsewhere`; two
  planned patcher DLLs with the same name (one package or several batch entries) are refused the
  same way. The unmanaged count excludes recorded files and is returned as
  `InstallationResult.UnmanagedPatcherEntries` by Install, CheckInstall, ApplyBatch and CheckBatch.
  The listing runs after the plan has taken ownership of every held handle, so a refusal by the
  listing disposes them (a leak found by the delete-pending repair test was fixed this way).
- **Version floor (O3).** `BepInExPluginDirectory.MinimumPatcherLoaderVersion = 5.4.21`, checked
  in the installer's policy step for packages with a `patchers` file, with the ADR text.
- **Journal well-formedness.** `IsWellFormed` also checks the base: a loader operation must be
  `plugins`; a `bepinex` CreateDirectory is `patchers` or `patchers/<modId>...` of its mod;
  Backup/Place need `patchers/<modId>/<...>`. A row that fails is malformed and kept for recovery.
- **Verifier.** It still opens only through `DirectoryHandles(root)` (the IL architecture test
  pins its contract calls), with paths `BepInEx/` plus the located path; findings carry the base
  and are ordered by base, path, item.

**L1 (stored base rules).** `SqliteInstallationStore.ClassifyBase(base, path, kind, modId)`:
`plugins` needs `PackagePath.Validate(path)` to pass. `bepinex` accepts `patchers` only as a
directory; otherwise the path must start with `patchers/` (ordinal, so `PATCHERS/...` and
`patcherſ/...` are invalid: the store writes only the lowercase form) and the rest must pass
`PackagePath.Validate` (so `patchers/../core/...` is invalid). A directory's first component must be
a valid stable ID; a file needs at least `patchers/<modId>/<name>`, the second component equal to
the row's mod ID (ordinal) and a `.dll` name (ASCII case-insensitive), so `patchers/x.dll` and
`patchers/beta/A.dll` on mod `alpha` are invalid. The same rules gate every write (`Commit`,
`CommitBatch`, `CreateTransaction`, `CreateBatchTransaction`: "An installation record to be written
has an invalid path or base.") and every read (`LoadTarget`, journal operations; a loader journal
accepts only `plugins`).

**L3 (schema 6).** `installations.db` is schema 6 with the v5 layout unchanged. The 5 to 6 step runs
in one transaction: it refuses (and leaves v5 intact) when any v5 row already has a base other than
`plugins`, which no phase-1 build could have written, then sets `user_version = 6`. A phase-1 build
(newest readable 5) refuses a v6 database; `RequireReadableSchemaVersion` simulates that guard in
the tests. Existing tests that encoded version 5 now expect 6; the "newer schema refused" tests
use 7.

**Approved test edit outside the installer tests:** `ISecureDirectory.ListNames` added to the
expected contract-call list of `TheAdvanceCheckOfAnInstallationOnlyReads`
(`LaunchingArchitectureTests`), approved by the lead; the method is read-only as described above.

**New tests:** `PatcherPackagePhase2Tests` (Installers: patchers missing, present, junction, file;
unrecorded, other-case and replaced `patchers/<modId>`; same-name elsewhere at any depth and from
another installed mod; unmanaged count with a link and an unopenable entry; a plugins folder named
`patchers`; version floor 5.4.20/5.4.21/5.4.23.6; update moving a file between roots both ways and
reusing the recorded folder; strict uninstall conflicts; created folder kept with its record while
not empty; direct planner test of L2; verify findings with base; repair of a missing patcher file
and the seven absent-file refusals in `patchers`; switch batch, duplicate names in one batch,
removing all patcher mods; injected failure rollback; crash-host P1 to P5, P1 in the routine run
and P2 to P5 `Category=Slow`). `SqliteInstallationStoreSchemaV6Tests` (fresh v6, v5 to v6 with rows
unchanged, a v5 database with a `bepinex` row refused and left at v5, phase-1 guard refuses v6,
patcher records round-trip, invalid records never written, loader journal never holds a patcher
operation); the V5 ownership and journal theories rewritten with the L1 cases; two `CommitBatch`
refusal cases (patcher rows of an unlisted mod or of another mod);
`ListNamesReturnsTheChildNamesBoundedAndChangesNothing`.

**Negative checks** (each mutation built, the named tests run, the file restored and its SHA-256
compared with the original; all files identical afterwards, then a `--no-incremental` rebuild):

| # | Guard removed | Failing tests |
|---|---|---|
| N1 | resolver ignores the base (`bepinex` located below plugins) | 8 or more shown (`PatcherPackagePhase2Tests`: existing patchers, strict uninstall, repair refusals) |
| N2 | stored patcher file must belong to the row's mod | 5 (`ClassifiesEveryStoredBase`, write refusal, ownership and journal rows) |
| N3 | stored patcher file must be a `.dll` | 3 |
| N4 | `patchers/` prefix compared ordinal (L1) | 6 (`Patchers/...`, `PATCHERS/...`) |
| N5 | package-path validation after the prefix (L1) | 1 (`patchers/../core/BepInEx.dll`) |
| N6 | patcher directory names a valid mod ID (L1) | 3 |
| N7 | 5 to 6 migration refuses non-`plugins` rows (L3) | 3 (one per table) |
| N8 | unrecorded `patchers/<modId>` refused (O4) | 3 (both letter cases, replaced folder) |
| N9 | recorded `patchers/<modId>` compared by file ID | 1 (`ARecordedModFolderThatWasReplacedByAnotherFolderIsRefused`) |
| N10 | same-name DLL elsewhere refused (O5) | 4 (three places, another installed mod) |
| N11 | same name twice among planned files refused | 1 (`TwoAddedModsWithTheSamePreloaderNameAreRefused`) |
| N12 | loader floor 5.4.21 (O3) | 1 (5.4.20 row) |
| N13 | unknown file root refused, not mapped to plugins (L2) | 1 (`ThePlannerPlacesAPatchersFileBelowBepInExAndNeverBelowPlugins`) |
| N14 | unopenable entry in `patchers` reported, not thrown | 2 (unopenable entry, delete-pending repair) |

Not mutated separately: the base checks in `InstallationTransactions.IsWellFormed` (defence in
depth: the store already refuses such rows on write and read, so no test can reach them without a
fake store) and the ordering fix for handle ownership before the listing (observed failing before
the fix: the delete-pending repair test could not delete its temporary folder).

**What phase 3 needs from here:** the confirmation notice for packages with `patchers` files (ADR
section 9 trust text) with the `UnmanagedPatcherEntries` count (O6 text); user texts for
`UnmanagedPatcherFolder`, `DuplicatePatcherElsewhere` and the version-floor refusal; a root label
from `InstallationConflict.Base` and `VerificationFinding.Base` in conflict lists, mod details and
the Verify report (paths below `BepInEx` start with `patchers/`); the diagnostics boolean; App
tests and catalogue shots.

## Phase 3 implementation notes

Implemented 2026-12-07 (queue item q57, phase 3, with the display requirement of the phase-2
security review). Evidence level: build, automated tests and headless UI (Avalonia headless
frames). No game, game copy, Steam or app window was started; no signed catalog lists a v2
package, so nothing of this was seen with a real package (that is N2, phase 4).

**Decisions taken while implementing (ordinary technical decisions, logged here)**

- **Where the notice comes from.** Section 9 says the notice is decided from the inspected
  manifest of the completed download. The App cannot inspect a package (it references Core and
  Infrastructure only), so Install and Update on the mod details page now first run the existing
  advance check `IModInstallationService.CheckInstallAsync` (read-only: no workspace, no
  transaction, nothing written), and only a successful check opens the confirmation. One Core
  member and one Installers change were needed: `InstallationResult.PreloaderPatcherFiles` (the
  number of `patchers` files of the inspected manifest), set by `BepInExInstaller.Install` and
  `CheckInstall` (`PatcherFileCount`, 4 lines plus the property in 5 `with` clauses; no planner,
  store or transaction code changed). The batch paths do not set it (see *Open*).
- **Same release, same download.** The confirmation remembers the command it was checked for
  (game, folder, mod, version, download). Confirm runs only that command; when the release, the
  download or the folder changed in between, nothing is installed and the page says "The release,
  the download or the game folder changed after the check, so nothing was installed. Choose
  Install again to check it once more." While the check runs, Install is replaced by a caption
  ("Checking the package and the game folder before you confirm…") and Cancel; Cancel drops the
  answer. A check that is withdrawn meanwhile (signature expired, "Remove all mods" started) opens
  nothing. A refused check (conflict, version floor, any rejection) shows the installer's message
  instead of a confirmation, and Install stays available.
- **Texts (`Strings.resx`).** Notice title "Preloader patcher", message the section 9 sentence
  word for word, in a Warning `InfoBar` (`PreloaderPatcherNotice`) above Confirm. O6 line
  (`UnmanagedPatcherNote`, `caption secondary`) only when the notice is shown and
  `UnmanagedPatcherEntries > 0`: "BepInEx\patchers also contains {n} files that Cryostation does
  not manage. They run as well and may conflict with this mod." (singular: "1 file … It runs as
  well …"). `UnmanagedPatcherFolder`: the section 3 sentence word for word.
  `DuplicatePatcherElsewhere`: "BepInEx\patchers already contains a file with the same name as
  this mod's preloader patcher, and BepInEx would load both. Remove the other copy first." The
  version floor keeps the installer's own message, which is already the section 7 sentence.
  `ModInstallHelp` no longer says "plugin files" ("Only the files a signed release declares are
  installed. Existing and unowned files are not adopted.").
- **Root label.** `InstallationPathTexts.Path(base, path)`: a `Plugins` path is shown as before,
  a `BepInEx` path as "Preloader patcher: patchers/…" (section 9 example), so a plugin folder
  named `patchers` never reads like the patchers root. Used in the Verify report rows (mod and
  loader template), the repair messages (blocking files, refused advance check), the profile
  switch notes ("In the way: …", blocked-mod file lists) and the new conflict rows of the mod
  details page. An unknown base throws instead of being shown as a plugin path. The two patcher
  conflict sentences are appended once each (fixed order) to the install, repair and profile
  messages that carry such conflicts.
- **Conflict list on mod details.** Below the result text, one row per conflict (at most 12, then
  "and n more"): the labelled path (`caption`, wrapping) and a Warning `StatusBadge` with the kind,
  the row template of the Verify report. Every `InstallationConflictKind` has its own short text;
  an unknown kind throws.
- **Names from disk (security review of phase 2).** Every displayed path goes through
  `InstallationPathTexts.Neutralize`: characters of the Unicode categories Cc, Cf, Zl and Zp
  (including U+202A to U+202E, U+2066 to U+2069, U+200E/U+200F, U+FEFF, U+00AD, CR, LF) and
  unpaired surrogates are shown as a visible `<U+XXXX>` escape; paired surrogates and ordinary
  letters are kept. This is display-only; installer, store and planner are unchanged.
- **Diagnostics boolean.** `InstalledModInfo.HasPreloaderPatcher` (optional, default false) is set
  by `SqliteInstalledModsSource` when the records list a `bepinex`-base file of that mod;
  `installed-mods.json` gets `"hasPreloaderPatcher"` per mod and nothing else about its files. The
  development preview never sets it.
- **Log.** The details page logs the check's outcome, the mod and game IDs and the two counts
  ("Installation check of {ModId} for {GameId} ended with {Outcome} (preloader patcher files …,
  unmanaged patcher entries …)"); no path, no message text.

**Verification:** `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln` (full, unfiltered) 5,041 passed, 1 skipped (the opt-in
row), 0 failed: Core 729, Catalog 1,497, Infrastructure 1,370, App 994 + 1 skipped, Installers
451 (before phase 3: 4,996 passed + 1 skipped).

**Tests (new):** `ModStatusUiTests.PreloaderPatcher.cs` (headless window: notice and O6 line visible
with the ADR text, then Confirm installs; singular O6; O6 hidden at 0; no notice and no O6 for a
package without patchers files, also with a non-zero count; refused check with labelled conflict
rows and both explanations; version floor; check in progress cannot be confirmed and Cancel drops
the answer; RLO in a conflict path escaped), `PreloaderPatcherTextTests` (labels, unknown base,
neutralisation theory incl. RLO, isolates, marks, C0/C1, line and paragraph separators, BOM, soft
hyphen, unpaired surrogates, emoji kept; every conflict kind has a distinct text; patcher notes;
Verify report labels and escapes; repair refusal names patcher files and explains),
`PatcherPackagePhase3Tests` (Installers: check and install report 1 patcher file, a plugins-only
package 0, a conflicting check still reports the count; the installed-mod source flags only the
patcher mod), `VisualCatalogPatcherTests` (15 frames). Changed: `DiagnosticsExportTests` (the
boolean), `StringsTests` (format row), the App test doubles `HeldInstallationService` and
`RecordingInstallationService` (an advance check that succeeds, as the real service does when
nothing is in the way).

**Negative checks** (each mutation built with `dotnet build UniversalModLauncher.sln`, the named
tests run, the file restored and its SHA-256 compared with the original; all identical
afterwards):

| # | Guard removed | Failing tests |
|---|---|---|
| N1 | notice only when the check reports `patchers` files | 2 (`APackageWithoutPatcherFilesShowsNoNoticeAndNoUnmanagedLine`, both rows) |
| N2 | O6 line only when the count is above zero | 1 (`TheUnmanagedLineIsShownOnlyWhenTheCountIsAboveZero`) |
| N3 | "Preloader patcher:" label for the `BepInEx` base | 16 (`PreloaderPatcherTextTests` label and neutralisation rows, Verify report, repair refusal; `ModStatusUiTests` conflict rows and RLO row) |
| N4 | control/format/bidi neutralisation | 9 (neutralisation theory rows incl. RLO, Verify report escape, unpaired surrogates) |
| N5 | confirmation only after a successful check | 3 (refused check, version floor, RLO conflict row) |
| N6 | installer counts the `patchers` files | 2 (`PatcherPackagePhase3Tests` check/install and conflicting check) |
| N7 | installed-mod flag read from `bepinex`-base records | 1 (`TheInstalledModListSaysWhichModHasAPreloaderPatcher`) |
| N8 | diagnostics boolean written from the record | 1 (`TheBundleHoldsOnlyTheAllowlistedLogsCrashReportsAndGeneratedDocuments`) |

A first run with a filter that missed the `ModStatusUiTests` rows showed N1 and N2 "passing"; the
filter was corrected and both were run again (results above). Not mutated: the "release, download
or folder changed after the check" guard of Confirm (no test double can change the completed
download under an open confirmation; see *Open*).

**Visual catalogue** (`CRYOSTATION_VISUAL_CATALOG=1`, label `adr0015-phase3`, folder
`.claude/visual/catalog/20261207-030415-adr0015-phase3/`, rendered after the final build; an
earlier run, `20261207-025606-adr0015-phase3/`, still shows the old `ModInstallHelp` wording): `details-patcher-confirm`,
`details-patcher-conflict-unmanaged-folder`, `details-patcher-conflict-duplicate-elsewhere` (two
long paths), `details-patcher-version-floor`, `overview-verify-patcher` at 1280 x 800, 1000 x 700
and 760 x 540. All inspected: nothing leaves the frame, no text is cut off, long patcher paths wrap
beside their badge. No baseline was stored or changed; these are review frames, not owner
approval.

**Open (not done in phase 3)**

- The profile-switch confirmation does not show the preloader patcher notice: the switch plans and
  checks through `CheckBatchAsync`, and the batch result carries no patcher file count. Section 9
  names only the install and update confirmation; whether a switch that installs a patcher mod
  needs the notice is a decision for the lead/owner (it would need `PreloaderPatcherFiles` in the
  batch paths and a line in `GameProfilesViewModel`).
- Mod details shows catalog data only; it has no installed-file list to label. Installed-mod rows
  show no "has preloader patcher" badge.
- `docs/DESIGN_SYSTEM.md` has no usage row for these states yet (no new tokens or controls).
- Confirm's "changed after the check" guard has no automated test (see the negative checks).
- Native check N2 (phase 4).

**What phase 4 needs from here:** the owner's signed catalog entry for a v2 Skul package (O9) and
the `security-reviewer` passes of phases 2 and 3; then N2 on the isolated Skul copy as planned:
the confirmation must show the notice (and the O6 line if the copy's `patchers` holds other DLLs,
for example a leftover manual copy, which would instead be refused as `UnmanagedPatcherFolder` or
`DuplicatePatcherElsewhere`), then Verify files (rows labelled "Preloader patcher: …"), Repair
after deleting the patcher file, Uninstall, SHA-256 comparison; a native UI capture of the
confirmation at 1280 and 760 widths, and a diagnostics export showing `hasPreloaderPatcher: true`.

## q76 review fixes

Implemented 2026-12-07 (queue item q77) for the findings L1 to L3 of the phase-2
`security-reviewer` pass (q76). Evidence level: build and automated tests on temporary directory
trees, with a scripted wrapper of the real file system for what this machine cannot produce on its
own; real per-directory case sensitivity (`fsutil file setCaseSensitiveInfo`, which works here
without administrator rights) and a real deny entry for the current user were also tested. No app,
game or game copy was started.

- **L1 (a), case-sensitive folders.** New read-only `ISecureDirectory.IsCaseSensitive()`
  (`GetFileInformationByHandleEx`, `FileCaseSensitiveInfo`, class 23, on the held handle; it needs
  only the read-attributes access the handle already has; no new native entry point). The listing
  asks it for `patchers` and for every folder it opens below; a case-sensitive one refuses the
  change: `Rejected`, "BepInEx\patchers or a folder in it treats letter case as significant, so
  other preloader patchers cannot be checked reliably; nothing was changed." A failed query (also
  "not supported") refuses as an unreadable entry; per-directory case sensitivity exists on every
  supported Windows 10/11 NTFS volume, so this is not expected to refuse in practice. Approved test
  edit: `ISecureDirectory.IsCaseSensitive` added to the expected contract calls of
  `TheAdvanceCheckOfAnInstallationOnlyReads` (`LaunchingArchitectureTests`), the read-only
  allowlist of the advance check.
- **L1 (b), identity instead of keys.** A listed entry is skipped as "not elsewhere" only when its
  file ID belongs to a file the plan holds (kept, or moved away as a backup) and its located path
  equals that file's located path ordinally. For the advance check, which holds nothing of the
  mod's own files, the mod's recorded file counts by its recorded file ID and path (ordinal). Any
  located path with a non-ASCII character is always elsewhere. Collision keys are no longer used
  for this. Planned destinations that do not exist yet are no longer skipped at all: anything
  listed there is not the mod's file. The recorded owner shown in a conflict and the O6 count also
  use file ID plus ordinal path. Consequence in an existing test: repair with a user's
  `SAMPLE.PRELOADER.DLL` in place of the missing file now reports `DuplicatePatcherElsewhere` for
  that file besides `ModifiedOwnedFile` (`RepairRefusesAPatcherFileThatIsNotProvablyAbsent`,
  "other-case", expectation extended). A conflict is never left out because another conflict has
  an equal key: the advance check drops `UnmanagedFile` conflicts at the mod's own paths, and a
  first attempt that suppressed by key let a forged equal-key entry through there (seen failing,
  then removed).
- **L2, listing buffer.** `WindowsSecureDirectory.ParseFullDirectoryBuffer(ReadOnlySpan<byte>, int)`
  (internal) reads one buffer: a record must fit (68-byte header), its name must be non-empty,
  whole UTF-16 characters and inside the buffer, and its next offset must be 0 or at least past
  its own name, 8-byte aligned and within the remaining bytes; at most `length / 72 + 1` records
  are read per buffer. Anything else throws `InstallationFileSystemException` (`Other`).
- **L3, unreadable entries.** The stricter behaviour stays and is now complete: every
  `InstallationFileSystemException` of the walk (inspect, open, child listing, case query, a
  malformed listing; access denied, in use, deletion pending, invalid name) is caught and refuses
  the change: `Rejected`, "An entry in BepInEx\patchers could not be read safely, so other
  preloader patchers cannot be checked; nothing was changed." A folder that turns into a link or a
  file between inspection and opening is still reported as a link, not followed. When the plan
  already has conflicts, a refusal of the listing leaves them as the result (the change is refused
  either way; this keeps the delete-pending repair reporting `InUse` for the mod's own file).
  Section 8 and `INSTALLATION_SECURITY.md` said such entries were counted; both now say they
  refuse the change. `AnEntryInPatchersThatCannotBeOpenedIsCountedAndNeverFollowed` became
  `AnEntryInPatchersThatCannotBeOpenedRefusesTheChangeAndIsNeverFollowed`.

No new user-facing conflict kind was added (the App has a text for every kind); both new messages
are installer rejection messages, which the App shows as they are.

**Tests (new):** `PatcherListingReviewTests` (Installers: the scripted file system alone changes no
outcome; five equal-key rows (fresh install and update with another file ID, the held file's ID at
another-case and long-s paths, the advance check); case-sensitive `patchers`, child and grandchild;
eight unreadable-entry rows (inspect, open, list, case query; access denied, in use, invalid name,
malformed); real case-sensitive `patchers` empty and with a leftover `SAMPLE-MOD` (refused, no
second folder); real deny entry on a folder in `patchers`). `WindowsInstallationFileSystemTests`:
a well-formed buffer and its bound, nine malformed shapes (backward offset, cycle of dot entries,
zero-length name, odd name length, offset past end, header past end, misaligned offset, offset
inside the record's own name onto a forged record, name past end), and `IsCaseSensitive` on a
real folder (false, then true with `a.dll` and `A.dll` both listed). `FileSystemLinks`
(both test projects) gained `TryEnableCaseSensitivity` (skips when `fsutil` refuses; installs
nothing).

**Negative checks** (each mutation built, the named tests run (`PatcherListingReviewTests` and
`PatcherPackagePhase2Tests` without `Category=Slow`, or `WindowsInstallationFileSystemTests`), the
file restored and its SHA-256 compared with the fixed version: identical every time; then
`dotnet build UniversalModLauncher.sln --no-incremental`, 0 warnings, 0 errors):

| # | Guard removed | Failing tests |
|---|---|---|
| Q1 | skip by file ID at the held path (mutation: skip by collision key, as before) | 6 (all five equal-key rows, repair "other-case") |
| Q2 | ordinal location (mutation: file ID only) | 2 (held ID at another-case path; advance check) |
| Q3 | non-ASCII entry always elsewhere, alone | 0: covered by the ordinal location (the held paths are ASCII) |
| Q4 | Q2 and Q3 together | 3 (adds the long-s row) |
| Q5 | case-sensitive folder refused (L1 a) | 5 (three scripted rows, both real case-sensitive rows, including the leftover `SAMPLE-MOD` row, so the name lookup of `sample-mod` did not catch the leftover there) |
| Q6 | file-system errors of the walk mapped to a rejection (L3) | 11 (eight unreadable rows, real deny entry, delete-pending install, delete-pending repair) |
| Q7 | existing conflicts kept when the listing refuses | 1 (delete-pending repair) |
| Q8 | next offset validated (L2) | 2 (backward offset, misaligned offset; the other shapes are stopped by the record cap, the zero-length or header check) |
| Q9 | record cap per buffer | 0 alone: unreachable while Q8's check holds (every valid record is at least 72 bytes); under Q8 the cap is what stopped the dot-entry cycle |
| Q10 | non-empty name | 1 (zero-length name) |
| Q11 | 8-byte alignment of the next offset | 1 (misaligned offset) |
| Q12 | next offset past the record's own name | 1 (forged record inside the name) |

**Verification:** `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln` (full, unfiltered, including `Category=Slow`) 5,072 passed,
1 skipped (the opt-in visual-baseline row), 0 failed: Core 729, Catalog 1,497, Infrastructure 1,381,
App 994 + 1 skipped, Installers 471 (before: 5,041 passed + 1 skipped; +11 Infrastructure, +20
Installers). The real case-sensitivity and deny-entry tests ran here (not skipped).

## q78 review fixes

Implemented 2026-12-07 (queue item q79) for the phase-3 `security-reviewer` pass (q78): L2, L3 and
the info items a to e. L1 (preloader patcher notice in the profile-switch confirmation, q84) was
not implemented here; the owner decided yes on 2026-12-07 and it is implemented in
"q84 profile switch" below. Evidence level: build, automated tests and a
headless Avalonia text-layout test. No app, game or game copy was started.

- **L2, escaping by scalar value.** `InstallationPathTexts.Neutralize` enumerates runes
  (`Rune.DecodeFromUtf16`, `Rune.GetUnicodeCategory`) instead of UTF-16 units. It escapes the
  categories Cc, Cf, Zl, Zp, Co and Cn, every space separator other than U+0020, every
  Default_Ignorable_Code_Point range (also those outside Cf, such as variation selectors, U+034F,
  the Hangul fillers and the tag block U+E0000 to U+E0FFF), U+2800, and each unpaired surrogate on
  its own. The escape is `<U+XXXX>` with four to six hexadecimal digits (`X4` minimum), so
  U+E0001, U+E0020 to U+E007F and U+1D173 to U+1D17A are now caught.
- **L3 (a), LTR isolation.** Chosen: Unicode isolates in the text, not `FlowDirection` on a
  `TextBlock`. Paths are also shown inside sentences (repair messages, "In the way: …", profile
  notes), where a control property cannot isolate one part of the text; the isolates travel with
  the string into every view, automation name and copied text. `InstallationPathTexts.Shown`
  escapes first and isolates second, so the escaper never sees the added isolates and an isolate
  in a name is still shown as `<U+2066>`. Every path is wrapped in U+2066 LRI … U+2069 PDI, and
  every segment between `/` or `\` with a non-ASCII character in its own LRI … PDI. The outer
  isolate alone is not enough: Avalonia's layout showed `patchers/אב/גד.dll` with the two Hebrew
  segments swapped, because the separator between two right-to-left segments takes their
  direction. With the segment isolates the segments keep their order and the file extension
  stays on the right (a first try with U+2068 FSI per segment laid `גד.dll` out as `dll.דג`, so
  LRI was used).
- **L3 (b), label as its own element.** `VerificationFindingRow` gained `RootLabel` (and
  `HasRootLabel`); `Path` holds only the escaped, isolated path. The Verify report rows and the
  conflict rows on mod details show the label in its own `TextBlock` (`caption secondary`) in a
  separate grid column before the path: "Preloader patcher:" for the `BepInEx` base and, for
  consistency, "Plugin:" for plugin paths of a mod. The loader's Verify rows stay unlabelled
  (their paths are relative to the game folder). In sentences the label "Preloader patcher:"
  stays in front of the isolated path; a name cannot contain an ASCII colon (Windows names and the
  package rules), and the look-alikes are escaped.
- **L3 (c), look-alikes.** Escaped: colons U+FF1A, U+2236, U+A789, U+FE13, U+FE55, U+0589,
  U+05C3, U+02D0, U+02F8, U+0703, U+0704, U+1803, U+1809, U+205A, U+16EC; slashes U+2215, U+2044,
  U+29F8, U+FF0F, U+2571, U+27CB, U+1735, U+3033; backslashes U+2216, U+29F5, U+29F9, U+FE68,
  U+FF3C, U+27CD, U+2572. The list is a deliberate selection, not every confusable of Unicode's
  confusables data.
- **(a) Confirmation bound to what was checked.** `ModInstallCommand` gained
  `AcknowledgedPackageSha256` and `AcknowledgedPreloaderPatchers`; `InstallationResult` gained
  `CheckedPackageSha256`. `BepInExInstallationService` now hashes the completed download and reads
  its manifest through one handle that shares only reading, and refuses ("The downloaded package
  does not match the signed release; no game files were changed.") when the bytes differ from the
  signed release. A successful advance check returns that hash. `InstallAsync` refuses with fixed,
  path-free messages when the acknowledged hash is missing or differs (ordinal, so an uppercase
  hash is refused too): "The package is not the one that was checked and confirmed, so nothing
  was changed. Check the installation again."; and when the package has `patchers` files that were
  not acknowledged: "This package includes a preloader patcher that was not confirmed, so nothing
  was changed. Check the installation again." The installer then verifies the bytes it applies
  against the same hash, as before. Mod details sends the check's hash and
  `PreloaderPatcherFiles > 0`. The existing test callers of `InstallAsync` (service tests, repair
  and profile-switch setups) now send the package's hash.
- **(b) Package changed between Check and Confirm.** Service test: the check of one package
  passes, the signed catalog then lists other bytes (with a patcher) for the same release and the
  download follows; the confirmation carries the checked hash and is refused, nothing written.
  A second test replaces the download's bytes on disk: check and install are refused before the
  manifest is trusted.
- **(c) Update from v1 without patchers to v2 with patchers.** Service test: the update's check
  reports one patcher file and the v2 hash, the update without the acknowledgement is refused and
  with it succeeds (`Update`). App test: with 1.0.0 installed, the update confirmation ("Update")
  shows the notice and sends the acknowledgement.
- **(d) O6 repeated after success.** `InstallationUnmanagedPatcherReminderOne/Many`: "BepInEx\patchers
  still contains {n} file(s) that Cryostation does not manage. It runs / They run together with
  this mod." appended to a successful install or update result when `UnmanagedPatcherEntries > 0`;
  not after a failure.
- **(e) Line endings.** `src/Launcher.Core/Installations/InstallationModels.cs` is CRLF again
  (it was LF only; the snapshot of 00:51 was CRLF). Checked before the new property was added: the
  file with CR removed was byte-identical to the LF version, 128 of 128 lines CRLF. After the
  property: 136 of 136 lines CRLF, and the only content difference is the property.

**Tests (new or changed):** `PreloaderPatcherTextTests` (label and isolation; separate root label;
theory rows for look-alikes, spaces, default-ignorables, private use and unassigned; 11 non-BMP
rows incl. U+E0001, U+E0020, U+E007F, U+1D173, U+1D17A, U+10FFFD; lone surrogates next to
non-BMP characters; segment isolation; the headless layout test; Verify report labels incl. the
loader), `ModStatusUiTests.PreloaderPatcher` (Confirm sends hash and acknowledgement, two rows;
update v1 to v2 shows the notice; success reminder, three rows; no reminder after a rollback;
conflict rows with separate labels), `BepInExInstallationServiceTests` (happy path with a patcher
package, no hash after a conflict, three unbound-hash rows, unacknowledged patcher, package
changed between Check and Confirm, bytes changed on disk, update adding a patcher). Expectations
with isolated paths: `ModIntegrityTests`, `ProfilesUiTests`, `VisualCatalogPatcherTests`. Test
double: `HeldInstallationService` records the last install command and can finish with a result.

**Negative checks** (each mutation built with `dotnet build UniversalModLauncher.sln` (0 errors),
the named tests run, the file restored and its SHA-256 compared: identical every time). A first
I2 mutation (`if (true)`) did not compile (CS0162 as error) and its run used stale binaries; it
was rewritten and repeated (result below).

| # | Guard removed | Failing tests |
|---|---|---|
| E1 | escaping of non-BMP runes | 12 (11 non-BMP rows, lone surrogate next to non-BMP) |
| E2 | look-alike separators and colons | 3 (two look-alike rows, separate-label row) |
| E3 | escaping of unpaired surrogates | 2 |
| I1 | isolation (`Shown` = escape only) | 36 (layout test, label/isolation, repair, Verify, profile and conflict rows) |
| I2 | per-segment isolates (outer isolate only) | 2 (layout test, segment isolation) |
| I3 | order: isolate before escaping | 40 |
| L1 | separate root label (label merged into the path) | 3 |
| A1 | acknowledged hash compared (null still refused) | 3 (other, uppercase, package changed between Check and Confirm) |
| A2 | patcher acknowledgement required | 2 (unacknowledged patcher, update adding a patcher) |
| A3 | download bytes compared with the signed release before the manifest is read | 1 |
| A4 | App sends the patcher acknowledgement | 2 |
| D1 | O6 reminder after success | 2 |

**Verification:** `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln` (full, unfiltered, including `Category=Slow`) 5,109 passed,
1 skipped (the opt-in visual-baseline row), 0 failed: Core 729, Catalog 1,497, Infrastructure
1,381, App 1,022 + 1 skipped, Installers 480 (before: 5,072 passed + 1 skipped; +28 App, +9
Installers).

**Not verified:** the isolates and labels in a native window (only Avalonia's headless Skia text
layout was checked, with positions from `HitTestTextPosition`, not glyph images); how screen
readers announce the isolates; `docs/DESIGN_SYSTEM.md` still describes the Verify rows without
the label column; the profile-switch notice (q84) was open here and is implemented in
"q84 profile switch" below.

## Not verified for this note

- E9 (patcher from a subfolder under 5.4.23.6 on Skul; Mono.Cecil compatibility of the Skul
  preloader with 5.4.23.6) and E10.
- The exact log line forms of the native check (inferred from E8).
- Whether BepInExPack_Skul-style installs add their own preloader configuration that the Skul
  mod relies on; the Skul packaging documents only the dependency.
- BepInEx preloader configuration options (for example assembly dumping) in 5.4.23.6.
- The effort estimates.

## q88 escaping

Implemented 2026-12-07 (queue item q88) for two low findings of the `security-reviewer` pass q85
on the path display escaper (`InstallationPathTexts.Neutralize`). Evidence level: build,
automated tests and a headless Avalonia/Skia drawing test. No app, game or game copy was started.
The q78 escaping (categories, default-ignorables, non-BMP, surrogates, isolates) is unchanged.

- **L-b, look-alikes from Unicode's data.** The hand-picked list of q78 is replaced by a checked-in
  table, `InstallationPathTexts.SeparatorAndColonConfusables`, taken from Unicode Technical
  Standard #39 `confusables.txt`, Version 18.0.0 (file date 2026-08-06,
  `https://www.unicode.org/Public/18.0.0/security/confusables.txt`, SHA-256
  `6ed3ee967c9dfdf6677d563c9985182fbc50a2efb7d6059cd57b2e2ce18f5b92`). It holds every line whose
  prototype is U+003A (33), U+002F (18) or U+005C (12), and the 14 two-dot colon shapes whose
  prototype is U+0983 BENGALI SIGN VISARGA plus U+0983 itself (15), because U+2982 Z NOTATION
  TYPE COLON, named by the review, maps there and not to U+003A: 78 code points. The file was
  fetched once during development and copied by hand into the source with each character's
  name; nothing is downloaded at build or run time. Every q78 entry is in the new table (a test
  checks the subset). U+2982, U+0903, U+0A83, U+FE30, U+A4FD, U+2F03, U+31D3, U+4E3F, U+30CE,
  U+2F02, U+31D4 and U+4E36 from the review are all included.
- **Ordinary letters are escaped too.** The table contains real letters and signs: KATAKANA
  LETTER NO (U+30CE, and halfwidth U+FF89), the CJK ideographs U+4E3F and U+4E36, the Indic,
  Myanmar and Khmer visargas, Coptic esh. A Japanese, Chinese, Hindi or Burmese file name with
  one of them is shown with a `<U+30CE>` style escape. Accepted: the text is only displayed (the
  name on disk, the journal and every comparison are untouched), it is shown in conflict lists,
  Verify reports and repair messages, where the user decides about files from the disk; mod file
  names are in practice ASCII; and a false positive costs readability, while a missed look-alike
  lets a name fake a separator or the "Preloader patcher:" colon. If owners of such mods
  complain, the alternative is to escape these letters only next to an ASCII letter or digit,
  which needs a script-mixing rule and was not done now.
- **L-c, overlay marks.** `InstallationPathTexts.OverlayMarks` is escaped wherever it occurs, also
  as the first mark on a letter: U+0337 and U+0338 (SHORT/LONG SOLIDUS OVERLAY; confusables.txt
  maps U+0337 to U+0338), U+20E5 REVERSE SOLIDUS OVERLAY, U+20EB LONG DOUBLE SOLIDUS OVERLAY,
  U+20E0 ENCLOSING CIRCLE BACKSLASH (Me), and the vertical stroke overlays U+20D2, U+20D3 and
  U+20E6. Chosen from the Unicode names of all Mn/Me characters containing OVERLAY, SOLIDUS or
  SLASH; tilde, horizontal stroke, ring and arrow overlays are not separator-like and are left to
  the cap.
- **L-c, cap on combining marks.** At most `MaxConsecutiveCombiningMarks` = 2 combining marks
  (categories Mn and Me) in a row are shown; every further one is escaped. The count runs over the
  input, escaped marks included, so an escape never becomes a new base for two more marks and
  the result is stable when escaped again. Two marks keep decomposed accents (e + U+0301) and
  Vietnamese letter + dot below + circumflex; spacing marks (Mc, such as Devanagari vowel signs)
  are not counted. Text with three or more nonspacing marks on one letter (pointed and cantillated
  Hebrew, some Tibetan stacks) is shown with escapes; accepted for the same reason as above.

**Tests:** new `PathDisplayEscapingTests` (118 cases): 18 named look-alike rows incl. three
outside the BMP, between letters and in a "Preloader patcher" imitation; one row per table entry
(78); table size, no duplicates and the q78 list as a subset; one row per overlay mark (8) and
the review's four overlays named; a 200-mark stack (2 kept, 198 escaped, stable); six cap rows
(Me marks, mixed marks, reset by a letter, an escaped overlay counting, U+034F counting, marks at
the start); four accented names kept unchanged (`Assert.Same`); a headless drawing test.
`TextLayout.Extent` reported 13 px for the raw 200-mark stack and for a plain name, so it cannot
see the overflow; the test draws each layout with the app's `Font.Text` on a `RenderTargetBitmap`
and finds the inked pixel rows. The raw stack must reach more than one line height above its line
(it reached row 763 for a line at 1200 to 1218.6), and the shown plain, accented, Vietnamese and
200-mark names must keep their ink inside the line box. `PreloaderPatcherTextTests` is unchanged
(37 cases).

**Negative checks** (each mutation built with `dotnet build UniversalModLauncher.sln` (0 errors),
the `PathDisplayEscapingTests` and `PreloaderPatcherTextTests` run, the file restored and its
SHA-256 compared: identical every time).

| # | Guard removed | Failing tests |
|---|---|---|
| Q1 | new confusables (table cut back to the 30 q78 entries) | 19 (18 named rows, table check) |
| Q2 | cap on combining marks | 7 (200-mark stack, 5 cap rows, drawing test: ink from row 763) |
| Q3 | overlay marks | 9 (8 overlay rows, escaped-overlay cap row) |

**Verification:** `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln --filter "FullyQualifiedName~Launcher.App.Tests"` 1,140
passed, 1 skipped (the opt-in visual-baseline row), 0 failed. The full suite was not run by this
item.

**Not verified:** a native window (only headless Skia drawing with `Font.Text` as resolved on this machine;
another font may stack marks differently, which the cap does not
depend on); screen readers; whether .NET 10's character data knows the newest entries (such as
U+11DD9, Unicode 17 or later) was not checked, as they are escaped either way (table or Cn);
later confusables.txt versions need a manual update of the table.

## q81 review fixes

Implemented 2026-12-07 (queue item q83) for the findings of the q81 re-review of the patchers
listing: L1, L2, L3 and the suggestion about a case-sensitive `BepInEx`. Evidence level: build and
automated tests on temporary directory trees, with the scripted wrapper of the real file system
from q77 and, where Windows allows it without administrator rights, a real case-sensitive folder
and a real deny entry. No app, game or game copy was started.

- **L1, a refusal beside dropped conflicts.** When the listing refused while the plan already had
  conflicts, the refusal was swallowed, and the advance check, which drops `UnmanagedFile`
  conflicts at the mod's own paths, then answered "The installation can proceed." with
  `UnmanagedPatcherEntries = 0` (an update whose new version keeps a path, with a case-sensitive or
  unlistable `patchers\Other`). Now the planner keeps the refusal's fixed message on the plan
  (`InstallationPlan.ListingRefusal`), and `CheckInstall` throws it as `Rejected` when no conflict
  is left after its own filtering. Install, batches and their checks do not drop conflicts and are
  unchanged: with conflicts they report them (refused), without conflicts the listing refusal is
  thrown as before.
- **L2, names BepInEx may load.** BepInEx 5 lists patchers with
  `Directory.GetFiles(dir, "*.dll", AllDirectories)`, which also matches 8.3 short names, so
  `Foo.dllx` (short name `FOO~1.DLL`) is loaded. `InstallationPlanner.IsLoadablePatcherName`: a
  name counts when the first three characters of its extension (after the last dot), spaces left
  out, are each the matching letter of `dll` (ASCII case-insensitive) or a non-ASCII character
  (which the OEM conversion of the short name might map to one). This decides what the listing
  returns (O6 count) and, through `PatcherNameKey` (stem plus `.dll` for such names, any other name
  as it is; compared ASCII case-insensitively), the same-name check (O5): a user's
  `Sample.Preloader.dll_old` is a duplicate of a planned `Sample.Preloader.dll`. Chosen over
  reading short names: no Core contract change (`ISecureDirectory.ListNames` returns long names
  only), and a short name can be absent now and generated or changed later (8.3 generation turned
  on, `fsutil file setshortname`), so a rule on the long name is the safer bound. It may count a
  file that has no short name at all; for O6 that only raises a non-blocking count, and for O5 a
  renamed copy of the same patcher is refused, which is the conservative side.
- **L3, docs.** `INSTALLATION_SECURITY.md` (filesystem limitations) and section 2, rule 6 of this
  note now say that per-directory case sensitivity is detected for the `BepInEx\patchers` listing
  (q76 L1) and for a `BepInEx` folder in which `patchers` would be created. The accepted gap from
  listing to commit is documented in `INSTALLATION_SECURITY.md`: the listing runs when the change
  is planned, under the target lock but without a lock on `patchers`; a file that another program
  adds afterwards is treated like one added after the installation (the next change's listing
  finds it; it is never adopted).
- **Suggestion, case-sensitive `BepInEx`.** When `patchers` does not exist, the planner asks the
  held `BepInEx` handle `IsCaseSensitive()` (read-only, already on the advance check's allowlist)
  and refuses before anything is created: "The BepInEx folder treats letter case as significant, so
  preloader patchers placed in it could not be checked reliably; nothing was changed." A new
  folder takes over its parent's flag, so such a mod could be installed but every later listing
  would refuse its update. A failed query refuses too ("The BepInEx folder could not be checked
  for how it treats letter case, so a folder for preloader patchers cannot be created safely;
  nothing was changed."). With conflicts already present the same rule as L1 applies. A
  plugin-only package and an existing case-insensitive `patchers` inside a case-sensitive
  `BepInEx` are not affected.

**Test-helper finding:** `fsutil file setCaseSensitiveInfo <dir> enable` refuses a folder that is
not empty ("The directory is not empty", 0x91) but still exits with 0, so
`FileSystemLinks.TryEnableCaseSensitivity` reports success for it. The q81 tests turn the flag on
only for empty folders and prove it with a probe file before adding content; the helper itself
(in both test projects) was not changed. The q77 real-folder tests already enable the flag on
empty folders.

**Tests (new):** `PatcherListingQ81Tests` (Installers, 37 cases): the fixture alone passes the
update's advance check with one unmanaged patcher; the update's advance check and the update are
refused with the listing message for a scripted case-sensitive and a scripted unlistable
`patchers\Other` (2 rows), a real case-sensitive `patchers\Other` and a real deny entry on it;
19 name rows for `IsLoadablePatcherName` and 5 for `PatcherNameKey`; 3 renamed loadable copies
reported as `DuplicatePatcherElsewhere` by the check and the install; the O6 count of 9 files
(5 loadable); a missing `patchers` in a scripted case-sensitive `BepInEx` and with a failed query
(2 rows), in a real case-sensitive `BepInEx` (plus a plugin-only mod still installs there); an
existing `patchers` in a case-sensitive `BepInEx` is used. The real case-sensitive and deny-entry
tests ran here (none skipped).

**Negative checks** (each mutation built with `dotnet build UniversalModLauncher.sln`, then
`PatcherListingQ81Tests` and `PatcherListingReviewTests` run with `--no-build` (57 tests), the file
restored and its SHA-256 compared with the fixed version: identical every time. For N5 to N8 the
solution build reported errors only in `Launcher.App`/`Launcher.App.Tests` from another queue
item's work in progress; the Installers test binaries were checked to be rebuilt after the
mutation before the tests ran.)

| # | Guard removed | Failing tests |
|---|---|---|
| N1 | refusal kept on the plan (`ListingRefusal` not set) | 4 (two scripted rows, real case-sensitive, real deny entry) |
| N2 | `CheckInstall` refuses with the kept refusal | 4 (the same) |
| N3 | loadable names listed (back to `EndsWith(".dll")`) | 4 (three renamed-copy rows, O6 count) |
| N4 | listed names compared by `PatcherNameKey` (O5) | 3 (three renamed-copy rows) |
| N5 | spaces left out of the extension | 4 (`A.d ll`, `A. dll`, renamed `d ll` copy, O6 count) |
| N6 | non-ASCII extension character counted | 2 (`A.ｄll` row, O6 count) |
| N7 | case-sensitive `BepInEx` refused before `patchers` is created | 3 (scripted flag, failed query, real folder) |
| N8 | failed case query on `BepInEx` refused with the fixed message | 1 (failed query) |

**Verification:** `dotnet build UniversalModLauncher.sln --no-incremental` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln --no-build --filter "FullyQualifiedName~Launcher.Installers.Tests|FullyQualifiedName~Launcher.Infrastructure.Tests"`:
Installers 536 passed, 0 failed; Infrastructure 1,380 passed, 1 failed
(`WindowsRunningProcessProbeTests.AGameStartedOutsideTheLauncherIsDetectedUntilItExits`, an
`IOException` while reading a probe result file that the probe process still had open; it passed
on rerun with its class, 5 of 5, and touches no installer code). The full unfiltered suite was not
run by this item.

**Not verified:** BepInEx 5 under Unity's Mono actually loading a `.dllx` or `.d ll` file through
its short name (inferred from the documented Windows behaviour of a three-character extension in
`*.dll` and from 8.3 name generation; no game or game copy was started); which non-ASCII
characters the short-name conversion maps to `D` or `L` (all of them count, as the conservative
bound); the security-reviewer pass of this change.

## q84 profile switch

Implemented 2026-12-07 (queue item q84) after the owner decided on 2026-12-07 that a profile switch
which installs a preloader patcher shows the section 9 notice (q78 L1), together with the findings
of the `security-reviewer` pass q85 (medium: no acknowledgement in the batch path; L-a; L-d; one
test gap). Evidence level: build, automated tests on temporary directory trees with the real
installation service, file system, ownership store and profiles file, and headless Avalonia
frames. No app, game or game copy was started; no native window was captured.

**Decisions taken while implementing (ordinary technical decisions, logged here)**

- **Service gate (q85 medium).** `ModBatchCommandEntry.Install` and `Change` take
  `AcknowledgedPackageSha256` and `AcknowledgedPreloaderPatchers` (optional parameters; without
  them an applied entry is refused, a check does not need them). `PrepareBatchAsync` knows whether
  it prepares the check or the transaction; for the transaction every Install and Change entry
  goes through the same `Unacknowledged` rule as `InstallAsync`, with the same fixed, path-free
  messages ("The package is not the one that was checked and confirmed, ..." for a missing,
  different or uppercase hash; "This package includes a preloader patcher that was not
  confirmed, ..."). A repair entry stays pinned to the installed release's hash, as before, and
  needs no acknowledgement. `CheckBatchAsync` returns, only when it passed,
  `InstallationResult.CheckedPackages` (new `InstallationCheckedPackage(ModId, PackageSha256,
  PreloaderPatcherFiles)` per installing entry) and the total in `PreloaderPatcherFiles`.
- **L-a.** The batch path now hashes each completed download and reads its manifest through one
  handle that shares only reading, as `InstallAsync` does; bytes that differ from the signed
  release are refused with "The downloaded package does not match the signed release; no game
  files were changed." before the manifest is inspected or eligibility is judged.
- **What the switch acknowledges.** `ProfileSwitchPlan` carries the advance check's
  `CheckedPackages` and `UnmanagedPatcherEntries`, and `PreloaderPatchersAcknowledged`, which the
  caller sets when the confirmation it accepted showed the notice. The transaction's entries carry,
  per mod, the hash the confirmation described (the checked hash; for a package downloaded only
  after the confirmation, the signed release's hash that the confirmed plan names and binds) and
  the patcher acknowledgement only for mods whose checked package had patcher files.
- **Confirmed again (new outcome `ProfileSwitchOutcome.ConfirmationRequired`).** The switch's own
  check right before the transaction is compared with the accepted confirmation. When it reads a
  package with another hash, a preloader patcher that the confirmation did not show (in
  particular one downloaded only after the confirmation), or, with a patcher in the switch,
  another count of unmanaged patcher files, nothing is recorded or changed and the result carries
  the plan with the new check. A plain package downloaded after the confirmation is not asked
  again: its hash is the confirmed release's. The service gate stays the authority; this outcome
  makes the user see the notice instead of a refusal.
- **App.** The confirmation shows a Warning `InfoBar` ("Preloader patcher", the section 9 sentence
  word for word, then "These mods of the switch include a preloader patcher:" and the mods' names,
  one per line) and, only with it and a count above zero, the existing O6 sentence (singular or
  plural) as a `caption secondary` line; no new tokens or controls. Confirm sends the plan with
  `PreloaderPatchersAcknowledged` equal to whether the notice was shown. A `ConfirmationRequired`
  result reopens the confirmation with the new check, prefixed "Cryostation checked the packages
  again before changing anything and found something this confirmation did not show yet, so
  nothing was changed. Read it again and confirm to continue."; Cancel forgets it. The log line of
  a plan adds the number of mods with patcher files and the unmanaged count, no path or name.
- **L-d, lists of paths.** Chosen: one item per line after a bullet (U+2022 and a space), with the
  list always last in its text (it starts with a line break and has none at its end), and "and n
  more" as a last line without a bullet. A file name can contain ", " (and look-alike quotes, so
  quoting would need its own look-alike list); it can never contain a line break, because
  `InstallationPathTexts.Neutralize` already shows every Cc, Zl and Zp character as `<U+XXXX>`.
  `AppStrings.Lines` escapes line breaks again for any item (also names that did not pass through
  `Neutralize`) and the bullet and its look-alikes (U+2023, U+2043, U+2219, U+25CF, U+25E6,
  U+00B7, U+22C5, U+30FB, U+FF65, U+2027, U+26AB, U+2981, U+25AA, U+2B24, U+25CB), so a line that
  starts with a bullet is always a new item. Residual: a long item that wraps shows a
  continuation line without a bullet, which cannot be mistaken for an item. Used for the profile
  "In the way:" lists (refused transaction, refused advance check, not offered), the blocked-mod
  file lines, the patcher mod names, and the repair texts of `ModIntegrityViewModel.NameFiles`.
  To keep the list last, the repair texts were reordered: "The repair refused because of the files
  listed below. ...", "Repair is not possible while the files listed below are changed. ...", and
  the advance-check refusal ends with "In the way:" and the list; the patcher explanations now come
  before the list. Strings removed: `RepairFilesAndMore`, `RepairReinstallWouldFailFiles`,
  `ProfileAndMore`; added: `ListMore`, `RepairInTheWay`, `ProfileBlockedFilesLine`,
  `ProfilePreloaderPatcherMods`, `ProfileConfirmAgain`.
- **Test gap.** `ADownloadWhoseBytesChangedOnDiskIsRefusedBeforeItsManifestIsTrusted` also asserts
  the check's "does not match the signed release" message.

**Tests (new):** `BepInExInstallationServiceTests` (batch check names each package and the
acknowledged batch installs the patcher, install and change; a failed batch check names no
package; six unbound-hash rows (missing, other, uppercase; install and change); unacknowledged
patcher, install and change; package changed between check and confirm; download bytes changed on
disk, install and change), `Installers.ProfileSwitchTests` (end to end: a patcher switch without
acknowledgement asks again and changes nothing, with it sends the checked hash and installs the
patcher; a patcher downloaded after the confirmation is confirmed again; a plain package downloaded
after the confirmation is bound to the release hash without asking; another unmanaged count asks
again; bytes replaced after the last check are refused by the transaction),
`ProfilesUiTests.PreloaderPatcher` (notice text and names, plural O6, acknowledgement sent; singular
O6 and hidden at zero; no notice without patcher files; confirmed again after the switch found a
patcher, then acknowledged; cancel forgets it; headless window with the notice and the O6 line; the
"a.dll, b.dll" separator in a refused transaction and a refused check; eight list-escape rows; the
"and n more" line). Changed expectations: `ModIntegrityTests` (three repair texts),
`PreloaderPatcherTextTests` (repair refusal ends with the list), `ProfilesUiTests` (blocked line),
`StringsTests` (format rows). Test doubles: `ScriptedSwitchService.PatcherPlan`, the Installers
`Hooked` service records the last transaction.

**Negative checks** (each mutation built with `dotnet build UniversalModLauncher.sln`, the named
tests run (the service and Installers switch tests, or the App profiles, repair and patcher text
tests), the file restored and its SHA-256 compared with the original: identical every time):

| # | Guard removed | Failing tests |
|---|---|---|
| B1 | the transaction binds to the acknowledgement (prepared as a check) | 9 (six hash rows, two patcher rows, changed between check and confirm) |
| B2 | the acknowledged hash compared (the package's own hash used) | 7 (six hash rows, changed between check and confirm) |
| B3 | the patcher acknowledgement required | 2 (unacknowledged patcher, install and change) |
| B4 | the batch hashes the download before the manifest (L-a) | 3 (bytes changed on disk, install and change; bytes replaced after the switch's last check) |
| B5 | the batch check reports the packages it read | 8 (batch check rows, both changed-bytes rows, changed between check and confirm, three switch rows) |
| S1 | the switch asks again when its last check found something unconfirmed | 3 (unacknowledged patcher switch, patcher downloaded after the confirmation, unmanaged count) |
| S2 | the switch sends the acknowledgement | 8 (every switch that installs) |
| S3 | patchers acknowledged only for mods the confirmation showed | 2 |
| S4 | another unmanaged count is confirmed again | 1 |
| A1 | the App sends the patcher acknowledgement | 3 |
| A2 | the notice only when the check found patcher files | 2 |
| A3 | the App reopens the confirmation for `ConfirmationRequired` | 2 |
| A4 | the O6 line only with the notice | 1 |
| L1 | one item per line (", " instead) | 17 (repair, profile and list rows) |
| L2 | bullet and look-alikes escaped | 5 (three marker rows; the mutation also let U+2028 and U+0085 through) |
| L3 | line breaks escaped | 2 (LF, CRLF) |

**Verification:** `dotnet build UniversalModLauncher.sln --no-incremental`: 0 warnings, 0 errors.
`dotnet test UniversalModLauncher.sln --no-build --filter "FullyQualifiedName~Launcher.App.Tests|FullyQualifiedName~Launcher.Installers.Tests"`:
App 1,160 passed, 1 skipped (the existing `StoredBaselineDetectsADeliberatePerturbation` skip),
0 failed; Installers 536 passed, 0 failed. Focused runs while implementing: the Core profile tests
(123 passed). The full unfiltered suite is the lead's run.

**Not verified:** the notice, the O6 line and the one-per-line lists in a native window (headless
Avalonia only; no capture, no visual catalogue run); how screen readers announce the bullet lines;
a real signed v2 package (no signed catalog lists one, N2 of phase 4); the `security-reviewer`
pass of this change; `docs/DESIGN_SYSTEM.md` has no usage row for the switch notice.

## q92 amendment: notice wording, element lists, aligned paths, signer inputs

Implemented 2026-12-07 for the q89 findings (L1, L2, L3, the `--published` info finding) and the
lead's q91 decisions. Evidence level: build, automated tests, and headless Avalonia frames
(visual catalogue `.claude/visual/catalog/20261207-083303-q92-notice-polish/`). No app window,
game or game copy was started.

- **Switch notice wording (q91 decision 2).** With one patcher mod the switch shows the section 9
  sentence word for word. With more it shows the plural switch variant: "These mods include a
  preloader patcher. BepInEx runs it before the game's code loads, and it changes that code in
  memory each time the game starts. Game files on disk are not changed. Uninstalling a mod removes
  its patcher." The lead-in "These mods of the switch include a preloader patcher:" is gone
  (`ProfilePreloaderPatcherMods` removed); the mods follow the sentence as a list. With more than
  one patcher mod the O6 line ends "...may conflict with these mods."
  (`ProfileUnmanagedPatcherOneForMods`/`ManyForMods`). The install and update texts on mod details
  are unchanged, word for word.
- **Confirmed again.** "Cryostation checked the packages again..." is its own paragraph (a blank
  line) before the consequences in the plan `InfoBar`, no longer the start of the same paragraph.
- **L1, lists as elements.** `InfoBar` has an optional `Items` list rendered under the message:
  one row per item, with the bullet in its own `TextBlock` (`AppStrings.ListBulletText`) and the
  item text in another, so no item depends on line breaks or can supply a bullet. The switch
  notice's mods use it; its automation help text (`PreloaderPatcherNoticeHelp`) is the sentence and
  the escaped `Lines` list. The blocked-switch rows are now `ProfileBlockedRow` (mod line, files as
  rows with their own bullet element, "and n more" without one). Lists that must stay one string
  (plan and result messages with "In the way:", the repair texts of
  `ModIntegrityViewModel.NameFiles`, tooltips and help text) keep `AppStrings.Lines`, whose escape
  now decides per Unicode scalar value (`Rune`) with a wider look-alike set: added U+0387, U+16EB,
  U+2024, U+2218, U+25AB, U+25C9, U+25CE, U+25D8, U+25D9, U+26AA, U+26AC, U+2B1D, U+2B1E,
  U+2B55, U+2B58, U+2E30, U+2E31, U+2E33, U+A78F and U+1F784 to U+1F78B. A lone surrogate is kept
  as it is.
- **L2.** The `DuplicatePatcherElsewhere` note now advises: "Give the other copy an extension that
  does not start with "dll" (for example .old), or move it out of BepInEx\patchers." Path-free.
- **Aligned paths (q91 decision 1).** The Verify findings and the mod-details conflict list are
  `Grid.IsSharedSizeScope` and the label column has `SharedSizeGroup="PathRootLabel"`, so every
  path of one list starts at the same x. A row without a label spans the label column
  (`VerificationFindingRow.PathColumn`/`PathColumnSpan`) and starts at the left edge, also in a
  loader report that mixes unlabelled and "Preloader patcher:" rows.
- **L3, signer.** `Run` also catches `NotSupportedException` (a `--catalog` that cannot be measured,
  such as a pipe) and returns 1 without asking for the passphrase or writing anything.
- **Same file for `--published`.** `sign` and `verify` refuse a `--published` that is the
  `--catalog` file, compared by full normalized path (case-insensitive on Windows) and then by
  volume serial number and 128-bit file ID (`FILE_ID_INFO` through a read handle;
  `CatalogFileIdentity`), so a hard link, another case or a `..` spelling is caught. Exit 1 with
  "--published names the same file as --catalog, ...". A file that cannot be opened is left to
  the existing read error. The signer project now sets `AllowUnsafeBlocks` for the
  `LibraryImport` stub.

**Tests (new or changed):** `ProfilesUiTests.PreloaderPatcher` (plural sentence, mods list and help
text, "these mods" O6 line, the confirm-again paragraph, a single-mod switch with the section 9
sentence and "this mod", the rendered notice as title, sentence, then bullet and name elements,
14 new list-escape rows (look-alikes inside and outside the BMP, non-markers, a lone surrogate)
and a look-alike set test), `ProfilesUiTests` (blocked row), `PathRowAlignmentTests` (mod Verify,
mixed loader rows, mod-details conflicts; 3), `SignerInputTests` (pipe as `--catalog` for sign and
verify, four same-path spellings, hard link for sign and verify, a separate copy still re-signs;
10), `ModStatusUiTests.PreloaderPatcher` (L2 text), `StringsTests` (format rows),
`VisualCatalogProfileTests` (notice assertions).

**Negative checks** (each built with `dotnet build UniversalModLauncher.sln`, the named tests run,
the file restored and its SHA-256 compared: identical every time):

| # | Mutation | Failing tests |
|---|---|---|
| Q1 | U+2E31 removed from the marker set | 2 (its escape row, the look-alike set test) |
| Q2 | markers checked per UTF-16 unit instead of per `Rune` | 3 (U+1F784, U+1F787, U+1F78B rows) |
| Q3 | `NotSupportedException` not caught in `Run` | 2 (pipe `--catalog`, sign and verify) |
| Q4 | same-file guard never refuses | 6 (four spellings, two hard-link rows) |
| Q5 | file identity never matches (path compare only) | 2 (the hard-link rows) |
| Q6 | `SharedSizeGroup` removed (Verify rows) | 1 (mod Verify alignment) |
| Q7 | path always in column 1 (no span) | 1 (loader rows at the left edge) |

The Q4 run also failed the pipe sign test once: its check that the pipe was connected read
`IsCompleted` without waiting. The test now awaits the connection (10 s timeout) and passed
three runs in a row.

**Verification:** `dotnet build UniversalModLauncher.sln`: 0 warnings, 0 errors.
`dotnet test UniversalModLauncher.sln --no-build --filter "FullyQualifiedName~Launcher.App.Tests|FullyQualifiedName~Launcher.Installers.Tests|FullyQualifiedName~Launcher.CatalogSigner.Tests"`:
App 1,192 passed, 1 skipped (the existing baseline-perturbation skip), 0 failed; Installers 536
passed; CatalogSigner 23 passed. A first run of the same filter had 42 Installers crash-host
failures while another agent's build was rewriting test output folders; the rerun after that
build passed every test, and q92 changed no Installers code. Visual catalogue
(`CRYOSTATION_VISUAL_CATALOG=1`, label `q92-notice-polish`, filter
`VisualCatalogPatcherTests|VisualCatalogProfileTests`): 84 passed.

**Not verified:** a native window (headless frames only); how screen readers announce the
`InfoBar` list rows; the `security-reviewer` pass of the signer change; the signer on a file
system without file IDs (the path comparison then decides alone).

## Phase 4: native check N2

Run 2026-12-07 15:40-15:43 on `E:\CryostationTestGames\Skul` (snapshot `Cryostation-TestGames`
20261207-154007, 619 files equal before), isolated launcher profile, **live signed catalog revision 3**
(`https://shyukidev.github.io/cryostation-catalog/catalog.json`, signed by the owner with
`cryostation-prod-1`, verified live: signature Valid, `.umod` SHA-256 `be8d3c00…f22a`). Runner
`.claude/visual/native/Run-N2.ps1` (stages Install, Game, Lifecycle); evidence
`.claude/visual/native/n2-20261207-154011/`. Evidence level: real-game copy, launcher lifecycle (not
gameplay, not Steam multiplayer, not a clean machine).

- **Install (through the UI):** loader 5.4.23.6, then Skul 4-Player Co-op 0.2.0 from Details: Download,
  Install, confirmation shows the "Preloader patcher" notice (no unmanaged-patcher note), Confirm,
  "The mod was installed."; log shows the catalog loaded `Trust: Signed`. All 4 package files on the
  copy have the package SHA-256 (plugin `a01da5ba…`, preloader `d7cd10c9…`, LICENSE, notices). Captures
  `shots/03-confirm-760.png` (760 DIP) and `03-confirm-1280.png` (the window stopped at 1266 DIP on the
  125 % screen), both read by the lead: notice fully readable, nothing clipped.
  First attempt stopped at the script's own location guard (the details page shows the target game,
  not a path); fixed in the runner and resumed in the same profile (`-Resume`).
- **Game:** registry guard Pre exit 0, Skul.exe from the copy windowed on the PHL 346B1C, closed after
  the title screen (exit code 0), guard Post restored 5 Unity values, temporary `steam_appid.txt`
  removed. `LogOutput.log`: "BepInEx 5.4.23.6 - Skul", "Loaded 1 patcher method from
  [Skul4PlayerCoop.Preloader 0.2.0.0]", "2 patcher plugins loaded", "Patching [Assembly-CSharp] with
  [Skul4PlayerCoop.Preloader.PlayerContextPreloader]", "Rewrote 390 LevelManager.player reads ...",
  "Preloader finished", "Loading [Skul4PlayerCoop 0.2.0]", "Chainloader startup complete", 0
  error/exception lines; the title screen shows the mod's HUD "Skul4PlayerCoop 0.2.0 / Offline (Steam)".
  This also confirms E9 with the release build.
- **Lifecycle:** Verify "All files are intact" (4 files, 2 created folders); after deleting the
  patcher file Verify lists it as "Preloader patcher: patchers/skul4playercoop/Skul4PlayerCoop.Preloader.dll";
  Repair ("The mod was repaired", one change) and Verify intact with the original SHA-256; Uninstall
  of the mod removed all 4 files and `patchers\skul4playercoop`; loader uninstalled; no transaction
  folder left; no snapshot file missing; real launcher data folder unchanged in every stage.
- **Not verified:** the diagnostics export (`hasPreloaderPatcher: true`): the runner's file-dialog
  helper handles the Open dialog only and found no file-name box (ID 1148) in the Save dialog; a
  harness gap, the exporter itself is unit-tested. Leftovers after Uninstall that Cryostation does not
  own and correctly left: the mod's runtime log `BepInEx\Skul4PlayerCoop\logs\session-….log` and
  `BepInEx\config\com.skul4playercoop.runtime.cfg` (created by the mod at runtime; removed from the
  copy by the lead afterwards), plus BepInEx's own `LogOutput.log` and two cache files as after N1.
