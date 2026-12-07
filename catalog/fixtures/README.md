# Development fixtures

`development/` holds an **unsigned, local-only** catalog and UMOD packages for building and
testing the catalog, download, and C5 sample-plugin workflows. They are generated, not hand-edited:

```powershell
python tools\fixtures\generate_development_catalog.py          # regenerate fixtures from the current sample DLL
python tools\fixtures\generate_development_catalog.py --check  # verify, write nothing
```

- Rebuild the C5 DLL from source and regenerate its UMOD package and catalog entry with
  `powershell -NoProfile -ExecutionPolicy Bypass -File "tools\sample-mod\Build-SampleMod.ps1"`.
  The build checks the pinned BepInEx 5.4.23.6 archive and compiles against its actual
  `BepInEx.dll`. The `UnityEngineReference.cs` shim is compile-only and is not included in
  the plugin or package.
- Every URL uses the reserved host `fixtures.invalid`, which never resolves. The launcher serves
  these files only through its in-process fixture handler, enabled with
  `--dev-fixture-catalog <directory>` or `Run-Launcher.cmd --fixtures`.
- The fixture catalog is unsigned and can never authorize installation. The C5 sample package
  contains one plugin DLL; the launcher validates and downloads it as data but never loads or
  executes it. Runtime compatibility with either game remains unknown until the separately
  approved C7 game-copy workflow.
- The Phase 6 views have their own fixtures:

  | Fixture | Shows |
  |---|---|
  | `fixture-inscryption-sample` | Two releases (1.1.0 verified, 1.0.0 incompatible), so a release history and, with the preview below, an available update |
  | `fixture-skul-sample` | A prerelease with a separately distributed dependency on `fixture-skul-library` |
  | `fixture-requires-cloverpit` | Required games `inscryption` and `cloverpit`: Download stays disabled, with the reason, until the launcher finds both on this PC |
  | `fixture-sta-sample` | No compatibility entry, so its compatibility is unknown |
  | `cryostation-sample-mod` | Harmless one-line BepInEx log plugin; Inscryption loading was not verified during C7, and Skul remains untested |

- `installed-state.json` is a development-only preview that
  `--dev-installed-state <file>` reads, which `Run-Launcher.cmd --fixtures` passes. It lists
  `fixture-inscryption-sample` 1.0.0 (an update is available) and `fixture-skul-library` 1.0.0
  (up to date) so that the update and installed-mod views can be reviewed. It installs nothing,
  holds no paths, and the UI labels it a preview.
- The negative fixtures are deliberate:

  | Mod ID | Defect | Expected result |
  |---|---|---|
  | `fixture-bad-checksum` | Catalog lists the wrong SHA-256 | Download fails verification; nothing is kept |
  | `fixture-bad-manifest` | Manifest destination uses `..` | Package inspection fails; nothing is kept |
  | `fixture-missing-package` | Package is not published | Download fails with HTTP 404 |
  | `fixture-unreleased` | No releases | Nothing to download |

See [CATALOG_FORMAT.md](../../docs/CATALOG_FORMAT.md) and [MOD_FORMAT.md](../../docs/MOD_FORMAT.md).
