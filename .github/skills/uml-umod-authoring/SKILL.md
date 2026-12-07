---
name: uml-umod-authoring
description: "Use when reviewing or authoring Universal Mod Launcher UMOD manifests, ZIP package layouts, declared payloads, adapter requirements, hashes, dependency declarations, or package validation fixtures. UMOD v1 and v2 are defined by catalog/umod.schema.json, catalog/umod.v2.schema.json and docs/MOD_FORMAT.md; packages are written with tools/UmodPacker. Do not invent schema fields, execute payloads, or publish a package without approval."
---

# UMOD package authoring

Read the [shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates),
[UMOD format, v1 and v2](../../../docs/MOD_FORMAT.md) and its manifest schemas
([v1](../../../catalog/umod.schema.json), [v2](../../../catalog/umod.v2.schema.json)),
[catalog v1 format](../../../docs/CATALOG_FORMAT.md), and
[release checklist](../../../docs/RELEASE_PROCESS.md).
This workflow does not grant release or install permission.

## Inputs

Require the mod ID/version, target game and compatibility evidence, intended
installer adapter, complete owned payload list, dependency/requirement facts,
and redistribution permissions. Do not invent publisher identity or rights.
The `bepinex-plugin` backend is implemented in the isolated installer project
and exposed through the Core contract in C3 (ADR 0006). It rejects packages
with mod dependencies, game-version constraints other than `*`, or
requirements other than `bepinex`. Catalog and manifest required-game lists
are both evaluated by the launcher. Install/Update require a current signed
catalog; the development fixture cannot authorize installation. Label other
adapter conclusions as provisional.

## Workflow

1. Check the current contract rather than copying Thunderstore, NuGet, or
   another manager's manifest. UMOD is a ZIP with exactly one root `umod.json`;
   explicit directory entries are rejected.
2. Use the documented `schemaVersion`, `modId`, `version`, `installer`,
   `games`, `dependencies`, and `files` structure. Use lowercase ASCII IDs,
   SemVer 2.0, and the same version-constraint semantics as the catalog.
   Do not silently add extension fields; use only the documented limits.
   Write v1 unless a file needs the v2 `root: "patchers"` (a BepInEx
   preloader DLL under `patchers/<modId>/`, at most 16; ADR 0015); a
   patchers package also declares the `bepinex` requirement.
3. Declare every payload file's source, destination, `sizeBytes`, and SHA-256.
   Treat the manifest as an allowlist: no unlisted entries, duplicate paths,
   case/normalization collisions, unsupported adapter types, or unknown fields.
4. Validate relative paths against the security contract, including Windows
   aliases, ADS, reserved names, separators, trailing dots/spaces and links.
   Check packages with the launcher's `UmodPackageInspector`; don't create a
   second, looser authoring interpretation.
5. Declare dependencies by ID/constraint/distribution (`bundled` or
   `separate`) and requirements only as documented. Verify permission for
   every bundled dependency; identify external prerequisites honestly.
6. Packages are declarative. No pre/post-install scripts, shell commands,
   fetched executables, or installation-time DLL execution. A permitted mod
   DLL payload is not permission to load it inside the installer.
7. Validate the final archive, then compute its exact published byte length
   and digest. Recompute after any change. Archive integrity is separate from
   catalog authenticity; hashes alone are not signatures.
8. Build the package with `tools/UmodPacker` (`pack --spec ... --out ...`,
   [authoring packages](../../../docs/MOD_FORMAT.md#authoring-packages)).
   It chooses v1 or v2, computes sizes and hashes, writes a deterministic
   ZIP without local paths, rejects it unless the launcher's reader and
   inspector accept it, and prints the package size and SHA-256. Do not
   hand-build release ZIPs; the Python fixture generator is for the
   unsigned development fixtures only.

## Validation and handoff

Test valid fixtures and malformed manifests, unexpected entries, wrong
hashes/sizes, duplicate root manifests, unsupported versions/adapters, and
archive-limit failures in isolated trees; the generated development fixtures
are described in `catalog/fixtures/README.md`; packer behaviour is tested in
`tests/Launcher.UmodPacker.Tests`. Do not fabricate limits or fields beyond
the v1 and v2 schemas.

Deliver a manifest review, permission/dependency inventory, validation
results and blocking decisions. Use the
[publishing skill](../uml-mod-release-publishing/SKILL.md) for a separately
authorized release; do not upload or install during authoring.
