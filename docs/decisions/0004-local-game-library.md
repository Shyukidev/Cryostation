# ADR 0004: Local game library

Status: accepted for Phase 2.

## Context

Phase 2 adds local game discovery and user-selected paths without installing,
launching, or modifying games. The Phase 1 UI and design system remain the
approved visual baseline.

## Decisions

- Add `Launcher.Core` for game-installation models and the
  `IGameInstallationService` contract. Keep SQLite and Steam/platform details
  in `Launcher.Infrastructure`; keep Avalonia presentation in `Launcher.App`.
- Find Steam through Windows registry install locations, then read
  `libraryfolders.vdf` and app manifests from each library. Only matching app
  IDs plus an existing manifest-declared installation directory count as a
  Steam detection. Executable presence alone is not used as evidence.
- The Steam app IDs are Inscryption `1092790` and Skul: The Hero Slayer
  `1147560`, verified against their [official Steam pages](https://store.steampowered.com/app/1092790/Inscryption/)
  and [official Steam page](https://store.steampowered.com/app/1147560/Skul_The_Hero_Slayer/).
- Let the user register an existing absolute directory for each supported
  game. For Inscryption and Skul, also allow selecting an existing `.exe`;
  record its containing directory and executable path. Shadow Tower Abyss is
  directory-only, as confirmed by the owner; do not inspect an ISO or emulator.
  *Later amended by [ADR 0014](0014-launch-ps2-games-through-pcsx2.md)
  (2026-12-06): Shadow Tower Abyss is registered by the disc image the user
  chooses (`.chd`/`.iso`), whose folder becomes the root; the image is still
  never read. This Phase 2 scope is kept as history.*
- Label every manual selection as unverified. A path is not proof of game
  identity, compatibility, or launch safety. Launch remains disabled.
- Persist manual registrations in a launcher-owned SQLite database under local
  application data. Steam detections are read-only and transient. Removing a
  registration deletes only its database row.
- Use `Microsoft.Data.Sqlite` 10.0.14 (MIT per the package nuspec), pinned
  centrally; its synchronous ADO.NET APIs are appropriate because SQLite I/O
  is synchronous in this provider. No dependency source is vendored.

## Consequences

- Steam discovery supports multiple libraries and reports malformed or
  inaccessible metadata as a visible warning instead of hiding it.
- If a registered path disappears, retain it as unavailable so the user can
  change or forget it. Do not repair or create files in the selected directory.
- Automated tests use isolated synthetic fixtures and never inspect real Steam
  configuration or game data.
- Catalog, downloads, installation, launching, profiles, and emulator support
  remain outside Phase 2. (Emulator launching for Shadow Tower Abyss was added
  later by [ADR 0014](0014-launch-ps2-games-through-pcsx2.md).)
