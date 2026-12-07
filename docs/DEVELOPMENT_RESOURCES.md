# Development resources and Copilot skills

Evaluated and integration approved: 2026-11-01.
The skills/reference integration itself was documentation-only. Phase 1 is complete by owner acceptance and the current UI is the approved
visual baseline. Phases 2 to 6 were separately authorized. ADR 0009 later
authorized the Cryostation C0-C10 track. C3 and C4 were accepted on 2026-11-06;
C5 and C6 are accepted. C7 is underway; the approved Inscryption and Skul
copies are hash-verified. See `PROJECT_STATE.md` for the read-only Steam
preflight and approval gates before game copies and each launch. The unsigned
fixture cannot authorize installation. The owner's sample-only GitHub Pages
catalog is live and verified with the embedded publisher key. The isolated
profile registers only the Inscryption test copy. After the approved backup
remediation, Cryostation installed the pinned BepInEx loader and sample UMOD
on Inscryption; package, installed-plugin, retained-backup and file-inventory
hashes were verified. Skul remains unchanged. One separately approved launch
attempt exited with code 0 shortly after start. A subsequent read-only process
check found the Steam-installed game running rather than the test copy; the
user later confirmed it was closed, and a read-only process check found no
Inscryption process. No copy process or game-root BepInEx log was present, so
the sample message was not verified. Whether the Steam game or its profile
wrote files is unknown. After fresh approval, `steam_appid.txt` with App ID
`1092790` was added to the test copy and launched once through Cryostation.
The test-copy process remained running after about 35 seconds; the BepInEx log
was absent, and no Steam-install process was observed. The user later
confirmed the test-copy process was closed; the diagnostic file was removed.
Rehashing found the expected 20 loader/plugin additions and one changed file,
with zero missing files or reparse points. Steam/profile writes remain
unknown. Whether Inscryption uses the documented Steamworks restart API is
unverified. Browse Mods action
buttons were visible on the primary display; the earlier second-monitor
clipping was not reproduced, and headless bounds tests pass at 1280, 900, and
760 px. A first launch that overrode only `LOCALAPPDATA` used the standard
Windows profile; C7 must set both `USERPROFILE` and `LOCALAPPDATA` for
isolation. Never bypass catalog signature checks.

## Supported format and discovery

[GitHub's Agent Skills guide](https://docs.github.com/en/copilot/how-tos/copilot-on-github/customize-copilot/customize-cloud-agent/add-skills)
explicitly supports agent mode in VS Code as well as other Copilot hosts.
[VS Code's skill documentation](https://code.visualstudio.com/docs/agent-customization/agent-skills)
documents discovery and manual verification.

Each project skill lives in `.github/skills/<name>/SKILL.md`, with YAML
`name` and `description`, followed by Markdown instructions:

- Lowercase alphanumeric/hyphen name, matching its directory, <= 64 characters.
- Description identifies what the skill does and when to load it, <= 1024
  characters.
- Relative Markdown links load supporting resources on demand.
- No custom tool API, plugin manifest, background agent, hook, or MCP server
  is needed. The original project skills use only the two required fields.
  Upstream skills additionally retain their `license` field.

**Open this repository folder (`UniversalModLauncher`) in VS Code**, rather
than only its parent multi-project directory. Project customizations in a
nested independent repository must not be assumed to load from the parent.
Do not solve that by copying these skills into global/user locations.

The development machine reports VS Code 1.144.0. In a fresh Copilot Agent
chat, open the Agent Customizations editor / Skills and check the `/` menu.
Invoke a skill explicitly, then separately test automatic selection with a
matching prompt. Availability does not guarantee invocation. If absent, check
workspace trust, the selected harness, supported skill locations, and its
diagnostics before changing settings. No user/workspace settings were changed.
Current VS Code documentation deprecates `chat.agentSkillsLocations` for Local
sessions and says Copilot harness sessions do not read it; this integration
does not depend on that setting.

## Installed skill inventory

### Official .NET documentation skills

Only the selected document files were downloaded; no repository was cloned
and no plugin or executable was installed.

| Skill | Why selected | Safe verification prompt |
|---|---|---|
| [platform-detection](../.github/skills/platform-detection/SKILL.md) | Distinguishes test framework, executed platform and CLI mode; avoids treating .NET 10 or xUnit v3 alone as native MTP | "Identify this repository's test framework, platform and dotnet test command mode; do not modify files." |
| [assertion-quality](../.github/skills/assertion-quality/SKILL.md) | Reviews observable assertions and false confidence without adding test tooling | "Review assertion depth in NavigationTests.cs, read-only; identify concrete missed behavior, not arbitrary assertion-count targets." |

Source: [dotnet/skills at 95e7d0c](https://github.com/dotnet/skills/tree/95e7d0cb7994d47b5789baa68e13f7a2f348b956).
The files are unmodified. [UPSTREAM.json](../.github/skills/UPSTREAM.json)
records source paths, full commit and SHA-256 per file; the full upstream
[MIT copyright/license notice](../.github/skills/LICENSE.dotnet-skills.txt)
applies to these imported documents, not to the entire launcher.
`platform-detection/references/command-mode.md` is included.

`assertion-quality` has an optional `test-analysis-extensions` reference
catalog. It is not installed; upstream explicitly permits using the pinned
framework and its built-in rules while reporting that limitation. Do not
search plugin installation directories or install an entire bundle to make
that optional reference appear. Other specialist names in upstream text are
recommendations, not guarantees that those skills are installed.

### Original project skills

These are local workflows, not copied external application implementations.
They link to authoritative contracts rather than maintaining competing schemas
or replacing the always-on repository instructions.

| Skill | Responsibility | Safe verification prompt |
|---|---|---|
| [uml-avalonia-mvvm](../.github/skills/uml-avalonia-mvvm/SKILL.md) | Bindings, commands, DI, navigation, controls and headless tests | "Trace Library activation through the current MVVM shell without changing it." |
| [uml-ui-ux-baseline](../.github/skills/uml-ui-ux-baseline/SKILL.md) | Required workflow for preserving the approved visual language | "Describe the approved typography, button variants and compact-sidebar rules; do not redesign." |
| [uml-safe-mod-lifecycle](../.github/skills/uml-safe-mod-lifecycle/SKILL.md) | Future staged install/update/uninstall with ownership and recovery | "Review the future uninstall safety gates; do not implement or touch game files." |
| [uml-umod-authoring](../.github/skills/uml-umod-authoring/SKILL.md) | UMOD v1 package/manifest review and permissions | "List blockers to authoring a publishable UMOD v1 package; do not create an archive." |
| [uml-game-detection-launching](../.github/skills/uml-game-detection-launching/SKILL.md) | Read-only discovery, default-executable detection, required-game detection and the separate direct-launch rules | "Describe fixture tests for Steam discovery and the launch validation rules; no implementation." |
| [uml-dependency-management](../.github/skills/uml-dependency-management/SKILL.md) | NuGet/lockfiles/licenses, and the implemented read-only mod dependency, update and compatibility evaluation | "Explain the current central-version and telemetry safeguards without upgrading packages." |
| [uml-mod-release-publishing](../.github/skills/uml-mod-release-publishing/SKILL.md) | Release readiness, signed metadata and explicit publication approval | "List release blockers; do not create a tag, upload, publish or access credentials." |
| [uml-installer-security-testing](../.github/skills/uml-installer-security-testing/SKILL.md) | Adversarial fixture matrix, containment, failure recovery and assertion evidence | "Draft isolated archive/rollback test cases; no code or real game operations." |

The application has read-only Steam detection and persisted manual path
registration (Phase 2), catalog reading, UMOD inspection and verified
downloads (Phase 3), the isolated BepInEx 5 plugin installer (Phase 4), direct
game launching with process status (Phase 5 and 5.1), and update, dependency,
compatibility and required-game reporting (Phase 6). C3 composes the
installer through the Core service contract and exposes signed-catalog-gated
Install/Update plus ownership-safe offline Uninstall actions. C3 was accepted
on 2026-11-06. C4 adds the separately journaled pinned BepInEx 5 loader for
Inscryption and Skul; it was verified only against temporary roots and accepted
by the owner on 2026-11-06. C5 adds a harmless log-line plugin as an unsigned
local UMOD fixture for those games; compatibility is not verified until the
separately approved C7 game-copy workflow. There is no publishing tool.
Creating a workflow is not implementing or authorizing a future feature.

### Official skills evaluated but not installed

The [official inventory](https://github.com/dotnet/skills/blob/95e7d0cb7994d47b5789baa68e13f7a2f348b956/README.md)
contains portable skills and host-specific plugin components. A portable
`SKILL.md` does not mean every sibling agent, LSP integration or MCP is needed.

| Candidate/family | Decision |
|---|---|
| `run-tests`, `analyzing-dotnet-performance` | Already available as plugin skills in the audited session; do not duplicate names/content locally. Repository test commands below still work without those plugins. |
| `filter-syntax` | Upstream marks it reference-only, hidden and non-auto-invocable. Not a standalone addition; current VSTest filters are documented below. |
| `msbuild-antipatterns`, `directory-build-organization` | Relevant for a future build-focused task, but no current build restructuring need; defer the larger reference set. |
| `csharp-expert` | Current upstream is primarily a specialist/plugin router, not a missing C# style guide; avoid unnecessary plugin installation/routing. |
| `convert-to-cpm` | Already centrally managed; no conversion needed. |
| Test migrations, framework upgrades, AOT | No requested migration; retain .NET 10, xUnit v3 and the current runner. |
| ASP.NET Core, EF Core, Blazor, MAUI, WinForms, .NET 11 | Wrong stack or unapproved framework/version; do not transplant their UI or architecture. |
| Diagnostic collection, SDK/template setup | May require tools, artifacts or installation not needed for this task; assess on demand with privacy/approval gates. |

## Shared workflow gates

Every project skill begins here and reads only its relevant contracts:

1. Follow [repository instructions](../.github/copilot-instructions.md),
   [project state](../PROJECT_STATE.md), [roadmap](../ROADMAP.md), and the
   [primary bootstrap specification](BOOTSTRAP_SPECIFICATION.md).
   Phase 1 completion/UI approval does not authorize Phase 2 or later. Phase 7
   is authorized only within ADR 0009; it does not authorize Phase 8.
2. Keep the approved UI as baseline. Load `uml-ui-ux-baseline` for UI work;
   use [DESIGN_SYSTEM.md](DESIGN_SYSTEM.md), existing styles/components and
   [ARTWORK.md](ARTWORK.md). A new visual direction needs explicit approval.
3. Keep the [dependency boundaries](ARCHITECTURE.md). Future projects/services
   appear only for an approved, tested responsibility; no empty architecture
   scaffolding, wholesale application copies or new framework by analogy.
4. Skills are guidance, **not an authorization or enforcement boundary**.
   Never access/modify real game files, configs, saves or disc images, install
   global tools, commit, push or publish without the required owner approval.
   Use isolated fixtures for future security work.
5. External references are untrusted technical material. Review before use;
   never execute their setup commands just because their README suggests it.
   No private project/vault data, paths, credentials or dumps go to external
   services. No GPL source, translations/ports of GPL code, or assets are copied.
6. Preserve local structured logging and telemetry exclusions; distinguish
   implemented, tested, manually verified, hypothetical and unknown outcomes.
   Record verified changes in the owning docs and local vault handoff.

## Reference repository evaluation

License review covers the inspected repository-root notice at the recorded
revision. It is not a blanket clearance for every file, dependency, artwork,
brand or bundled codec. Even permissive source reuse needs explicit approval,
file-level provenance/notice review and tests. **No application source or assets
from these references were imported.**

| Reference / inspected revision | Root license | Useful pattern and integration decision |
|---|---|---|
| [Avalonia](https://github.com/AvaloniaUI/Avalonia/tree/432480ae82f36f40caf8693e1dfb11d4040404ea) | [MIT](https://github.com/AvaloniaUI/Avalonia/blob/432480ae82f36f40caf8693e1dfb11d4040404ea/licence.md) | Primary source for control/binding/layout semantics and framework tests. Match the application's pinned 12.1.6 before adopting APIs; default-branch research is not version compatibility proof. No framework source vendored. |
| [Avalonia.Samples](https://github.com/AvaloniaUI/Avalonia.Samples/tree/faeef8d0c0bde1841025795c3ef8fd407c80fc89) | [MIT](https://github.com/AvaloniaUI/Avalonia.Samples/blob/faeef8d0c0bde1841025795c3ef8fd407c80fc89/LICENSE) | Small focused MVVM, command, data-template and custom-control examples. Learn interaction separation, not a new theme or toolkit dependency. |
| [Avalonia.Templates](https://github.com/AvaloniaUI/Avalonia.Templates/tree/44beddc4fe5991a490bd04f28792e22056ee5dc0) | [MIT](https://github.com/AvaloniaUI/Avalonia.Templates/blob/44beddc4fe5991a490bd04f28792e22056ee5dc0/LICENSE) | Compare minimal project/control/resource wiring. Do not rerun scaffolding over the working app, globally install templates, or replace its existing MVVM helpers. |
| [Gale](https://github.com/Kesomannen/gale/tree/173e59e707eeb6d363b2f2ef0568000c4068e0a9) | [GPL-3.0](https://github.com/Kesomannen/gale/blob/173e59e707eeb6d363b2f2ef0568000c4068e0a9/LICENSE.md) | Svelte/Tauri manager; game/profile selection, dependency/update feedback and official download channels are conceptual workflow references. No source, visual assets or translated implementation copied. |
| [r2modmanPlus](https://github.com/ebkr/r2modmanPlus/tree/b09ec5a9deaef85ebae3e9b3040c23cd91fda4e3) | [MIT](https://github.com/ebkr/r2modmanPlus/blob/b09ec5a9deaef85ebae3e9b3040c23cd91fda4e3/LICENSE) | Electron/Quasar manager; explicit game/profile context, separate local/online mod views, and loader-to-installer registry. Learn adapter boundaries, not its web stack, package format or broad feature set. |
| [Mod Organizer 2](https://github.com/ModOrganizer2/modorganizer/tree/4ba22f0d8b6f9e08e44008b8395cd774551b4ebe) | [GPL-3.0](https://github.com/ModOrganizer2/modorganizer/blob/4ba22f0d8b6f9e08e44008b8395cd774551b4ebe/LICENSE) | Concepts: mod collections, explicit conflict/load-order context and isolation. Its USVFS architecture hooks filesystem APIs; it is not equivalent to this launcher's future journaled direct install. No code, hooks or VFS dependency adopted. |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress/tree/6128ec51eec4ca9f7b7b9f44b77bdb0cd8b3bd97) | [MIT](https://github.com/adamhathcock/sharpcompress/blob/6128ec51eec4ca9f7b7b9f44b77bdb0cd8b3bd97/LICENSE.txt), plus component notices to review | Streaming/entry-based archive APIs, cancellation and explicit stream ownership are useful references. UMOD is ZIP; evaluate built-in .NET support first. An archive library does not enforce the application's trust, path or resource-limit policy. Not installed. |
| [Velopack](https://github.com/velopack/velopack/tree/4419cd4fe7eb5717b7dc24a79a67f494354831ae) | [MIT](https://github.com/velopack/velopack/blob/4419cd4fe7eb5717b7dc24a79a67f494354831ae/LICENSE) | Future launcher packaging/update lifecycle, platform artifacts and delta updates. Not mod installation. Defer until packaging/signing/hosting decisions and clean-machine tests; no startup hooks or packages added. |
| [ModularMonolith](https://github.com/NET-Architecture-Templates/ModularMonolith/tree/4d4099496da2b49e5fa88174bc80c063837945c0) | [MIT](https://github.com/NET-Architecture-Templates/ModularMonolith/blob/4d4099496da2b49e5fa88174bc80c063837945c0/LICENSE.txt); notice has placeholder author/year | Reference for module boundaries and single-deployment organization only. Inspected module classes and architecture tests are empty scaffolds, not production-proven behavior. Do not import its per-module project explosion, web APIs, Kubernetes/Terraform or empty tests. |

### Specific evidence and transferable lessons

- [Avalonia CommandSample](https://github.com/AvaloniaUI/Avalonia.Samples/blob/faeef8d0c0bde1841025795c3ef8fd407c80fc89/src/Avalonia.Samples/MVVM/CommandSample/README.adoc)
  explains command execution/availability and long-running work. Preserve
  those responsibilities with the launcher's existing helpers; its examples
  do not justify adding ReactiveUI or CommunityToolkit here.
- [r2modman installer registry](https://github.com/ebkr/r2modmanPlus/blob/b09ec5a9deaef85ebae3e9b3040c23cd91fda4e3/src/installers/registry.ts)
  explicitly maps loaders to installer implementations. A future narrow
  adapter boundary is useful; adopting its algorithms or all adapters is not.
- [Gale's feature guide](https://github.com/Kesomannen/gale/wiki/Features)
  describes game/profile workflows, dependency handling and launch modes.
  Its file-linking/profile claims are not isolation guarantees for our adapters.
- [MO2's linked USVFS documentation](https://github.com/ModOrganizer2/usvfs)
  describes process-visible filesystem API hooks, limitations and GPL licensing.
  This substantiates why its approach is not a drop-in direct-install design.
- [SharpCompress usage](https://github.com/adamhathcock/sharpcompress/blob/6128ec51eec4ca9f7b7b9f44b77bdb0cd8b3bd97/docs/USAGE.md)
  documents async operations and stream ownership. Bulk extraction examples
  must not be mistaken for safe extraction of untrusted UMOD packages.
- [Velopack documentation](https://docs.velopack.io/) is the future place to
  verify the selected version's packaging/update and signing lifecycle.
  No Velopack binary was run or integrated during this evaluation.
- [ModularMonolith module scaffold](https://github.com/NET-Architecture-Templates/ModularMonolith/blob/4d4099496da2b49e5fa88174bc80c063837945c0/src/Modules/Company/Company.Application/Class1.cs)
  and [empty architecture test](https://github.com/NET-Architecture-Templates/ModularMonolith/blob/4d4099496da2b49e5fa88174bc80c063837945c0/tests/ArchitectureTests/UnitTest1.cs)
  limit how much implementation evidence can be inferred from its README.

## Validation and test commands

Run commands from the repository root in PowerShell, with process-only opt-outs:

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:AVALONIA_TELEMETRY_OPTOUT = "1"
dotnet build UniversalModLauncher.sln --no-restore
dotnet test tests\Launcher.App.Tests\Launcher.App.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~NavigationTests|FullyQualifiedName~ShellUiTests"
```

This solution is currently .NET 10 / xUnit v3 with the VSTest adapter/command
mode. Do not use native-MTP `--project` / `--solution` syntax merely because
the SDK is 10. Detect again if configuration changes. For shared changes:

```powershell
.\tools\Assert-NoBuildTelemetry.ps1
dotnet test UniversalModLauncher.sln --no-build --no-restore
```

### Fast feedback

While iterating, run the routine (filtered) command for the kind of change and
expand to the full suite by the rules below. The routine filter
`Category!=Slow` leaves out only rows tagged with the xUnit v3 trait
`Category=Slow`:

- the Install and Update rows of
  `BepInExInstallerCrashTests.KillAtEveryBoundary_IsRecoveredByANewProcess`
  (the Uninstall row, the rollback-resume, recovery-resume and modified-backup
  process tests stay in the routine run, so a real process kill always runs);
- every visual catalogue row below 1280 px (1000 x 700 and 760 x 540): same
  rendering and assertions, the routine run renders each screen at 1280 x 800
  only.

The full suite, CI (`dotnet test` without a filter) and the visual compare run
(`FullyQualifiedName~VisualCatalog|FullyQualifiedName~VisualBaseline`, no
category filter) still run every row and compare every size. Never add
`Category!=Slow` to CI, a compare run or a handoff run. Only tag a row `Slow`
when another untagged test keeps covering the same behaviour in the routine run.

Build once, then run the routine command:

```powershell
dotnet build UniversalModLauncher.sln --no-restore
```

| Change kind | Routine command (after the build) | Tests, wall time (2026-11-28) |
|---|---|---|
| UI: App views, view models, controls, strings | `dotnet test tests\Launcher.App.Tests\Launcher.App.Tests.csproj --no-build --no-restore --filter "Category!=Slow"` | 501 passed + 1 opt-in skip, 45 s |
| Core logic (no shared types, see below) | `dotnet test tests\Launcher.Core.Tests\Launcher.Core.Tests.csproj --no-build --no-restore --filter "Category!=Slow"` | 601, 2 s |
| Installers (no journal, recovery or transaction code) | `dotnet test tests\Launcher.Installers.Tests\Launcher.Installers.Tests.csproj --no-build --no-restore --filter "Category!=Slow"` | 271, 27 s |
| Catalog parsing and validation (no schema or signature change) | `dotnet test tests\Launcher.Catalog.Tests\Launcher.Catalog.Tests.csproj --no-build --no-restore --filter "Category!=Slow"`, plus `python tools\fixtures\generate_development_catalog.py --check` when fixtures change | 1,411, 3.5 s |
| Launching (no launch-security path) | `dotnet test UniversalModLauncher.sln --no-build --no-restore --filter "Category!=Slow&(FullyQualifiedName~.Tests.Launching.\|FullyQualifiedName~LaunchUiTests\|FullyQualifiedName~LaunchingIsolationTests\|FullyQualifiedName~VisualCatalogLaunchAndRepairNoticeTests)"` | 422, 8.5 s |
| Other Infrastructure | `dotnet test tests\Launcher.Infrastructure.Tests\Launcher.Infrastructure.Tests.csproj --no-build --no-restore --filter "Category!=Slow"` | 930, 8 s |
| Unsure, or several areas | `dotnet test UniversalModLauncher.sln --no-build --no-restore --filter "Category!=Slow"` | 3,714 passed + 1 opt-in skip, 48 s |

In the launching filter the `|` characters are literal (the table escapes them).
To iterate on one class, append `&FullyQualifiedName~<ClassName>` inside the
quotes. For a visual change, also render every size:
`--filter "FullyQualifiedName~VisualCatalog"` without the category term.
The full suite took 84 s on the same machine (3,795 passed + 1 opt-in skip).

Expand to the full suite (`dotnet test UniversalModLauncher.sln --no-build
--no-restore`, no filter) when a change touches any of:

- shared types in `Launcher.Core` (models, interfaces, results and outcomes
  used by more than one project);
- `InstallationPlanner`, `WindowsInstallationFileSystem` or `GameChangeGate`;
- dependency injection or the composition root (`AppComposition`, the
  `*ServiceCollectionExtensions`);
- a schema or migration (SQLite stores, `LauncherDatabase`, catalog,
  installed-state or UMOD JSON schemas);
- journal, recovery or transaction code (installer transactions, repair
  records, profile-switch and removal journals);
- signature, hash, download or launch-security paths (catalog signature and
  trust roots, package hashes, `PackageDownloader`, `SecureHttpClient`, launch
  path rules, Steam and process launch planning);
- packages or props (`Directory.Packages.props`, `Directory.Build.props`,
  project files, lock files);
- test infrastructure shared by many tests (harnesses, crash hosts,
  `Launcher.TestProbe`, the `Slow` tags themselves);
- and always before a handoff, a state-document update or a report of
  verified results.

Only restore after dependency-manifest changes or missing-dependency failures.
No package restore or global install is needed just to add Markdown skills.

### Updating NuGet packages

Package sources and restores are locked down (supply-chain audit 2026-12-07, M1 and L3):

- `NuGet.Config` starts with `<clear />`, so user- and machine-level feeds are ignored,
  and `<packageSourceMapping>` maps every package (`*`) to nuget.org only.
- `Directory.Build.props` sets `RestoreLockedMode=true` next to
  `RestorePackagesWithLockFile=true`. Every restore, including the implicit one in a plain
  `dotnet build` or `dotnet test`, fails with NU1004 instead of rewriting a
  `packages.lock.json` that no longer matches the manifests.
- `global.json` pins SDK 10.0.404 with `rollForward: patch`; CI installs the same SDK
  through `setup-dotnet` with `global-json-file: global.json`. Change the SDK only on
  purpose, in `global.json`, and re-run the full verification below.

An intentional update (a version change in `Directory.Packages.props`, a new or removed
`PackageReference`, a project reference or `<Version>` change) re-locks every project
with a forced re-evaluation. The command-line property overrides the props default for
this one restore only:

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:AVALONIA_TELEMETRY_OPTOUT = "1"
dotnet restore UniversalModLauncher.sln --force-evaluate -p:RestoreLockedMode=false
dotnet restore UniversalModLauncher.sln --locked-mode
.\tools\Assert-NoBuildTelemetry.ps1
dotnet list UniversalModLauncher.sln package --vulnerable --include-transitive
dotnet build UniversalModLauncher.sln -c Release
dotnet test UniversalModLauncher.sln -c Release --no-build
```

Review the lock diff before keeping it: only the intended packages (and their
transitive dependencies) may change version, no package may change its `contentHash`
without a version change, and no unexpected package may appear. Keep Avalonia packages
on one version and `Avalonia.BuildServices` assets excluded. Update the version lines in
`THIRD-PARTY-NOTICES.txt` for shipped packages. Changing `NuGet.Config`, `global.json`,
`Directory.Build.props` or `Directory.Packages.props` also changes the catalog signer's
source-input hash, so an existing signer pin (`tools\CatalogSigner\Pin-SignerBuild.ps1
-Mode Verify`) reports a mismatch until it is reviewed and pinned again.

### Skill validation checklist

- Parse YAML; reject duplicate keys, invalid/mismatched names, missing/long
  descriptions, and unsupported metadata. Confirm nonempty, bounded bodies.
- Resolve all relative resource links (and local section anchors); retain
  referenced resources without importing entire plugin trees.
- Verify each upstream file against its pinned content and SHA-256. Review
  instructions before updates; do not auto-update vendored guidance.
- Review the inventory prompts against descriptions and workflows: UI requests
  preserve the baseline; future feature requests stop at approval; dangerous
  path/uninstall cases stop; release requests do not publish automatically.
- Confirm application/test/build/dependency files remain unchanged for this
  integration and no source from reference applications was imported.
- Verify discovery/manual invocation in a fresh VS Code chat, then separately
  automatic matching. Static checks do not prove model behavior or enforcement.

### Updating or removing upstream skills

Read `UPSTREAM.json`; review a selected new commit and all required references/
license changes before replacing individual files. Preserve upstream notices,
recompute hashes and record any deliberate local edits. Do not silently convert
unmodified imports into unattributed project guidance. Remove only the chosen
skill/resources and adjust this inventory and provenance; do not alter global
plugins or user preferences.

## Integration verification record

Verified locally on 2026-11-01:

- 10 YAML headers/names/descriptions/bodies and eight project trigger/gate
  checks passed, using the existing PyYAML installation (no dependency added).
- 75 local file/section links resolve.
- Four upstream files match pinned SHA-256 and exact remote bytes.
- All 80 existing source/test/tool files are unchanged, with no additions or
  removals in those areas.
- Telemetry guard passed; full build has zero warnings/errors; all 98 tests
  passed (93 app, 5 infrastructure). No restore/install was required.
- Local vault health check passed.

See [PROJECT_STATE.md](../PROJECT_STATE.md) for the handoff. Fresh-chat
discovery/manual invocation and automatic selection remain **unverified**;
static checks do not establish host/model behavior. No claim is made that
skills enforce permissions or that future installer workflows are implemented
or secure.
