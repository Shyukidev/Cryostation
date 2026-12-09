# Project state

Updated: 2026-12-07

## Current milestone

**UML-F7, F8 and F9 (2026-12-06 to 2026-12-07): implemented and verified as stated per item;
accepted by the owner on 2026-12-07** (F9 for the Skul part; Inscryption x CloverPit stays open,
blocked on the mod's own side). F1 to F5a and F6 were accepted by the owner on 2026-12-06.

- **F7, built-in signed catalog address.** `ProductionCatalog` points at
  `https://shyukidev.github.io/cryostation-catalog/catalog.json` and requires an ES256 signature
  (key `cryostation-prod-1`, 90 days validity); see the ADR 0009 amendment and
  `docs/CATALOG_FORMAT.md`. The signer (`tools/CatalogSigner`) now takes `--published <file>` and
  refuses a lower revision, or the same revision with different bytes, before the passphrase is
  read; it also refuses `--published` naming the catalog file itself (path and file ID). 23 signer
  tests.
- **F8, Shadow Tower Abyss through PCSX2** ([ADR 0014](docs/decisions/0014-launch-ps2-games-through-pcsx2.md)).
  Registration by disc image (`.chd`/`.iso`), PCSX2 path per game, `-batch -- <image>`, image held
  read-only for up to 60 s after the start, one PCSX2 launch at a time. **Native check
  2026-12-07 with the owner's OK per run:** run 2 in the owner's real Cryostation profile (backup
  and SHA-256-verified restore, 15 of 15 files) booted the translated image to its intro movie
  with English subtitles; duplicate launch refused; PCSX2 closed after "Confirm Shutdown" without
  being killed. Run 3 (2026-12-07 12:25, owner OK, Remote Desktop fallback screen) showed the
  full status sequence Starting, Running in PCSX2, **Exited (code 0)** after a 41 s session with
  the intro movie on screen; restore 15 of 15. See ADR 0014 *Phase 3 result*.
- **F9, mod publication** ([ADR 0015](docs/decisions/0015-bepinex-patcher-files.md), accepted
  O1 to O9). UMOD v2 with per-file roots `plugins`/`patchers`; patcher DLLs go to
  `BepInEx\patchers\<modId>\` (at most 16, BepInEx 5.4.21 floor); the installer checks other
  patchers (duplicates refused, unmanaged files counted, case-sensitive folders refused); install,
  update and profile switch show the preloader-patcher notice and bind the confirmation to the
  checked package SHA-256. Native check N1 on the Skul test copy (2026-12-06): BepInEx 5.4.23.6
  loaded the 0.1.6 preloader from `patchers\skul4playercoop`. Security reviews q58-q98 found no
  critical, high or medium issue in the new code; their low findings are fixed.
  New tool `tools/UmodPacker` (`pack --spec --out [--force] [--allow-outside-inputs]`): deterministic
  stored ZIP, checked by the launcher's own reader and inspector, inputs confined to the spec
  folder, symbolic links and network paths refused. A dry run with the stale Skul 0.1.6 dist gave
  637,149 bytes (not a release).
  **Release package (2026-12-07):** Skul4PlayerCoop 0.2.0 (protocol 24, from the Skul chat; DLL
  hashes match Skul-Coop's PROJECT_STATE) packed to `artifacts/catalog-rev3/skul4playercoop-0.2.0.umod`,
  866,812 bytes, SHA-256 `be8d3c00e763e1e27097a61588220a8d21f8f3d10cf783375be4b476f83ff22a`
  (packed twice, same hash; inspector accepted). Repacked the same afternoon from Skul's fixed 0.2.0
  build (commit `3f2fa41`, shield rounding; plugin `a01da5ba…`, preloader `d7cd10c9…`); the first
  package `e7bb5d80…` (plugin `9bbbae45…`) was withdrawn by Skul-Coop and moved to `withdrawn/`. Unsigned draft `artifacts/catalog-rev3/catalog.json`
  (revision 3 = revision 2 + `skul4playercoop` 0.2.0, compatibility `unknown`) is accepted by the
  launcher's catalog reader and by `sign --published` against the live revision 2 (dry run with no
  key; nothing signed). Owner checklist: `artifacts/catalog-rev3/SIGNING_CHECKLIST.md`.
  **Published 2026-12-07:** the owner play-tested Skul 0.2.0, signed the updated revision 3 and
  published it with `artifacts/catalog-rev3/Publish-Revision3.ps1` (owner-run: key picker, hidden
  passphrase, YES before push and mirror; repo commit `cbc8cb7`). Live check by the lead: catalog and
  `.sig` byte-identical to the signed files, signature Valid for `cryostation-prod-1`, revision 3
  supersedes 2, `.umod` 866,812 bytes `be8d3c00…`; `E:\CryostationCatalog` mirrors it (revision 2 in
  `superseded-revision-2`). **Native check N2 passed** (ADR 0015 *Phase 4: native check N2*): install
  through the UI with the patcher notice, preloader and plugin 0.2.0 load in Skul, Verify/Repair/
  Uninstall clean; diagnostics export not verified (harness gap). Inscryption x CloverPit is blocked
  on the mod's own side.
  **Security audit 2026-12-07 (owner-requested, lead)** of this session's code: no critical or high
  finding. M1 (virtual display settings folder writable by all users, trusted by the driver running
  as LOCAL SERVICE) fixed: protected ACL (Administrators/SYSTEM full, Users read), verified write and
  `Logs` creation denied for the user, driver restarted OK. M2 (signer compiled at signing time)
  fixed: pinned signer `artifacts/signer-pinned/20261207-155308`, **pin.json SHA-256
  `c5ceb7a234d4592358f0a10e0ea91f30765181351adb9a97a0127f42dfe30a35`** (9 files, 61 source inputs),
  verify refuses a changed binary and a changed source (both tested); `Publish-Revision3.ps1` signs
  only with it; `docs/RELEASE_PROCESS.md` updated. L1 (elevated installer inputs) fixed: pinned
  driver file hashes and SignPath signer, reparse-point log path refused. L2: publish transcripts
  (user/machine names) deleted. Open: the driver's named-pipe control channel ACL is unchecked.

Verified 2026-12-07 (lead, after the q75 hardening): `dotnet build UniversalModLauncher.sln` 0 warnings,
0 errors; `dotnet test UniversalModLauncher.sln`: **5,517 passed**, 1 opt-in skip (Core 729,
CatalogSigner 31, UmodPacker 137, Catalog 1,497, Infrastructure 1,388, App 1,199, Installers 536);
q75 (ADR 0014 'q75 hardening', reviewed q104): final path queries capped at 3 passes in one shared helper, Critical log for unreadable
saved registrations; 3 mutations caught;
fixtures up to date; no vulnerable packages; Avalonia telemetry imports excluded. Headless visual
catalogue of the new notices: `.claude/visual/catalog/20261207-085059-q97-bullets/` (no native
capture of them). The stored visual baselines were refreshed afterwards (9 shell shots, q103) and the
capture now waits for cross-fades to settle (q102); baseline compare 247/247. The downloads 1-LSB
tolerance region was then removed (mid-fade origin; exact in 8 catalogue and 3 compare-only runs); the
overview backdrop region stays (still flips in compare-only runs). Phase 8 is not authorized.

**Cryostation arctic visual identity: implemented 2026-11-06 at the owner's
request; awaiting owner review.** A visual-only redesign of the existing UI and
an original brand icon ([ADR 0010](docs/decisions/0010-cryostation-arctic-visual-identity.md));
see *Cryostation arctic visual identity* below. Later the same day the owner
supplied a painted Settings mockup, and a **reference restyle** (the ADR's
amendment) moved the shell onto an original painted arctic night with lit
glass panels, the bundled Exo 2 display font and a larger centered logo; it
also awaits owner review. C3 installation wiring is separate and was accepted
by the owner on 2026-11-06. C4 loader installation was accepted by the owner
on 2026-11-06. C5's harmless sample plugin and development fixture are
implemented, verified and accepted by the owner. C6 (local, path-free crash
reports) was accepted by the owner on 2026-11-06.

**C7 technical workflow verified (2026-11-07); owner acceptance pending.**
Both approved copies have loaded the sample through BepInEx. The Skul blocker
was a lost legacy Doorstop Mono search-path setting, now migrated safely by
the installer; no Unity libraries needed replacing. App-driven uninstall
has restored all **610 original files** (224 Inscryption, 386 Skul) by SHA-256,
with zero missing/modified originals and no owned mod/loader records left.
Four Inscryption and five Skul unowned runtime files are preserved. The full
Release build has zero warnings/errors and **2,884 tests pass**. See
[C7 Skul configuration migration and restored copies](#c7-skul-configuration-migration-and-restored-copies-verified-2026-11-07)
for the exact evidence and shared-profile limitations. No game or diagnostic
launcher process remains. C8-C10 remain; Phase 8 is not authorized.

**Remove all mods and diagnostics export (2026-11-27): implemented and headless-verified;
owner review pending.** Two owner-approved player features outside the milestone sequence:
"Remove all mods" on Installed Mods (orchestration over the existing uninstall only) and
"Export diagnostics" on Settings (a local, allowlisted, redacted, size-capped zip). The findings
of the lead's security review (one medium, eight low) were fixed the same day, and the seven
low findings of the follow-up review (L-A to L-G) on 2026-11-28. Debug build
0 warnings/0 errors; **3,195 tests pass**, 1 opt-in skip. Six stored visual-baseline shots
(Installed and Settings at three sizes) differ because the pages gained a control; the baseline
was not refreshed. See
[Remove all mods and diagnostics export](#remove-all-mods-and-diagnostics-export-owner-approved-features-2026-11-27).

**Verify files and repair (2026-11-28): implemented and headless-verified; owner review and the
lead's security review pending.** A third owner-approved player feature outside the milestone
sequence (UML-F3): "Verify files" compares an installed mod or the Cryostation-managed loader with
the ownership records and changes nothing; "Repair" reinstalls a damaged mod through the existing
uninstall and the existing signed-catalog install of the same version. It needed one exception to
the strict uninstall conflicts (a provably absent owned file, repair path only), recorded as an
amendment to ADR 0006. The lead's security review (one medium, five low findings) was fixed the
same day, and the four low items of the re-review after that. Debug build 0 warnings/0 errors;
**3,384 tests pass**, 1 opt-in skip. No stored
visual-baseline shot changed because of it. Not run against the real game copies. See
[Verify files and repair](#verify-files-and-repair-owner-approved-feature-2026-11-28).

**Named profiles (2026-11-28): phase 1 implemented and headless-verified; the lead's security
review found no critical, high or medium issue and its findings are fixed; owner review pending.** A fourth owner-approved player feature outside the milestone
sequence (UML-F4, [ADR 0011](docs/decisions/0011-named-profiles.md); the owner decided D1 to D10
as recommended on 2026-11-28). A profile is a named list per game of pinned releases (mod,
version, package SHA-256) created from the current mods; switching runs the existing uninstall
and install one step after another, verified and checked in advance, with a recorded,
shown and resumable half-switched state. Debug build 0 warnings/0 errors; **3,608 tests pass**,
1 opt-in skip, after the security-review fixes. No stored visual-baseline shot changed because of it. Not run against the real
game copies. See [Named profiles](#named-profiles-owner-approved-feature-2026-11-28).

**Earlier C7 investigation (historical):** the following attempts explain the
diagnosis, not the current completion state. C7 was authorized; the owner-approved Inscryption
and Skul copies were SHA-256 verified against Steam. The hosted signed
revision 2 catalog and sample package were verified. In the isolated launcher
profile, both approved test copies are registered. On 2026-11-07, Cryostation
downloaded the 5,038-byte sample UMOD (SHA-256
`532b545220e52e6ffb8e921882338dfc764c411c82daae14426427bc4be931a9`) and
installed BepInEx 5.4.23.6 plus sample mod 1.0.0 on that copy only. The app
reports the loader installed and the mod up to date; its installation database
records the pinned loader and package hashes. The retained original
`doorstop_config.ini` and `winhttp.dll` backups match their pre-install
baseline hashes. Post-install comparison found 20 new loader/plugin files,
one changed file (`winhttp.dll`), no missing files, and no reparse points.
The Skul copy was subsequently registered and received the pinned loader and
sample mod through Cryostation. One separately
approved launch attempt was made through Cryostation; the app reported
`Exited (code 0)` shortly after start. A subsequent read-only process check
found an `Inscryption.exe` process running from the Steam installation, not
the approved test copy. No process remained under the test-copy path, and no
`BepInEx\LogOutput.log` or game-root `.log` file was present, so the sample
plugin log entry was not verified. The cause of the Steam-path process is
unknown. At the user's direction, I left it running and did not interact with
it. The user later confirmed it was closed, and a subsequent read-only process
check found no Inscryption process. Possible writes by the Steam-launched game
or to its profile remain unknown; no file-write comparison was made. In a second,
separately approved diagnostic, I added `steam_appid.txt` containing only
App ID `1092790` to the approved test copy and launched it once through
Cryostation. Read-only checks about 20 and 35 seconds later found a process
from the test copy and no Steam-install process; the BepInEx log was absent.
The user later confirmed the test-copy process was closed. A read-only check
found no Inscryption process, after which I removed only the diagnostic file.
Rehashing the test copy against its 224-file pre-install baseline found the
expected 20 loader/plugin additions and one changed file (`winhttp.dll`), no
missing files, and no reparse points. No unexpected game-root changes were
found. Subsequent read-only inspection found `doorstop_config.ini` enabled
with its target assembly set to the installed `BepInEx\core\BepInEx.Preloader.dll`;
that assembly and the sample plugin DLL are present, and the plugin hash
matches the installed UMOD. No generated `BepInEx.cfg` or `BepInEx\LogOutput.log`
was present. This does not establish whether Doorstop or BepInEx loaded.
The game copy contains `Assembly-CSharp.dll`, `mscorlib.dll`, the Mono runtime,
and `UnityPlayer.dll`, but no `GameAssembly.dll` or IL2CPP metadata. Its file
layout is consistent with the BepInEx 5 Unity Mono target, but does not prove
the preloader ran. After fresh approval, a third launch through Cryostation
used a temporary `steam_appid.txt`; at 30 seconds, the only Inscryption process
was from the test copy, with no BepInEx log or sample marker. The user closed
it, a follow-up check found no Inscryption process, and I removed only the
diagnostic file. No post-launch inventory comparison was authorized or
performed, so any other test-copy writes from that run are unknown.
With separate authorization, I searched only Inscryption's expected Unity
profile `Player.log` for the exact sample marker. The log exists, but the
marker was not found; no other contents or timestamp were inspected, so its
association with this launch was not established. Possible Steam/profile
writes remain unknown; no file-write comparison was made. Further launches
or game-file changes need fresh approval. Uninstall and restoration remain
separately gated. The launcher remains open on the primary display.
Read-only source tracing confirms the sample plugin's `Awake` logs that exact
marker, the fixture declares the expected plugin destination, and the launcher
defaults an empty working-folder setting to the executable's directory. No
obvious source/package/working-directory mismatch was found. A subsequent
Doorstop diagnostic identified an architecture mismatch: the approved
`Inscryption.exe` is x86, while the installed pinned BepInEx `winhttp.dll` is
x64. During one 35-second Cryostation launch, repeated process-module snapshots
did not show the test-copy proxy loaded; module enumeration reported no errors.
At that stage, Skul runtime had not yet been tested. That Inscryption
diagnostic created no BepInEx, preloader, or game-root output log; the Unity
profile `Player.log` was updated but contained no targeted
Doorstop/BepInEx/preloader/error lines. The user closed the test-copy process,
and I removed only the temporary `steam_appid.txt`. No post-launch inventory
comparison was made, so other game-copy writes are unknown. After owner
approval, x86 loader support was added and the pinned loader was replaced on
the approved Inscryption copy. The latest diagnostic confirmed BepInEx and
the sample plugin loaded. After the user confirmed the game was closed, a
read-only check found no Inscryption process and I removed only the temporary
`steam_appid.txt`. No post-launch inventory comparison was performed. C7
remains incomplete pending a supported Skul loader resolution and separately
gated uninstall/restoration; see the latest Skul diagnostic below.
The first-start
installation-database directory issue is fixed in app composition and its
focused regression test passes. Browse Mods actions were visible on the
primary display; the earlier second-monitor clipping was not reproduced. A
headless regression test checks action bounds at 1280, 900, and 760 px; the
second-monitor case remains unverified.
An earlier launch that overrode only `LOCALAPPDATA`
used the standard Windows profile, initialized an empty installation database
and appended logs; its installation tables have zero rows, the pre-existing
game-library database timestamp is unchanged, and game files were unchanged.
An earlier coordinate click may have reached the unrelated foreground game;
its effect remains unknown. No game input was sent during the second-monitor
UI test. The isolated app is now open on the primary display. Each copy launch
requires separate, immediate approval.

**Earlier Skul runtime failure (2026-11-07; resolved below):** the game-context fix carries
the selected game through Browse and assessment. The signed-catalog flow
installed BepInEx 5.4.23.6 and sample mod 1.0.0 on the approved Skul copy; the
sample DLL SHA-256 is
`556748b139f6673115d8ed5c2a5d9194734cc91717bee6b9c637c9b50dc06fa9`.
The installed proxy and `Skul.exe` are x64. After separate launch approval,
Cryostation launched the approved copy. Its process loaded the copy's
`WINHTTP.dll`, and a game-root preloader log recorded
`TargetInvocationException` wrapping `MissingMethodException` for
`System.Reflection.Module.GetPEKind(...)` in
`BepInEx.Preloader.PreloaderRunner.PreloaderPreMain`, followed by
`Doorstop.Entrypoint.Start()`. A read-only Mono.Cecil inspection found no
`GetPEKind` method in `System.Reflection.Module` in the game's `mscorlib.dll`;
`UnityPlayer.dll` reports version `2020.3.34.10112156`. The enabled Doorstop
configuration targets the installed preloader. This confirms Doorstop reached
the preloader, which failed before BepInEx/chainloader startup; no
`BepInEx\LogOutput.log`, BepInEx configuration, or sample load marker was
produced. See the [BepInEx troubleshooting
guide](https://docs.bepinex.dev/articles/user_guide/troubleshooting.html) for
the role of game-root preloader logs. A
[Skul modding guide](https://github.com/Tobi-Mob/Skul.Mod/blob/master/Docs/Full-Installation-Guide.md)
reports stripped Unity assemblies and recommends matching unstripped
libraries, but names BepInEx 5.4.21 rather than the pinned 5.4.23.6. It was an
unverified lead at this stage. The later offline audit found all 79 alternate
libraries already present in the baseline; the confirmed fix preserves their
existing search-path setting rather than replacing managed game files.

After the user confirmed the process had closed, a read-only process check
found none and I removed only the temporary `steam_appid.txt` containing App
ID `1147560`. Comparing against the saved 386-file pre-install manifest found
407 current files: the 20 expected loader/sample additions plus one preloader
error log, the two expected modified destinations (`doorstop_config.ini` and
`winhttp.dll`), zero missing files, and zero reparse points. No other
path-level differences from that pre-install baseline were found; this was not
a byte-for-byte comparison with an immediate pre-launch snapshot. No process
was stopped and no Steam source or profile data was inspected during that
earlier diagnostic. C7 was incomplete then; the subsequently authorized
configuration fix, runtime verification, and restoration are recorded below.

**Phase 6 is accepted** by the owner (2026-11-05), and the owner confirmed that
Launch Game works for the Steam-found games on their PC. The owner then
authorized two tracks together:
the **sample-mod workflow** and **Phase 7 (public beta readiness)**, with the
product renamed to **Cryostation**. Every decision and the milestone plan
(C0 to C10) are in
[ADR 0009](docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md);
see *Cryostation: sample-mod workflow and beta readiness* below for progress.
Launching each game copy, installing Inno Setup, and creating the public
repository each need the owner's approval at that step. The approved game
copies are complete; C7's hosted signed-catalog prerequisite is now met.
C7's owner-approved transactional backup/restore change for safe pre-existing
loader destination files was implemented and verified on temporary roots on
2026-11-07. The authorized app-driven loader and sample-mod installation on
the Inscryption copy is now verified. The separately approved launch attempt
reported an exit, but a subsequent process check found the Steam-installed
game running instead of the test copy; the expected BepInEx log was absent.
The user later confirmed the process was closed, and a read-only check found
no Inscryption process. Possible writes by the Steam-launched game or to its
profile remain unknown; no file-write comparison was made. Do not retry without fresh,
explicit approval and an agreed safe method. Uninstall and baseline-restoration
verification remain separately gated. Browse Mods action button clipping
needs a separate UI follow-up.

### Previous milestone (Phase 6, accepted 2026-11-05)

**Phase 6 (update checks, dependencies, compatibility, and required games) was
implemented on 2026-11-04.** The owner authorized it on
2026-11-04, together with **Phase 5.1**, two follow-ups from the Phase 5 review.
See *Phase 5.1 and Phase 6* below for milestone status and verification.

Phase 6 itself delivered update checks, dependency resolution, compatibility,
and required-game gating without installation. Under the separately authorized
Cryostation track, C3 now composes the BepInEx plugin installer through the
Core installation contract. Install/Update require a current signed catalog,
a matching completed download, an available supported game root, satisfied
required games, and explicit confirmation. Ownership-safe Uninstall is also
available offline. Development installed-state previews remain display-only
and disable game-changing actions. No real game installation has been changed
or used for installation testing.

**Phase 5 (configurable game launching and process status) is accepted** by the
owner (2026-11-04). Its scope is direct-executable launching only: per-game
arguments, working directory and multiple-instance setting, process start/exit
status, and a launch-options panel. Phase 5.1 added automatic use of a
Steam-found game's usual executable. Phase 5 itself excluded mod installation
and launching with mods, loader installation, Steam URI or emulator launching,
Shadow Tower Abyss launching, stop/kill, and playtime tracking. C3 separately
authorizes BepInEx plugin installation through the isolated Core contract;
loader installation and the real-copy workflow remain later milestones. No
real game was launched during development or testing.

**Phase 4 (first installer) is accepted** by the owner (2026-11-02) after the
Phase 4.1 remediation (see *Phase 4.1 remediation*), with its documented
limitations. The BepInEx 5 plugin backend remains isolated in
`Launcher.Installers`; C3 exposes it only through the Core service contract.
Unsigned and development-fixture catalogs grant no installation authority.
Phase 1 remains complete by owner
acceptance (2026-11-01), and its reviewed UI/design system remains the visual
baseline; Phases 2 and 3 were described by the owner as completed. The
launcher reads a version 1 catalog and downloads verified UMOD packages into
launcher-owned local data. C3 enables gated installation into registered
supported game roots. Under C7, the signed-catalog gate was met and the owner-
approved Inscryption test copy received the pinned loader and sample mod;
package, ownership and file-inventory checks passed. No Steam source
installation was changed. A later C7 diagnostic verified the sample plugin's
runtime log on Inscryption; C7 remains incomplete pending cleanup and the
separately gated uninstall/restoration checks. Publishing remains separately
gated. Read-only discovery has run against the development machine's
Steam configuration, and the owner confirmed on 2026-11-04 that the launcher
finds the Steam installation; the native pickers have not been reviewed.

## Copilot development environment

The owner approved a documentation-only skills integration on 2026-11-01:
two pinned MIT-licensed official .NET skills (`platform-detection` and
`assertion-quality`), eight original project skills, a required UI/UX baseline
workflow, and a license/pattern evaluation of nine reference repositories.
See `docs/DEVELOPMENT_RESOURCES.md` for the inventory, sources, provenance,
discovery instructions, safety gates and validation procedure.

Only selected official skill documents and their license/reference were
downloaded. No reference application source/assets, entire repositories,
runtime dependencies, MCP servers, global tools, settings changes, or new
features were part of that integration. Phase 2 was unapproved at that point;
it has since been separately authorized.
The optional assertion-analysis extension catalog is not installed; its
documented fallback applies. Existing plugin skills were not duplicated.
Fresh-chat skill discovery/automatic invocation has not been verified.

### Verified locally on 2026-11-01 (skills integration)

- All 10 skill files passed YAML parsing (including duplicate-key rejection),
  directory/name and description-length checks, and nonempty/body-size checks.
  The eight project descriptions contain their expected trigger vocabulary
  and every project workflow links the shared approval/safety gates.
- All 75 local document/resource/section links checked in the skill resources,
  development-resources document and README resolve.
- Four imported files (two skills, one reference and the license) match their
  recorded SHA-256 and the exact bytes at the pinned upstream commit.
- All 80 pre-existing source/test/tool files are byte-identical to the
  pre-integration snapshot; no files were added or removed in those areas.
- The telemetry guard, full `dotnet build --no-restore` (zero warnings/errors)
  and `dotnet test --no-build --no-restore` passed: 93 app + 5 infrastructure
  tests. No dependency restore or installation was needed.
- The vault health check passed. Scope and approval gates were reviewed as
  instructions, not tested as a model-enforced security boundary.

Not verified: runtime skill discovery/manual invocation in a fresh VS Code
chat, automatic routing, or future installer/publishing behavior. The optional
upstream assertion-analysis catalog remains absent by design.

## UI redesign

- Five pages: Library, Browse Mods, Downloads, Installed Mods, and Settings.
  Selecting a game opens its overview inside the Library. The sidebar lists
  the three supported games as shortcuts to their overviews. Activating Library
  again returns to the game grid, including by mouse, Enter, or Space.
- A token-based design system (`docs/DESIGN_SYSTEM.md`): originally one brass
  accent on graphite (since 2026-11-06, the Cryostation arctic palette with one
  ice accent; ADR 0010), small radii, line icons, reusable control themes, and
  custom controls for artwork, status, empty states, and adaptive grids. ADR
  0003 records the decisions.
- Original procedural placeholder art for each game, generated by
  `tools/placeholder-art` (`docs/ARTWORK.md`). No game, Steam, or internet
  artwork is read or bundled.
- The preview library source reports every game as not detected, with no mods
  or updates. Launching, update checks, and locating a game are disabled with
  an explanation. Browse Mods, the overview, and Back work.
- The sidebar collapses to a 72 px icon rail at window widths of 1000 px and
  below; the overview stacks its columns below 940 px and switches to icon
  buttons below 880 px.

## Verified locally on 2026-11-01 (UI redesign)

- `dotnet restore --locked-mode`, the telemetry-import guard, and
  `dotnet build --no-restore` passed with zero warnings and zero errors.
- Initial `dotnet test --no-build` passed three consecutive times: 74 app cases
  (navigation, strings, controls, artwork, headless rendering, and layout at
  several window widths) and 5 infrastructure cases.
- Screenshots of the running app were reviewed for every page, the three game
  overviews, and window widths of 1280, 1030, 1010, and 900 px. The review
  found that the overview's action buttons overflowed between roughly 900 and
  1130 px; this was fixed and is covered by a layout test.
- An earlier test was flaky because it created an Avalonia control on a
  thread-pool thread while headless tests ran in parallel. It now runs on the
  headless UI thread.
- Follow-up navigation repair: assigning the already selected Library page
  now closes the overview and notifies the content/header/shortcut bindings.
  Mouse and Enter/Space activation use this same route; changing games does
  not briefly return to the grid. The prior pointer-only workaround did not
  fix the view-model route or keyboard activation.
- Added 19 regression cases. Seven reproduced the missing route/keyboard
  behavior before the fix. The updated full build passes with zero warnings
  and errors; all 98 tests pass (93 app, 5 infrastructure). The telemetry-import
  guard also passes. Headless input tests cover 1280 x 800 and 760 x 540.
- The final native app passed targeted Win32 mouse/key input plus Windows UI
  Automation assertions: Inscryption -> Library by click, Skul -> Library by
  Enter, and Shadow Tower Abyss -> Library by Space, at both normal and
  minimum-size requests. Each return restored the grid/header and cleared the
  game shortcut selection. All five pages and three overviews were captured
  and reviewed; the owned process exited normally.
  At 96 DPI, requested outer sizes 1280 x 800 and 760 x 540 produced client
  areas 1264 x 792 and 762 x 579 respectively (Windows clamps the latter).
  Exact 760 x 540 client behavior remains headless-tested, not native-verified.

Not verified for the redesign: hover and pointer states with a real pointer,
Windows 10 rendering, high-contrast themes, and screen readers.

## Cryostation arctic visual identity (2026-11-06; awaiting owner review)

The owner requested a premium futuristic arctic redesign to match a new icon
(midnight navy, icy blue and cyan, subtle violet, crystalline details, soft
glows, restrained glass, no excessive neon) and an original icon; the attached
image was a reference only. Decisions are in
[ADR 0010](docs/decisions/0010-cryostation-arctic-visual-identity.md); values
are in `docs/DESIGN_SYSTEM.md`.

- Visual only: layout, navigation, view models, bindings, element names,
  AutomationIds, control sizes, type scale and responsive thresholds are
  unchanged, and every existing token key is kept. No dependency was added.
- Changed: `Styles/Tokens.axaml`, `Styles/Icons.axaml` (adds `Shape.Crystal`),
  `Styles/ControlThemes.axaml`, `Styles/Styles.axaml`,
  `Styles/WindowChrome.axaml`, `App.axaml`, `MainWindow.axaml` (backdrop and
  brand lockup), `Views/SettingsView.axaml` (About icon),
  `Views/GameOverviewView.axaml` (hero fade mask), `Launcher.App.csproj`
  (application icon, `Assets` resources, `InternalsVisibleTo` for the app
  tests), `Controls/ArtworkImage.cs`, `tests/Launcher.App.Tests/ArtworkTests.cs`,
  `tools/placeholder-art/scene_neutral.py` and the regenerated neutral section
  of `Artwork/PlaceholderArtwork.axaml`.
- Added: `tools/brand-icon/generate_brand_icon.py` (standard library only,
  deterministic, `--check`), `Assets/Cryostation.ico` (16 to 256 px) and
  `Artwork/BrandArtwork.axaml` (`Image.BrandIcon`, `.Compact`).
- Fixed a pre-existing artwork bug found by native screenshots at 125 %
  scaling: `ArtworkImage` created its raster at the display DPI, so only the
  top-left 80 % was drawn (cropped art, truncated scrims, a seam at the hero's
  bottom). The raster is now created at 96 DPI with the physical pixel size
  under a scale transform. `ScaledRasterShowsTheWholeCropAndScrim` failed
  against the old logic ("Expected #ffc8285a but the rendered pixel was
  #ff4080c0") and passes after the fix; `RasterCoversEveryPhysicalPixel` adds
  four size cases.
- The hero now fades into the backdrop through `Brush.Mask.FadeBottom`; pixel
  sampling at 125 % shows a smooth ramp from `#0D101A` to the backdrop's
  `#09111D`, with no step.
- The neutral fallback art is now arctic. A first draft's central shard
  resembled a well-known cryptocurrency logo, so it was replaced with a
  hexagonal quartz column. The generator reproduced the previous file
  byte-identically before the change; afterwards only the `Artwork.Neutral`
  section differs.

Verified locally on 2026-11-06:

- `dotnet build -c Release --no-incremental`: 13 projects, 0 warnings, 0
  errors. `dotnet test -c Release`: 2,767 passed (Core 370, Catalog 1,408,
  Infrastructure 613, App 264, Installers 112), 0 failed, 0 skipped. Removing
  the unused `Shadow.Panel` token afterwards was followed by a Release build
  (0 warnings, 0 errors) and six more full-suite runs. Five passed with the
  same counts; one had one intermittent failure in `Launcher.Installers.Tests`
  (111 of 112 passed). The console filter lost that test's name, and the
  failure did not reproduce in four further full runs or in an Installers-only
  run. That project references only Infrastructure, Installers and the crash
  host, not the App or its styles, so this redesign cannot have caused it. The
  failing test and its cause are unknown (UNVERIFIED, likely timing under
  parallel load). The reference restyle below later named an intermittent
  Installers failure; whether it was the same test is unknown.
- Telemetry guard passed; `generate_brand_icon.py --check` up to date;
  `generate_development_catalog.py --check` up to date (10 files);
  `dotnet list package --vulnerable --include-transitive` reports no
  vulnerable packages in all 13 projects.
- Computed WCAG 2 contrast: primary, secondary and tertiary text at least
  4.5:1 on every surface and control (tertiary 4.71:1 on `ControlHover`, the
  tightest case); accent 10.9:1 on the canvas; the accent foreground at least
  6.4:1 on every primary-button gradient stop.
- Native screenshots of the isolated Release app (private TEMP profile,
  development fixture catalog and `--dev-installed-state`) were reviewed for
  all five pages, Settings About, mod details and the three game overviews at
  a 1264 x 792 px client (about 1011 x 634 DIP at 125 % scaling), one overview
  at 96 DPI on a second monitor (1266 DIP wide), and client widths of about
  761, 887, 987 and 1087 DIP at 125 %. An earlier set of "900 px" captures
  turned out to be clamped to the minimum width and is not counted as 900 px
  evidence.

Not verified: hover with a real pointer, Windows 10, high-contrast themes,
screen readers, a clean machine, and on-screen (rather than computed)
contrast. The owner has not reviewed the new identity.

### Reference restyle (2026-11-06; awaiting owner review)

The owner supplied a painted arctic-fantasy mockup of the Settings page
(`7a7bae73-7bd7-4a44-a79b-b38b6fcd870e.png`, untracked in the repository root
and left unchanged) and asked for the launcher to look as similar as possible
while keeping the logo. In the question form the owner chose: generated
backdrop art, the mockup's level of decoration, a larger logo centered above
"CRYOSTATION / MOD LAUNCHER", the bundled Exo 2 font, and a short sidebar
footer pill with an information tooltip. Decisions are in the
[ADR 0010 amendment](docs/decisions/0010-cryostation-arctic-visual-identity.md#amendment-2026-11-06-reference-restyle);
the art and font provenance is in
[ARTWORK.md](docs/ARTWORK.md#shell-backdrop).

- Visual only. View models gained one display string (`ScopeNoticeShort`,
  "Game discovery is read-only.", with the full scope notice as its tooltip);
  navigation, bindings, AutomationIds, commands and workflows are unchanged.
  No package was added.
- Added: `Assets/Backdrop/` (`Backdrop.png` 1536 x 1024 and the
  `CrystalsEdge.png` / `CrystalsCorner.png` overlays, original AI-generated
  paintings approved by the owner), `Assets/Fonts/` (Exo 2 Medium, SemiBold and
  Bold 2.001 with `OFL.txt`), `Controls/CrystalBlade.cs` and
  `tools/backdrop-art/prepare_backdrop_art.py` (standard library only).
- Changed: `Styles/Tokens.axaml`, `Styles/Styles.axaml`,
  `Styles/ControlThemes.axaml`, `Styles/Icons.axaml`, `MainWindow.axaml`
  (backdrop, scrims, crystals, large brand, page header, scope pill, height
  queries), the Library, Browse Mods, Downloads, Installed Mods, Settings, mod
  details and game overview views (section headings, glass panels, capped
  left-aligned columns), `Resources/AppStrings.cs`, `Resources/Strings.resx`,
  `ViewModels/MainWindowViewModel.cs`, and `tests/Launcher.App.Tests/ControlTests.cs`
  (`DisplayFontResolvesToTheBundledExo2` for weights 500, 600 and 700, and
  `CrystalBladeOutlineIsAPointedHexagonWithAClampedBevel`).
  Docs: `docs/DESIGN_SYSTEM.md`, `docs/ARTWORK.md`, ADR 0010, the
  `uml-ui-ux-baseline` skill, `ROADMAP.md` and this file.
- Removed tokens, unreferenced anywhere: `Brush.Indicator`, `Brush.Selection`,
  `Shadow.Glow.Indicator` and the three `Brush.Backdrop.*` light brushes.
  `Radius.Panel` is now 10 and `Size.NavItem` 42.
- A first draft let the painting show through the panels too much; glass
  opacity was raised to 94 % to 90 % so that tertiary text keeps 4.5:1 even
  over pure white. Page descriptions and page-level empty states gained a dark
  legibility halo after native captures at 762 px showed them crossing bright
  parts of the painting.

Verified locally on 2026-11-06, after the last source change:

- `dotnet build -c Release --no-incremental`: 13 projects, 0 warnings, 0
  errors. `dotnet test -c Release --no-build`: 2,771 passed (Core 370, Catalog
  1,408, Infrastructure 613, App 268, Installers 112), 0 failed, 0 skipped.
- One earlier full run in this pass failed one Installers test:
  `BepInExInstallerTargetIdentityTests.UnrecoverableTransaction_BlocksTheOtherGameIdUntilRepaired`
  threw an `IOException` (file in use by another process) reading a `.bak`
  backup immediately after the crash host was killed and awaited. It passed
  three times alone and the Installers project passed 112 of 112 three times;
  the full run above passed. The Installers tests do not reference the App.
  The other handle's owner is UNVERIFIED (possibly an antivirus scan of the
  freshly written file); the test was not changed. A bounded retry or a
  diagnostic for that read is a candidate for later Installers work.
- Telemetry guard passed; `generate_brand_icon.py --check` up to date;
  `generate_development_catalog.py --check` up to date (10 files);
  `dotnet list package --vulnerable --include-transitive` reports no
  vulnerable packages in all 13 projects.
- Contrast: glass panels computed over pure white give primary text at least
  12.4:1, secondary 6.9:1, tertiary 4.64:1, headings 8.0:1 and the accent
  7.8:1; over the dark canvas color instead, tertiary text on glass is 5.64:1
  to 6.07:1. The sidebar
  glass was measured in native captures (background luminance at most 0.017
  between rows), giving secondary labels about 7.5:1 and headings about 9.7:1.
- Native captures of the isolated Release app at 100 % scaling were reviewed:
  all five pages, mod details and the overviews at 1574 x 804 px; client sizes
  1286 x 773, 1286 x 683, 1286 x 633, 1286 x 572, 1086 x 753, 946 x 713,
  774 x 653 and 762 x 633 px for the large/compact brand, the crystal hide, the
  icon rail and narrow columns.
- Ten transparent pixels in the Inscryption overview hero capture at
  1574 x 804 sit on near-black seams of the art; they are most likely the
  development machine's RGB(13,11,12) capture quirk (hypothesis; see the
  design system's known limitations).

Not verified in this pass: hover with a real pointer, Windows 10,
high-contrast themes, screen readers, scaling other than 100 %, and a clean
machine. The owner has not reviewed the reference restyle. The build embeds
Exo 2's `OFL.txt` as a resource; since the C8 preparation (2026-11-27) the
full text also ships as the readable `THIRD-PARTY-NOTICES.txt` (see
`docs/ARTWORK.md`, *Display font*).

## Cryostation: sample-mod workflow and beta readiness

Authorized by the owner on 2026-11-05;
[ADR 0009](docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md)
records the decisions and milestones C0 to C10.

| Milestone | Status |
|---|---|
| C0 Baseline | done 2026-11-05: SHA-256 manifest of 324 files; clean Release build of 12 projects with 0 warnings and 0 errors; 2,686 tests passed, 0 failed, 0 skipped |
| C1 Name and license | done 2026-11-05: window title, sidebar wordmark (MOD LAUNCHER / Cryostation), Settings name, `Run-Launcher.cmd` messages, HTTP User-Agent `Cryostation/<version>`, and assembly Product/Company/Copyright metadata; MIT `LICENSE` (Copyright (c) 2026 Shyukidev). App-data folder and `Launcher.*` names unchanged. Release build 0 warnings/errors; SecureHttpClient 86 and App 256 tests passed; native 1280 px screenshot reviewed |
| C2 Signed catalogs | done 2026-11-05: detached ES256 `.sig` document (`CatalogSignatures`, format in `docs/CATALOG_FORMAT.md`), verified against embedded `CatalogTrustRoots` on every fetch, 304, and cache load; only a valid signature gives `Signed` trust and install authority; an invalid newer catalog keeps the previous one, and a signed catalog is never downgraded to unsigned. Owner-generated public key `cryostation-prod-1` is embedded; its encrypted private key remains owner-held and is not in the repository. Offline owner tool `tools/CatalogSigner` (`keygen`, `sign`, `verify`) smoke-tested in a temp folder. After embedding the key: CatalogSignatureTests 36 passed, Infrastructure catalog-signature tests 15 passed, full Release suite 2,745 passed (Core 369, Catalog 1,408, Infrastructure 607, App 256, Installers 105), 0 failed, 0 skipped; Release solution build 0 warnings/errors; telemetry guard passed. No real catalog host or catalog signed with the production key has been tested |
| C3 Installation wiring | accepted by the owner 2026-11-06; Release verification passed 2026-11-05 |
| C4 Loader installation | accepted by the owner 2026-11-06; verified against temporary roots |
| C5 Sample plugin | implemented, verified and owner-accepted 2026-11-06 |
| C6 Crash reports | implemented, verified and owner-accepted 2026-11-06 |
| C7 Real-copy workflow | authorized 2026-11-06; approved game copies made and hash-verified; signed catalog required before install; each launch separately gated; technically verified 2026-11-07, owner acceptance pending (checklist: `.claude/autodev/C7-ACCEPTANCE-CHECKLIST.md`) |
| C8 Packaging (approval) | prepared 2026-11-27: Inno Setup script, publish layout and readable license notices; setup.exe built, silently installed/uninstalled and started once on the dev PC on 2026-11-27 (Inno Setup 6.7.3, owner-approved); hardened setup 1.0.1 rechecked 2026-12-07 (upgrade, refusals, signed start, uninstall: 44/44 OK); owner acceptance pending; see *C8 packaging preparation* and *C8 recheck* |
| C9 Publishing preparation | C9 complete 2026-12-08: public repository https://github.com/Shyukidev/Cryostation (owner-named, pushed on the owner's go), hosted CI green (run 48174438843), privacy text owner-approved; see *C9 completion* |
| C10 Final verification | pending |

### C8 packaging preparation (2026-11-27)

**C8 prepared; setup.exe built, silently installed/uninstalled and started once on the dev PC on 2026-11-27 (Inno Setup 6.7.3, owner-approved); owner acceptance pending.**
C7 owner acceptance is still pending, so C8 is not recorded as accepted or
complete. Details, decisions and the defensive install/uninstall self-check:
[docs/RELEASE_PROCESS.md](docs/RELEASE_PROCESS.md#packaging-c8).

- `packaging/Cryostation.iss` (Inno Setup 6): per-user install
  (`PrivilegesRequired=lowest`, `%LOCALAPPDATA%\Programs\Cryostation`), x64
  Windows only, packages only the Launcher.App publish output (Windows x64
  native assets, no `.pdb`), `THIRD-PARTY-NOTICES.txt` and the brand icon; a
  .NET 10 runtime presence check that never downloads; no registry, delete,
  environment or uninstall-run sections, so uninstall keeps
  `%LOCALAPPDATA%\UniversalModLauncher` (including `installations.db`) and
  every game folder.
- `tools/packaging/Publish-Cryostation.ps1`: framework-dependent Release
  publish into the git-ignored `artifacts\publish\Launcher.App`. Run on
  2026-11-27: 117 files, 628,651,663 bytes (all platforms, with symbols); the
  script selects 52 files, 36,808,593 bytes. `Launcher.App.dll` version
  1.0.0.0; runtime configuration `Microsoft.NETCore.App` 10.0.0.
- `THIRD-PARTY-NOTICES.txt`: MIT `LICENSE` and the full Exo 2 OFL 1.1 text,
  verbatim; copied by `Launcher.App.csproj` to build and publish output
  (publish copy SHA-256 equals the repository file). Notices for the bundled
  NuGet libraries are still missing and belong to C9.
- `tests/Launcher.App.Tests/PackagingTests.cs` (5 tests): verbatim license
  texts, the copied notices file and the script's per-user, publish-only and
  no-delete shape. A deliberate perturbation of the script and the notices
  made 3 of them fail; the files were restored byte-identically.
- Verification 2026-11-27: `.\tools\Assert-NoBuildTelemetry.ps1` passed;
  `dotnet build UniversalModLauncher.sln -c Release --no-restore` and
  `dotnet build UniversalModLauncher.sln` 0 warnings, 0 errors;
  `dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore`
  and `dotnet test UniversalModLauncher.sln` each **2,925 passed, 1 skipped,
  0 failed** (Core 372, Catalog 1,411, Infrastructure 635, App 332 + 1 skipped,
  Installers 175; the skip is the opt-in stored visual-baseline test that
  runs only with `CRYOSTATION_VISUAL_COMPARE=1`); fixture and brand-icon
  `--check` up to date; no vulnerable packages.
- Security hardening 2026-11-27 after a `security-reviewer` pass (four LOW
  findings): the publish script probes every path component with
  `[System.IO.File]::GetAttributes` (also sees dangling junctions) before the
  delete, before `dotnet publish` and after it, refuses any reparse point in
  the output, and writes `artifacts\publish\Launcher.App.manifest.json`
  (Release; path, SHA-256 and size per file) beside the packaged folder; the
  `.iss` has an `#error` gate on that manifest, stopgap `Excludes`
  (`*.log,*.env,*.user,*.bak,appsettings.Development.json`),
  `DisableDirPage=yes`, an `InitializeSetup` refusal when started elevated, and
  `Check: not IsAdmin` on the post-install launch. `PackagingTests` now has 12
  tests (7 new, incl. 3 that run a temp copy of the script against a dangling
  or live junction); breaking the reparse check and the `.iss` guards made 5
  fail, and the files were restored byte-identically (`fc /b`). Publish run:
  117 files, 628,651,663 bytes, manifest 117 entries, all hashes and sizes
  re-checked equal. `dotnet build UniversalModLauncher.sln` 0 warnings, 0
  errors; `dotnet test UniversalModLauncher.sln` **2,932 passed, 1 skipped, 0
  failed** (App 339 + 1 skipped).
- **setup.exe built and silently installed/uninstalled on the dev PC
  (UML-G3B, 2026-11-27, owner-approved).** Luc approved installing Inno Setup 6
  per-user and kept per-user + framework-dependent. `winget install --id
  JRSoftware.InnoSetup --exact --version 6.7.3 --scope user` (installer hash
  verified by winget) → `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`.
  - Manifest gate: with the manifest renamed away ISCC stopped with exit 2
    ("The publish manifest is missing ...").
  - Final build after the UML-G4A notices: `Publish-Cryostation.ps1` (117
    files, 628,887,674 bytes, manifest written), then `ISCC.exe
    packaging\Cryostation.iss` exit 0 → `artifacts\installer\Cryostation-Setup-1.0.0.0.exe`,
    14,595,104 bytes, SHA-256
    `D31B3F8B1009DA64EC833BA38A3E595BF68FC99A272A7D25EE6FCBD34DCD4B2F`
    (Inno embeds a timestamp, so rebuilds differ). 52 files packed, no
    `.pdb`; `runtimes\` holds only `win-x64\native` (the `\runtimes` exclude
    does exclude the other RID trees).
  - `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` install, not elevated, run
    twice (before and after the notices update): exit 0; 52 files in
    `%LOCALAPPDATA%\Programs\Cryostation`, all SHA-256-equal to the publish
    output, `THIRD-PARTY-NOTICES.txt` present (242,739 bytes); Start-menu
    group with app and notices shortcuts; HKCU uninstall key
    `{4DBC6380-D117-4FE3-8DF6-C822FC0E00E0}_is1`, version 1.0.0.0. Silent
    uninstall: exit 0; program folder, Start-menu group and key removed;
    `%LOCALAPPDATA%\UniversalModLauncher` 13 files before and after, 0
    path/size/SHA-256 differences.
  - Evidence: `.claude/autodev/C8-G3B-evidence.md` (git-excluded).
  - Launcher start from the installed copy (2026-11-27, under the owner's
    general approval, after a hash-verified copy of the data folder to
    `D:\General Files\Claude Backups\Cryostation-AppData\20261127-103240-pre-launch-test`):
    window "Cryostation" opened and responded; `Launcher.App.dll`,
    `libSkiaSharp` and `e_sqlite3` loaded from the installed folder
    (`runtimes\win-x64\native`), so the other RID folders are not needed;
    `CloseMainWindow` → exit code 0. The run wrote nothing into the install
    folder. Data folder afterwards: both databases and lock files
    byte-identical; one new 320-byte log for the day (2 lines, no warning or
    error) and the oldest log (2026-11-01) removed by the app's own log
    retention. Uninstall afterwards: exit 0, folder removed. Not a UI review:
    the console session was disconnected, nothing was looked at.
- Not verified: the interactive
  wizard, the elevated-start refusal, an upgrade from an older version, the
  runtime check on a machine without .NET 10, clean machine, Windows 10.
  C7 acceptance (UML-G1) is still pending, so C8 is not recorded as accepted.

### C8 recheck: hardened setup 1.0.1 (UML-G3B, 2026-12-07)

- Owner approval 2026-12-07 ("Rebuild setup + recheck"); installer audit
  fixes chosen by the owner (all), versioning = SemVer, next 1.0.1.
- Changes: `packaging\Build-Setup.ps1` (manifest-verified staging copy,
  checks before and after ISCC, `.record.json`), `Cryostation.iss` (only
  `{autopf}\Cryostation`, junction/link refusal, downgrade guard with
  orphaned-key handling, `[Code]` stale-file sweep only after a registered
  prior install, `WorkingDir`), `Directory.Build.props` `<Version>1.0.1`.
  Two `security-reviewer` passes; all Low findings fixed. Details in
  `docs\RELEASE_PROCESS.md` *Packaging (C8)*.
- Gates: Release build 0 warnings/0 errors; `dotnet test
  UniversalModLauncher.sln -c Release --no-build` 5,581 passed + 1 opt-in
  skip (CatalogSigner 34, Core 729, UmodPacker 137, Catalog 1,503,
  Infrastructure 1,432, App 1,210 + 1 skip, Installers 536); telemetry guard
  passed; `Publish-Cryostation.ps1` exit 0 (117 files, 630,062,630 bytes,
  Launcher.App.dll 1.0.1.0).
- Setup: `artifacts\installer\Cryostation-Setup-1.0.1.exe`, 14,816,205 bytes,
  SHA-256 `99c83b7aa2f58c43cd954dad81fa3ea462aead8e4b79058623888d7f8a01f142`.
- Scripted native run on the dev PC (`.claude\visual\native\Check-C8-Setup.ps1`,
  run `c8-20261207-171328`, 44 checks OK, exit 0): record matches; real data
  folder backed up and unchanged (15 files); old 1.0.0.0 installed, upgraded
  silently to 1.0.1 (52/52 payload files equal to the publish output,
  planted stale files and folder removed, no .pdb, win-x64 only, notices and
  Start-menu shortcut with working folder present); refusals observed: junction
  inside the program folder (exit 7, canary intact), `/DIR=` (exit 7),
  downgrade probe 1.0.0 (exit 1), version and files unchanged each time;
  installed app started in an isolated profile on the test screen, Browse
  Mods loaded revision 3 from shyukidev.github.io with 2 mods, Trust Signed
  (screenshot reviewed); silent uninstall removed files, Start-menu group and
  uninstall key. Two earlier runs failed on harness bugs (PowerShell 5.1
  `.Count` on empty results; the catalog loads only when Browse Mods opens),
  both fixed.
- Not verified: interactive wizard, elevated-start refusal, orphaned-key path,
  a first install into an existing unregistered folder, machine without .NET
  10, clean machine, Windows 10, code signing (owner decision before a public
  setup). C8 is still not recorded as accepted (owner acceptance, C7 pending).

### Trail of Bits audits and fixes (UML-SEC-TOB, 2026-12-07)

- Owner request: /insecure-defaults:audit, sharp-edges, differential-review,
  variant-analysis and supply-chain-risk-auditor. Reports in
  `.claude\autodev\audits\tob-20261207\` (five audits, fix-round review,
  final-batch review). The owner chose all fixes.
- Fixed (summary; details in `docs\RELEASE_PROCESS.md` and the audit files):
  - Signing chain:
    - The signer is pinned and built from a private copy under
      `%LOCALAPPDATA%` with a clean environment and a private TEMP.
    - Root handle without delete sharing, with file-ID and final-path checks.
    - Pin privacy check; pin.json requires sourceHashVersion 2 and
      `private-copy`.
    - Owner scripts verify the git, gh and Git Credential Manager signatures.
  - Catalog publishing (Publish-Revision3):
    - Works in a protected LocalAppData folder.
    - git runs with hooks and fsmonitor off, no system or global config,
      and https as the only protocol with no redirects.
    - The pushed commit's tree is re-checked after YES.
    - Mirror files are written from the hashed bytes.
  - Release folders locked by `tools\security\Protect-ReleaseFolders.ps1`
    (repository root and release folders: owner, SYSTEM and Administrators
    only).
  - Setup build (Build-Setup):
    - Private TEMP before Add-Type; ISCC with an allow-listed environment
      and a timeout.
    - Pinned ISPPBuiltins.iss and Default.isl.
    - Staged .iss, icon and manifest; output-folder privacy check.
  - NuGet: `<clear/>` plus source mapping, locked restore, SDK pinned to
    10.0.404; patch updates (Avalonia 12.1.6, Extensions/Sqlite 10.0.15,
    Serilog 4.4.2).
  - App:
    - Misuse-proof catalog trust (VerifiedCatalogSignature, per-key policy).
    - VerifiedWorkspace type; install-path parity; atomic entry cache.
    - Game environment scrub (DOTNET_ROOT*, ADDITIONAL_DEPS, SHARED_STORE,
      in addition to the earlier list).
    - Storage-failure text.
  - Tests that run scripts or executables use a private
    `%LOCALAPPDATA%\cryostation-test-<guid>` folder. The shared %TEMP%
    gives the CodexSandboxUsers group and an unidentified SID Modify rights.
- Gates (lead, 2026-12-07 night):
  - Release build: 0 warnings, 0 errors.
  - `dotnet test UniversalModLauncher.sln -c Release --no-build`: 5,725
    passed + 1 opt-in skip.

    | Project | Passed |
    |---|---|
    | CatalogSigner | 39 |
    | Core | 729 |
    | UmodPacker | 137 |
    | Catalog | 1,512 |
    | Infrastructure | 1,528 |
    | App | 1,235 + 1 skip |
    | Installers | 545 |

  - Telemetry guard passed.
- Signer re-pinned: `artifacts\signer-pinned\20261207-232649`, 62 source
  inputs, source tree `5813e89e...a482`, Verify passed. pin.json SHA-256
  `08212efadd669d89a1fdddac4a744dc48cff77081cd109765b5a98f270a955fa`
  (the owner keeps it outside the workspace). The constants were pasted into
  both owner scripts; Parse-Check passed.
- `Publish-Cryostation.ps1`: exit 0, 117 files, 630,054,628 bytes.
- `Build-Setup.ps1 -Force`: exit 0, `Cryostation-Setup-1.0.1.exe`,
  14,830,745 bytes, SHA-256
  `1298288b43318887145448b5216a83a7b6386bf0cd114360158b9525762a36da`.
  First real ISCC run with the restricted environment. Tamper test: a copy of
  Inno Setup with a changed ISPPBuiltins.iss was refused (exit 1).
- `Check-C8-Setup.ps1` run `c8-tob-2328`: 48 OK, 0 failures, exit 0.
  - Upgrade 1.0.0.0 to 1.0.1.
  - Refusals: junction, /DIR, downgrade.
  - Installed app loaded revision 3, Trust Signed (screenshot reviewed).
  - Uninstall clean; real data unchanged.
- Verified 2026-12-07 night: the Publish-Revision3 git settings work against
  GitHub. A scratch script used the same `-c` list and environment, with
  `GCM_INTERACTIVE=never` and a private work folder.
  - Signatures valid; no config source outside the command line.
  - `ls-remote` main = `fcdfe4d`; shallow clone ok.
  - `push --dry-run` to the push URL: exit 0, `[up to date]`, authenticated
    via the credential manager helper without a prompt.
  - The remote is unchanged.
- Not verified:
  - A real (non-dry-run) catalog push with the new git settings (credential manager helper
    passed via `-c`, `http.followRedirects=false`). If it fails, the script
    falls back to the manual upload.
  - Behaviour of a planted `C:\ProgramData\Git\config` (the folder is
    absent; with the script environment git lists only the repository
    config).
- Open owner decisions:
  - Done 2026-12-07 (owner choice "Lock workspace folder"):
    - Authenticated Users lost DELETE on `E:\Copilot Proj` itself. The DACL
      is now explicit and protected, with the same inheritable rules for the
      children and a this-folder-only FullControl rule for the owner.
    - Children are unchanged; the repository stays private.
    - The ancestor warnings now return 0 in Pin, Publish and Build-Setup;
      DELETE on a volume root is no longer reported.
    - 36 script tests pass; Build-Setup -VerifyOnly exit 0.
  - Decided 2026-12-07 (owner):
    - Add an offline backup key `cryostation-backup-1`. Pending: the owner
      runs `keygen`, keeps the private key offline and sends the public key;
      then it becomes a second trust root.
    - Key removal is announced through a GitHub notice (Releases page and
      catalog site), with no in-app update check.
    - No code signing for the beta.
    - Install scope stays per-user.

### Offline backup signing key and key retirement (2026-12-08)

- On 2026-12-08 the owner generated `cryostation-backup-1` offline with the
  pinned signer's `keygen`; only its public key was shared. It is the second
  entry in `CatalogTrustRoots.Production`.
- Owner decision "Backup retires prod key": once a launcher has accepted one
  valid catalog signed by `cryostation-backup-1`, it refuses
  `cryostation-prod-1` for good. This is per data folder, and
  `CatalogTrustRoots.Retirements` declares the relation. A retired key's:
  - signatures are refused (`KeyRetired` / `SigningKeyRetired`);
  - record no longer sets the rollback floor;
  - cached or session copies lose install authority, including in windows
    opened earlier (re-checked on every load and before every trust answer).
- How damaged or missing records are handled:
  - A damaged or unreadable backup record still retires prod-1.
  - A damaged backup record is repaired only when that is bounded (by the
    cache, or IssuedAt ≥ the record's write time minus skew).
  - A link, junction or folder at the record path is refused.
- Signer:
  - It warns before signing with the backup key.
  - It refuses to sign with prod-1 when the live signature (`--published-signature`,
    also required with `--no-published-check`) is backup-signed, expired or
    not valid.
  - The owner script Publish-Revision3 downloads `catalog.json.sig` and stops
    if it is backup-signed.
- Reviews: the first review gave 1 Medium (a stolen prod-1 keeps winning;
  resolved by the owner's retirement decision); then 1 Medium + 3 Low, then
  4 Low, all fixed. The final review found no Medium or higher. Accepted
  residual Lows:
  - the advice text does not mention links;
  - a check-then-open gap and a linked `signed-revisions` folder that is
    followed when the record exists (both need local write access);
  - the 5-minute skew window in the repair bound;
  - `--no-published-check` proves only that the live signature is unexpired.
- Gates (lead, 2026-12-08):
  - Release build: 0 warnings, 0 errors.
  - `dotnet test UniversalModLauncher.sln -c Release --no-build`: 5,804
    passed + 1 opt-in skip.

    | Project | Passed |
    |---|---|
    | CatalogSigner | 52 |
    | Core | 729 |
    | UmodPacker | 137 |
    | Catalog | 1,513 |
    | Infrastructure | 1,591 |
    | App | 1,237 + 1 skip |
    | Installers | 545 |

  - Telemetry guard OK.
- Signer re-pinned: `artifacts\signer-pinned\20261208-012136`, 63 inputs,
  Verify OK. pin.json SHA-256
  `6bd8d19b9a9aaa9f57bbd852768374d56879d6c86022597855d176cc4b82e76a` (the
  owner keeps it outside the workspace). Constants spliced into both owner
  scripts; Parse-Check OK.
- Publish: 117 files, 630,084,312 bytes.
- Setup `Cryostation-Setup-1.0.1.exe`: 14,838,392 bytes, SHA-256
  `c64458ef69dd9c23028561b6e1852debd0e188a2fdf5ce2cfaa718116dc56aa3`. It
  includes O7 and the backup key.
- `Check-C8-Setup.ps1` run `c8-backup-0122`: 48 OK, 0 failures; Trust Signed
  on the live revision 3; screenshot reviewed.
- Not verified: a real backup-signed catalog (none exists; the backup key
  stays unused); the GUI texts for the retired and storage cases.

### Steam client publisher check (ADR 0012 O7, 2026-12-08)

- An owner requirement before any public release (UML-G4B): Launch through
  Steam checks the Authenticode signature of `steam.exe` before starting it.
- How:
  - WinVerifyTrust runs on the already-held, validated handle.
  - No UI, no revocation, cache-only URL retrieval (no network call), and
    MD2/MD4 disabled.
  - The chain root must be in LocalMachine\Root.
  - The leaf subject must have exactly one O and one CN equal to "Valve
    Corp.", one C = US and one S = Washington.
  - Any failure, or an exception from the verifier, gives the new
    `GameLaunchError.SteamClientNotVerified` with its own message. The next
    Steam folder is still tried.
- Details and remaining limits are in ADR 0012 *O7*: the DLLs beside
  `steam.exe` are not covered, there is no padding check, and "no network"
  rests on the documentation, not a capture.
- Security review: 0 Critical/High/Medium; all 4 Low findings were fixed.
- Gates (lead):
  - Release build: 0 warnings, 0 errors.
  - `dotnet test UniversalModLauncher.sln -c Release --no-build`: 5,766
    passed + 1 opt-in skip (Infrastructure 1,568).
  - The test against the real installed `steam.exe` passes: verified only,
    never started.
- Privacy policy: the owner approved `docs/PRIVACY.md` on 2026-12-08. The
  DRAFT banner is removed and a GitHub-issue contact added. The effective date
  and the repository link are filled in at the first public release.
  Repository creation: the owner said "not yet" (the backup key, the setup
  rebuild and the release come first).
- Not verified: a Launch-through-Steam run in the GUI. The setup built on
  2026-12-07 predates this change and must be rebuilt before a release.

### Installer crash-test reliability (UML-G7, 2026-11-27)

The intermittent parallel-run failures of
`BepInExInstallerTargetIdentityTests.UnrecoverableTransaction_BlocksTheOtherGameIdUntilRepaired`
(sharing violation on the `.bak` backup) and
`ProcessCrashRecoveryRetriesWhileTheCreatedDirectoryIsTemporarilyInUse`
(target reported busy) did **not reproduce** on 2026-11-27: 6 Installers-only
runs, 8 full-suite runs and 24 Installers runs in 3 concurrent copies passed
with 0 failures (machine shared with other agents' emulator/game work; CPU
about 70 % at the start; Defender real-time protection on). A holder trace
of every crash-host termination (handles held by any process other than the
test process, sampled at exit and up to 550 ms after) found **no foreign
holder**, so the handle owner remains UNVERIFIED; a short-lived on-access
scan between samples is not excluded.

Test-side changes only (no installer source changed, no assertion weakened,
no test skipped):

- `tests/Launcher.Installers.Tests/FileHolders.cs` names the processes with an
  open handle to a test file via `FileProcessIdsUsingFileInformation` (no
  administrator rights).
- `CrashHost.KillAtAsync` keeps its 250 ms wait and then waits (bounded,
  10 s) until no other process holds anything under the crash host's
  workspace and game root; on timeout it fails naming the holders.
- The `.bak` read/writes in the target-identity test rethrow an I/O failure
  with the file's holders (no retry); the directory-in-use test adds the
  holders of the workspace and game root to its failure message.
- `FileHoldersTests` proves the diagnostic names a blocked crash host as the
  holder of the target lock file and that the bounded wait fails naming it.

Verified: `.\tools\Assert-NoBuildTelemetry.ps1` passed;
`dotnet build UniversalModLauncher.sln -c Release --no-restore` 0 warnings,
0 errors; five consecutive
`dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore` runs
each 2,933 passed, 0 failed, 1 skipped (Core 372, Catalog 1,411,
Infrastructure 635, App 339 + the opt-in
`VisualBaselineTests.StoredBaselineDetectsADeliberatePerturbation`,
Installers 176). If either failure returns, its message now names the
holding process; that evidence decides whether the installer's exclusive
target lock needs a bounded retry (a production change that would need a
security review).

### C9 local preparation (UML-G4A, 2026-11-27)

**C9 completion (2026-12-08).** The owner named the repository and approved its creation and
the push. `gh repo create Shyukidev/Cryostation --public` created it empty; `main` was pushed
(f00f60d..7a4a5ee), then two test-only fix commits. Hosted CI history:

- Run 48155273534 failed: 22 tests need a non-administrator account (hosted Windows runners run
  elevated; the launcher refuses elevated launches and administrator-created folders are owned by
  Administrators) and 2 package tests depend on the runtime patch (from .NET 10.0.16 a stored ZIP
  entry's stream stops at its declared size, so an oversized stored entry is refused by the hash or
  manifest check instead of the size check; reproduced on a private 10.0.16 runtime). Fix a8d93c1:
  `NonElevated.Require` skips those tests only when elevated; the two package tests accept exactly
  the two rejection reasons. No product code changed.
- Run 48165888062 failed: a headless UI wait (500 x 10 ms attempts) timed out on the loaded runner.
  Fix 4cd8878: `WaitUntilAsync` uses a 30 s wall-clock deadline; the redaction speed test (local
  intermittent failure, 2.6 s vs 2.5 s under full parallel load) judges the faster of up to two
  attempts with the same bound.
- Run 48174438843 succeeded (27m29s): Core 729, Catalog 1,513, Signer 52, Packer 137,
  Infrastructure 1,567 + 24 skipped (non-administrator and Steam-client tests), App 1,237 + 1
  skip, Installers 545; fixtures, icons and NuGet audit green. Local Release suite: 5,804 + 1 skip.

2026-12-09: the Node.js 20 annotation is addressed: actions/checkout v7.0.1 (3d3c42e5, with
`persist-credentials: false`) and actions/setup-dotnet v6.1.0 (0f4a354d), both Node 24, pinned by
commit. Open: PRIVACY.md effective date and issue link are filled in at the first public release.
Releases and catalog publishing still need separate approval.

**C9 local preparation; repository, hosted CI and privacy approval pending.**
Nothing was pushed or published and no repository was created.

- `.github/workflows/ci.yml` extended, existing steps unchanged: it now also
  runs `python tools\fixtures\generate_development_catalog.py --check`,
  `python tools\brand-icon\generate_brand_icon.py --check` (standard library
  only; the runner's preinstalled Python, no new action) and
  `dotnet list UniversalModLauncher.sln package --vulnerable --include-transitive`,
  failing on the SDK's "has the following vulnerable packages" line (wording
  confirmed in SDK 10.0.302's NuGet.CommandLine.XPlat.dll). Hosted CI is not
  verified; YAML was not parsed by a linter locally.
- `THIRD-PARTY-NOTICES.txt` sections 3-8: every NuGet package resolved for
  Launcher.App (`dotnet list package --include-transitive`, 39 packages;
  build-only Avalonia.BuildServices excluded) with the SPDX license and
  copyright from its own nuspec (MIT; Apache-2.0 for Serilog and SQLitePCLRaw;
  the ANGLE license file for Avalonia.Angle.Windows.Natives), the MIT terms,
  the Apache-2.0 text, and the package-supplied ANGLE LICENSE, SkiaSharp/
  HarfBuzzSharp and Microsoft.Extensions THIRD-PARTY-NOTICES verbatim. The
  file is now UTF-8 (about 238 KB). Not legally reviewed.
- `docs/PRIVACY.md`: privacy policy **draft, pending owner approval** (local
  data, local-only crash reports, no telemetry, the three kinds of HTTPS
  requests). No contact details, legal name or effective date (owner input).

Verified 2026-11-27: telemetry guard passed; Release build 0/0; full suite
2,933 passed, 0 failed, 1 opt-in skip; catalog fixtures up to date (11
files); brand icon outputs up to date; no vulnerable packages in 14 projects.

### Remove all mods and diagnostics export (owner-approved features, 2026-11-27)

Two player-facing features approved by the owner, implemented and verified headlessly on
2026-11-27. **Not yet reviewed by the owner, not run against the real game copies, native save
dialog not exercised.** No package, lock file, phase, repair policy or profile change.

**Remove all mods** (Installed Mods page). `ManagedModRemovalService` in
`Launcher.Core.Installations` runs the existing uninstall operations
(`IModInstallationService.UninstallAsync`, then `IBepInExLoaderService.UninstallAsync` for a
Cryostation-managed loader) for every managed game in sequence. It contains no deletion logic;
ownership, journal and rollback are those of the existing uninstall. It stops at the first
uninstall that does not succeed, reports the game and step and what the records still list, and
never retries, repairs, skips or forces. The confirmation lists the games and mod counts, and
the run removes nothing when the records no longer match the confirmed list. Rules and limits:
`docs/INSTALLATION_SECURITY.md` > *Remove all mods*.

**Export diagnostics** (Settings page). `DiagnosticsExporter` in
`Launcher.Infrastructure.Diagnostics` writes one zip the user places with the save dialog:
the launcher's logs (retention set, at most 7) and crash reports (at most 20), application, OS
and .NET versions, the installed mod list and a manifest. Allowlisted source names only, link
and hard-link refusal by handle, redaction of paths, user name and machine name, a 10 MiB cap
(newest first, omissions listed in the manifest), flat generated entry names, write to a
temporary file then move, overwrite only with the dialog's consent, no partial file on failure.
No network code. Rules and limits: `docs/INSTALLATION_SECURITY.md` > *Diagnostics export*.

Verified on 2026-11-27 (Debug, repository root):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln`: 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 372, Catalog 1,411, Infrastructure 678,
  App 393 (+1 opt-in skip), Installers 184 = **3,038 passed, 1 skipped, 0 failed** (before:
  2,933 passed; +105). The skip is the opt-in
  `VisualBaselineTests.StoredBaselineDetectsADeliberatePerturbation`.
- New tests: `ManagedModRemovalTests` (8, Installers: two temporary fixture games, real
  services, handle-based file system and SQLite store), `DiagnosticsExportTests` (42,
  Infrastructure), `LaunchingArchitectureTests.DiagnosticsCodeIsLocalFileCodeOnly` (IL scan: no
  network, process, launching, installation, catalog or download dependency; exactly three
  native file functions), `RemoveAllModsTests` (9) and `DiagnosticsExportUiTests` (9) in App
  (view models plus headless mouse clicks on the real views), 18 new visual-catalogue shots,
  and additions to `InstallerIsolationTests` and `StringsTests`.
- Negative checks: making the removal loop continue after a failed mod made
  `AFailingSecondGameStopsTheRun...` fail (1 failed, 7 passed); making the linked-ancestor check
  return false made `ADataRootThatIsAJunctionRefusesBothSources` fail (1 failed, 41 passed).
  Both files were restored byte-identically (`cmp`, SHA-256 `881a5683...` and `6776c832...`);
  afterwards 8/8 and 42/42 passed.
- Visual catalogue: run `.claude/visual/catalog/20261127-224501-features-20261127` (38 PNGs),
  with `CRYOSTATION_VISUAL_CATALOG=1` and label `features-20261127`. The 18 new shots
  (`shell-installed-remove-all-{confirm,progress,done,stopped}` and
  `shell-settings-export-{done,failed}` at 1280 x 800, 1000 x 700 and 760 x 540) were opened
  and show no clipped or overflowing text. They are headless Skia renders, not native captures.
- Compare run (`CRYOSTATION_VISUAL_COMPARE=1`, baseline **not** refreshed): 6 failed, 41
  passed. The six stored shots that differ are exactly the two pages that gained a control:
  `shell-installed-1280x800`, `-1000x700`, `-760x540` and `shell-settings-1280x800`,
  `-1000x700`, `-760x540`. The other 14 baseline shots are unchanged. The new shots have no
  baseline and are not compared.

Measured behaviour worth knowing:

- A user file inside a folder the launcher created for a mod is kept; the folder stays and its
  created-directory record remains (the existing uninstall rule), so "ownership tables empty"
  holds for mods, files and the loader, not for that folder record.
- In the catalogue fixtures the game list above the summary still shows the old mod counts,
  because the scripted service does not change the fixed installed-mods source; the real
  service raises `InstalledStateChanged` after each uninstall.
- Records of a game whose folder is no longer registered are not listed and not removed.
- Redaction can leave the part after the first space of a path's last component when the path
  is neither in quotes nor a whole JSON value.

#### Security-review fixes (2026-11-27)

The lead's `security-reviewer` pass on both features found one medium and eight low issues.
All were fixed on 2026-11-27, each with tests; nothing was committed, no package, lock file or
project file changed, no game was launched and the visual baseline was not refreshed.

| Finding | Fix | Tests |
|---|---|---|
| M1 short names leaked through rewritten words and placeholders | Names match only where they stand alone (not beside an ASCII letter or digit) at every length; JSON property names are never name-redacted; the name list is de-duplicated; placeholders are private-use marks during processing; generated documents keep their own keys and fixed words | `DiagnosticsExportTests`: 9 names x Serilog-style line, 9 names x full export, de-duplication |
| L1 undecodable JSON text threw out of the export | Fallback to text redaction; a file whose redaction fails is omitted as `redaction-failed`; any unexpected exception is `Failed` without a partial file | lone-surrogate log and crash file; throwing clock |
| L2 path forms left in place | `\\?\UNC`, `\\?\Volume{GUID}`, `\\.\D:`, `file://host/share`, `//host/share`, `%VAR%\...`, quoted paths with spaces, whole JSON path values; URL user information, query and fragment become `<redacted>`; three `GameInstallationService` log sites use `ExceptionSummary.Describe` | 20 new theory rows; `GameLibraryTests.AFailedRegistrationWriteIsReportedAndLoggedWithoutThePathOrTheMessage` |
| L3 destination rules | Destination folder compared by final path with the protected folders; whole application-data folder refused; size read before the move; network destinations stay allowed | junction aliases into logs, crashes and the data root; data root and subfolders |
| L4 source folder identity | Final path of the opened folder must equal `\\?\` + requested path, else refused | comparison theory (10 rows); junction ancestor |
| L5 confirmation binding | Plan entries carry a keyed digest of the root path; the loader is removed only when the confirmed entry listed a loader or a recorded interrupted operation; the recovery row says so | Core `ManagedModRemovalServiceTests`; Installers second-copy test |
| L6 unknown loader state dropped | Listed as a target with `LoaderStateUnknown`; the run stops there | Core theory (unavailable, incompatible); Installers non-Unity folder; view-model row text |
| L7 stop cancelled an uninstall in flight | `CancellationToken.None` into both uninstalls and the status read; token honoured between steps | Core stop-during-mod and stop-during-loader; Installers stop during a step |
| L8 other actions during a run | `GameChangeGate` disables per-game install, uninstall and loader actions with the reason; the game's records are read again before the loader step (`PlanChanged`, loader kept) | App `ModStatusUiTests`, `BepInExLoaderViewModelTests`, `RemoveAllModsTests`; Core and Installers install-between-steps |

`docs/PRIVACY.md` (still a draft) now says that redaction is best effort, lists the CPU
architecture and creation time, says Cryostation "writes it only where you choose", and replaces
"Do not send the databases, logs or game data" with advice to use Export diagnostics for logs.
The Settings description and the manifest note use the same best-effort wording.

Verified on 2026-11-27 after the fixes (Debug, repository root):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln`: 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 384, Catalog 1,411, Infrastructure 734,
  App 405 (+1 opt-in skip), Installers 187 = **3,121 passed, 1 skipped, 0 failed** (before the
  fixes 3,038; +83).
- Negative checks: with the old substring name rule 17 `DiagnosticsExportTests` failed; without
  the undecodable-text fallback 1 failed; without the root comparison and the loader-step rule
  4 `ManagedModRemovalServiceTests` and 1 `ManagedModRemovalTests` failed. Both files were
  restored byte-identically (`cmp`; SHA-256 `008a5e22...` and `f0ad1a44...`), then the full
  suite passed again with the counts above.
- Visual catalogue: run `.claude/visual/catalog/20261127-234652-features-fix-20261127`
  (41 PNGs; label `features-fix-20261127`). Opened at 760 x 540: `shell-settings-export-done`
  and `-failed` (the longer description wraps to four lines, nothing clipped) and
  `shell-installed-remove-all-confirm` plus the new `-confirm-notes` shot (recovery and
  unknown-loader rows wrap to two lines). Headless Skia renders, not native captures.
- Compare run (`CRYOSTATION_VISUAL_COMPARE=1`, baseline not refreshed, still 20 PNGs): 6 failed,
  44 passed; the same six shots as before (`shell-installed-*`, `shell-settings-*`).

Not verified: a real run on the test game copies; the native save dialog; a network share as
destination; a data folder reached through a substituted drive or an 8.3 name (refused by
design, only the comparison is unit-tested); a second launcher process during a run.
Remaining limits are listed in `docs/INSTALLATION_SECURITY.md`.

Open for the owner: review of the new controls and of the six changed shots (then decide on a
baseline refresh); one real run of both features against the copies in
`E:\CryostationTestGames`; the native save dialog (overwrite prompt, cancel, a real path);
approval of the reworded `docs/PRIVACY.md` draft. The lead's `security-reviewer` pass is done
and its findings are fixed; a re-review of the fixes is the lead's call.

#### Follow-up review fixes (2026-11-28)

The lead's follow-up review of the fixes above named seven low residual issues (L-A to L-G) and
two missing tests. All were fixed on 2026-11-28, each with tests; nothing was committed, no
package, lock file or project file changed, no game was launched, only temporary folders were
used as fixtures and the visual baseline was not refreshed.

| Finding | Fix | Tests |
|---|---|---|
| L-A second path of a `;`/`,` list stayed in clear text | The last name of an unquoted path ends before the next drive (and before the `;` or `,` in front of it); a drive may start a path exactly where the previous path ended; a profile placeholder keeps its `/<path>` so a redacted list is stable | 8 theory rows, a JSON list test (redacting twice is stable); `at X() in <path>:line 12` unchanged |
| L-B URL secrets with `@` in the password or a backslash in the query | User information runs to the last `@` before the path and may contain backslashes; query and fragment run to white space or a quote; backslashes are taken as JSON-escaped pairs or alone when they do not escape a quote, so JSON-escaped text keeps its string boundaries | 8 theory rows |
| L-C plain-text fallback did not understand `\uXXXX` | Half a surrogate pair written as an escape becomes `\uFFFD` and the line is redacted as JSON; in fallback text a path or a name is recognised directly after `\n`-style and `\uXXXX` escapes | fallback test (`\u0027C:\\x y\\z\u0027`, `\u0027jtester\u0027`, an unfinished log line); surrogate test; the export test now expects the JSON path |
| L-D loopback/share alias of the data folder as destination | File identity (volume serial + file ID, existing `GetFileInformationByHandleEx`) of the destination folder and every folder above it is compared with the protected folders; a share whose host is this PC (machine name, `localhost`, `wsl$`, loopback addresses) is refused. No native function was added; the IL-scan test is unchanged | host rule theory (40 final paths, `UNC\localhost\...` included); identity through a junction; real loopback share (`\\localhost\C$`, `127.0.0.1`, machine name, `[::1]`) refused, skipped where the share is not reachable |
| L-E gate was one-directional | `GameChangeGate` counts per-game install, update, uninstall and loader operations in flight; "Remove all mods" cannot be requested or confirmed meanwhile and says why (new text, confirm button disabled with tooltip); the per-game mod uninstall reads the gate itself | view model, composed view models (each operation, ended by success, cancellation, rollback, conflict, exception), headless view |
| L-F summary pointed at an empty list | When the records cannot be read after the run, the stopped, changed-during-run and failed summaries end with "Open each game to check what is still installed" (three new texts) | failed, changed and stopped results with unreadable records |
| L-G hardening | Running state and gate are set inside the `try`; the gate is released and the state leaves "running" in every case; a failing gate listener prevents the run and is reported; a result that cannot be described is shown as a failed run; a source folder whose listing fails is closed at once | failing listener; undescribable result; gate unit test; folder renamable after a failed listing |

Also added: raw U+E000 to U+E004 characters as input (nothing hidden, none left in the output,
valid JSON; this test fails without the L-A rule) and a hostile input of more than 500 KiB in
five forms (each under 2.5 s; about 0.9 s in total on this PC; an eightfold input took about six
times as long, so the cost grows linearly).

Verified on 2026-11-28 (Debug, repository root; no other build was running):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln`: 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 384, Catalog 1,411, Infrastructure 798,
  App 415 (+1 opt-in skip), Installers 187 = **3,195 passed, 1 skipped, 0 failed** (before
  3,121; +74). Of three full runs during the work, the first had one failure outside this
  change, `SecureHttpClientTransportTests.RejectsAConnectionDelimitedBodyOfTheWrongSize(120)`;
  it passed in 3 isolated runs, in 4 runs of the Infrastructure project and in the two later
  full runs. Its cause was not investigated.
- Negative checks: without the next-drive rule 10 `DiagnosticsExportTests` failed; with the
  game-operation guard switched off 3 App tests failed (`RemoveAllModsTests` 1,
  `ModStatusUiTests` 2). Both files were restored byte-identically (`cmp`; SHA-256
  `c9675207...` and `2afea985...`), then the full suite passed with the counts above.
- A read-only probe on this PC showed that `GetFileInformationByHandleEx(FileIdInfo)` returns
  the same volume serial number and file ID for a folder through `\\localhost\C$`,
  `\\127.0.0.1\C$`, `\\<machine>\C$`, `\\[::1]\C$` and `\\--1.ipv6-literal.net\C$` as through
  its local path.
- Visual catalogue: run `.claude/visual/catalog/20261128-004903-features-fix2-20261128`
  (44 PNGs; label `features-fix2-20261128`; an earlier run `20261128-004744-...` with 41 PNGs
  is superseded). The 41 existing shots are byte-identical to the run of 2026-11-27; the three
  new ones are `shell-installed-remove-all-stopped-unread-*`. Opened at 760 x 540:
  `-stopped-unread` (the new summary wraps to five lines, nothing clipped, no "STILL INSTALLED"
  list) and `-stopped` (unchanged). The baseline was not touched (20 PNGs); no compare run was
  made, because every compared frame is identical to the last one.

Not verified: a real run on the test game copies; the native save dialog; the disabled
confirm button and its tooltip in a native window (headless test only); a share of another
computer as destination; a share of this PC under its LAN address or a DNS alias. Remaining
limits are listed in `docs/INSTALLATION_SECURITY.md` (Remove all mods: known limits;
Diagnostics export: limits and writing).

### Verify files and repair (owner-approved feature, 2026-11-28)

Approved by the owner on 2026-11-28 as "check an installed mod's files against the recorded hashes
and offer a clean reinstall if something was changed or deleted"; this answers the open decision on
repair for exactly this feature. Implemented and verified headlessly on 2026-11-28. **Not yet
reviewed by the owner, not yet covered by the lead's security review, not run against the real
game copies.** No package, lock file or project file changed; nothing was committed; no game was
launched; fixtures were temporary folders only; the visual baseline was not refreshed.

**Verify files** (game overview: each installed mod, and the loader panel for a loader that
Cryostation installed). `BepInExInstallationVerifier` (Installers) compares every owned file
(exists, regular file, recorded file identity, one link, recorded size and SHA-256) and every
created folder with the records, and for the loader also the saved original game files in the
workspace. It classifies intact, modified, missing and unexpected, and only reads: no write, no
deletion, no record change, no recovery, no workspace creation, no network. The folder must be the
registered folder by file identity; a link is refused. The report is shown in the UI; the log gets
IDs and counts, never a path.

**Repair** (the file-check panel, only for a mod whose result has differences).
`ModRepairService` (Core) runs the existing uninstall and then the existing install of the
installed version, after it has checked what would make the reinstall fail: a signed catalog that
lists the installed version with the installed package hash for this game, the release's
eligibility, the loader state and a completed, verified download of exactly that release (queued
through the normal download queue when this session does not have it). A changed, replaced, linked
or in-use owned file blocks the repair and is never overwritten; the explanation names the files
and says that the user may delete them and repair then. When the install fails after the
uninstall, the mod stays uninstalled and the summary says so. Rules and limits:
`docs/INSTALLATION_SECURITY.md` > *Verify files and repair*.

**The one rule change** (decision of the lead on 2026-11-28, with the owner informed): the existing
uninstall refuses a missing owned file as well as a modified one, so an uninstall-then-install
repair could not have put a deleted file back. For the repair path only, an owned file that is
provably absent is no longer a conflict; nothing is done for it and the uninstall's normal commit
releases its record. Normal Uninstall, Update and "Remove all mods" are unchanged. See ADR 0006,
*Amendment 2026-11-28*, which also says how to withdraw the exception.

Verified on 2026-11-28 (Debug, repository root; no other build was started in parallel):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln` (and once with `--no-incremental`): 0 warnings,
  0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 420, Catalog 1,411, Infrastructure 802,
  App 467 (+1 opt-in skip), Installers 236 = **3,336 passed, 1 skipped, 0 failed** (before 3,195;
  +141).
- New tests: `ModVerificationAndRepairTests` (44) and `LoaderVerificationTests` (5) in Installers
  (real services, handle-based file system and SQLite store on temporary fixture games; scripted
  catalog and download queue), `ModRepairServiceTests` (36, Core, scripted services),
  `ModIntegrityTests` (30, App: view models and headless clicks on the real game overview), four
  IL tests in `LaunchingArchitectureTests` (the verify code only reads; the walk used for that
  does see the writes of an uninstall; only the repair path can ask for the absent-file rule;
  repair is orchestration only), one in `InstallerIsolationTests`, and 21 catalogue shots.
- Negative checks: with the absence proof weakened (an entry that cannot be inspected counts as
  absent) 3 `ModVerificationAndRepairTests` failed (junction above the file, file above the file,
  pending deletion); with the flag ignored (every uninstall releases absent files) 2 failed
  (`BepInExInstallerConflictTests.Uninstall_WithMissingOwnedFile_IsAConflict` and
  `ANormalUninstallAnUpdateAndRemoveAllStillRefuseAMissingFile`); without the package-hash
  comparison 1 failed (`...("other-package")`). Both files were restored byte-identically (`cmp`;
  SHA-256 `f788d80b...` for `InstallationPlanner.cs`, `603355b0...` for `ModRepair.cs`), and the
  full suite above ran afterwards. A first attempt at the third check hung instead of failing,
  because the scripted download queue never finished an unexpected request; the queue now fails
  such a request, and the check fails cleanly.
- Visual catalogue: run `.claude/visual/catalog/20261128-023529-repair-20261128` (65 PNGs; label
  `repair-20261128`). 21 are new: `shell-overview-verify-{intact,damaged}`,
  `shell-overview-repair-{confirm,progress,done,reinstall-failed}` and
  `shell-overview-loader-verify` at 1280 x 800, 1000 x 700 and 760 x 540. Opened: every state at
  one size or more and every size several times; no clipped or overflowing text. The tests also
  assert that no text, button, badge or bar of the panel, of the installed-mod rows or of the
  loader button leaves the frame sideways and that no wrapped text is cut off. 43 of the 44
  earlier shots are byte-identical to run `20261128-004903-...`; `shell-overview-760x540` differs
  by the known one-LSB backdrop nondeterminism (inside the baseline's tolerance). Headless Skia
  renders, not native captures.
- Compare run (`CRYOSTATION_VISUAL_COMPARE=1`, filter `FullyQualifiedName~Visual`, baseline not
  refreshed, still 20 PNGs with an unchanged hash): 6 failed, 68 passed. The six are the shots
  already known from 2026-11-27 (`shell-installed-*` and `shell-settings-*` at the three sizes);
  **no stored shot changed because of this feature**, the three `shell-overview-*` shots
  included. The new shots have no baseline and are not compared.

Measured behaviour worth knowing:

- A plain delete of a file that another program holds open removes the name at once on this
  Windows version, so the file is absent. The classic pending-deletion state (the name is still
  listed) is refused as "in use"; the test produces it with a delete-on-close handle.
- A file that was deleted and put back as a copy has the recorded content but another file
  identity: verify reports it as "replaced", and it blocks uninstall and repair like a changed
  file.
- A folder that holds a user's own file survives the repair's uninstall with its record, as in
  every uninstall; the reinstall uses it.
- The download queue is per session, so after a restart a repair queues the release again; a
  package that is still in the cache is not fetched again.

Not verified: a real run on the test game copies; the controls in a native window (tooltips of
disabled buttons, keyboard, screen reader); a real download during a repair (the queue is scripted
in the tests; the real queue and downloader have their own tests); a second launcher process
between the two steps of a repair; a process kill during a repair uninstall (its operations are
the backup steps that the existing crash tests cover); a case-sensitive directory.

Open for the owner: review of the new controls and of the ADR 0006 amendment; one real "Verify
files" and one real "Repair" (delete a file of the sample mod first) on the copies in
`E:\CryostationTestGames`. Open for the lead: the `security-reviewer` pass (files are listed in
`.claude/autodev/STATE.md`).

#### Security-review fixes (2026-11-28)

The lead's `security-reviewer` pass found no critical or high issue, one medium and five low
ones, and confirmed that the ADR 0006 exception is narrow at planner, installer and flag-scope
level. All six were fixed on 2026-11-28, tests first; nothing was committed, no package, lock
file or project file changed, no game or GUI was started, fixtures were temporary folders only,
and the visual baseline was not refreshed. The paragraphs above describe the state before these
fixes where they differ (the loader-state check, the test counts).

| Finding | Fix | Tests |
|---|---|---|
| M1 the uninstall could commit although the reinstall was bound to fail | After the wait for the package the repair verifies and plans again and requires the same version, package and download request. `IModInstallationService.CheckInstallAsync` (new, default: refused) runs every check of the install without changing anything, with the mod treated as absent, immediately before the uninstall; `BepInExInstaller.CheckInstall` and a shared `PrepareInstallAsync` in the service implement it. The one-transaction alternative is recorded in the ADR as an open owner decision and is not built | Installers: 6 theory rows (package corrupted, package deleted, manifest-only required game, loader outside the constraint, catalog swapped and catalog moved during the download), each with no uninstall call, no transaction and the mod still recorded; two tests of the check itself; Core: 5 + 1 + 1 + 6 rows; IL `TheAdvanceCheckOfAnInstallationOnlyReads` |
| L1 lock free between the steps | A busy install step is retried for a bounded time; the repair's install requires that the mod is not recorded (decided under the target lock), and a mod installed by something else is reported as such, not downgraded; the loader panel does not read the loader state while the gate is closed | Core: busy once then repaired, bounded retry, replaced; Installers: second installer handle between the steps, busy for a moment; App: game opened during a repair makes no `GetStatusAsync` call |
| L2 "Verify files" could create the workspace folder and contact the catalog | The offer check awaits nothing and reads only `ICatalogService.LoadedResult` (new, default: none), the download list and the records; the loader check moved into the advance check of the repair run | Installers: workspace provider never asked, catalog source never asked, no offer without a loaded catalog; Infrastructure: `CatalogServiceTests` (2), IL walk extended to `CheckAsync` |
| L3 absence not proved again before the commit | `InstallationPlanner.FindNoLongerAbsent` re-runs the proof for every released file immediately before the commit; a failure rolls the uninstall back | Installers: file, and folder with file, created at `BeforeCommit` -> `RolledBack`, records intact, the new file untouched |
| L4 confirmation not bound to what is reinstalled | `ModRepairCommand` carries the expected version and package SHA-256; another installation is `NotOffered`; the App drops the offer when the installation records change | Core: 2 rows; Installers: version replaced between check and repair; App: offer dropped, composed launcher |
| L5 wrong reason after a stop, contradictory text, event inside the `try`, throwing progress listener, stale download sentence | The token is read after every await of the checks; an unexpected exception is reported with "verify to see the state" wording only; `InstalledStateChanged` is raised after the result is final, outside the error handling, and a failing listener is logged by type; every progress report is guarded; the offer is read again when the confirmation opens | Core: stop during checking, fetching and the advance check, 4 listener rows; Installers: failing listener; App: wording, confirmation text |
| Verifier least privilege | `ISecureDirectory.OpenFileForRead` (no DELETE, no write access) is what the verifier opens files with | Infrastructure: `AFileOpenedForReadCanBeReadButNeitherWrittenMovedNorDeleted...`; IL contract list |

Verified on 2026-11-28 after the fixes (Debug, repository root; the PC was relogged in between,
no build or test process of this work was left, the suite was run again afterwards):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln` (also `--no-incremental`): 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 436, Catalog 1,411, Infrastructure 806,
  App 471 (+1 opt-in skip), Installers 252 = **3,376 passed, 1 skipped, 0 failed** (before the
  fixes 3,336; +40).
- Red first: the nine new Installers tests for M1, L1, L2 and L3 failed against the reviewed
  code (9 failed, 0 passed) and pass now.
- Visual catalogue: run `.claude/visual/catalog/20261128-125635-repair-fixes-20261128` (65 PNGs; label
  `repair-fixes-20261128`); all 65 are byte-identical to run `20261128-023529-repair-20261128`,
  because the fixes changed texts that no shot shows and no layout.
- Compare run (`CRYOSTATION_VISUAL_COMPARE=1`, baseline not refreshed, 20 PNGs, hash unchanged):
  6 failed, 68 passed; the six shots known since 2026-11-27.
- The two skill sources `.github/skills/uml-safe-mod-lifecycle` and
  `uml-installer-security-testing` describe the repair-path exception and its limits; the
  generated `.claude/skills` wrappers were not synced here (the lead runs the workspace script).

Re-review (2026-11-28, verdict "ready for owner review", four low items, all fixed):

| Item | Fix | Tests |
|---|---|---|
| 1 ungated actions during a repair | While the gate is closed, "Refresh" and "Check for updates", removing a finished download, and registering, changing or removing a game folder or executable are disabled with the gate's reason, and each command checks the gate itself (`BrowseViewModels.cs`, `DownloadViewModels.cs`, `GameViewModel.cs`, `GameModsViewModel.cs`, three views). Holding the package open from the advance check through the install was not built: it needs a handle across two service calls; recorded as a limit | App: composed launcher during a held repair |
| 2 cleanup failure after the uninstall commit | `InstallationResult.CleanupPending` (set by the installer), `ModRepairResult.CleanupPending`, summary text and log field; ADR paragraph extended | Installers: observer adds a file to the transaction folder at `Committed`; Core; App |
| 3 "with findings" although the final check compared nothing | New outcome `RepairedStateUnconfirmed`; "with findings" only for a compared, damaged result; the view never shows the result from before a successful install | Core: 4 rows (throws, busy, unavailable, recovery pending); App |
| 4 texts | Own text for a rolled-back uninstall ("Every change was undone; the mod is as it was before the repair."); an advance-check conflict names up to five files | App |

After the re-review fixes: `dotnet build UniversalModLauncher.sln` 0 warnings, 0 errors;
`dotnet test UniversalModLauncher.sln`: Core 441, Catalog 1,411, Infrastructure 806,
App 473 (+1 opt-in skip), Installers 253 = **3,384 passed, 1 skipped, 0 failed**. These tests
were written together with the fixes, not shown failing first (most need the new members to
compile). Catalogue run `.claude/visual/catalog/20261128-132027-repair-fixes2-20261128` (65 PNGs); against
the previous run 61 are byte-identical, `shell-overview-760x540` differs by the known
nondeterminism, the two `repair-progress` shots at 1280 and 1000 now show "Locate Game" disabled
during a repair, and `repair-done-1280x800` differs in the same button (a frame of its
re-enabling transition). Compare run: 6 failed, 68 passed, the six known shots; baseline
untouched.

Still not verified: everything listed above for the feature, and additionally a real catalog
service in the offer check of a composed launcher (the service and the check are tested
separately). Remaining limits: `docs/INSTALLATION_SECURITY.md` > *Verify files and repair*
(known limits), including the ungated actions and a process exit between the two steps.

### Named profiles (owner-approved feature, 2026-11-28)

Approved by the owner on 2026-11-28 in the lead's roadmap round; the phase 0 design note
[ADR 0011](docs/decisions/0011-named-profiles.md) was accepted the same day with decisions D1 to
D10 as recommended (separate `profiles.db`; sequential switch with Finish/Undo/Keep now, an
atomic multi-mod transaction later; a missing file stops the switch and points to Repair; an
unavailable release is named and never substituted; downgrades allowed; a profile is a snapshot;
profiles only from the current mods; 40-character names, 20 profiles per game, 64 mods per
profile; "Start with empty profiles" for an unreadable file; a per-game lock seen by other
windows, no switch while the game runs, Launch disabled during a switch). Phase 1 was
implemented and verified headlessly on 2026-11-28. **Not yet reviewed by the owner, not yet
covered by the lead's security review, not run against the real game copies.** No project,
package, lock file or project reference changed; nothing was committed; no game or GUI was
started; fixtures were temporary folders only; the visual baseline was not refreshed.

What exists: Core `Launcher.Core.Profiles` (rules and limits, models, the store and
installed-releases contracts, `ModProfileService`, `ProfileSwitchService`), Infrastructure
`SqliteModProfileStore` (`%LOCALAPPDATA%\UniversalModLauncher\profiles\profiles.db` and
`locks\`), `SqliteInstalledModsSource.GetReleases`, the registration beside the installation
services, the Profiles section on the game overview (`GameProfilesViewModel`), a switch state in
`GameChangeGate` with a probe of the other windows' locks, and the App-level Launch block for the
game being switched. Rules and limits: `docs/INSTALLATION_SECURITY.md` > *Named profiles*;
differences from the design note: ADR 0011 > *Phase 1 implementation*.

Verified on 2026-11-28 (Debug, repository root; no other build ran in parallel):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln`: 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 524, Catalog 1,411, Infrastructure 830,
  App 538 (+1 opt-in skip), Installers 270 = **3,573 passed, 1 skipped, 0 failed** (before
  3,384; +189). In one earlier full run of this session
  `WindowsGameProcessLauncherTests.DisposingTheProcessOrCancellingTheWaitLeavesTheGameRunning`
  failed once; it passed alone (16/16) and in the final full run. Launching code was not touched.
- New tests: Core `ProfileRulesTests`, `ModProfileServiceTests`, `ProfileSwitchServiceTests`
  (83, scripted services); Infrastructure `SqliteModProfileStoreTests` (22: rows checked on
  read, revisions across two store instances, garbage, truncated and foreign files, a newer
  schema, reset aside, sidecar, junction, switch records, the lock file, no private data in the
  file) and two IL tests in `LaunchingArchitectureTests`; Installers `ProfileSwitchTests` (17:
  real install, uninstall, verification, ownership store and profiles file on a temporary
  fixture game; remove, update, add and downgrade with every hash equal to a fresh installation of
  the target; changed and missing files; a file changed after the plan and between two steps;
  undo; an interrupted switch found at the next start and finished; unavailable releases and
  unsigned or fixture catalogs; downloads; a destination freed by a removal; an unmanaged
  destination; another installer between two steps; a tampered profile entry); App
  `ProfilesUiTests` (29) and `VisualCatalogProfileTests` (36); `InstallerIsolationTests`
  extended.
- Negative checks (each mutation restored byte-identically, SHA-256 compared, then rebuilt):
  without the file check before the confirmation 4 Core + 3 Installers tests fail; without the
  records re-read before each step 1 + 1; without the package-hash comparison 1 + 1; without the
  entry check on read 3 Infrastructure tests; with the gate ignoring a running switch 2 App tests.
  These tests were written together with the code, not shown failing first.
- Visual catalogue: run `.claude/visual/catalog/20261128-141746-profiles-20261128` (101 PNGs;
  label `profiles-20261128`), 36 new `shell-overview-profiles-*` shots (empty, list, create
  error, delete confirmation, switch confirmation, blocked by files, releases unavailable,
  progress, done, stopped, interrupted, unreadable file, each at 1280 x 800, 1000 x 700 and
  760 x 540). Opened: switch-confirm 1280, list 760, switch-blocked 1000, switch-progress 760,
  interrupted 1280, switch-stopped 1000, unreadable 760, create-error 1280,
  switch-unavailable 760, empty 1000, delete-confirm 760; no clipped or overflowing text. Against
  run `20261128-132027-repair-fixes2-20261128`, 61 of the 65 earlier shots are byte-identical;
  four integrity shots at 1280 x 800 differ by at most one level in 210 pixels (three) and in a
  small strip of disabled-button transition frames (repair-progress); they render without a
  profile service, and the differences were inspected side by side. Headless Skia renders, not
  native captures.
- Compare run (`CRYOSTATION_VISUAL_COMPARE=1`, baseline not refreshed): 6 failed, 104 passed;
  the six shots known since 2026-11-27. The overview baseline shots are unchanged because the
  Profiles section exists only with a profile service.

Not verified: a real switch on the test game copies; a real download during a switch; a process
kill between two steps (its persisted state was reproduced directly); a second launcher process;
native controls (tooltips, keyboard, screen reader). Not built from the design note: the
"Switch not finished" badge on Installed Mods and the close-window confirmation.

Open for the owner: review of the Profiles section and of the deviations listed in ADR 0011;
one real switch (for example remove the sample mod and switch back) on the copies in
`E:\CryostationTestGames`. Open for the lead: the `security-reviewer` pass (scope in
`.claude/autodev/STATE.md`).

#### Security-review fixes (2026-11-28)

The lead's `security-reviewer` pass found no critical, high or medium issue; verdict "ready for
owner review after small fixes". The eight low findings L1 to L8 and the items I2 and I3 were
fixed the same day; I1, I4 and I5 are recorded in ADR 0011 > *Security review fixes* without a
change. Nothing was committed; no package, lock file or project file changed; no GUI or game was
started; fixtures were temporary folders only; the visual baseline was not refreshed.

In short: a folder that is no longer registered is reported as "records unknown", not as
"everything removed" (L1); "Start with empty profiles" is offered and done only for damaged
content, never for a link, a sidecar, a file in use or a newer file, and the folder is checked
for links again right before the move (L2); a switch in another window blocks only its own
game, including Launch, and "Remove all mods" waits for it (L3); a launch that is still
starting stops a switch from starting (L4); "Keep current mods" takes the switch lock and a
record advances only while it runs (L5); the profiles folder is a held root and the database
and its journal are held guard files (L6); names refuse default-ignorable characters, a leading
combining mark and names without a letter or digit (L7); the schema must equal the expected one
exactly, with `trusted_schema` off (L8); a newer file is recognised from its header before
anything is written (I2); a cancel before the first step is recorded as cancelled (I3).

Verified on 2026-11-28 after the fixes (Debug, repository root, while no Skul test ran):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln`: 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 539, Catalog 1,411, Infrastructure 844,
  App 544 (+1 opt-in skip), Installers 270 = **3,608 passed, 1 skipped, 0 failed** (+35).
- `python tools\fixtures\generate_development_catalog.py --check`: up to date.
- Negative checks, one per fix, each restored byte-identically (SHA-256 compared): L1 1 Core
  test fails; L2 1 Infrastructure; L3 2 App; L4 1 App; L5 1 Infrastructure; L6 2 Infrastructure;
  L7 4 Core; L8 3 Infrastructure; I2 2 Infrastructure; I3 1 Core. The tests were written with the
  fixes, not shown failing first. These checks ran partly while a Skul timing test had started
  again on the PC (the script checked for Skul once and did not stop); the final verification
  above ran only after Skul had ended.
- Visual catalogue: run `.claude/visual/catalog/20261128-151749-profiles-fixes-20261128`
  (101 PNGs, label `profiles-fixes-20261128`); 91 byte-identical to run
  `20261128-141746-profiles-20261128`, 10 differ by at most two levels per channel (one-level
  noise at the sidebar seam; nothing visible). Opened: switch-done 1280 and interrupted 1000.
- Compare run (`CRYOSTATION_VISUAL_COMPARE=1`, baseline not refreshed): 6 failed, 104 passed; the
  six shots known since 2026-11-27.

Still not verified: a real switch on the test game copies; a second launcher process (two store
instances were tested); native controls. Open: owner review; one real switch on
`E:\CryostationTestGames`.

### Repair interrupted and launch through Steam (owner-approved features, 2026-11-28)

Owner decisions of 2026-11-28 (evening), relayed by the lead session: the ADR 0006 repair-path
amendment is **accepted**; build "Repair interrupted" (UML-F5a), then "Launch through Steam"
(UML-F5), and later an atomic multi-mod transaction for repair and profile switch (UML-F6,
design note first; not started). Implemented and verified headlessly on 2026-11-28. **Not yet
covered by the lead's security review, not reviewed by the owner, not run against the real game
copies or a real Steam client.** No project, package, lock file or project reference changed;
nothing was committed; no game, Steam client or launcher window was started; fixtures were
temporary folders only; the visual baseline was not refreshed.

- **Repair interrupted (UML-F5a).** A repair writes a durable note to
  `%LOCALAPPDATA%\UniversalModLauncher\repairs\` before its uninstall and removes it after its
  final verification; nothing is uninstalled when the note cannot be written. A note that no
  running repair holds is shown on the game overview at the next start ("Repair interrupted",
  mod name and version, read-only "Verify files", "Dismiss"). Rules: `docs/INSTALLATION_SECURITY.md`
  > *Repair note*.
- **Launch through Steam (UML-F5).** Design note [ADR 0012](docs/decisions/0012-launch-through-steam.md)
  (proposed; open owner decisions O1 to O6, each implemented with the recommendation). A per-game
  "Launch through Steam" option, off by default, only for the installation Steam discovery found;
  `steam.exe -applaunch <appid>` without URL or shell; validated `steam.exe`; launcher-owned app
  IDs; an argument allow-list; a bounded watch for the game's process ("Handed to Steam" when it
  is not seen); `launcher.db` schema v3. Launch, by either method, is now disabled during a repair
  of the game and during "Remove all mods" as well as during a switch.

Security review of 2026-11-28 (lead): no critical, high or medium findings; L1 to L3 and I1 to I5
fixed the same day (the Steam watch skips instances that ran before; HKLM before HKCU and no
hard-linked `steam.exe`; Launch waits for another window's repair and no repair while the game
runs; stricter note reads and an "unexpected entry" text; identity reads only on fixed local
paths; clearer Steam errors). After the fixes: build 0/0 (`--no-incremental`); Core 601,
Catalog 1,411, Infrastructure 930, App 580 (+1 opt-in skip), Installers 273 = **3,795 passed,
1 skipped, 0 failed**; catalogue `20261128-175910-steam-repair-review-fixes-20261128`; compare
shows only the six known shots. Open: owner decisions O1 to O7 (ADR 0012), owner review, and the
two owner-authorised runtime checks queued in `.claude/autodev/STATE.md` (not run).

Verified on 2026-11-28 (Debug, repository root, below-normal priority, no other build in parallel):

- `.\tools\Assert-NoBuildTelemetry.ps1`: passed.
- `dotnet build UniversalModLauncher.sln` (also `--no-incremental`): 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln`: Core 601, Catalog 1,411, Infrastructure 913,
  App 577 (+1 opt-in skip), Installers 273 = **3,775 passed, 1 skipped, 0 failed** (before
  3,608; +167).
- `python tools\fixtures\generate_development_catalog.py --check`: up to date (11 files).
- Catalogue run `20261128-171658-steam-repair-notice-20261128` (119 PNGs; 18 new: the
  `shell-overview-repair-interrupted*` and `shell-overview-launch-steam-*` states at 1280 x 800,
  1000 x 700 and 760 x 540; 5 opened). Compare run (`CRYOSTATION_VISUAL_COMPARE=1`): 6 failed,
  122 passed; the six failures are the known `shell-installed-*` and `shell-settings-*` shots.
  Baseline not refreshed.
- Negative checks (sources restored byte-identically, SHA-256 compared, then rebuilt with
  `--no-incremental`): note never removed: 7 Core + 1 Installers tests fail; Steam origin check
  removed: 1 Infrastructure; a held note counted as interrupted: 2 Infrastructure + 1 Installers;
  spaces allowed in Steam arguments: 2 Core + 4 Infrastructure.

### Native runtime check A, hot-journal fix and UML-F6 design note (2026-12-05)

Autodev session of 2026-12-05 (lead plus agents). Nothing was committed; no game, Steam client or
emulator was started; the Steam installation was not touched.

- **Lead verification of the 2026-11-28 review fixes:** telemetry guard passed; `dotnet build
  UniversalModLauncher.sln --no-incremental` 0/0; 3,795 passed, 1 opt-in skip, 0 failed.
- **UML-F6 design note:** [ADR 0013](docs/decisions/0013-atomic-multi-mod-transaction.md),
  Proposed: one `Batch` transaction kind under one target session, one ownership commit, schema
  v4; open owner decisions O1 to O9 with recommendations. No code.
- **Native UI Automation driver:** `tools/uia/` (`CryoUia.psm1`, `Probe-Fixtures.ps1`,
  `Check-A-InterruptedRepair.ps1`, README). The fixture probe starts the launcher in an isolated
  profile and leaves the real data folder unchanged.
- **Runtime check A (interrupted repair), real Inscryption test copy, real profile backed up,
  signed catalog:** the first run found a **defect**. After a kill in the middle of a store
  transaction, `installations.db-journal` was a hot journal. The store's guard handle on the
  journal (no delete sharing) made SQLite's rollback fail, so every later start reported the
  records as unavailable: no install, uninstall or verify, and the card read "No mods installed".
  `profiles.db` had the same pattern. **Fix:** both stores run `PRAGMA locking_mode = EXCLUSIVE`
  and an explicit first read (`PRAGMA schema_version`) at open, so SQLite finishes the journal in
  place under the guards. The profiles store defers a damaged/newer header verdict while a hot
  journal with the SQLite magic is present, opens an existing journal only (`OpenGuardFile`),
  classifies a non-truncate journal mode as refused and a lock as in use, and logs one path-free
  line after a rollback. The UI shows "Mods unknown", "Updates unknown" and an "Installation
  records unavailable" state instead of zero states. After an interrupted repair, the notice's
  Verify tells the user to install the mod again from Details. Rules and rejected alternatives:
  `docs/INSTALLATION_SECURITY.md` > *Hot journal after a crash (2026-12-05)*; ADR 0006 >
  *Amendment 2026-12-05*. Security reviews: acceptable, no critical, high or medium findings;
  the low findings were fixed.
- **Re-run of check A on the fixed build: passed.** The repair was killed at the install step
  (file-watcher trigger; a repair takes about 60 ms, too fast for UI polling). The repair note was
  in the profile's `repairs` folder, there was none under the copy, and the store opened after the
  restart. The notice named the mod and version, and its Verify was enabled. After a reinstall,
  Verify reported intact and the note was removed. Mod and loader were uninstalled through the UI:
  the copy matches snapshot `Cryostation-TestGames 20261205-113321` (619 files by SHA-256), and the
  real data folder was restored (15/15). Not run: an interrupt during the uninstall step on this
  build.
- **Accessibility:** sidebar list items exposed view-model type names to UI Automation; they now
  expose their titles (headless tests plus the native probe).
- **Verification (final):** build 0/0 (also `--no-incremental`); `dotnet test
  UniversalModLauncher.sln` Core 601, Catalog 1,411, Infrastructure 932, App 591 (+1 opt-in skip),
  Installers 278 = **3,813 passed, 1 skipped, 0 failed**. Catalogue runs
  `20261205-111551-records-unavailable-20261205` and
  `20261205-113122-records-unavailable-fixes-20261205` (122 PNGs, 3 new
  `shell-overview-records-unavailable-*`). The compare run shows only the six known shots;
  `shell-downloads-760x540` failed once in three runs (its known nondeterministic column).
- **Open:** check B (launch through Steam); owner decisions on ADR 0012 and ADR 0013; owner
  review of F1 to F5; the ownership store has no logger, so it writes no rollback log line;
  the crystal backdrop overlaps the right-aligned Installed Mods caption at 1000 px and below
  (old, visual baseline).

### UML-F6 phase 1 and native check B (2026-12-05, later)

- **ADR 0013 accepted** by the owner with O1 to O9 as recommended. Phase 1 (batch backend only,
  no caller changes): one `TargetSession`, one ownership commit (`CommitBatch`, schema v4),
  roles Remove/Install/Change/Repair, limits 128 entries / 8,192 operations / 2 GiB staged plus
  a 256 MiB free-space reserve; 108 process-kill points recover through `TransactionResolver`.
- **Security review** (no crit/high/med) L1 to L5, I1, I4 fixed: malformed journal rows load as
  `MalformedFormat` and block instead of throwing; early size bound before planning; case-variant
  proof for re-placed paths (mixed-case variants not detected, ADR 0013 note 15); one shared
  batch shape check; typed `InstallationOutcome.PlanChanged`; stable-ID checks. Re-check:
  acceptable.
- **Verification:** `dotnet build UniversalModLauncher.sln --no-incremental` 0/0; `dotnet test
  UniversalModLauncher.sln` Core 601, Catalog 1,411, Infrastructure 997, App 591 (+1 opt-in
  skip), Installers 377 = **3,977 passed, 1 skipped, 0 failed**; 11 negative checks.
  Evidence: build and automated tests on temporary fixtures only.
- **Check B (native, Skul test setup through Steam)** passed twice: "Running" after 2.3 s and
  1.1 s, game started as a child of steam.exe, `-windowed` delivered, no Steam dialog, "Exited
  (code unavailable)"; registry guard restored the Unity values; Steam Skul folder unchanged.
  An earlier Inscryption attempt ended "Handed to Steam" without a game (another session was
  running Inscryption; cause unverified). Inscryption and the "Steam not running" case remain
  open; the owner paused runtime testing.
- **Phase 2 (repair as one batch, "Recover now"):** a repair is one `ApplyBatchAsync`; an
  interrupted change shows the "Recover now" banner and blocks Launch. Review M1/M2 (Launch not
  blocked while the state was unread or unknown) fixed: unknown state blocks Launch ("checking" /
  "could not check"), Launch re-reads the state just before starting, reads are serialized and
  numbered, each read has a 15 s limit, entry points verify the UI thread. Accepted residual risk:
  another launcher window can start a change between that last read and the game start (ADR 0013
  item 31).
- **Phase 3 (profile switch as one batch):** one `ApplyBatchAsync` per switch; `profiles.db`
  schema v2 (`profile_switches.format`, v1 migrated in its own transaction); interrupted
  one-transaction switches offer only Dismiss; item 32: Launch of a game is blocked while this
  window runs any operation on that game. Review: no crit/high/med; L1-L3 fixed (migration
  re-checked under BEGIN IMMEDIATE, a committed switch is always closed, gate listeners told when
  a begin is undone); re-check: no findings. Final suite **4,162 passed, 1 skipped, 0 failed**.
- **Also (owner request 2026-12-05):** `--test-window-position X,Y` opens the window there without
  activation; `tools/uia` `Start-CryoLauncher` uses it for the PHL test monitor and refuses
  without that monitor. Not yet seen natively.
- **Verification (latest):** `dotnet build UniversalModLauncher.sln --no-incremental` 0/0;
  `dotnet test UniversalModLauncher.sln` Core 607, Catalog 1,411, Infrastructure 1,022, App 719
  (+1 opt-in skip), Installers 399 = **4,158 passed, 1 skipped, 0 failed**. Two intermittent
  single failures seen once each (an Installers test, name not captured;
  `ModIntegrityTests.AChangedFileBlocksTheRepair...`), neither reproduced. Catalogue runs
  `20261205-144214-uml-f6-phase2`, `20261205-151542-uml-f6-phase2-review`,
  `20261205-161525-uml-f6-phase3b`. Evidence: build, automated and headless UI tests only; the
  owner paused runtime testing.
- **Native check A2 (2026-12-05, owner-chosen, monitor 3):** `tools/uia/Check-A2-RecoverNow.ps1`
  on the Inscryption test copy (files only, no game started), isolated profile, window placed on the PHL monitor. The launcher was
  killed 84 ms into the batch repair; on restart the "Recover now" banner showed and Launch was
  disabled with the recovery reason; Recover now recovered the change and enabled Launch; Verify
  showed the pre-repair state; a second repair gave intact files. Test copies 619/619 SHA-256
  equal to snapshot 20261205-174433; the real data folder unchanged. Evidence level: native
  Windows, scripted UIA, no game started.
- **Native check A3 (2026-12-05, owner-chosen):** (interrupted profile switch, `tools/uia/Check-A3-InterruptedSwitch.ps1`) PASSED on the Inscryption test copy, isolated profile, monitor 3, no game started: kill 80 ms into the switch batch -> "An interrupted change is recorded" banner, Launch disabled with the recovery reason, switch note "0 of 1 changes were made" with only Dismiss; Recover now undid the switch, Launch enabled, page matches disk; item 32: Launch disabled with the switch reason during normal switches (12-155 ms); copies 619/619 SHA-256 equal to snapshot 20261205-192620; real data folder unchanged (metadata stamp). Open UX points for the owner: a switch right after a restart needs the signed catalog loaded first (Browse Mods); before that the switch note names the mod by id (`cryostation-sample-mod`), not its display name.
- **Owner decisions and follow-up (2026-12-05, night):** Owner decisions D1-D7 (ADR 0013): D1, D3, D6, D7 confirmed as built; D2 "Check again" on the could-not-check notice, D4 a switch loads and verifies the signed catalog itself (same service and checks as Browse Mods, Cancel while loading), D5 profiles.db v3 `mod_names` so switch notes show display names without the catalog (names only from a signed catalog; a name not from the live signed catalog is shown as "Name (id)"). Security review: no crit/high/med; LOW-1 (supplementary format characters in the name rule), LOW-2 (tampered kept names), I-1, I-3, I-4 and a bounded read all fixed with negative checks; Microsoft.Data.Sqlite 10.0.14 `BeginTransaction()` = BEGIN IMMEDIATE (guarded by a test). Lead verification: `dotnet build UniversalModLauncher.sln --no-incremental` 0/0; `dotnet test UniversalModLauncher.sln` Core 626, Catalog 1,411, Infrastructure 1,052, App 768 (+1 opt-in skip), Installers 399 = 4,256 passed, 0 failed. Headless only; fixes not re-reviewed; owner acceptance open. Behaviour change: a mod name containing a variation selector (emoji with U+FE0F) is no longer kept.
- **Native check A4 (interrupted, 2026-12-05):** Native check A4 (q40) INTERRUPTED, not finished: the session ended while its agent was on attempt 2. State found afterwards (lead, read-only): `tools/uia/Check-A4-SwitchCatalogAndNames.ps1` exists (last written 20:53, unfinished and never passed; README has no Check A4 section). Attempt 1 (20:50-20:53) registered the Inscryption test copy, installed loader and sample mod through the UI, then stopped on a script error (PowerShell "property 'Count' cannot be found", a driver bug, not a product finding) before any D4/D5 step; its error cleanup uninstalled through the UI: copies 619/619, transactions empty, real data folder unchanged, 1 focus sample with the launcher in front. Attempt 2 (20:53) took snapshot 20261205-205323 and started the focus sampler, then ended before launching the app (its profile holds only the marker file). Lead re-check: no Launcher.App, sampler or script process left; `E:\.cryostation\transactions` empty; test copies SHA-256 619/619 equal to snapshot 20261205-205323. No D4/D5 behaviour was observed natively; D2/D4/D5 stay headless-verified only. Evidence: scratchpad `check-a4\attempt1.log`, `attempt2.log`, run folders `check-a4-20261205-205029` and `-205329` (temporary). To resume: fix the Count error in the script, rerun from attempt 1's setup.
- **Native check A4 (resumed, passed):** Native check A4 PASSED (2026-12-06 02:02-02:08, attempt 3, exit 0; resumed by the owner; `tools/uia/Check-A4-SwitchCatalogAndNames.ps1`, Inscryption test copy, isolated profile, monitor 3, no game started). Attempt 1's error was a PowerShell StrictMode `.Count` bug in the script (fixed with @() wrappers), not a product defect. Observed: D4 - after a restart, without Browse Mods, Switch showed "Loading the signed catalog..." (71-146 ms), loaded the signed catalog itself and planned with "Cryostation Sample Mod | Version 1.0.0"; the switch and the switch back were clean, Launch blocked during the switch. I-3 Cancel pressed natively during the load: no plan, nothing changed (247 files by SHA-256), Switch and Launch enabled. D5 - switch killed 64 ms in; after restart without catalog the note read "Not done: Cryostation Sample Mod (cryostation-sample-mod)" (Name (id) form, as LOW-2 requires without a live signed catalog); Recover now undid it, Dismiss clean. D2 Check again: headless only ("could not check" cannot be produced natively without hacks). Lead re-check: copies 619/619 SHA-256 equal to snapshot 20261206-020222, transactions folder empty, no Launcher.App left; lead viewed 03-plan-after-catalog-load and 07-session3-note-names. Focus: 1 foreground sample (cleanup), cursor never moved. Evidence: `.claude/visual/native/check-a4-20261206-020231/` (shots, log, samples).
- **Owner acceptance (2026-12-06):** the owner accepted UML-F1 Remove all mods, UML-F2 Export diagnostics, UML-F3 Verify and repair, UML-F4 Named profiles and UML-F5a interrupted-change notice after a screenshot review page; ADR 0012 O1-O7 accepted as implemented (O7 signature check before public release). Two outdated texts fixed first (q43: `SingleProfileNote`, Settings Game files text and pill "Owned files only"; suite 4,256 passed). Owner-reported gaps: Shadow Tower Abyss (PS2 disc image) cannot be started because the launcher only accepts an `.exe`; no mods can be installed because the signed catalog is not published yet.
- **Focus guard:** UI Automation Invoke/Select makes Windows activate the window (measured with a
  20 ms foreground sampler; not caused by app code, and WS_EX_NOACTIVATE does not stop it).
  `TestWindowFocusGuard` (active only with `--test-window-position`) hands the foreground back
  to the previous program: remaining focus loss 30-50 ms per action, ~560 ms once for the folder
  picker. Documented in `tools/uia/README.md`.
- **q35:** the green "interrupted change was recovered" bar now clears on the next operation of
  that game in this window, a change of the game's location, or reopening the overview; failed
  or "not recovered" results stay (ADR 0013 item 35). 9 new tests, 3 negative checks.
- **Verification (final):** `dotnet build UniversalModLauncher.sln --no-incremental` 0/0;
  `dotnet test UniversalModLauncher.sln` Core 607, Catalog 1,411, Infrastructure 1,024, App 730
  (+1 opt-in skip), Installers 399 = **4,171 passed, 1 skipped, 0 failed**. One more intermittent
  single failure seen once (`WindowsGameProcessLauncherTests.DisposingTheProcessOrCancelling...`),
  not reproduced in 4 runs.

### C3 implementation status (2026-11-05; accepted 2026-11-06)

- Production composition registers the installation service only through
  `Launcher.Core.Installations.IModInstallationService`; App does not reference
  `Launcher.Installers`. Production ownership records use the stable
  `%LOCALAPPDATA%\UniversalModLauncher\installations` store, with the hidden
  same-volume `.cryostation` workspace.
- Install/Update require a current signed catalog, the exact completed
  download for its release, a supported registered game root, satisfied
  catalog-plus-manifest `requiredGameIds`, and explicit confirmation.
  Development fixture catalogs and `--dev-installed-state` previews never
  authorize game changes. Ownership-safe Uninstall does not require the
  catalog, but only removes/restores journal-proven unchanged files.
- Workspace hidden-attribute changes use an identity-checked
  handle-relative operation; a regression test verifies a mismatched directory
  identity is rejected without changing its attributes.
- Focused Release tests: 90 trust, installer-service, architecture and UI tests
  passed; workspace-provider tests: 4 passed. Full Release suite: 2,762 passed,
  0 failed, 0 skipped across five test projects. Release solution build:
  13 projects, 0 warnings, 0 errors. Telemetry guard passed; NuGet vulnerability
  audit clean across 13 projects; fixture check reports 10 files up to date;
  Knowledge Vault health check found no problems.
- SHA-256 comparison to the pre-C3 332-file baseline: 338 current files,
  57 changed, 6 added, 0 missing; build outputs were excluded. The exact
  changed/added files are reported in the C3 handoff. No native screenshot or
  real-game installation was performed. No real game data was modified, and no
  commit or push was made.
- The owner reviewed and accepted C3 on 2026-11-06. C4 was later accepted on
  2026-11-06; the owner authorized C5 on that date.

### C4 loader installation (implemented and verified 2026-11-06; accepted)

- Owner acceptance of C3 and C4: 2026-11-06. C5 is authorized under ADR 0009.
- M0 baseline: 355-file SHA-256 manifest stored in the session workspace
  (`c4-m0/sha256-manifest.txt`); clean Release build, 13 projects, 0 warnings,
  0 errors; full Release suite 2,771 passed, 0 failed, 0 skipped.
- Candidate official Windows x64 release: BepInEx 5.4.23.6,
  `BepInEx_win_x64_5.4.23.6.zip`, 642,076 bytes,
  SHA-256 `6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`.
  The official GitHub release API's digest matched a separately downloaded
  asset. No loader files were installed into any game directory.
- The loader has its own schema-v3 ownership tables and transaction owner ID,
  while sharing the existing durable journal and handle-based filesystem.
  External BepInEx 5 installations are used as-is; uninstall is limited to
  unchanged recorded files and restores only verified retained originals. A
  bounded retry for transient in-use directory
  removal keeps persistent locks fail-closed as `RecoveryRequired`.
- Focused Release results: loader installer 12/12, complete Installers 124/124,
  Infrastructure 616/616, and App 272/272; no skips. Final solution suite:
  2,790 passed, 0 failed, 0 skipped (Core 370, Catalog 1,408, Infrastructure
  616, App 272, Installers 124). Release solution build: 13 projects, 0
  warnings, 0 errors. Telemetry guard passed; NuGet audit clean across 13
  projects; fixture check reports 10 files up to date; Knowledge Vault check
  found no problems.
- SHA-256 comparison to the 355-file M0 manifest: 364 current files, 27
  changed, 9 added, 0 missing; build outputs excluded. The initial solution
  run exposed an in-use directory during crash recovery; the bounded retry and
  a deterministic temporary-root test now cover that case, and the final full
  suite passed.
- All filesystem tests used disposable temporary roots. No real game or user
  data was modified, no actual game was launched, and no commit or push was
  made. C4 was accepted by the owner on 2026-11-06.

### C5 sample plugin (implemented, verified and owner-accepted 2026-11-06)

- Added `mods/CryostationSampleMod/CryostationSamplePlugin.cs`. Its only runtime
  action is one fixed `Logger.LogInfo` line from the BepInEx `Awake` callback.
  The build script downloads or accepts the pinned BepInEx 5.4.23.6 archive,
  verifies its exact size and SHA-256, extracts only the real `BepInEx.dll`,
  checks the assembly version, and compiles a deterministic .NET Framework 3.5
  plugin against it. A compile-only Unity type shim is excluded from the plugin
  output and UMOD. The plugin references only BepInEx 5.4.23.6 and mscorlib 2.0.
- Added `cryostation-sample-mod` 1.0.0 to the unsigned local fixture catalog
  and package. Its manifest targets Inscryption and Skul, requires BepInEx
  `>=5.4.23 <6.0.0`, and declares no mod dependencies or extra required games.
  The fixture's compatibility metadata remains `unknown`: C7 has now verified
  that the plugin loads on Inscryption, but that log-only result does not
  establish broader gameplay compatibility. The Skul runtime attempt failed
  in the BepInEx preloader before the sample plugin could start because the
  game's `mscorlib.dll` lacks `System.Reflection.Module.GetPEKind`.
  The fixture cannot authorize installation; the launcher downloads and
  inspects the DLL as data and never loads it.
- `FixtureTests.The_cryostation_sample_plugin_is_a_single_bepinex_dll_for_both_supported_games`
  passed 1/1; the full Catalog suite passed 1,411/1,411. Two consecutive builds
  produced byte-identical plugin, package, and catalog hashes.
- Full Release suite: 2,793 passed, 0 failed, 0 skipped (Core 370, Catalog
  1,411, Infrastructure 616, App 272, Installers 124). Release build:
  13 projects, 0 warnings, 0 errors. Telemetry guard passed; NuGet audit found
  no vulnerable packages across 13 projects; fixture check reports 11 files
  up to date; Knowledge Vault check passed.
- No real game files or user data were modified, no game was launched, and no
  commit or push was made. The owner accepted C5 and authorized C6.

### C6 local crash reports (implemented, verified and owner-accepted 2026-11-06)

- Added bounded JSON reports in launcher-owned local app data, created before
  Avalonia starts. Startup/main-loop, dispatcher and background-thread fatal
  failures save once and terminate; concurrent fatal callbacks wait for the
  first write. Unobserved task failures save at most once without changing
  .NET's normal nonfatal behavior. No report is sent.
- Reports allow only a timestamp, versions, fixed exception categories,
  numeric HResults and metadata tokens/module GUIDs; no exception text, paths,
  URLs, arguments, arbitrary type/method names or personal identifiers.
  Limits: eight exceptions, 16 frames each, 32 KiB/report and 20 storage
  entries. Unique staged files, exclusive writer lease, no overwrite or
  automatic deletion. Existing linked ancestors are rejected.
- Settings has a Local crash reports status and manual sharing instructions.
  Failures appear in the shell and Settings; native fatal notices distinguish
  saved from unsaved reports without depending on Avalonia initialization.
  The existing design and logging IDs/bindings are preserved.
- Added the test-only `Launcher.App.CrashHost`; no production crash switch,
  additional production dependency, database migration or game-process
  behavior. Native captures used the preview library without discovery or
  production composition and disposable report directories.
- After final source changes:
  `dotnet build -c Release --no-restore --no-incremental`: 14 projects,
  0 warnings, 0 errors.
  `dotnet test -c Release --no-build --no-restore -m:1 --logger trx`:
  **2,823 passed, 0 failed, 0 skipped** (Core 370, Catalog 1,411,
  Infrastructure 633, App 285, Installers 124).
  There are 30 new C6 test cases (Infrastructure 17, App 13). Focused tests
  and the full suite cover privacy/schema/bounds, storage conflicts and
  links, concurrency, real crash paths, notification failure, normal exit,
  status events/disposal and UI layouts.
- Two earlier parallel full runs exposed unchanged installer crash-host
  failures: the previously documented
  `UnrecoverableTransaction_BlocksTheOtherGameIdUntilRepaired` sharing
  violation, and once
  `ProcessCrashRecoveryRetriesWhileTheCreatedDirectoryIsTemporarilyInUse`
  reporting the target busy. The target-identity class passed 9/9 alone;
  three complete project-serialized runs passed all tests (the final run
  includes the concurrent-fatal and local-drive-policy tests). No installer source/test was changed and
  no assertion was weakened or test skipped. The transient handle/lock owner
  remains UNVERIFIED; parallel-suite reliability is a remaining test limitation.
- Telemetry guard passed; NuGet audit clean across 14 projects; all 11 fixture
  files current. Native Settings (normal/unavailable, wide/compact) and real
  saved/failed-save message boxes were captured and inspected. Headless UI
  tests cover 760/1001/1280 logical-pixel widths. Knowledge Vault handoff was
  updated and its health check passed.
- Pre-C6 SHA-256 baseline: 369 repository files. Delta: 22 changed, 10 added,
  0 missing; no installer, catalog, fixture or sample-plugin file changed.
  Baseline, detailed delta and TRX evidence are retained in the session.
- Added files:
  `src/Launcher.Infrastructure/Diagnostics/{ICrashReportStatus,CrashReportDocument,FileCrashReportWriter}.cs`;
  `src/Launcher.App/Diagnostics/{CrashReportSession,CrashNotification}.cs`;
  `tests/Launcher.App.CrashHost/{Launcher.App.CrashHost.csproj,Program.cs,packages.lock.json}`;
  `tests/Launcher.Infrastructure.Tests/CrashReportTests.cs`;
  `tests/Launcher.App.Tests/CrashReportTests.cs`.
- Changed source/build files:
  `UniversalModLauncher.sln`;
  `src/Launcher.App/{App.axaml.cs,AppComposition.cs,Launcher.App.csproj,MainWindow.axaml,Program.cs}`;
  `src/Launcher.App/Resources/{AppStrings.cs,Strings.resx}`;
  `src/Launcher.App/ViewModels/{MainWindowViewModel.cs,ScreenViewModels.cs}`;
  `src/Launcher.App/Views/SettingsView.axaml`;
  `tests/Launcher.App.Tests/Launcher.App.Tests.csproj`.
  Documentation changes: this state, `ROADMAP.md`, `README.md`, `SECURITY.md`,
  `.github/copilot-instructions.md`, `docs/{ARCHITECTURE,DESIGN_SYSTEM,DEVELOPMENT_RESOURCES,INSTALLATION_SECURITY}.md`
  and ADR 0009; vault Home/hub updated separately.
- Residuals: best effort under fatal runtime/native/resource failures;
  GC-dependent unobserved tasks; same-user directory-swap race; no encryption;
  storage full/busy/unwritable is an explicit failure, not a saved report.
  Raw runtime/OS diagnostics are outside this feature. Exact rules are in
  `docs/INSTALLATION_SECURITY.md` > *Local crash reports (C6)*.
- No real game installation or normal launcher profile was modified, no
  actual game was launched, and no commit/push was made during C6. C5 and C6
  were accepted by the owner; C7 was authorized on 2026-11-06. The separately
  approved Inscryption and Skul copies are now complete; each game-copy launch
  still requires separate, immediate approval.

### C7 real-copy workflow (authorized; isolated copies complete)

- Read-only Steam preflight on 2026-11-06: Steam manifests and install folders
  reported Inscryption (1092790), Skul: The Hero Slayer (1147560), and
  CloverPit (3314790) installed. No game process was started and no game files
  were opened for content inspection or changed.
- The owner explicitly approved copying both Steam installations on
  2026-11-06. At approval, `E:\CryostationTestGames` did not exist and E:
  had 268.7 GiB free. Immediately before copying, both Steam manifests and
  install directories were revalidated; source trees had no reparse points;
  required space was checked. Only Inscryption and Skul were copied, never
  CloverPit or files outside their Steam install roots. Steam sources were
  not modified; no saves/configs outside the install roots were copied.
- Inscryption copy verified against its Steam source by relative file
  inventory, length and SHA-256: 224 files. Skul copy likewise verified:
  386 files. Total source bytes: 5,524,627,978. A first Skul attempt used
  its display title (containing `:`) as a folder name and failed with
  robocopy exit 16; the invalid destination was confirmed absent. The
  approved documented destination `...\Skul` was then used and every file
  hash verified. The Inscryption copy remains at `...\Inscryption`.
- A 610-file, per-file SHA-256/length baseline of the verified copies is
  retained only in the session workspace for post-uninstall restoration
  comparison; no binaries, saves, screenshots or game data were put in the
  Knowledge Vault or repository.
- After isolated launcher UI setup, both copies were rechecked against that
  baseline: 610 files present, 0 added/missing/modified. The isolated launcher
  profile now contains only the Inscryption test-copy registration; Skul is
  not registered. Registration changes only launcher-owned profile data.
- A later launch of each copy requires fresh, separate approval immediately
  before launch. C7 excludes launching Steam source installs. CloverPit stays
  Steam-only for `requiredGameIds` detection; C7 does not copy it.
- **Hosted catalog verified (2026-11-06):** the owner created the public GitHub
  Pages repository `Shyukidev/cryostation-catalog` with HTTPS enforced and
  uploaded catalog revision 2, its detached signature, and the sample UMOD.
  The live catalog, signature, and package each returned HTTP 200. The
  production-key signature verified as `Valid`; revision 2 names the correct
  `shyukidev.github.io` package URL. The live UMOD is 5,038 bytes with SHA-256
  `532b545220e52e6ffb8e921882338dfc764c411c82daae14426427bc4be931a9`.
  The missing installation database directory initially caused loader status
  to fail closed. Creating it in the isolated profile allowed the database to
  initialize; `AppComposition` now creates a configured directory, covered by
  `TheComposedLauncherRegistersInstallationServicesOnlyWhenConfigured`, which
  passed.
  The isolated app profile contains only the Inscryption test-copy
  registration. On the second monitor, the overview showed the approved copy
  path; loader status was available (Install enabled, Uninstall disabled).
  Browse Mods loaded revision 2 with one mod and `Signed` trust. At this
  pre-install stage the sample UMOD had not yet been downloaded or installed.
  The Download and Details buttons were
  fully visible on the primary display; the earlier second-monitor clipping
  was not reproduced. A headless bounds regression passes at 1280, 900, and
  760 px; the second-monitor case remains unverified. An app-driven BepInEx
  install was confirmed for the Inscryption copy, then failed closed with
  “The operation would affect files that the launcher cannot prove it owns.
  Nothing was changed.” Both test-copy roots contain pre-existing
  `doorstop_config.ini` and `winhttp.dll` files, which are among the pinned
  loader's install destinations. A read-only comparison of every pinned file
  destination and required loader directory found these are the exact planned
  conflicts in each copy; the UI itself did not list the paths. Both copies
  were rehashed against the 610-file baseline after the attempt with no
  differences. Do not remove, overwrite, adopt, or bypass ownership checks for
  these files. The owner subsequently approved a scoped transactional
  backup/restore path on 2026-11-07; it has been implemented and verified only
  on isolated temporary roots. At that point the app-driven install had not
  yet been retried on either copy. A first launch
  with only `LOCALAPPDATA` overridden resolved the standard Windows profile
  instead; it appended launcher logs and initialized an installation database
  whose tables all have zero rows. The pre-existing launcher database
  timestamp was unchanged. No game files were touched. The correct isolated
  launch sets both `USERPROFILE` and `LOCALAPPDATA`. Both copies were rehashed
  against the 610-file baseline: 0 added, missing, or modified. A coordinate
  click from the earlier session may have reached the unrelated foreground
  game; its effect is unknown. No input was sent to that game during this UI
  test. At the end of that pre-install check, no mod had been installed and
  neither test copy had been launched. Do not enable fixture install, add a
  temporary production trust root, or bypass signature checks.
- Current preflight confirms all three target/prerequisite games are present
  according to Steam, so it cannot demonstrate the absent-CloverPit block.
  Existing automated required-game tests use controlled detectors; never
  remove, rename or disguise Steam's actual CloverPit files to force a
  negative live result.
- Neither game has been launched. The unsigned development fixture remains
  non-authoritative. Never weaken signature checks or add a temporary
  production trust root. The owner must separately approve each game-copy
  launch after installation and prelaunch verification.

### C7 safe loader conflict remediation (authorized 2026-11-07)

The owner approved a scoped installer change to preserve safe pre-existing
files at pinned BepInEx loader destinations without changing either game copy.
Schema v3 records each retained backup's source transaction, workspace name,
file ID, size, and SHA-256. Only regular, non-reparse, single-link files are
eligible; unsafe entries remain conflicts. Install rollback restores the
original, and uninstall restores it only while both the installed loader file
and retained original still match their journaled identity and content.
Modified or missing files remain protected, and journaled crash recovery
preserves both versions or fails closed.

Verified with temporary roots: `BepInExLoaderInstallerTests` 19/19;
`Launcher.Installers.Tests` 131/131; and
`SqliteInstallationStoreTests` 13/13, including schema migration,
replacement/restoration, unsafe conflicts, tamper protection, and process
crashes. The crash-host test helper waits 250 ms after forced process exit
before recovery, stabilizing Windows handle release observed in crash tests.
No approved game copy was modified or used for this remediation. At that
point the app-driven install had not been retried, the sample UMOD had not
been installed, and neither copy had been launched. Full solution build
passed with 0 warnings and 0 errors; the solution test run passed 2,833 tests
with 0 failures and 0 skips.

### C7 app-driven installation and Inscryption runtime loading verified (2026-11-07)

In the isolated profile, the signed-catalog gate enabled the sample release
for the registered Inscryption copy. Cryostation downloaded the 5,038-byte
UMOD with SHA-256
`532b545220e52e6ffb8e921882338dfc764c411c82daae14426427bc4be931a9`, then
installed BepInEx 5.4.23.6 (pinned package SHA-256
`6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`) and
`cryostation-sample-mod` 1.0.0 through the app. The installed plugin DLL
matches the archive entry by SHA-256
`556748b139f6673115d8ed5c2a5d9194734cc91717bee6b9c637c9b50dc06fa9`.
The app and SQLite ownership store report both installations complete.

The retained originals of `doorstop_config.ini` (1,460 bytes, SHA-256
`4d5c6dfa0f771c6a5b1b0c559aca0bd0ece7d08b08fff894708dc3b73ce73cfc`) and
`winhttp.dll` (22,016 bytes, SHA-256
`cc643b54484f694a8e0e6641cac79d74141009afc9e24d826f6fd7fd48fd182a`) were
verified against the saved baseline. The post-install Inscryption inventory
has 244 files versus the 224-file baseline: 20 additions, one changed file
(`winhttp.dll`), zero missing files, and zero reparse points. The unregistered
Skul copy remains 386/386 files at baseline with no changes or reparse points.
One game-copy launch attempt was separately approved and made through
Cryostation. The app reported `Exited (code 0)` shortly after start. A
subsequent read-only process check found an `Inscryption.exe` process from the
Steam installation, not the approved copy. No process remained under the
test-copy path; the cause of the Steam-path process is unknown. No
`BepInEx\LogOutput.log` or other `.log` file was present in the game root, so
the expected sample-mod log entry was not found. The user asked that the
Steam process be left running for them to close; I did not interact with it.
The user later confirmed it was closed, and a subsequent read-only process
check found no Inscryption process. Possible writes by the Steam-launched game
or to its profile remain unknown; no file-write comparison was made. The launcher source
starts the resolved executable directly with `UseShellExecute = false`; this
confirms the initial launch method but does not explain the Steam-path process.
A read-only check found no `steam_appid.txt` beside the executable in the
approved test copy. Steamworks documents that
`SteamAPI_RestartAppIfNecessary` may relaunch through `steam://run/<AppId>`,
which starts from the Steam library installation rather than necessarily the
executable that called it; when `steam_appid.txt` is present, the API returns
false instead. Steamworks also documents that this file is needed for
`SteamAPI_Init` during direct development launches
([official reference](https://partner.steamgames.com/doc/api/steam_api)).
This is a plausible explanation, not evidence that Inscryption calls the API
or that the missing file caused the first observed process. After fresh
approval, I added a `steam_appid.txt` containing only Inscryption's App ID
(`1092790`) to the approved test copy and launched the selected executable
once through Cryostation. Read-only checks about 20 and 35 seconds later found
the Inscryption process still running from the test copy and no Steam-install
process. The test-copy `BepInEx\LogOutput.log` remained absent, so the sample
plugin load is not verified. The user later confirmed the test-copy process
was closed; a read-only check found no Inscryption process, and I removed only
the diagnostic file. Rehashing against the 224-file pre-install baseline
found the expected 20 loader/plugin additions and one changed file
(`winhttp.dll`), zero missing files, and zero reparse points. No unexpected
game-root changes were found. Subsequent read-only inspection found
`doorstop_config.ini` enabled and targeting the installed
`BepInEx\core\BepInEx.Preloader.dll`; that assembly and the sample plugin DLL
are present, and the plugin hash matches the UMOD entry. No generated
`BepInEx.cfg` or `BepInEx\LogOutput.log` was present. These checks do not
establish whether Doorstop or BepInEx loaded. Possible Steam/profile writes
remain unknown; no file-write comparison was made. The game copy
contains `Assembly-CSharp.dll`, `mscorlib.dll`, the Mono runtime, and
`UnityPlayer.dll`, but no `GameAssembly.dll` or IL2CPP metadata. This layout is
consistent with the BepInEx 5 Unity Mono target, but does not prove the
preloader ran. After fresh approval, a third launch through Cryostation used a
temporary `steam_appid.txt`; at 30 seconds, the only Inscryption process was
from the test copy, and no BepInEx log or sample marker was present. The user
closed it; a follow-up check found no Inscryption process, and only the
diagnostic file was removed. No post-launch inventory comparison was
performed, so other test-copy writes from that run are unknown. No further
launch, uninstall, or restoration was performed. With separate authorization,
I searched only the expected Unity profile `Player.log` for the exact sample
marker. The log exists, but the marker was not found; no other contents or
timestamp were inspected, and its association with this launch was not
established. Possible Steam/profile writes remain unknown; no file-write
comparison was made. Read-only source tracing confirms that the plugin logs
the expected marker, the UMOD fixture declares the installed plugin path, and
an empty working-folder setting resolves to the executable directory. No
obvious source/package/working-directory mismatch was found. A fourth,
separately approved Cryostation launch inspected process modules.
`Inscryption.exe` in the approved copy is x86, but its installed pinned
BepInEx `winhttp.dll` is x64; `Skul.exe` is x64. Repeated snapshots while the
Inscryption process ran did not show the test-copy proxy module, with no module
enumeration errors. No `BepInEx.cfg`, BepInEx log, preloader log, or game-root
Unity output log was created. The expected Unity profile `Player.log` was
updated after this launch, but its targeted startup/error search found no
Doorstop, BepInEx, preloader, or error lines. The test-copy process was closed
by the user and only the temporary `steam_appid.txt` was removed. No full
post-launch inventory comparison was made, so other game-copy writes are
unknown. This architecture mismatch explains the missing Doorstop/BepInEx
startup; runtime loading is not verified. Supporting x86 for Inscryption
requires an owner-approved loader change and a separately approved test-copy
replacement. Any further game-file change or launch requires fresh, explicit
approval; uninstall and restoration remain separately gated.

**Inscryption runtime verification (2026-11-07; supersedes the earlier unverified runtime
status):** After owner approval, the installer gained pinned x86 support for
Inscryption, and Cryostation replaced the known, unchanged x64 loader on the
approved test copy through its ownership and confirmation flows. Focused
validation passed: 22 installer tests, 5 loader-view-model tests, and 4
installation-service tests. The installed x86 `winhttp.dll` SHA-256 is
`a7dbf78f320144421fd964ef8d06c18b5b85ae419e7bda563360498f508185bd`. After
separate approval, the enabled Launch Game action was invoked through
Cryostation with the UI target verified as the test-copy executable and a
temporary `steam_appid.txt` containing only `1092790`. Read-only process checks
at 8 and 38 seconds found only the test-copy `Inscryption.exe`. Its
`BepInEx\LogOutput.log` records BepInEx 5.4.23.6 startup, chainloader startup
completion, and the exact marker `Cryostation Sample Mod loaded.` The game
remained open during the initial check. After the user confirmed closure, a
read-only check found no Inscryption process and I removed only the temporary
App ID file. No process was stopped and no post-launch file-inventory
comparison was performed at that stage. Inscryption was subsequently
uninstalled through the app; the final comparison below independently
verifies its restored originals alongside Skul.

### C7 Skul configuration migration and restored copies (verified 2026-11-07)

The owner explicitly authorized continuing the described Skul-copy repair,
bounded diagnostic, and cleanup steps without further approval prompts. This
did not authorize Steam-directory changes, global tool installs, publishing,
or a new roadmap phase.

**Confirmed cause:** the retained original `doorstop_config.ini` contained
`[UnityDoorstop] dllSearchPathOverride=2020.3.34`. Installing the pinned
modern configuration replaced it with a blank
`[UnityMono] dll_search_path_override`. The existing `2020.3.34` directory
was already in the pre-install baseline. All 79 files match the two public
archives below; no library was installed or replaced during this repair.

| Read-only archive audit | Compressed bytes | Files | Expanded bytes | SHA-256 |
|---|---:|---:|---:|---|
| [Unity 2020.3.34 libraries](https://unity.bepinex.dev/libraries/2020.3.34.zip) | 1,456,620 | 64 | 4,123,136 | `83a4fc4964f38f81a6794b2dca8a15389f19dea54cf07574b359e0f99789120d` |
| [Unity 2020.3.34 corlibs](https://unity.bepinex.dev/corlibs/2020.3.34.zip) | 5,516,263 | 15 | 15,619,584 | `beca463decea40f22eff0ed58b07adfc3435ac2d594811f0fc5359a731869417` |

Mono.Cecil metadata inspection found no `System.Reflection.Module.GetPEKind`
in the active managed core library (SHA-256
`273851173efbf8a0fba87abfba7814251b07dce1f60abbfe8a02f8ef66198f9e`).
The already-present alternate core library is 4,065,792 bytes, SHA-256
`0bc68581c27cfa3bf9dfc94d5b8f64e7fea175f21d34bb47ea4ccde2a749bbef`,
and contains the two overloads. Matching bytes establish this local
comparison, not the provenance of the original copy. The earlier suggestion
that many managed game files needed replacement is superseded.

**Persistent fix:** [BepInExDoorstopConfiguration](src/Launcher.Installers/BepInExDoorstopConfiguration.cs)
reads the held original configuration with a 16,384-byte limit, strict UTF-8
(optional BOM), and unambiguous legacy/current section/key matching, including
section-header comments. Malformed headers fail rather than hiding a setting. It
preserves only one explicitly configured, existing, game-root-relative Mono
library directory. Package-path validation and held secure directory handles
reject traversal, absolute paths, links, lists, expressions, missing targets,
and ambiguous settings before game writes. Empty/absent settings do not
invent an override. The official ZIP's pin and archive checks still run first;
only its configuration entry is derived in memory. The actual generated hash
and size are journaled and owned, while the original bytes and file identity
remain in the transaction's verified backup. No library files are adopted,
and other pinned settings, including the entrypoint, remain unchanged.

Three regression cases first failed against the old implementation.
After the fix, the Release build passed with **0 warnings/errors** and all
**2,884 tests passed**: Core 372, Catalog 1,411, Infrastructure 635, App 291,
Installers 175. The 33 added migration cases cover preservation/restoration,
the exact size boundary, unsafe/ambiguous inputs, modified generated files,
released handles after rejection, and real process-crash recovery before and
after commit. Final review also reproduced and fixed four section-header
edge cases; that hardening was checked by the final full suite without
another game launch. Commands:

```powershell
dotnet build UniversalModLauncher.sln -c Release --no-restore
dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore
.\tools\Assert-NoBuildTelemetry.ps1
```

Process-only telemetry opt-outs were set. No dependency restore or global
installation was needed; the build-telemetry assertion passed.

**Native app and runtime evidence:** the rebuilt app used the existing
isolated C7 profile and signed revision 2 source. Its normal confirmed loader
uninstall restored the legacy configuration and original proxy, including
their file IDs. Reinstall through the app then produced:

| Configuration | Bytes | SHA-256 |
|---|---:|---|
| Retained original, restored again after the trial | 900 | `88eed1abb418b3397694a6814ca0f37262e62d40404609b6e620e603f49f1705` |
| Pinned configuration before the fix (blank override) | 1,460 | `4d5c6dfa0f771c6a5b1b0c559aca0bd0ece7d08b08fff894708dc3b73ce73cfc` |
| Generated configuration with `dll_search_path_override = 2020.3.34` | 1,470 | `03ce15b26a18a409b6566f32fe578e3ff029fd3183341a5968526252eb2c85f2` |

The installed generated hash/size matched the ownership record. Relative to
the immediate pre-reinstall inventory, only this file's bytes changed.
No database records or tracked game files were edited manually.

One bounded diagnostic ran through Cryostation at **17:28 UTC** on
2026-11-07. The verified child process ran the approved Skul-copy executable
and loaded that copy's `WINHTTP.dll`. The fresh BepInEx log recorded
`BepInEx 5.4.23.6`, Unity `2020.3.34.10112156`,
`Cryostation Sample Mod loaded.`, and `Chainloader startup complete`.
After observing both required messages, the exact owned process was closed
normally through its window; Cryostation reported `Exited (code 0)`. The
bounded diagnostic completed in about four seconds, without gameplay input.
Only the diagnostic-owned App ID file was removed, after identity/hash checks
and process exit. Temporary log-redirection arguments were reset through the
app. All 407 prelaunch game files remained byte-for-byte unchanged; four
unowned BepInEx log/config/cache files were generated.

**Shared-profile limits:** an isolated launcher profile does not isolate
Unity PlayerPrefs. All 13 typed Skul preference values were captured before
launch and restored exactly using a Windows registry transaction that
checked the observed post-run values and failed on conflicting writes.
The Unity log was redirected to the diagnostic workspace. Save files and
existing Player logs were unchanged; all seven non-rotated shared-profile
files retained their hashes. Unity rotated four analytics event-cache files
into four new files. Those runtime-managed cache files were left alone, not
rewound or deleted to create a falsely pristine result. Network/cloud effects
were not measured; this is not a fully isolated gameplay test. Earlier
Inscryption profile effects remain unknown.

**Final owned-only restoration:** the sample and loader were uninstalled
through Cryostation, preserving generated/unowned runtime data. The final
comparison rechecked both copies against the original 610-file baseline:

| Copy | Original files verified | Current files | Missing/modified originals | Preserved unowned files |
|---|---:|---:|---:|---:|
| Inscryption | 224 | 228 | 0 / 0 | 4 |
| Skul | 386 | 391 | 0 / 0 | 5 |

Both preserve `BepInEx/LogOutput.log`, two BepInEx cache files, and
`BepInEx/config/BepInEx.cfg`; Skul also preserves its earlier preloader error
log. No reparse points or temporary App ID files remain. The restored Skul
configuration and proxy file IDs are respectively
`000000000000000000030000000703de` and
`0000000000000000000300000007040a`. The installation database has zero rows
in `installed_mods`, `owned_files`, `loader_installations`, and
`loader_owned_files`. The diagnostic game and launcher processes are closed.

C7's install/startup-marker/uninstall/original-restoration workflow is now
technically verified for both copies; owner acceptance is pending. This does
not verify broader gameplay, clean-machine behavior, or a public beta.
No Steam installation was written by these operations. No commit, push,
public catalog change, global installation, or next-phase work was performed.

## Phase 5.1 and Phase 6: updates, dependencies, and required games

Accepted by the owner on 2026-11-05.
Authorized by the owner on 2026-11-04 after accepting Phase 5. The owner asked
for two fixes (Phase 5.1) and for Phase 6, and accepted the recommended scope
below. [ADR 0008](docs/decisions/0008-updates-dependencies-and-required-games.md)
records the decisions.

| Question | Decision |
|---|---|
| Format change | `requiredGameIds` added in place to catalog v1 and UMOD v1: optional and additive. |
| Installation | Phase 6 itself was install-free; the separately authorized C3 milestone later wired gated Install/Update/Uninstall actions. |
| Installed state | At Phase 6 acceptance the contract was empty in production; C3 later wired the SQLite ownership source. `--dev-installed-state` remains a labelled display-only preview and disables game-changing actions. |
| CloverPit detection | Steam only: app 3314790, present when its appmanifest and install folder exist. Non-Steam copies are not recognized. |
| Gated actions | Download and Install are blocked while a required game is missing or unverifiable. Launching stays mod-agnostic. |
| Profiles | One active set of installed mods per game, with no isolation, and the limitation is shown. |

### Phase 5.1 (2026-11-04)

- **Steam-found games start without a manual selection.** `GameExecutableDefaults`
  (Core) names `Inscryption.exe` and `Skul.exe`. `GameInstallationService` fills
  in an available installation's executable with that file when none was
  selected and it is a regular, non-link file in the game folder
  (`GameExecutableSource.Detected`). A user's selection wins. The Phase 5
  planner still validates by handle immediately before every launch, so
  detection carries no launch authority.
- **Required game.** The InscryptionXCloverPit mod cannot be downloaded or
  installed unless both Inscryption and CloverPit are installed; see below.
- Tests: `GameExecutableDefaultsTests` (Core), `GameExecutableDetectionTests`
  (Infrastructure), and extended `GameLibrarySourceTests` and `LaunchUiTests`.

### M0 baseline (2026-11-04)

- SHA-256 manifest of 289 files (excluding `.git`, `.vs`, `bin`, `obj`,
  `TestResults`), identical to the final Phase 5 snapshot; kept in the session
  evidence folder `phase6-baseline`.
- `dotnet build UniversalModLauncher.sln -c Release --no-restore
  --no-incremental`: 12 projects, 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore`:
  Core 287, Catalog 1,259, Infrastructure 520, App 157, Installers 103;
  2,326 passed, 0 failed, 0 skipped.

### M1 Core

- `Launcher.Core.Mods`:
  - `ModUpdateEvaluator`: SemVer precedence against the catalog's
    `latestVersion`; states not installed, up to date, update available, newer
    than catalog, and release unknown.
  - `DependencyResolver`: deterministic and bounded (depth 8, 32
    dependencies), no backtracking, reports missing, unsupported, no matching
    release, conflict, cycle, and limit problems.
  - `ModEligibilityEvaluator` with `IRequiredGameDetector`: required games,
    supported game, and compatibility become blocking issues or warnings.
    Missing and unverifiable required games block.
  - `ModAssessor`: one pass over every catalog mod and installed mod, with each
    required game checked once per pass.
  - `InstalledModInfo`, `InstalledModsSnapshot`, and `IInstalledModsSource`.
- `ModRelease.RequiredGameIds` in `CatalogModels.cs`.
- Tests in `tests/Launcher.Core.Tests/Mods/`: 53 new tests.

### M2 Formats and fixtures

- `requiredGameIds` in `catalog.schema.json`, `umod.schema.json`,
  `CatalogDocumentReader`, and `UmodManifestReader`: optional, at most 8
  unique stable IDs.
- `InstalledStateDocumentReader` with the same strict rules: at most 256
  entries and 64 KiB.
- The fixture generator now writes 10 files: it adds the
  `fixture-requires-cloverpit` release and package and `installed-state.json`,
  and its 9-mod catalog covers update, dependency, and required-game cases.
  `docs/CATALOG_FORMAT.md` and `docs/MOD_FORMAT.md` describe the field and link
  ADR 0008.

### M3 Infrastructure and wiring

- `RequiredGameDetector`: library games are present when the launcher has an
  available installation; prerequisite games (CloverPit, app 3314790 in
  `SteamPrerequisiteGames`) only when Steam reports them installed; unknown IDs
  and failed checks are unverifiable and logged by exception type only.
- `EmptyInstalledModsSource` (production) and `DevelopmentInstalledModsSource`
  (`--dev-installed-state`; a missing, linked, oversized, or invalid file yields
  an empty source and a logged problem without a path). `Run-Launcher.cmd
  --fixtures` passes the option with the fixture catalog.
- `BepInExInstaller.ValidatePolicy` rejects a package that requires a game other
  than its target, because the adapter cannot verify another game.
- Architecture tests keep mods independent of installation and installation
  independent of launching and mods.

### M4 App and UI

- New: `ModStatusModel`, `ModTexts`, `GameModsViewModel`, `ModDetailsViewModel`,
  and `ModDetailsView`. Changed: Browse rows, the game overview, Installed
  Mods, the library summary, strings, and composition.
- Browse Mods rows show update and blocked states; the new details page lists
  required games, dependencies, compatibility, and the ten newest releases with
  their changelogs (each truncated at 2,000 characters); the game overview
  lists installed mods and updates, warns when an installed mod's required game
  is missing, states the single-profile limitation, and shows the preview
  banner; the library summary reads, for example, "2 installed mods · 1 update
  available · 2 installations detected" and says "checking for updates" or
  "update status unknown" instead of a count when it does not know.
- Download is disabled with an explanation while a required game is missing or
  unverifiable, a dependency cannot be resolved, or the release is marked
  incompatible. Without an assessment, every mod stays blocked.
- The design system is unchanged (existing tokens, badges, and info bars); no
  literal colors were added. The App has no command whose name contains
  "Install", and the isolation tests forbid references to installation types.
- Headless tests: `ModStatusUiTests`, `StringsTests`, `InstalledStateCommandLineTests`.
  The App suite was 256 passed, 0 failed, 0 skipped after M4.
- Visual verification used native screenshots of an isolated Release launcher
  (temporary profile, the fixture catalog, and the fixture installed-state file)
  at 1280, 1000, and 760 px: library, game overviews, Browse, the details page,
  and Installed Mods. The blocked states cannot occur natively on this PC
  because CloverPit is installed, so one headless Skia render of the real views
  was reviewed (blocked row, details page, game overview warning, library
  summary). The throwaway capture test was removed afterwards.
- The isolated launcher's normal Steam discovery read the owner's real Steam
  libraries read-only, because the Windows registry cannot be redirected to a
  temporary profile. It showed Inscryption's executable found automatically and
  Launch Game enabled; no game was launched and no game folder was opened by
  hand.

### M5 documentation (2026-11-04)

- Added [ADR 0008](docs/decisions/0008-updates-dependencies-and-required-games.md)
  and amended [ADR 0007](docs/decisions/0007-direct-game-launching.md): the
  default executable, and launching staying independent of mods.
- Updated for Phase 5.1 and Phase 6: this file, `ROADMAP.md`, `README.md`,
  `SECURITY.md`, `docs/ARCHITECTURE.md`, `docs/INSTALLATION_SECURITY.md` (a new
  section on update checks, dependencies, and required games),
  `docs/DESIGN_SYSTEM.md` (Phase 6 usage of the existing tokens; no new ones),
  `docs/CATALOG_FORMAT.md`, `docs/MOD_FORMAT.md`,
  `docs/DEVELOPMENT_RESOURCES.md`, `.github/copilot-instructions.md`, the
  `uml-dependency-management` and `uml-game-detection-launching` skills, and
  `catalog/fixtures/README.md`.
- Outside the repository: the project agent definition (the previous version is
  kept in the session evidence folder `agent-backup`) and the Knowledge Vault
  hub and Home note.

### M6 final verification (2026-11-04)

Every command ran from the repository root with the process-only telemetry
opt-outs set. Logs, the TRX files, and the SHA-256 delta are kept in the session
evidence folder `phase6-final`.

| Check | Command | Result |
|---|---|---|
| Restore | `dotnet restore UniversalModLauncher.sln --locked-mode` | exit code 0 |
| Telemetry guard | `.\tools\Assert-NoBuildTelemetry.ps1` | passed |
| Build | `dotnet build UniversalModLauncher.sln -c Release --no-restore --no-incremental` | 12 projects, 0 warnings, 0 errors |
| Tests | `dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore --logger trx` | 2,686 passed, 0 failed, 0 skipped |
| Vulnerability audit | `dotnet list UniversalModLauncher.sln package --vulnerable --include-transitive` | no vulnerable packages in all 12 projects |
| Fixtures | `python tools\fixtures\generate_development_catalog.py --check` | "Fixtures are up to date (10 files)" |
| Knowledge Vault | `powershell -NoProfile -ExecutionPolicy Bypass -File "E:\Copilot Proj\Knowledge Vault\.scripts\Check-Vault.ps1"` | "OK: no problems found" (24 notes, 25 files) |

- **Test counts.** The TRX outcome counts equal the console totals, and every
  outcome is `Passed`: Core 369 (M0: 287), Catalog 1,372 (1,259), Infrastructure
  584 (520), App 256 (157), Installers 105 (103); 2,686 in total, 360 more than
  the M0 baseline of 2,326. The four file-symbolic-link tests listed under
  *Symbolic-link rerun* are `Passed` by name.
- **SHA-256 delta against the M0 baseline** (289 files, same exclusions): 323
  files now; 231 unchanged, 58 changed, 34 added, 0 missing. The changes are the
  Phase 5.1 and Phase 6 sources, tests, fixtures, schemas, and documentation
  described above; no file was removed.
- **Architecture and security review** (searches over `src`, plus the passing
  architecture tests):
  - `Launcher.App` references only Core and Infrastructure. Only
    `Launcher.Installers.Tests` and `Launcher.Installers.CrashHost` reference
    `Launcher.Installers`, and `AppComposition` registers no installer or
    installation service.
  - `Launcher.Core.Mods` and `Launcher.Infrastructure.Mods` mention no
    launching, installation, installer, or process types, and the launching
    namespaces mention no mod types.
  - `UseShellExecute = false` is the only process-start setting in `src`. There
    is no `Kill`, `runas`, `Verb`, `Process.Start`, shell execute, job object,
    or close-window call, and the App has no Install, Update, or Uninstall
    command.
- **Cleanup.** Eight scratch folders left in `%TEMP%` by earlier phases
  (`uml-p5-m2-*` result folders and `uml-symlink-probe-*`; plain files only)
  were removed, and no launcher or test-probe process was left running.
- No real game was launched or modified, no real game folder was opened by hand,
  and no commit or push was made.

Evidence level: build, automated VSTest runs (including headless UI tests), and
native screenshots of an isolated Release launcher (M4), all on one Windows
development machine. Not verified: a real installation, a real game launch, a
clean machine, Windows 10, high contrast, other assistive technology, the hosted
CI workflow, and the owner's acceptance.

### Phase 6 limitations

- **Convenience gate.** The required-game check shows that a game is installed,
  not that the user owns it. An unsigned catalog can omit `requiredGameIds`, so
  the gate is as trustworthy as the catalog.
- **Steam only.** A CloverPit copy that Steam does not report is not recognized.
  The app ID is fixed in the launcher.
- **A launcher built before Phase 6 rejects a catalog or manifest that contains
  `requiredGameIds`**, because readers reject unknown properties.
- **One active profile per game.** There is no isolation or profile switching.
- **Installed state is a snapshot** read once at startup. Production has none;
  the preview exists only for review.
- **Game versions are not detected,** so a game-version range is shown as
  unconfirmed.
- **Downloads queue.** Retrying a failed download from the Downloads page is not
  gated, because the queue has no catalog knowledge. A cached package is inert.
  A future installer must evaluate `ModEligibilityEvaluator` on the union of the
  catalog and manifest `requiredGameIds`.
- **Staleness.** A game removed after a check is noticed on the next check.
- **UI.** The Browse scroll position resets after returning from details; the
  Installed Mods page shows per-game counts, with update details on each game's
  page; at 760 px the library summary strip is hidden, as in the approved
  baseline.
- **Evidence level.** Not verified: a real installation, launching a real game,
  the owner's own Steam layout beyond the read-only discovery above, Windows 10,
  high contrast, other assistive technology, a clean machine, and the hosted CI
  workflow.

## Phase 5 launching and process status

Accepted by the owner on 2026-11-04 (see *Phase 5.1 and Phase 6* for the
follow-ups). Authorized by the owner on 2026-11-02 after accepting Phase 4, using the
Phase 5 plan delivered the same day: direct executable launching only, with
`Launcher.Core.Launching` (models, contracts, validation, state) and
`Launcher.Infrastructure.Launching` (planning, process start/monitoring,
duplicate detection, profile persistence) kept independent of
`Launcher.Installers`. Catalog data, packages, and mods never supply
executables or arguments.

### M0 baseline (2026-11-02)

- SHA-256 manifest of 255 files (excluding `.git`, `.vs`, `bin`, `obj`,
  `TestResults`), byte-identical to the final Phase 4.1 snapshot (0 changed,
  added, or missing); kept in the session evidence folder `phase5-baseline`.
- `dotnet build UniversalModLauncher.sln -c Release --no-restore
  --no-incremental`: 11 projects, 0 warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore`:
  Core 135, Catalog 1,259, Infrastructure 392, App 137, Installers 102;
  2,025 passed, 0 failed, 0 skipped.
- No `Process.Start`, `ProcessStartInfo`, or process enumeration exists in
  `src` before Phase 5.

### M1 Core (2026-11-02)

- `src/Launcher.Core/Launching/`: `GameLaunchProfile` and
  `GameLaunchProfileRules` (at most 32 arguments of at most 256 characters;
  empty arguments allowed; control characters other than tab and unpaired
  surrogates rejected; lowercase game IDs), `LaunchPathRules` (canonical
  `X:\` paths only; UNC, `\\?\`, `\\.\`, `\??\`, relative, `.`/`..`, trailing
  dot or space, alternate data streams, reserved device names in any segment,
  and non-`.exe` executables rejected; executable at most 259 and working
  directory at most 258 characters; separator-bounded containment),
  `GameRunStatus` (Stopped, Starting, Running, Exited with code, Failed;
  instance counting; abandoned launches revert only a pending Starting),
  `GameLaunchError` with Win32 process-creation mapping, and the launch
  contracts (`IGameLaunchService`, `ILaunchProfileRepository`,
  `IGameLaunchPlanner`/`GameLaunchPlan`, `IGameProcessLauncher`/
  `IGameProcess`, `IRunningProcessProbe`, `IProcessElevation`).
- `Environment.IsPrivilegedProcess` was confirmed from the .NET runtime source
  to read `TokenElevation` on Windows and to throw when it cannot; the
  elevation adapter fails closed.
- `tests/Launcher.Core.Tests/Launching/`: 151 new tests. Lone-surrogate cases
  are built in code because attribute data cannot carry them. Core suite
  (Release): 286 passed, 0 failed, 0 skipped; build 0 warnings, 0 errors.

### M2 Infrastructure (2026-11-02)

- `src/Launcher.Infrastructure/Persistence/LauncherDatabase.cs`: the shared
  initializer. It applies the additive schema v2 (`launch_profiles` with a
  `CHECK` on the multiple-instance flag), migrates v1 in place under a write
  transaction, and refuses newer versions. `SqliteManualGamePathRepository`
  now opens through it.
- `src/Launcher.Infrastructure/Launching/`:
  - `SqliteLaunchProfileRepository` treats rows as untrusted (type, size and
    rule checks) and reports malformed rows as `InvalidDataException`.
  - `GameLaunchPolicy` supports only `inscryption` and `skul`.
  - `WindowsGameLaunchPlanner` validates by handle immediately before start:
    - The root resolves to a non-drive-root directory.
    - The executable opens without following a final reparse point, must be a
      regular disk file on a fixed drive with an `.exe` final path strictly
      inside the root's final path, and stays open with read-only sharing.
    - The working directory is opened and held, inside the root.
  - `WindowsGameProcessLauncher` uses `ArgumentList`, `UseShellExecute =
    false`, no verb, and maps Win32 errors without messages.
  - `WindowsRunningProcessProbe` filters by executable name, then matches by
    image path or file identity, including same-name hard-link aliases.
  - `WindowsProcessElevation` fails closed.
  - `GameLaunchService` provides per-game single-flight launching, a tracked
    and external duplicate check, cancellation only before creation, a
    monitor that never kills, and privacy-safe logging.
- `tests/Launcher.TestProbe` is a harmless WinExe that records its argv, cwd,
  and image path and exits on request. It is added to the solution and
  referenced only by `Launcher.Infrastructure.Tests`. Its lock file is new;
  `Launcher.Infrastructure.Tests/packages.lock.json` gained the project
  reference. No package was added.
- `tests/Launcher.Infrastructure.Tests/Launching/` adds 128 tests:
  - Repository: migration, concurrency, tampered tables.
  - Planner: links, hard links, devices, UNC and ADS paths, held handles.
  - Process launcher: exact hostile argv, exit codes, error mapping.
  - Running-process probe.
  - Service, with fakes and with real probe processes.
  - IL-level architecture tests.
- `tests/Launcher.Installers.Tests/LaunchingIsolationTests.cs` checks that the
  installer assembly references no `*.Launching` namespace and no
  `Process`/`ProcessStartInfo`.
- The launching IL scan covers every type, including compiler-generated ones:
  - No reference to Installations, Installers, Catalog, or Downloads.
  - Installation code does not reference launching.
  - No `ProcessStartInfo.Arguments`/`Verb` setter.
  - No `Process.Kill`/`CloseMainWindow` or `Process.Start(string, …)`.
  - P/Invokes are limited to an allowlist of eight reviewed kernel32 entry
    points.
  - Positive controls prove that the scanner sees real dependencies.
- Empirically confirmed by passing tests:
  - While a plan is held, the executable cannot be written, deleted, or
    renamed, and its folder and the game root cannot be renamed.
  - `Process.Start` succeeds while the executable is held with read sharing.
  - A non-PE `.exe` maps to `BadExecutableFormat`, and a missing working
    directory to `WorkingDirectoryNotFound`.
  - A stored `["\ud800"]` is rejected as malformed.
  - The probe receives 32 arguments exactly: quotes, empty, trailing
    backslashes, Unicode, `& ^ > %PATH% !PATH! $()`, and backticks.
  - 100 concurrent launches create exactly one process; an external instance
    blocks a launch unless multiple instances are allowed.
  - Cancelling after creation and disposing the service leave the probe
    running until it exits with its own code (5).
  - Sentinel paths and arguments never reach logs.
- Corrected the `IGameLaunchService.StatusChanged` contract comment: the
  `Starting` status is raised on the caller's thread.
- Residual risks (unchanged from the plan):
  - `CreateProcess` re-resolves the path. A link component that is not an
    ancestor of the opened file (for example a junction in the path) can be
    retargeted between validation and start.
  - Hard links into the root are allowed.
  - Only `DRIVE_FIXED` executables are accepted.
  - Processes whose image cannot be queried are ignored by the duplicate
    probe.
  - A monitor failure is reported as Exited with an unknown code.
  - A kill-on-close job object in a parent host would propagate to the game,
    because no breakaway is requested.
  - Steam detections have no executable and report "not configured" until
    the user selects one.
- Registered in the app in M3 (see below).
- Verification:
  - Release build: 12 projects, 0 warnings, 0 errors.
  - Focused launching tests: 128 passed four times in a row.
  - Full Release suite: Core 287, Catalog 1,259, Infrastructure 520, App 137,
    Installers 103; 2,306 passed, 0 failed, 0 skipped.
  - No probe process remained afterwards.

### M3 App and UI (2026-11-02)

- `AppComposition` registers `ILaunchProfileRepository` and
  `IGameLaunchService` as singletons. Nothing from `Launcher.Installers` is
  referenced or registered, and no command name contains "Install".
- New `GameLaunchViewModel`, one per game, owned by `GameViewModel`:
  - Shows the run status and supplies the launch availability and its reason.
  - Starts launches off the UI thread and ignores repeated clicks until the
    service answers.
  - Shows each launch error in its own message; cancellation is not an error.
  - Applies status events from any thread on the UI thread.
  - Loads options in the background once, when the overview first opens.
  - Tracks unsaved changes by profile value, with CR/LF-normalized argument
    lines.
  - `MainWindowViewModel.Dispose` disposes it; this stops observation only,
    and running games are unaffected.
  - Shadow Tower Abyss shows no launch status or options.
- `GameOverviewView`:
  - A run-status badge.
  - The existing Launch Game button, now showing "Starting…" and a reason
    tooltip when it is unavailable.
  - A launch-error InfoBar and a quick-exit InfoBar.
  - A **LAUNCH OPTIONS** panel:
    - Arguments, one per line, passed exactly as written.
    - A working folder, with a folder picker that only fills the field. On
      save, the service rejects a folder that is lexically outside a known
      game folder, and the planner checks again by handle before launch.
    - Allow more than one instance.
    - Save and Reset, with success, warning, and danger feedback.
- Launching stays disabled, with an explanation, when the game has no
  available folder or selected executable, when no launch service exists, or
  while the game runs and multiple instances are not allowed. There is no
  Stop action.
- `Styles.axaml` gained a "Form controls" section:
  - `field`, `fieldlabel` and `fieldhelp` classes.
  - A themed TextBox (including `.multiline`) and CheckBox in their normal,
    pointer-over, focus, checked, and disabled states.
  - The brass focus adorner now also covers CheckBox.
  - Only existing tokens are used.
- Strings: 70 new resource keys and 10 reworded. "Game not available" now
  reads "The game folder or its selected executable could not be found…",
  because a missing executable alone also produces it.
- Accessibility, found with native UI Automation and fixed:
  - The Launch button exposed its StackPanel type name; it now has an
    explicit name.
  - The custom `StatusBadge` and `InfoBar` controls were hidden from the UIA
    control view; Avalonia gives custom TemplatedControls a `NoneAutomationPeer`
    by default. They now set `AccessibilityView="Control"`, a control type,
    and a name/help text, and the options message is a polite live region.
  - Headless tests assert these peers.
- `tests/Launcher.App.Tests/LaunchUiTests.cs` adds 20 tests:
  - Argument round trip.
  - Exit-code formatting and error messages.
  - Status, tone, and availability.
  - A reason for every blocked launch.
  - The multiple-instance opt-in.
  - Responsiveness and click debouncing.
  - Failure and cancellation, including unexpected exceptions without
    logged details.
  - Cross-thread status.
  - Background option loading and dirty tracking.
  - Damaged or unreadable profiles.
  - Overview automation peers and keyboard launch.
  - No Shadow Tower Abyss options.
  - Form-control tokens.
  - The composed app offering launching only for supported games.
- Native Windows evidence:
  - The release build ran with a temporary `USERPROFILE`/`LOCALAPPDATA` and
    an isolated database.
  - Inscryption and Skul were manually registered to two temporary copies of
    the TestProbe; no real game ran.
  - Screenshots at 1280, 1000, and 760 px covered: Stopped, options focused,
    edited, and saved, Starting/Running, single-instance blocked, Exited
    (code 0), quick exit (code 3), and Failed (missing executable).
  - A native launch from the UI delivered `-windowed`, `--profile "Speed
    Run"`, and `-skip-intro` to the probe exactly, with the executable folder
    as the working directory.
  - One capture showed Save looking enabled after a game switch. Three
    sampling passes (cached switch, fresh first load, and focus, resize, and
    scroll) read Save as disabled through UIA and visually every time. The
    dirty logic is value-based and tested, so it is recorded as an
    unreproduced capture-time observation.
  - The temporary profile and probe copies were deleted afterwards. The real
    `%LOCALAPPDATA%\UniversalModLauncher\launcher.db` was last written before
    the Phase 5 baseline.
- Verification:
  - Release build: 12 projects, 0 warnings, 0 errors.
  - App tests: 157 passed, 0 failed, 0 skipped. Launching architecture (5),
    installer isolation (3), and launching isolation (1) tests passed.

### M4 documentation (2026-11-02)

- Added [ADR 0007](docs/decisions/0007-direct-game-launching.md) (direct game
  launching) and marked ADR 0006 accepted.
- Updated `docs/ARCHITECTURE.md` (Phase 5 dependency graph, launching
  isolation, schema v2), `docs/INSTALLATION_SECURITY.md` (*Game launching*
  section and log privacy), `SECURITY.md`, `README.md`, `ROADMAP.md`,
  `docs/DESIGN_SYSTEM.md` (form fields, text box, check box, run-status tones,
  custom-control accessibility, focus and loading states),
  `docs/CATALOG_FORMAT.md` (launch hints are not read),
  `docs/DEVELOPMENT_RESOURCES.md`, `.github/copilot-instructions.md`, and the
  `uml-game-detection-launching` skill.
- Outside the repository: the project agent definition and the Knowledge Vault
  hub were updated to the same state.

### M5 final verification (2026-11-02)

- Clean Release build (`--no-incremental`): 12 projects, 0 warnings, 0 errors.
- Full Release suite: Core 287, Catalog 1,259, Infrastructure 520, App 157,
  Installers 103; **2,326 passed, 0 failed, 0 skipped** (TRX: 0 not
  executed; 301 tests more than the 2,025 at M0).
- Telemetry guard passed; NuGet vulnerability audit: 12 projects clean;
  fixture check: 8 files up to date.
- SHA-256 against the 255-file M0 manifest: 24 changed (12 documents; App
  composition, strings, styles, game view models and overview view;
  `SqliteManualGamePathRepository.cs`, which now opens the shared schema v2
  initializer; the solution, Infrastructure test project and its lock file),
  34 added (ADR 0007, `GameLaunchViewModel.cs`, 5 Core and 10 Infrastructure
  launching sources including `Persistence/LauncherDatabase.cs`, 14 test
  files, and the 3 `Launcher.TestProbe` files), 0 missing.
- Review: `Launcher.App` references only Core and Infrastructure; nothing in
  the App or launching code references `Launcher.Installers`, and the
  installer project does not use launching. Source contains no
  `UseShellExecute = true`, `Arguments` command string, verb, `runas`, or
  `Kill` call. The architecture tests enforce the same rules.
- No real game was launched or modified; tests used temporary roots and
  copies of `Launcher.TestProbe`. The real
  `%LOCALAPPDATA%\UniversalModLauncher` data predates the M0 baseline. No
  test processes remained after the suite.
- Not verified: launching an actual game, a Steam-installed game's
  executable layout, Windows 10, high contrast, other assistive technology,
  and a clean machine. See ADR 0007 for the residual launch-time race and
  other documented limits.

### M5 retained-evidence verification (2026-11-02, 21:05 local)

- The original M0 manifest, build log and five TRX files were retained and
  inspected: 255 files, 11-project build with zero warnings/errors, and
  2,025 executed/passed tests. The draft's final M5 logs were not retained,
  so its results were not accepted solely from the preceding summary.
- Reran `dotnet build UniversalModLauncher.sln -c Release --no-restore
  --no-incremental` and `dotnet test UniversalModLauncher.sln -c Release
  --no-build --no-restore --logger trx --results-directory <evidence>/full-suite`.
  Fresh build: 12 projects, zero warnings/errors. Fresh tests: Core 287,
  Catalog 1,259, Infrastructure 520, App 157, Installers 103; **2,326
  executed/passed, zero failed/skipped**. All five TRX counters and all
  individual outcomes were checked, including the four file-symlink cases,
  real-process argument/concurrency/disposal cases, and isolation tests.
- Reran the telemetry guard, NuGet vulnerability audit (all 12 projects
  clean), fixture check (8 current files), and Knowledge Vault health check.
  Logs, TRX, every test name/outcome, the M0-to-final SHA-256 delta, and the
  final manifest are retained under the local session's
  `files/phase5-verified/`, with `Phase-5-report.md` indexing the evidence.
- Inspected the actual launch planner, process launcher/service/probe, profile
  rules, shared schema initializer, App composition/view model, architecture
  tests and controlled probe tests. Clarified ADR 0007 and the security
  document: the root handle is released after resolution; only executable
  and working-directory handles survive until process creation. Duplicate
  probing covers same-name candidates, and the launch gate is not a
  cross-launcher lock. These refine the documented residuals, not behavior.
- No source, test, project, dependency, or UI files changed during this
  verification pass. The full Phase 5 delta remains **24 changed, 34 added,
  0 missing**, with 231 baseline files unchanged (289 final files).
  Reviewed retained native screenshots; no new native game launch was needed.
- No controlled probe/crash-host processes remained. Normal launcher data
  still predates M0. No real game or user data was modified, no actual game
  was launched, and no commit or push was made. Phase 5 awaits owner review;
  Phase 4 stays accepted, isolated and unregistered; Phase 6 is unauthorized.

## Phase 4 BepInEx installer backend

Accepted by the owner on 2026-11-02 after the Phase 4.1 remediation, with the
limitations recorded below; the backend stays test-only and unregistered.
Authorized by the owner on 2026-11-02, limited to a BepInEx 5 Unity Mono
plugin adapter on Windows, temporary test directories, and no production
registration or UI. Decisions are in
`docs/decisions/0006-bepinex-installer-transactions.md`. Implemented:

- `Launcher.Core.Installations`: request and result models, conflict kinds,
  and the installation store and secure file-system contracts.
- `Launcher.Infrastructure.Installations`: `WindowsInstallationFileSystem`,
  which opens every component relative to a held handle with `NtCreateFile`,
  rejects reparse points, renames and deletes by handle, requires local fixed
  NTFS, and identifies files by file ID; and `SqliteInstallationStore`, a
  separate `installations.db` with ownership records, a transaction journal,
  `synchronous=FULL`, and cross-process per-target locks.
- `Launcher.Installers`: game layout and BepInEx 5 loader checks (metadata
  only), the fail-closed package policy, the planner with strict conflicts,
  and journaled transactions with rollback and crash recovery.
- `tests/Launcher.Installers.Tests` and the `Launcher.Installers.CrashHost`
  test process, plus `Installations` tests in `Launcher.Infrastructure.Tests`
  and `InstallerIsolationTests` in `Launcher.App.Tests`.

### Phase 4 remediation verification (2026-11-02)

The prior follow-up reproduced four regression cases across three defects:
SQLite could follow a linked workspace; recovery could accept modified backup
bytes after process death (for both replaced and removed files); and recovery
could delete a foreign directory after an interrupted create intent. These
regressions are now repaired:

- The Windows secure filesystem opens workspace ancestors component-by-component
  from the volume root, rejects reparse points, and holds handles that prevent
  those directories from being renamed or replaced while in use. The SQLite
  store holds guarded handles for the workspace, database, truncate journal,
  lock directory, and per-target lock files; it rejects unexpected WAL/SHM
  sidecars and database/journal hard links.
- Recovery verifies object identity, size, link count, and SHA-256 before
  restoring a backup or undoing a placed file. Real process-kill tests verify
  that modified backups for both replaced and removed files stop with
  `RecoveryRequired`.
- New directories are staged in the transaction workspace and their identity
  is journaled before they are moved into the plugin tree. Recovery does not
  infer ownership of an unacknowledged directory; ambiguous staged entries
  are preserved rather than deleted.
- The new SQLite junction, backup-tampering, and foreign-directory restart
  regressions pass. Same-mod update rollback restores both replaced and removed
  files. Existing enabled reparse-point, hard-link, ancestor-swap, concurrency,
  and real process-termination tests also pass.

Final commands, with process-only telemetry opt-outs:

```powershell
dotnet build UniversalModLauncher.sln --configuration Release --no-restore
dotnet test UniversalModLauncher.sln --configuration Release --no-build --no-restore --logger "trx;LogFileName=final-release-suite.trx" --results-directory <local-evidence-directory>
.\tools\Assert-NoBuildTelemetry.ps1
dotnet list package --vulnerable --include-transitive
python tools\fixtures\generate_development_catalog.py --check
```

Release build: 11 projects, zero warnings/errors. Tests: Core 135 passed;
Catalog 1,259 passed; Infrastructure 385 passed, 3 skipped; App 137 passed;
Installers 89 passed, 1 skipped. Total: **2,005 passed, 0 failed, 4 skipped**
(this run was before Developer Mode was enabled). The four skips are
file-symbolic-link tests; that environment could not create such links with
the available privileges. The telemetry guard passed; the vulnerability audit
reported no vulnerable packages across all 11 projects; the fixture
consistency check passed for 8 files.

The skipped tests were not waived: acceptance stayed blocked until they
executed, and no system settings or privileges were changed. They have since
run and passed; see the symbolic-link rerun below. Logs and
TRX evidence are retained in the local session evidence directory, not in the
repository or vault. No real game, save, configuration, or user mod directory
was accessed; no commit or push was made. Production UI and AppComposition
remain unchanged, the backend remains unregistered, and unsigned catalogs
still grant no installation authority.

Known limitations remain: local fixed NTFS only; per-directory case
sensitivity is not detected; hard links can be detected but not prevented;
missing or modified owned files have no repair path; power-loss recovery,
clean-machine behavior, and real-game behavior are unverified. Phase 5 and
production exposure require separate owner approval.

### Symbolic-link rerun (2026-11-02, Developer Mode enabled)

The owner enabled Developer Mode, and the four file-symbolic-link tests that
had been skipped were rerun. This rerun changed no system setting, test, skip
condition, or implementation.

- **Non-elevated capability check:** the shell ran at Medium integrity
  (S-1-16-8192), with the Administrators role inactive and without
  `SeCreateSymbolicLinkPrivilege` in its token. A separate probe process
  calling `File.CreateSymbolicLink`, as the tests do, created a file symbolic
  link in a temporary directory: it had the reparse-point attribute, the
  expected target, and readable content. The probe directory was removed.
- **The four tests**, the only callers of `TryCreateFileLink`, confirmed with
  `dotnet test --list-tests`:
  1. `Launcher.Installers.Tests.BepInExInstallerConflictTests.FileSymbolicLinkAtFileDestination_IsAConflict`
  2. `Launcher.Infrastructure.Tests.FixtureCatalogHandlerTests.DoesNotServeALinkedFile`
  3. `Launcher.Infrastructure.Tests.PackageDownloaderTests.ReplacesACachedPackageThatIsALink`
  4. `Launcher.Infrastructure.Tests.Installations.WindowsInstallationFileSystemTests.FileSymbolicLinksAreReportedAndNotOpened`
- **Individual runs** (`dotnet test <project> -c Release --no-build --filter
  "FullyQualifiedName=<name>"`): each reported 1 total and 1 passed; the TRX
  outcome was `Passed` with 0 not executed.
- **Release build** (`--no-incremental`): 11 projects, 0 warnings, 0 errors.
- **Complete Release suite** (`dotnet test UniversalModLauncher.sln -c Release
  --no-build`, exit code 0): Core 135, Catalog 1,259, Infrastructure 388, App
  137, Installers 90; **2,009 passed, 0 failed, 0 skipped**. The four tests are
  `Passed` in the suite's TRX files.
- The telemetry guard passed, and `dotnet list package --vulnerable
  --include-transitive` reported no vulnerable packages in all 11 projects.
  The fixture check (`python tools\fixtures\generate_development_catalog.py
  --check`) ran afterwards and reported "Fixtures are up to date (8 files)",
  exit code 0.

Evidence level: automated VSTest runs in a non-elevated process on one Windows
development machine with Developer Mode on. Not covered: a clean machine,
hosted CI, power loss, other volume types, and any real game. This does not
accept Phase 4; acceptance is the owner's decision, and Phase 5 remains
unauthorized.

### Phase 4 acceptance review (2026-11-02; not accepted)

The owner asked for an acceptance decision. The review inspected the source,
the per-project TRX files of the last full run, and the build outputs instead
of relying on the verification report, and an adversarial reviewer read the
installer source. It changed no source, test, setting, or game file.

- **Approved conditions that hold.** Reparse-point, hard-link, ancestor-swap,
  and concurrent-modification tests exist and passed
  (`WindowsInstallationFileSystemTests` 26, `BepInExInstallerTransactionTests`
  18, `BepInExInstallerConflictTests` 21). `BepInExInstallerCrashTests` (10)
  kill a separate process at every Staged, operation, BeforeCommit, and
  Committed boundary of an install, update, and uninstall, and during rollback
  and recovery, then recover in a new process. The update-rollback test
  restores replaced and removed files with their original file IDs. The
  adapter accepts only the `inscryption` and `skul` BepInEx 5 plugin layout.
  All 130 installer-related tests passed in the 2,009-test run.
- **Isolation holds.** `Launcher.App` has no reference to
  `Launcher.Installers`, `AppComposition` registers no installation service,
  the App `bin\Debug` and `bin\Release` outputs contain no `Launcher.Installers`
  file, and the three `InstallerIsolationTests` pass. The installer source has
  no `Process.Start`, shell call, or environment-derived path, and the tests
  use only GUID-named temporary directories. No `installations.db`,
  `transactions\`, or `locks\` exists under `%LOCALAPPDATA%\UniversalModLauncher`,
  and no test directory remains in `%TEMP%`.
- **Open findings,** confirmed by reading `InstallationTransactions.cs`,
  `BepInExInstaller.cs`, and `SqliteInstallationStore.cs`. None is reproduced
  by a test, none can delete game or user files outside the launcher
  workspace, and none is in the documented limitations:
  1. A created directory is moved into the plugin tree, its handle is
     disposed, and it is reopened by name without comparing its file ID with
     the journaled one. A replacement in that window is adopted: a failed
     transaction then cannot be proven undone (`RecoveryRequired`, and the
     target stays blocked), and a successful one records an ID that matches
     nothing, so uninstall leaves the directory in place.
  2. `TargetSession.Open` checks only that the workspace and game root share a
     volume. The workspace is not required to be outside the game folder, as
     `docs/ARCHITECTURE.md` describes it.
  3. A target is keyed by `gameId:rootId`. One folder registered for two game
     IDs, which the manual executable picker permits, gets separate locks and
     ownership.
  4. Recovery depends on the workspace surviving. Replacing it after a crash
     discards the journal and backups, and a fresh database reports nothing to
     recover. This is inherent to a local journal.
  5. Lower priority: backups are not re-checked for hard links before the
     commit (the planner checked them), and post-commit cleanup deletes
     journaled names in the launcher-owned transaction directory without
     file-ID checks.
- **Decision.** Phase 4 stays **not accepted**. Proposed remediation: fix 1-3
  with tests, then record 4-5 as limitations; alternatively the owner may
  accept with all five recorded. The backend stays unregistered, and Phase 5
  stays unauthorized until the owner decides.

### Phase 4.1 remediation (2026-11-02; not accepted)

The owner approved remediation of the review findings only: no Phase 5, no
production registration, temporary directories and controlled test processes
only. A SHA-256 manifest of 254 files was taken before any change.

- **Finding 1 (R1, fixed).** After a staged directory moves into the plugin
  tree, the installer reopens it and compares its file ID with the journaled
  staged ID. A mismatch disposes the handle and throws
  `InstallationIntegrityException`; the foreign directory is never adopted,
  the rollback cannot prove the undo, so the result is `RecoveryRequired` and
  the target stays blocked until the foreign directory is removed. The staged
  handle cannot remain held for later moves into the directory: its DELETE
  access would block them. The new `DirectoryMovedBeforeReopen`
  checkpoint lies between the move and the reopen.
- **Finding 3 (R2, fixed).** A target is the game root's file identity
  (volume serial and file ID). The game ID is still validated as a supported
  game but no longer selects the lock, ownership records, or recovery
  journal, so two game IDs naming one folder share all three.
- **Finding 2 (R3, fixed).** `OpenRoot` now returns `ISecureRootDirectory`,
  which exposes the file IDs of the held ancestors from the volume root down.
  `TargetSession.Open` rejects a workspace whose held identity equals the game
  root, is among the root's ancestors, or has the root among its own. It also
  rejects a workspace other than the one holding the database
  (`IInstallationStore.WorkspaceId`). The comparison uses held handles, so a
  differently spelled path does not bypass it. The drive-root handle must
  resolve to the actual volume root (`GetFinalPathNameByHandleW` with
  `VOLUME_NAME_NONE`), not a mapped subdirectory that would hide ancestors.
  Query failure rejects the root. This guard is tested using actual volume,
  temporary-directory, and invalid handles, without creating device mappings.
- **Finding 4 (R4, documented).** Crash recovery depends on the installation
  workspace and its `installations.db` surviving. If either is removed or
  replaced after a crash, recovery evidence can be lost or disconnected;
  a missing database is recreated empty by the test-only store and reports
  nothing to recover, even if backup files survive. Future
  production wiring must use a stable workspace location and fail visibly when
  the expected store is missing instead of creating an empty one. No
  production wiring or database location was added.
- **Finding 5 (R5).** *Cleanup (fixed):* after a commit, a workspace file is
  deleted only while its opened handle still has the journaled file ID and
  size; anything else stays in the transaction directory, and the transaction
  stays committed with cleanup pending. Initial completion reports that
  cleanup will be retried; recovery returns `RecoveryRequired` while an
  unexpected entry remains. It does not roll back the committed game files.
  *Backup hard links (documented):* no commit-time
  recheck was added. The launcher deletes only its own workspace link to a
  backup, so an extra hard link created elsewhere keeps the old content at a
  path the launcher neither owns nor deletes; a rollback already requires a
  link count of 1 and returns `RecoveryRequired` otherwise. A late-link check
  cannot prevent link creation; backup single-link status at commit is not
  guaranteed, and the optional check is deferred.
- **Tests added (16).** `BepInExInstallerTargetIdentityTests` (9): both game
  IDs resolve to one target; in-process and cross-process `Busy` for the
  other game ID; another game ID's install conflicts with the owned file
  (`OwnedByOtherMod`) and can uninstall it; an unrecoverable transaction
  blocks the other game ID until repaired; workspace equal to (differently
  cased path), inside, or containing the game root is rejected; a workspace
  without the database is rejected. In `BepInExInstallerTransactionTests`:
  `DirectorySwappedBeforeItIsReopened_IsNotAdopted` and
  `CleanupAfterCommit_DeletesOnlyTheJournaledWorkspaceFiles` (distinct
  identity/same size and same identity/changed size, with deterministic
  replacement and recovery), plus
  `CleanupAfterCommit_ReportsPreservedUnexpectedEntries`. In
  `WindowsInstallationFileSystemTests`:
  `OpenRootRecordsTheHeldAncestorIdentitiesFromTheVolumeRoot`,
  `VolumeRootGuardAcceptsTheActualVolumeRoot`,
  `VolumeRootGuardRejectsASubdirectoryHandleWithoutChangingIt`, and
  `VolumeRootGuardFailsClosedWhenTheHandleCannotBeQueried`. The new
  checkpoint is part of the in-process failure injection and of the
  process-kill boundaries, which now assert that it is reached for install
  and update.
- **Residual limitations and hypotheses.** No actual `subst` or
  `DefineDosDevice` mapping was created; the underlying handle guard was
  tested instead. Live device-namespace remapping, in-place reparse-tag
  changes to held ancestors, NTFS file-ID reuse, and per-directory case
  sensitivity remain unverified. After an R1 swap the directory moved away is
  left empty and untracked. Binding the store to the workspace is a deliberate
  contract addition. Old test-only `gameId:rootId` journal records are not
  migrated to the new identity-only key; previous test workspaces must not be
  reused for recovery with this version. No production migration is included.
  Power loss, other volume types, real games, clean-machine testing, and
  hosted CI remain unverified.

Verification on 2026-11-02, with the process-only telemetry opt-outs:

- `dotnet build UniversalModLauncher.sln -c Release --no-restore --no-incremental`: 11 projects, 0
  warnings, 0 errors.
- `dotnet test UniversalModLauncher.sln -c Release --no-build --no-restore`
  (TRX enabled): Core 135/135, Infrastructure 392/392, Catalog 1,259/1,259,
  App 137/137, Installers 102/102; **2,025 passed, 0 failed, 0 skipped**.
  TRX records confirm all 16 new tests and all four file-symlink tests ran.
- Focused Release filters: `WindowsInstallationFileSystemTests` 30/30;
  `BepInExInstallerTargetIdentityTests|BepInExInstallerTransactionTests|BepInExInstallerCrashTests`
  40/40. The latter includes actual process termination and restart at the
  new checkpoint for install/update, plus all other transaction boundaries.
- Telemetry guard passed; `dotnet list UniversalModLauncher.sln package
  --vulnerable --include-transitive --no-restore` reported no vulnerable
  packages in all 11 projects; fixture consistency reported 8 files current.
- Final implementation/tests were inspected, including supported-game input
  validation, handle lifetime and failure paths, ownership sharing, and
  preserved committed state on cleanup failure. All 3 App isolation tests
  pass; no installer reference, service registration, or installer assembly
  in App outputs was found. No installer artifacts exist in the normal
  launcher data directory; all writes/tests used isolated temporary trees.
- SHA-256 comparison against the 254-file pre-remediation baseline:
  236 unchanged, 18 changed, 1 added, 0 missing. The session evidence folder
  `phase41-verified` contains build/test/audit logs, TRX results, test-result
  CSV and the complete hash delta; the original `phase41-baseline` is retained.
  No dependency version, lockfile, catalog, App source, or UI file changed.
- Knowledge Vault health check passed. No real game data or system setting
  was modified. No commit or push. Phase 4 is not accepted; Phase 5 is
  unauthorized.

### Original draft checks on 2026-11-02 (Phase 4; superseded for acceptance)

Baseline before Phase 4: a SHA-256 manifest of 224 files, a Release build
with zero warnings, and 1,877 passed and 2 skipped tests. With the
process-only telemetry opt-outs:

- `dotnet restore UniversalModLauncher.sln --locked-mode` and
  `tools\Assert-NoBuildTelemetry.ps1` passed.
- `dotnet build -c Release --no-incremental --no-restore`: 11 projects, zero
  warnings and zero errors.
- `dotnet test -c Release --no-build --no-restore`: Core 135/135, Catalog
  1,259/1,259, Infrastructure 379 passed and 3 skipped (382), App 137/137,
  Installers 86 passed and 1 skipped (87); 1,996 passed, 4 skipped, 0 failed.
  All four skips need permission to create file symbolic links, which this
  machine lacks: the two Phase 3 link tests,
  `WindowsInstallationFileSystemTests.FileSymbolicLinksAreReportedAndNotOpened`,
  and `BepInExInstallerConflictTests.FileSymbolicLinkAtFileDestination_IsAConflict`.
  Junctions and directory reparse points are tested without that privilege.
- `dotnet list package --vulnerable --include-transitive` reported no
  vulnerable packages in any of the 11 projects. No package was added.
- `python tools\fixtures\generate_development_catalog.py --check` confirmed
  that the 8 generated fixture files are current.
- The installer tests cover install, same-version no-op, update, and
  uninstall; layout, loader, request, package, and policy rejections; each
  conflict kind in the install, update, or uninstall cases where it applies;
  junctions raced into
  planned directories, files raced into destinations, attempts to write,
  move, or delete held files and to move every ancestor, hard links created
  during a transaction, package rewrites, an injected failure at every
  Staged, operation, and BeforeCommit point, disk-full and cancellation
  injection, and blocked or interrupted rollbacks. An update
  rollback restores both replaced and removed files with their original file
  IDs. Each failed case asserts that the game tree, file IDs, and store are
  unchanged and that no absolute path appears in the message.
- Crash recovery: the crash host process was killed at every Staged,
  operation, BeforeCommit, and Committed boundary of an install, update, and
  uninstall, during a rollback, and during recovery; a new process then
  recovered to the exact previous state (before commit) or the completed
  state (after commit), and ownership records matched the files on disk. A
  blocked operation in one process made the target `Busy` for others, and
  independent targets proceeded concurrently.
- `InstallerIsolationTests` confirmed that `Launcher.App` does not reference
  `Launcher.Installers` or the installation namespaces, that `AppComposition`
  registers no installation services with or without a catalog, and that no
  view model exposes an install command.

Not verified: any real game or real BepInEx installation, power loss, ReFS,
removable, or network volumes, per-directory case sensitivity, a clean
machine, and the hosted CI workflow. Production
locations for the installation database and workspace, a confirmation UI, and
signed catalog metadata do not exist.

## Phase 3 catalog and downloads

Authorized by the owner on 2026-11-01; decisions are in
`docs/decisions/0005-catalog-and-downloads.md`. Implemented:

- `Launcher.Catalog`: strict, bounded readers for catalog v1 and UMOD v1
  (`catalog/catalog.schema.json`, `catalog/umod.schema.json`,
  `docs/CATALOG_FORMAT.md`, `docs/MOD_FORMAT.md`) and `UmodPackageInspector`,
  which checks a package in memory and writes nothing.
- `Launcher.Core`: catalog models, stable IDs, semantic versions, version
  constraints, the catalog service contract, and the download queue.
- `Launcher.Infrastructure`: an HTTPS-only client with timeouts, redirect
  checks, and bounded retries; a catalog service with a per-URL cache, ETag
  revalidation, and rollback protection; and a downloader that stages each
  package, checks its size and SHA-256, inspects it, and keeps it under
  `downloads\packages`. At most two downloads run at a time.
- `Launcher.App`: Browse Mods and Downloads pages built from the existing
  design system, with loading, empty, not-connected, error, and success
  states. The catalog source comes from `--catalog-url <HTTPS URL>` or
  `--dev-fixture-catalog <folder>`; `Run-Launcher.cmd --fixtures` uses the
  development fixtures. No catalog URL is built in.
- Generated development fixtures in `catalog/fixtures`, including entries
  that fail verification on purpose.

### Verified locally on 2026-11-01 and 2026-11-02 (Phase 3)

With the process-only telemetry opt-outs:

- `dotnet restore UniversalModLauncher.sln --locked-mode` and
  `tools\Assert-NoBuildTelemetry.ps1` passed.
- Debug and Release solution builds: zero warnings and zero errors.
- `dotnet test`: Core 135/135, Catalog 1,259/1,259, Infrastructure 349 passed
  and 2 skipped (351), App 134/134; 1,877 passed, 2 skipped, 0 failed. The
  skipped `PackageDownloaderTests.ReplacesACachedPackageThatIsALink` and
  `FixtureCatalogHandlerTests.DoesNotServeALinkedFile` need permission to
  create file symbolic links (Developer Mode or administrator), which this
  machine lacks, so those two link checks are unverified here.
- `dotnet list package --vulnerable --include-transitive` reported no
  vulnerable packages in any of the eight projects.
- `python tools\fixtures\generate_development_catalog.py --check` confirmed
  that the generated fixtures are current.
- A manual mutation check broke 12 security checks one at a time: user
  information in URLs, the redirect limit, TLS-failure retries, redirect
  fragments, the SHA-256 comparison, re-verification of a cached package,
  UMOD inspection, staging cleanup, same-revision and lower-revision catalog
  rollback, the cached-catalog hash, and linked fixture folders. The test
  suite failed for each mutant, and every source file was restored.
- The tests found that a malformed catalog cache state could crash catalog
  loading; it is now discarded like other corrupt caches.
- The fixture-mode app was driven through Browse Mods and Downloads, and
  screenshots at a 1280x800 window and at the 760x540 minimum size (125%
  display scaling) showed the approved design. One defect was fixed: the
  Downloads scrollbar overlapped the panel edge. The not-connected Browse
  state and the empty Downloads state were also checked. The in-progress
  bar was not captured because fixture downloads finish almost instantly;
  view-model tests cover that state. Session-created development data was
  deleted afterwards.

Not verified: a real remote catalog host, catalog signing (since
implemented in Cryostation milestone C2), a clean machine, assistive technology and high-contrast modes, and
the hosted CI workflow. The two symbolic-link tests skipped at that time ran
and passed later (see Phase 4).

## Phase 2 local game library

- `Launcher.Core` owns installation records and service contracts;
  `Launcher.Infrastructure` implements read-only Steam discovery, validated
  manual paths, and SQLite persistence; `Launcher.App` maps results into the
  existing Library and game overview.
- Steam discovery reads the Windows Steam registry location, `libraryfolders.vdf`
  and supported app manifests for Inscryption and Skul. It does not write Steam
  metadata or game files. Steam app IDs were checked against the official
  [Inscryption](https://store.steampowered.com/app/1092790/Inscryption/) and
  [Skul](https://store.steampowered.com/app/1147560/Skul_The_Hero_Slayer/) pages.
- Manual directories are validated as existing absolute directories. Manual
  executables are validated as existing `.exe` files for Inscryption/Skul only.
  Shadow Tower Abyss uses a directory registration only; no ISO or emulator is
  selected or inspected. All manual registrations are labeled unverified.
- `launcher.db` stores only manual path registrations under local application
  data. Removing one deletes only its SQLite row. Launching and mod actions
  remain disabled.
- Automated fixture tests cover multiple Steam libraries, malformed VDF,
  manifest identity/traversal, directory/executable validation, persistence,
  missing paths, and unchanged synthetic game files. No real Steam
  configuration, installation, ISO, emulator, or user game data was used in
  tests.
- Verified locally: locked-mode restore; a full Release rebuild with zero
  warnings/errors; Release tests (98 app + 16 infrastructure); the generated
  Avalonia telemetry-import guard; and NuGet vulnerability audit (no vulnerable
  packages reported). NuGet supply-chain review confirmed central package
  management and audit are enabled; package source mapping is not enabled and
  the repository uses one NuGet source. Direct dependency nuspecs declare MIT
  or Apache-2.0 licenses. `Launcher.Core` now has explicit Debug/Release solution
  mappings, and its Release output was verified after fixing a missing mapping.
- `Run-Launcher.cmd`, added at the owner's request, restores in locked mode,
  runs the telemetry-import guard, builds, and starts the launcher for manual
  testing (Debug by default; `--release`, `--no-build`, `--no-pause`, `--help`).
  Verified on 2026-11-01: help and unknown-option exit codes (0 and 2), the
  pause after an error, a shell-opened run equivalent to a double-click, Debug,
  `--no-build` and Release runs from another working directory, and the
  same-configuration running-launcher check. Each launcher was closed through
  its window, the script returned 0, and the launcher log recorded only
  start/stop information events. The hint for `--no-build` without an existing
  build was not exercised.
- Not verified: whether discovery on a real Steam installation is correct (the
  run-script check started the app on the development machine, where the
  Library showed Inscryption and Skul as found in Steam and Shadow Tower Abyss
  as not detected; overviews and detected paths were not reviewed), native
  folder/file dialogs, clean-machine behavior, or any game-specific
  executable/compatibility assumptions. These were deliberately excluded from
  automated tests.

On the development machine, the exact color RGB(13,11,12) shows as black on
screen and is captured as fully transparent black (alpha 0) by both PrintWindow
and screen copies. A plain WinForms window reproduces it: an RGB(13,11,12)
panel captures with alpha 0 while an adjacent RGB(13,11,13) panel captures
correctly. It is an environment issue, not a launcher bug, but it shows as
specks in captures of very dark artwork.

## Phase 1 audit and repository

- The enclosing workspace is not a Git repository and holds independent
  projects. No previous launcher project was found. This project was created in
  a separate directory and initialized as a new Git repository; all project
  files are uncommitted and no remote was configured or published.
- Windows x64; .NET SDK 10.0.302, runtime 10.0.10, SDK MSBuild 18.6.11, and
  Git 2.52.0 were available. No global tools were installed.
- The solution contains the Avalonia app, concrete local logging infrastructure,
  and their test projects. Core, Catalog, Installers, and SQLite are deferred
  until they have real responsibilities.

## Verified locally on 2026-11-01 (Phase 1)

With process-only `DOTNET_CLI_TELEMETRY_OPTOUT=1` and
`AVALONIA_TELEMETRY_OPTOUT=1`:

- `dotnet restore --locked-mode` passed using the checked-in lock files.
- `dotnet build` passed with zero warnings and zero errors.
- `dotnet test` passed: 10 app/navigation/headless UI cases and 5
  infrastructure/logging cases.
- Windows UI Automation launched the native window, selected all four
  accessible navigation items, verified their headings, resized to the minimum,
  and confirmed all items and the heading remained visible. The owned test
  process exited normally. Its local log contained structured lifecycle and
  navigation events.
- The source audit found filesystem access only in local logging; tests used
  isolated temporary directories. No real game files were accessed or changed.
- A NuGet vulnerability query reported no known vulnerable packages at the time
  it was run. The configured GitHub Actions workflow itself has not run.
- The CI-equivalent commands passed locally. The telemetry-import guard also
  accepted a harmless package-path property and rejected two prohibited import
  forms and a missing-restore fixture.

The logging size test initially assumed a hard 1 MiB file limit. Serilog rolls
after reaching the threshold and writes each event whole; the test and README
now explicitly verify/document that behavior and the seven-file retention cap.
An initial telemetry guard also mistook a NuGet package-path property for an
import; the guard now parses actual MSBuild import elements and passes the
positive and negative fixtures above.

## Privacy and remaining verification

Avalonia.BuildServices enables anonymous build-time telemetry by default. The
initial .NET CLI audit, scaffolding, restore, build, and test commands ran
without explicit telemetry opt-outs; early Avalonia builds also imported the
telemetry target. The upstream tools may have sent build/usage telemetry, but
actual transmission and its contents were not verified. The
Avalonia build-service targets are now excluded and their absence is checked;
subsequent commands and CI set both process-only opt-outs. The launcher itself
has no runtime telemetry or automatic diagnostic sending. C6 adds the
owner-approved local-only reports described above. Since 2026-11-27 Settings
can export a diagnostics zip to a place the user chooses; redaction of paths
and local names is best effort, and the file is never sent by Cryostation
(an IL scan test checks that the diagnostics code has no network dependency).

A clean Windows machine, Windows 10 specifically, high-contrast modes, other
assistive technology, public packaging, and the hosted CI workflow remain
unverified. Native UI Automation and headless tests do not replace user visual
and accessibility review.

## Open owner decisions

Answered on 2026-11-05 (ADR 0009): the name (Cryostation), the license (MIT),
catalog signing (ECDSA P-256, key offline on the owner's PC), hosting (public
GitHub, created on approval), packaging (Inno Setup `setup.exe`, no code
signing for the beta), crash reports (always local), the installation database
and work folder, CloverPit assets (loaded at runtime from the player's own
copy, never redistributed), CloverPit detection (Steam only), and profiles (one
per game for now). Named profiles were approved on 2026-11-28 and their ten design
decisions taken the same day (ADR 0011). Still open: the catalog's public URL and the repository
name, whether the catalog and UMOD v1 limits suit the planned mods, and a
privacy policy text. The repair question was answered on 2026-11-28: the owner
approved "Verify files and repair" (a clean reinstall of the same version from
the signed catalog; a changed file is never overwritten; the loader is verified
but not repaired), see *Verify files and repair*. The frozen/cold redesign was requested on 2026-11-06 and
is implemented (ADR 0010), followed the same day by the reference restyle (the
ADR's amendment); both await the owner's review.

## Next actions

1. Owner review of the Cryostation arctic visual identity and its reference
   restyle (ADR 0010 and its amendment), ideally including real-pointer hover
   and a check at the owner's usual display scaling. Later UI work follows the
   tokens in `docs/DESIGN_SYSTEM.md`.
2. Review/accept C7's completed technical workflow: both sample runtime
   markers verified, all 610 original files restored, and unowned runtime
   data preserved. The Skul setting-migration regression is resolved; no
   library replacement or additional startup diagnostic is currently needed.
   The signed revision 2 catalog is unchanged. Continue C8-C10 in
   [ADR 0009](docs/decisions/0009-cryostation-sample-mod-and-beta-readiness.md)
   order after the applicable gates: C8 is prepared (script, publish layout,
   notices; 2026-11-27), but installing Inno Setup and building setup.exe
   still require explicit approval, as do the per-user/per-machine and
   deployment-model choices; public repository creation
   and publishing also require approval. Clean-machine testing remains due
   before the public beta. Preserve the approved UI and the documented
   shared-profile limitations.
3. Decide whether licensed artwork should replace the placeholders and record
   permissions as described in `docs/ARTWORK.md`.
4. Phase 4 was accepted by the owner on 2026-11-02 after the Phase 4.1
   remediation, with its recorded limitations (see *Phase 4.1 remediation*).
   Phase 5 was accepted on 2026-11-04.
5. Phase 6 was accepted on 2026-11-05. ADR 0009 separately authorizes C3 to
   expose the installer, its database and workspace locations, and the
   sample-mod workflow against game copies. Install/Update require a current
   signed catalog; the development fixture cannot authorize installation.
   Any installer must run `ModEligibilityEvaluator` on the union of catalog
   and manifest `requiredGameIds` before it changes anything.
6. Steam URI, emulator, or Shadow Tower Abyss launching and Phase 8 each need
   separate owner approval. Named profiles were approved and decided on 2026-11-28
   (ADR 0011).
7. Owner review of "Remove all mods" and "Export diagnostics" (2026-11-27):
   the new controls and the six changed visual-baseline shots, one real run
   against the test game copies, and the native save dialog. Refresh the
   visual baseline only after that review.
8. Owner review of "Verify files" and "Repair" (2026-11-28) and of the
   ADR 0006 amendment they needed; one real verify and one real repair
   against the test game copies. The lead's security review of the feature
   is pending.
9. Named profiles (2026-11-28): the security review's findings are fixed;
   owner review of the Profiles section and of the deviations listed in ADR 0011
   (*Phase 1 implementation*, *Security review fixes*); one real switch against
   the test game copies.
