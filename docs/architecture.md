# Original Architecture Plan

> Historical design. The current implementation uses an on-demand iperf executable, a loopback-only JSON API, and a .NET 10 companion with an independent RTSP timestamp probe. See [README](../README.md) and [the monitoring guide](monitoring-guide.md).

## TL;DR

- **Camera side:** A Native SDK ACAP (`axperf`) that links **`libiperf3`** as a static library and runs an iperf3-protocol-compatible server on a configurable port (default 5201). Configuration and result viewing are done via a tiny FastCGI / reverse-proxy web UI behind Apache (so we inherit device auth + TLS).
- **Server side:** A small **Windows console app** (`axperf-server.exe`) — single .exe, no installer, written in either Go or .NET self-contained — that drives the test by talking to the ACAP's REST endpoint and to its iperf3 server. It also reads built-in Windows perf counters during the test.
- **Glue:** The Windows tool POSTs `/local/axperf/api/run` with test parameters, then connects to the camera's iperf3 port. Both sides emit JSON. The Windows tool merges them into one report.
- **Where iperf3 fits:** Yes, use it. Use the **library**, not the binary, for the camera side. Use the **standard `iperf3.exe`** in-process for the Windows side (or, for v0, just shell out to the upstream Windows binary).

## Why not just run iperf3 binaries on both sides?

- **iperf3 binary on a camera is not enough.** We can't ship a raw binary that listens on an arbitrary port without any UI, auth, lifecycle management, or status reporting. That violates the development standards (no raw HTTP, FastCGI/reverse-proxy preferred, observable status).
- **The user wants this to be easy to deploy.** "Install one ACAP, run one .exe, get a report" is a much better experience than "ssh into the camera, scp iperf3, run iperf3 -s, hope nothing kills it." The wrapper is small and pays for itself in usability.

## Why Native SDK and not Docker ACAP?

- Axis explicitly says container ACAP is **not the recommended path** for new development on AXIS OS 12+ and **will not be supported on new products**. Building on a deprecated path is a poor choice for a tool that's intended to be used on customer sites for the foreseeable future.
- Native SDK starts faster, uses less RAM, and runs on every container-incompatible Axis device too (door stations, older models), which matters because the user wants to run the tool on a network door station.
- Native SDK lets us inherit the device's reverse-proxy auth, which gets us TLS and access control for free.
- The `stream-monitor` precedent in this same workspace already proves the Native + 3rd-party-static-lib pattern works well.

## Why one ACAP and one Windows binary, not two ACAPs?

- The "server" needs Windows perf counters and to live where ACS lives — that's the whole point.
- Making the Windows side an ACAP would require the camera to control the ACS host, which is the opposite of what we want.

## High-level component diagram

```
+-------------------------------------+        +-----------------------------+
|  ACS Server (Windows VM, far away)  |        |  Axis camera / door station |
|                                     |        |                             |
|  axperf-server.exe                  |        |  axperf ACAP (Native SDK)   |
|  - signed (or just notarized) .exe  |        |   ├─ main process           |
|  - argparse, runs a sequence        |   ┌────┼─→ iperf3-compatible server  |
|  - shells iperf3 client (or uses    |   │    │     (libiperf3 -- TCP/UDP) |
|    libiperf via Go bindings)        |   │    │                             |
|  - reads Windows perf counters      |   │    │   ├─ FastCGI handler        |
|  - writes <hostname>-<utc>.json /   │  │    │     /api/health  /api/run   |
|    .md report                      │   │    │     /api/status /api/abort  |
|                                    │   │    │                             |
|  +-- HTTPS (digest auth) -------------+   │    │   ├─ Apache reverse proxy   |
|  +-- TCP/UDP iperf3 protocol ----------+   │    │     (auth + TLS terminate) |
|                                            │    │                             |
+--------------------------------------------+    +-----------------------------+
                                          ▲
            (one ACAP install per camera and per door station)
```

## Camera-side ACAP details

- **Language:** C, like the stream-monitor project. Keep the build identical.
- **Major libraries:**
  - `libiperf3` — pulled from `https://github.com/esnet/iperf` and built static inside the Dockerfile, identical pattern to stream-monitor's civetweb step.
  - `libcivetweb` — only if we want a request-handling web layer beyond what FastCGI gives us. Probably not needed; FastCGI is simpler here.
  - The SDK already provides curl, openssl, glib, axparameter, axevent.
- **Manifest highlights:**
  - `runMode: "respawn"` so a crash mid-test doesn't leave the device in a broken state.
  - `httpConfig` entry per FastCGI endpoint (`/api/health`, `/api/run`, `/api/status`, `/api/abort`, `/api/result`) — `viewer` access for read endpoints, `admin` for `/api/run` and `/api/abort`.
  - Reverse-proxy entry for the static UI assets (`html/index.html`).
  - Schema version compatible with both AXIS OS 12.x and AXIS OS 13 (need to verify v2 fields when porting).
- **Listening on the iperf3 port:**
  - Default 5201/tcp + 5201/udp. Configurable via `axparameter`.
  - On AXIS OS 11.9+, request a transient firewall rule via `firewall.v1.conf.setRules` (FILTER, ACCEPT, port 5201, both TCP and UDP). Tear it down when the test finishes / app stops.
- **Lifecycle:**
  - Startup: load config, register parameters, expose endpoints, but **do not** start an iperf3 server until requested. This avoids leaving an open testing port whenever the ACAP is installed.
  - On `/api/run`: start a `libiperf3` server, listen, accept one client, run one test, close the listener. Single-client.
  - On `/api/abort` or timeout: tear it down hard.
- **Observability per dev-standards:**
  - Structured logs: `[axperf] state=running peer=<ip> proto=tcp dur=20 bytes=...`
  - `/api/status` always reports the current state (`idle`, `arming`, `running`, `done`, `error`) and last-result summary.

## Server-side Windows tool details

- **Language preference (in order):**
  1. **Go** — single self-contained .exe, easy to embed iperf3 client (cgo to `libiperf3` is messy though), can use Go iperf3 client implementations or just shell out.
  2. **.NET 8 self-contained** — also a single .exe. Cleaner Windows perf-counter access via `System.Diagnostics.PerformanceCounter`.
  3. (Skip) Python — installer pain, AV concerns on customer VMs.
- **What it actually does in v0:**
  1. Pings the camera's `/local/axperf/api/health`.
  2. POSTs `/api/run` with the test plan.
  3. Polls `/api/status` until `state=running`.
  4. Shells `iperf3.exe -c <camera-ip> -p 5201 -J ...` for each leg.
  5. While running, samples `Process(<acs-service>)\% Processor Time` and `Network Interface\Bytes Total/sec`.
  6. POSTs `/api/result` to retrieve the camera-side counters (process CPU, mem).
  7. Merges everything into one JSON + a Markdown summary.
- **Distribution:** A signed (or at least notarized) zip with `axperf-server.exe`, `iperf3.exe` (from the upstream static-build project), and a `README.txt`. No installer.

## Optional: door-station coverage

The user mentioned an Axis network door station. Door stations vary widely in
SoC and ACAP support — particularly older I-series intercoms may not have
ACAP at all. Two acceptable answers:

1. If the door station supports ACAP and is aarch64/armv7hf, ship the same `axperf` ACAP. The user can run the same test with the door station as the camera-side endpoint.
2. If the door station does not support ACAP, the same Windows tool can do **half** the test against the door station — a TCP/UDP iperf-style probe that the door station does *not* respond to actively, but ICMP RTT, traceroute, and PMTU still work. Document this as a known limitation.

## What this design deliberately does not do

- Continuous monitoring / dashboards / time-series storage. That's a separate product.
- Multi-tenant / multi-customer / cloud reporting. Single customer, single-shot diagnostic.
- Modifying device or ACS configuration. Read-only and run-on-demand.
- Trying to replace AXIS Installation Verifier. The IV runs against actual configured devices and produces a different kind of report. Use both — IV for "is the system as configured working?", `axperf` for "what is the path *itself* capable of?"
