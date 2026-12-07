#!/usr/bin/env python3
"""Generate the development fixture catalog and UMOD packages.

The fixtures are unsigned local development data for the catalog and download pipeline.
The launcher serves them only from its in-process fixture handler under
https://fixtures.invalid/ and never installs them. One fixture contains the harmless C5
sample plugin DLL; all other payloads are small text and JSON files. The generator also
writes installed-state.json, the development-only preview that --dev-installed-state reads.

Usage (from any directory, standard library only):

    python tools/fixtures/generate_development_catalog.py          # write the fixtures
    python tools/fixtures/generate_development_catalog.py --check  # verify, write nothing

The output is byte-for-byte deterministic for a given Python version. The committed
fixtures were generated with Python 3.11; another version may produce different ZIP bytes,
in which case regenerate and commit the catalog and packages together.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import sys
import zipfile
from dataclasses import dataclass, field
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
OUTPUT_DIR = REPO_ROOT / "catalog" / "fixtures" / "development"
BASE_URL = "https://fixtures.invalid/"
CATALOG_REVISION = 2
CATALOG_PUBLISHED_AT = "2026-11-06T18:55:00Z"
ZIP_TIMESTAMP = (2026, 10, 30, 12, 0, 0)
PUBLISHER = "Fixture data"
BEPINEX_5 = [{"id": "bepinex", "versionConstraint": ">=5.4.0 <6.0.0"}]
SAMPLE_MOD_ID = "cryostation-sample-mod"
SAMPLE_MOD_VERSION = "1.0.0"
SAMPLE_MOD_SOURCE = "content/Cryostation.SampleMod.dll"
SAMPLE_MOD_DESTINATION = "CryostationSampleMod/Cryostation.SampleMod.dll"


@dataclass
class Payload:
    source: str
    destination: str
    content: bytes


@dataclass
class Release:
    version: str
    published_at: str
    changelog: str
    installer: dict
    files: list[Payload]
    compatibility: list[dict] = field(default_factory=list)
    dependencies: list[dict] = field(default_factory=list)
    requirements: list[dict] | None = None
    # Games that must be installed (optional field). None omits the property entirely.
    required_game_ids: list[str] | None = None
    # Deliberate defects for negative fixtures.
    wrong_catalog_hash: bool = False
    omit_package: bool = False
    missing_package_size: int = 0


@dataclass
class Mod:
    mod_id: str
    display_name: str
    description: str
    game_ids: list[str]
    releases: list[Release]
    latest_version: str | None = None


def text(value: str) -> bytes:
    return value.encode("ascii")


def json_bytes(value: object) -> bytes:
    return (json.dumps(value, indent=2, ensure_ascii=True) + "\n").encode("ascii")


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def plugin_files(folder: str, mod_id: str, version: str, extra: dict | None = None) -> list[Payload]:
    readme = text(
        f"Universal Mod Launcher development fixture\n"
        f"Mod: {mod_id}\n"
        f"Version: {version}\n"
        f"This file is sample content for download and verification tests.\n"
        f"It is not a game modification and is never installed.\n"
    )
    settings = {"fixture": True, "modId": mod_id, "version": version}
    if extra:
        settings.update(extra)
    return [
        Payload(f"plugins/{folder}/README.txt", f"{folder}/README.txt", readme),
        Payload(f"plugins/{folder}/settings.json", f"{folder}/settings.json", json_bytes(settings)),
    ]


GAMES = [
    {
        "id": "inscryption",
        "displayName": "Inscryption",
        "supportedPlatforms": ["windows"],
        "detectionMethods": [{"type": "steam", "appId": 1092790}, {"type": "manual"}],
        "launch": {"mode": "steam", "appId": 1092790, "arguments": []},
    },
    {
        "id": "skul",
        "displayName": "Skul: The Hero Slayer",
        "supportedPlatforms": ["windows"],
        "detectionMethods": [{"type": "steam", "appId": 1147560}, {"type": "manual"}],
        "launch": {"mode": "steam", "appId": 1147560, "arguments": []},
    },
    {
        "id": "shadow-tower-abyss",
        "displayName": "Shadow Tower Abyss",
        "supportedPlatforms": ["windows"],
        "detectionMethods": [{"type": "manual"}],
    },
]

BEPINEX = {"type": "bepinex-plugin"}

MODS = [
    Mod(
        mod_id="fixture-inscryption-sample",
        display_name="Fixture: Inscryption sample",
        description=(
            "Development fixture with two releases. Its package holds two small text files "
            "and exercises listing, release history, download, and verification.\n\n"
            "It is not a real mod and is never installed."
        ),
        game_ids=["inscryption"],
        latest_version="1.1.0",
        releases=[
            Release(
                version="1.1.0",
                published_at="2026-10-21T16:30:00Z",
                changelog="- Adds a second sample setting.\n- Updates the fixture readme.",
                installer=BEPINEX,
                files=plugin_files("FixtureInscryptionSample", "fixture-inscryption-sample", "1.1.0",
                                   {"sampleSetting": "enabled"}),
                compatibility=[{"gameId": "inscryption", "status": "verified", "gameVersionConstraint": "*"}],
                requirements=BEPINEX_5,
            ),
            Release(
                version="1.0.0",
                published_at="2026-09-14T10:00:00Z",
                changelog="- First fixture release.",
                installer=BEPINEX,
                files=plugin_files("FixtureInscryptionSample", "fixture-inscryption-sample", "1.0.0"),
                compatibility=[{"gameId": "inscryption", "status": "incompatible", "gameVersionConstraint": "*"}],
                requirements=BEPINEX_5,
            ),
        ],
    ),
    Mod(
        mod_id="fixture-skul-library",
        display_name="Fixture: Skul shared library",
        description="Development fixture that another fixture depends on as a separately distributed mod.",
        game_ids=["skul"],
        latest_version="1.0.0",
        releases=[
            Release(
                version="1.0.0",
                published_at="2026-08-02T09:00:00Z",
                changelog="- First fixture release.",
                installer=BEPINEX,
                files=plugin_files("FixtureSkulLibrary", "fixture-skul-library", "1.0.0"),
                compatibility=[{"gameId": "skul", "status": "unknown", "gameVersionConstraint": "*"}],
                requirements=BEPINEX_5,
            ),
        ],
    ),
    Mod(
        mod_id="fixture-skul-sample",
        display_name="Fixture: Skul sample (beta)",
        description="Development fixture with a prerelease version and a separately distributed dependency.",
        game_ids=["skul"],
        latest_version="0.3.0-beta.1",
        releases=[
            Release(
                version="0.3.0-beta.1",
                published_at="2026-10-28T19:45:00Z",
                changelog="- Prerelease fixture.\n- Requires the Skul shared library fixture.",
                installer=BEPINEX,
                files=plugin_files("FixtureSkulSample", "fixture-skul-sample", "0.3.0-beta.1"),
                compatibility=[{"gameId": "skul", "status": "unknown", "gameVersionConstraint": "*"}],
                dependencies=[
                    {"modId": "fixture-skul-library", "versionConstraint": ">=1.0.0 <2.0.0", "distribution": "separate"}
                ],
                requirements=BEPINEX_5,
            ),
        ],
    ),
    Mod(
        mod_id="fixture-sta-sample",
        display_name="Fixture: Shadow Tower Abyss sample",
        description=(
            "Development fixture for the file-overlay installer type with a managed-profile root. "
            "It has no compatibility entry, so its compatibility is unknown."
        ),
        game_ids=["shadow-tower-abyss"],
        latest_version="1.0.0",
        releases=[
            Release(
                version="1.0.0",
                published_at="2026-10-05T12:00:00Z",
                changelog="- First fixture release.",
                installer={"type": "file-overlay", "root": "managed-profile"},
                files=[
                    Payload(
                        "overlay/notes/FixtureNotes.txt",
                        "notes/FixtureNotes.txt",
                        text("Universal Mod Launcher development fixture overlay note.\n"),
                    )
                ],
            ),
        ],
    ),
    Mod(
        mod_id="fixture-requires-cloverpit",
        display_name="Fixture: Requires CloverPit",
        description=(
            "Development fixture for a release that needs a second game installed. It lists Inscryption "
            "and CloverPit as required games, so Download and Install stay unavailable until the launcher "
            "finds both on this PC.\n\n"
            "It is not a real mod and is never installed."
        ),
        game_ids=["inscryption"],
        latest_version="1.0.0",
        releases=[
            Release(
                version="1.0.0",
                published_at="2026-10-30T09:00:00Z",
                changelog="- Fixture for the required-games check.",
                installer=BEPINEX,
                files=plugin_files("FixtureRequiresCloverPit", "fixture-requires-cloverpit", "1.0.0"),
                compatibility=[{"gameId": "inscryption", "status": "verified", "gameVersionConstraint": "*"}],
                requirements=BEPINEX_5,
                required_game_ids=["inscryption", "cloverpit"],
            ),
        ],
    ),
    Mod(
        mod_id="fixture-bad-checksum",
        display_name="Fixture: Bad checksum",
        description="Negative fixture. The catalog lists the wrong SHA-256, so verification must reject the download.",
        game_ids=["inscryption"],
        latest_version="1.0.0",
        releases=[
            Release(
                version="1.0.0",
                published_at="2026-10-29T08:00:00Z",
                changelog="- Negative fixture: package hash mismatch.",
                installer=BEPINEX,
                files=plugin_files("FixtureBadChecksum", "fixture-bad-checksum", "1.0.0"),
                wrong_catalog_hash=True,
            ),
        ],
    ),
    Mod(
        mod_id="fixture-bad-manifest",
        display_name="Fixture: Invalid manifest",
        description=(
            "Negative fixture. The package matches its catalog hash, but its manifest declares a "
            "destination outside the allowed root, so inspection must reject it."
        ),
        game_ids=["skul"],
        latest_version="1.0.0",
        releases=[
            Release(
                version="1.0.0",
                published_at="2026-10-29T08:05:00Z",
                changelog="- Negative fixture: path traversal in the manifest.",
                installer=BEPINEX,
                files=[
                    Payload(
                        "plugins/FixtureBadManifest/README.txt",
                        "../outside-the-plugin-folder.txt",
                        text("This destination must be rejected before anything is written.\n"),
                    )
                ],
            ),
        ],
    ),
    Mod(
        mod_id="fixture-missing-package",
        display_name="Fixture: Missing package",
        description="Negative fixture. The release's package does not exist, so the download must fail cleanly.",
        game_ids=["shadow-tower-abyss"],
        latest_version="1.0.0",
        releases=[
            Release(
                version="1.0.0",
                published_at="2026-10-29T08:10:00Z",
                changelog="- Negative fixture: the package URL returns 404.",
                installer={"type": "file-overlay", "root": "managed-profile"},
                files=[],
                omit_package=True,
                missing_package_size=1024,
            ),
        ],
    ),
    Mod(
        mod_id="fixture-unreleased",
        display_name="Fixture: Unreleased",
        description="Development fixture without releases. Its latest version is unknown, so nothing can be downloaded.",
        game_ids=["inscryption"],
        latest_version=None,
        releases=[],
    ),
]

# Development-only preview of installed mods, read through --dev-installed-state. The launcher
# installs nothing; this only lets the update and installed-mod views be reviewed.
INSTALLED_STATE = {
    "schemaVersion": 1,
    "installedMods": [
        # The catalog's latest release is 1.1.0, so an update is available.
        {"gameId": "inscryption", "modId": "fixture-inscryption-sample", "version": "1.0.0"},
        # The catalog's latest release is 1.0.0, so this one is up to date.
        {"gameId": "skul", "modId": "fixture-skul-library", "version": "1.0.0"},
    ],
}


def build_zip(entries: list[tuple[str, bytes]]) -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", compression=zipfile.ZIP_STORED) as archive:
        for name, data in entries:
            info = zipfile.ZipInfo(name, date_time=ZIP_TIMESTAMP)
            info.compress_type = zipfile.ZIP_STORED
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            archive.writestr(info, data)
    return buffer.getvalue()


def build_package(mod: Mod, release: Release) -> bytes:
    manifest: dict = {
        "schemaVersion": 1,
        "modId": mod.mod_id,
        "version": release.version,
        "installer": release.installer,
        "games": [{"gameId": game_id, "versionConstraint": "*"} for game_id in mod.game_ids],
        "dependencies": release.dependencies,
    }
    if release.requirements is not None:
        manifest["requirements"] = release.requirements
    if release.required_game_ids is not None:
        manifest["requiredGameIds"] = release.required_game_ids
    files = sorted(release.files, key=lambda payload: payload.source)
    manifest["files"] = [
        {
            "source": payload.source,
            "destination": payload.destination,
            "sizeBytes": len(payload.content),
            "sha256": sha256(payload.content),
        }
        for payload in files
    ]
    entries = [("umod.json", json_bytes(manifest))]
    entries += [(payload.source, payload.content) for payload in files]
    return build_zip(entries)


def existing_sample_mod_dll() -> bytes:
    package_path = OUTPUT_DIR / "packages" / f"{SAMPLE_MOD_ID}-{SAMPLE_MOD_VERSION}.umod"
    if not package_path.is_file():
        raise FileNotFoundError(
            "The sample plugin fixture is missing; build it with tools/sample-mod/Build-SampleMod.ps1."
        )
    if package_path.stat().st_size > 256 * 1024 * 1024:
        raise ValueError("The existing sample plugin package is larger than the UMOD limit.")

    with zipfile.ZipFile(package_path) as package:
        expected_entries = {"umod.json", SAMPLE_MOD_SOURCE}
        names = package.namelist()
        if len(names) != len(expected_entries) or set(names) != expected_entries:
            raise ValueError("The existing sample plugin package has an unexpected entry set.")
        entry = package.getinfo(SAMPLE_MOD_SOURCE)
        if entry.file_size <= 0 or entry.file_size > 1024 * 1024:
            raise ValueError("The existing sample plugin DLL has an unexpected size.")
        with package.open(entry) as stream:
            dll = stream.read(1024 * 1024 + 1)
        if len(dll) != entry.file_size:
            raise ValueError("The existing sample plugin DLL does not match its declared size.")
        return dll


def build_sample_mod(dll: bytes) -> Mod:
    if not dll or len(dll) > 1024 * 1024:
        raise ValueError("The sample plugin DLL must be between 1 byte and 1 MiB.")

    return Mod(
        mod_id=SAMPLE_MOD_ID,
        display_name="Cryostation Sample Mod",
        description=(
            "Harmless C5 test plugin for Inscryption and Skul. It writes one line to the BepInEx log "
            "when loaded and does nothing else. The C7 Inscryption-copy attempts did not verify "
            "loading; Skul remains untested."
        ),
        game_ids=["inscryption", "skul"],
        latest_version=SAMPLE_MOD_VERSION,
        releases=[
            Release(
                version=SAMPLE_MOD_VERSION,
                published_at="2026-11-06T18:55:00Z",
                changelog="- Adds a harmless plugin that logs one line when BepInEx loads it.",
                installer=BEPINEX,
                files=[Payload(SAMPLE_MOD_SOURCE, SAMPLE_MOD_DESTINATION, dll)],
                compatibility=[
                    {"gameId": "inscryption", "status": "unknown", "gameVersionConstraint": "*"},
                    {"gameId": "skul", "status": "unknown", "gameVersionConstraint": "*"},
                ],
                requirements=[{"id": "bepinex", "versionConstraint": ">=5.4.23 <6.0.0"}],
            )
        ],
    )


def generate(sample_mod_dll: bytes) -> dict[str, bytes]:
    outputs: dict[str, bytes] = {}
    catalog_mods = []
    mods = [*MODS, build_sample_mod(sample_mod_dll)]
    for mod in mods:
        catalog_releases = []
        for release in mod.releases:
            package_name = f"packages/{mod.mod_id}-{release.version}.umod"
            if release.omit_package:
                package_hash = sha256(text(f"{mod.mod_id}: no package is published for this release"))
                package_size = release.missing_package_size
            else:
                package = build_package(mod, release)
                outputs[package_name] = package
                package_size = len(package)
                package_hash = sha256(package)
                if release.wrong_catalog_hash:
                    package_hash = sha256(text(f"{mod.mod_id}: intentionally not the package hash"))
            catalog_release = {
                "version": release.version,
                "publishedAt": release.published_at,
                "packageUrl": BASE_URL + package_name,
                "packageSha256": package_hash,
                "packageSizeBytes": package_size,
                "changelog": release.changelog,
                "compatibility": release.compatibility,
                "dependencies": release.dependencies,
            }
            if release.required_game_ids is not None:
                catalog_release["requiredGameIds"] = release.required_game_ids
            catalog_releases.append(catalog_release)
        catalog_mods.append(
            {
                "id": mod.mod_id,
                "displayName": mod.display_name,
                "description": mod.description,
                "publisher": PUBLISHER,
                "supportedGameIds": mod.game_ids,
                "latestVersion": mod.latest_version,
                "releases": catalog_releases,
            }
        )

    catalog = {
        "schemaVersion": 1,
        "revision": CATALOG_REVISION,
        "publishedAt": CATALOG_PUBLISHED_AT,
        "games": GAMES,
        "mods": catalog_mods,
    }
    outputs["catalog.json"] = json_bytes(catalog)
    outputs["installed-state.json"] = json_bytes(INSTALLED_STATE)
    return outputs


def existing_outputs() -> set[str]:
    found = set()
    for name in ("catalog.json", "installed-state.json"):
        if (OUTPUT_DIR / name).exists():
            found.add(name)
    packages = OUTPUT_DIR / "packages"
    if packages.is_dir():
        found.update(f"packages/{path.name}" for path in packages.iterdir() if path.is_file())
    return found


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--check", action="store_true", help="verify the committed fixtures without writing")
    parser.add_argument(
        "--sample-mod-dll",
        type=Path,
        help="use a freshly built Cryostation.SampleMod.dll instead of the DLL in the existing fixture",
    )
    arguments = parser.parse_args()

    if arguments.sample_mod_dll is not None:
        dll_size = arguments.sample_mod_dll.stat().st_size
        if not 0 < dll_size <= 1024 * 1024:
            raise ValueError("The sample plugin DLL must be between 1 byte and 1 MiB.")
        with arguments.sample_mod_dll.open("rb") as stream:
            sample_mod_dll = stream.read(1024 * 1024 + 1)
        if len(sample_mod_dll) != dll_size:
            raise ValueError("The sample plugin DLL changed while it was being read.")
    else:
        sample_mod_dll = existing_sample_mod_dll()
    outputs = generate(sample_mod_dll)
    unexpected = sorted(existing_outputs() - outputs.keys())
    stale = sorted(
        name for name, data in outputs.items()
        if not (OUTPUT_DIR / name).is_file() or (OUTPUT_DIR / name).read_bytes() != data
    )

    if arguments.check:
        for name in stale:
            print(f"out of date: {name}")
        for name in unexpected:
            print(f"unexpected file: {name}")
        if stale or unexpected:
            print("Fixtures differ from the generator. Run it without --check and review the diff.")
            return 1
        print(f"Fixtures are up to date ({len(outputs)} files).")
        return 0

    for name in stale:
        target = OUTPUT_DIR / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(outputs[name])
        print(f"wrote {name} ({len(outputs[name])} bytes)")
    for name in unexpected:
        # Never delete automatically; the owner decides what to remove.
        print(f"warning: unexpected file not produced by this generator: {name}")
    print(f"{len(outputs)} fixture files, {len(stale)} written.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
