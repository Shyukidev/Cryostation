# Contributing

The launcher license, public repository, and contribution policy have not yet
been selected. This document describes local development only and does not
grant redistribution rights.

Read [project state](PROJECT_STATE.md), [roadmap](ROADMAP.md), and the relevant
architecture/security documents before changing scope. Work only in the
approved phase. Never test against real game files without explicit owner
approval; future installer tests must use isolated temporary directories.

With the prerequisites in [README](README.md), run `dotnet restore --locked-mode`,
`dotnet build`, and `dotnet test`. To build and start the launcher for manual
testing, use `Run-Launcher.cmd` as described in the
[README](README.md#start-the-launcher-for-manual-testing). Add focused tests for
behavior and security changes. Update the documentation and lock files when
dependencies change; review licenses and vulnerabilities before public release.
Do not commit secrets, user data, game files, generated binaries, or local logs.
