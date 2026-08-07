# Research Plan — Axis ACAP Network Performance Testing Tool

**Date started:** 2026-04-28
**Researcher:** Claude (agentic) for David Nicholl (anthropic@davidnicholl.com)

---

## 1. Problem Statement

A user is troubleshooting an Axis Camera Station (ACS) deployment where:

- **Server:** ACS running in a VM hosted in a data center, geographically distant from the device site.
- **Devices:** An Axis network camera and an Axis network door station, installed at the remote site.
- **Symptoms:** Suspected network connectivity and/or performance issues between the ACS host and the devices.

The user wants a way to **objectively measure** end-to-end network throughput and quality between the two endpoints — beyond a generic `iperf3 -c <ip>` run from any PC on the camera LAN — so the test reflects what the camera (and door station) actually experience when streaming to ACS.

## 2. Goals

Primary:
1. Determine whether to **wrap an existing tool (iPerf3 / jPerf)** or **build a custom mini-app** for the Windows/ACS side and ACAP side.
2. Determine whether the camera-side test should be implemented as:
   - (a) a Native SDK ACAP, or
   - (b) a Docker ACAP that runs `iperf3` as a sidecar, or
   - (c) some combination, or
   - (d) something else entirely (e.g., VAPIX-only test from PC).
3. Identify the **measurements that actually matter** for ACS over a distant link (throughput, RTT, jitter, packet loss, MTU/path-MTU, TCP retransmits, RTSP/RTP-realistic patterns).
4. Identify what the device and ACS already expose that we can use without building anything.

Secondary:
5. Provide a roadmap (phases) that lets the user get **useful diagnostic data quickly** while leaving a path to a more polished tool.
6. Note the constraints from `/mnt/c/_ACAP/standards/` (suitability gate, dev standards, security audit) and how the proposed tool would comply.

## 3. Scope and Non-Goals

**In scope:**
- Architecture options for an on-camera + on-server test pair.
- Practical evaluation of iPerf3 (and the abandoned jPerf GUI) for cross-compilation to aarch64/armv7hf and integration into either a Native ACAP or a container ACAP.
- ACAP platform constraints (networking, firewall, schema v2, signing, container deprecation on OS 12+).
- VAPIX endpoints and ACS features that already produce useful numbers.

**Out of scope (for this research phase):**
- Writing the ACAP and Windows app. This research informs that work, but does not produce the binary.
- Modifying device or ACS configuration on production hardware.
- Long-term performance analytics / dashboards / SaaS — single-purpose utility per the ACAP standards.

## 4. Constraints (from local standards)

- **Suitability gate (`acap-project-suitability.md`)** — must be a single-purpose utility, no PII, not safety-critical, describable in one sentence.
- **Dev standards (`acap-development-standards.md`)** — MIT license, FastCGI or reverse-proxy web UI (no raw HTTP), no hardcoded creds, AXParameter/AXEvent/AXStorage where applicable.
- **AXIS OS firewall** — As of AXIS OS 11.9, the device has a host-based firewall. An ACAP that listens on a custom port may need a firewall rule.
- **Manifest schema v2** — required from AXIS OS 13; apps run as dynamically-created users with a constrained group/D-Bus surface.
- **Container ACAP is end-of-line for new products** — `developer.axis.com` explicitly says new OS 12.x products will not have container support, and Native SDK is the recommended path.

## 5. Test Device

Confirmed live target on the user's LAN:

| Field | Value |
|---|---|
| IP | 192.0.2.10 |
| Model | AXIS Q3538-SLVE Dome Camera |
| SoC | Axis Artpec-8 |
| Architecture | aarch64 |
| AXIS OS | 12.9.57 (build 2026-02-20) |
| Serial | B8A44F661A2F |
| LAN ping | ~2.7 ms |

(Credentials are stored only in an out-of-tree `.env.devices` style file — never committed.)

This is a useful **dev target** for build/deploy iteration. The actual production camera + door station are remote and cannot be touched directly from this workstation.

## 6. Research Approach

Phased, with parallel branches where independent:

| # | Branch | Output |
|---|--------|--------|
| A | Apply ACAP suitability gate to this proposal | Decision: GO / CAUTION / STOP per question |
| B | iPerf3 / jPerf landscape: license, library API, JSON output, cross-compile | Decision: use iperf3 binary, libiperf3, or roll our own |
| C | ACAP networking: socket access, firewall, port binding, schema v2 surface | Concrete list of what an ACAP can/cannot do for this |
| D | Axis Camera Station diagnostics already in the box (Installation Verifier, etc.) | Existing-tooling baseline so we don't rebuild what exists |
| E | What measurements actually matter for ACS-over-WAN | Test catalog (throughput, RTT, jitter, loss, MTU, RTSP-shaped) |
| F | Cross-cut: deployment / observability / security audit fit | A draft architecture per dev standards |

Outputs go into:
- `docs/research_plan.md` — this file
- `docs/findings.md` — running synthesis, organized by topic above
- `docs/sources.md` — every URL and local doc referenced
- `docs/architecture.md` — recommended architecture (filled in once findings stabilize)
- `docs/test-catalog.md` — proposed measurements and what they tell us
- `docs/suitability-assessment.md` — completed Gate-0 table

## 7. Decision Points That Drive Everything Else

1. **Native SDK vs Docker ACAP.** Container deprecation on OS 12+ pushes us toward Native. The Q3538 is on 12.9.57. We should plan for Native SDK and treat container as a fallback only.
2. **Wrap iperf3 vs custom protocol.** iperf3 is the de-facto throughput tool, has a library (`libiperf`) and JSON output, and is the format any future engineer will instantly recognize. Roll-your-own buys nothing for throughput, and would only make sense if we want measurements iperf3 cannot produce (e.g., RTSP-shaped traffic).
3. **Where the server lives.** Running the "server" side on the ACS Windows VM is realistic but the VM may have additional NIC contention. Consider also running the server on the camera end (against a small Windows tool acting as the *client*) and reversing direction — uplink and downlink behave differently on asymmetric ISP links.
4. **Continuous vs on-demand.** A one-shot diagnostic is much simpler than a continuous monitor. Start with on-demand.

## 8. Success Criteria for the Research

The research is "done" when:

- The suitability table is filled in with a clear GO/CAUTION/STOP per question.
- We have a concrete recommendation: Native SDK ACAP wrapping iperf3-server (or alternative), with a justified architecture diagram.
- We have a list of measurements with the rationale for each.
- We can answer the user's literal question: "do we want to use something like iPerf or jPerf as a basis?"

## 9. Open Questions for the User

These are noted here so we don't forget to ask:

1. Does the customer's ACS server VM allow installing arbitrary tools (admin rights, AV exceptions)? If not, the Windows side must be a simple, signed binary.
2. Approximate WAN profile — is the link a dedicated MPLS, a business cable/fiber, an LTE/5G WAN? This shapes which measurements matter most.
3. Is the door station the same model family? Door stations and cameras can have very different networking characteristics under the hood.
4. How distant is "far" — same continent or transoceanic? RTT >100ms changes how meaningful throughput vs latency tests are.
5. Is the user OK installing an unsigned ACAP for the dev cycle, and are they comfortable signing it for the production run?

These do not block initial research, but they will shape the final architecture.
