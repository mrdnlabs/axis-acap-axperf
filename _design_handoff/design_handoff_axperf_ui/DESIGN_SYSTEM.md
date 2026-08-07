# axperf — Design System

> A small, opinionated system for a single-purpose Windows companion UI.
> Every token earns its place. If it's not listed here, it doesn't ship.

---

## 0. Voice

axperf reads like a piece of **lab instrumentation**, not a SaaS dashboard.
Calm, dense, monospaced where the numbers are. Color is **earned**: most of
the chrome is uncolored; one signature hue marks the live, the active, the
in-focus.

The redesign takes tonal cues from professional broadcast and network-
diagnostic tooling — dark, technical, serious — without copying any
specific vendor's brand language. The goal is for a future engineer to
identify an axperf screenshot at a glance.

---

## 1. Color tokens

Warm-dark base. Near-black with a faint olive cast — distinct from the
generic blue-black SaaS palette, sits well adjacent to ACS without
mimicking it. All values are real hex; no `blue-500`.

### Surfaces

| Token              | Value     | Used for                                          |
|--------------------|-----------|---------------------------------------------------|
| `--bg-0`           | `#0E0F0C` | Page background                                   |
| `--bg-1`           | `#15170F` | Top bar, footers, inset regions                   |
| `--bg-2`           | `#1B1D14` | Cards, table rows, raised surfaces                |
| `--bg-3`           | `#22241A` | Hover state, selected row                         |
| `--rule`           | `#2A2C20` | Hairline 1px dividers                             |
| `--rule-strong`    | `#3A3D2D` | Section borders, focused inputs                   |

### Type

| Token              | Value     | Used for                                          |
|--------------------|-----------|---------------------------------------------------|
| `--fg-0`           | `#EDEEE3` | Primary text, big numbers                         |
| `--fg-1`           | `#B6B8A6` | Body text, secondary labels                       |
| `--fg-2`           | `#7A7C6A` | Tertiary, captions, axis ticks                    |
| `--fg-3`           | `#4D4F40` | Disabled, placeholders                            |

### Signature accent — `Lumen`

A single high-chroma yellow-green. Reads as a signal indicator, not a
brand color. Used **only** for: the active nav item, the currently-running
state, the focused input, the selected camera card, the hovered chart
line. Never for decoration.

| Token              | Value     | Used for                                          |
|--------------------|-----------|---------------------------------------------------|
| `--accent`         | `#D8E84A` | Active / running / focused / selected             |
| `--accent-dim`     | `#8B9528` | Hover-on-accent, secondary accent                 |
| `--accent-ink`     | `#0E0F0C` | Text on accent fills                              |

### State colors (for run lifecycle and deltas)

`error` and `aborted` are deliberately distinct: error is a red, aborted
is a colder gray-blue. A user-aborted run is not a failure.

| Token              | Value     | State                                             |
|--------------------|-----------|---------------------------------------------------|
| `--state-idle`     | `#7A7C6A` | `idle` — waiting                                  |
| `--state-arming`   | `#C9B057` | `arming` — connecting, probing                    |
| `--state-running`  | `#D8E84A` | `running` — live (uses `--accent`)                |
| `--state-done`     | `#9DB87A` | `done` — completed cleanly                        |
| `--state-error`    | `#D86A4A` | `error` — failed; needs attention                 |
| `--state-aborted`  | `#6F8AA0` | `aborted` — user-cancelled; not a failure         |
| `--state-regress`  | `#D86A4A` | Compare: regression beyond tolerance              |
| `--state-improve`  | `#9DB87A` | Compare: improvement beyond tolerance             |

### Chart palette (one line per camera)

Six muted hues, all at similar chroma/lightness so no camera looks louder
than another. Hover lifts a line to `--accent`.

```
--c1: #B5A45C   --c2: #6F8AA0   --c3: #9DB87A
--c4: #B07A8C   --c5: #7A9FB0   --c6: #C99270
```

---

## 2. Typography

Two faces, both Google Fonts (no licensing friction, ship via `<link>`).

| Family             | Where                                             |
|--------------------|---------------------------------------------------|
| **Space Grotesk**  | UI chrome, headers, buttons, labels, body         |
| **JetBrains Mono** | All numbers, IPs, timestamps, raw JSON, tags      |

Mono everywhere a value lives. Sans everywhere a label or sentence lives.
Tabular figures are on by default for the mono face (its default).

### Scale

| Token        | Size / line-height | Use                                      |
|--------------|---------------------|------------------------------------------|
| `--t-xs`     | 11px / 14px         | Axis ticks, micro-captions               |
| `--t-sm`     | 12px / 16px         | Table cells, secondary labels            |
| `--t-base`   | 13px / 18px         | Body, default                            |
| `--t-md`     | 15px / 20px         | Card body, run detail rows               |
| `--t-lg`     | 18px / 22px         | Section headings                         |
| `--t-num-md` | 22px / 24px         | Inline metric on a card                  |
| `--t-num-lg` | 38px / 40px         | Hero number (throughput on a card)       |
| `--t-num-xl` | 56px / 56px         | Run-detail leg headline                  |

Tracking: `-0.01em` on Space Grotesk display sizes. JetBrains Mono ships
with its own metrics — leave alone.

Weights used: 400 and 500 only. No bold for emphasis — use color, size,
and case.

Casing: `UPPERCASE` with `letter-spacing: 0.08em` on micro-labels (axis
titles, table column heads). Sentence case everywhere else.

---

## 3. Spacing

Base unit `4px`. Sequence: `4 · 8 · 12 · 16 · 24 · 32 · 48 · 64`.

Tokens: `--s-1` through `--s-8`. Avoid arbitrary values; if a layout
needs `18px`, the layout is wrong.

Density: dashboard cards target `12–16px` internal padding so four
cameras fit on a 1366-wide RDP window. Modals breathe at `24–32px`.

---

## 4. Border-radius

**`0px`** everywhere. No exceptions.

A single token `--r: 0px` exists so a future change is a one-liner, but
sharpness is part of the identity. The visual hierarchy comes from
hairline borders, not from rounded chips.

---

## 5. Borders & shadows

- **Hairline rule:** `1px solid var(--rule)` — divides cards, table rows,
  toolbar from canvas.
- **Strong rule:** `1px solid var(--rule-strong)` — section boundaries,
  focused inputs, selected card.
- **Accent rule:** `1px solid var(--accent)` — currently-running camera,
  selected-for-compare row.

**No drop shadows.** Depth comes from surface tone (`bg-0 → bg-3`), not
elevation.

---

## 6. Motion

Sparing. Reactions, not entries.

| Token                | Value             | Used for                              |
|----------------------|-------------------|---------------------------------------|
| `--dur-instant`      | `80ms`            | Hover color shifts                    |
| `--dur-fast`         | `160ms`           | State pill transitions, focus rings   |
| `--dur-base`         | `240ms`           | Filter scope changes, modal open      |
| `--ease`             | `cubic-bezier(0.2, 0, 0, 1)` | Default                  |

No page-entry animations. No card-stagger. The running pill is allowed
a soft pulse; nothing else animates idly.

---

## 7. Components — short specifications

### State pill
- 22px tall, sharp corners, mono 11px, uppercase.
- Border `1px solid` tinted to the state; fill is `transparent` except
  for `running` which fills `--accent` with `--accent-ink` text.
- `running` carries a 1px-tall progress strip pulsing at `--dur-base`.

### Camera card
- `bg-2`, hairline border, no radius.
- Header row: `accent` 4px square + friendly name (Space Grotesk 15px) +
  state pill, far right.
- Body: hero number (`--t-num-lg`, JetBrains Mono) for last fwd Mbps;
  secondary number for rev. Both with a tiny down/up triangle showing
  delta vs previous run.
- Sparkline: 20-run hairline, `--fg-2` default, `--accent` if this card
  is the selected filter scope.
- Footer: IP · model · OS, all mono `--t-sm`, `--fg-2`.
- Action row: ghost buttons separated by hairlines, no padding fluff.

### Button
- Sharp, 28px tall, Space Grotesk 12px, uppercase, `0.08em` tracking.
- `ghost` (default): `transparent` fill, `--rule-strong` border, hover
  flips border to `--accent-dim`.
- `primary` (rare): `--accent` fill, `--accent-ink` text, no border.
- `danger`: `--state-error` border + text, transparent fill.

### Input
- Sharp, 28px tall, mono 13px (because all inputs hold values: IPs,
  ports, bitrates, tag text).
- `1px solid --rule-strong`; on focus `1px solid --accent`, no glow.
- Inline-edit: same mono, no border until hover, blur-to-commit.

### Chart
- Tufte-minimal: hairline lines, no fills, no gridlines, `--fg-2` axis
  ticks at `--t-xs`, only first/middle/last x-tick labelled.
- Hover: line lifts to `--accent`, others fade to `--fg-3`. Tooltip is
  a fixed-width mono panel; tag/notes shown verbatim.
- Sparklines: `1px` line, no fill, no axis. `--fg-2` default.

---

## 8. Application — state mapping

| Lifecycle  | Pill border         | Pill fill        | Strip      |
|------------|---------------------|------------------|------------|
| `idle`     | `--state-idle`      | transparent      | —          |
| `arming`   | `--state-arming`    | transparent      | dashed     |
| `running`  | `--accent`          | `--accent`       | pulsing    |
| `done`     | `--state-done`      | transparent      | —          |
| `error`    | `--state-error`     | transparent      | —          |
| `aborted`  | `--state-aborted`   | transparent      | —          |

Compare deltas:
- Within tolerance (≤5%): mono number in `--fg-1`. No color.
- Improvement: number in `--state-improve`, with a `△` glyph.
- Regression: number in `--state-regress`, with a `▽` glyph and a
  hairline `--state-regress` left rule on the row. The row is the loud
  thing, not a banner.

---

## 9. Justifications (per the working agreement)

- **Space Grotesk + JetBrains Mono.** Brief excludes Inter/Roboto/
  Consolas. Both are open Google Fonts (ships freely with the .exe via
  `<link>` — no licensing). Space Grotesk has more *character* than
  Inter — slightly idiosyncratic g/a/r — without being decorative.
  JetBrains Mono has the readability of a coding font with cleaner
  metrics than Consolas.
- **Lumen accent (#D8E84A).** Yellow-green sits clearly outside the
  "blue dashboard" cliché the brief explicitly rejects, and reads as a
  signal/indicator color (oscilloscope phosphor, network LED) — which
  is exactly the metaphor we want. High enough chroma to be the loud
  thing; used sparingly so it stays loud.
- **0px radius everywhere.** Brief explicitly hates 8px-rounded-
  everything. Sharpness + hairlines is a coherent alternative: depth
  via surface tone, separation via 1px rules. It also reads as
  *instrument* rather than *consumer*.
- **Warm-dark base.** Cool-dark blue-black is the SaaS default. The
  faint olive cast (#0E0F0C) is recognizably *not that*, while still
  being deeply neutral and not at all "themed."
- **No drop shadows, no animations on entry.** A test takes 30 seconds;
  the user opens this UI dozens of times a day. Stillness is a feature.
- **Mono for all values, sans for all chrome.** This single rule
  enforces the instrument-panel feel everywhere without needing a
  style guide for each surface — if it's a number, it's mono; if it's
  a label, it's sans.
