# Architecture

## Dependency graph

Phase 6 added no project. ADR 0009 (milestone C2) adds the owner-only offline
catalog signing tool, which the launcher does not reference or ship. C3
composes the existing Phase 4 installer through Core contracts; it adds no
project and preserves the App/Infrastructure boundary. C6 adds one test-only
App crash host; no production dependency or database schema changes.

```text
Launcher.App            --> Launcher.Core, Launcher.Infrastructure
Launcher.Infrastructure --> Launcher.Core, Launcher.Catalog, Launcher.Installers
Launcher.Installers     --> Launcher.Core, Launcher.Catalog
Launcher.Catalog        --> Launcher.Core
Launcher.Core           --> (no project references)
Launcher.CatalogSigner  --> Launcher.Catalog   (tools/CatalogSigner)

Launcher.App.Tests            --> Launcher.App, Launcher.App.CrashHost (build only)
Launcher.App.CrashHost        --> Launcher.App (test only)
Launcher.Core.Tests           --> Launcher.Core
Launcher.Catalog.Tests        --> Launcher.Catalog
Launcher.Infrastructure.Tests --> Launcher.Infrastructure, Launcher.TestProbe
Launcher.Installers.Tests     --> Launcher.Installers, Launcher.Infrastructure,
                                  Launcher.Installers.CrashHost
Launcher.Installers.CrashHost --> Launcher.Installers, Launcher.Infrastructure
Launcher.TestProbe            --> (no project references)
```

`Launcher.Installers` is the isolated BepInEx plugin adapter. `Launcher.App`
has no direct reference to it or to installation infrastructure; it calls only
the Core `IModInstallationService` contract. Infrastructure composition
registers that service only when the stable installation database directory is
configured. Production uses
`%LOCALAPPDATA%\UniversalModLauncher\installations`; the adapter uses the
hidden `.cryostation` workspace at the target volume root. `InstallerIsolationTests`
check configured and unconfigured compositions, the absence of a direct
App-to-installer reference, and that development preview data does not replace
the ownership store.

C4 adds the `IBepInExLoaderService` through the same conditional Infrastructure
composition. Its loader ownership is stored in additive SQLite schema v3
tables (migrated from v2), separate from installed-mod ownership, while loader
transactions use the shared journal with a dedicated owner ID and
game-root-relative paths. Schema v3 records verified backups of safe,
pre-existing regular files at pinned loader destinations so uninstall can
restore them transactionally.
Only the pinned official Windows BepInEx 5.4.23.6 packages for the explicit
game-architecture mapping are accepted: Inscryption x86 and Skul x64.
After pin/archive validation, a loader-local bounded migration may preserve
an explicit safe legacy/current Doorstop Mono search path. It derives only
the pinned configuration entry; the journal and ownership store record its
actual generated hash/size, while retaining the original configuration for
exact restoration. Existing library directories are securely held, never
downloaded or adopted. See the installation security design for rejection
rules. This adds no contract, schema, or launching dependency.
Install and owned-only removal are available only for Inscryption and Skul;
existing external BepInEx 5 installations are used as-is and are never adopted
or removed. The App references only Core contracts, not `Launcher.Installers`.

C5's sample plugin source and build script are development-only artifacts,
outside the launcher project graph. Its unsigned fixture cannot authorize an
installation; the launcher validates and stores the package but never loads
or executes the plugin DLL.

### C6 local crash reports

`Launcher.Infrastructure.Diagnostics` owns the bounded report serializer,
local file writer and `ICrashReportStatus`, following the existing local
logging boundary. It has no network, game, catalog, installer or process-control
behavior. The file writer uses the entry assembly's numeric version/module
ID and allowlisted diagnostics rather than serializing exception objects.
The exact privacy/storage rules are in
[Privacy and observability](INSTALLATION_SECURITY.md#privacy-and-observability).

`Program` creates the writer before Avalonia initialization. App's
`CrashReportSession` wraps startup/the desktop loop and temporarily subscribes
to dispatcher, AppDomain and unobserved-task exception events. Fatal failures
save once; concurrent fatal callbacks wait for that write before allowing
runtime termination. Dispatcher exceptions are not marked handled; the outer
boundary exits nonzero. Unobserved task failures save at most once per session
without changing .NET's normal nonfatal policy. Event handlers are removed
when the session ends. The parameterless `BuildAvaloniaApp` remains available
for tooling.

The same status instance flows through `AppComposition` into Settings and the
shell warning. Status events marshal to Avalonia's UI thread and unsubscribe
on view-model disposal. There is no reporting toggle or sending action:
automatic local-only reports implement the owner's ADR 0009 decision.
An OS-native fatal notice works before Avalonia has initialized; if it cannot
be displayed, fixed, path-free text goes to stderr, never the exception.

`Launcher.App.CrashHost` exercises real startup, dispatcher, background-thread,
concurrent-fatal and unobserved-task failures in isolated processes, with no
production crash switch. Its Settings/native-notice modes use disposable
report folders and a preview library, not production composition or discovery.
It is a build-only test dependency and is not included in App publishing.

### Remove all mods and diagnostics export (2026-11-27)

Two owner-approved player features add no project and no package.

**Remove all mods.** `Launcher.Core.Installations.ManagedModRemovalService`
(contract `IManagedModRemovalService`) is orchestration only. It reads the
ownership records (`IInstalledModsSource`) and the registered installations,
then calls the existing `IModInstallationService.UninstallAsync` for every
recorded mod and `IBepInExLoaderService.UninstallAsync` for a Cryostation-managed
loader, one game after another. It has no file-system, store or installer
reference of its own, so ownership checks, the journal, rollback and recovery
are exactly those of the existing uninstall operations. It stops at the first
uninstall that does not succeed, never retries, repairs, skips or forces, and
reports the failing game and step plus what the records still list. A run
receives the plan the user confirmed and removes nothing when the records, a
game folder (each plan entry carries a keyed digest of its root path, never the
path) or a loader state no longer match it; it reads a game's records again
before the loader step, uninstalls a loader only when the confirmed entry
allowed it, lists a game with an unreadable loader state instead of dropping
it, and passes no cancellable token into an uninstall (a stop takes effect
between steps). Infrastructure registers it only with the installation
services and always gives it the SQLite ownership source, never a development
preview. App shows it on the Installed Mods page through
`RemoveAllModsViewModel` (confirmation with games and counts, progress, stop,
summary). While a run is in progress it closes the shared `GameChangeGate`
(App view-model state); `MainWindowViewModel` passes that gate to the mod
details, the installed-mod rows and the loader panel, which disable Install,
Update, Uninstall and the loader actions with the reason; `InstallerIsolationTests` check that it is absent from an
unconfigured launcher.

**Diagnostics export.** `Launcher.Infrastructure.Diagnostics.DiagnosticsExporter`
(contract `IDiagnosticsExporter`) writes one local zip. Its only inputs are the
files directly inside the log and crash-report folders whose names the launcher
itself produces, the entry assembly's version, the OS and runtime description,
and the read-only installed-mods snapshot. `DiagnosticsSourceDirectory` reads
those files through checked handles and `DiagnosticsRedactor` replaces the
paths and local names it recognises (best effort); the rules are in
[Diagnostics export](INSTALLATION_SECURITY.md#diagnostics-export). The
composition root passes the two folders and the application-data folder, which
is refused as a destination; App's Settings page asks for the
destination in view code-behind (`TopLevel.StorageProvider`, as the game-folder
pickers do) and hands the path to `SettingsScreenViewModel`. The Diagnostics
namespace still has no network, process, launching, installation, catalog or
download dependency; `LaunchingArchitectureTests.DiagnosticsCodeIsLocalFileCodeOnly`
checks that from the IL and pins its three native file functions.

### Verify files and repair (2026-11-28)

An owner-approved player feature. It adds no project and no package.

**Verify.** The Core contract `IInstallationVerificationService` returns an
`InstallationVerificationReport` (status, counts per class, the items that are
not intact with relative paths). `Launcher.Installers.BepInExInstallationVerifier`
compares the ownership records with the game folder through the existing
handle-based file-system contract and only reads.
`Launcher.Infrastructure.Installations.BepInExVerificationService` checks that
the folder is the registered folder by file identity, runs the verifier off
the UI thread, locates the workspace with
`WindowsInstallationWorkspaceProvider.LocateWorkspaceDirectory` (path
arithmetic; the provider's own method would create the folder) and logs IDs
and counts. `LaunchingArchitectureTests.VerificationCodeOnlyReadsFilesAndRecords`
walks the IL reachable from both types and pins the contract members they use.

**Repair.** (Since 2026-12-05 one batch transaction; see *Repair as one batch* below. The
paragraph describes the design of 2026-11-28.) `Launcher.Core.Installations.ModRepairService` (contract
`IModRepairService`) is orchestration only. It verifies, reads the signed
catalog, the download queue, the ownership records, the eligibility evaluator
and, immediately before the uninstall, `CheckInstallAsync`, and then calls
`IModInstallationService.UninstallAsync`
(with `ModUninstallCommand.ForRepair`, the one caller of the repair-path
exception in [ADR 0006](decisions/0006-bepinex-installer-transactions.md))
and `InstallAsync` for the installed release. It has no file-system, store or
installer reference. Infrastructure registers both services only together
with the installation services and gives the repair service the SQLite
ownership source, never a development preview. The rules are in
[Verify files and repair](INSTALLATION_SECURITY.md#verify-files-and-repair-2026-11-28).

Three Core contracts gained a member for this (security review of
2026-11-28), each with a default that fails closed for an implementation that
does not provide it: `ICatalogService.LoadedResult` (what the session has
already loaded, without a request; default: nothing),
`IModInstallationService.CheckInstallAsync` (the install's checks without any
change; default: refused) and `ISecureDirectory.OpenFileForRead` (a handle
without write or DELETE access, used by the verifier). The repair service no
longer depends on the loader service: the loader is judged by the advance
check of the installation, which reads the loader the way the install does.

**App.** `ModIntegrityViewModel` belongs to a game's `GameModsViewModel`, so
its state outlives the game overview and the installed-mod rows, which are
rebuilt on every status change. A row only starts a verification.
`VerificationReportViewModel` turns a report into display text for the mod
panel and for the loader panel (`BepInExLoaderViewModel` has its own "Verify
files"; the loader has no repair). `GameChangeGate` gained a repair state: a
repair disables the per-game actions like "Remove all mods" does and counts as
a per-game operation, so "Remove all mods" waits for it.
`InstallerIsolationTests` check that both services are absent from an
unconfigured launcher and that the App never builds the repair-only uninstall
command itself.

### Named profiles (2026-11-28)

An owner-approved player feature ([ADR 0011](decisions/0011-named-profiles.md)). It adds no
project and no package.

**Core (`Launcher.Core.Profiles`).** `ProfileRules` (name, entry and identifier rules and the
limits of decision D8), the models, and three contracts: `IModProfileStore` (profiles, switch
records, the per-game switch lock), `IInstalledReleasesSource` (the ownership records with
package hashes per registered folder; never a development preview) and `IProfileSwitchService`.
`ModProfileService` (create from the current mods, rename, save-current, delete, keep, reset)
changes no game file. `ProfileSwitchService` is orchestration only: it plans (difference,
verification of every mod it removes or changes, signed-catalog check of every release it
installs, eligibility against the target set, downloads), plans again after the downloads,
checks the whole switch with `IModInstallationService.CheckBatchAsync`, records the switch (a
one-transaction record, ADR 0013 O6), and then makes every change in **one**
`ApplyBatchAsync` (ADR 0013, phase 3): `Remove`, `Install` and `Change` entries only, never the
repair-only entry, never a single-mod install or uninstall. The game is switched or unchanged
(or recovered by the installer as a whole). It has no file-system, store, installer or loader
reference (`LaunchingArchitectureTests.ProfileSwitchIsOneBatchTransactionOfTheInstallationService`).

**Infrastructure.** `Launcher.Infrastructure.Profiles.SqliteModProfileStore` keeps
`%LOCALAPPDATA%\UniversalModLauncher\profiles\profiles.db` (schema v1, its own
`user_version`) and a `locks` folder beside it: decision D1, separate from `installations.db`
and `launcher.db`. `SqliteInstalledModsSource` also implements `IInstalledReleasesSource`.
`AddLauncherInstallations` registers the store and both services only with the installation
services.

**App.** `GameProfilesViewModel` belongs to a game's `GameModsViewModel` and is read when the
game's overview opens and whenever the installation records change. `GameChangeGate` gained a
switch state (`BeginSwitch`, `IsSwitchRunning`, `BlocksLaunch`) and a probe of the other
windows' switch locks per game (`OtherWindowSwitchProbe`, `BlocksGameActionsFor`, at most every 500 ms per game). Launch is disabled for
the game being switched through `GameLaunchViewModel.LaunchBlockedReason`, which is App
view-model state only; `LaunchingArchitectureTests.ProfilesAndLaunchingDoNotReferenceEachOther`
checks that the Launching and Profiles namespaces do not reference each other.

Launching (Phase 5, [ADR 0007](decisions/0007-direct-game-launching.md)) is
separate from installation. `LaunchingArchitectureTests` and
`LaunchingIsolationTests` scan the IL to check that:

- The `Launching` namespaces reference no Installations, Installers, Catalog,
  Downloads, or (since Phase 6) Mods types, so launching stays mod-agnostic.
- Installation code references no launching types.
- `Launcher.Installers` uses no `Process` APIs.

Mod evaluation (Phase 6, [ADR 0008](decisions/0008-updates-dependencies-and-required-games.md))
is a third independent module. `LaunchingArchitectureTests` also checks that
`Launcher.Core.Mods` and `Launcher.Infrastructure.Mods` reference no
installation, installer, or launching types.

`InstallerIsolationTests` also check that an unconfigured app registers no
installation service, that configured production composition exposes only the
Core service contract, and that the development preview never replaces the
ownership store used by installation operations.

`Launcher.TestProbe` is a harmless test executable used only by the
infrastructure launching tests.

`Launcher.App` owns Avalonia views, localized display strings, navigation view
models, and the composition root. `Launcher.Core` owns models and contracts
without Avalonia or storage dependencies: game installations; catalog models
with stable IDs, semantic versions, and version constraints; the catalog
service contract; and the download queue and its contracts; and, since
Phase 4, the installation request/result models and the installation store
and secure file-system contracts; since Phase 5, the launch profile,
path rules, run status, errors, and launch contracts (`Launcher.Core.Launching`);
and, since Phase 6, the update evaluator, dependency resolver, required-game
eligibility rules, mod assessor (which honors a preferred game only when that
game is both supported by the mod and present in the library), and the
read-only installed-mods contract (`Launcher.Core.Mods`) and the default
executable names for the launchable games (`GameExecutableDefaults`).
`Launcher.Catalog` reads and validates catalog v1 documents, UMOD v1
packages, and the development installed-state file with strict, bounded
parsers and performs no file, network, or
process I/O. `Launcher.Infrastructure` implements the Core contracts with
read-only Steam discovery, SQLite path persistence, an HTTPS-only client, the
catalog service and cache, and the package downloader, alongside structured
local logging. Its `GameLibrary` namespace also holds the required-game
detector, which treats a Steam prerequisite game (CloverPit) as present only
when Steam reports it installed, and its `Mods` namespace holds the
SQLite-backed production installed-mods source and the read-only
development-only preview source. Its `Installations` namespace composes the
Core install service with the signed catalog, completed download queue,
eligibility evaluator, registered game roots, secure workspace provider, and
ownership store. It also holds the Phase 4 `WindowsInstallationFileSystem`
(handle-based NTFS access) and `SqliteInstallationStore` (ownership and
transaction journal).
Its `Launching` namespace holds the launch planner (handle-based validation
immediately before start), the process launcher (`ArgumentList`, no shell),
the running-process probe, the elevation check, the SQLite launch-profile
repository, and `GameLaunchService` (status, duplicate checks, and exit
monitoring, without ever stopping a game).
`Launcher.Installers` holds the BepInEx 5 plugin adapter: layout and loader
checks, the planner, transactions, and recovery; see
[ADR 0006](decisions/0006-bepinex-installer-transactions.md). The test projects exercise the respective components,
including actual headless Avalonia bindings. Dependency injection composes
the production app.

### Repair note and launch through Steam (2026-11-28)

**Repair note (UML-F5a).** `Launcher.Core.Installations.IRepairRecordStore` (`RepairRecord`,
`RepairRecordRules`, `InterruptedRepair`) is the contract; `ModRepairService` writes the note
before its uninstall and removes it after its final verification. The only implementation,
`Launcher.Infrastructure.Installations.FileRepairRecordStore`, keeps one small file per game and
mod in `repairs\` beside the installation database and resolves every name through the held,
link-free folder handle of `IInstallationFileSystem`; it never touches a game folder. The App's
`ModIntegrityViewModel` reads the notes when a game overview opens and shows them through
`InterruptedRepairNoticeViewModel`; its "Verify files" is the existing read-only verification.
The repair service still has no file-system, store or installer dependency of its own
(`RepairIsOrchestrationOverTheExistingInstallAndUninstall`).

**Launch through Steam (ADR 0012).** `Launcher.Core` gains `SteamApps` (the app IDs, shared with
Steam discovery); `Launcher.Core.Launching` gains `LaunchMethod`, `SteamLaunchArgumentRules`,
`ISteamClientPlanner` and `IGameProcessWatcher`. `Launcher.Infrastructure.Launching` implements
them (`WindowsSteamClientPlanner` over the read-only `ISteamRootLocator` of
`Launcher.Infrastructure.GameLibrary`; `WindowsGameProcessWatcher` over the duplicate probe's
handle-based match) and `GameLaunchService` chooses the method from the stored profile.
Launching still references no installation, installer, catalog, download, mod or profile type.
The Steam planner checks the publisher signature of `steam.exe` through
`ISteamClientPublisherVerifier` (`WindowsSteamClientPublisherVerifier`, ADR 0012 O7), the only
new native functions of launching (`wintrust.dll`). `launcher.db` schema v3 adds the launch method. The App's
`GameChangeGate.LaunchBlockReason` disables Launch during a switch or a repair of the game and
during "Remove all mods" (view-model state only).

### Batch transaction (UML-F6 phase 1, 2026-12-05)

ADR 0013. Core (`Launcher.Core.Installations`, `BatchTransactions.cs`): `ModBatchEntryRole`,
`ModBatchLimits`, the journal and commit records (`BatchTransactionMod`, `BatchModCommit`,
`BatchCommit`), the installer request (`ModBatchRequest`, `ModBatchRequestEntry`) and the service
command (`ModBatchCommand`, `ModBatchCommandEntry`); `IInstallationStore` gains
`BatchTransactionOwnerId`, `CreateBatchTransaction` and `CommitBatch`; `IModInstallationService`
gains `ApplyBatchAsync` and `CheckBatchAsync` as refusing default members (no implementation and no
caller yet). Installers: `BepInExInstaller.ApplyBatch` / `CheckBatch`,
`InstallationPlanner.PlanBatch`, format validation in `TransactionResolver`. Infrastructure:
schema v4 of `SqliteInstallationStore`. No App change; dependency direction unchanged.

### Repair as one batch and "Recover now" (UML-F6 phase 2, 2026-12-05)

ADR 0013 phase 2. `BepInExInstallationService` (Infrastructure) implements `ApplyBatchAsync` and
`CheckBatchAsync` (one catalog result, every installing entry prepared like a single install, one
installer call). `ModRepairService` replaces its uninstall-then-install with `CheckBatchAsync` and
one `ApplyBatchAsync` of a `ModBatchCommandEntry.ForRepair` entry; it still has no file-system,
store or installer reference (`RepairIsOrchestrationOverTheBatchTransaction`). The repair-only rule
left the single-mod uninstall: `ModUninstallCommand.ForRepair` and the planner's
`releaseAbsentFiles` parameter of `PlanUninstall` are gone, so only a batch `Repair` entry reaches
it (`OnlyTheRepairPathCanAskForTheAbsentFileRule`). `IModInstallationService` gains
`CheckRecoveryAsync` (read-only, `InstallationRecoveryState`) and `RecoverAsync`, refusing by
default; `BepInExInstaller.CheckRecovery` reads the journal without recovering. The App's
`InstallationRecoveryViewModel` belongs to a game's `GameModsViewModel` (`Recovery`); the
overview shows it, and `MainWindowViewModel` passes its `LaunchBlockReason` to
`GameLaunchViewModel.LaunchBlockedReason` (view-model state only, like a switch). The repair note
gains format 2 (`RepairRecord.IsOneTransaction`). The shared outcome texts moved to
`InstallationResultTexts`, which switches over every `InstallationOutcome` including
`PlanChanged`. The App still references no installer type (`InstallerIsolationTests`).

### Launch through PCSX2 (ADR 0014 phase 1, 2026-12-06)

`Launcher.Core` gains `EmulatedGames` and `GamePlatform` (the launcher-owned table of launchable
games, their platform and allowed launch methods; `GameLaunchPolicy` is driven by it) and
`GameInstallation.DiscImagePath`; `IGameInstallationService` gains `RegisterManualDiscImage`.
`Launcher.Core.Launching` gains `LaunchMethod.Pcsx2`, the profile's `EmulatorExecutablePath`,
`StartFullscreen` and `ExitWithGame` with their rules, `DiscImagePathRules`,
`Pcsx2LaunchArguments` (the pure argument builder), `IPcsx2LaunchPlanner` and the PCSX2 and
disc image error kinds. `Launcher.Infrastructure.Launching.WindowsPcsx2LaunchPlanner` validates
`pcsx2-qt.exe` and the image by handle (reusing `WindowsGameLaunchPlanner`'s helpers), and
`GameLaunchService` routes a PS2 game to it, then to the existing duplicate probe and process
starter. `Launcher.Infrastructure.GameLibrary.GamePathValidator.ValidateDiscImage` and
`GameInstallationService` handle registration by image. `launcher.db` schema v4
(`Persistence.LauncherDatabase`) adds `manual_game_paths.disc_image_path` and rebuilds
`launch_profiles`. Launching still references no installation, installer, catalog, download,
mod or profile type, uses no new native function, and reads or writes no file content
(`LaunchingArchitectureTests`). The App only maps the new error kinds to messages and keeps
the PS2 launch panel hidden until phase 2.

### Launcher.App layout

| Folder | Responsibility |
|---|---|
| `Views/` | One view per page plus the game overview; presentation only. |
| `ViewModels/` | `MainWindowViewModel` (navigation, selected game), `GameViewModel` and its `GameLaunchViewModel` (run status, launch command, and launch options), the page view models (including the Browse Mods catalog, mod, and release view models and the Downloads queue view models), catalog display text and fallbacks, and `StatusTone`. Since Phase 6: `ModStatusModel` (the one shared answer to "may this mod be downloaded, and what is installed?", assessed off the UI thread, newest pass wins; it receives a preferred target when Browse opens from a game overview and retains the default selection in general Browse), `GameModsViewModel` (a game's installed mods and updates), `ModDetailsViewModel`, and `ModTexts` (display text for blocked reasons and update states). No Avalonia controls; the dispatcher is used only to marshal the logging-failure notification, download-queue changes, and launch-status changes to the UI thread. |
| `Library/` | Presentation game metadata and `IGameLibrarySource`; `GameLibrarySource` combines it with Core installation records. |
| `Artwork/` | Artwork slots, focal points, the license model, and the generated placeholder art; see [ARTWORK.md](ARTWORK.md). |
| `Controls/` | Reusable presentation controls: artwork, line icons, status badges, info bars, empty states, and the adaptive grid. |
| `Styles/` | Design tokens, icons, control themes, and shared styles; see [DESIGN_SYSTEM.md](DESIGN_SYSTEM.md). |
| `Resources/` | Localizable strings (`Strings.resx`) exposed through `AppStrings`. |

View models expose display state and commands. An action that does not exist
yet has no command: its button is disabled (through a view-model property such
as `GameViewModel.CanLaunch`, or fixed in the view) and carries an explanation
string as tooltip and automation help text. Nothing is a no-op that appears to
work. `IGameLibrarySource` is the presentation seam over Core's
`IGameInstallationService`. `CatalogCommandLine` reads the optional catalog
source from the command line; without one, the app runs with no catalog or
download queue. `InstalledStateCommandLine` reads the optional development-only
`--dev-installed-state` file. That preview is presentation-only; the install
service always reads its SQLite ownership store and disables install and
uninstall actions while preview data is active.

`Launcher.Core` was introduced in Phase 2 for game-installation models and a
service contract; Phase 3 added the catalog and download models and the
`Launcher.Catalog` project. Phase 4 added the isolated
`Launcher.Installers` project, initially exercised only by tests. C3 exposes
its BepInEx plugin operations through the existing Core contract, gated by
signed-catalog trust, completed-download identity, eligibility, and explicit
confirmation. Phase 5 added launching to Core and Infrastructure without a
new project. SQLite in the app stores manually selected directory registrations
and per-game launch profiles under the launcher's
local application data; Steam discovery is read-only and is not copied into
the database.

## Intended boundaries

- **Core:** stable domain models, validation, use cases, and interfaces. It must
  not depend on Avalonia, SQLite implementations, or game frameworks.
- **Infrastructure:** persistence, HTTP and file access, logging, and
  platform-specific implementations behind Core contracts.
- **Catalog:** versioned catalog and UMOD schemas, parsing, and validation
  without I/O; the models it produces live in Core. No catalog host is
  hardcoded here; the one built-in production address is a composition
  default in App (`ProductionCatalog`, ADR 0009 amendment 2026-12-06).
- **Installers:** adapters implementing Core contracts; no game-specific
  installation behavior in views or view models.
- **App:** presentation and composition only. It may reference infrastructure
  at the composition boundary; domain decisions belong in Core.

The product is a modular monolith, not a set of services. Windows is the only
initially supported platform; Avalonia and interface boundaries do not by
themselves establish Linux support.

## Domain responsibilities

Use stable machine-readable identifiers rather than display names. Game has an
ID, display name, platforms, detection methods, and launch configuration.
`GameInstallation` identifies the game, root, optional executable, source, and
whether a detected or user-selected path is available. Phase 2 does not launch
a game or claim mod compatibility from a path or Steam manifest. Phase 5
launches only a selected executable with the user's launch profile, and since
Phase 5.1 the game's usual executable when the user selected none and that
file is in the game folder; catalog launch hints are not used. Mod identifies
its publisher, games, and releases. ModRelease includes a semantic version,
package source, SHA-256, size, publication time, changelog, compatibility,
dependencies, and, since Phase 6, optional `requiredGameIds`: games that must
be installed on the PC, which only the launcher detects. ModDependency records an ID, version constraint, and
bundled/separate distribution. ModProfile relates enabled mod versions and
settings to an installation; it is not implemented, and Phase 6 offers one
active set of installed mods per game without isolation. InstallationRecord records release, owned target
files, backup references, adapter, and status. CatalogSnapshot has a schema
version, publication metadata, games, and mods.

Compatibility is **unknown**, **verified**, or **incompatible**, never
implicitly verified. A profile must explicitly distinguish managed
profile-scoped content from shared/direct game-directory changes. One active
installation per game is an acceptable first MVP limitation.

## Data and trust boundaries

The launcher's SQLite database (`launcher.db`, schema v2) stores user-selected
game paths and launch profiles under
`%LOCALAPPDATA%\UniversalModLauncher`; logs remain in their separate directory.
The database never resides in a game folder. A registration contains the
selected root and an optional user-selected executable. A launch profile
(`launch_profiles`) contains the argument list, an optional working directory,
and the multiple-instance setting; it is revalidated when read and again,
by handle, immediately before a launch. The shared `LauncherDatabase`
initializer migrates v1 in place and refuses a newer version. Steam VDF and
appmanifest files are read-only inputs, and discovered installations are not
persisted. Removing a manual registration deletes only its SQLite row. Later
phases may extend the database for settings and profiles.

The installer uses a stable SQLite database
(`%LOCALAPPDATA%\UniversalModLauncher\installations\installations.db`, with
per-target lock files in `locks\` beside it) and a separate hidden workspace
at the root of each game's volume. The workspace's `transactions\` folder
holds staging files and backups; it must be on the game's volume and must not
equal, contain, or lie inside the game root (compared by held-handle file
identities). The drive-root handle is verified to represent the actual volume
root; mapped subdirectories and query failures are rejected rather than using
an incomplete ancestor chain. Neither location is inside a game folder. Crash
recovery depends on both the workspace and database surviving. The store
marker makes a missing database fail visibly if the marker remains; if the
entire app-data store, including its marker, is removed, a later run cannot
distinguish that from a first run. The SQLite provider still opens the database
by path, but the store first holds secure handles to the workspace root and
ancestors, database, truncate journal, lock directory, and lock files. These guards prevent path
replacement and reject reparse points/hard links at the guarded boundary;
unexpected WAL/SHM sidecars fail closed. The junction-workspace, database-swap,
and file-symbolic-link tests pass. The owner accepted Phase 4 after the
Phase 4.1 remediation; see `../PROJECT_STATE.md` > *Phase 4.1 remediation*.

Phase 3 adds two launcher-owned folders under the same data root. `catalog\`
holds one subfolder per catalog URL, named by the URL's SHA-256, with the last
accepted document, its detached signature if any, and its revision, ETag,
SHA-256, and retrieval time.
`downloads\packages\` keeps verified packages as `<sha256>.umod`; unfinished
files stay in `downloads\staging\` and are removed after a failure or
cancellation and at the next start. Packages are inspected in memory.
Installation extracts only manifest-declared plugin files through the
isolated installer after the signed catalog, package identity, eligibility,
ownership and confirmation checks pass. Development fixture runs use a
separate `development\` data folder and keep the catalog cache in memory only;
they never authorize installation.

Remote catalogs, package archives, and manifest fields are untrusted; see
[installation security](INSTALLATION_SECURITY.md). A remote catalog is
authenticated by a detached ECDSA P-256 signature checked in
`Launcher.Catalog` (`CatalogSignatures`) against keys built into the launcher
(`CatalogTrustRoots`); `CatalogService` fetches it and decides the catalog's
trust ([catalog format](CATALOG_FORMAT.md#trust-and-signing)). Only a current signed
catalog grants installation authority. Development fixtures and unsigned
catalogs may be browsed and downloaded but cannot authorize game-file changes.
Required games, dependencies, and compatibility inform the user and gate the
launcher; a catalog cannot supply how a game is detected.
The development installed-state file is read only when `--dev-installed-state`
names it; it is bounded, strictly parsed, records no paths, and is always
labelled a preview.
