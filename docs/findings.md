# Findings — Axis ACAP Network Performance Testing Tool

> **Audience:** David (project owner), and any future engineer/agent who picks this up.
> **Prepared:** 2026-04-28 (single-shot research session against Q3538-SLVE on LAN).

This document is the synthesis. The supporting material lives in
`research_plan.md`, `suitability-assessment.md`, `test-catalog.md`,
`architecture.md`, and `sources.md`.

## 1. Direct answer to the user's questions

### "Do we want to use something like iPerf or jPerf as a basis?"

**iPerf3 yes, jPerf no.**

- **jPerf** is a Java GUI shell over the original `iperf2` from ~2008 that has not had meaningful development in well over a decade. Don't build on it. Modern teams don't use it.
- **iperf3** is the right answer:
  - Active project at https://github.com/esnet/iperf, current version 3.21 (2025).
  - Ships a real **C library (`libiperf3`)** with documented manpages, JSON output, and an examples directory specifically intended for embedding. We can link it into a Native ACAP exactly the same way the user's `stream-monitor` project links civetweb.
  - Cross-compiles cleanly to **aarch64** and **armv7hf**, the two architectures the user's devices fall under (the Q3538-SLVE on the desk is aarch64, OS 12.9.57). Pre-built static binaries also exist (`userdocs/iperf3-static`) — useful for v0 / Windows side, where we just shell out to the upstream `iperf3.exe`.
  - License is BSD-3-Clause-flavored (compatible with the project standard MIT).
- **There is no existing iperf3 ACAP** in the AxisCommunications GitHub org or the major community repos — confirmed via search. So this is genuinely new, but the building blocks are all there.

### "What's possible with ACAP for this?"

Plenty. Specifically:
- A Native ACAP can open arbitrary TCP/UDP listening sockets via the standard BSD socket API. No special Axis API is required.
- The host-based firewall introduced in **AXIS OS 11.9** means we should also add a firewall-allow rule when our test port comes up. The firewall config service (`/config/rest/firewall/v1/conf/setRules`) takes a JSON FILTER rule with `port.portType` and `port.portNum` — straightforward.
- The reverse-proxy or FastCGI integration in the manifest gives us a web UI behind Apache for free, including digest auth, TLS termination, and admin/operator/viewer access tiers. This is what the project standards mandate, and the stream-monitor ACAP is a working precedent.
- An ACAP can also call out to internal services via D-Bus (`com.axis.HTTPConf1.VAPIXServiceAccounts1.GetCredentials` for VAPIX-on-loopback). We probably do not need this for `axperf`, since the test itself doesn't need to talk to VAPIX during the test.

### Native SDK or Docker-ACAP / sidecar iperf3 container?

**Native SDK.** Three reasons:

1. **Container ACAP is end-of-line on AXIS OS 12.x.** Axis's own developer docs say new OS 12.x products will not have container support, and the recommended path is Native SDK. Building a tool intended for customer sites on a deprecated track is a poor bet.
2. **Door-station coverage.** The user wants to test a network door station too. Door stations skew older and many simply don't have container support even on the models that nominally do. Native SDK runs on more devices.
3. **Smaller footprint, faster start.** A Native ACAP starts in well under a second and uses tens of MB of RAM. A Docker ACAP needs `dockerd`, an image pull, and a container lifecycle — overkill for a single-purpose throughput test.

The container approach is **not wrong** — it's just unnecessary complexity here, and on a deprecating track.

## 2. Recommended architecture (one-paragraph version)

A small Native ACAP called `axperf` runs on each Axis device under test. It links `libiperf3` statically and exposes a five-endpoint REST API (`/api/health`, `/api/run`, `/api/status`, `/api/abort`, `/api/result`) behind the device's reverse proxy with admin-only start/abort and viewer-readable status. On `/api/run` the ACAP starts an iperf3-protocol server on a configured port (default 5201), accepts one client, runs one test, and exits the server. On the ACS server VM, a single self-contained Windows console app `axperf-server.exe` drives the test by calling the ACAP's API, then connecting to the iperf3 port for the actual measurements, and merging the camera-side and Windows-side numbers (perf counters, RTT, throughput, loss, jitter, PMTU) into one JSON report and a one-page Markdown summary. See `architecture.md` for the diagram and component-level detail.

## 3. What's already in the box that we should not rebuild

- **AXIS Installation Verifier** (embedded in ACS 5.02+ and ACS Pro): runs ~20 minutes of normal/low-light/stress tests, measures lost video frames, storage buffer, received rate, server CPU/RAM, and produces a PDF report. **Use this first.** It tests the actual production config end-to-end and many issues will surface there before we need a custom tool.
- **`/axis-cgi/debug/debug.tgz?cmd=pcapdump=60`** — built-in 60-second packet capture endpoint. Use this for the "live fire" reference described in the test catalog. No new code needed on the camera side to capture.
- **`streamstatus.cgi`** — the user already pulls active-stream data with this in stream-monitor; reuse the same client to refuse runs while the camera is streaming.
- **Server reports** — `http://<device>/axis-cgi/debug/debug.tgz` (without the pcap arg) — useful to attach to support tickets alongside the `axperf` JSON.

## 4. What `axperf` adds on top

- An **on-demand, point-to-point** test that runs at the customer site between the *exact* two endpoints involved in the production stream — the ACS VM and the specific camera. Installation Verifier gets close, but if a customer hasn't fully configured ACS yet (or if the issue is deeper than ACS can see), `axperf` runs against just the link.
- **Direction-aware** measurements. Asymmetric WAN links are common and IV doesn't make uplink/downlink obvious.
- **UDP loss and jitter** at the camera's actual configured bitrate, which is what RTP-over-UDP will experience.
- **PMTU** detection — silently the most common cause of "stream looks fine then breaks" issues on WAN links and not surfaced by IV.
- A single JSON report file the user can attach to a support ticket without screenshots.

## 5. Risks and CAUTIONs to carry into the build

| Risk | Mitigation |
|------|------------|
| A test run can saturate the customer's link mid-business-day | Default 30 s, default cap 50 Mbps, refuse if streams above N are active, hard-stop endpoint |
| Opening a custom listening port weakens the device's posture | Add firewall rule only while a test is running, remove on completion or ACAP stop |
| Schema v2 will be enforced from AXIS OS 13 | Author manifest carefully now; verify when first OS-13 device is on the bench |
| ACS VM admin policy may block adding executables | Distribute as a single signed `.exe` + `iperf3.exe`, no installer; provide the SHA256 |
| Customers may rerun the test against unintended targets | Bake the camera serial number into the ACAP manifest at install (or via parameter) and refuse if peer doesn't match an allowed pattern |

## 6. Phased roadmap

A pragmatic order — each phase is independently useful so the user can stop early if the diagnosis falls out of an earlier phase.

| Phase | Output | Time estimate (rough) |
|-------|--------|------------------------|
| 0 | Run AXIS Installation Verifier from the existing ACS server. Pull `pcapdump` from the camera. **Most reports get diagnosed here.** | 1 hour |
| 1 | Manual iperf3 run from a laptop on the camera LAN to the ACS VM, in both directions. Compares against IV's "Received rate" finding. | 1 hour |
| 2 | v0 of `axperf-server.exe`: a Go/.NET console tool that just shells `iperf3.exe`, formats results to JSON, samples Windows perf counters. *Camera-side is still the upstream binary, dropped on by hand.* | 1–2 days |
| 3 | v0 of the `axperf` Native ACAP wrapping `libiperf3` with the five-endpoint REST API. Built per stream-monitor pattern, deployed to the Q3538 on the desk first. | 3–5 days |
| 4 | armv7hf build for older devices and the door station (if applicable). Add PMTU probe and on-camera pcapdump trigger from the Windows tool. | 1–2 days |
| 5 | Sign the ACAP, sign the `.exe`, run the security audit checklist (`acap-security-audit.md`), produce the README + screenshots, and tag v1.0.0. | 1 day |

Phase 0 + 1 should be **done before any code is written** — they will likely surface the actual problem and let the implementation be informed by what was actually wrong.

## 7. Open questions for the user (carried over from research_plan.md)

These do not block phase 0/1 but should be answered before phase 2:

1. ACS server VM — admin rights to install tools? AV exceptions OK?
2. Approximate WAN profile — MPLS / business cable / LTE / starlink? RTT range?
3. Door-station model — does it support ACAP at all? aarch64 or armv7hf?
4. Geographic distance — same continent or transcontinental (RTT > 100 ms)?
5. Comfortable installing unsigned ACAPs during dev? Will you sign them for the production site?

## 8. References

See `sources.md`. Notable concrete pointers:

- `_ACAP/standards/acap-development-standards.md` — the project conventions to follow.
- `_ACAP/stream-monitor/Dockerfile` — the canonical pattern for cross-compiling a third-party C library inside the SDK image. Mirror it for libiperf3.
- `https://github.com/esnet/iperf` — upstream iperf3 source, libiperf API, examples.
- `https://github.com/userdocs/iperf3-static` — pre-built aarch64/armv7/Windows static binaries (useful for v0).
- `https://developer.axis.com/vapix/device-configuration/firewall-configuration-api/` — firewall rule API.
- `https://help.axis.com/en-us/troubleshooting-streaming` — the `pcapdump` debug endpoint.
- `https://help.axis.com/en-us/axis-camera-station-integrator-guide` — AXIS Installation Verifier — start here at runtime, not a thing to rebuild.
