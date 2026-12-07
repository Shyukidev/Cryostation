# UMOD package format: versions 1 and 2

UMOD v1 is implemented for package inspection and the C3 installation path,
which is automatically tested only against temporary game-root fixtures. Its
machine-readable manifest contract is
[`catalog/umod.schema.json`](../catalog/umod.schema.json) (JSON Schema
2020-12). UMOD v2 ([ADR 0015](decisions/0015-bepinex-patcher-files.md)) is v1
plus one optional per-file property, `root`, for BepInEx preloader patcher
DLLs; its contract is the sibling file
[`catalog/umod.v2.schema.json`](../catalog/umod.v2.schema.json), and the
[version 2 section](#version-2-preloader-patcher-files) below lists its rules.
Since ADR 0015 phase 1 the reader and inspector accept v2, but the installer
still refuses every package with a `patchers` file (phase 2 adds placement). The inspector, `UmodPackageInspector` in `Launcher.Catalog`, is
authoritative: it also enforces the uniqueness, collision, size, archive, and
hash rules below. It streams every entry to check it and writes nothing to
disk during inspection. Packages are stored in launcher-owned data after
download. The separately authorized C3 milestone wires the BepInEx 5
`bepinex-plugin` backend through the Core installation contract; install/update
require a current signed catalog and explicit confirmation. Development
fixtures do not authorize installation. See
[adapter semantics](#adapter-semantics) and the
[installation security design](INSTALLATION_SECURITY.md).

## Container and manifest

A UMOD is a ZIP archive with exactly one `umod.json` at its root and the files
declared by that manifest. Explicit directory entries are rejected. It is
declarative: no shell commands, PowerShell,
downloaded executables, DLL entrypoints, or arbitrary scripts are run as an
installation mechanism. A plugin DLL is package content to be installed; it is
never executed by the launcher during installation.

Illustrative manifest (hashes are placeholders, not valid content hashes):

```json
{
  "schemaVersion": 1,
  "modId": "example-mod",
  "version": "1.0.0",
  "installer": { "type": "bepinex-plugin" },
  "games": [{ "gameId": "example-game", "versionConstraint": "*" }],
  "dependencies": [],
  "files": [
    {
      "source": "content/Example.dll",
      "destination": "Example/Example.dll",
      "sizeBytes": 1234,
      "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
    }
  ]
}
```

## Manifest rules

| Field | Rules |
|---|---|
| `schemaVersion` | `1` or `2`; other versions are rejected. Version 2 differs only by the optional file `root`. |
| `modId` | Stable ID. With `version`, it must match the catalog release that the package was downloaded for. |
| `version` | SemVer 2.0.0. |
| `installer` | `{ "type": "bepinex-plugin" }` or `{ "type": "file-overlay", "root": "game-root" }` (or `"managed-profile"`). `patcher` is reserved and rejected. |
| `games` | 1 to 64 `{ "gameId", "versionConstraint" }` entries with unique game IDs. |
| `dependencies` | At most 64 `{ "modId", "versionConstraint", "distribution" }` entries with unique mod IDs, never the mod itself. `distribution` is `bundled` or `separate`; bundling does not bypass ownership, compatibility, or redistribution checks. |
| `requirements` | Optional; at most 32 `{ "id", "versionConstraint" }` framework or loader requirements, such as BepInEx, with unique IDs. They are declarative constraints, never installation steps. |
| `requiredGameIds` | Optional, default none; at most 8 unique stable IDs of games that must be installed on this PC, including the target game when it is needed. The launcher alone detects games: the manifest supplies no path, app ID, or other detection input, and an ID the launcher cannot detect counts as missing. It confirms installation, not ownership. The download gate can read only the [catalog release](CATALOG_FORMAT.md#required-games) list, so a consumer that also has the manifest must require every game in either list. |
| `files` | 1 to 2,047 `{ "source", "destination", "sizeBytes", "sha256" }` entries. `source` is the archive entry name and is never `umod.json`, ignoring case. `destination` is relative to the root that the adapter allows. `sizeBytes` is the exact uncompressed size, at most 256 MiB, and `sha256` is 64 lowercase hexadecimal characters. Sources and destinations are each unique, ignoring case, and the declared sizes total at most 1 GiB. Version 2 only: an optional `root` (see [version 2](#version-2-preloader-patcher-files)); destinations are then unique, ignoring case, within each root. |

Stable IDs match `^[a-z0-9]+(?:-[a-z0-9]+)*$`, have at most 64 characters, and
are never display names. Versions use SemVer 2.0.0 with at most 128
characters, and numeric parts must fit a signed 64-bit integer. A version
constraint is `*`, an exact version, or one or two comparators separated by a
single space, with at most one lower bound (`>=` or `>`) and one upper bound
(`<=` or `<`). Build metadata is not allowed in a constraint, and the range
must be satisfiable. Unsupported syntax is rejected rather than guessed.

The manifest is UTF-8 JSON of at most 1 MiB with nesting depth at most 16.
Comments, trailing commas, duplicate or unknown properties, and loosely typed
values are rejected. The manifest is an allowlist: the archive must contain
exactly `umod.json` and the declared sources. Any extension requires a new
schema version; the one exception is the optional `requiredGameIds`, which
[ADR 0008](decisions/0008-updates-dependencies-and-required-games.md) added to
v1 before any catalog or package had been published. The per-file `root` is
such an extension and therefore exists only in version 2 (ADR 0015, O1).

## Version 2: preloader patcher files

Version 2 adds one optional property to each `files[]` entry: `root`, either
`"plugins"` (the default when it is absent; `BepInEx\plugins`) or
`"patchers"` (`BepInEx\patchers`). `destination` stays relative to that
root. Nothing else changes. Authoring rule: a package without a `patchers`
file is written as v1, so older launchers can install it; a v2 manifest
without a `patchers` file is valid but discouraged. Older launchers reject
`schemaVersion: 2` (and the unknown `root`) at inspection, before any
installation step, so a v2 package is never misplaced below
`BepInEx\plugins`.

The reader (authoritative) enforces, and any violation rejects the package:

- `root` is allowed only with `installer.type = "bepinex-plugin"`; with
  `file-overlay` it is rejected, even as `"plugins"`. In a v1 manifest `root`
  is an unsupported property, as before.
- A `patchers` destination follows every package path rule below, has at
  least two components, and its first component equals the manifest's
  `modId` exactly (ordinal, so the only possible location is
  `BepInEx\patchers\<modId>\...` and no package can write into another
  mod's folder or directly into `patchers`).
- Its last component ends in `.dll` (ASCII case-insensitive): BepInEx scans
  only `*.dll` there. Notices, licences and configuration go below the
  `plugins` root. A helper DLL next to the patcher is allowed.
- At most 16 files per package use the `patchers` root; the package limits
  of 2,047 files, 256 MiB per file and 1 GiB in total still apply.
- Destinations are unique, ignoring case, within a root; the same text under
  `plugins` and under `patchers` names two different files.

`catalog/umod.v2.schema.json` expresses the root values, the two-component
shape and the `.dll` ending. The `modId` folder, the 16-file bound, the
uniqueness per root and the `file-overlay` rule are reader-only, as its
description states. A preloader patcher is a placed file like a plugin DLL:
the launcher never loads or runs it. It is unrelated to the reserved
`patcher` installer type below.

## Adapter semantics

These are requirements for the installer adapters of Phase 4 and later. The
`bepinex-plugin` adapter is implemented in the isolated
`Launcher.Installers` project ([ADR 0006](decisions/0006-bepinex-installer-transactions.md))
and is composed in production only through the Core
`IModInstallationService` contract (C3). Its supported game roots are
Inscryption and Skul. The installer does not install the BepInEx loader; that
is a separate, journaled C4 operation. The C5 sample plugin is included only
in the unsigned local development fixture; it is not installed or loaded by
the launcher.

- `bepinex-plugin`: resolve destinations only under a previously verified
  BepInEx plugin directory (`BepInEx\plugins`) and, for v2 files with
  `root: "patchers"`, under `BepInEx\patchers\<modId>` (ADR 0015). Do not
  download or install BepInEx implicitly; loader installation remains a
  separate operation.
  The Phase 4 backend supports the `inscryption` and `skul` games with a
  BepInEx 5 loader on Windows Unity Mono only, and fails closed: it rejects
  packages that declare mod dependencies, a game version constraint other
  than `*`, or a requirement other than `bepinex`, and checks a `bepinex`
  requirement against the installed loader's version. The union of catalog
  and manifest `requiredGameIds` is checked by the launcher detector, so a
  mod that uses CloverPit assets requires CloverPit to be present through
  Steam as well as Inscryption. This confirms presence, not ownership, and is
  a convenience gate rather than copy protection.
- `file-overlay`: a future adapter may choose an explicitly validated game root
  or managed profile root and copy declared files only, as selected by its
  `root` field: `game-root` or `managed-profile`.
- `patcher`: reserved for a future, separately reviewed adapter with exact
  patch format and provenance, verified inputs, explicit backup, a reversible
  plan, and dedicated tests. No generic patch execution is allowed. It is
  rejected in v1 and v2 and is not the same thing as a BepInEx preloader
  patcher file (`root: "patchers"`), which is only placed.
- `bepinex-plugin` with v2 `patchers` files (ADR 0015 phases 2 and 3): the
  installer places them under `BepInEx\patchers\<modId>\` through the same
  held, link-checked handles, journal and rollback as plugin files, and
  uninstall removes them. It creates and records `patchers` and
  `patchers\<modId>` when they are missing and refuses an existing
  `patchers\<modId>` folder it did not record (`UnmanagedPatcherFolder`). It
  refuses a package whose patcher DLL has the same name as a file elsewhere
  under `patchers` (`DuplicatePatcherElsewhere`), because BepInEx would load
  both; other unmanaged files there are counted, not blocking. A package with
  a `patchers` file needs BepInEx 5.4.21 or newer, whatever its declared
  requirement ("This mod needs BepInEx 5.4.21 or newer for its preloader
  patcher."). Install and update show a confirmation notice for such a package
  ("This mod includes a preloader patcher. BepInEx runs it before the game's
  code loads, and it changes that code in memory each time the game starts.
  Game files on disk are not changed. Uninstalling the mod removes it."),
  with the count of unmanaged patcher files when there are any. The
  `security-reviewer` passes of phases 2 and 3 are still open (see ADR 0015).

## Path and archive requirements

A package path (a file's `source` or `destination`, or a catalog's direct
launch executable) is relative and uses forward slashes. It has 1 to 240
printable ASCII characters in 1 to 16 non-empty components of at most 128
characters each. It must not contain backslashes, colons, double quotes, or
`< > | ? *`; `.` or `..` components; a component with a leading space or a
trailing dot or space; a reserved Windows device name, even with an
extension; or `~` followed by a digit, which can alias a Windows 8.3 short
name. These rules exclude absolute, drive-qualified, UNC, and traversal paths
and alternate data streams.

The inspector enforces these archive limits and rules:

- The package is at most 256 MiB, with at most 2,048 entries. ZIP64,
  multi-volume, and encrypted packages are rejected, and the ZIP central
  directory is checked before any entry is read.
- Entry names are unique, ignoring case, and must be safe package paths.
  Directory entries, links, and other special entry types are rejected.
- Each entry is at most 256 MiB uncompressed, and the whole package at most
  1 GiB. An entry of 1 MiB or more may not exceed a 100:1 compression ratio.
- Every declared file must be present. The actual streamed bytes, not only the
  ZIP headers, must match the declared size and SHA-256.

The downloader verifies a package's exact size and SHA-256 against the catalog
release before inspection and keeps it only if inspection passes; see
[installation security](INSTALLATION_SECURITY.md). Catalog v1 is unsigned, so
this verification is not authentication and does not authorize installation.

An installer must additionally reject unsafe symlinks or reparse points and
collisions under the target filesystem's case and normalization rules, and
recheck containment and reparse points at commit time to limit
time-of-check/time-of-use attacks. The Phase 4 backend rejects links and
reparse points through held handles and relies on NTFS case-insensitive lookup
for collisions (package paths are ASCII); it does not detect per-directory
case sensitivity. See [installation security](INSTALLATION_SECURITY.md).

## Authoring packages

`tools/UmodPacker` (`cryostation-umod-packer`) is the production packer for
`bepinex-plugin` packages. It is an offline console tool for mod publishers:
it signs, uploads and publishes nothing, and it is not part of the launcher.
`tools/fixtures/generate_development_catalog.py` stays the generator for the
unsigned development fixtures only. From the repository root:

```powershell
dotnet run --project tools\UmodPacker -- pack --spec <pack-spec.json> --out <package.umod> [--force] [--allow-outside-inputs]
```

The packer runs on Windows only.

The pack spec is strict JSON (no comments, trailing commas, duplicate or
unknown properties; at most 1 MiB). `modId`, `version`, `games`,
`dependencies`, `requirements` and `requiredGameIds` have the manifest's
shape and are copied into `umod.json` as written; `dependencies`,
`requirements` and `requiredGameIds` are optional. There is no
`schemaVersion` and no `installer`: the packer chooses the version and
always writes `bepinex-plugin`, the only adapter the launcher implements.
Each `files[]` entry is `{ "path", "root", "destination" }`: `path` is the
local input file (relative paths are resolved against the spec's folder),
`root` is `plugins` (default) or `patchers`, and `destination` is relative to
that root.

Input files must lie inside the spec's folder, both after the path is fully
normalized and after every link and junction is resolved to its final
target. `--allow-outside-inputs` lifts only that rule. These are always
refused: UNC and network paths, device paths (`\\.\`, `\\?\`, `\??\`),
drive-relative paths (`C:file.dll`), any colon beyond the drive letter (an
alternate data stream such as `file.dll:hidden`), files on a drive that is not
a local fixed or removable drive (a mapped network drive; since q100 also an
optical or RAM drive, whose letters do not stand for a volume device either),
files on a drive letter that does not stand
for a volume device (a `subst` or DefineDosDevice drive, which QueryDosDevice
shows as `\??\X:\folder` instead of `\Device\HarddiskVolumeN`; such a drive
would be followed without being walked), and anything that is not a file on a
disk.

No link is followed before it is checked, so no link can reach a network
share either, and no name is resolved twice: the packer opens each path
component on the way to an input (below the spec's folder, starting from the
folder's own handle; from the drive root for an input outside it) relative to
the handle of the folder before it (NtCreateFile with a root directory),
without following it, and reads its reparse tag; the input itself is opened
the same way, relative to its folder's handle. A symbolic link is always
refused, with or without `--allow-outside-inputs`, because following one to a
UNC target would already connect to the share (and offer the user's Windows
credentials to it); copy the file or use a junction instead. A junction or
volume mount point is followed by reading its target once and walking that
target from its root, at most 31 junctions per input; the walk then continues
below the target's handle, so retargeting the junction afterwards
(FSCTL_SET_REPARSE_POINT) changes nothing. The target must be a plain local
drive or volume path (`\??\X:\...` or `\??\Volume{GUID}\...`) that Windows
would not normalize, because the kernel follows the raw name: a target with
`/`, a NUL, an empty, `.` or `..` component, or a component ending in a dot or
a space is refused, as is a drive target that `Path.GetFullPath` would change.
The drive or volume must stand for a volume device, and the root that opens
must be that device's root. The input's final target is then held to the
folder rule above. Any other name-surrogate link is refused. Other reparse
points (cloud placeholders, deduplication) name no other location; such an
input is opened a second time through its first handle (NtCreateFile with
that handle as the root directory and an empty name, as ReOpenFile does), so
no name is resolved again and the reparse point is handled by its file system
filter; that handle must be the same file with the same reparse tag. If the
reparse point is swapped for a symbolic link between the two opens, Windows
cannot reparse the empty relative name, the second open fails and the input
is refused as changed, so the link is never followed (q100). The reopen is
tested with a reparse tag that no filter handles; a real OneDrive placeholder
or deduplicated file has not been packed yet. The walked components stay open
without delete sharing until the input is open.

A drive counts as local by its drive type and its volume device only, so a
user-mode file system in disk mode (WinFsp or Dokan, as used by `rclone mount`
or sshfs-win) appears as a local volume even when a remote store backs it.
Such drives are out of scope: the packer neither detects nor refuses them, so
do not keep inputs or the output on one.

Before packing, the packer prints each entry with its
resolved input path (relative to the spec's folder when it is inside it). A
hard link inside the folder to a file elsewhere is not detected; keep the
spec's folder to files you control.

```json
{
  "modId": "example-mod",
  "version": "1.0.0",
  "games": [{ "gameId": "skul", "versionConstraint": "*" }],
  "requirements": [{ "id": "bepinex", "versionConstraint": ">=5.4.21 <6.0.0" }],
  "files": [
    { "path": "bin/ExampleMod.dll", "destination": "ExampleMod/ExampleMod.dll" },
    { "path": "LICENSE", "destination": "ExampleMod/LICENSE" },
    { "path": "bin/ExampleMod.Preloader.dll", "root": "patchers", "destination": "example-mod/ExampleMod.Preloader.dll" }
  ]
}
```

What the packer does:

- It writes `schemaVersion: 2` only when a file uses the `patchers` root and
  `schemaVersion: 1` otherwise (the authoring rule above). A plugins file
  never gets a `root` property. A package with a `patchers` file must declare
  the `bepinex` requirement; the Skul preloader uses `>=5.4.21 <6.0.0`.
- Entry names are `plugins/<destination>` or `patchers/<destination>`. No
  local path is ever written into the package.
- `sizeBytes` and `sha256` are computed from the input files. Before any input
  byte is read, the generated manifest goes through the launcher's own
  `UmodManifestReader`, so every manifest rule (IDs, constraints, package
  paths, the `patchers` rules of version 2, uniqueness, limits) is the
  launcher's, not a second interpretation. Inputs above the per-file limit or,
  together, above the 256 MiB package limit are refused before they are read.
- The ZIP is reproducible: `umod.json` first, then the files ordered by entry
  name (ordinal), all stored without compression (so the 100:1 ratio cap can
  never trigger and the bytes do not depend on a zlib version), the fixed
  timestamp 1980-01-01 00:00:00, no directory entries and no file attributes.
  Packing the same inputs twice on the same OS with the same .NET version
  gives the same SHA-256, whatever the order of the spec's files. The header
  fields come from .NET's `System.IO.Compression`, and its "version made by"
  names the OS it runs on, so another OS or .NET version may give different
  bytes; `global.json` pins the SDK. `tests/Launcher.UmodPacker.Tests` pins the
  Windows headers of a tiny package.
- Each input is opened once with a handle that lets no one else write it,
  and every byte is measured, hashed and copied through that handle. An input
  file that changes while it is packed is refused.
- It writes the package to a `.partial` file whose name starts with a dot,
  next to the output, through one handle that shares nothing (no other handle
  can read, write, rename or delete it). Through that handle it hashes the
  written bytes, checks them with the launcher's `UmodPackageInspector` (the
  same code and limits the launcher uses after a download), hashes them again
  (a difference fails the pack) and renames the file into place. A refused
  package is deleted; an existing output stays untouched. After the move it
  re-reads the output and requires the same SHA-256; if that fails, the error
  says that the file was moved but must not be published, and no digest is
  printed.
- The output path must be on a local drive: UNC, device (`\\?\`, `\\.\`) and
  alternate-data-stream output paths, and paths on a drive that is not local,
  are refused from the text and drive type before anything is opened or
  created. Every component of the output path, including an existing output
  file, is then walked like an input's before any link is followed: a
  symbolic link is refused, a junction is followed only after its plain local
  target passed the walk, and a `subst` or DefineDosDevice drive letter is
  refused. Unlike the inputs, the output is then checked, created and renamed
  by its path name: a junction on the output path that is retargeted after the
  walk is not detected (q99, residual; retargeting needs write access to a
  junction on the output path, which the publisher chooses). The output must end in `.umod`, its folder must exist, and an existing file
  is replaced only with `--force`. It refuses an output folder inside a game
  folder (an ancestor with `BepInEx` or `UnityPlayer.dll`, or a `steamapps`
  folder) or inside a Git repository other than this one. Those rules are
  checked on the folder as given and on its final target (links and
  junctions resolved). An existing output that is one of the inputs is
  refused by file identity (volume serial number and file ID), also when it
  is reached by another path, a junction or a hard link.
- It prints the schema version, file count, the final package size and its
  SHA-256 for the catalog release (see [release process](RELEASE_PROCESS.md)).

Stored entries make a package larger than a compressed ZIP; that is the
trade-off for byte-for-byte reproducible packages. Tests:
`tests/Launcher.UmodPacker.Tests` (temporary folders and synthetic DLL-named
files only).
