# axperf — UI Redesign Brief for Claude Design

> Paste this whole document into a Claude Design session as the opening
> message. Or hand it to the `frontend-design` skill. The point is for
> Claude to know enough about the product and the constraints to produce
> a distinctive, non-generic interface — not a default SaaS dashboard.

---

## 1. What axperf is

axperf is a small, two-piece network-diagnostic tool for camera installers and IT technicians who run **AXIS Camera Station (ACS)** — a video-management application from Axis Communications used to record from Axis network cameras at retail, transit, healthcare, and industrial sites.

When the ACS server is in a data center and the cameras are in a remote building, video stream issues are common and diagnosis is brutal: the install tech is on-site with the cameras; the network/server team is somewhere else; the customer just sees jumpy video. axperf fixes one specific question: *what is the network actually delivering between this exact camera and this exact ACS host, right now, and over time?*

It is two pieces:

1. A small **ACAP** (Axis Camera Application Platform package) that runs on the camera and exposes a tiny REST API to start/stop a bundled `iperf3` server.
2. A **Windows companion**, `axperf-server.exe`, that runs on the ACS host. It is a single-file self-contained .NET 8 .exe (~50 MB) hosting a local web UI on `http://localhost:5202`.

This brief is **about the Windows companion's web UI**.

## 2. Who uses it and in what context

- **Primary user:** an Axis-trained installer or IT generalist sitting at a Windows VM that hosts AXIS Camera Station. They are technically comfortable but not a designer. They are *not* a developer.
- **Common access path:** the browser inside an RDP session into a Windows Server VM. The UI must therefore be legible at typical RDP resolutions (~1366×768 to 1920×1080), often in a half-screen window, sometimes over a slow link.
- **Frequency of use:** 30 seconds at a time. Open it, run a Quick test on the camera the customer is complaining about, look at the result, compare to last week's baseline, paste the JSON into a support ticket. Close.
- **Adjacency:** the user is constantly switching between this UI and:
  - AXIS Camera Station (dark, professional, technical UI from Axis themselves)
  - The camera's own admin web page (also dark/Axis-branded)
  - Windows Event Viewer / Task Scheduler / PowerShell

This adjacency matters: the tool should feel like it belongs in that workflow. Not gamery, not consumery, not a SaaS analytics dashboard.

## 3. Goals (in priority order)

1. **At a glance, the user can answer "is the link healthy?"** for a registered camera within 2 seconds of opening the page.
2. **Trends matter as much as point measurements.** A throughput chart over time is the headline; today's 920 Mbps means nothing unless the user can see that yesterday it was 200 Mbps.
3. **Filter by camera or look at all cameras at once.** Default view shows everything; clicking a camera card filters the timeline + history table to just that camera. Breadcrumb to clear the filter.
4. **Tagging is first-class.** Every run can be labeled (free-text) and annotated (a longer note). Two runs can be selected and compared side-by-side. This is how the tech communicates with the customer's network team and Axis support.
5. **Look distinct.** axperf should be recognizable. It should not be mistaken for a default Bootstrap or shadcn dashboard, and not for a stock Grafana panel. A future engineer should be able to identify the UI from a screenshot.
6. **Look authoritative without being noisy.** The data is technical. Aesthetic should reinforce trust in the numbers, not perform "I am hi-tech." Calm, considered, instrument-panel — *not* sci-fi HUD.

## 4. Non-goals

- **Not a competitor to Grafana / SolarWinds / ThousandEyes.** Single-purpose: ACS↔camera link diagnostics. Avoid feature-itis.
- **Not a multi-tenant cloud product.** Local-only, single user, the .exe runs on one ACS host.
- **Not mobile-first.** The UI runs in a desktop browser. Responsive down to ~1024 px wide is plenty.
- **No login screen.** The .exe binds to localhost only; the OS provides the auth boundary.
- **Not animation-heavy.** A test takes 30 seconds; no one needs entry transitions on every card.

## 5. Surfaces to design

In order of importance:

### 5.1 Dashboard (`/`)
- Header with the product mark.
- **Top-of-page chart:** a multi-line throughput timeline showing the last N days of `tcp_forward` results, one line per registered camera, with hover tooltips showing the run's tag/notes. Color is the only thing distinguishing cameras here — pick a small palette of distinguishable hues.
- **Camera grid below:** one card per registered camera. Card shows friendly name, IP, model, AXIS OS, last-seen, a small inline sparkline (last ~20 runs), and action buttons (Run Quick / Standard / Thorough · History · Schedules · Remove).
- Toolbar with **Add camera**, **Refresh**, and a global filter input that highlights matching cards.
- Selecting a card by clicking its header **scopes the chart and history table to that camera** and surfaces a "Showing only: <camera>" breadcrumb with a clear-filter chip.

### 5.2 Run History (currently a modal; consider a real route)
- Table of past runs for the filtered scope (single camera or all cameras).
- Columns: timestamp, camera, profile (Quick/Standard/Thorough), tag, summary headline (e.g. "920 Mbps fwd / 940 rev"), exit status, actions (Open · Tag · Compare).
- Row click → run detail.
- **Multi-select (checkboxes) → enables a "Compare 2" button** that opens the compare view.

### 5.3 Run Detail (new route)
- Header: camera, timestamp, profile, tag (editable inline), notes (editable inline).
- Per-leg breakdown: TCP forward, TCP reverse, UDP at bitrate, etc. Each leg is a row showing throughput, retransmits, jitter, loss, with a tiny intra-run time-series chart from iperf3's `intervals` array.
- Raw `iperf3 -J` output viewer at the bottom (collapsed by default, expandable).
- "Export JSON" / "Export Markdown" / "Copy to clipboard" actions.

### 5.4 Compare (new route, two run ids in URL)
- Side-by-side table of two runs.
- Per-leg deltas (e.g., +12 Mbps fwd, −0.3 ms jitter), color-coded against a tolerance.
- Footer: "Tag A: morning baseline · Tag B: after switch swap" — the tags are how the user explains the comparison to themselves and to support.

### 5.5 Add Camera modal
- IP, username, password, friendly name.
- Two checkboxes: "Trust self-signed cert" (default on), "Auto-install / upgrade axperf ACAP" (default on).
- Inline status during the probe ("Reaching 192.0.2.10…", "Found AXIS Q3538-SLVE / aarch64 / OS 12.9.57", "axperf 0.3.1 already running — no install needed").

### 5.6 Schedules modal (per camera)
- Existing schedules for this camera as a small table.
- Add form: profile dropdown, expression dropdown (`@hourly`, `@daily`, `every 30m`, `daily 02:30`, custom).
- Surface `last_error` from the server inline.

### 5.7 Settings (`/settings`)
- Default web port, default UDP bitrate, default profile, default output dir, "Trust all device certs" master toggle, registry path display.
- Modest. One column.

## 6. Functional requirements that affect visuals

- **Tag UI must be fast.** Inline-edit on a run row. No "save" button — blur commits.
- **Compare must surface deltas, not just two numbers.** A negative regression has to be visually unmistakable; a small variance has to look like noise.
- **State pills:** runs go through `idle → arming → running → done | error | aborted`. All five (or six) states need a clear visual treatment. `error` and `aborted` are not the same.
- **iperf3 JSON viewer:** ~70 KB of indented JSON per run. Needs to be navigable, not dumped into a `<pre>`.
- **Empty-state matters.** First-launch ("no cameras registered") is the most important page in the whole app — it should be welcoming and tell the user exactly what to do.

## 7. Technical constraints

- **No build pipeline.** The .exe ships a static `index.html`, a single CSS file, and a single JS file from `wwwroot/`. No webpack, no React, no Tailwind compile step. Plain HTML + CSS + vanilla JS or htmx.
- **JSON API on the same origin** (`/api/devices`, `/api/runs`, `/api/profiles`, `/api/schedules`, `/api/devices/{id}/history`). Fetch-based.
- **Charts:** prefer inline SVG generated from JS over a chart library, OR a single small CDN-able lib (e.g., uPlot, Chart.js, ApexCharts). Whatever you pick, justify why the runtime size is OK.
- **Browser target:** Edge or Chrome on Windows 10/11. Modern CSS (custom properties, container queries, grid) is fine. No need to support IE.

## 8. Aesthetic direction

### Avoid (the generic AI defaults)
- Rounded corners on every card and button (8px everywhere). It looks like every SaaS app.
- Inter / system-ui / Roboto as the only typeface.
- A blue primary button on a near-white or near-black background.
- Card-on-card-on-card flatness with subtle drop shadows.
- "Glassmorphism," "neumorphism," or any heavy frosted/blur effect.
- Cyberpunk neon, gamer-RGB, terminal-green-on-black retro.
- Stock illustration icons of routers, clouds, or graphs holding a magnifying glass.

### Lean toward
- **Instrument-panel calm.** Think professional broadcast routing UIs, scientific data acquisition tools (LabVIEW done well), oscilloscope/network-analyzer screens, the typography of a financial-terminal product. The visual reference is *seriousness*, not *spectacle*.
- **Distinctive type pairing.** Two faces, used purposefully:
  - A monospaced face for numbers, raw JSON, IPs (something with character — JetBrains Mono, Berkeley Mono, IBM Plex Mono, MD IO — *not* Consolas).
  - A grotesque or technical sans for chrome and labels (Söhne, Inter Tight at the *display* end of its stack with very tight tracking, GT America Mono, ABC Diatype). Pick one, use it well.
- **Restrained palette with one earned accent.** A near-black or charcoal base with a *single* signature color used sparingly — for the active state, the running pill, the in-focus thing. The rest of the chrome uses gray and one neutral warm or cool tint. Pick a real color, not "blue 500."
- **Numbers as the visual lead.** Throughput, jitter, loss should be the largest typographic element on a card. Tabular figures. Generous spacing.
- **Density gradients.** Dashboard is dense; modals breathe. Don't over-pad the dashboard cards in the name of "modern UI" — these users want to see four cameras in a viewport, not one.
- **Honest empty states.** No spinner placeholders that fake content. If we have nothing to show, say so.
- **Reactions, not animations.** A pill changing from "arming" to "running" is allowed to ease. Page entries should not.

### Some references the model can think *adjacent* to (don't copy)
- Linear (the issue tracker) for keyboard-first density and restraint.
- Tailscale's admin console for the calm-but-technical tone.
- Bloomberg / financial terminals for tabular figures and information density.
- ANS Forecast / Simon Willison-style personal tools for honest, opinionated single-purpose interfaces.
- Old-school Tufte-influenced dataviz for the timeline (sparklines, small multiples, no 3D, no chartjunk).

The current axperf UI (in `src/server-net/wwwroot/index.html`) is **dark monochrome with a blue accent** — fine but generic. We want to be specifically axperf, not specifically a-dashboard.

## 9. What I want back from this design session

Three deliverables:

1. **A design system spec** as a markdown document:
   - Color tokens (8–12 semantic names, real hex values).
   - Typography stack (one display family, one mono family, with weights and sizes).
   - Spacing scale (base unit + sequence).
   - Border-radius token (single value, possibly `0`).
   - Shadow tokens (probably zero or one).
   - Motion tokens (durations and easings, used sparingly).
   - State color mapping for `idle / arming / running / done / error / aborted`.

2. **High-fidelity mockups** of the seven surfaces in §5, in priority order. Real numbers (use the test-camera examples below). Real names. No lorem ipsum.

3. **Production-ready HTML + CSS + vanilla JS** that I can drop into `src/server-net/wwwroot/` and ship. One `index.html`, one `app.css`, one `app.js`. Charts via inline SVG or one small justified library.

For mockups, please use these real values:

```
Registered cameras:
  - AXIS Q3538-SLVE  (192.0.2.10)  Artpec-8  aarch64  OS 12.9.57
  - AXIS I8116-E     (192.0.2.11)  Artpec-8  aarch64  OS 12.9.57

Most recent runs (Quick profile):
  - 2026-04-29 09:35  Q3538  TCP fwd 920 Mbps · TCP rev 940 Mbps           tag: "morning baseline"
  - 2026-04-29 09:48  Q3538  TCP fwd 923 Mbps · TCP rev 939 Mbps           tag: "after switch reboot"
  - 2026-04-29 09:51  Q3538  TCP fwd 880 Mbps · TCP rev 318 Mbps  err=0    tag: "asymmetric reproduce"
  - 2026-04-28 23:35  Q3538  TCP fwd 872 Mbps · TCP rev 907 Mbps · UDP 8M 0% loss 0.05 ms jitter

Compare:  "morning baseline"  vs  "asymmetric reproduce"
  TCP fwd:  920 Mbps → 880 Mbps  (-40 Mbps,  within tolerance)
  TCP rev:  940 Mbps → 318 Mbps  (-622 Mbps, REGRESSION)
```

## 10. Working agreement with the model

- **Do not fall back to defaults silently.** If a constraint conflicts with another, surface it; ask, don't guess.
- **Do not introduce a feature I didn't ask for.** No "AI insights" panel, no "Anomaly score," no LLM-powered explanation of a test run.
- **Show me the system before the screens.** I'd rather see the design tokens and one annotated card than seven half-baked layouts.
- **Justify every distinctive choice in 1–2 sentences** at the bottom of the deliverable. If you picked Berkeley Mono, say why it's right for this product and audience.
