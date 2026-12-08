# Cryostation

Cryostation (developed as Universal Mod Launcher) is a Windows-first desktop
application for an owner-run mod distribution and management service. The code
projects keep their `Launcher.*` names and launcher data stays in
`%LOCALAPPDATA%\UniversalModLauncher`. Cryostation is released under the
[MIT License](LICENSE).

**Current scope:** Phase 6 update checks, dependencies and required games,
plus the separately authorized C3 wiring of the Phase 4 BepInEx 5 plugin
installer, on top of accepted Phase 5 direct game launching and process
status, the Phase 3 catalog and downloads, and the Phase 2 local game library.
The shell has five pages: Library, Browse Mods, Downloads,
Installed Mods, and Settings, plus an overview for each supported game.
Inscryption and Skul can be found through read-only Steam manifests; users can
also register a directory or, for those two PC games only, select an
executable. Shadow Tower Abyss uses a user-selected directory today; under
[ADR 0014](docs/decisions/0014-launch-ps2-games-through-pcsx2.md) it is
registered by its disc image (`.chd` or `.iso`) instead, once the phase 2 UI
exists. Manual
paths are unverified and saved in launcher-owned local data; Steam detections
are transient. Browse Mods reads a version 1 catalog from an HTTPS URL given
on the command line or from the local development fixtures; no catalog URL is
built in. Downloaded packages are checked for size, SHA-256, and UMOD contents
and kept in launcher-owned local data. For Inscryption and Skul, Launch Game
starts the game's executable directly: the one you selected or, when you
selected none, the game's usual executable found in its folder (`Inscryption.exe`
or `Skul.exe`). It uses per-game arguments, an
optional working folder, and a multiple-instance setting set in the overview's
launch options. The overview shows whether the game is starting, running,
exited (with its exit code), or failed. The launcher never stops or controls a
running game. Launching through Steam is an optional per-game setting
([ADR 0012](docs/decisions/0012-launch-through-steam.md)). Starting Shadow Tower
Abyss in PCSX2 ([ADR 0014](docs/decisions/0014-launch-ps2-games-through-pcsx2.md))
is implemented in the launch service only (phase 1: rules, planner, storage,
automated tests); the app cannot start it yet because its launch options panel
is phase 2. No other emulator is supported.
Browse Mods also compares each mod with what is installed, resolves its
dependencies from the catalog, and shows compatibility and changelogs. A mod
can name games that must be installed on the PC (for example, a mod that uses
CloverPit assets): Download is disabled, with the reason shown, while a
required game is not found. CloverPit is detected only when Steam reports it
installed. This is a convenience check, not copy protection. Install/Update
require a current signed catalog, a matching completed download, eligibility
for all catalog and manifest required games, a supported registered game root,
and explicit confirmation. Uninstall can work offline, but only for
unchanged, journal-owned files. The development fixture catalog never
authorizes game-file changes, and its labelled installed-state preview is
display-only and disables installation actions. The Phase 4 plugin installer
remains isolated behind the Core contract. C4 adds a separately owned, pinned
BepInEx 5.4.23.6 loader workflow for
Inscryption and Skul; loader installs and removals are journaled. Automated
tests use temporary roots. The separately authorized C7 workflow used approved
game copies, not Steam installation directories. It verified the harmless
sample's log marker and chainloader completion on both copies, then restored
all original game-file hashes through app-driven uninstall. The installer
preserves a validated existing Doorstop Mono search path without replacing
or adopting library files. The unsigned C5 fixture cannot authorize
installation; C7 used the trusted signed catalog and HTTPS sample package.
The launcher never loads the plugin DLL itself. Broader gameplay compatibility
and clean-machine behavior remain unverified.
The owner accepted Phase 4 on 2026-11-02, Phase 5 on 2026-11-04, and Phase 6
on 2026-11-05. C3, C4, C5 and C6 were accepted on 2026-11-06. **C7's technical
workflow is verified; owner acceptance is pending.** All 610 original files
are restored; nine unowned runtime files remain intentionally. Shared-profile
effects and safeguards are recorded in the
[C7 evidence](PROJECT_STATE.md#c7-skul-configuration-migration-and-restored-copies-verified-2026-11-07).
Future game-copy launches still require explicit approval. C8-C10 public beta
readiness work remains under the name Cryostation
([ADR 0009](docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md)).
See [current status and verification results](PROJECT_STATE.md#cryostation-sample-mod-workflow-and-beta-readiness).
All game artwork is original placeholder art.

## Start the launcher for manual testing

With the [development prerequisites](#development-prerequisites) installed,
double-click `Run-Launcher.cmd` in this folder, or run `.\Run-Launcher.cmd` from
a terminal. The script restores packages in locked mode, checks that Avalonia
build telemetry imports are excluded, builds the Debug configuration, and
starts the launcher. Its console window shows the build output and stays open
while the launcher runs; close the launcher window to finish. After an error,
the script waits for a key press so that you can read the output.

| Option | Effect |
| --- | --- |
| `--release` | Build and start the Release configuration instead of Debug. |
| `--no-build` | Skip restore, the telemetry check and the build; start the most recent build. |
| `--fixtures` | Start with the local development test catalog in `catalog\fixtures\development`, and a labelled preview of two sample mods as installed. Some catalog entries fail verification on purpose. |
| `--no-pause` | Do not wait for a key press after an error. |
| `--help` | Show the options. |

The telemetry opt-outs apply only to the script and the commands it starts. If
a launcher started from the same configuration is still running, the script
asks you to close it first, because the running launcher locks the build
output. Starting the launcher runs the read-only Steam discovery described
above and uses the local data described below; it does not modify game files.
Launch Game starts the selected or detected game executable; for testing without a real
game, register a harmless executable that you control.

## Development prerequisites

- Windows 10 or 11, x64, with a graphical desktop session.
- .NET 10 SDK 10.0.404 (`global.json` pins it with `rollForward: patch`, so only a
  newer 10.0.4xx patch is used when 10.0.404 itself is not installed).
- Access to NuGet.org for the initial package restore.
- Optional: Python 3, only to regenerate the placeholder art with
  `tools\placeholder-art\generate_placeholder_art.py`. The generated XAML is
  checked in, so building does not need Python.

From this directory:

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:AVALONIA_TELEMETRY_OPTOUT = "1"
dotnet restore --locked-mode
dotnet build
dotnet test
dotnet run --project src\Launcher.App\Launcher.App.csproj
```

Without a catalog option the launcher reads the built-in signed production
catalog at `https://shyukidev.github.io/cryostation-catalog/catalog.json`
(ADR 0009, amendment 2026-12-06). To browse a different catalog, append
`-- --catalog-url <HTTPS URL>` to the `dotnet run` command. Only HTTPS URLs
without credentials or a fragment are accepted.

The catalog publisher signs a catalog offline with
`dotnet run --project tools\CatalogSigner -- sign --catalog <catalog.json> --key <private-key.pem> --key-id <id> --published <downloaded published catalog.json>`
(also `keygen` and `verify`; `--published` applies the launcher's rollback
check and is omitted only for the first publication or a reset after a
launcher update that removed the old key, never to switch to the backup key
while the old key is still trusted); see `docs\CATALOG_FORMAT.md` and
`docs\RELEASE_PROCESS.md`. Mod
packages are built with
`dotnet run --project tools\UmodPacker -- pack --spec <pack-spec.json> --out <package.umod>`
(see `docs\MOD_FORMAT.md`, "Authoring packages"). The launcher
trusts the public keys `cryostation-prod-1` (signing) and `cryostation-backup-1`
(the owner's offline backup, used only when `cryostation-prod-1` is lost or
stolen). Once a launcher accepts a catalog signed with `cryostation-backup-1`,
it refuses `cryostation-prod-1` for good. A remote catalog needs a valid,
unexpired signature from a trusted key to gain installation authority;
unsigned catalogs remain browsable and downloadable only. The built-in
production address always requires a signature: an unsigned document there is
refused and never cached. The live signed catalog on GitHub Pages was loaded
by the native UI Automation checks A to A4 (`tools\uia\README.md`); the
automated test suites never contact it.

The solution uses centrally managed package versions and checked-in NuGet lock
files. No additional globally installed UI workload or template is required.
The configured CI workflow is intended to build and run tests on Windows; it
has not yet been run. A clean-machine installation and public distribution
package have not yet been verified.

The application stores manual path registrations and per-game launch options
in `%LOCALAPPDATA%\UniversalModLauncher\launcher.db` and writes structured JSON
logs under `%LOCALAPPDATA%\UniversalModLauncher\logs`. Logs roll daily and after a 1 MiB
size threshold; one complete event may take a file beyond that threshold. At
most seven log files are retained. Events contain application lifecycle,
navigation page and game IDs, catalog and download host names (not full
URLs), mod IDs and versions, and failure reasons; a validation failure can
quote a short name from the rejected catalog or package. Events do not contain
game paths, launch arguments, or working folders; launch events record only
the game ID, the outcome or error kind, and the exit code. The database stores
user-selected paths and launch options, which the UI displays on the relevant game overview.
Steam discovery and removal of a registration do not write to game folders.
The last accepted catalog is cached under
`%LOCALAPPDATA%\UniversalModLauncher\catalog`, and verified packages are kept
under `%LOCALAPPDATA%\UniversalModLauncher\downloads`. With `--fixtures`,
downloads go to `%LOCALAPPDATA%\UniversalModLauncher\development\downloads`
and the catalog cache stays in memory. The UI warns if logging is unavailable.
The application has no runtime telemetry or automatic diagnostic uploads.

### Local crash reports

Cryostation automatically attempts to save a small, path-free JSON report for
an unexpected managed failure in
`%LOCALAPPDATA%\UniversalModLauncher\crashes`. Reports contain fixed exception
categories, numeric error/code metadata, versions and a UTC timestamp, not
exception messages, raw stack traces, paths, URLs, arguments or user/machine
names. A fatal notice says whether saving succeeded; Settings shows local
reporting status. Nothing is sent, and there is no upload button.

To share a report, open that folder yourself, review the JSON, and share only
the report you choose. Do not send the database, raw logs or game data.
Storage stops at 20 entries (including incomplete files); remove old files
yourself to free space. Existing reports are never automatically overwritten
or deleted. A failure warning remains for the session; restart to recheck
availability. Native crashes, forced termination, unavailable storage and
other limits are documented in
[Privacy and observability](docs/INSTALLATION_SECURITY.md#privacy-and-observability).

Avalonia's build-service package enables anonymous **build-time** telemetry by
default. Its assets are explicitly excluded from the Avalonia projects, and CI
checks generated MSBuild imports with `tools\Assert-NoBuildTelemetry.ps1`. The
process-only environment variables above additionally opt out of Avalonia and
.NET CLI telemetry; no global environment settings are changed. See the upstream
[Avalonia telemetry description](https://github.com/AvaloniaUI/Avalonia/wiki/Telemetry).

## Project documents

- [Development resources and Copilot skills](docs/DEVELOPMENT_RESOURCES.md):
  open this repository folder in VS Code to discover the project skills.
- [Project state](PROJECT_STATE.md) and [roadmap](ROADMAP.md)
- [Owner's bootstrap specification](docs/BOOTSTRAP_SPECIFICATION.md), preserved
  byte-for-byte from the supplied attachment
- [Architecture](docs/ARCHITECTURE.md)
- [Design system](docs/DESIGN_SYSTEM.md) and [artwork](docs/ARTWORK.md)
- Decisions: [Phase 1 foundation](docs/decisions/0001-phase-one-foundation.md),
  [local logging and trust](docs/decisions/0002-local-logging-and-trust.md),
  [UI redesign](docs/decisions/0003-launcher-ui-redesign.md),
  [local game library](docs/decisions/0004-local-game-library.md),
  [catalog and downloads](docs/decisions/0005-catalog-and-downloads.md),
  [BepInEx installer transactions](docs/decisions/0006-bepinex-installer-transactions.md),
  [direct game launching](docs/decisions/0007-direct-game-launching.md),
  [updates, dependencies and required games](docs/decisions/0008-updates-dependencies-and-required-games.md),
  [Cryostation, the sample-mod workflow and beta readiness](docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md),
  [Cryostation arctic visual identity](docs/decisions/0010-cryostation-arctic-visual-identity.md)
- [UMOD package format v1](docs/MOD_FORMAT.md)
- [Catalog format v1](docs/CATALOG_FORMAT.md)
- [Installation security design](docs/INSTALLATION_SECURITY.md)
- [Release process draft](docs/RELEASE_PROCESS.md)
- [Contribution guidance](CONTRIBUTING.md) and [security reporting](SECURITY.md)

No launcher license has been selected. Do not assume permission to redistribute
the application or any mod/game content until the owner makes the applicable
licensing and redistribution decisions.
