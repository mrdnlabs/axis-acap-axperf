# Test Catalog — What to Measure and Why

For an ACS-over-WAN troubleshooting scenario, "is the network slow?" is a
useless question. These are the specific measurements the tool should produce,
each with its rationale and the tool that already does it well.

The test pair is:
- **Server side** (Windows VM running ACS) — `axperf-server.exe`
- **Camera side** (Axis device near the customer's site) — `axperf` ACAP
- The ACAP exposes a tiny REST API; the Windows tool is what drives the test.

## 1. Round-trip time (RTT)

**Why it matters:** RTT below ~30 ms is essentially LAN-grade. 30–100 ms is regional WAN. >100 ms suggests transcontinental or VPN overhead. RTT directly bounds the maximum throughput a single TCP stream can achieve (BDP = bandwidth × RTT).

**How to measure:**
- Simple: ICMP echo from camera → ACS host. Already available with `ping` if the ACAP can call out.
- Better: TCP-level RTT via iperf3 control channel (or a small handshake). Some firewalls drop ICMP.
- Best: a quick burst of small UDP requests with high-resolution timestamps in both directions, so we can derive **one-way delay variance** if the clocks are synchronized (NTP).

**Fields:** `min`, `mean`, `p50`, `p95`, `max`, `stddev`, `samples`.

## 2. Throughput — TCP

**Why it matters:** ACS uses TCP for management and (when configured) RTP-over-RTSP-over-TCP. TCP throughput is what the production stream actually gets.

**How to measure:** iperf3 TCP test. Run **both directions separately** (camera→server uplink, server→camera downlink). On asymmetric WAN links the two are wildly different.

**Fields per direction:** `seconds`, `bytes`, `bits_per_second`, `retransmits`, `snd_cwnd`, `rtt_us`. iperf3 already produces all of these in JSON.

**Variants worth running:**
- Single stream (worst-case, RTT-bound).
- 4 parallel streams (covers a typical multi-stream scenario; many cameras stream live + sub + recording in parallel).
- Reverse mode (`-R`) so the same test does upload and download.

## 3. Throughput — UDP at fixed bitrates

**Why it matters:** Cameras stream RTP over UDP by default. UDP doesn't congest-control itself — if the path can't carry the bitrate, packets just drop. This is exactly the pathology under investigation here.

**How to measure:** iperf3 UDP at a target rate matching the camera's actual encoded bitrate (e.g., the user can configure 4 Mbps or 8 Mbps). Read the loss/jitter output.

**Fields:** `target_bitrate`, `delivered_bitrate`, `lost_packets`, `lost_percent`, `jitter_ms`, `out_of_order`.

**Variants:**
- Run at **the actual configured stream bitrate** for the production camera.
- Run at 1.5× that bitrate to find headroom.
- Run at the link's nominal capacity (e.g., 100 Mbps) to confirm the WAN really can carry it.

## 4. Path MTU and fragmentation

**Why it matters:** A common cause of "stream looks fine for a while then breaks" is PMTU black-holes — large packets are silently dropped because some hop has a smaller MTU and ICMP "fragmentation needed" is being filtered.

**How to measure:** Send a UDP probe with the DF bit set, increasing payload, until it fails. Or use the standard `tracepath` algorithm.

**Fields:** `pmtu`, `expected_mtu` (1500 standard, 1492 with PPPoE, 1280 IPv6 minimum, etc.), `mismatch_detected`.

**Note:** The Q3538 reports MTU 1500. ACS VM almost certainly does too. If the tool measures a working PMTU below 1500, **that is the answer**.

## 5. TCP retransmits and loss profile

**Why it matters:** Two paths can have the same average loss but very different burst patterns. A 0.5% steady loss is annoying. A 0% loss with periodic 50-packet bursts because of microbursts on a saturated uplink is brutal for video.

**How to measure:** Already in iperf3 JSON output (`retransmits`, `lost_packets`). Surface the raw per-second time series, not just the average — bursts are obvious in the time series and invisible in the average.

## 6. Jitter

**Why it matters:** Even with no loss, high jitter forces the receiver to buffer aggressively. ACS's de-jitter buffer has a fixed budget; if real jitter exceeds it, frames are dropped.

**How to measure:** iperf3 UDP jitter (RFC 1889 calculation, smoothed inter-packet gap deviation).

**Fields:** `mean_jitter_ms`, `max_jitter_ms`.

## 7. Real-traffic sanity check (camera-side)

**Why it matters:** Synthetic tests can pass while real RTSP fails because some networks deprioritize traffic that doesn't look like "expected" media flows (DSCP marking, traffic shaping by port).

**How to measure:** Trigger the device's built-in capture endpoint:
`GET /axis-cgi/debug/debug.tgz?cmd=pcapdump=60`
Pull the pcap, run a tiny analyzer (could be inside the Windows tool or external) to count RTP packets, RTP-level loss (sequence-number gaps), and inter-arrival jitter on the **actual** stream.

This sits **outside** the iperf3 path and gives a "live fire" reference that synthetic tests can be compared against.

## 8. Windows-side host metrics

**Why it matters:** A "slow" stream is sometimes a "VM under-provisioned" stream. Measuring just the network leaves a blind spot.

**How to measure:** During the test, the Windows tool samples `Process(*)\% Processor Time` for the ACS service and the test process, and `Network Interface(*)\Bytes Total/sec` on the VM's NIC. Include these in the report.

**Equivalent on camera:** `/proc/loadavg`, `/proc/net/dev` — already accessible to a Native ACAP.

---

## Test sequence — what one "run" looks like

A single run, end-to-end, takes ~3 minutes:

| Step | Duration | Purpose |
|------|----------|---------|
| 1. Health check | 1 s | Both sides reachable, agree on protocol version |
| 2. RTT burst | 5 s | Establish baseline latency / jitter |
| 3. PMTU probe | 5 s | Detect fragmentation issues |
| 4. TCP single-stream forward | 20 s | Best-case throughput, RTT-limited |
| 5. TCP single-stream reverse | 20 s | Inbound bandwidth |
| 6. TCP 4-parallel forward | 20 s | Total upstream capacity |
| 7. UDP at configured bitrate forward | 30 s | Loss/jitter at production rate |
| 8. UDP at 1.5× rate forward | 20 s | Headroom check |
| 9. (optional) On-camera pcapdump while a real stream runs | 60 s | Live-fire reference |
| 10. Report build | 2 s | JSON + Markdown summary |

Total: ~3 min synthetic, +1 min if the live pcap is included.

The output should be a single JSON file the user can attach to a support ticket, plus a 1-page Markdown summary that highlights the **first thing that went wrong** (lowest threshold violated) so a tech support engineer reading it can act in seconds.
