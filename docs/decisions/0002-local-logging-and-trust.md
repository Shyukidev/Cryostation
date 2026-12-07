# ADR 0002: Local diagnostics and untrusted distribution data

- Status: accepted for design, 2026-11-01.
- Phase 1 uses structured JSON log events in the user's local application-data
  directory, rolling by day and a 1 MiB size threshold with seven-file
  retention. A whole event can take a file beyond that threshold. Logs contain
  only lifecycle and stable navigation IDs; no runtime telemetry, tokens,
  private URLs, or game paths. A logging failure must be visible in the UI.
- Avalonia.BuildServices enables anonymous build-time telemetry by default.
  Exclude its assets from every Avalonia project and check CI for generated
  imports; opt out via environment variables in CI and documented development
  commands as defense in depth. The application has no runtime telemetry.
- Later catalogs and archives are untrusted. HTTPS and SHA-256 protect
  transport/integrity but do not authenticate a catalog replaced together with
  its package. Signed metadata, pinned trust roots, rollback protection, and a
  rotation/revocation plan are prerequisites to public installation.
- The signature format, algorithm, keys, and owner-operated publishing
  procedure are intentionally undecided. The format documents describe
  proposed contracts, not implemented security controls.
