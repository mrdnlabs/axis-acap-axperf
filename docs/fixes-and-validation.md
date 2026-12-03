# axperf 0.4.0 fixes and validation

Implementation follow-up to [the 2026-11-16 review](review-2026-11-16.md). The reviewed defects were addressed, and timestamp-based monitoring is available in the [test-kit guide](monitoring-guide.md). This is a diagnostic test build; the underlying customer latency cause is still unknown.

## Review disposition

| Finding | Change |
| --- | --- |
| 1. History path traversal | Registered device ids, trusted-root containment and separator rejection; real endpoint regression checks |
| 2. Direct control listener bypass | IPv4 loopback-only control server and proxy target; abort requires POST plus owning run id |
| 3. Failed tests appear successful | Client exit/JSON/summary, terminal wait, run identity and device outcome validated; stderr retained |
| 4. Unbounded tests / cleanup gaps | Camera watchdog, idle/max duration, client deadline, bounded cleanup, cancellation API and host shutdown propagation |
| 5. Concurrent starts | One camera worker owner and serialized reaping; per-device process lock on Windows; status/result ownership checked |
| 6. HTML injection | Untrusted template values escaped; new monitor uses text nodes; local Host/Origin/session-token guard and security headers |
| 7. Dependency servicing/verification | Supported .NET 10 runtime, iperf 3.22, pinned upstream source commits, fatal archive/executable/DLL hash verification |
| 8. Growing retained objects/history work | Bounded run/job maps, paginated history, compact summary indexes, per-device age/count/byte retention |
| 9. Camera output truncation | Bounded dynamically grown output, excess drained, explicit truncation failure, separate stderr and valid JSON response wrapper |
| 10. Missing failure history | Terminal report persisted for health failure/cancellation, explicit current-run paths for CLI export |
| 11. UDP direction | Camera-to-Windows is the primary production-rate UDP leg; explicit uplink/downlink names and endpoint labels |
| 12. Polling stops early | Poll active run ids to completion using a non-overlapping scheduler; restore active runs after page reload; no full health sweep each tick |
| 13. Installer false success | Expected version and readiness checked, stopped apps started, upload/health errors propagated, cancellation retained |
| 14. Colliding/torn history writes | Unique ids and filenames, atomic replacement, per-device edit lock and corrupt-record isolation |
| 15. Unbounded state-changing capture GET | POST capture jobs, per-device exclusion, transfer/time/byte limits, spool files and streamed browser downloads |
| 16. Profile/scheduling mismatches | Invariant bounded bitrate, bounded aggregate profile budget, custom-profile scheduling, scheduler reconciliation/rollback and documented logon requirement |

Additional fixes include accurate camera listener readiness without consuming an iperf one-off connection, safe ARMING cancellation and shutdown ordering, bounded HTTP response buffering, bootstrap extraction locking/atomic writes, embedded UI assets, range validation, retirement of the unsafe legacy implementation into a maintained-executable launcher, and removal of development placeholders/dead startup code. Static build libraries are no longer shipped inside the ACAP, and package notices include upstream licenses.

## Monitoring behavior

- One-second default warning with explicit timing method and **probe arrival** versus **viewer reported render** scope.
- Precise source/observer clock offset and uncertainty; missing or untrusted timing remains unknown.
- Axis ONVIF timestamps and RTCP mapping, including SSRC/sequence/timestamp handling and monotonic validity windows.
- Optional recovery is disabled by default. Only the independently owned probe can reconnect; sustained evidence, cooldown and hourly budget apply.
- Bounded recent observations, rotating retained logs, resource/RTSP destination collection and evidence ZIP export.
- No implicit camera reboot, shared-recording restart, door action or unsupported control of ACS/phone decoders.

## Validation evidence

- .NET Release build and self-contained publish succeeded with zero build warnings/errors; the tested runtime is .NET / ASP.NET Core **10.0.15**.
- Camera packages build with SDK **12.9.0** for **aarch64** and **armv7hf**. The SDK's expected static glibc and disabled-OpenSSL build notices remain; application code passes its warning-as-error build.
- Console regressions cover warning/hysteresis, uncertainty/invalid timing, recovery cooldown/budget, timestamp parsing and wraparound, clock-offset sign, path traversal and report collision/corruption handling.
- Native worker regressions run under AddressSanitizer/UndefinedBehaviorSanitizer with leak detection: concurrent starts, run ownership, repeated ARMING cancellation, stderr separation, oversized output draining, deadline and shutdown.
- The full real-server simulation checks API guards, repeated Digest/Basic challenge handling, failed iperf classification, health-failure history, ONVIF/RTCP two-second delay detection, default-off recovery, opt-in reconnect and evidence export.
- Headless browser checks cover untrusted camera names rendered literally, scoped metadata, warning display, default-off recovery and desktop/mobile layouts.
- Lab validation: **AXIS Q3538-SLVE / AXIS OS 12.11.77 / aarch64**. ACAP 0.4.0 installed and passed clock, blocked direct control-port, method/ownership, cancellation and JSON-result checks. A **2-second, 1 Mbit/s UDP uplink** completed successfully.
- A one-minute independent RTSP probe received **299 frames**, using Axis RTP timestamp extensions. Twelve five-second observations showed approximately **224–278 ms** source-to-probe age (mean **231 ms**); automatic recovery stayed off and no reconnects occurred. This validates the measurement path, not sensor-to-display age or a customer fault reproduction.

Local validation logs are under ignored `build/review`; the lab monitor's detailed results/evidence are under `build/lab-monitor`. The distributable is `build/axperf-0.4.0-test-kit.zip` with a standalone executable, operator guide, viewer observation helper, notices and SHA-256 sums.

## Remaining field work

ACS Pro is confirmed as at least one affected viewer; other clients and the actual phone/relay paths remain to be identified. Reopening a viewer versus stopping a persistent upstream session still needs controlled comparison. Integrating actual ACS Pro or phone render callbacks, testing real recovery methods, and performing a multi-day affected-device soak remain field-validation work. A one-minute healthy lab run is not a memory-leak soak test.

The current resource collector observes the diagnostic host/process and device metrics available to the ACAP. It does not yet collect ACS-internal queues, remote phone resources or GPU decode queues. The monitor needs the companion process running and does not yet resume sessions across process restarts. The packages remain unsigned test builds; the tool does not relax the camera's unsigned-app policy.

Docker Desktop hit its known stale Windows Unix-socket startup failure during packaging. Its failed runtime socket folders were preserved under dated `.stale-*` names and recreated; builds resumed without resetting Docker data or changing source/device credentials.
