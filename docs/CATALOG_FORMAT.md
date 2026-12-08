# Catalog format: version 1

Catalog v1 is implemented as of Phase 3. Its machine-readable contract is
[`catalog/catalog.schema.json`](../catalog/catalog.schema.json) (JSON Schema
2020-12). The reader, `CatalogDocumentReader` in `Launcher.Catalog`, is
authoritative: it also enforces the cross-reference, uniqueness, ordering,
Unicode, and numeric rules below, which JSON Schema cannot fully express.
`SchemaConsistencyTests` checks that the schema and the reader agree on the
fixtures and on negative cases. A remote catalog can carry a detached
signature; see [trust](#trust-and-signing).

```json
{
  "schemaVersion": 1,
  "revision": 1,
  "publishedAt": "2026-01-01T00:00:00Z",
  "games": [],
  "mods": []
}
```

## Fields

Every field is required except a game's `launch` and a release's `requiredGameIds`.

| Object | Field | Rules |
|---|---|---|
| Catalog | `schemaVersion` | Exactly `1`; other versions are rejected. |
| Catalog | `revision` | Integer from 1 to 9007199254740991; see [rollback protection](#retrieval-caching-and-rollback). |
| Catalog | `publishedAt` | Whole-second UTC timestamp with a `Z` suffix, for example `2026-01-01T00:00:00Z`; the date must exist. |
| Catalog | `games`, `mods` | At most 64 games and 1,000 mods, with unique IDs; either array may be empty. |
| Game | `id`, `displayName` | Stable ID; single-line text of at most 80 characters. |
| Game | `supportedPlatforms` | 1 to 3 unique values: `windows`, `linux`, or `macos`. |
| Game | `detectionMethods` | 1 to 8 unique hints: `{ "type": "manual" }` or `{ "type": "steam", "appId": n }` with `n` from 1 to 4294967295. Detection is read-only and never proves compatibility. |
| Game | `launch` | Optional advisory hint: `{ "mode": "direct", "executable", "arguments" }` with a [package path](MOD_FORMAT.md#path-and-archive-requirements), or `{ "mode": "steam", "appId", "arguments" }`, whose app ID must match one of the game's Steam detection methods. At most 32 arguments of at most 256 characters each; a list, never a shell command. |
| Mod | `id`, `displayName`, `publisher` | Stable ID; single-line text of at most 80 characters each. `publisher` is owner-supplied and unverified while the catalog is unsigned. |
| Mod | `description` | Multi-line text of 1 to 2,000 characters with at least one non-whitespace character. |
| Mod | `supportedGameIds` | 1 to 64 unique IDs of games in the same catalog. |
| Mod | `latestVersion`, `releases` | `null` when unknown, otherwise exactly the version string of a listed release; at most 200 releases with unique SemVer precedence (build metadata is ignored). |
| Release | `version`, `publishedAt` | SemVer 2.0.0; a timestamp no later than the catalog's `publishedAt`. |
| Release | `packageUrl` | Absolute HTTPS URL of at most 2,048 printable ASCII characters without user information, a fragment, whitespace, or backslashes. |
| Release | `packageSha256`, `packageSizeBytes` | 64 lowercase hexadecimal characters, unique across the catalog; the exact package size, from 1 byte to 256 MiB. |
| Release | `changelog` | Multi-line text of at most 10,000 characters. |
| Release | `compatibility` | At most 64 `{ "gameId", "status", "gameVersionConstraint" }` entries for unique games among the mod's `supportedGameIds`. `status` is `unknown`, `verified`, or `incompatible`; a game without an entry has unknown compatibility, never verified. |
| Release | `dependencies` | At most 64 `{ "modId", "versionConstraint", "distribution" }` entries with unique mod IDs, never the mod itself. `distribution` is `bundled` or `separate`; a `separate` dependency must reference a mod in the same catalog. |
| Release | `requiredGameIds` | Optional, default none; at most 8 unique stable IDs of games that must be installed on this PC for the release to be downloaded or installed. List the target game as well, for example `["inscryption", "cloverpit"]` for a mod that needs both. An ID need not be a game in this catalog; see [required games](#required-games). |

### Required games

`requiredGameIds` lets a release depend on a game that has no library entry,
such as a second game whose assets the mod uses. It is declarative:

- The launcher decides whether a required game is present, with its own
  detection. A catalog never supplies a Steam app ID, a path, or any other
  detection input, and an unsigned catalog gains no authority from this field.
- A game that the launcher cannot detect is reported as unverifiable and is
  treated as missing. The release stays blocked; it never fails open.
- While a required game is missing, Download and Install/Update are unavailable
  and the mod details explain why. Launching a game is not affected.
- The check confirms that a game is installed on this PC. It does not prove that
  the user owns it, and it is a convenience, not copy protection.
- The package manifest repeats the field ([UMOD](MOD_FORMAT.md#manifest-rules)).
  An installer must evaluate both lists and require all of them.

Stable IDs, SemVer, version constraints, and package paths follow the same
rules as [UMOD](MOD_FORMAT.md#manifest-rules). Single-line text has no leading
or trailing whitespace, control or format characters, or line and paragraph
separators. Multi-line text allows only line feeds, carriage returns, and tabs
as control characters. Both reject bidirectional embedding, override, and
isolate characters and U+FEFF. Lengths count UTF-16 code units.

A document is UTF-8 JSON of at most 4 MiB with nesting depth at most 16.
Comments, trailing commas, duplicate or unknown properties, and loosely typed
values, such as numbers written as strings, are rejected. Catalog text is
untrusted input: it is displayed, never executed. Phase 5 launching does not
read launch hints; the executable and arguments come only from the user's
selection (or the launcher's own default executable) and launch options. Any
future use of a hint must be validated against a user-confirmed installation
and needs owner approval.

## Retrieval, caching, and rollback

One catalog address is built in (owner decision 2026-12-06, see the
[ADR 0009 amendment](decisions/0009-cryostation-sample-mod-and-beta-readiness.md#amendment-2026-12-06-built-in-production-catalog)):
the owner's signed production catalog at
`https://shyukidev.github.io/cryostation-catalog/catalog.json` (GitHub Pages),
with its signature at `…/catalog.json.sig`. The constant is
`ProductionCatalog.Address` in `Launcher.App`. A source is chosen for each run
by `CatalogCommandLine`:

- No catalog option: the built-in production catalog, loaded exactly like
  `--catalog-url` with that address (HTTPS only, the production trust roots,
  signature and expiry checks, rollback protection, the normal data folder
  and cache). The address grants no trust by itself: installation still needs
  a current signature by a built-in key. The installer's shortcuts pass no
  arguments, so an installed copy uses this catalog.
- `--catalog-url <url>` reads a remote catalog instead of the built-in one.
  The URL must be absolute HTTPS without user information or a fragment.
- `--dev-fixture-catalog <directory>` reads the generated development fixtures
  (see [the fixtures README](../catalog/fixtures/README.md)) through an
  in-process handler for the reserved host `fixtures.invalid`, without network
  access. The UI labels it a development test catalog. `Run-Launcher.cmd
  --fixtures` passes the repository's fixture directory.

An invalid or repeated catalog option is logged (without its value) and leaves
the run without a catalog; it never falls back to the built-in address. The
same applies to an argument that looks like a catalog option but is not exactly
one. An argument that starts with a character other than a letter or digit (a
dash, typographic dash, `/`, space, or an invisible character such as a soft
hyphen or zero-width space) is such a near miss when its letters alone start
with `catalog` or `devfixture`, ignoring case and every other character, or,
for an argument that starts with a dash, contain `catalog` anywhere: for
example `--catalog-url=<url>`, `--catalog_url`, `/catalog-url`,
`--dev.fixture.catalog` or `--use-catalog`. The value must be a separate
argument. Only in
that case does Browse Mods report that no catalog is connected. Automated tests
never use the built-in address over the network: they compose the app with
fakes or without a catalog, and the headless test application has no desktop
lifetime, so it never parses a command line.

Every request and redirect must be HTTPS, with at most 5 redirects. The
default limits are a 15 s connect timeout, 30 s for response headers, 30 s of
body inactivity, and 60 s for each whole request including its retries. The
catalog and its signature are separate requests, each with its own 60 s
budget, so one load can take up to about 2 minutes. Transient failures
get at most 3 attempts, after 1 s and 2 s delays with 25% jitter; a server
`Retry-After` longer than 30 s is not waited for. TLS failures and rejected
redirects are never retried. Every attempt (catalog, signature, package or
pinned loader download) also has an overall deadline of max(10 minutes, size
limit / 16 KiB/s), measured from its first request, so a server that keeps
sending a byte now and then cannot hold a transfer open indefinitely; it ends
as a timeout, and the caller can still cancel at any time (security review
2026-12-07, L3).

A remote catalog is cached under
`%LOCALAPPDATA%\UniversalModLauncher\catalog`, in a directory derived from the
SHA-256 of its URL, so different sources never share state. The cache is one
file, `entry.json`: the document (base64) together with its SHA-256,
revision, ETag, retrieval time and stored signature, written through a
temporary file and replaced in one step, so the document and its state can
never come from two different writes (security review 2026-12-07, V10). A
cache written by an earlier build as `catalog.json` plus `state.json` is still
read and is replaced by `entry.json` at the next write. Refreshes send the
ETag as `If-None-Match`. A cached document whose hash or contents no longer
validate is discarded and a fresh copy is loaded. A cache that cannot be read
at the moment (an I/O error such as a sharing violation, or access denied) is
not discarded and the next load reads it again. For a source that requires a signature (the
built-in production catalog) that load continues without an offline copy and
relies on the signed-revision record below for rollback protection; for any
other source it fails with a storage notice, because an unsigned document is
held only to the cached revision. If
retrieval fails, the last accepted catalog stays visible with a notice. The
fixture source keeps its cache in memory only.

The launcher rejects a document whose `revision` is lower than the highest
revision accepted from that source, or equal to it with different content.
For a remote source this high-water mark survives restarts. The signature is
checked before the revision, and only a signed document sets the limit for
signed documents: an unsigned document is held to any accepted revision, but
its own revision never blocks a later validly signed catalog (security review
2026-12-06). Here "signed" means that the signature verifies with a key this
launcher trusts now. A cached copy whose stored signature no longer does
(malformed, unknown or since-removed key, wrong, or for another document)
counts as unsigned when it is loaded: a source that requires a signature
discards it, any other source keeps it as unsigned, and in both cases it never
limits a later signed catalog, for example after a key rotation. A cached copy
whose signature is genuine but expired stays a signed limit, although it grants
no authority. A cached signature that is not yet valid (issued in the future,
or with an empty or over-long validity period) proves nothing now and counts as
unsigned: it neither seeds nor raises the signed-revision record (security
review 2026-12-07 follow-up). Once a
signed document was accepted, an unsigned different one is refused, so the
cached limit is then always a signed one. This "once signed, refuse unsigned"
rule is kept per signing key, not per address (security review 2026-12-07,
V11): an unsigned new document from a source that checks signatures is refused
while any key that source trusts has a signed-revision record (below), whatever
address it comes from, and is refused with a storage notice while such a
record cannot be read.

**Signed-revision record (security review 2026-12-07, M2/L1).** Besides the
per-URL cache, the launcher keeps one record per signing key in
`catalog\signed-revisions\<keyId>.json` beside the caches: the highest
revision ever accepted with a valid signature by that key from any catalog
address of the data folder, and that document's SHA-256. A signed document
is checked against the records of every key the launcher currently trusts, not
only its own key's (security review 2026-12-07 follow-up): it must have a
revision above each record, or the same revision and the identical SHA-256;
otherwise it is a rollback. So after a key rotation, while both keys are
trusted, a catalog signed with the old key cannot go below what the new key
has already published (and the other way round); the same document re-signed
with the other key is accepted. A record of a key that is no longer trusted
limits nothing, and neither does the record of a retired key or of a key that
the document's own key retires (see [key retirement](#trust-policy)): the
first catalog signed with `cryostation-backup-1` is held only to its own
record. Only a valid or expired signature raises or seeds a record,
and never to a revision above the current time (Unix seconds plus the 5-minute
clock skew). The record is written
before the cache, only ever raised, and never deleted, so a damaged, deleted
or unreadable cache cannot lower it. A record that cannot be written means the
document is not accepted (storage notice). Only a missing file or folder means
"no record": access denied or a record path that is a folder is a storage
failure, never an absent record (security review 2026-12-08, L1). The record
path is probed without following links, and a link or other reparse point there
(also a dangling one, which a plain open reports as "not found") or a link in
place of the `signed-revisions` folder is a storage failure too, so a link can
never make a present record read as absent (follow-up review, L3). A record of a trusted key that is
damaged or cannot be read is not replaced: signed catalogs are refused with a
storage notice, and the log names the key and says the record needs repair, until
the file is repaired or moved aside by hand, rather than risking a rollback. The
one exception is the record of a key that retires another (see
[key retirement](#trust-policy)). A cached copy
whose revision is below the record (for example because another launcher
window accepted a newer one) is not used and is replaced by the next accepted
document. When the record refuses to commit a refreshed document, also a
`304 Not Modified` answer for the accepted copy, the copy shown so far is
older than the record too: it stays visible after the failure but loses its
installation authority (it is shown as unsigned), and the next load reads the
cache again. A signed cache written by a build without records seeds the record
on its first load, so a user who already has revision 3 keeps loading it. The
record, the cache and their check run under an inter-process lock
(`catalog\catalog.lock`, opened exclusively), because several launcher windows
can run at once. A sharing violation or an access-denied error on the lock
file is retried until 15 s have passed on a monotonic clock; after that the
load fails with a storage notice and the log says the lock may need repair.
The storage notice (security review 2026-12-08, L2) tells the user to move
only the one damaged record file the log names, `catalog\signed-revisions\<key ID>.json`,
out of the data folder and keep it as a backup (fix-round review L4: never
delete it), never the whole folder, and to keep a record the log says to keep.
Moving a record resets that key's protection: the next signed catalog of that
key seeds the record again, so an older catalog signed with it could be accepted
once; the notice therefore asks for it only while online, so the current catalog
is loaded right after. The log says to keep the record of a key that retires
another (`cryostation-backup-1`), because moving it would accept the retired
production key again; such a record never needs moving (see
[key retirement](#trust-policy)). A record that cannot be read (a folder in its
place, or access denied) is not damaged: the log and the notice say to remove
such a folder or fix the file's permissions, and that the record may be moved
aside once Cryostation has shown a catalog signed with its key, because the
cached copy of that catalog re-creates it (follow-up review, L2). If the whole folder is moved anyway, a cached
catalog signed with the backup key seeds the backup record again on the next
load, before anything is fetched, so the production key stays retired while that
copy exists; without it, the production key is accepted again until a
backup-signed catalog is loaded.

**Who trusts which key (security review 2026-12-07, M1/L5).** The source type
decides it, not the caller: `CatalogSourceConfiguration.ForAddress` gives the
built-in production address the production trust roots with a required
signature and every other address no keys (unsigned, no installation
authority). `Remote(address, policy, keys)` must name its signature policy, and
refuses a production root for any other address and an optional policy for the
production address. The catalog service needs its revision store explicitly
and refuses an in-memory store for a source that trusts the production keys.
Signature verification returns a proof object (`CatalogSignatureVerification`,
with a `VerifiedCatalogSignature` only for a valid or expired signature), and a
trust root's key bytes cannot be changed after it was created.

For publishers this means: revisions only increase. Any installed launcher may
have accepted any revision that was ever published with a valid signature, so
a changed catalog needs a revision above every previously signed one, not only
above the file currently online. Re-signing the same document with the same
revision is allowed. A reset to a lower revision needs a revision above every
previously signed one or a key rotation: only a launcher that no longer
trusts the old key (after a launcher update that removes it) treats the old
signed copy as unsigned and accepts a lower revision signed with the new key;
launchers that still trust the old key keep refusing it. The one exception is
the backup key: a catalog signed with `cryostation-backup-1` is accepted below
the production key's record and retires that key (see
[key retirement](#trust-policy)). `tools/CatalogSigner
sign --published <catalog.json>` (and `verify --published`) applies this rule
against a local copy of the currently published catalog and refuses a lower
revision, or the same revision with changed content; see
[the release process](RELEASE_PROCESS.md). It has no record of earlier
revisions, so a revision that was signed and published before the current
file is still checked by the publisher.

## Trust and signing

The production catalog is static JSON on GitHub Pages (built in, see
[retrieval](#retrieval-caching-and-rollback)); package URLs are whatever the
signed catalog lists, for example GitHub Release assets. Never embed secrets or
private tokens in the client. Phase 3 uses the catalog to list mods and to verify
downloads; Phase 6 also compares versions, resolves dependencies, reports
compatibility, and gates downloads on required games. Nothing is installed.

HTTPS plus a catalog hash is **not** sufficient authentication if an attacker
can replace both catalog and package. A remote catalog is therefore signed
separately (ADR 0009, milestone C2). Local unsigned fixtures must never
authorize real installation.

### Signature document

The signature is a detached file at the catalog URL's path with `.sig`
appended, keeping its query (`…/catalog.json` → `…/catalog.json.sig`). It is
strict UTF-8 JSON of at most 4 KiB with exactly these properties; unknown,
missing, or repeated properties make it malformed:

| Property | Value |
|---|---|
| `format` | `"cryostation-catalog-signature"` |
| `version` | `1` |
| `algorithm` | `"ES256"` (ECDSA P-256 with SHA-256) |
| `keyId` | `[a-z0-9][a-z0-9-]{0,31}` |
| `catalogSha256` | Lowercase hex SHA-256 of the exact catalog bytes |
| `revision` | The catalog's `revision` |
| `issuedAt`, `expiresAt` | UTC `yyyy-MM-ddTHH:mm:ssZ`; the period is positive and at most 400 days |
| `signature` | Canonical base64 of the 64-byte IEEE P1363 `r‖s` value |

The signed message is UTF-8 text with LF line endings and a final newline:

```text
cryostation-catalog-signature-v1
algorithm=ES256
keyId=<keyId>
catalogSha256=<catalogSha256>
revision=<revision>
issuedAt=<issuedAt>
expiresAt=<expiresAt>
```

`CatalogSignatures.Verify` checks, in order: the document parses, the key ID is
trusted, the ECDSA signature is valid, the hash and revision match the catalog,
the revision is at most `issuedAt` in Unix seconds, `issuedAt` is no more than
5 minutes in the future, and the time is before `expiresAt`.

**Revision cap (security review 2026-12-07, M1).** A signature whose revision
is higher than its own `issuedAt` in Unix seconds is refused
(`RevisionAboveIssueTime`), and `tools/CatalogSigner sign` refuses to make one
before it asks for the passphrase. Because `issuedAt` may be at most 5 minutes
ahead of the launcher's clock, nobody holding the key, including a thief, can
sign a revision far above the present time, such as 9007199254740991, that
would lock out every later genuine catalog: the owner can always publish a
revision equal to the current Unix time. Small revisions such as the live
revision 3 are unaffected.

### Trust policy

- Trusted public keys are built into the launcher (`CatalogTrustRoots`). This
  build trusts `cryostation-prod-1` (the signing key) and the owner's offline
  backup key `cryostation-backup-1`, which is used only when
  `cryostation-prod-1` is lost or stolen. With no trusted key, no signature is
  requested and every remote catalog is unsigned.
- Key retirement (owner decision 2026-12-08, "backup retires prod key";
  `CatalogTrustRoots.Retirements`): once a launcher has accepted one valid
  catalog signed with `cryostation-backup-1`, it refuses `cryostation-prod-1`
  for good. "Accepted" means the backup key's signed-revision record
  (`catalog\signed-revisions\cryostation-backup-1.json`) is present; it is
  written only after the backup signature verified and before the
  document is accepted and cached, under the catalog lock. Retirement is per
  data folder: every launcher window and process using that folder shares it,
  and another data folder (for example another Windows account's) has its own
  records and is not affected. From then on a
  `cryostation-prod-1` signature is refused (`KeyRetired`, failure
  `SigningKeyRetired`, with its own notice), the production key's record no
  longer limits revisions, and a cached or open copy signed with it counts as
  unsigned, like a copy signed with a removed key (the production source
  discards the cached copy; an open window loses installation authority at its
  next load; security review 2026-12-08, M1: every load re-reads the
  retirement under the lock before anything else, also before an offline
  fallback, and every returned trust, including the result the install gates
  read without loading, checks again whether the backup record is present, so
  a window opened earlier loses installation authority as soon as another
  window or process has retired the key). The first backup catalog is held only to the records of keys it
  does not retire, so it is accepted even when its revision is below the
  production key's record or the cached production catalog; later backup
  catalogs are held to the backup key's own record as usual. Before any backup
  catalog both keys work as before. A backup record that is damaged or cannot
  be read still retires the production key (security review 2026-12-08, L2): a
  production-signed catalog is refused as retired, and a production-signed
  copy already shown loses its authority. A damaged backup record loses its
  revision, so its repair is bounded (follow-up review, L1): a valid
  backup-signed catalog replaces it only when this load read a signed cached
  backup copy (which holds the catalog back to at least that copy's revision, or
  is the catalog itself), or when the catalog's signature was issued no earlier
  than the damaged record file was last written, minus the 5-minute clock skew.
  Otherwise the catalog is refused with a storage notice and the record stays
  damaged, so a network attacker cannot replay an older unexpired backup-signed
  catalog and make it the new floor. The repaired record can still be lower than
  the lost one: its floor is then the cached copy or a catalog signed after the
  record was last written, never an older one. The alternative, moving the record
  aside by hand, would accept the production key again until a backup catalog is
  loaded. A backup record that cannot be read (for example access denied, or a
  folder or a link in its place) fails signed loads with a storage notice; the
  log says to remove such a folder or fix the permissions, and that the record
  may be moved aside once a backup-signed catalog has been shown, because the
  cached copy re-creates it. A thief
  who holds only the production key cannot forge a backup signature, so this
  cannot be used against the owner; a stolen backup key could retire the
  production key, and removing it still needs a launcher update. The relation
  applies only to a source that trusts both key IDs, which is only the
  production address.
- A signature is missing only when the server answers its request with 404 or
  410. Any other failure to read it (network error, timeout, another HTTP
  status, too large, rejected redirect) fails the load like a failed catalog
  request: the document is not accepted as unsigned, and the last accepted
  catalog stays in use.
- A missing signature leaves a catalog from a `--catalog-url` source
  **unsigned**: it can be browsed and downloaded, but grants no installation
  authority. An invalid signature (malformed, unknown key, wrong, mismatched,
  not yet valid, or expired) rejects the document, and the last accepted
  catalog stays in use.
- The built-in production address requires a signature
  (`CatalogSourceConfiguration.RequiresSignature`), whether it is used by
  default or given with `--catalog-url`, and it is the only source that trusts
  the built-in keys (security review 2026-12-07, M2): any other `--catalog-url`
  address is composed with no trusted key, so its catalog is always unsigned
  and never grants installation authority, even when a valid owner signature
  sits beside it. The owner publishes only at the production address, so a
  signed copy elsewhere could only be a mirror or an older revision replayed
  from another host. A document there without a signature
  is refused (`SignatureRequired`) and never cached; with no trusted key
  nothing is accepted from it. A cached copy of it that is unsigned (for
  example from an earlier build) or whose signature does not verify with a
  currently trusted key is discarded on load. A cached copy with a genuine
  signature is kept and served as before, also when that signature has
  expired (it then grants no authority). Other `--catalog-url` sources may still be unsigned, so
  that third-party catalogs can be browsed; they never grant installation
  authority.
- Once a source was signed, a different unsigned document is refused
  (`SignatureRequired`). The same document again keeps its accepted signature.
- The signature is cached with the catalog and rechecked on every load and
  every time the launcher reads the already loaded catalog, so a catalog falls
  back to unsigned when its signature expires, also while the launcher stays
  open without a refresh. An unchanged
  catalog (HTTP 304) can be re-signed to extend its validity.
- Only a current signed catalog grants installation authority
  (`CatalogTrust.GrantsInstallAuthority`). The local development fixture is
  deliberately unsigned and remains available only for browsing and download
  tests.

### Keys and operations

The owner creates the key and signs catalogs offline with
`tools/CatalogSigner` (`keygen`, `sign`, `verify`); `sign` and `verify` take
`--published` for the revision check above. The private key exists
only as a passphrase-encrypted PKCS#8 file (AES-256, PBKDF2-SHA-256, 600,000
iterations) on the owner's PC; it is never committed or uploaded. Several keys
can be trusted at once: a new key is added in a launcher update before it is
used, and a compromised or retired key is removed in a launcher update. Until
a user installs that update, the launcher accepts every signature the key
makes: a thief who has the key keeps issuing new, currently valid signatures,
so signature expiry does not limit a stolen key, only the replay of old
signatures. Removing a stolen key therefore needs a launcher update, and the
revision cap above only stops the thief from locking out later genuine
catalogs. **Owner decisions (2026-12-07):** a second, offline backup signing
key (`cryostation-backup-1`, generated by the owner 2026-12-08) is built in
before it is needed, so a lost or stolen key can be replaced without first
shipping a launcher that trusts nothing; users learn about and receive a
key-removal launcher update through a security notice on the GitHub Releases
page and the catalog site (there is no automatic update and no in-app update
check). The backup key is used only when `cryostation-prod-1` is lost or
stolen, and signing with it retires `cryostation-prod-1` on every launcher that
accepts the catalog (see the trust policy). Emergency procedure: sign the
current catalog with `cryostation-backup-1` at `revision` = the current Unix
time, with `--published` (never `--no-published-check`), publish it, and post a
GitHub security notice. Launcher builds older than the one that added
`cryostation-backup-1` do not trust it and refuse the backup-signed catalog, so
the notice tells their users to update. Removing a compromised backup key still
needs a launcher update. `tools/CatalogSigner sign` warns when it signs with a
key that retires others, and refuses to sign with `cryostation-prod-1` when the
published catalog's signature (`--published-signature`, by default the
published file's path plus `.sig`) is made with `cryostation-backup-1`, or
cannot be read or verified. `--no-published-check` does not skip that
(security review 2026-12-08, L3): with it, signing with `cryostation-prod-1`
still needs `--published-signature` (the live signature, whose ECDSA signature
must verify with the trust root it names, since there is no published catalog to
bind it to) and is refused without it; no flag overrides this. Because that
signature is not bound to a document, it must also be live now: an expired or
not yet valid one (or one whose revision is above its issue time) is refused,
and the error shows its key ID, revision and issue time (follow-up review, L4). Owner policy (2026-12-06): production catalog
signatures are issued for 90 days (the signer's default `--valid-days`) and
the catalog is re-signed about every 3 months, before the current signature
expires; the 400-day maximum stays a technical limit only. An unchanged
catalog can be re-signed without a new revision (see the trust policy). This build embeds the owner's public keys
`cryostation-prod-1` and `cryostation-backup-1` and reads the built-in production catalog by default; its
live signature was not checked by the automated tests, which never use the
network. See
[installation security](INSTALLATION_SECURITY.md).
