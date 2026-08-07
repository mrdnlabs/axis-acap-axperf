# axperf-server (Windows)

PowerShell companion for the `axperf` ACAP. Drives a multi-leg iperf3 test
against a camera that has the ACAP installed.

## Files in this folder

| File | Purpose |
|------|---------|
| `axperf-server.ps1` | The script |
| `iperf3.exe`        | iperf3 client (Windows). Run `scripts/fetch-iperf3-windows.sh` from the repo root to populate. |
| `cygwin1.dll`       | Required runtime for the iperf3-static Windows build (Cygwin-built). Same fetch script grabs this. |
| `README.md`         | This file |

The two binaries are gitignored. Run `scripts/fetch-iperf3-windows.sh` once to download them (3.21 release, hashes verified).

## Usage

```powershell
.\axperf-server.ps1 -Camera 192.0.2.10 -Password pass
```

| Parameter | Default | Notes |
|-----------|---------|-------|
| `-Camera` | (required) | IP / hostname of the device |
| `-Username` | `root` | Device admin user |
| `-Password` | (required) | Device admin password |
| `-Port` | `5201` | iperf3 port |
| `-Bitrate` | `8M` | UDP test bitrate |
| `-Duration` | `20` | Per-leg seconds |
| `-Iperf3Path` | `.\iperf3.exe` | Override if iperf3 is elsewhere |
| `-Out` | cwd | Output directory for the report |
| `-UseHttps` | off | Use HTTPS for ACAP API calls |
| `-SkipUdp` | off | Run only the two TCP legs |

## What it does

1. `GET /api/health` — sanity check
2. For each leg in {`tcp_forward`, `tcp_reverse`, `udp_forward`}:
   1. `POST /api/run` to start the iperf3 server on the device
   2. Wait for `state=running`
   3. Run `iperf3.exe -c <camera> ...` with the leg-appropriate flags
   4. Sample `\Processor(_Total)\% Processor Time` once per second during the leg
   5. Wait for the device to reach a terminal state
   6. `GET /api/result` — pulls device-side iperf3 -J output
3. Writes:
   - `axperf-<camera>-<timestamp>.json` — full machine-readable report
   - `axperf-<camera>-<timestamp>.md` — short human summary

## Requires

- Windows PowerShell 5.1+ or PowerShell 7+
- `iperf3.exe` (static, no deps) next to the script
- HTTP/HTTPS reachability and admin credentials for the device's reverse-proxied API

## Exit codes

- `0` — all legs ran without errors
- `2` — at least one leg recorded an error (see the `errors` array in the JSON)

## Why PowerShell?

Zero install on the customer's ACS VM. Native Windows perf counter access via `Get-Counter`. Single file. If the script outgrows what PowerShell handles cleanly, the next step is a Go or .NET-self-contained `.exe` — see `docs/architecture.md`.
