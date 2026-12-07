# Universal Mod Launcher: repository rules

- Read `PROJECT_STATE.md`, `ROADMAP.md`, and the relevant document in `docs/`
  before changing behavior. Treat `docs/BOOTSTRAP_SPECIFICATION.md` as the
  primary product requirements document.
- Work only in the current owner-approved milestone. Phase 4 is accepted: a
  BepInEx 5 Unity Mono plugin installer backend for Windows in
  `Launcher.Installers` (`docs/decisions/0006-bepinex-installer-transactions.md`),
  originally tested only against temporary directory trees. C3 now composes it
  through the Core `IModInstallationService` contract; App has no direct
  installer reference. Install/Update require a current signed catalog,
  eligibility, a matching completed download, and explicit confirmation.
  Offline Uninstall is limited to journal-owned unchanged files. Unsigned and
  development-fixture catalogs never authorize game-file changes. Automated
  installer tests use temporary roots. Under C7, separate owner approval
  authorized installation and launches only on the isolated Inscryption test
  copy; no Steam source installation was modified. Further launches,
  uninstall, and restoration still require fresh approval. Phase 5 is accepted:
  direct executable launching
  (`docs/decisions/0007-direct-game-launching.md`) with per-game arguments,
  working directory, and multiple-instance setting, plus process status; since
  Phase 5.1 a game with no selected executable uses its usual file in the game
  folder. Phase 6 was accepted on 2026-11-05
  (`docs/decisions/0008-updates-dependencies-and-required-games.md`): update
  checks, dependency resolution, compatibility, and required-game gating of
  downloads. Phase 6 itself was install-free; the separately authorized C3
  milestone adds installation actions. Installed mods come from the ownership
  store; a labelled development preview exists behind
  `--dev-installed-state` and disables game-changing actions. Launching never
  references installers, mods, catalog
  launch hints, or packages, and never stops or controls a game after it
  starts. A catalog or package never supplies an executable, an argument, or
  how a game is detected. The owner authorized the Cryostation track
  (`docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md`): the
  sample-mod workflow and Phase 7 beta readiness, milestones C0 to C10. It
  is executed milestone by milestone. C3, C4 and C5 were accepted on
  2026-11-06. C4 implements the separately journaled pinned BepInEx 5 loader;
  C5 adds the harmless sample fixture. C6 local, path-free crash reports were
  accepted on 2026-11-06. C7 is authorized; the owner explicitly approved
  and the isolated Inscryption/Skul copies are SHA-256 verified. Never modify
  Steam source files. Each game-copy launch still needs separate, immediate
  approval. The unsigned development fixture cannot authorize installation;
  do not weaken the signature gate.
  Installing Inno Setup and creating the public
  repository each need approval at that step. Do not start Phase 8.
- Phases 1 to 6 are complete (Phases 1, 4, 5, and 6 formally accepted; Phases 2
  and 3 described by the owner as completed); the current UI is reviewed and
  approved.
  Preserve its design system and visual baseline; extend it only with
  components documented in `docs/DESIGN_SYSTEM.md`.
- Load the relevant workflow in `.github/skills/` on demand; the inventory and
  shared gates are in `docs/DEVELOPMENT_RESOURCES.md`. Skills are guidance, not
  permission to implement future phases. Do not load every skill for every task.
- Preserve existing work. Do not commit, push, publish, install global tools, or
  modify real game installations, configurations, or saves without explicit
  owner approval.
- Steam discovery must be read-only. Adding or removing a registration may
  change only launcher-owned local data; never create, edit, or delete files in
  game directories. Shadow Tower Abyss uses a user-selected directory only;
  do not inspect or configure an ISO or emulator.
- Keep UI and view models independent of game-specific installation logic.
  Add Core, Catalog, and Installers projects only when they have real, tested
  responsibilities; enforce dependency direction in `docs/ARCHITECTURE.md`.
- For UI/UX work, load `.github/skills/uml-ui-ux-baseline/SKILL.md` and preserve
  the approved baseline; use `uml-avalonia-mvvm` for Avalonia implementation.
  Build UI from the design system in `docs/DESIGN_SYSTEM.md`: color, font,
  radius, and shadow tokens, control themes, and controls; views contain no
  literal colors. Unavailable actions are disabled with an explanation, never
  fake. Bundle only original
  or licensed artwork, following `docs/ARTWORK.md`. Any test that creates an
  Avalonia object must be an `[AvaloniaFact]` or `[AvaloniaTheory]`.
- External applications are technical references only unless source reuse is
  explicitly approved. Never copy or port GPL-licensed code into this app.
  Keep the imported .NET skill documents' MIT notices and pinned provenance.
- Treat remote metadata and packages as untrusted. Never execute downloaded
  installation instructions. Follow `docs/INSTALLATION_SECURITY.md`; hashes
  alone do not authenticate a catalog, and unsigned or fixture catalogs never
  authorize installation. Use HTTPS only, including every redirect. Tests use
  local fixtures and loopback servers, never live GitHub or other hosts.
- Do not log secrets, private URLs, user paths, or unnecessary personal data.
  Logs and C6 crash reports are local. ADR 0009 authorizes automatic local,
  path-free reports; network telemetry or diagnostic sending would require
  explicit opt-in and separate approval and are not implemented. Never add
  exception text, paths or arbitrary type/method names to crash reports.
- Use centrally pinned stable dependencies, nullable references, analyzers, and
  tests. Restore locked dependencies in CI. Do not silently suppress failures.
- Keep Avalonia.BuildServices assets excluded from every Avalonia project; its
  build-time telemetry must not be enabled without explicit consent. CI checks
  generated MSBuild imports. Opt out of .NET CLI telemetry in development and CI.
- Validate the full build and tests, review changes and generated artifacts,
  and update state, roadmap, and decision records. Clearly distinguish
  implemented, automatically tested, and manually verified behavior.
- While iterating, use the routine `--filter "Category!=Slow"` command for the
  kind of change from
  [Fast feedback](../docs/DEVELOPMENT_RESOURCES.md#fast-feedback). Run the full
  unfiltered suite (`dotnet test UniversalModLauncher.sln`) for shared Core
  types, `InstallationPlanner`, `WindowsInstallationFileSystem`,
  `GameChangeGate`, DI/composition root, schema/migrations,
  journal/recovery/transaction code, signature/hash/download/launch-security
  paths, packages/props, and always before a handoff. Never filter CI.
- Do not invent a license, owner identity, hosting URL, signing identity, or
  release permission. Record unresolved owner decisions explicitly.
