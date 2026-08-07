# Handoff: axperf UI Redesign

## Overview

This package is the design handoff for **axperf**, a small Windows companion web UI
served at `http://localhost:5202` by `axperf-server.exe` on the AXIS Camera
Station host. The UI lets a camera installer run iperf3-based diagnostics
between an ACS host and registered Axis cameras and inspect throughput trends
over time.

The redesign replaces a generic dark-blue dashboard with a distinctive
warm-dark, instrument-panel aesthetic — sharp corners, hairline borders,
JetBrains Mono for all values, Space Grotesk for chrome, a single Lumen
(yellow-green) accent for live/active state.

This handoff covers two screens at production fidelity:

1. **Dashboard** (`/`) — top-of-page throughput timeline, camera grid,
   filterable run-history table, multi-select compare bar.
2. **Run Detail** (`/runs/:id`) — editable tag/notes, per-leg breakdown,
   collapsible raw iperf3 JSON viewer.

The remaining surfaces (Compare, Add Camera modal, Schedules modal, Settings)
are specified in `original-brief.md` §5 but not yet visually designed — the
design system in `DESIGN_SYSTEM.md` is sufficient to extend them in the same
voice.

---

## About the Design Files

The files under `reference/` are **design references created in HTML** —
prototypes that show the intended look and behavior. They are not necessarily
the production code to ship.

That said: the brief explicitly requires shipping vanilla HTML / CSS / JS into
the .exe's static `wwwroot/` folder (no build step, no React, no Tailwind), and
the reference files were written to that constraint. So in this case the
reference files are *very close* to drop-in production — but you should still
review, refactor mock data into real `/api/*` fetches, and integrate with the
existing server.

If you are starting from scratch in a different framework (e.g. you decided to
move to a real SPA), treat `reference/` as a fidelity target and re-implement
in your framework of choice using `DESIGN_SYSTEM.md` as the source of truth.

---

## Fidelity

**High-fidelity.** Final colors, typography, spacing, borders, motion, and
interactions are all specified to production standard. Recreate the UI
pixel-faithfully — exact hex values, exact spacing scale, exact font stack.
The design system has tokens for everything; do not invent new values.

---

## Target environment

Per the original brief (§7):

- **No build pipeline.** The .exe ships a static `index.html`, a single CSS
  file, and a single JS file from `wwwroot/`.
- Plain HTML + CSS + vanilla JS (or htmx if you prefer it for partials).
- JSON API on the same origin: `/api/devices`, `/api/runs`, `/api/profiles`,
  `/api/schedules`, `/api/devices/{id}/history`.
- Browser target: Edge or Chrome on Windows 10/11. Modern CSS is fine.
- Charts: inline SVG generated from JS (current approach) or one small
  CDN-able lib if you justify the runtime size.

If you change any of these constraints, surface it before committing.

---

## Screens / Views

### 1. Dashboard (`/`)

**Purpose.** At-a-glance answer to "is the link healthy?" for every registered
camera, plus a 14-day throughput trend, plus a filterable history table.

**Layout (top → bottom).**

1. **Top bar** (48px tall, full width)
   - Brand mark (18×18 crosshair in Lumen) + wordmark "axperf" (JetBrains Mono
     14px / 500) + version tag "v0.3.1 · :5202" (mono 11px, separated by 1px
     left-rule).
   - Center: breadcrumbs (`Dashboard / Showing only: <camera>` chip when
     scoped).
   - Right: status dot + "ACS host · WIN-ACS-01" (mono 11px) + Tweaks button.
   - Background `--bg-1`; bottom border `1px solid --rule`.

2. **Toolbar** (auto-height, ~52px)
   - Left: `+ Add camera` (primary), `Refresh`, `Open last run` (ghost).
   - Right: search input (28px tall, "filter cameras…" placeholder).
   - Background `--bg-0`; bottom border `1px solid --rule`.

3. **Throughput section**
   - Header: section title `THROUGHPUT · TCP FORWARD` (Space Grotesk 11px,
     uppercase, letter-spacing 0.12em, color `--fg-2`) + meta on the right
     (`last 14d · 2 cameras`, mono 12px).
   - Chart canvas: 240px tall, `--bg-1` background, `1px solid --rule` border.
     Tufte-minimal line chart, hairline strokes (1px, `vector-effect:
     non-scaling-stroke`), no fills, no gridlines. Y axis ticks at 0/250/500/
     750/1000 Mbps as `1px` dashed `--rule` lines. X axis labels: first /
     middle / last date only. Per-camera lines colored from the `--c1..--c6`
     palette. Hovering a tagged data point lifts that point to `--accent`
     (radius 2 → 4) and shows a fixed-width mono tooltip with camera, time,
     throughput, and tag.

4. **Cameras section**
   - Header: `CAMERAS` + meta `click a card to scope chart + history`.
   - CSS Grid `repeat(auto-fill, minmax(280px, 1fr))`, no gap; cards separated
     by 1px borders only (top + left on the grid container, right + bottom on
     each cell — gives the appearance of a single hairline grid).
   - Card content (see "Camera card" below).

5. **Run history section**
   - Header: `RUN HISTORY` + meta `<n> runs · scope: all cameras` (or specific
     camera).
   - Table (see "History table" below).

6. **Compare bar** (sticky at bottom when ≥1 run is checked)
   - `1px solid --accent` top border, `--bg-3` background, padded
     `12px 24px`. Left: count + helper text. Right: `Clear` ghost + `Compare 2 →`
     primary (disabled until exactly 2 are selected).
   - Slides up via `transform: translateY(100% → 0)` over `--dur-base`.

#### Camera card

- Container: `--bg-2`, no radius, `1px solid --rule`.
- 4-row grid: head / numbers / sparkline / footer + actions.
- **Head**: 8×8 hue square (camera color from `--c1..--c6`) + friendly name
  (Space Grotesk 15px / 500, `--fg-0`, letter-spacing -0.01em, ellipsis), and
  on the right, a state pill.
- **Numbers**: 2-column grid. Each column has a tiny uppercase label
  (`TCP FWD` / `TCP REV`), a hero number (JetBrains Mono 38px, `--fg-0`,
  line-height 1, letter-spacing -0.02em, tabular-nums) with a Mbps/Gbps unit
  inline, and a delta line (`△ 2.3%` green / `▽ 65.7%` red / `· 0.3%` muted).
  Delta arrows: `△` `▽` `·` glyphs, no Material icons.
- **Sparkline**: 32px tall, full-width SVG, last 20 runs. 1px stroke, `--fg-2`
  default, `--accent` if this card is the selected scope. Last point marked
  with a 1.6px filled circle.
- **Footer**: 1px top rule + IP / arch / OS (mono 12px, `--fg-2`, `/` separators
  in `--fg-3`) on the left, "<n>m ago" on the right.
- **Actions row**: Quick / Standard / Thorough / `···` ghost buttons separated
  by 1px right-borders, no padding fluff. Hover flips text to `--accent`.
- **Selection state**: `1px outline` in `--accent` (offset -1px) + 3px-wide
  `--accent` strip on the left edge, plus background `--bg-3`.

#### History table

- All-mono body, 12px. Header row in Space Grotesk 11px uppercase
  letter-spacing 0.1em, `--fg-2`, `--bg-1` background.
- Columns: checkbox · When (18ch) · Camera · Profile · Summary · Tag · Status · Actions.
- Rows: `1px solid --rule` between rows, hover `--bg-2`, selected `--bg-3`
  with a 3px `--accent` inset shadow on the first cell.
- Tag column rendered in `--accent`. Empty tag is an em-dash in `--fg-3`.
- Summary column: `<fwd> fwd / <rev> rev` with "Mbps" in `--fg-2`. UDP runs
  read `<fwd> / <rev> Mbps · UDP 8M / 0.05ms / 0%`. Errors render in
  `--state-error`.
- Checkbox: 14×14, sharp, `1px solid --rule-strong`, fills `--accent` on
  check. Pure-CSS rotated tick (no SVG).
- Click row = open detail. Click checkbox = toggle selection (max 2; oldest
  evicted on overflow).

### 2. Run Detail (`/runs/:id`)

**Purpose.** Inspect one run end-to-end: per-leg numbers, intra-run sample
chart, raw iperf3 JSON. Tag and notes are inline-editable for fast support
ticketing.

**Layout (top → bottom).**

1. **Back bar** — `← Back to dashboard` ghost button at `12px 24px`.
2. **Detail head** (`--bg-1`, `1px solid --rule` bottom border, padded
   `24px`, two-column grid 1fr / auto)
   - **Left column** — title (Space Grotesk 28px / 500, letter-spacing
     -0.02em): `<camera> · <profile>`. Below, two meta rows in mono 12px with
     `--fg-2` labels and `--fg-0` values: started, duration, exit, id; and
     `tag` followed by an inline-editable mono `--accent` text node
     (border-bottom dashed `--rule-strong`, hover `--fg-2`, focus solid
     `--accent`). Below those, an editable note block (Space Grotesk 15px,
     `--fg-1`, dashed transparent border that shows on hover, solid `--accent`
     on focus). Blur-to-commit.
   - **Right column** — state pill (top), then row of `Export JSON` /
     `Export Markdown` / `Copy` ghost buttons.
3. **Legs** — one row per leg (TCP forward, TCP reverse, UDP if applicable).
   - Grid: 110px / 1fr / 200px columns, `24px` padding, `1px solid --rule`
     between rows.
   - Col 1: leg name `TCP` / `UDP` (uppercase 11px label) + sub-line
     `forward` / `reverse` / `<bitrate> target` (mono 16px, `--fg-0`).
   - Col 2: 4-up metric row — throughput (mono 56px, `--fg-0`,
     letter-spacing -0.03em), retransmits (mono 26px; turns `--state-regress`
     when > 100), jitter, loss, duration. Each metric has a tiny uppercase
     label above.
   - Col 3: 56px-tall intra-run sparkline. Lifts to `--accent` for the leg
     that *is* the regression in the canonical demo run.
4. **Raw iperf3 JSON viewer** — collapsed by default.
   - Header row clickable: title `RAW IPERF3 -J OUTPUT` + meta
     `<n> bytes · iperf 3.16` (mono 11px, `--fg-3`).
   - Body: `max-height: 360px`, `overflow: auto`, `white-space: pre`, line-height
     1.6. Cheap regex syntax highlighting:
     - Keys → `--fg-0`
     - String values → `--accent`
     - Numbers → `--state-improve`
     - Booleans / null → `--state-arming`
   - Container: `1px solid --rule`, `--bg-1`, margin `24px`.

---

## Interactions & Behavior

- **Card click** (excluding the actions row) toggles the global "scope" to
  that camera ID. While scoped: the timeline filters to that camera, the
  history table filters to that camera, and a `Showing only: <name>` chip
  appears in the top-bar breadcrumbs with an `×` to clear.
- **Run row click** opens Run Detail. So does clicking the row's `Open`
  button (it stops propagation but routes the same way).
- **Checkbox click** on a row toggles selection. Selection is capped at 2 —
  exceeding it evicts the oldest. The compare bar slides up when ≥1 is
  selected; `Compare 2 →` is disabled until exactly 2 are selected.
- **Search input** does a case-insensitive substring match on the full text
  content of each camera card and dims non-matches to `opacity: 0.25`. Does
  not hide them — the card's place in the grid is preserved.
- **Inline edits** (tag, note): `contenteditable`, no save button, blur
  commits. In production: PATCH the run on blur.
- **JSON viewer**: header row click toggles `.is-open` on the container.
- **Resize**: timeline re-renders on `requestAnimationFrame`-debounced
  `resize`.
- **Tooltip on chart points**: only tagged points (runs) are interactive.
  Mouseenter swaps fill to `--accent`, grows radius 2 → 4, and shows a fixed
  panel with camera / when / value / tag.
- **Tweaks toggle**: bottom-right floating panel. Accent hue swap rewrites
  `--accent`, `--accent-dim`, and `--state-running` on `:root`. Density
  toggles `is-dense` / `is-roomy` classes on `<body>`.

### Lifecycle states (visual)

| state    | pill border          | pill fill   | extra                                  |
|----------|----------------------|-------------|----------------------------------------|
| idle     | `--state-idle`       | transparent | —                                      |
| arming   | `--state-arming`     | transparent | —                                      |
| running  | `--accent`           | `--accent`  | `pill__dot` pulses `1.2s` opacity 0.3↔1; top-of-page `runstrip` scans |
| done     | `--state-done`       | transparent | —                                      |
| error    | `--state-error`      | transparent | —                                      |
| aborted  | `--state-aborted`    | transparent | (note: deliberately distinct from error — user-cancelled, not a failure) |

---

## State Management

For a vanilla-JS implementation the entire app state is small enough to live
in a single object (see `reference/app.js`):

```js
state = {
  view: 'dashboard' | 'detail',
  scope: null | <cameraId>,        // filter scope
  selectedRuns: Set<runId>,        // for compare; cap 2
  detailRunId: <runId>,            // for run-detail view
}
```

Plus a `tweaks = { accent, density }` object for the tweaks panel.

If you re-implement in a framework, this maps cleanly to:

- A router (URL: `/`, `/?camera=q3538`, `/runs/:id`, `/compare/:a/:b`)
- A small store with the same fields
- Per-screen data fetchers against `/api/*`

### Data fetching

The reference uses inlined mock data. Replace with:

| Surface             | Endpoint                                |
|---------------------|------------------------------------------|
| Camera grid         | `GET /api/devices`                       |
| Per-camera trend    | `GET /api/devices/{id}/history?range=14d`|
| Timeline            | `GET /api/runs?range=14d&metric=tcp_fwd` |
| History table       | `GET /api/runs?scope=<all|deviceId>`     |
| Run detail          | `GET /api/runs/{id}`                     |
| Update tag/note     | `PATCH /api/runs/{id}`                   |
| Trigger run         | `POST /api/devices/{id}/runs` `{profile: 'quick'}` |

---

## Design Tokens

Source of truth: `DESIGN_SYSTEM.md`. Quick summary:

### Colors

```
Surfaces          Text              Accent (Lumen)
--bg-0   #0E0F0C  --fg-0  #EDEEE3   --accent      #D8E84A
--bg-1   #15170F  --fg-1  #B6B8A6   --accent-dim  #8B9528
--bg-2   #1B1D14  --fg-2  #7A7C6A   --accent-ink  #0E0F0C
--bg-3   #22241A  --fg-3  #4D4F40
--rule         #2A2C20
--rule-strong  #3A3D2D

States                              Camera lines
--state-idle     #7A7C6A            --c1 #B5A45C
--state-arming   #C9B057            --c2 #6F8AA0
--state-running  #D8E84A (= accent) --c3 #9DB87A
--state-done     #9DB87A            --c4 #B07A8C
--state-error    #D86A4A            --c5 #7A9FB0
--state-aborted  #6F8AA0            --c6 #C99270
--state-regress  #D86A4A
--state-improve  #9DB87A
```

### Typography

- **Sans (chrome)**: Space Grotesk 400 / 500. Google Fonts:
  `https://fonts.googleapis.com/css2?family=Space+Grotesk:wght@400;500&display=swap`
- **Mono (values)**: JetBrains Mono 400 / 500. Google Fonts:
  `https://fonts.googleapis.com/css2?family=JetBrains+Mono:wght@400;500&display=swap`
- Rule: every numeric value, IP, timestamp, tag, and raw JSON uses mono.
  Every label and sentence uses sans.

Scale: `11 / 12 / 13 / 15 / 18` px for chrome; `22 / 38 / 56` px for hero
numbers. Display sans tracks `-0.01em`. Uppercase microlabels track `0.08em`.

### Spacing

Base 4px. Token sequence: `4 8 12 16 24 32 48 64`. No arbitrary values.

### Radius

`0px` everywhere. There is one token (`--r`) so a future change is a one-liner,
but sharpness is part of the identity.

### Shadows

None.

### Motion

```
--dur-instant 80ms    hover color shifts
--dur-fast    160ms   focus rings, pill state changes
--dur-base    240ms   filter scope changes, compare bar slide
--ease        cubic-bezier(0.2, 0, 0, 1)
```

No page-entry animations.

---

## Assets

No external image assets. The brand mark is two pseudo-element rectangles
forming a crosshair (see `.brand__mark` in `app.css`). The search-input icon
is a CSS pseudo-element circle + rotated rectangle. The chart is inline SVG.
This means the .exe ships zero PNGs.

If you decide to introduce icons (history, schedules, settings), prefer a
hairline 1.5px stroke set rather than filled pictograms — it matches the
hairline language of the rest of the UI. Lucide and Phosphor both have
appropriate weights.

---

## Files in this bundle

```
design_handoff_axperf_ui/
├── README.md              ← this file
├── DESIGN_SYSTEM.md       ← token spec + justifications (per brief §9.1)
├── original-brief.md      ← the original UI redesign brief, for context
└── reference/
    ├── index.html         ← Dashboard + Run Detail markup, drop-in to wwwroot/
    ├── app.css            ← all tokens + components, single stylesheet
    └── app.js             ← router, state, chart rendering, tweaks panel
```

To preview the reference: open `reference/index.html` in a browser. There is
no build step — it works directly from disk.

---

## Open work (not yet designed)

These surfaces from the brief are scoped but not visually realized. Build
them in the same voice using the tokens and components above:

- **Compare** (`/compare/:a/:b`) — side-by-side table, per-leg deltas
  color-coded against tolerance (within / improve / regress mapping is in
  `DESIGN_SYSTEM.md` §8).
- **Add Camera modal** — IP, username, password, friendly name, two
  checkboxes, inline probe status.
- **Schedules modal** (per camera) — table + add form + last_error inline.
- **Settings** (`/settings`) — single-column form: default port, default UDP
  bitrate, default profile, default output dir, "trust all device certs"
  toggle, registry path display.

The design system is sufficient to extend these without further design input,
but if anything feels under-specified, ask before guessing.
