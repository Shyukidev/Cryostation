# ADR 0009: Cryostation, the sample-mod workflow, loader installation, and beta readiness

Status: accepted by the owner (2026-11-05); implementation in progress. The
owner approved a scoped loader backup/restore change on 2026-11-07, then
authorized the described Skul compatibility repair, diagnostic, and cleanup
steps to proceed sequentially without further prompts. C7 technical
verification is complete; owner acceptance is pending. C8 prepared
(2026-11-27); setup.exe built, silently installed/uninstalled and started once on the dev PC on 2026-11-27 (Inno Setup 6.7.3, owner-approved); owner acceptance pending.

## Context

On 2026-11-05 the owner accepted Phase 6, confirmed that Launch Game works for
the Steam-found games on their PC, and authorized two tracks together:

1. **The sample-mod workflow** from the bootstrap specification: install,
   launch, and uninstall a harmless mod through the launcher.
2. **Phase 7, public beta readiness:** signed catalogs, packaging, a license,
   crash reports, privacy and license documentation, and publishing
   preparation.

The owner answered every open question by multiple choice. Where the owner
left the choice to the architect, the recommended option was taken and is
marked *(recommended)* below.

## Decisions

| Area | Decision |
|---|---|
| Product name | **Cryostation**, everywhere a player sees it (window, documents, installer). Code projects stay `Launcher.*`; the app-data folder is unchanged. A frozen/cold visual redesign is planned later and is not part of this work. |
| License | MIT, copyright holder "Shyukidev". |
| CloverPit assets | The InscryptionXCloverPit mod loads CloverPit's assets at runtime from the player's own installation; its package contains no CloverPit files, so nothing of CloverPit is redistributed. |
| CloverPit detection | Steam only (unchanged). |
| Profiles | One set of mods per game for now; named profiles may come after installation works, with separate approval. |
| Install actions in the app | Install/Update require a current trusted signature; unsigned remote catalogs and the local development fixture never grant installation authority. Ownership-safe Uninstall does not require the catalog to be available. |
| Installation records | A separate `installations.db` in the launcher's app-data folder *(recommended)*. |
| Install work folder | A hidden folder at the root of the game's drive, for example `E:\.cryostation`, because the Phase 4 transaction needs the same volume as the game. |
| BepInEx loader | The launcher installs a pinned BepInEx 5 release matched to the game's explicit architecture (Inscryption x86; Skul x64), downloaded from the official BepInEx GitHub release at install time and checked against a fixed SHA-256. If BepInEx 5 is already installed (by hand or another manager), it is used as-is and never overwritten or adopted. Removal deletes only files the launcher installed that are unchanged; configs, logs, and anything else stay, and the launcher says so. A safe, pre-existing regular single-link file at a pinned loader destination is transactionally backed up and restored on uninstall; unsafe entries remain conflicts. After package verification, preserve only an explicit safe existing game-relative Mono search-path setting from legacy/current Doorstop syntax; journal the derived config bytes and retain exact original restoration. Never infer a setting or adopt existing libraries. |
| Sample mod | A tiny harmless plugin that only writes a line to the BepInEx log, compiled against the pinned, hash-checked BepInEx assemblies, with no new NuGet source *(recommended)*. For Inscryption and Skul. |
| Sample-mod test target | Copies of both games in `E:\CryostationTestGames`, made by reading the Steam installations. The Steam installations are never written. Launching a copy runs the real game and needs the owner's approval at that step. |
| Catalog signing | ECDSA P-256 *(recommended)*: built into .NET, with no new dependency. .NET 10 has no standalone Ed25519 type. The public key is built into the launcher; the private key stays offline on the owner's PC. |
| Hosting | A public GitHub repository, created with `gh` only when the owner explicitly says so. |
| Packaging | A classic `setup.exe` built with Inno Setup 6 *(recommended: free and easy to install)*. Installing Inno Setup on the development PC needs the owner's approval at that step. |
| Code signing | None for the beta; Windows SmartScreen will warn. |
| Crash reports | Always written locally, without paths or personal data; sending one is the player's choice. No network telemetry. |
| Clean-machine tests | Later, before the public beta. |

## Milestones

Each milestone is verified and reviewed before the next one starts. Steps
marked *(approval)* stop for the owner.

- **C0 Baseline:** SHA-256 manifest, Release build, full suite.
- **C1 Name and license:** player-visible name Cryostation; MIT `LICENSE`.
- **C2 Signed catalogs:** ECDSA P-256 signature format, verification on
  retrieval, an offline signing tool, and install authority only for a current
  valid signature. Development fixtures remain unsigned and cannot authorize
  installation.
- **C3 Installation wiring:** production composition of the Phase 4 installer
  with `installations.db` and the drive-root work folder; Install, Update, and
  Uninstall actions gated by catalog authority and by
  `ModEligibilityEvaluator` over the union of catalog and manifest
  `requiredGameIds`.
- **C4 Loader installation:** a BepInEx 5 loader adapter (pinned download,
  SHA-256, ownership journal, use-as-is for an existing BepInEx 5, owned-only
  removal), tested in temporary folders. The selected asset is BepInEx
  `5.4.23.6` Windows x64, 642,076 bytes, SHA-256
  `6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`.
  The implementation and isolated verification were accepted by the owner on
  2026-11-06.
- **C5 Sample plugin:** build a harmless log-line plugin against the pinned
  BepInEx 5.4.23.6 assembly and include it as an unsigned fixture UMOD for both
  games. At C5 acceptance, compatibility remained unknown. C7 later verified
  sample startup on both approved copies. Skul's initial preloader failure was
  resolved by preserving its existing Mono search path; see C7 below. This
  does not establish broader gameplay compatibility. C5 itself does not install or
  launch either game. Accepted by the owner on 2026-11-06.
- **C6 Crash reports:** local, path-free reports. Implemented and locally
  verified and accepted by the owner on 2026-11-06. Automatic local writing is
  separate from sharing: there is no sending service. Reports use bounded
  allowlisted numeric metadata, never exception text; up to 20 files are
  retained without automatic deletion. See the security design's privacy
  section for failure handling and the precise best-effort limits.
- **C7 Real-copy workflow** *(approval for each copy and for each launch)*: copy
  both games, install BepInEx and the plugin through the app, launch, confirm
  the log line, uninstall, confirm the copy is restored. **Technical workflow
  verified 2026-11-07; owner acceptance pending.** Both runtime markers and
  all 610 restored original file hashes are verified; unowned runtime files
  remain. The notes below preserve the earlier failed attempts. The owner authorized
  starting C7 on 2026-11-06; the owner explicitly approved the Inscryption and
  Skul copies, which are now SHA-256 verified. Each game launch still requires
  separate, immediate approval. Copy only Inscryption and Skul to
  `E:\CryostationTestGames`; do not modify their Steam sources. The C5
  development fixture is unsigned and cannot authorize installation. C7 must
  use a valid signed catalog/package source without weakening trust checks.
  The owner approved the two copies on 2026-11-06; 224 Inscryption and 386
  Skul files were copied and SHA-256 verified against Steam. On 2026-11-06 the
  owner published a sample-only signed catalog and package on GitHub Pages;
  the live signature and package hash verify. The isolated launcher profile
  registers only the Inscryption copy. A missing first-start
  installation-database directory caused loader status to fail closed; app
  composition now creates the configured directory and the focused regression
  test passes. On the second monitor, the isolated launcher showed the
  Inscryption test-copy path, available loader status, and signed catalog
  revision 2 with one mod. The Download and Details buttons were fully visible
  on the primary display; the earlier second-monitor clipping was not
  reproduced. A headless bounds test passes at 1280, 900, and 760 px. The
  app-driven BepInEx install was confirmed for Inscryption and failed closed on
  unowned files. Both test-copy roots contain pre-existing
  `doorstop_config.ini` and `winhttp.dll` files, which are among the pinned
  loader's destinations. Read-only comparison of every pinned file destination
  and required loader directory identified these as the exact planned
  conflicts in each copy; the app UI did not list the paths. Both copies were
  rehashed against the 610-file baseline after the attempt with no
  differences. Do not remove, overwrite, adopt, or bypass ownership checks
  for these files. On 2026-11-07 the owner approved a scoped transactional
  backup/restore path: only safe regular single-link destination files may be
  retained with journaled file identity, size, and SHA-256 metadata, then
  restored on uninstall only if both the retained original and the
  launcher-installed replacement remain unchanged. Unsafe entries remain
  conflicts. Schema v3 migrates and stores this metadata. The implementation
  and lifecycle, migration, and crash-recovery tests pass on temporary roots;
  neither approved copy was modified or used to test the change. At that
  point, the app-driven install had not been retried; the sample UMOD had not
  been downloaded or installed, and neither copy had been launched. An earlier launch
  overriding only `LOCALAPPDATA` used the standard
  Windows profile and initialized an empty installation database; the existing
  game-library database timestamp and game files were unchanged. Both copies were rehashed
  against the 610-file baseline with no differences. Each game-copy launch
  requires separate, immediate approval.
  **C7 app-driven installation verified; runtime log unverified at that stage
  (2026-11-07):** in
  the isolated profile, the signed-catalog gate enabled the sample release for
  the registered Inscryption copy. Cryostation downloaded the 5,038-byte UMOD
  (SHA-256
  `532b545220e52e6ffb8e921882338dfc764c411c82daae14426427bc4be931a9`) and
  installed BepInEx 5.4.23.6 plus `cryostation-sample-mod` 1.0.0 through the
  app. The installed plugin DLL matches the archive entry; the app and SQLite
  ownership store report both installations complete. The retained original
  `doorstop_config.ini` and `winhttp.dll` match their saved baseline hashes.
  Post-install comparison: Inscryption 244 files (20 added, one changed,
  none missing, no reparse points); Skul remains unchanged at 386 files.
  One separately approved launch attempt was made through Cryostation. The app
  reported `Exited (code 0)` shortly after start. A subsequent read-only
  process check found an `Inscryption.exe` process running from the Steam
  installation, not the approved copy; the cause is unknown. No process
  remained under the test-copy path, and no `BepInEx\LogOutput.log` or
  game-root `.log` file was present. The sample plugin log entry was not
  verified. The user asked that the Steam process be left running for them
  to close; they later confirmed it was closed, and a subsequent read-only
  process check found no Inscryption process. Whether the game or its profile
  wrote files is unknown; no file-write comparison was made. A later authorized
  search of only the expected Unity profile `Player.log` for the exact sample
  marker found no marker; no other contents or timestamp were inspected. The launcher
  starts the resolved executable directly with `UseShellExecute = false`. A
  read-only check found no `steam_appid.txt` beside the test-copy executable.
  Steamworks documents that `SteamAPI_RestartAppIfNecessary` can relaunch via
  `steam://run/<AppId>` from the Steam library installation; when
  `steam_appid.txt` is present, the API returns false instead. This is
  consistent with the observed process but does not prove Inscryption called
  the API or that the missing file caused it
  ([official reference](https://partner.steamgames.com/doc/api/steam_api)).
  After fresh approval, a `steam_appid.txt` containing only App ID `1092790`
  was added to the approved test copy and the executable was launched once
  through Cryostation. Read-only checks about 20 and 35 seconds later found a
  process from the test copy still running and no Steam-install process. The
  test-copy BepInEx log was absent, so the sample plugin load remains
  unverified. The user later confirmed the test-copy process was closed; a
  read-only check found no Inscryption process, and only the diagnostic file was
  removed. Rehashing against the 224-file pre-install baseline found the
  expected 20 loader/plugin additions and one changed file (`winhttp.dll`),
  zero missing files, and no reparse points. No unexpected game-root changes
  were found. Whether Steam or profile data was written remains unknown; neither
  was inspected or compared. Read-only inspection after the process closed
  found Doorstop enabled and targeting the present
  `BepInEx\core\BepInEx.Preloader.dll`; the sample DLL is present with the UMOD
  hash, but no generated `BepInEx.cfg` or `BepInEx\LogOutput.log` was present.
  These checks do not establish whether the loader ran. The game copy contains
  `Assembly-CSharp.dll`, `mscorlib.dll`, the Mono runtime, and `UnityPlayer.dll`,
  but no `GameAssembly.dll` or IL2CPP metadata; this layout is consistent with
  the BepInEx 5 Unity Mono target, but does not prove the preloader ran. After
  fresh approval, a third Cryostation launch with a temporary
  `steam_appid.txt` remained in the test copy at 30 seconds; no BepInEx log or
  sample marker appeared. The user closed it, no process remained, and only
  the diagnostic file was removed. No post-launch inventory comparison was
  performed, so other test-copy writes are unknown. With separate
  authorization, only the expected Unity profile `Player.log` was searched
  for the exact sample marker. The file exists, but the marker was not found;
  no other contents were inspected and its association with this launch is
  unknown. Read-only source tracing confirms the plugin logs the expected
  marker, the fixture declares the installed plugin destination, and the
  launch planner defaults the working folder to the executable's directory.
  No obvious source/package/working-directory mismatch was found. A fourth,
  separately approved Cryostation launch inspected process modules. The
  approved Inscryption executable is x86, while the installed pinned BepInEx
  `winhttp.dll` is x64; `Skul.exe` is x64. Repeated module snapshots did not
  show the test-copy proxy loaded, with no enumeration errors. No BepInEx
  configuration, preloader log, BepInEx log, or game-root Unity output log was
  generated. The expected Unity profile `Player.log` was updated after this
  launch, but the targeted startup/error search found no Doorstop, BepInEx,
  preloader, or error lines. The user closed the test-copy process, and only
  the temporary `steam_appid.txt` was removed. No post-launch inventory
  comparison was made, so other test-copy writes are unknown. The architecture
  mismatch explains why Doorstop cannot load into Inscryption. At that stage,
  x86 loader support and replacing the installed loader still required owner
  approval; runtime loading, uninstall, and restoration remained separately
  gated.
  **Latest diagnostic (2026-11-07):** after owner approval, the app's pinned
  x86 loader was installed on the approved Inscryption copy through the
  ownership and confirmation flows. A separately approved Cryostation launch
  targeted that copy; `BepInEx\LogOutput.log` recorded BepInEx 5.4.23.6
  startup, chainloader startup completion, and the exact marker
  `Cryostation Sample Mod loaded.` The temporary `steam_appid.txt` contained
  only App ID `1092790`. After the user confirmed the game had closed, a
  read-only process check found no Inscryption process and only that temporary
  file was removed. No process was stopped and no post-launch inventory
  comparison was performed. This verifies runtime loading for Inscryption,
  with cleanup and Skul startup still pending at that stage.

  **Verified resolution and restoration (2026-11-07):** the Skul preloader
  failed because installing the pinned configuration blanked the original
  `dllSearchPathOverride=2020.3.34`. All 79 alternate libraries were already
  in the baseline and matched the public archives; no managed game files
  needed replacing. A bounded, fail-closed migration now maps that explicit
  safe relative setting into the pinned modern configuration. Package
  authentication remains first; generated configuration hashes and original
  backups use the existing journal/ownership guarantees. Full Release build
  passed with zero warnings/errors; all 2,884 tests passed.

  Under the owner's scoped authorization to continue these steps, the normal
  app flow removed/reinstalled the loader, then launched the approved Skul
  copy once. Its fresh BepInEx log recorded the exact sample marker and
  chainloader completion. The owned process closed normally (code 0), the
  temporary App ID file was removed, and diagnostic launch arguments were
  reset. Thirteen shared preference values were restored with a
  conflict-checked registry transaction. Saves/Player logs were unchanged;
  Unity's analytics event-cache rotation was preserved, not rewound.

  Subsequent app-driven sample/loader uninstall and final comparison
  verified all 224 Inscryption and 386 Skul original hashes, no missing files
  or reparse points, and zero mod/loader ownership rows. Four and five
  unowned runtime files respectively remain. Both games and the diagnostic
  launcher are closed. C7's technical workflow is complete; owner acceptance,
  C8-C10, broader gameplay and clean-machine verification remain separate.
  Evidence, hashes, safeguards and profile limitations:
  [PROJECT_STATE.md](../../PROJECT_STATE.md#c7-skul-configuration-migration-and-restored-copies-verified-2026-11-07).
- **C8 Packaging** *(approval to install Inno Setup)*: Inno Setup script and a
  local `setup.exe` build; install and uninstall on the development PC.
  **C8 prepared (2026-11-27); setup.exe built, silently installed/uninstalled and started once on the dev PC on 2026-11-27 (Inno Setup 6.7.3, owner-approved); owner acceptance pending.** `packaging/Cryostation.iss` (per-user, framework-dependent,
  Windows x64), the reproducible publish script
  `tools/packaging/Publish-Cryostation.ps1` and `THIRD-PARTY-NOTICES.txt`
  (MIT license and the full Exo 2 OFL 1.1 text, in the publish output) exist;
  the publish was run locally. The script has not been compiled, installed or
  security-reviewed. Per-user versus per-machine installation and
  framework-dependent versus self-contained deployment remain owner
  decisions; see [RELEASE_PROCESS.md](../RELEASE_PROCESS.md#packaging-c8).
- **C9 Publishing preparation:** GitHub workflows and documentation, privacy
  policy, third-party license notices; repository creation *(approval)*.
- **C10 Final verification.**

## Consequences

- Loader installation, previously excluded, is now in scope, limited to
  BepInEx 5 for the explicitly mapped Windows x86/x64 Unity Mono games
  (Inscryption x86; Skul x64) with the Phase 4 safety rules.
- The isolation tests that forbid Install actions in the app change to tests
  that require the actions to be gated by catalog authority and eligibility.
- Until a current catalog signed by a trusted key is available, players cannot
  Install or Update. The local development fixture is browse/download-only;
  ownership-safe Uninstall remains available offline.
- Publishing, repository creation, installing development tools, copying the
  games, and launching a game each still need the owner's explicit approval at
  the step.

## Amendment 2026-12-06: built-in production catalog

**Owner decision (2026-12-06, multiple-choice answer "Build in the address").**
The launcher reads the owner's live signed catalog by default:
`https://shyukidev.github.io/cryostation-catalog/catalog.json` on GitHub Pages,
signature at the same path with `.sig` appended, signed with
`cryostation-prod-1`. The address is one named constant,
`ProductionCatalog.Address` in `Launcher.App`.

Until now no catalog address was built in and a catalog was used only with
`--catalog-url`. The project rule "do not edit the catalog URL" protects an
existing address from unapproved changes; adding this one is owner-approved.
Changing it later again needs the owner's approval.

Resolution (`CatalogCommandLine`):

- No catalog option: the built-in address, through the same remote path as
  `--catalog-url` (HTTPS-only validation, production trust roots, normal data
  folder and catalog cache).
- `--catalog-url <https>` replaces it; `--dev-fixture-catalog <dir>` still
  selects the unsigned fixture in the `development` data folder.
- An invalid or repeated catalog option leaves the run without a catalog; it
  never falls back to the built-in address.

**Unchanged:** `CatalogTrustRoots` (no new key), signature verification,
expiry, rollback protection, cache rules, HTTP limits, and every rule that
grants installation authority. The address grants no trust: an unsigned,
expired or wrongly signed document at it gets exactly the treatment any other
remote catalog gets, and only a current signature by a built-in key allows
Install or Update.

**Consequences:** an installed copy started from its shortcut (which passes no
arguments) now requests the catalog and its signature from GitHub Pages when
Browse Mods is first opened, on Refresh or Check for Updates, when a profile
switch needs the signed catalog, and at start if a mod is already installed. Offline, Browse Mods shows the existing "could not be
reached" state and the rest of the launcher works as before. The privacy
policy draft names GitHub Pages as the catalog host. Automated tests never
contact this host.

### Security review fixes (2026-12-06, UML-F7)

A security review of the built-in catalog the same day found that an unsigned
document at the built-in address was accepted on first contact and its
revision cached as the rollback limit, so a later genuine signed catalog with a
lower revision would have been rejected as a rollback (medium, M1). Fixed
without changing trust roots or weakening any check:

- **Signature required for the production address.**
  `CatalogSourceConfiguration.RequiresSignature` is set by `CatalogCommandLine`
  for the built-in default and for `--catalog-url` with the same address (both
  share one cache). Such a source never accepts or caches a document without a
  valid signature (`SignatureRequired`), discards an unsigned cached copy on
  load, and keeps serving a signed cached copy under the existing rules.
  Decision: other `--catalog-url` sources stay allowed to be unsigned (browse
  and download only), so third-party catalogs keep working; the next point
  protects them.
- **Unsigned documents never set the signed rollback limit.** The signature is
  now fetched and verified before the revision check, and a validly signed
  document is compared only with a previously signed one. Unsigned documents
  are still held to any accepted revision.
- **Only 404/410 means "no signature".** `HttpFetchResult.NotFound` marks a
  final 404 or 410; any other failure to read the signature fails the load
  (the previous catalog stays in use) instead of treating the catalog as
  unsigned.
- **Near-miss options** (L1): an argument starting with `--catalog` or
  `--dev-fixture` (also with typographic dashes or `_`) that is not exactly a
  catalog option, such as `--catalog-url=<url>`, leaves the run without a
  catalog and is reported without its value; it never falls back to the
  built-in address.
- **Signature lifetime policy** (L2, owner decision 2026-12-06): production
  signatures are issued for 90 days (signer default, unchanged) and re-signed
  about every 3 months; 400 days stays the technical maximum. Recorded in
  `docs/RELEASE_PROCESS.md` and `docs/CATALOG_FORMAT.md`.
- Documentation (L3, I1, I2, I3/I5): the privacy draft mentions conditional
  requests with the server's ETag; `CATALOG_FORMAT.md` states that the 60 s
  limit applies to the catalog and the signature request separately;
  `Run-Launcher.cmd`, `tools/uia` and `README.md` state that a run without
  catalog arguments uses the production catalog over the network.

Each code fix has a regression test that fails when the fix is reverted
(mutation checks run 2026-12-06). The "Unchanged" list above still holds
except that the production address is now stricter than other remote sources.
