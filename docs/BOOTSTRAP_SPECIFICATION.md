# Universal Mod Launcher --- Copilot Project Bootstrap

## Your role

Act as the lead software architect and senior .NET desktop engineer for
**Universal Mod Launcher (UML)**.

Build a public, Windows-first desktop application that lets players
discover, download, install, update, configure, uninstall, and launch
**mods published by the project owner**.

This is a mod distribution and management application, not a coding
environment, IDE, AI coding assistant, or general-purpose third-party
mod marketplace.

Work autonomously where requirements are clear. Inspect the repository
and environment before changing anything. Do not overwrite existing
work, delete user data, install global tools, publish releases, push
commits, or modify real game installations without explicit approval.

## Product vision and scope

The launcher is a polished, reliable home for the owner's mods across
multiple games and modding technologies.

The owner develops mods in separate repositories. Those repositories
produce versioned release packages. The launcher consumes published
catalog metadata and packages; it must not need access to source code or
development workspaces.

### In scope

-   Game library with automatic Steam game discovery where practical and
    manual executable/folder selection.
-   A browsable catalog of the owner's published mods.
-   Mod details, versions, supported game versions, requirements,
    dependencies, changelogs, and download size where available.
-   Downloading and cryptographic integrity verification.
-   Safe installation, update, disable/enable where supported,
    uninstall, backup, and rollback.
-   Game launching with appropriate executable, Steam launch URI, and
    configured arguments.
-   Per-game mod profiles, with a clear distinction between
    profile-aware installations and direct game-directory installations.
-   Local settings, activity/status, and useful error messages.
-   A documented package/manifest format and installer adapter
    architecture.
-   Public distribution of the launcher and public or private-by-link
    distribution of the owner's mod releases, subject to repository
    visibility and hosting constraints.

### Explicitly out of scope for the initial product

-   Coding editor or development workspace.
-   AI coding agents.
-   Third-party user-uploaded mods or an open marketplace.
-   User accounts, social features, payments, comments, ratings, or
    chat.
-   Arbitrary downloaded scripts or executable installer instructions.
-   Mandatory cloud backend, custom server, or microservice
    infrastructure.
-   Automatic modification of game files without a verified installation
    plan and backup.

Do not add out-of-scope features without proposing the reason and
obtaining approval.

## Initial technical direction

Use these as defaults, but verify current compatibility and SDK
availability before choosing exact package versions:

-   Language/runtime: C# with .NET 10 LTS.
-   Desktop UI: Avalonia UI, using MVVM.
-   Persistence: SQLite with a small repository/data-access layer.
-   HTTP: `HttpClient` via dependency injection and `IHttpClientFactory`
    where appropriate.
-   Logging: structured logging with local rolling log files and
    privacy-conscious defaults.
-   Tests: xUnit (or another well-supported .NET test framework if the
    repository already uses one).
-   Packaging: Windows installer/package suitable for public
    distribution; decide the exact technology after checking current
    options.
-   Source control: Git.

Target Windows 10/11 initially. Keep platform-specific code behind
interfaces so Linux support can be considered later. Do not claim
cross-platform support until tested.

Use stable, supported dependencies. Avoid unnecessary packages and avoid
preview APIs unless explicitly justified. Pin dependency versions
centrally where practical and document the reason for major choices.

## Architecture principles

Use a **modular monolith**, not microservices.

Keep clear boundaries:

1.  **Launcher.App**
    -   Avalonia views, view models, navigation, UI resources,
        composition root.
    -   No game-specific installation logic in views or view models.
2.  **Launcher.Core**
    -   Domain models, use cases, interfaces, validation, and
        application rules.
    -   Must not depend on Avalonia, SQLite implementation details, or
        individual game frameworks.
3.  **Launcher.Infrastructure**
    -   SQLite persistence, HTTP/catalog clients, filesystem access,
        logging, platform and Steam discovery implementations.
4.  **Launcher.Installers**
    -   Installer adapters implementing stable core contracts.
    -   Initial adapter candidates: BepInEx plugin installation,
        declarative file overlay, and a carefully constrained patcher
        adapter.
    -   Do not implement every adapter in the bootstrap phase.
5.  **Launcher.Catalog**
    -   Catalog models, schema, validation, and local development
        fixtures.
    -   Remote catalog hosting should initially be static JSON on a
        trusted HTTPS host or GitHub Pages.
    -   Mod packages can initially be hosted as GitHub Release assets.
6.  **Tests**
    -   Unit tests, installer tests using temporary directories, and
        integration tests using local fixtures.

Suggested solution layout (adjust if a better structure is justified,
and record the decision):

``` text
UniversalModLauncher/
├── UniversalModLauncher.sln
├── global.json                         # only if a suitable installed SDK is confirmed
├── Directory.Build.props
├── Directory.Packages.props            # if central package management is adopted
├── README.md
├── LICENSE                             # do not invent a license; ask owner to choose
├── SECURITY.md
├── CONTRIBUTING.md
├── .gitignore
├── docs/
│   ├── ARCHITECTURE.md
│   ├── ROADMAP.md
│   ├── MOD_FORMAT.md
│   ├── CATALOG_FORMAT.md
│   ├── INSTALLATION_SECURITY.md
│   ├── RELEASE_PROCESS.md
│   └── decisions/
├── catalog/
│   ├── catalog.schema.json
│   ├── games/
│   └── mods/
├── src/
│   ├── Launcher.App/
│   ├── Launcher.Core/
│   ├── Launcher.Infrastructure/
│   ├── Launcher.Installers/
│   └── Launcher.Catalog/
└── tests/
    ├── Launcher.Core.Tests/
    ├── Launcher.Infrastructure.Tests/
    └── Launcher.Installers.Tests/
```

Do not create empty projects or abstractions solely to make the tree
look complete. Every created project must have a clear responsibility
and compile.

## Domain concepts to establish

Define small, versioned domain models for at least:

-   Game: stable ID, display name, supported platforms, detection
    methods, launch configuration.
-   GameInstallation: game ID, installation root, executable,
    platform/source, detected or user-selected status.
-   Mod: stable ID, display name, description, publisher/owner,
    supported game IDs, current/latest versions, release metadata.
-   ModRelease: semantic version, package URL, package hash, package
    size, publication time, changelog, compatibility and dependencies.
-   ModDependency: dependency ID, version constraint, and whether it is
    bundled or separately distributed.
-   ModProfile: stable ID, game installation ID, name, enabled mod
    versions, and profile-specific settings.
-   InstallationRecord: installed release, target files, backup
    references, installer type, and status.
-   CatalogSnapshot: catalog schema version, publication metadata, and
    listed games/mods.

Use stable machine-readable IDs, not display names, as keys. Validate
semantic versions and version constraints consistently. Define
compatibility as unknown/verified/incompatible rather than silently
assuming compatibility.

## Package and catalog design

Create a documented **UMOD** package/manifest specification, initially
schema version 1.

The format must be declarative. It may describe files, destinations,
dependencies, supported game versions, installer type, and required
framework versions. It must not support arbitrary shell commands,
PowerShell scripts, DLL entrypoints, or downloaded code execution as an
installation mechanism.

Initial installer types to design for:

-   `bepinex-plugin`: install a declared plugin file into a verified
    BepInEx plugin directory.
-   `file-overlay`: copy declared files to relative destinations within
    a validated game root or managed profile directory.
-   `patcher`: future/limited support; requires a separately reviewed
    adapter, verified input files, explicit backup, and reversible patch
    plan. Do not implement unsafe generic binary patch execution.

All package paths must be relative, normalized, and validated. Reject
rooted paths, `..` traversal, alternate separators that bypass checks,
symlinks/reparse points where unsafe, duplicate/conflicting
destinations, and unexpected files where the manifest defines an
allowlist.

The catalog should be static and cacheable. Define a catalog schema with
a schema version and stable IDs. Catalog metadata is untrusted input:
validate it before use. Do not embed secrets or private tokens in the
client. Do not assume GitHub API rate limits are unlimited.

GitHub Releases can be the initial package host, but isolate the
provider behind an interface so hosting can change later. Do not
hardcode one repository into core logic.

## Security and safety requirements

Treat all remote metadata and downloaded packages as untrusted.

Mandatory principles:

-   HTTPS only for remote catalog and package sources.
-   Verify SHA-256 package hashes against trusted catalog metadata
    before extraction or installation.
-   Design for signed catalog/release metadata; document the signing and
    key-rotation approach before public release. Hashes alone do not
    authenticate a maliciously replaced catalog and package.
-   Never execute downloaded scripts or arbitrary installers.
-   Never require administrator privileges for ordinary mod
    installation.
-   Never overwrite an existing file without recording ownership and
    making a recoverable backup.
-   Never delete a file on uninstall unless the launcher can prove it
    owns that file and the file has not been changed by another
    process/mod/user.
-   Detect file conflicts and explain them to the user.
-   Stage downloads and installations in temporary directories; validate
    everything before committing changes.
-   Make installation transactional where possible. On failure, restore
    the previous state.
-   Protect against archive path traversal, zip bombs, excessive file
    counts, oversized files, malformed manifests, and
    symlink/reparse-point attacks.
-   Use safe timeouts, cancellation, bounded retries, and clear progress
    reporting.
-   Do not log authentication tokens, private URLs containing secrets,
    or unnecessary personal data.
-   Keep logs local by default. Any telemetry or crash reporting must be
    opt-in and documented.
-   Provide clear warnings before any operation that changes game files.
-   Do not distribute copyrighted game files, assets, or files the owner
    lacks permission to redistribute.

For direct game-directory installations, maintain a durable installation
journal/ownership manifest outside the game directory. Back up original
files before replacement. On uninstall, restore originals only if the
current file still matches the launcher's installed hash; otherwise stop
and ask the user.

For patch-based games, do not implement a patcher until its exact
format, provenance, validation, backup, and rollback behavior are
specified and tested.

## Profiles and game compatibility

Profiles are important, but do not promise isolation where the game/mod
loader does not support it.

Design the model so the launcher can eventually support: - Managed
per-profile mod folders and loader configurations where technically
feasible. - Direct game-folder installs for frameworks that require
them. - Multiple profiles per game. - Profile switching with explicit
explanation of what is isolated and what is shared.

For the first MVP, it is acceptable to support one active installation
per game if profile isolation would add unsafe complexity. Document the
limitation.

## User experience

The interface should be modern, restrained, dark-first, accessible, and
responsive. Avoid copying another launcher's exact visual design.

Primary navigation: - Library - Mod Catalog - Downloads - Settings

Game page: - Game artwork/icon where licensed and available. - Detected
installation and executable status. - Owner's available mods for that
game. - Installed mod versions and status. - Compatibility/dependency
information. - Install/update/uninstall actions. - Launch button and
launch status.

Mod details: - Description, version, changelog, supported game versions,
requirements, dependencies, package source, and verification status.

Downloads: - Progress, speed if available, cancellation, retry,
verification, and clear failure states.

Use accessible controls, keyboard navigation, readable contrast,
scalable layouts, and localization-ready strings. Do not make remote
artwork a dependency for core functionality.

## Game discovery and launching

Start with Steam discovery plus manual game selection.

-   Discover Steam library locations through documented/local
    configuration approaches; support multiple libraries.
-   Do not assume Steam is installed in one fixed directory.
-   Never modify a detected game automatically.
-   Let users confirm the selected game installation before
    installation.
-   Store user-selected paths safely and allow them to be changed.
-   Separate game detection from game launching.
-   Support direct executable launch first; add Steam URI launching
    where it is appropriate and tested.
-   Do not bypass DRM, anti-cheat, platform protections, or game
    restrictions.
-   Do not claim a game is supported merely because its executable was
    found.

## Development roadmap

Work in small, reviewable milestones. Do not attempt all phases in one
pass.

### Phase 0 --- Repository and environment audit

-   Inspect the current repository, existing files, Git status,
    installed .NET SDKs, and available build tools.
-   Preserve existing work.
-   Report missing prerequisites; do not install software globally
    without approval.
-   Decide whether this is a new repository or an existing one to
    extend.
-   Create an initial implementation plan and architecture decision
    records.

### Phase 1 --- Compiling foundation

-   Create the solution and projects with correct dependency direction.
-   Configure nullable reference types, implicit usings, analyzers and
    warnings appropriately.
-   Create the Avalonia application with navigation shell and
    placeholder pages.
-   Add dependency injection and structured local logging.
-   Add SQLite initialization/migrations only if needed for the first
    slice.
-   Add unit-test projects and a basic CI build/test workflow.
-   Create README and architecture docs.
-   Ensure clean build and tests.

Acceptance criteria: - App starts on a clean Windows development machine
with documented prerequisites. - Navigation between Library, Catalog,
Downloads, and Settings works. - No real game files are touched. -
`dotnet build` and `dotnet test` pass.

### Phase 2 --- Local game library

-   Add game and game-installation models.
-   Add Steam library discovery behind an interface.
-   Add manual game directory/executable selection.
-   Persist registered games.
-   Add game detail page and detection status.

Acceptance criteria: - Unit tests cover path validation and Steam
library parsing. - Discovery is read-only. - User can add/remove a
registered path without deleting game files.

### Phase 3 --- Catalog and downloads

-   Finalize catalog schema and UMOD v1 specification.
-   Add local fixture catalog first, then HTTPS remote catalog client.
-   Add mod catalog and detail pages.
-   Add download queue, cancellation, retry, staging, size limits, and
    SHA-256 verification.
-   Add tests using local HTTP fixtures; do not depend on live GitHub
    during unit tests.

Acceptance criteria: - A test package can be listed and downloaded from
a local fixture. - Invalid hash, invalid manifest, cancellation, and
network failure are handled safely. - No installation occurs yet.

### Phase 4 --- First installer adapter

-   Implement BepInEx plugin installer first.
-   Detect/validate the expected BepInEx layout.
-   Install only declared files.
-   Record ownership and original-file backups.
-   Implement safe uninstall and rollback.
-   Add integration tests against temporary directory trees.

Acceptance criteria: - Install, update, uninstall, and rollback are
tested. - Path traversal and file conflict tests pass. - No test writes
to an actual game installation.

### Phase 5 --- Launching and first end-to-end mod

-   Add configurable game launch settings.
-   Implement launch status and process tracking.
-   Add a sample/test mod package.
-   Only after all tests pass, test manually against a separately
    backed-up game installation with explicit owner approval.

Acceptance criteria: - A user can select a game, install a sample mod,
launch the game, and uninstall the mod safely. - Failures produce
actionable messages and preserve the previous state.

### Phase 6 --- Updates, dependencies, profiles

-   Add version comparison and update notifications.
-   Add dependency resolution with cycle detection and clear failure
    reporting.
-   Add profiles only to the extent supported by the loader/game.
-   Add compatibility warnings and release changelogs.

### Phase 7 --- Public beta readiness

-   Finalize catalog publishing workflow.
-   Add manifest signing and verification.
-   Add release packaging, code-signing plan, update strategy, privacy
    policy, security policy, and user documentation.
-   Test install/upgrade/uninstall on clean Windows machines.
-   Review licensing and redistribution permissions for every bundled
    dependency.
-   Publish only after explicit owner approval.

### Phase 8 --- Expansion

-   Add file-overlay installer after BepInEx is stable.
-   Evaluate a narrowly scoped patcher adapter for suitable mods.
-   Add more of the owner's games and mods.
-   Consider Linux support after platform abstraction and tests are in
    place.

## Quality gates

Before completing any milestone:

1.  Build the full solution.
2.  Run all automated tests.
3.  Add tests for bug fixes and security-sensitive behavior.
4.  Review Git diff and ensure unrelated files were not changed.
5.  Update `PROJECT_STATE.md`, `ROADMAP.md`, and relevant docs.
6.  Record decisions and known limitations.
7.  Report exactly what was implemented, what was tested, what failed,
    and what remains.

Never claim a feature is complete based only on compiling. Distinguish
implemented, tested, manually verified, and not yet verified.

## Required project documents

Create and maintain:

-   `copilot-instructions.md`: permanent repository-specific rules,
    concise and actionable.
-   `PROJECT_STATE.md`: current phase, implemented features, build/test
    status, blockers, next actions.
-   `ROADMAP.md`: milestones and acceptance criteria.
-   `docs/ARCHITECTURE.md`: component boundaries and dependency rules.
-   `docs/MOD_FORMAT.md`: UMOD specification and examples.
-   `docs/CATALOG_FORMAT.md`: catalog schema and hosting contract.
-   `docs/INSTALLATION_SECURITY.md`: threat model and safe
    installation/uninstallation rules.
-   `docs/RELEASE_PROCESS.md`: how a mod repository creates and
    publishes a launcher-compatible release.
-   `docs/decisions/`: architecture decision records for consequential
    choices.

Do not invent a product owner name, company, domain, repository URL,
license, signing identity, or mod catalog URL. Use clearly marked
placeholders and list decisions that require owner input.

## How to begin --- instructions for this first Copilot session

Do not start by implementing the entire roadmap.

1.  Audit the repository and environment. Summarize existing files, Git
    status, installed SDKs, and any constraints.
2.  Identify any conflicts between the existing repository and this
    specification. Preserve existing work.
3.  Propose the exact solution/project structure and dependency graph.
4.  Create the required initial documentation, including
    `copilot-instructions.md`, `PROJECT_STATE.md`, `ROADMAP.md`, and the
    architecture/security/package/catalog specifications.
5.  Implement **Phase 1 only**: the smallest clean, compiling desktop
    foundation with navigation placeholders, dependency injection,
    logging, and tests.
6.  Do not implement real downloads, installers, game modification,
    auto-updating, or release publishing yet.
7.  Run build and tests. Fix failures caused by your changes.
8.  Review the diff for accidental files, secrets, generated artifacts,
    and unrelated changes.
9.  Finish with a concise report:
    -   What you inspected.
    -   What files/projects you created or changed.
    -   What works.
    -   Exact build/test commands and results.
    -   Decisions requiring the owner's input.
    -   The next recommended task.

If the repository is empty, create the project in the current repository
root. If it already contains work, do not replace it; adapt the plan and
ask before destructive restructuring.

## Owner decisions to leave explicit

Do not block Phase 1 on these, but record them for later:

-   Final product name and branding.
-   License for the launcher.
-   Public GitHub organization/repository.
-   Whether the catalog is public from the first beta.
-   First mod to publish and its redistribution permissions.
-   Windows installer technology and code-signing identity.
-   Whether profiles are required for the first public beta.
-   Privacy policy and opt-in telemetry decision.
