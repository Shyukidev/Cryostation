# ADR 0005: Catalog and downloads

Status: accepted for Phase 3.

## Context

Phase 3 adds the mod catalog, the UMOD package format, catalog retrieval, and
package downloads. Installation, extraction into a game, launching, and
publishing remain out of scope. The Phase 1 UI and design system remain the
approved visual baseline.

## Decisions

- Add `Launcher.Catalog`, which references only `Launcher.Core`, for catalog
  v1 and UMOD v1. Its strict readers are authoritative. The JSON Schemas in
  `catalog/` describe the same rules, and tests check that both agree. The
  readers reject comments, trailing commas, duplicate or unknown properties,
  and loosely typed values, and enforce the limits in `FormatLimits`. See
  [catalog format](../CATALOG_FORMAT.md) and [UMOD format](../MOD_FORMAT.md).
- `UmodPackageInspector` checks a package in memory against its manifest and
  the catalog release: ZIP structure, entry names, declared sizes and SHA-256
  values, and archive limits. It writes nothing. No installer adapter exists.
- `SecureHttpClient` allows HTTPS only. It bounds the connect, response-header,
  body-inactivity, and total catalog times, checks every redirect (at most
  five), and retries only transient failures (at most three attempts). TLS
  failures and rejected redirects are not retried.
- `CatalogService` caches the last accepted catalog per URL under local
  application data and revalidates it with `If-None-Match`. It rejects a lower
  revision, or different content with the same revision, and remembers the
  highest accepted revision across restarts. A corrupt cache is discarded.
- Catalog v1 is unsigned. HTTPS and the per-package SHA-256 protect transfer
  and integrity, not publisher authenticity. Signing is planned for Phase 7,
  before public installation.
- A download is staged, checked for size and SHA-256, inspected as UMOD, and
  only then kept as `<sha256>.umod` in `downloads\packages`. Unfinished or
  failed files are removed from staging. At most two downloads run at a time.
  Nothing is extracted or installed.
- The catalog source comes only from the command line: `--catalog-url` (HTTPS)
  or `--dev-fixture-catalog` (a local fixture folder served under the reserved
  host `fixtures.invalid`, with an in-memory cache and a separate `development`
  data folder). No catalog URL is built in.
- Browse Mods and Downloads reuse the existing design system. Phase 3 added no
  design tokens, icons, or controls.
- `Launcher.Catalog.Tests` keeps a small test-only JSON Schema evaluator and
  ECMA-262 regex translator (`MiniJsonSchema`, `EcmaRegex`) to cross-check the
  schemas against the readers. It is frozen at the features the schemas use
  and is a candidate for replacement or removal if it would need to grow.

## Consequences

- Without a catalog option, Browse Mods shows that no mod catalog is
  connected.
- The catalog host, catalog signing keys, and the v1 limits remain owner
  decisions; see `PROJECT_STATE.md`.
- Two link-handling tests skip on machines that cannot create symbolic links
  (without Developer Mode or administrator rights).
- Installation, extraction into a game, launching, profiles, and publishing
  remain outside Phase 3.
