---
name: uml-dependency-management
description: "Use for Universal Mod Launcher NuGet additions/upgrades, central package versions, lock files, dependency licenses or vulnerabilities, and mod dependency graphs, update checks and compatibility evaluation. Distinguish build dependencies from mod dependencies; avoid blanket upgrades, unnecessary packages, MCP installations, and installer wiring or Install actions, which Phase 6 does not authorize."
---

# Dependency management

Read the [shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates)
and [architecture](../../../docs/ARCHITECTURE.md). Identify whether the request
concerns a **NuGet/build dependency** or a **mod dependency** before acting.

## NuGet/build dependencies

1. Establish the missing capability and inspect existing helpers/framework APIs
   first. ZIP UMOD support alone is not a reason to add SharpCompress.
   Reference repositories are not dependencies to import.
2. Read `global.json`, `Directory.Build.props`, `Directory.Packages.props`,
   affected project files and `packages.lock.json`. Preserve central package
   management, stable pinning, nullable/analyzer/warnings-as-errors policy.
3. Check the exact proposed version's supported frameworks, transitive graph,
   package provenance, license/third-party notices and known vulnerabilities.
   Record why it is needed and the alternative rejected. A clean vulnerability
   query is time-bound evidence, not proof of safety.
4. Change only requested package versions/references. Keep Avalonia packages
   compatible and `Avalonia.BuildServices` assets excluded in every Avalonia
   project. Do not migrate test runners or SDKs as a side effect.
5. Restore only after a manifest change or an actual missing-dependency
   failure, with process-only telemetry opt-outs. Review lockfile changes,
   then verify locked-mode restore and the telemetry-import guard.
6. Run targeted tests and the build; escalate to the full solution for shared
   package changes. Review generated imports and unexpected new dependencies.
   Do not install global tools or add MCP servers without approval.

## Mod dependencies (Phase 6 evaluator)

A resolver, update evaluator, and eligibility evaluator exist in
`Launcher.Core.Mods` ([ADR 0008](../../../docs/decisions/0008-updates-dependencies-and-required-games.md)).
The Phase 6 milestone only reported and gated downloads; C3 later uses the
eligibility evaluator again at installation time. Install/Update also require
a current signed catalog, and the development fixture cannot authorize game
changes. Read [MOD_FORMAT.md](../../../docs/MOD_FORMAT.md) and
[CATALOG_FORMAT.md](../../../docs/CATALOG_FORMAT.md) before changing them.

1. Dependencies use stable IDs, version constraints, and an explicit
   bundled/separate distribution. Confirm rights for bundled dependencies.
2. The policy is fixed and tested: a depth of 8 and 32 dependencies at most, no
   backtracking, an installed version that satisfies a constraint is kept,
   otherwise the highest satisfying stable release is chosen (a prerelease only
   when nothing else satisfies), and releases marked incompatible are skipped.
   A missing mod, unsupported game, unmatched version, conflict, cycle, or
   exceeded limit is a reported problem and blocks the download. Never silently
   select "latest".
3. Unknown compatibility is never verified compatibility: it is a warning. A
   game-version constraint is unconfirmed because game versions cannot be read.
4. Catalog data is unsigned. Dependencies, compatibility, and `requiredGameIds`
   inform the user and gate the launcher's own downloads but grant no
   installation authority. Required games are checked by the launcher's own
   detector, never by a catalog-supplied ID, path, or key.
5. Keep evaluation separate from installation side effects; an architecture test
   (`ModEvaluationDoesNotDependOnInstallationOrLaunching`) enforces it. A future
   installer must evaluate the union of the catalog and manifest
   `requiredGameIds` again at install time and protect dependents and shared
   files during update and uninstall; none of that is implemented.
6. Test cycles, conflicting constraints, unavailable versions, deterministic
   results, depth and count limits, and bundled/separate handling with synthetic
   graphs and in-memory catalogs, as `Launcher.Core.Tests` does.

## Handoff

Report exact dependency/version deltas, rationale, license/security evidence,
lockfile and telemetry checks, tests run, and unresolved decisions. Do not
present installing dependencies, or any other mod installation, as implemented.
