# Regression validation

Run from the repository root with .NET SDK 10.0.404 and Python available:

```powershell
dotnet run --project tests/Axperf.Tests.csproj
python tests/integration.py
```

The console suite checks latency policy boundaries, recovery limits, clock correction, RTP/RTCP parsing, path protection and history isolation. The integration test launches the real compiled companion in isolated storage and a loopback HTTP/RTSP fixture; it never contacts a physical device. Build the main project first if running the integration test alone.

For the optional browser pass, install Playwright into the ignored tool directory, then set the flag:

```powershell
npm install --prefix build/tools/ui playwright@1.65.1 --no-audit --no-fund
$env:AXPERF_UI_TEST='1'
python tests/integration.py
```

The browser test uses an installed Edge/Chrome executable, or `AXPERF_BROWSER`, and a fresh headless context. It exercises stored HTML escaping, scoped history, the warning, default-off recovery and desktop/mobile rendering. Screenshots and logs go to `build/integration` and contain fixture data only.

On Linux/WSL, `bash scripts/test-native.sh` compiles the real camera worker with AddressSanitizer and UndefinedBehaviorSanitizer. It tests concurrent starts, ownership, immediate cancellation, output overflow, stderr isolation, deadlines and shutdown, using an executable fixture rather than real network traffic.

`scripts/validate-device.py --info-only` reads the configured lab target. **`--deploy --eap <file>` installs that package** and runs brief control-API tests. `scripts/lab-monitor.py` starts one 1 Mbit/s UDP uplink test and a one-minute RTSP probe against that explicitly configured lab target. Both read the ignored `.env.devices`; neither passes credentials as process arguments or prints them. These optional lab helpers require Python `requests`.
