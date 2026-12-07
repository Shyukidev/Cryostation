---
name: uml-avalonia-mvvm
description: "Use when developing or debugging Universal Mod Launcher Avalonia XAML, compiled bindings, view models, commands, navigation, DI, custom controls, or headless UI tests. Preserve the approved UI baseline and existing MVVM boundaries; this skill does not authorize another product phase."
---

# Avalonia and MVVM development

## Start with the existing implementation

Read the [shared gates](../../../docs/DEVELOPMENT_RESOURCES.md#shared-workflow-gates),
[architecture](../../../docs/ARCHITECTURE.md), and
[UI baseline skill](../uml-ui-ux-baseline/SKILL.md).
Identify the requested screen, behavior, expected state transitions, and regression case.
Do not replace the shell or introduce an MVVM framework to match an external sample.

## Workflow

1. Trace the existing view -> binding/command -> view model -> composition path.
   Start with `src/Launcher.App/MainWindow.axaml`, `ViewModels/`, `Views/`,
   `Controls/`, and `AppComposition.cs`. Search for a reusable control or helper
   before adding another one.
2. Keep presentation in App. View models expose state and commands, not controls
   or game-specific filesystem logic. Use the existing `ObservableObject` and
   `RelayCommand` patterns. View code-behind may translate input into view-model
   behavior; it must not become an installer or game detector.
3. Use typed/compiled bindings with the appropriate `x:DataType`. Register a
   screen template and dependencies only when required by the approved change.
   Preserve property-change notifications and marshal UI-facing notifications
   to the dispatcher when they originate off the UI thread.
4. Preserve navigation invariants: five pages; game overviews live inside
   Library; Library remains highlighted; Back, Alt+Left, mouse back, and
   re-activating Library return to the grid. Clear stale game selections.
   Switching games must not briefly show the grid.
5. Keep unavailable actions disabled, with localized tooltip and automation
   help text explaining why. Never add a successful-looking no-op command.
   Do not populate fake detected installations, downloads, mods, or updates.
6. Put user-facing text in `Resources/Strings.resx` / `AppStrings`. Preserve
   automation names, stable automation IDs, keyboard focus, and tooltips in
   the compact rail. Consult the pinned Avalonia version before using an API;
   WPF, MAUI, and newer upstream samples are not API-equivalent.

## Verification

- Add a regression at the actual failing surface, not only a setter test.
  Exercise bindings and mouse/keyboard input for navigation changes.
- Any test constructing an Avalonia object uses `[AvaloniaFact]` or
  `[AvaloniaTheory]`, including tests of brushes and geometry.
- Use the [test commands](../../../docs/DEVELOPMENT_RESOURCES.md#validation-and-test-commands).
  Check no new warnings, binding errors, or telemetry build imports.
  The routine UI run (`--filter "Category!=Slow"`, see
  [Fast feedback](../../../docs/DEVELOPMENT_RESOURCES.md#fast-feedback))
  renders the visual catalogue at 1280 x 800 only; a visual change also runs
  `FullyQualifiedName~VisualCatalog` without the category term (all sizes).
  `GameChangeGate` and composition-root changes, and every handoff, need the
  full unfiltered suite.
- For visual changes, follow the baseline skill's screenshot and size checks.
  Headless rendering alone does not establish native accessibility.

## Handoff

Report the changed presentation path, preserved behavior, tests actually run,
and native checks not performed. Do not start later product milestones without
owner approval. Installation UI calls only the Core installation contract;
views and view models must never reference installer implementation types.
Keep confirmation and disabled reasons truthful, and preserve the signed-catalog
and ownership-store gates.
