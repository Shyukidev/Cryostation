# Cryostation privacy policy

> **DRAFT, pending owner approval.** This text was prepared for milestone C9
> on 2026-11-27 from the current source and documentation. It is not the
> published policy, has not had a legal review, and must not be shipped or
> linked as final until the owner approves it (goal UML-G4B). Contact details,
> the publisher's legal name and an effective date are intentionally left out
> until the owner supplies them. Updated 2026-12-06 to name the built-in
> catalog host (owner decision of that date) and, after the security review of
> the same day, to describe conditional catalog requests; still a draft.

## Summary

- Cryostation has **no telemetry, analytics, advertising or tracking**, and
  no accounts.
- Crash reports are saved **only on your computer**. Nothing is uploaded, and
  there is no upload button.
- Cryostation connects to the internet only to download the mod catalog and
  the files you choose to install.

## What stays on your computer

Cryostation stores its data under `%LOCALAPPDATA%\UniversalModLauncher`:

| Data | Purpose |
|---|---|
| Game library database | The game folders you register and your launch options, shown on the game overview. |
| Installation database (`installations.db`) | Which files the launcher installed into a game, so they can be updated and removed safely. |
| `logs` | Local diagnostic logs. Launch logs record the game ID, the outcome or error kind and the exit code; they do not record executable paths, arguments, working directories or exception messages. |
| `catalog` | The last accepted mod catalog. |
| `downloads` | Verified mod and loader packages. |
| `crashes` | Path-free crash reports (see below). |

To find supported games, Cryostation reads Steam's local library manifests
without changing them. None of this is sent anywhere by Cryostation. If you choose **Export
diagnostics** in Settings, Cryostation saves one zip file containing the logs, the crash
reports, the application, Windows and .NET versions, the CPU architecture, the time the file
was created and the list of installed mods. The drive and network paths, user name and PC name
it recognises are replaced by placeholders; this is best effort, so review the file before
sharing. Cryostation writes it only where you choose and does not send it anywhere.
Uninstalling Cryostation keeps
this folder, so that installed mods can still be removed safely; you can
delete it yourself.

## Crash reports

When Cryostation fails unexpectedly, it tries to save a small JSON report in
`%LOCALAPPDATA%\UniversalModLauncher\crashes`. A report contains only fixed
exception categories, numeric error and code metadata, application and runtime
versions, the platform and a UTC timestamp. It does not contain exception
messages, readable stack traces, file paths, URLs, command lines, environment
variables, or user or machine names.

Reports are never sent automatically. If you want to share one, open the
folder, review the file and send only the report you choose. Do not send the
databases or game data. If logs are needed, use Export diagnostics rather than
copying the logs folder, and review the zip first. Crash output produced by Windows or the .NET
runtime itself (for example Windows Error Reporting) is separate from
Cryostation and is not covered by these guarantees.

## Network connections

Cryostation makes HTTPS requests only to:

- the mod catalog and its signature file. By default this is Cryostation's
  published catalog at `https://shyukidev.github.io/cryostation-catalog/`,
  hosted on GitHub Pages, a service of GitHub, Inc.; GitHub's own privacy
  statement applies to those requests. A different catalog address can be
  given when starting Cryostation, and then that address is used instead.
  The catalog is requested when you first open Browse Mods, when you refresh
  it or check for updates, when switching a mod profile needs it, and at start
  if a mod is already installed;
- the download addresses listed in that catalog for the mods you choose; and
- the pinned BepInEx 5.4.23.6 release on GitHub, when you install the mod
  loader.

If one of these servers redirects a request, Cryostation follows it only to
another HTTPS address, at most five times per request; that address can be
on a different host.

Requests identify the application as `Cryostation/<version>`, store no
cookies and contain no account, device or usage identifiers. When Cryostation
asks for the catalog again, it may send the catalog server's own version tag
(the `ETag` that server returned last time) in an `If-None-Match` header, so the
server can answer "unchanged" instead of sending the catalog again. That tag is
chosen by the catalog server, not by Cryostation, and is stored only in
Cryostation's local catalog cache and sent back only with catalog requests. A
catalog server could in principle use such a tag to recognise a returning copy.
As with any download, the servers that
host these files can see your IP address and the time of the request under
their own privacy policies.

## Build-time telemetry (developers only)

Avalonia's build tooling can send anonymous build-time telemetry. The
Cryostation build excludes those build assets and checks that they stay
excluded. This concerns building Cryostation from source, not using it.

## Changes

Changes to this policy will be recorded in the repository history and the
release notes.
