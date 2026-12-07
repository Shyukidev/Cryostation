# Cryostation Sample Mod

This C5-only sample is a BepInEx 5 Unity Mono plugin that writes one line to
the BepInEx log when loaded. It has no game-specific logic, dependencies,
configuration, asset access, or other side effects.

Build and regenerate its unsigned development UMOD fixture from the repository
root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "tools\sample-mod\Build-SampleMod.ps1"
```

The script downloads or accepts the pinned BepInEx 5.4.23.6 archive, checks
its exact size and SHA-256, compiles against its `BepInEx.dll`, and creates the
development catalog package. `UnityEngineReference.cs` is a compile-only
reference shim used to resolve `BaseUnityPlugin`'s base type; the resulting
plugin does not reference or package the shim.

The development catalog is unsigned and cannot authorize installation. Under
C7, the signed catalog authorized Cryostation to install the sample on the
approved Inscryption copy. A diagnostic BepInEx log verified the sample
plugin's load marker after installing the architecture-matched x86 loader.
This confirms plugin loading, not broader gameplay compatibility; Skul
runtime remains untested. The launcher treats the DLL as package data and
does not load or execute it. See `PROJECT_STATE.md` for current evidence and
approval gates.
