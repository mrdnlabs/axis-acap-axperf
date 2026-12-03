# Detecting and investigating growing live-video delay

Investigation plan, 2026-11-16. The independent probe, viewer-observation input and warning/recovery policy are implemented in 0.4.0; integration into existing ACS/phone renderers remains future work. See the [operator guide](monitoring-guide.md) and [validation results](fixes-and-validation.md).

## Lab findings, 2026-12-03 (I8116-E, AXIS OS 12.11, ACS Pro 6.20 on an S2208)

Measured with an on-screen overlay reader (now the **Screen** method) and RTSP probes; details in the 0.5.0 monitoring guide.

- **No growth from time alone**: 16 h vanilla soak, ACS live view flat (−0.7 ms/h).
- **The ratchet**: any pause upstream of an *existing* ACS live view (ACS client frozen, AcsService frozen with its sockets open, a brief network hold) leaves that view permanently behind by about the pause length. ACS plays the backlog at 1× and never skips to live. A view already N s behind absorbs shorter pauses; a longer one raises the delay to about its length (high-water mark).
- **Burst, not loss, at the device**: a stalled RTSP client gets the held frames as a burst on resume (87–108 frames in 1 s at 30 fps); the intercom dropped a client stalled for 30 s. Other clients were unaffected.
- **Fresh sessions start near live** (0.2–0.3 s): reopening the view, or any reconnect (link bounce, connection reset), cleared a 41 s delay. A device reboot works because it forces this.
- **Same-profile join**: a new client opening the *same* stream profile as an existing ACS view paused that view ~0.9 s and left it ~0.9 s further behind (2 of 2; a different profile: no effect). An existing RTSP client saw no gap when a newcomer joined, and an ACS view opened while a same-profile client was active started ~1.1 s behind. ~0.9–1.1 s ≈ the 1 s keyframe interval; the mechanism is not yet identified.
- **Load**: up to 8 extra full-resolution streams capped the encoder at ~25 Mbit/s total and lowered ACS's stream to ~9.5 fps (+60 ms) while active; no lasting effect.

Open question for the field: whether a freshly opened view at an affected site is also delayed (lab: no). That decides between per-session ratchets and a delay held upstream (ingest/device).

## Known symptom and what it means

Customers report delay accumulating during extended operation, including door/intercom video viewed on phones or PC clients. A device restart has been reported to restore normal latency; the narrower resets that work still need controlled testing. ACS Pro is confirmed as at least one affected application; the actual viewer location and delivery path are not yet known. Recording may keep a stream active continuously.

A reboot resets device resources, encoders, sockets and media sessions, and can force receivers to clear their buffers. Its success does not locate the fault or prove a memory leak. Plausible hypotheses include an aging encoder/session, receiver queue growth, audio/video clock synchronization drift, client decoding limits, and network loss or congestion. These are hypotheses to discriminate, not diagnoses.

Closing one viewer may leave recording and other subscriptions running. A reopened ACS client might use the same upstream camera-to-ACS session. A SIP phone call may instead use a different media path, possibly through a PBX/SBC. Map each path rather than assuming all video traverses the ACS VM.

Axis treats device, network and client processing as separate contributors to latency. Its troubleshooting guidance explicitly includes buffers and client decoding. [Axis streaming troubleshooting](https://help.axis.com/en-us/troubleshooting-streaming).

## What current axperf can establish

It can test synthetic throughput and UDP loss/jitter between its Windows host and the device. It stores raw iperf interval data, but primarily displays averages. TCP reverse is camera-to-Windows; Standard's UDP currently goes Windows-to-camera. The review identifies reliability defects to fix before unattended monitoring.

It cannot currently measure actual frame age, inspect an existing ACS client's decoded/displayed frame, see a phone's video buffer, collect ongoing camera/ACS resource trends, or prove that a packet capture's media content is current. A good iperf result does not clear the actual live-video path, and the ACS VM path may omit the affected phone/PC's network leg.

Do not repeatedly schedule unlimited TCP/parallel capacity tests as a monitoring substitute: they compete with the live video being diagnosed. Keep explicit stress tests separate from low-rate observation.

## Detect actual image age

The target measurement is:

`displayed_frame_age = viewer_render_time - frame_capture_time_converted_to_viewer_clock`

Timestamp the **frame being displayed**, not the last packet received, newest metadata message, or decoder's most recent input. Video may continue arriving while the renderer displays older frames. Metadata must be associated with the same media frame/session; a fresh analytics metadata message does not establish a fresh displayed image.

Where possible, record capture-to-arrival, arrival-to-decode, and decode-to-render separately. A standalone axperf probe can measure its own receive/decode path. Without viewer instrumentation, it must label those observations as **probe measurements**, not actual ACS/phone display latency.

### Timing sources, in preferred order

1. A verified per-frame source timestamp carried through to the viewer. Axis documents an ONVIF RTP header extension carrying NTP timestamps, available through feature discovery and the per-stream `onvifreplayext=1` request option. Discover `Properties.API.RTP.OnvifReplayExt` and test support; do not globally change production defaults to obtain it. Validate what pipeline point the timestamp represents against a physical reference before calling it sensor-to-display age. [Axis ONVIF Replay Extension](https://developer.axis.com/vapix/network-video/onvif-replay-extension/).
2. RTP media timestamps mapped to wall time by RTCP Sender Reports. RTP timestamps alone are media-clock ticks with an arbitrary origin, not UTC. Reconstruct the appropriate SSRC/session clock, handle timestamp wraparound/discontinuity, and verify that any relay preserves or correctly remaps source timing. This measures source-media age subject to timestamp semantics, not necessarily sensor exposure age. [Axis OS knowledge base](https://help.axis.com/en-us/axis-os-knowledge-base).
3. A known millisecond clock or changing counter physically in the field of view, filmed simultaneously with the live display and an independent current-time reference. This is also the validation reference for automated timestamp methods. A camera overlay is a useful fallback but may be inserted after part of the pipeline; its resolution and insertion point limit precision. Axis recommends a recording showing a latency marker and reference timer for support. [Axis support evidence guidance](https://help.axis.com/en-us/troubleshooting-streaming).

Synchronize camera and observer clocks and record offset/uncertainty. A camera clock two seconds slow can falsely look like two seconds of buffering. Subtracting two wall clocks without this check is insufficient. Detect NTP/manual clock steps and mark the segment invalid; use monotonic time for durations, drift trends, and cooldowns.

Store an age estimate and uncertainty interval. For automatic action, require that its lower bound exceeds the configured threshold. If timing is unavailable/untrusted, show `latency unknown`; do not substitute zero or automatically reset a stream. Detect no-frame/frozen playback separately because its timestamp may simply stop updating.

## Proposed one-second policy

Use **1,000 ms** as an initial configurable stale-video threshold, as requested. Preserve absolute age and startup baseline separately: a baseline of 800 ms followed by 400 ms of growth should still cross a one-second freshness limit. Baseline adjustment helps diagnosis but must not normalize stale video into a healthy state.

The following are proposed starting defaults, to tune on each supported path:

| Condition | Behavior |
| --- | --- |
| Timestamp/clock validity unknown | Show unknown and collect diagnostics; no automatic recovery |
| Valid frame age exceeds 1 s | Immediately show a stale-video warning with age |
| Lower confidence bound stays above 1 s for 5 s, with at least 3 valid samples | Save incident context; allow an explicitly enabled recovery policy to act |
| Recovery returns valid age below 500 ms for 10 s | Mark recovered; retain the event and before/after measurements |
| Recovery attempted | Enforce at least 60 s cooldown and a small hourly attempt budget |
| Limit exceeded, age stays high, or no control integration exists | Keep warning and escalate; stop repeating reconnect attempts |

Warm-up, reconnects, timestamp discontinuities and measurement outages are explicit states, not stale samples silently counted toward the policy. Continue to warn when freshness is unknown during startup. A path whose normal latency exceeds one second should stay above the desired freshness threshold; report that configuration limitation rather than continuously restarting it.

### Recovery order

1. Mark the image stale and show its measured age so the operator can distinguish live from delayed video. Save recent metrics/session identity before changing anything.
2. Where the viewer integration supports it, discard queued live frames and resume at a current decodable keyframe; request a keyframe only through a supported, rate-limited mechanism. Arbitrarily dropping reference frames can corrupt decoding.
3. If still stale and permitted by an opt-in policy, reconnect **that live-view subscription** once, then measure recovery. Expose reconnecting/unavailable state rather than presenting the frozen old frame as current.
4. If the affected source is shared with recording/other viewers, or the integration cannot isolate the live subscription, alert instead of automatically restarting the shared session. A reconnect is not assumed harmless when session ownership is unknown.
5. Device reboot, recording interruption, codec/profile changes, and shared media-service restarts remain operator-controlled escalation. They are different interventions with different effects, not automatic consequences of a one-second threshold. No recovery action controls a door lock or grants access.

An axperf ACAP cannot directly flush a separate phone or ACS client's decoder buffer. That requires a supported client integration or control of the viewer. An independently owned probe can reconnect itself, but that neither fixes nor proves recovery of an existing customer's viewer. Keep diagnosis-only as the initial mode until supported clients and recovery scopes have been established.

After any recovery, record time until the problem returns. A pattern such as a reset to 200 ms followed by 100 ms/minute growth is more useful than a counter of successful reconnects. That example would accumulate six seconds per hour and is not a prediction for these devices.

## Map persistent streams before testing resets

Where supported, use Axis API Discovery for `streamstatus`, then read `/axis-cgi/streamstatus.cgi` with `getAllStreams`. It reports endpoints, codecs, transport, options and user agent, useful for seeing which RTSP connections remain after a viewer closes. Poll conservatively and compare identities across session events. This API lists RTSP streams only; it is not an authoritative SIP-dialog inventory and does not promise session-age/resource metrics. [Axis Stream status API](https://developer.axis.com/vapix/network-video/stream-status-api/).

For each incident, record the device model/AXIS OS, ACS edition/version, viewer app/version, client location, recording state, codec, resolution, FPS, audio, GOP/Zipstream settings, RTSP TCP/UDP, SIP/PBX/SBC path if applicable, and active stream destinations. Note whether an additional test viewer creates another unique encoder profile and changes device load.

## Low-impact soak monitor

Start with 24–72 hours or long enough to exceed the observed onset time. Run collectors on the relevant ACS server **and affected viewing PC**, where available; a server collector cannot infer a remote GPU or phone's queue state.

| Measurement | Initial cadence | Purpose/limits |
| --- | --- | --- |
| Associated frame age, arrival/decode/render times | Per frame where exposed; persist 1 s aggregates | Detect age growth, p50/p95/max, stalls and decode lag |
| Low-rate network reachability/RTT | 1–5 s | Correlate bursts/outages; HTTPS request latency includes auth/server work, not pure network RTT |
| Camera available memory, load/CPU, NIC errors/drops; own ACAP RSS/FDs | 5–15 s | Resource trends; collect only available/permitted interfaces |
| Windows ACS/client/test-process private bytes, handles, CPU; GPU decode, NIC, disk queues | 5–15 s | Distinguish server, viewer and test-induced pressure; metric support varies |
| Stream topology, clock-offset validity, configuration/session changes | 30–60 s and on events | Correlate long-lived subscriptions, reconnects and time changes |
| Manual incident marker / call start / displayed-age observation | On event | Tie phone calls and operator symptoms to telemetry |

Do not assume the ACAP's sandbox can read every device process's metrics. Record unavailable fields explicitly and use supported diagnostics where possible. Growing RSS alone does not prove a leak: correlate available memory, private/anonymous allocations where visible, object/session counts, and repeatable recovery. Kernel page cache and bounded allocator caches can grow without leaking.

Use one non-overlapping collector per source, bounded retries/timeouts, compact on-disk chunks, and retention limited by both time and disk budget. Keep a rolling incident window, for example the last five minutes plus two minutes after an event, within that total budget. Do not launch a full server report or large packet capture every sample. Make collector uptime/drop counts visible so missing data cannot look healthy.

The monitor should preserve failures and clock discontinuities, not just successful probes. Fix current history/retention bugs first. A true unattended service must also work through Windows logoff; the current interactive-user Task Scheduler setup does not.

## Incident experiment sequence

Capture evidence while the unit is lagging, before rebooting it. Change one thing at a time and observe existing viewers as well as the test view.

| Observation/intervention | What the result would suggest |
| --- | --- |
| Existing viewer stale, a fresh independent comparable stream current | Long-lived session or downstream buffering becomes more likely; fresh path differences must be controlled |
| Fresh comparable direct stream and ACS/phone video all stale | A common device/source stage becomes more likely; network/timing evidence still needed |
| Camera-local image current, remote direct/ACS image delayed | Transport or receiving stages become more likely |
| Only one PC/phone affected, another simultaneous viewer current | That endpoint, its path, codec/profile or subscription is a stronger suspect |
| Closing/reopening one viewer fixes only that viewer | Local subscriber queue/session effect |
| All viewers recover when one shared upstream session is renewed | Shared pipeline/session effect; confirm which connections actually changed |
| Only full device reboot recovers all paths | Device state becomes a stronger suspect, but reboot also resets transports/downstream buffers |

A direct JPEG snapshot can help establish freshness, but a current JPEG does not prove that an existing H.264/H.265 pipeline is current. Match stream profile/codec and document the difference. Do not stop all recording/subscriptions merely to test this during ordinary door operation; plan shared-session isolation as a maintenance experiment after collecting the live incident.

Capture actual affected media flows at the device and receiving endpoint when needed, with matched time references and bounded capture. Compare RTP progression, inter-arrival gaps, TCP retransmissions/zero windows and media timestamps. A camera-side pcap alone cannot measure client render queues, and encrypted media may limit payload/timestamp visibility. Preserve any source RTCP mapping through analysis rather than treating RTP ticks as wall time.

## Implementation and acceptance criteria

1. Harden current run lifecycle, security and evidence persistence (see [project review](review-2026-11-16.md)).
2. Add observation-only sessions, capability discovery, bounded telemetry, incident markers and clock validity. Include an independently owned timestamp-capable stream probe with an explicit load budget.
3. Add per-frame age extraction, validate against a physical millisecond clock, and clearly distinguish probe-arrival age from viewer-display age.
4. Integrate with one actual affected viewer before claiming end-to-end detection. Determine separately whether ACS PC, ACS mobile and SIP phone paths expose usable timing/control hooks.
5. Add optional targeted recovery only where ownership, effect on recording and feedback measurement are known.

Test with controlled delayed/jittery delivery, receiver throttling, frozen frames, clock skew/steps, missing RTCP/extensions, RTP wrap/session restart, separate audio/video clocks, simultaneous recording/viewing, temporary disconnects and repeated reconnects. Assert that the threshold catches true age growth, timing uncertainty suppresses automatic action, recovery is rate-limited, and recording/shared sessions are not inadvertently interrupted. Soak the collector itself and measure its memory/disk/CPU overhead.

Success is a support bundle that identifies **where age accumulates**, records what remained connected, and shows whether a narrowly scoped recovery restored freshness. A throughput pass or a reboot clearing the symptom is not enough to reach that conclusion.
