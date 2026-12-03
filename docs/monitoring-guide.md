# axperf 0.4.0 — latency investigation test kit

This is a diagnostic test package for evaluating growing video delay. It includes the hardened network tester and a timestamp-based latency monitor. It is a foundation for a future customer fix kit, not a verified fix for ACS Pro or a phone client.

## Start

1. Extract the kit to a stable local folder on the Windows ACS server or test PC. Run `axperf-server.exe`. The UI opens at `http://localhost:5202`. The executable contains its UI, both camera ACAP packages, and the Windows iperf client; no .NET installation is required to run it.
2. Add a lab device with **auto-install** enabled, or select **Reinstall ACAP** for an existing device. The precise clock and safe run-ownership protocol require camera ACAP **0.4.0**. Packages remain unsigned; installations must follow the device's existing unsigned-app policy. The tool does not change that security policy.
3. In **Latency monitor**, select the device and a timing method. The warning threshold defaults to **1 second**, and automatic recovery defaults to **off**.
4. Start the monitor, reproduce the issue, use **Mark incident** to note what ACS Pro or the phone is showing, and select **Export evidence**. Stop the monitor when finished. No video or stored camera password is included in its evidence ZIP; device addresses, stream destinations, incident notes and timing/resource observations are included. Leave credentials out of incident notes.

Keep the companion running for monitoring. Sessions do not resume after closing/restarting it. The existing scheduled throughput tests run as the configured Windows interactive user and require that user to remain logged on. Monitoring is not yet installed as a Windows service; RDP disconnect and Windows logoff are different events.

## Methods to compare

| Method | Measurement | Limits |
| --- | --- | --- |
| Axis timestamp, then RTCP | Timestamp in ONVIF RTP extension, with RTCP fallback | Independent source-to-probe arrival age; no decoder/render measurement |
| Axis / ONVIF timestamp | Require source timestamps in the Axis RTP extension | Unsupported/absent timing is unknown, never zero |
| RTCP clock mapping | Map RTP media time through a recent same-SSRC Sender Report | Depends on the sender's timing semantics; not guaranteed sensor-exposure age |
| Instrumented viewer reports | Capture and render times associated with the frame displayed by a cooperating client | Requires a real renderer integration. The included `viewer-sample.ps1` submits observations; it cannot extract them from ACS Pro |

The probe creates **one additional RTSP/TCP video subscription**, default H.264 at 640×360 / 5 FPS with audio disabled. Match the customer stream's codec/settings where possible while keeping load acceptable. A fresh low-resolution probe can look current while an existing high-resolution ACS or SIP session is delayed; its green status does not clear that session. RTSPS can be selected where supported (default port 322); otherwise RTSP uses port 554.

Probe timing compares source timestamps with a precise authenticated camera clock sample, using half the request round-trip as timing uncertainty. Offset is **camera clock minus observer clock**. Measurements are unknown when that uncertainty exceeds 250 ms, timestamps are absent, or clocks jump. Unknown timing does not enable automatic recovery. Validate timing semantics against a physical clock/counter in view before treating it as full capture-to-display latency.

## Warning and optional recovery

- A valid measured age above the configured threshold shows **WARNING**.
- Automatic action requires the lower uncertainty bound to remain above the threshold for at least five seconds and three observations.
- When **Automatic probe reconnect** is enabled, axperf can reconnect only its own probe. There is a 60-second minimum cooldown and a three-attempt hourly budget. The first monitor configuration always defaults to off.
- **Reconnect probe** lets you run the same experiment manually.
- Reconnection starts a new timing segment; freshness must be measured again. A stable age below half the threshold clears an existing warning after ten seconds when the session remains continuous.
- Missing frames/samples show **STALLED**; connection or authentication errors show **ERROR**. A disconnected probe waits for a manual reconnect. Automatic stale-age recovery is not a general device reboot or an unlimited connection retry loop.
- Viewer-report sessions have no recovery control because the tool does not own the viewer. This build does not flush ACS Pro or phone decoders, restart a shared recording stream, reboot a device, or control a door lock.

## Evidence and limits

Each monitor retains up to 300 recent observations and 100 events in memory. Observation logs rotate at approximately 4 MiB and are retained for seven days / approximately 250 MiB across sessions, whichever limit is reached first. Exports are snapshots of available retained data. Monitor logs persist when the executable closes; the test UI lists sessions from the current process. Collect the ZIP before closing for the easiest export.

The current collector records camera available memory/load, axperf ACAP RSS/FDs where permitted, the companion's Windows private memory/handles, clock estimates, and RTSP stream destinations where the Stream status API is supported. It does not yet measure ACS Pro's internal decode queues, phone resource usage, or GPU decode load. Use the Windows and ACS diagnostics appropriate to the actual affected viewer alongside this evidence.

Throughput reports are retained for 30 days, up to 1,000 reports / 128 MiB per device, with bounded listing and summary indexes. The dashboard initially shows the newest 200 matching reports; API callers can use `limit` (maximum 500) and `offset`. Active runs can be aborted. Packet captures are explicit POST jobs, at most two simultaneous jobs and one per device, maximum 60 seconds / 512 MiB with a ten-minute transfer deadline. Packet-capture downloads stream from a local spool file rather than buffering the whole archive in the browser.

State-changing local API requests require `X-Axperf-Token` from `GET /api/session`, with local Host/Origin restrictions. The web UI handles this automatically. Camera control uses the device's authenticated reverse proxy; the internal control listener is loopback-only. The iperf data port is a separate temporary unauthenticated listener: run load tests only on the intended lab/customer path.

## ACS Pro field experiment

Record the device model/AXIS OS, ACS Pro version, viewer app/version/location, recording state and actual media path. Phone video might use ACS, a separate SIP session, or another relay. Establish which streams stay active when one viewer closes. The current Stream status inventory covers RTSP and cannot enumerate all SIP dialogs.

At the next delay incident, collect observations before rebooting. Compare the existing viewer, a fresh comparable stream and, if useful, a direct JPEG snapshot. Test reopening a viewer and reconnecting the independent probe separately; note which existing viewers recover. Device reboot was reported as restoring normal latency, but a controlled reset comparison remains to be performed. It does not by itself identify a memory leak or locate the buffering stage.

## Build and test

Development requires Docker Desktop and .NET SDK 10.0.404 (or a compatible patch). From the repository:

```powershell
.\scripts\build.ps1
dotnet run --project .\tests\Axperf.Tests.csproj
python .\tests\integration.py
```

`build.ps1` verifies pinned download checksums, stages exactly one ACAP per architecture, publishes the executable and creates `build/axperf-0.4.0-test-kit.zip` with SHA-256 sums. An optional repository-local SDK can be installed under `build/tools/dotnet`; the build script uses it when present. Build artifacts and local device secrets are excluded from source control.
