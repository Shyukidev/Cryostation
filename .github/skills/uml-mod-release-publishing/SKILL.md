---
name: uml-mod-release-publishing
description: "Use when preparing or reviewing Universal Mod Launcher mod releases, UMOD assets, catalog publication, release notes, hashes, permissions or metadata signing. Separate mod publication from launcher packaging. Publishing, credentials, signing identities and hosting require explicit owner approval."
---

# Mod release preparation and publishing

Read the [shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates),
[release process](../../../docs/RELEASE_PROCESS.md),
[catalog format](../../../docs/CATALOG_FORMAT.md), and
[security contract](../../../docs/INSTALLATION_SECURITY.md).
Default to **local release preparation**, not network side effects.
This skill does not authorize a new phase, public repository, tag or release.

## Preflight

Require the owner-approved publisher identity, source revision, target game and
compatibility evidence, version, redistribution permissions, intended host/
visibility and release scope. Do not invent a project license, signing key,
privacy policy, official download URL or organization.

## Workflow

1. Use [UMOD authoring](../uml-umod-authoring/SKILL.md) to review the payload
   and manifest, and `tools/UmodPacker` to build the package. Passing the
   UMOD (v1 or v2) and catalog v1 validation is required
   for a publishable package, but it is not release certification.
2. Build from the approved revision with pinned dependencies and record actual
   test evidence. Check the artifact inventory: no game assets without rights,
   secrets, local paths, saves, logs, dumps or unnecessary build output.
3. Compute exact final size and SHA-256, then generate matching catalog data.
   Keep versions/assets immutable. Do not replace a released asset's bytes
   while leaving the same catalog identity.
4. Keep metadata authenticity separate from hashes: approved trust roots,
   signature format, expiry/rollback policy, rotation/revocation and key custody
   must be decided before public installation. Never generate or expose signing
   credentials as a shortcut.
5. Prepare release notes, permissions/licenses, compatibility caveats, upgrade/
   recovery notes, and the exact proposed upload/catalog diff for review.
6. Ask for explicit approval of the repository, tag/version, assets, visibility
   and catalog changes before executing any publish/upload command.
   Use approved credential storage and least-privilege automation; don't put
   credentials in files, manifests, prompts, URLs or logs.
7. When publication is authorized, verify downloaded bytes, public metadata
   and signatures against the prepared artifact. If verification fails,
   report failure and use the approved withdrawal/recovery policy; do not
   silently overwrite or claim success.

## Separate launcher distribution

Velopack is a possible future launcher installer/updater, not a UMOD installer
or mod publisher. Do not install it or alter app startup for mod release work.
Windows packaging, code signing, license and clean-machine distribution checks
remain separate owner decisions.

## Output

Return a release-readiness checklist with passed/blocked/unverified items,
artifact digests, exact proposed side effects, and approval status.
Local tools exist for preparation only: `tools/UmodPacker` builds and
inspects a package and prints its size and SHA-256, and
`tools/CatalogSigner` signs a catalog offline with the owner's key (use
`sign --published` against the downloaded live catalog, see
`docs/RELEASE_PROCESS.md`). No tool uploads, publishes or edits a hosted
catalog; never imply that one does.
