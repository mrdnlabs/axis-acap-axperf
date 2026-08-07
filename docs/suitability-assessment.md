# ACAP Suitability Assessment (Gate 0)

Following `_ACAP/standards/acap-project-suitability.md` for the proposed
**Axis ACAP Network Performance Testing Tool**.

The proposed application: an ACAP that runs an iperf3-compatible test server (and optionally a small VAPIX-driven controller) on the camera, paired with a Windows mini-app on the ACS server, so that throughput/latency/loss can be measured **between the same two endpoints that exchange the production video stream**.

| # | Question | Outcome | Notes |
|---|----------|---------|-------|
| 1 | Human safety | **GO** | Diagnostic-only. No control of locks, doors, alarms, or evacuation. The door station's *normal* function is unaffected — this app does not run on it during business hours. |
| 2 | Privacy | **GO** | Test traffic is synthetic / uniform pattern data. No video, no audio, no PII. Logs contain only IP addresses, timing, and byte counts. |
| 3 | Mission criticality | **CAUTION** | The test itself can saturate the link if misused. **Mitigation:** default to short (≤30 s) bandwidth-capped tests, surface a hard "stop" button, refuse to run if the camera is currently streaming above a threshold. Document as a diagnostic/utility, not a monitor. |
| 4 | Regulatory / compliance | **GO** | Not in any regulated workflow. Output is operational diagnostics. |
| 5 | Scope (one sentence) | **GO** | "This ACAP runs a network throughput and quality test against a paired Windows tool on the ACS server, on demand, and reports throughput/RTT/jitter/loss." Single purpose. |
| 6 | Axis technology fit | **GO** | Native SDK provides everything needed (BSD sockets, AXParameter, FastCGI/reverse proxy, D-Bus VAPIX). One external library (libiperf3) — proven, MIT-licensed (BSD-style), already cross-compiles for aarch64/armv7hf. Same complexity tier as stream-monitor's civetweb dependency. |

**Overall:** All GO with one resolved CAUTION (test-traffic guardrails). Proceed.

## Mitigations to carry into the build

1. **Bandwidth cap by default.** Test runs cap at e.g. 50 Mbps unless explicitly raised, and at e.g. 30 seconds unless explicitly extended. Fail closed.
2. **Hard stop endpoint.** `POST /local/<app>/api/abort` must kill any running test in <500 ms, regardless of state.
3. **Streaming-aware refusal.** Before starting, query `streamstatus.cgi`. If active streams exceed N, refuse and surface the warning (the user already has a working precedent for this in `stream-monitor`).
4. **Auth-protected start.** The "start test" endpoint is `admin`-only via the reverse proxy. The "read result" endpoint can be `viewer`.
5. **Logging boundary.** Never log credentials. Log peer IP, port, byte counts, RTT — never payload contents.
