# Security

The launcher can download and verify mod packages into its own data folder.
Install/Update are available only for a current signed catalog, a matching
completed package, a supported registered game root, satisfied required-game
checks, and after explicit user confirmation. Uninstall remains available
offline only for files proven owned and unchanged by the installation journal.
The BepInEx 5 plugin backend is isolated in `Launcher.Installers`; App uses
only the Core service contract. Automated installation tests use temporary
folders. Under C7, the owner separately authorized an app-driven install and
four launches targeting the isolated Inscryption test copy. After the first,
a read-only check found a process from the Steam installation; the user later
confirmed closing it. Whether that game or profile wrote files was not
investigated. A second launch, after adding the approved diagnostic
`steam_appid.txt`, stayed in the test copy, but the sample plugin's BepInEx log
entry remained unverified. A third approved launch also stayed in the test
copy and produced no BepInEx log; the process was closed and the diagnostic
file removed. No post-launch inventory was taken, so other copy writes are
unknown. A separately authorized search found the expected Unity profile log,
but not the sample marker; no other log content was inspected at that time.
A later module diagnostic found that the test-copy `Inscryption.exe` is x86
while the installed pinned BepInEx `winhttp.dll` is x64; repeated process
snapshots did not show the proxy loaded. The targeted startup/error search
found no relevant lines in the updated Unity profile log. The user closed the
test-copy process and the temporary App ID file was removed. No post-launch
inventory was taken, so other copy writes are unknown. No Steam source
installation was modified. See
`PROJECT_STATE.md` for the evidence and remaining gates.

On 2026-11-07, a separately approved Cryostation launch of the approved Skul
copy loaded its x64 Doorstop proxy. The game-root preloader log reports a
`MissingMethodException` for `System.Reflection.Module.GetPEKind(...)` in the
BepInEx preloader. A read-only Mono.Cecil inspection found no such method in
the game's `System.Reflection.Module` type in `mscorlib.dll`; the preloader
therefore failed before BepInEx or the sample plugin started. No BepInEx log or
sample marker was produced. After the user confirmed closure, no test-copy
process remained and only the temporary App ID file was removed. The current
inventory has the 20 expected loader/sample additions plus the preloader error
log, two modified loader destinations, no missing files, and no reparse
points. The comparison used the pre-install baseline, not an immediate
pre-launch snapshot. No process was stopped, no Steam source was modified,
and no profile data was inspected. C7 remains incomplete; do not patch,
replace, or relaunch the loader without fresh owner approval.

The launcher can start a game's executable directly (the one you selected or
the game's usual file in its folder), with
user-supplied arguments passed as a list and no shell; it never controls a game
after the start. It also compares mods with the catalog and can disable a
download while a game the mod requires is missing; that is a convenience check,
not copy protection, and unsigned/development-fixture catalogs grant no
installation authority.
See
[the security design](docs/INSTALLATION_SECURITY.md) for the trust, package,
filesystem, backup, ownership, launching, and required-game requirements and
their status.

Unexpected managed failures can produce bounded, path-free local JSON reports
under `%LOCALAPPDATA%\UniversalModLauncher\crashes`. They exclude exception
messages, raw stack traces, paths and personal identifiers. Nothing is sent;
sharing is the player's manual choice. Saving can fail, and the UI says so.
See the security design's privacy section for the precise schema, capacity
limit and best-effort guarantees. Raw logs, databases and OS crash output are
not equivalent to these reports and should not be shared without review.

The owner has not yet selected a private vulnerability-reporting channel.
Until one is published, do not post exploit details, credentials, private
paths, or user data publicly. A reporting contact and response policy are
required before public distribution.
