# axperf

> Network testing and timestamp-based latency monitoring between Axis devices and a Windows diagnostics host.

**0.5.0 (server):** per-frame stall/burst detection with "lasting delay" interpretation, production-matching probes (device stream profile, audio), a **Screen** method that measures the displayed-frame age of a real viewer such as ACS Pro by reading the device's time overlay off the screen, passive tracking of ACS's own connections to the device (reconnects; extended TCP statistics when elevated), an NTP-based clock fallback when the ACAP is not installed, and stream-list change events. The camera ACAP is unchanged (0.4.0).

**0.4.0 test kit:** hardened test lifecycle, bounded history, one-second image-age warnings, and optional recovery of axperf-owned probe sessions. Start with the [monitoring guide](docs/monitoring-guide.md), [validation results](docs/fixes-and-validation.md), and [latency investigation plan](docs/latency-investigation.md). Existing ACS Pro/phone display latency requires viewer instrumentation; the independent RTSP probe measures arrival age.

`axperf` is a paired tool:

- **Camera-side ACAP** (`src/acap/`) — a single-purpose Native ACAP that bundles `iperf3` and exposes a tiny REST API. The camera UI is read-only status; all tests are driven from the server tool.
- **Server-side companion** (`src/server-net/`) — a single .NET 10 self-contained `axperf-server.exe` (~50 MB) that runs on the AXIS Camera Station Windows VM. It hosts a local web UI, registers cameras, auto-installs the ACAP, runs preset or custom test profiles, keeps run history, schedules recurring runs, and lets you compare any two runs side-by-side.

The point: **measure the network between the two endpoints that actually exchange the production stream**, not between any laptop and any server.

## Status

- **0.4.0 test build**, validated on Q3538-SLVE / AXIS OS 12.11.77. Earlier 0.3.x builds were also used on P3748-PLVE. See the validation notes for the exact scope.
- **Tested end-to-end**:
  - Live install via the web UI's Add Camera modal, including step-by-step progress (handles the camera's ~28 s async install on older firmware)
  - Live install on a fresh-uninstall path with the camera quirks worked around (multipart name quoting, silent-failure retry, post-upload `applications/list.cgi` polling before start)
  - Quick / Standard / Thorough runs producing a JSON+Markdown report per run, using the `axperf-report/1` shape with additional run ids and diagnostics
  - Tag + notes inline-editable on the run-detail page with `<datalist>`-backed suggestions
  - Compare 2 view: pick two runs from the history table → side-by-side per-leg deltas with regression/improvement coloring
  - Schedules CRUD via the camera's `···` menu → live Windows Task Scheduler entries
  - CLI mode (`axperf-server.exe --camera ... --profile ...`) preserved for scripting
- **Not yet** (see *Open work* below): live PMTU probe leg, integrations into existing ACS/phone renderers, bidirectional camera-initiated tests.

## Architecture

```
+-------------------------------------+         +-----------------------------+
|  ACS Server (Windows VM)            |  HTTPS  |  Axis device (camera /      |
|                                     |  digest |  door station)              |
|  axperf-server.exe                  | ──────► |  axperf ACAP                |
|   ├─ web UI (localhost:5202)        |         |   ├─ civetweb on :8083      |
|   │  · Dashboard (timeline + cards) |         |   │  (behind Apache reverse |
|   │  · Run detail (tag/notes/JSON)  |         |   │   proxy + admin auth)   |
|   │  · Compare 2 (delta tables)     |  iperf3 |   ├─ /api/{health,version,  |
|   │  · Settings (defaults, profiles)│  TCP/UDP│   │   run,status,abort,     |
|   │  · Schedules modal (per camera) ├ ──────► |   │   result}               |
|   ├─ Device registry (DPAPI creds)  |         |   └─ spawns bin/iperf3 -s   |
|   ├─ ProfileResolver (built-in+cust)|         |      --one-off when /run    |
|   ├─ Iperf3Runner ─ embedded iperf3 |         |      is called               |
|   ├─ RunHistoryStore (per-device)   |         |                             |
|   ├─ TaskSchedulerService           |         |                             |
|   ├─ InstallJobTracker (live progress)        |                             |
|   └─ CLI: --camera / --profile / --run-saved  |                             |
+─ %APPDATA%\axperf\* ─────────────────────────────────────────────────────────+
   devices.json     - registered cameras (passwords DPAPI-encrypted)
   schedules.json   - saved schedules (mirror in Windows Task Scheduler)
   profiles.json    - user-defined custom test plans
   settings.json    - app-wide defaults (port, bitrate, profile, output dir, trust certs)
   history\<id>\*   - per-run JSON + Markdown reports
```

See `docs/architecture.md` for the original design and `docs/findings.md` for the rationale.

## Quick start

### 1. Build everything

```bash
.\scripts\build.ps1       # Windows: both .eaps, self-contained .exe and test-kit ZIP
# WSL: ./scripts/build-server.sh
```

Outputs:
- `build/axperf_*_aarch64.eap` (1.1 MB) — for Q3538, I8116, etc.
- `build/axperf_*_armv7hf.eap` (1.0 MB) — for older Artpec-7 devices
- `build/server-net/axperf-server.exe` (~50 MB)

Both .eaps are embedded into the .exe; you don't have to ship them separately.

### 2. Run the server tool

On the AXIS Camera Station Windows VM, double-click `axperf-server.exe`. The web UI opens in your browser at `http://localhost:5202`.

If the browser doesn't open, navigate there manually. Add `--no-browser` to suppress the auto-open. Add `--port <n>` to change the listen port.

### 3. Register a camera

Click **+ Add camera** → fill in IP, username (defaults to `root`), password, optional friendly name. Two checkboxes: trust self-signed cert (default on) and auto-install/upgrade axperf ACAP (default on). Submit and watch the live progress log:

```
▸ Reaching 192.0.2.10…
✓ Found AXIS Q3538-SLVE · aarch64 · OS 12.9.57
✓ Picking .eap for arch 'aarch64'…
✓ Bundled .eap: axperf_aarch64.eap
✓ Listing installed ACAPs on device…
✓ axperf not present — uploading .eap (1078 KB)…
✓ Upload accepted; waiting for camera to register axperf (up to 60 s)…
✓ axperf registered (Status=Stopped)
✓ Starting axperf…
✓ Verifying ACAP responds to /api/version (up to 30 s)…
✓ Installed axperf 0.4.0 — healthy
```

Credential is DPAPI-encrypted at `%APPDATA%\axperf\devices.json`.

### 4. Run a test

Click **Quick** / **Standard** / **Thorough** on a card. The pill on the card flips to `RUNNING` immediately; the run-strip animates at the top. ~30 s later (Quick) the card refreshes with the new throughput numbers.

If you've changed the **default profile** in Settings, the matching button on each card is highlighted with the Lumen accent fill — that's your "preferred test."

### 5. Tag, then compare

On any run row in the history table, click the checkbox in the leftmost column. Pick two runs (max 2 — oldest gets evicted on overflow). The Compare bar slides up; click **Compare 2 →** for a side-by-side per-leg delta view colored by tolerance (default ±5% on bandwidth, with explicit thresholds on retransmits / jitter / loss).

Tags are inline-editable on the run-detail page. The tag input is type-ahead-completed by your existing tags + a small default set (`morning baseline`, `after fix`, `before fix`, `after switch swap`, `after reboot`, `capacity sweep`).

### 6. Schedule recurring tests

On a card, click **`···`** → **Schedules…**. Add a profile + an expression. Supported expressions:

| Expression | Meaning |
|---|---|
| `@hourly` | every hour at :00 |
| `@daily`  | every day at 03:00 |
| `@weekly` | Mondays at 03:00 |
| `every 5m` / `every 30m` / `every 6h` | as it says on the tin |
| `daily 02:30` | specific daily time |

The tool writes a Task Scheduler entry under the user's profile. Each scheduled fire invokes `axperf-server.exe --run-saved <id>`, loads device + profile, runs, writes a history record. **Works even with the .exe not running** — Task Scheduler does the firing.

### 7. Custom test plans

In **Settings → Test profiles**, click **+ New custom profile**. Define an id, name, description, and one or more legs. Each leg is one `iperf3` invocation:

| field | meaning |
|---|---|
| name | shows up in reports / sparklines (e.g. `tcp_uplink_burst`) |
| kind | TCP or UDP |
| duration_s | 1–600 |
| parallel | 1–16 (`-P` to iperf3) |
| reverse | client receives instead of sends (`-R`) |
| bitrate | UDP only; e.g. `20M`, `100M` |

Saved profiles appear in the Schedules dropdown and accept `axperf-server.exe --camera ... --profile <your-id>` from the CLI. They're stored at `%APPDATA%\axperf\profiles.json`.

### 8. Settings

The Settings page (top-right link) holds app-wide defaults:

- **Default iperf3 port** (5201) — used by every triggered run.
- **Default UDP bitrate** (`8M`) — every UDP leg in a built-in profile picks this up.
- **Default profile** — highlighted as the primary action button on each camera card.
- **Default output directory** — used by CLI mode when `--out` is omitted.
- **Trust self-signed certificates by default** — the Add Camera dialog seeds from this.
- **Paths** — read-only display of registry, history, and bundled-binaries directories.

### 9. CLI mode (legacy / scripting)

Same .exe, no UI:

```cmd
axperf-server.exe --camera 192.0.2.10 --password pass --profile quick --out C:\reports
```

Output JSON/Markdown files use the v0 `axperf-report/1` schema for compatibility with anything that consumed the original PowerShell tool. Custom profile ids are accepted in `--profile` too.

## Camera-side details

The ACAP exposes eight endpoints under `https://<device>/local/axperf/api/` (admin auth via the manifest's `reverseProxy`):

| Method | Path | Purpose |
|---|---|---|
| GET | /health | Liveness, version, uptime |
| GET | /version | Capabilities, iperf3 path/availability |
| POST | /run | `{port, duration_s}` → 202 with `run_id`, or 409 busy |
| GET | /status | Current state (`idle`/`arming`/`running`/`done`/`error`/`aborted`) |
| POST | /abort | `{run_id}`: cancel only the owning in-flight run |
| GET | /clock | Precise UTC and monotonic clocks for calibration |
| GET | /metrics | Clock, available memory, load and own-process resource samples |
| GET | /result | Last result, with the iperf3 -J output as nested JSON |

The web page at `https://<device>/local/axperf/` is a read-only status view — no start/abort buttons. All tests are initiated from the server tool.

## Repository layout

```
.
├── README.md                    — this file
├── LICENSE                      — MIT
├── docs/                        — research, architecture, design brief, handoffs
│   ├── findings.md              ← start here for the story
│   ├── architecture.md
│   ├── ui-redesign-brief.md     ← the brief used to commission the Lumen design
│   └── …
├── scripts/
│   ├── build.sh                 — single-arch .eap build
│   ├── build-server.sh          — full build: both arches + .NET .exe
│   ├── deploy.sh                — VAPIX upload to one device (legacy / debugging)
│   ├── smoke.sh                 — curl /api/* against device
│   ├── e2e.sh                   — three-leg test from Linux/WSL (mirrors the .NET runner)
│   └── fetch-iperf3-windows.sh  — download iperf3.exe + cygwin1.dll
├── src/
│   ├── acap/                    — camera-side Native ACAP
│   │   ├── Dockerfile
│   │   └── app/{axperf.c, iperf_runner.c, manifest.json, html/index.html}
│   ├── server/                  — legacy PowerShell companion (kept as fallback)
│   │   └── axperf-server.ps1
│   └── server-net/              — v1 .NET 10 self-contained companion
│       ├── Axperf.Server.csproj
│       ├── Program.cs
│       ├── Acap/                — AcapInstaller (probe → upload-poll-start-verify)
│       ├── Devices/             — DeviceRegistry + DPAPI
│       ├── Vapix/               — HttpClient with quoted multipart, digest auth
│       ├── Iperf/               — Iperf3Runner, IperfReport
│       ├── Profiles/            — built-ins + CustomProfilesStore + ProfileResolver
│       ├── History/             — RunRecord, RunHistoryStore
│       ├── Scheduling/          — TaskSchedulerService
│       ├── Settings/            — AppSettings + SettingsStore
│       ├── Web/                 — Minimal API + tracker types
│       ├── Cli/                 — CLI entry + scheduled-run dispatcher
│       ├── wwwroot/             — index.html / app.css / app.js (Lumen design)
│       └── Resources/           — embedded iperf3.exe + cygwin1.dll + .eaps
└── .env.devices                 — gitignored; DEPLOY_TARGET/USER/PASS for scripts
```

## Distribution

The .exe is fully self-contained: copy it to any 64-bit Windows machine and run it. No .NET install required.

What does NOT carry over (intentionally):

- **DPAPI-encrypted credentials** are scoped to `(Windows user × machine)`. Re-add cameras on each machine. Plaintext passwords are never on disk.
- **Scheduled task paths** bake the .exe's absolute path at task-create time. Pick a stable location (e.g. `C:\Program Files\axperf\axperf-server.exe`) before creating schedules.
- **Custom profiles**, **history**, **settings** all live under `%APPDATA%\axperf\` per Windows user.

## Limitations / known gotchas

- **Camera-side reverse proxy currently requires admin auth for all endpoints.** Future tier-split: viewer for `/health` + `/status`, admin for `/run` + `/abort`.
- **Run all** launches concurrent network tests, up to 16 active jobs with one per device. They compete for shared link capacity; use them as explicit load tests, not background monitoring.
- **Bidirectional camera-initiated tests** are explicitly out of scope. The camera-side button was deliberately removed; all tests originate from the server companion.
- **First upload after an uninstall** sometimes flakes silently on AXIS OS 12.1; the installer retries automatically. Verified on AXIS OS 12.1.65.
- **`cygwin1.dll`** (used by the embedded Cygwin-built iperf3.exe) sometimes trips Defender heuristics. Bootstrap extracts to a stable path (`%LOCALAPPDATA%\axperf\bin\`) so a one-time exclusion fixes it for good.

## Open work

In rough priority order:

- **Camera-side send queue in the ACAP** — sample `/proc/net/tcp` `tx_queue`/retransmits per RTSP/443 peer in `/metrics` (if readable from the sandbox): the device-side view of a stalled receiver. Needs a Docker build to validate.
- **Through-server fresh-session probe** — open a new stream *via the ACS server* (mobile/web streaming endpoints) and timestamp it, to tell per-session delay from delay held at the server ingest.
- **Same-profile join experiment** — vary the keyframe interval (`videokeyframeinterval`) and check whether the ~0.9 s join hiccup scales with it.
- **Monitoring as a Windows service** — survive logoff; the Screen method must still run in the viewer's interactive session.

- **Wire `default_profile_id` into the dashboard's "Run all" button**, so a hypothetical "test all my cameras" action uses the right profile.
- **Viewer integrations** — associate source timestamps with the actual frame rendered in ACS Pro and supported phone clients.
- **PMTU probe leg** — detect path-MTU black-holes (a common cause of mid-stream failures on WAN links).
- **Longer field validation** — compare persistent customer streams against fresh probes and validate recovery methods independently.
- **Per-device cert-trust override UI** — currently only settable on Add Camera; no edit affordance afterward.
- **Multi-language label support** — the design system tolerates it but no strings are externalized yet.
- **Signed ACAP packaging** so customers can install without flipping `AllowUnsigned` on each device.
- **Tier-split reverse proxy** on the camera (viewer vs admin endpoints).
- **Run-detail PATCH a tag from the history table** without opening the detail page.

## License

MIT — see [LICENSE](LICENSE). Bundled third-party components and their licenses are listed in [LICENSE](LICENSE).
