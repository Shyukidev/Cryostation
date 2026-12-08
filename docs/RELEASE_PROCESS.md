# Proposed mod release process

This is a future workflow, not an implemented publisher. The launcher must not
need access to mod source repositories or developer workspaces.

1. The mod owner confirms ownership and redistribution permissions for every
   included file and selects an approved license and public/private-by-link
   hosting policy.
2. The separate mod repository builds the mod; the publisher then packs a
   versioned package with a declarative UMOD manifest (v1, or v2 when a
   BepInEx preloader patcher is included) and only its declared, permitted
   files, using `tools/UmodPacker` (see [Packing a mod](#packing-a-mod)).
3. Automated checks validate the finalized schema, paths, compatibility,
   dependency constraints, file sizes/hashes, and archive limits. Compute the
   package SHA-256 and exact size from the final bytes. The packer does both:
   it checks the package with the launcher's own `UmodPackageInspector` and
   prints the size and SHA-256 of the file it leaves in place.
4. Publish the immutable package to an owner-approved HTTPS host, for example
   an authorized GitHub Release asset. Update a static catalog with version,
   size, digest, compatibility, and changelog.
5. Sign catalog/release metadata using the finalized and reviewed trust,
   key-custody, rotation, and revocation process. Validate it as a consumer
   before announcing a release.

ADR 0009 has since fixed the license (MIT, "Shyukidev"), catalog signing
(ECDSA P-256, owner-held offline key), hosting (a public GitHub repository,
created only on the owner's explicit approval) and packaging (an Inno Setup 6
`setup.exe` without code signing for the beta). The catalog's public URL is
decided (owner, 2026-12-06): `https://shyukidev.github.io/cryostation-catalog/catalog.json`
is built into the launcher and used when no catalog option is given, so the
installer's shortcuts need no argument (see
[CATALOG_FORMAT.md](CATALOG_FORMAT.md#retrieval-caching-and-rollback)). A
catalog published there must be signed with `cryostation-prod-1` before
players can install from it; the launcher refuses an unsigned document at that
address and does not cache it.

Catalog signature lifetime (owner policy, 2026-12-06): each production
signature is issued for 90 days (`tools/CatalogSigner sign` default
`--valid-days 90`; the 400-day maximum stays a technical limit only), and the
catalog is re-signed about every 3 months, before the current signature
expires. A catalog whose signature has expired falls back to unsigned in the
launcher, so Install and Update stop working until it is re-signed. Re-signing
an unchanged catalog only replaces `catalog.json.sig`; a changed catalog needs
a higher `revision` and a new signature. Revisions only increase: a reset needs
a revision above every previously signed one, or a launcher update that removed
the old key (see
[rollback protection](CATALOG_FORMAT.md#retrieval-caching-and-rollback)).

**Backup key and emergency procedure (owner decisions 2026-12-07 and
2026-12-08).** The launcher trusts `cryostation-prod-1` and the offline backup
key `cryostation-backup-1`. Sign routinely with `cryostation-prod-1` only. Use
`cryostation-backup-1` only when `cryostation-prod-1` is lost or stolen: every
launcher that accepts a catalog signed with it refuses `cryostation-prod-1` for
good ("backup retires prod key"), and the signer warns about that. Emergency
steps: (1) set the catalog's `revision` to the current Unix time; (2) sign it
with `--key-id cryostation-backup-1 --published <downloaded published
catalog.json>` (never `--no-published-check` to switch to the backup key while
the old key is still trusted); (3) verify and publish it; (4) post a security
notice on the GitHub Releases page and the catalog site. Launcher builds older
than the one that added `cryostation-backup-1` do not trust it and refuse the
backup-signed catalog, so the notice tells their users to update. A
compromised backup key, or removing `cryostation-prod-1` from the trust roots,
still needs a launcher update. On a PC whose data folder's
`catalog\signed-revisions` was moved aside and whose cached catalog is gone,
the production key is accepted again until a backup-signed catalog is loaded.

**Pinned signer (security audit 2026-12-07, finding M2).** Never sign with a
signer compiled at signing time (`dotnet run` builds whatever the working tree
holds, and that process decrypts the production key). Build it once after
reviewing `tools/CatalogSigner`, `src/Launcher.Catalog`, `src/Launcher.Core` and
the root build files: `tools\CatalogSigner\Pin-SignerBuild.ps1` (start only with
`powershell -NoProfile`; Release, locked restore with only the repository's
`NuGet.Config`, `-p:StartupHookSupport=false`, `--disable-build-servers`, output
`artifacts\signer-pinned\<time>` created with a protected DACL, `pin.json` with
every file's SHA-256 and one SHA-256 over the source inputs). Since the
2026-12-07 audit (V3, M4, L1, L6, L11) the build runs through the Microsoft-signed
`Program Files\dotnet\dotnet.exe` in the repository root with an allow-listed
environment (no `DOTNET_*`, `COREHOST_*`, `COMPlus_*`, `CORECLR_*`, `MSBuild*`,
`NUGET_*` or other inherited variable MSBuild would turn into a property) and a
30-minute limit. The source hash (`sourceHashVersion` 2) covers the three project
folders except only each project's own top-level `bin\` and `obj\`, includes the
pin script itself, and includes every auto-imported build file
(`Directory.Build.props/.targets/.rsp`, `Directory.Packages.props`,
`Directory.Solution.*`, `NuGet.Config`, `global.json`) between the projects and the
repository root. Pin and Verify refuse when such a file exists above the
repository, when the inputs hold a junction, or when the per-user MSBuild
extension folder holds files. Since the fix-round review (2026-12-07, H1) Pin never
builds in the workspace, whose `obj\` folders MSBuild imports `*.props`/`*.targets`
from and reuses intermediates from: it copies exactly the hashed source inputs
(each file read once) into a new folder `<local application data>\cryostation-build-<32 hex>`
created with a protected DACL (verified after creation), requires the copy to hash
to the same source-tree value and to hold no `bin\` or `obj\` folder, runs a locked
restore (the copy's `NuGet.Config` only) and `dotnet publish --no-restore` in the
copy with the copy's root as working directory, writes the published bytes into
the protected pin folder and deletes the private folder. NuGet packages come from
the user's global packages folder (`%USERPROFILE%\.nuget\packages`, private to the
profile on the development PC), checked by NuGet against the lock files' content
hashes. `pin.json` then also records `"buildIsolation": "private-copy"`. Hashes use .NET SHA-256. Record the printed
`pin.json` SHA-256 outside the workspace (password manager or paper) and in
`PROJECT_STATE.md`. `Pin-SignerBuild.ps1 -Mode Verify -PinDir <folder>` checks the
binaries against `pin.json`, that the pinned runtimeconfig.json sets
`System.StartupHookProvider.IsSupported` to `false`, and that the sources are
unchanged (pins without `sourceHashVersion` 2 cannot be compared and must be
re-pinned). `-Mode PrintConstants -PinDir <folder>` prints the PowerShell block
(pin stamp, `pin.json` SHA-256, every file's SHA-256; names limited to
`[A-Za-z0-9._-]` segments) to paste into `Publish-Revision3.ps1`;
`artifacts\catalog-rev3\maintenance\Splice-Recreate.ps1` copies it and the shared
helper block into `Recreate-CatalogRepo.ps1`, and `Parse-Check.ps1` confirms both
are identical. PrintConstants refuses a `pin.json` without `sourceHashVersion` 2 or
higher, and both owner scripts refuse a pin whose `pin.json` lacks
`sourceHashVersion` 2 or higher or `"buildIsolation": "private-copy"` (fix-round
review M1), so a pin from before these fixes cannot be pasted back in. The pin
embedded on 2026-12-07 (`20261207-171101`) predates them and is refused until the
signer is pinned again.

Final-batch review (2026-12-07, H1, M1, L1). The user's `%TEMP%` can be written by
other local accounts (the Codex sandbox accounts hold Modify on it), and MSBuild
passes compiler response files (`.rsp`) through it. Pin therefore creates
`<private build folder>\tmp` with the same protected DACL and gives it to dotnet
as TEMP and TMP; the script's own TEMP/TMP point there too while the private
folder exists, and the previous values are restored before it is deleted. Pin now
has the root privacy check the other scripts had: it refuses to start while the
repository root, or any folder from it down to `artifacts\signer-pinned` or to a
source project, can be written or is owned by another account (run
`Protect-ReleaseFolders.ps1 -Mode Apply`, not elevated), and it checks that chain
again right before it creates the pin folder. **Repository root handle (Pin,
`Publish-Cryostation.ps1`, `Build-Setup.ps1`):** at the start each opens the
repository root without delete sharing and records its volume serial number and
file ID. While the handle is open, neither the root nor any folder above it can be
renamed or replaced. Each refuses if the root path later resolves to another
folder: Pin before it reports success (the new pin folder is deleted), Publish
before it writes the manifest, Build-Setup before the setup gets its final name
and again at the end. **Ancestor warnings:** the folders above the repository
root are outside the privacy chain (changing the workspace ACL is the owner's
decision), so the three scripts only warn about each one that grants another
principal DELETE, DELETE_CHILD, WRITE_DAC, WRITE_OWNER or GENERIC_ALL (Pin and
Publish also warn when another account owns it). A volume root cannot be
renamed or deleted, so DELETE alone is not reported for it. On the development
PC the owner had Authenticated Users' DELETE removed from `E:\Copilot Proj`
itself on 2026-12-07 (children unchanged; previous DACL saved in
`.claude\autodev\audits\tob-20261207\workspace-acl-before.txt`), so no
warning is expected there now.

**Key path hardening (security audit 2026-12-07, findings H1, H2, M1, M2).** The
owner-run scripts `artifacts/catalog-rev3/Publish-Revision3.ps1` (sign and
publish) and `Recreate-CatalogRepo.ps1` (recreate the Pages repository, no key)
start only as `powershell -NoProfile -ExecutionPolicy Bypass -File <script>` and
refuse otherwise. Before starting one, the owner hashes it with
`certutil -hashfile <script> SHA256` in a separate window and compares the value
with an outside record (an edited script could skip its own checks). The script
prints no hash for comparison (V2): the owner types at least the first 16 hex
characters of the script's SHA-256 and of the `pin.json` SHA-256 from that record,
and the script stops on a mismatch. git and gh are used only from Program Files
with a valid Authenticode signature (Git for Windows signer Johannes Schindelin;
GitHub, Inc.), never from PATH (V4). Downloads use a bounded HttpClient (HTTPS,
no redirects, 120 s and 64 MiB per file) and every git/gh call has an overall
timeout after which its process tree is killed (V14).
The script itself hashes every file of the pinned bin folder against its inline
table (no child script decides), requires startup hooks to be disabled in the
pin, and never runs the signer from the workspace (V1): before each signer run,
and before the key dialog, it writes a verified copy of the pinned files into a
new folder in the user's local application data folder created with a protected
DACL (user, SYSTEM, Administrators; owner and DACL checked), re-checks the copy's
hashes and DACL right before the start, runs it through the Microsoft-signed
`Program Files\dotnet\dotnet.exe` with every `DOTNET_*`, `COREHOST_*`,
`COMPlus_*` and `CORECLR_*` variable removed, and deletes the copy afterwards.
`tools\security\Protect-ReleaseFolders.ps1 -Mode Apply|Check` gives the signer,
catalog, installer, UIA run and mirror folders a protected DACL and checks it
(V16). Since the fix-round review it handles the whole repository root first (so
`src\`, `tools\`, `tests\`, every `obj\` and `bin\` and `.git` are covered) and adds
`artifacts\publish`. Apply refuses to run elevated and refuses a folder that is or
contains a junction (listed; nothing changed). It protects the folder itself first
(owner, then the whole DACL replaced), scans for reparse points again, and only
then resets the entries below (`icacls <folder>\* /reset /T`) and sets the owner
below; `icacls /T` was observed to descend into a junction on a scratch folder,
which is why the scans come first and in between (L1). Apply does not revoke
handles opened before it ran (final-batch review L2): a process of another
account that already had a file or folder open keeps that access. After Apply,
sign out the other accounts' sessions or reboot, then run `-Mode Check` before
signing, publishing or building the setup. Removing the inherited
`Users` read rule also removes read access for other local accounts (for example
the Codex sandbox accounts on the development PC). Before the key dialog, `catalog.json` must hash to the
reviewed `$CatalogSha`, the parsed releases (id, version, package URL, SHA-256,
size) and revision are shown, and the owner types YES; the new signature must
name that catalog hash. An existing signature is reused only with at least 30
days left, and `expiresAt` is printed. The SHA-256 of the catalog, signature and
each package is recorded at verify time, and before the push YES every committed
blob (`git cat-file`) must match it; a `.gitattributes` or any unexpected file
in the commit is refused. Status logs hold path-free lines only (no transcript).
Since the final-batch review (2026-12-07, H2) `Publish-Revision3.ps1` no longer
works in `%TEMP%`: its work folder (clone, downloads, live copies) is a new
`<local application data>\cryostation-rev3-<32 hex>` created with the protected
DACL and checked, with a protected `tmp` subfolder that git, its helpers and the
signer get as TEMP/TMP/TMPDIR; it is deleted at the end and on every stop. Every
git call (in both owner scripts, from the shared helper block) gets
`-c core.hooksPath=NUL -c core.fsmonitor=false` (plus `core.autocrlf=false` and
`core.symlinks=false`) and runs with `GIT_CONFIG_GLOBAL=NUL`,
`GIT_CONFIG_NOSYSTEM=1` and no other inherited `GIT_*` variable except
`GIT_TERMINAL_PROMPT`. Because the system gitconfig is no longer read, the
settings the push needs are passed with `-c`: the Git Credential Manager from
`Program Files\Git` by full path (Authenticode-checked, signer GitHub),
`http.sslBackend=openssl` and the installed CA bundle. After the push YES the
script checks again that the work folder is private, that HEAD, `origin/main` and
the commit list are the ones shown before the YES, and that every committed blob
still matches the recorded hash; it then pushes that commit id (not a ref) to the
fixed URL. The mirror `E:\CryostationCatalog` is written from the downloaded bytes
held in memory that were hashed, never by copying a file again.
Key retirement (2026-12-08): before signing, `Publish-Revision3.ps1` downloads the
live `catalog.json.sig` as well (same bounded HTTPS download and host, into the
work folder as `published-catalog.json.sig`, next to the downloaded catalog) and
checks it with the pinned signer against the `cryostation-prod-1` public key
(`Valid` or `Expired` passes). If it was made with `cryostation-backup-1`, the
script stops and points to the emergency procedure above: once the backup key
has signed a published catalog, the next one is signed with `cryostation-backup-1`,
never with `cryostation-prod-1`. A missing signature, or one that verifies with
neither key, also stops it. Right before the signer starts, both downloads must
still have the hashes recorded at download time, and the sign call passes the
signature with `--published-signature`. `Recreate-CatalogRepo.ps1` never signs,
so it is unchanged.
Residual: the scripts, the sources and the private copy are writable by the
same user who runs them, so the owner's off-workspace `certutil` comparison is
the trust anchor; the protected DACLs only keep other local accounts out.

**Recreating the catalog repository.** `Recreate-CatalogRepo.ps1` replaces the
history of `Shyukidev/cryostation-catalog` with one commit holding the same
`catalog.json`, `catalog.json.sig` and `.umod` files byte for byte (plus an empty
`.nojekyll`). It has the same start check, signed-tool, timeout and private
signer copy rules as the publish script. It needs `gh` signed in as Shyukidev
with the `delete_repo` scope, downloads and checks the live files against inline hashes, the local mirror and
the pinned signer, stops if the repository has forks, builds and checks the
commit offline, and deletes only after YES and the typed repository name; then it
creates the public repository, pushes without force, enables Pages (main, `/`,
HTTPS) and waits until the live files match. The catalog URL is offline between
the delete and the new Pages deployment; launchers keep their cached catalog.
It works in `artifacts\catalog-recreate\<time>` (protected by
`Protect-ReleaseFolders.ps1`); git, gh and the signer get TEMP/TMP/TMPDIR in its
`tmp` subfolder, created with the protected DACL and checked at the start, before
`git init` and before the delete. Only that `tmp` folder is deleted at the end and
on a stop; the run folder keeps the status log, the snapshot and the new commit
for recovery.

Revision check (owner decision, 2026-12-07): the signing step passes the
catalog that is published now, downloaded to a local file first (the signer
never uses the network). From the repository root, with the pinned signer
(`<pin>` = `artifacts\signer-pinned\<stamp>`, in a `-NoProfile` window with the
runtime variables removed, as the owner-run script does):

Download the live `catalog.json.sig` too and keep it beside the downloaded
catalog as `<downloaded published catalog.json>.sig` (or pass it with
`--published-signature`): signing with `cryostation-prod-1` reads it and
refuses (exit code 1, before the passphrase) when it is missing, does not
verify for the published catalog with a trust root, or was made with
`cryostation-backup-1`, which retires `cryostation-prod-1`. With
`--no-published-check`, signing with `cryostation-prod-1` still needs
`--published-signature <live catalog.json.sig>` and refuses when that signature
was made with `cryostation-backup-1`; without it the signer exits 1 and writes
nothing.

```powershell
& "$env:ProgramFiles\dotnet\dotnet.exe" <pin>\bin\cryostation-catalog-signer.dll sign --catalog <new catalog.json> --key <private-key.pem> --key-id cryostation-prod-1 --published <downloaded published catalog.json>
& "$env:ProgramFiles\dotnet\dotnet.exe" <pin>\bin\cryostation-catalog-signer.dll verify --catalog <new catalog.json> --key-id cryostation-prod-1 --public-key <base64 public key> --published <downloaded published catalog.json>
```

`sign --published` reads the published file with the launcher's own catalog
parser and 4 MiB document limit and applies the launcher's rollback rule
before it asks for the passphrase. It refuses to sign (exit code 1, nothing
written) when the new `revision` is lower than the published one, when it is
equal but the document changed, or when the published file is missing,
too large or not a valid catalog. It never falls back to signing. An equal
revision with a byte-identical document is the 3-monthly re-sign and is
allowed. `verify --published` applies the same check and fails even when the
signature itself is valid. Both also refuse when `--published` names the same
file as `--catalog` (same full path, or the same volume and file ID, which
catches hard links, short names and junctioned folders); if the file IDs of
the two files cannot be read, the files cannot be told apart and the command
refuses. It refuses the same way, before the passphrase, when both paths
exist but either cannot be opened for that check (for example while another
program holds it without sharing); a path that does not exist is reported by
the read that follows (q100). A `--catalog` path that is not a seekable file (a pipe or device)
is refused as well.

`sign` refuses (usage error, exit code 2) without `--published` unless
`--no-published-check` is given instead, and then prints a warning (security
review 2026-12-07, signer defaults). The waiver exists because two legitimate
cases have no published catalog to pass or need a lower revision: the very
first publication, and a reset after a launcher update that removed the old
key. Never use `--no-published-check` to switch to the backup key while the
old key is still trusted. Every other production signing passes `--published`. `sign` also refuses, before the passphrase, a
`--key-id` that is not one of this build's catalog trust roots
(`CatalogTrustRoots`), and after decrypting refuses a private key whose public
key is not that root's. `verify` checks against the built-in trust roots by
default (`--key-id` alone picks one); `--public-key` with `--key-id` is an
override and says when that key is not this build's trust root. The commands
above stay valid. A signer built from this source needs a new pin
(`Pin-SignerBuild.ps1`) before the owner scripts use it. The check compares with
the catalog that is online now; if an earlier, higher revision was ever
published with a valid signature (for example before a rollback of the
hosted file), still compare against that highest signed revision by hand.
Check the local catalog and signature files with `verify` before uploading
them.

The repository name and release permission are
still open. Do not publish a
release, embed credentials in the client, or create a release workflow until
those decisions are approved.

## Packing a mod

`tools/UmodPacker` writes the package; it never signs, uploads or edits a
catalog. From the repository root:

```powershell
dotnet run --project tools\UmodPacker -- pack --spec <pack-spec.json> --out <package.umod>
```

The pack spec format, the v1/v2 rule and the package layout are in
[MOD_FORMAT.md](MOD_FORMAT.md#authoring-packages). Keep the input files in the
spec's folder; inputs elsewhere (for example a mod's `dist` folder) need
`--allow-outside-inputs`, and UNC, device, mapped-network-drive, `subst`-drive
and alternate-data-stream paths are always refused, as are symbolic links on
the way to an input (a junction to a plain local folder path works). The output path must be
on a local drive too, with the same link rules. Check the printed `input:` lines before using the package.
Write the package outside any game folder and outside other repositories
(the packer refuses both, also through links and junctions); inside this
repository use the git-ignored `artifacts\` folder. The output lists
`sizeBytes` and `sha256`; copy them into the catalog release
(`packageSizeBytes`, `packageSha256`) together with the package's HTTPS URL,
then raise the catalog `revision` and sign it as above. Never publish a file
the packer reported as moved but not confirmed. The package bytes are
reproducible on the same OS with the same .NET version (`global.json` pins
the SDK), so packing the same inputs again there reproduces the same
SHA-256; a changed package needs a new version, never new bytes under a
published one.

## Packaging (C8)

**Status: C8 prepared; setup.exe built, silently installed/uninstalled and started once on the dev PC on 2026-11-27 (Inno Setup 6.7.3, owner-approved); owner acceptance pending.** Since 2026-12-07 the setup is built only
through `packaging\Build-Setup.ps1` (Inno Setup 6.7.3 ISCC, per-user install),
which checks the Inno Setup compiler's signatures and the publish folder against
its manifest before and after compiling, from a private staging copy. The hardened 1.0.1 script (folder lock, downgrade guard, stale-file
sweep, `WorkingDir`) has been compiled; its install-time behaviour is checked
by `.claude\visual\native\Check-C8-Setup.ps1` (see Not verified). No setup has
been signed or shared. C7 owner acceptance is also still pending; C8 is not
accepted.

### Inputs

| File | Purpose |
|---|---|
| `packaging/Cryostation.iss` | Inno Setup 6 script. Packages only the Launcher.App publish output (Windows x64 native assets, no `.pdb` files), `THIRD-PARTY-NOTICES.txt` from that output, and the brand icon for the setup and uninstaller. Refuses to compile (`#error`) unless the manifest (`ManifestFile`) exists and both `/DPublishDir=` and `/DAppVersion=` are given (non-empty). `PublishDir` has no default since 2026-12-07 (audit L4), so compiling the script directly cannot package the unverified `artifacts\publish\Launcher.App`. `IconFile` and `ManifestFile` default to the repository's icon and `artifacts\publish\Launcher.App.manifest.json`; `Build-Setup.ps1` passes its staged copies instead (fix-round review M2). |
| `packaging/Build-Setup.ps1` | The only supported way to compile. Reads the version, verifies the Inno Setup compiler (see "Compiler verification" below), verifies every publish file (size, SHA-256, no extra, missing or linked files) against the manifest and the `Launcher.App.dll` file version, creates a fresh `<local application data>\cryostation-setup-staging-<32 hex>` with a protected private DACL and verifies its owner, DACL and emptiness, copies exactly the manifest's files into its `app\` folder, writes the bytes of `Cryostation.iss`, the brand icon and the manifest it read once (hashed) beside them, verifies all copies, runs ISCC on the staged `.iss` with `/DAppVersion`, `/DPublishDir=<stage>\app`, `/DIconFile=` and `/DManifestFile=` (staged copies) into a temporary `*.partial-*` name, verifies the staging DACL and every staged copy again (fix-round review M2), and only then moves the setup and `Cryostation-Setup-<version>.record.json` into place (setup SHA-256, size, version, manifest, `.iss`, icon and ISCC SHA-256, Inno Setup location kind and signer, and name, size, SHA-256 and check of every file in the Inno Setup folder; no paths). The staging folder is always deleted. The `.iss` may read no other file (`#include`, `LicenseFile`, `InfoBefore/AfterFile`, wizard images and `[Files]` sources outside `{#PublishDir}` are refused). A real build refuses while any folder from the repository root down to the publish folder is writable or owned by another account (run `Protect-ReleaseFolders.ps1 -Mode Apply`); a compile test only warns. Starts only with `powershell -NoProfile` and loads `Get-AuthenticodeSignature` from the module in `$PSHOME` (L5). The record is an integrity note, not a signature. `-VerifyOnly` runs only the manifest check; `-Force` replaces an existing setup only after every check passed (a failed build leaves the old one untouched); `-AllowVersionMismatchForCompileTest` refuses any output folder under `artifacts\` (also via relative, junction or 8.3 aliases) and always marks the record `compileTestOnly`; `-CompileTestVersion X.Y.Z` builds with another version (the C8 downgrade probe) and implies `-AllowVersionMismatchForCompileTest`; `-IsccPath` names another `ISCC.exe`, which gets the same checks. |
| `Directory.Build.props` `<Version>` | The single version (SemVer `X.Y.Z`, owner decision 2026-12-07; 1.0.1 is the first after the 1.0.0.0 beta). Assembly and file versions are `<Version>.0`; the setup, its file name and `VersionInfoVersion` come from it. Raise it by hand for every release. |
| `tools/packaging/Publish-Cryostation.ps1` | Reproducible Release publish into `artifacts\publish\Launcher.App` (git-ignored). Starts only with `powershell -NoProfile`. Runs `dotnet restore --locked-mode --configfile NuGet.Config` and then `dotnet publish --no-restore --disable-build-servers` through the Microsoft-signed `Program Files\dotnet\dotnet.exe` (64-bit PowerShell) with an allow-listed environment (no `DOTNET_*`, `COREHOST_*`, `COMPlus_*`, `CORECLR_*`, `MSBuild*`, `NUGET_*` or other inherited variable) and a time limit that kills the process tree (audit 2026-12-07 V8, L1). Since the fix-round review (H1, M2) both run in a private copy, never in the workspace: the five `src` projects Launcher.App builds (without their `bin\`/`obj\`), the auto-imported root build files, the lock files and `THIRD-PARTY-NOTICES.txt` are copied into a new protected folder under the local application data folder, the copy must hash to the repository's value (sourceHashVersion 2 rules) and every `ProjectReference` must resolve inside it, and the folder is deleted afterwards. The output is copied into `artifacts\publish\Launcher.App`, created with a protected DACL (`artifacts\publish` too when it is missing). The script refuses to start while any folder from the repository root down to `artifacts\publish` is writable or owned by another account (run `Protect-ReleaseFolders.ps1 -Mode Apply` first). Deletes and recreates only the publish folder, refuses paths outside `artifacts\` and junctions/symbolic links (including dangling ones), and fails if a required file or license text is missing. After its checks it writes `artifacts\publish\Launcher.App.manifest.json` (.NET SHA-256 of the copied bytes, plus `sourceInputs`: the source-tree SHA-256 and file count) beside, not inside, the packaged folder. |
| `THIRD-PARTY-NOTICES.txt` | Readable license file installed beside the executable: the MIT `LICENSE` and the full Exo 2 SIL OFL 1.1 text, both verbatim. `Launcher.App.csproj` copies it to the build and publish output. `PackagingTests` fails if either text drifts from `LICENSE` or `src/Launcher.App/Assets/Fonts/OFL.txt`. Notices for the bundled NuGet libraries are added in C9. |

### Commands (repository root)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\packaging\Publish-Cryostation.ps1   # runs its own locked restore
powershell -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Setup.ps1
#   -> artifacts\installer\Cryostation-Setup-<version>.exe and .record.json
```

The publish script runs, inside its private copy,
`dotnet publish src\Launcher.App\Launcher.App.csproj --configuration Release --output <private copy>\publish-output --no-restore -p:SelfContained=false -p:PublishReadyToRun=false -p:PublishSingleFile=false`
with the .NET CLI and Avalonia telemetry opt-outs set for its process, then copies
the output into `artifacts\publish\Launcher.App`.

Final-batch review (2026-12-07, H1, M1, L3):

- `Publish-Cryostation.ps1` gives dotnet `<private build folder>\tmp` (protected
  DACL) as TEMP and TMP, never the shared `%TEMP%`; its own TEMP/TMP point there
  while the private folder exists and are restored before it is deleted. It holds
  the repository root handle and prints the ancestor warnings described in the
  pinned-signer part at the top of this document.
- `Build-Setup.ps1`, before anything is compiled (`Add-Type` compiles C# through
  files in the temporary folder): creates `<local application data>\cryostation-setup-tmp-<32 hex>`
  with the private SDDL, verifies it, points the process TEMP and TMP at it, and
  refuses unless `Path.GetTempPath()` then returns exactly that folder. The
  caller's TEMP/TMP are restored and the folder is deleted (without following
  links) in `finally`.
- ISCC starts through `ProcessStartInfo` (no shell) with a cleared environment
  holding only `SystemRoot`, `windir`, `PATH` (System32 only), TEMP/TMP (the
  private folder), `OS`, `NUMBER_OF_PROCESSORS`, `USERPROFILE`, `LOCALAPPDATA`,
  `APPDATA` and the `PROCESSOR_*` description. Its working directory is the
  private folder. After 30 minutes it is killed and the build fails.
- A custom `-OutputDir` is checked like the default: inside the repository every
  folder from the root down to the output folder, outside it every existing
  folder from the output folder up to (not including) the volume root, must be
  neither writable nor owned by another account. A release build refuses; a
  compile test (`-AllowVersionMismatchForCompileTest` or `-CompileTestVersion`)
  only warns.
- A Build-Setup build (not `-VerifyOnly`) holds the repository root handle and
  prints the ancestor warnings as above. Its handle is opened through a P/Invoke
  that is compiled only after the private temporary folder was verified.

### Compiler verification (audit M1, V7, L8, supply-chain L2; 2026-12-07)

`Build-Setup.ps1` looks for `Inno Setup 6\ISCC.exe` in Program Files (x86), then
Program Files (both writable only with administrator rights), then the per-user
`%LOCALAPPDATA%\Programs` (where Inno Setup 6.7.3 is installed on the development PC),
and takes the first that exists; `-IsccPath` replaces the search. Before ISCC runs:

- No component of the `ISCC.exe` path may be a junction or symbolic link, and the folder's
  final path (`GetFinalPathNameByHandle`) must equal the given one (no short name, link or
  substituted drive). The file must be named `ISCC.exe`; UNC paths are refused.
- Every file at the top of the Inno Setup folder is opened with read-only sharing and held
  until ISCC exits, so nobody can change, rename or delete it in between; its SHA-256 goes
  into the record. A link among them is refused. `ISCC.exe`, `ISCmplr.dll`, `ISPP.dll`,
  `Setup.e32`, `SetupLdr.e32` and `Default.isl` must be present.
- Every `.exe` and `.dll` there needs a `Valid` Authenticode signature from an Inno Setup
  publisher: `CN=Pyrsys B.V., O=Pyrsys B.V., S=Noord-Holland, C=NL` (required for
  `ISCC.exe`, `ISCmplr.dll`, `ISPP.dll`) or the author's older certificate
  (`CN="Open Source Developer, Martijn Laan"`, which still signs the bzip/zlib DLLs of
  6.7.3), and the signing certificate must chain to a root in the machine's Trusted Root
  store (a root the user added only to the per-user store is not enough). An unsigned DLL
  (for example a planted `version.dll`) is refused.
- Unsigned `.e32`/`.e64` files (`Setup.e32`, `SetupLdr.e32`, `SetupLdr.e64`,
  `SetupCustomStyle.e32` in 6.7.3) need their `.issig` file naming the same file, size and
  SHA-256. ISCC itself verifies the ECDSA signature of these precompiled files with its
  built-in key; `Build-Setup.ps1` therefore refuses a `Cryostation.iss` that sets
  `DisablePrecompiledFileVerifications`.

Verified 2026-12-07 against the installed 6.7.3 folder (52 files: 17 Authenticode-valid,
4 issig-matched, 31 recorded by SHA-256 only) and with copies in a scratch folder: an `ISCC.exe`
with one changed byte (`HashMismatch`), a `Setup.e32` with one changed byte (issig hash
differs), a planted unsigned `version.dll` and an `ISCC.exe` reached through a junction
were each refused before ISCC ran; an unchanged copy compiled normally. ISCC compiles
while the folder's files are held open. The Program Files locations are implemented but
were not exercised (no Inno Setup there). Updating Inno Setup (6.7.4 is owner-approved)
changes the hashes in the record but needs no script change as long as the publisher
subjects and the file layout stay the same.

### Private staging and C8 check copies (audit V5, V6; 2026-12-07)

The staging folder (since the fix-round review directly in the local application data
folder, outside the shared repository tree) and the C8 check's `RunDir\setups` and
`RunDir\downgrade-probe` are created with the SDDL `O:<user>D:P(A;OICI;FA;;;<user>)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)`
(the same as `WindowsInstallationWorkspaceProvider.PrivateSecurityDescriptor`): owner
and full control the current user, full control SYSTEM and Administrators, nothing
inherited from the repository's shared ACL. Each script then checks owner, protection,
exactly these three rules and emptiness before copying anything in, and again afterwards.
`Check-C8-Setup.ps1` copies both setups into `RunDir\setups` and runs only those copies:
the old one must match `-OldSetupSha256` (default: the 1.0.0.0 setup's SHA-256 observed
in the 2026-12-07 runs), the new one its Build-Setup record. The downgrade probe is now
built by `Build-Setup.ps1 -CompileTestVersion <lower>` into the private
`RunDir\downgrade-probe`, its record must name that version, `compileTestOnly`, the
current manifest and `.iss`, and its copy in `RunDir\setups` must match the record before
it runs. Observed 2026-12-07: the live staging folder carried exactly that DACL (`D:P`,
three rules) and the staged files only inherited rules; the C8 copy and probe functions,
extracted from the script, were run in a scratch folder (copies matched, a reused
folder, an inherited ACL and an extra Authenticated Users rule were refused, the probe
built and matched its record). `Check-C8-Setup.ps1` as a whole has not been re-run since
these changes.

### Decisions taken for the preparation

- **Deployment model: framework-dependent, portable.** The machine needs the
  x64 .NET 10 runtime (`Microsoft.NETCore.App` 10.x; the runtime
  configuration names 10.0.0 and rolls forward across patches). A
  self-contained or RID-specific (`-r win-x64`) publish would add runtime packs
  and change the `packages.lock.json` files, which this preparation must not
  do. The portable publish contains native assets for every platform (117
  files, 628,651,663 bytes including symbols on 2026-11-27); the script
  installs only `runtimes\win-x64` and skips all `.pdb` files. Setup checks
  for `%ProgramFiles%\dotnet\shared\Microsoft.NETCore.App\10.*` and, if it is
  missing, explains the requirement and asks whether to continue (default No;
  a silent install with `/SUPPRESSMSGBOXES` aborts). It never downloads
  anything. Switching to self-contained is an owner decision because it
  changes the lock files and the download size.
- **Install scope: per-user (default chosen for the preparation; owner
  decision open).** `PrivilegesRequired=lowest`, installed to
  `%LOCALAPPDATA%\Programs\Cryostation` with a Start-menu folder and an
  optional desktop shortcut. It needs no administrator rights, writes nothing
  machine-wide, and matches the launcher's per-user data in
  `%LOCALAPPDATA%\UniversalModLauncher`. Trade-off: the program folder is
  writable by the same user, as with other per-user installers. A per-machine
  install (`Program Files`, elevation) would protect the binaries from
  unelevated changes but needs a UAC prompt for every install and update.
  Owner decision 2026-12-07: per-user stays (no UAC prompt; verified by C8);
  code signing stays off for the beta (ADR 0009), and release notes give the
  setup's SHA-256.
  The script offers no switch between the two modes.
- **Architecture:** x64 Windows only (`ArchitecturesAllowed=x64os`), because
  the apphost is x64 and only x64 native assets are installed. Windows on Arm
  is not supported by this script.
- **AppId** `{4DBC6380-D117-4FE3-8DF6-C822FC0E00E0}` identifies the
  application for upgrades and uninstall; never change it after the first
  public release.

### Install and uninstall behaviour (defensive self-check)

- No telemetry, downloads, services, scheduled tasks, file associations,
  PATH/environment changes or registry entries beyond Inno Setup's own
  per-user uninstall key. UNC and drive-root install folders are refused.
- A running Cryostation is closed through the Restart Manager before files are
  replaced or removed; it is not restarted.
- Uninstall removes only the files the setup installed (Inno Setup's uninstall
  log) and its shortcuts. The script has no `[UninstallDelete]`,
  `[InstallDelete]`, `[Registry]`, `[Dirs]`, `[INI]` or `[UninstallRun]`
  section, and `PackagingTests` enforces that. It keeps
  `%LOCALAPPDATA%\UniversalModLauncher` (settings, game library,
  `installations.db` ownership records, logs, crash reports) and every game
  folder: deleting the ownership records would make installed mods impossible
  to remove safely. Players should uninstall mods in Cryostation before
  uninstalling Cryostation; the uninstaller does not do it.
- Stale files: there is still no `[InstallDelete]`; instead `[Code]` records
  every file it installs and, after a successful install, deletes every other
  file inside the verified `{app}` and then empty folders. It keeps the
  top-level `unins###.*`, never follows or deletes links, and skips the sweep
  if `Launcher.App.exe` was not recorded, if the folder held no registered
  install before (first install into an existing folder deletes nothing), if
  the BeforeInstall/AfterInstall counts differ, or if `{app}` is no longer a
  plain folder; names ending in `.` or a space are never deleted.
  Consequence: files a user drops into the program folder are deleted on
  upgrade (the app keeps no data there). A junction or symbolic link anywhere
  inside an existing `{app}` makes setup refuse. A leftover uninstall key
  whose uninstaller no longer exists is treated as not installed.
- Install folder is fixed: only `%LOCALAPPDATA%\Programs\Cryostation`
  (`{autopf}\Cryostation`) is accepted. `/DIR=`, `/LOADINF=`, an earlier
  install elsewhere, or a folder that is a junction or a file abort setup
  (`DisableDirPage=yes` hides the page as before).
- Downgrade guard: setup reads `DisplayVersion` from its per-user uninstall
  key and refuses an older version; the same version installs as a repair; an
  unreadable installed version is refused.
- Shortcuts and the post-install launch use `WorkingDir: {app}`.
- Setup started with administrator rights refuses to run: `InitializeSetup`
  shows an error (suppressible; it aborts in silent mode too) when `IsAdmin()`
  is true and the install mode is not administrative, and the post-install
  launch carries `Check: not IsAdmin`, so Cryostation is never started
  elevated by setup. Consequence: an account that always runs elevated (UAC
  disabled) cannot use this per-user setup.
- Stopgap `Excludes` on both `[Files]` lines: `*.pdb`, `*.log`, `*.env`,
  `*.user`, `*.bak`, `appsettings.Development.json` (none of which
  `dotnet publish` writes). The script still ships the publish folder's other
  contents; there is no generated per-file allowlist yet.
- Publish manifest: `Publish-Cryostation.ps1` deletes the previous manifest
  first, then writes `{ schemaVersion, project, configuration: "Release",
  selfContained: false, sourceInputs: { hashVersion, sha256, fileCount, build },
  fileCount, totalBytes, files: [{ path, sha256, size }] }`
  only after the publish, the required-file and license checks, and a scan
  that no file or folder in the output is a reparse point. `Build-Setup.ps1`
  verifies every file against it right before ISCC and again afterwards, so a
  file added or changed after the publish is refused (tested with a tampered,
  an extra and a missing file, 2026-12-07).
- Junction handling in the publish script: every component from `artifacts\`
  down to the publish folder (and the manifest path) is probed with
  `[System.IO.File]::GetAttributes`, which also sees a dangling junction
  (`Test-Path` returns False for one in Windows PowerShell 5.1). The probe runs
  before the old manifest is removed, immediately before the folder is
  deleted, immediately before `dotnet publish`, and after it.
- Security review 2026-11-27 (workspace `security-reviewer`): four LOW
  findings (dangling-junction probe, unchecked publish folder contents,
  user-chosen install folder, elevated post-install launch), addressed by the
  four points above. `PackagingTests` guards each of them; the dangling- and
  live-junction refusal is exercised by running a copy of the script in a
  temporary folder.

### Not verified

Compiling is verified (2026-12-07, `Build-Setup.ps1`). Not yet verified for
1.0.1: the install-time behaviour (folder lock, downgrade guard, stale-file
sweep, `WorkingDir`, upgrade from 1.0.0.0, uninstall), which
`Check-C8-Setup.ps1` checks on the development PC, the wizard pages, the .NET runtime check on a machine without .NET 10, a
clean machine, Windows on Arm and SmartScreen behaviour. These belong to the
approval-gated part of C8 (and C10 for the clean machine).
