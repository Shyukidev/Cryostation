# ADR 0001: Phase 1 desktop foundation

- Status: accepted for the bootstrap milestone, 2026-11-01.
- Context: the workspace contains independent projects but no launcher
  repository. The specification requests a small Windows-first .NET desktop
  shell, not a complete installation system.
- Decision: create a separate `UniversalModLauncher` project directory with a
  .NET 10 solution. Use Avalonia with MVVM, Microsoft dependency injection,
  Serilog local JSON rolling logs, and xUnit v3 with Avalonia headless tests.
  Centralize package versions and lock transitive dependencies.
- Dependency graph: App -> Infrastructure; App.Tests -> App;
  Infrastructure.Tests -> Infrastructure. Infrastructure has no Avalonia
  reference. App's infrastructure dependency is for composition, not
  game-specific logic.
- Defer Core, Catalog, Installers, and SQLite until they have real tested
  responsibilities. No networking, discovery, installation, or game launching
  belongs in this phase.
- Consequences: the shell can be built and tested independently of game files.
  Windows is the only supported target until other platforms are actually
  tested. Avalonia 12's headless xUnit integration targets xUnit v3; the chosen
  xUnit 3.2.2 matches its declared test-framework dependency.
