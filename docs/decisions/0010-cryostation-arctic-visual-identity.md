# ADR 0010: Cryostation arctic visual identity

Status: implemented 2026-11-06 at the owner's request; awaiting owner review.

## Context

[ADR 0009](0009-cryostation-sample-mod-and-beta-readiness.md) renamed the product to
Cryostation and deferred a "frozen/cold" visual redesign. On 2026-11-06 the owner requested it:
a premium futuristic arctic look to match a new icon, with deep midnight-navy backgrounds, icy
blue and cyan highlights, subtle violet accents, crystalline details, soft atmospheric glows and
restrained glass. Excessive neon, clutter and generic gaming-dashboard styling were to be
avoided. The owner supplied a reference image only and asked for an original icon. Every
existing feature, workflow and architecture had to be preserved: a visual redesign, not a
rewrite.

## Decision

- **Restyle, do not restructure.** The layout, navigation, pages, view models, bindings,
  element names, AutomationIds, control sizes, type scale and responsive rules from
  [ADR 0003](0003-launcher-ui-redesign.md) are unchanged. The change is confined to the token,
  theme, style and window-chrome dictionaries, the shell's backdrop and brand lockup, one
  opacity mask in the game overview, the neutral placeholder scene and the brand icon.
- **Keep every token key.** Existing `Color.*`, `Brush.*`, `Radius.*` and `Shadow.*` keys keep
  their names with new values, so views and tests that reference them still resolve. New keys
  are added only for the new identity: gradients, glass, backdrop, crystal, violet, cyan, glows,
  the window shadow and the hero fade mask.
- **One accent.** Glacier ice `#6CCBFF` replaces brass for the primary action, selection and
  focus. Violet and cyan only tint decoration, and the Info status shares the violet hue so it
  stays distinct from the accent. Semantic colors still mean status only.
- **Restrained atmosphere.** Panels are near-opaque glass with an edge lit from above. Two soft
  radial lights (ice at the top right, violet at the bottom left) and faint crystal outlines sit
  behind the shell, never directly behind text. Glows are reserved for the primary action, the
  selection indicator, keyboard focus and hovered artwork. Motion is short (120 to 400 ms) and
  eases out.
- **Form controls stay solid.** TextBox and CheckBox keep solid accent brushes rather than
  gradients, so their states remain unambiguous (pinned by the launch-options UI tests).
- **Radii grow modestly** to 4 / 8 / 12 px (pill 12, focus ring 11) to suit the crystalline
  shapes, while staying far from heavily rounded cards.
- **Original, generated icon.** The Cryostation mark (a faceted hexagonal "C" ring around a
  cut-crystal core) is generated deterministically by `tools/brand-icon/generate_brand_icon.py`
  using only the Python standard library. It produces the 7-size ICO and vector
  `DrawingImage` resources, with a simplified drawing below 48 px. The reference image is not
  copied, traced or bundled.
- **Fix what verification exposed.** Native screenshots at 125 % scaling showed a seam at the
  bottom of the overview hero. The cause was a pre-existing `ArtworkImage` bug: the raster was
  created at the display DPI, so only its top-left 80 % was drawn. The raster is now created at
  96 DPI with the physical pixel size and scaled by a transform, with a regression test that
  failed before the fix. The hero also fades into the backdrop through `Brush.Mask.FadeBottom`,
  because the new backdrop glow made the old opaque edge visible.

## Consequences

- No new dependencies, no new controls, no behavior changes. The Fluent base theme remains for
  controls that are not restyled.
- The approved layout baseline stands; its palette is now arctic. `docs/DESIGN_SYSTEM.md`, the
  `uml-ui-ux-baseline` skill and `docs/ARTWORK.md` describe the new values.
- Computed WCAG 2 contrast is at least 4.5:1 for primary, secondary and tertiary text on every
  surface and control background, which improves on the brass palette's tertiary-on-control
  case. Contrast was computed from token values, not measured.
- One opacity mask layer is added to a single element (the hero). Artwork rasters are now
  rendered at full physical resolution on scaled displays, which is the intended cost.
- Not verified: hover with a real pointer, Windows 10 rendering, high-contrast themes, screen
  readers and a clean machine. The owner has not yet reviewed the new identity.

## Amendment 2026-11-06: reference restyle

Status: implemented at the owner's request; awaiting owner review.

**Context.** The owner supplied a painted arctic-fantasy mockup of the Settings page
(`7a7bae73-7bd7-4a44-a79b-b38b6fcd870e.png`, kept untracked in the repository root) and asked
for the launcher to look as similar to it as possible while keeping the current logo. Through
the question form the owner chose generated backdrop art, the mockup's level of decoration, a
larger centered logo above "CRYOSTATION / MOD LAUNCHER", the bundled Exo 2 font, and a short
sidebar footer pill ("Game discovery is read-only.") with an information tooltip. Features,
behavior and architecture stay unchanged.

**Decision.** This amendment supersedes the parts of the decision above that it contradicts:

- **Painted atmosphere.** An original, owner-approved AI-generated painting (an arctic castle
  under the aurora) and two crystal overlays replace the radial lights and crystal outlines.
  The mockup was a style reference only; no game content is shown. Scrims darken the painting
  where text sits, and a stronger scrim recedes it behind detail pages. See
  [ARTWORK.md](../ARTWORK.md#shell-backdrop).
- **Lit glass.** `Border.panel`, library tile cards, info bars and the scope pill are 94 % to
  90 % opaque navy glass with an edge lit ice at the top-left and violet at the far corner, and
  a faint glow. The opacity was raised from the first draft after a contrast check, so that
  tertiary text keeps 4.5:1 even over pure white.
- **Display font.** Exo 2 (SIL OFL 1.1) is bundled as an application asset for page titles,
  section headings, titles and the wordmark; body text keeps Segoe UI. This is a font file
  with its license, not a package dependency.
- **New presentation pieces.** A `CrystalBlade` control (decorative, never focusable) marks the
  selected and hovered sidebar rows, replacing the indicator bar. A page header gives each
  top-level page a glowing glyph, a 40 px frosted title (`pagetitle`, replacing `title1` for page
  headings) and a luminous divider. `StackPanel.sectionheading` (an accent icon and a
  light-blue uppercase label) replaces loose overlines above panel groups. The large brand
  lockup centers an 84 px mark over the wordmark when the window is at least 700 px tall.
- **Token changes.** `Radius.Panel` becomes 10 and `Size.NavItem` 42. New keys cover the blade,
  page title, headings, header divider and glow, brand halo, lit glass edge, sidebar seam,
  backdrop art, backdrop and detail scrims, panel and seam glows, title and ice glows, and the
  legibility halo. `Brush.Indicator`, `Brush.Selection`, `Shadow.Glow.Indicator` and the three
  `Brush.Backdrop.*` light brushes were removed; all were introduced by the first arctic pass,
  nothing references them, and this pass removed no other key.
- **Legibility rules.** Content columns are capped and left-aligned under the page header. The
  page description and page-level empty states carry a dark legibility halo, because they can
  cross bright parts of the painting on narrow windows. Two height queries switch to the compact
  brand below 700 px and hide the sidebar crystals below 640 px.
- **Unchanged.** Layout structure, navigation, view models, bindings, AutomationIds, the
  overview's responsive rules, form controls, the primary-action treatment and the brand icon.

**Consequences.**

- The application bundles about 3.7 MB more assets (the painting, two overlays, three font
  files and the license). The painting is a fixed 1536 x 1024 raster and enlarges on larger
  windows.
- Display text no longer depends on which system fonts are installed. A test pins that
  `Font.Display` resolves to the bundled family at each bundled weight, and another checks the
  `CrystalBlade` outline geometry.
- Glass contrast was computed over a pure white worst case and the sidebar background was
  measured in native captures; see [DESIGN_SYSTEM.md](../DESIGN_SYSTEM.md#color).
- Ten transparent pixels appear in a native capture of the Inscryption overview hero at
  1574 x 804. They are most likely the development machine's known RGB(13,11,12) capture
  quirk, not a rendering defect; this is a hypothesis (see the design system's known
  limitations).
- Not verified: hover with a real pointer, Windows 10, high-contrast themes, screen readers,
  scaling other than 100 % for this pass, and a clean machine. The owner has not yet reviewed
  the restyle.
