# axperf — Code, Security, and Convention Audit

> Historical audit. See [the verified 2026-11-16 review](review-2026-11-16.md) for current findings and reproductions. In particular, the current abort path guards against negative PIDs, and .NET 8 normally drains redirected output in `WaitForExitAsync`; the critical claims below about those paths are not established for the current code.

**Date:** 2026-05-01 · **Scope:** entire project (camera-side ACAP at `src/acap/` + server-side .NET app at `src/server-net/`).
**Method:** two parallel audit passes (one per side) checking against (a) the project's own `_ACAP/standards/{development,security-audit}.md`, (b) the Axis github SDK examples as implicit convention, and (c) general C / .NET / web-security practice. Findings cite `file:line`.

---

## Executive summary

**16 findings total · 6 🔴 critical · 7 🟡 worth fixing · 3 🟢 polish.**

Camera-side passes the project standards cleanly: no `system`/`popen`/`sprintf`/`strcpy`/`gets`, sound memory hygiene, manifest conforms, build pipeline reproducible. Two real correctness bugs hide in the abort path and the 404 handler — both reachable only by an authenticated admin client, but quick to fix.

Server-side is in good shape architecturally — atomic file writes, `ConcurrentDictionary`, DPAPI-per-user, localhost-bound Kestrel, per-device cert opt-in/out — but has gaps around (1) cancelling in-flight work, (2) CSRF surface around state-mutating GETs, (3) missing security response headers, and (4) stdout truncation in the iperf3 driver under cancellation.

The single-tier admin-only reverse proxy on the camera and `DataProtectionScope.CurrentUser` on Windows are deliberate product choices and out of scope; called out below for clarity.

---

## 1. Critical findings (🔴) — ranked by impact

| # | Where | What | Effort |
|---|---|---|---|
| 1 | `src/acap/app/iperf_runner.c:344` | `kill(pid, SIGTERM)` runs unconditionally after lock release, but `pid` can be `-1` if abort fires while ARMING (worker hasn't yet set `g_child_pid`). `kill(-1, SIGTERM)` broadcasts to every process the caller can signal. | 5 min |
| 2 | `src/acap/app/axperf.c:357` | 404 handler interpolates `ri->local_uri` and `ri->request_method` into a JSON body without `json_escape()`. A request URI with `"` or control bytes corrupts the response (JSON injection / response splitting). | 10 min |
| 3 | `src/server-net/Web/RunTracker.cs:35` | `Task.Run(async () => …)` is launched with `ct: default`. Host shutdown doesn't cancel in-flight runs, and no UI affordance can interrupt one. Add a per-run `CancellationTokenSource`, expose `DELETE /api/runs/{runId}`. | 30 min |
| 4 | `src/server-net/Iperf/Iperf3Runner.cs:38–60` | `Process` `BeginOutputReadLine`/`BeginErrorReadLine` race with `WaitForExitAsync`; on cancel/early-exit the async readers may not have flushed → **iperf3 JSON output truncated**. Use explicit `Task<string>` readers + `Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync)`. | 20 min |
| 5 | `src/server-net/Web/WebHost.cs:187` | `GET /api/devices/{id}/pcap` triggers a 5–300 s capture on the camera. State-mutating side effect via `GET` → trivially CSRFable from any cross-origin page after DNS rebinding (or a plain `<img src=…>`). Make it `POST`. | 10 min |
| 6 | `src/server-net/Web/WebHost.cs` (no middleware) | No `Content-Security-Policy`, no `X-Frame-Options`, no `X-Content-Type-Options`. Localhost binding does not block clickjacking via `<iframe>` or DNS rebinding. Add three headers in one `app.Use(...)`. | 15 min |

---

## 2. Camera-side ACAP

### 2.1 Standards conformance (`_ACAP/standards/`)

| Requirement | Status | Note |
|---|---|---|
| Single-purpose utility | ✓ | one-line description holds |
| MIT LICENSE + copyright | ✓ | header banner in `axperf.c:1-23` |
| No `system`/`popen`/shell exec | ✓ | uses `execv` directly (`iperf_runner.c:126`) |
| No `sprintf`/`strcpy`/`gets` | ✓ | all writes via `snprintf` |
| No hardcoded credentials | ✓ | none found |
| Validate external input | ⚠ | `port` range-checked (`iperf_runner.c:270`); **`duration_s` parsed but never honoured** — see §2.2 |
| `embeddedSdkVersion` = "3.0" | ✓ | `manifest.json:8` |
| `runMode` = "respawn" | ✓ | `manifest.json:9` |
| `appName` lowercase, no hyphens | ✓ | `axperf` |
| `vendor` not placeholder | ✓ | `MRDN Labs` |
| WSL chmod fix in Dockerfile | ✓ | `Dockerfile:65-67` |
| `.dockerignore` covers eap/o/.env/.git | ✓ | (also harmlessly excludes `app/lib/` which is built inside the image) |
| Status observable via API | ✓ | `/api/{health,version,status,result}` |
| Structured syslog | ✓ | tag `axperf`, key transitions logged |
| Signal handler only writes `volatile sig_atomic_t` | ✓ | `axperf.c:53-58` |
| Reverse proxy / FastCGI (no raw HTTP port) | ✓ | reverseProxy admin-only |

### 2.2 Code quality

- ✅ Buffer / bounds: clean — every formatted write uses `snprintf`. `sscanf(p, "%d", &v)` (`axperf.c:166`) is type-safe.
- ✅ Memory: every `malloc` paired with a `free`; no leaks on failure paths.
- ✅ Thread safety: shared state in `iperf_runner.c` (`g_result`, `g_child_pid`, `g_worker_joinable`) is mutex-guarded. `ipr_init` writes `g_iperf3` once at startup before any thread exists.
- 🟡 **`duration_s` parsed but never used.** `iperf3 -s --one-off` runs as long as the connecting client wants; the argv has no `-t`/`--time`. The API field is misleading. Decide whether to enforce it server-side (`-t %d`) or remove it from the documented API. (`axperf.c:221`)
- 🟡 **TOCTOU on `g_child_pid` in abort.** `pid` is captured under lock; `kill` runs after release. If the worker reaps the child between `unlock` and `kill`, the signal targets a recycled PID. Window is small, low-likelihood on a busy device but non-zero. Mitigation: gate `kill` on a `g_child_alive` flag flipped false by the worker right before zeroing the pid. (`iperf_runner.c:330-353`)
- 🟢 **iperf_runner.c:196-199** — closing syslog reads `g_result.exit_code`/`signal`/`state` after `pthread_mutex_unlock`. Worker is the only writer post-unlock so it's race-free in practice; cleaner to read under the lock.
- 🟢 **Re-enable `-Wbad-function-cast -Winline -Wdisabled-optimization -W`** in `app/Makefile` to match the official `web-server` example. `-Wbad-function-cast` catches real bugs.

### 2.3 Security

- ✅ Input validation: `port` bounded (1024–65535).
- ✅ Path traversal: `mg_send_file(conn, "html/index.html")` — no user input ever reaches a path argument.
- ✅ Process spawning: `execv` with constant argv; only `port_buf` is variable, sourced from a validated int. **No user-controlled string reaches argv.**
- 🔴 **404 handler JSON injection** (see Critical #2).
- 🟡 **iperf3 binds `0.0.0.0`** by default. The `bind_only_lan` field in `ipr_config_t` is named but unwired. During a run, the chosen port (default 5201) is open on every interface the camera has. Document explicitly in the README and in the Settings page hint, OR wire `-B <iface_ip>` after interface discovery. (`iperf_runner.c:97-104`)
- 🟢 **`error_log_file: "error.log"`** (`axperf.c:404`) is a relative path → civetweb writes to the process CWD. Set to `NULL` or to an absolute path under the per-app local directory to avoid a stray file.
- ✅ `iperf3_path` returned in `/api/version` discloses an install-dir path, but only to admin-tier clients.
- ✅ Reverse proxy single-tier admin: explicit product decision (out of scope).
- ✅ Privilege level: framework assigns a per-app non-root user on AXIS OS 12; manifest deliberately omits `user`.

### 2.4 Build pipeline & manifest

- ✅ Pinned versions: civetweb `v1.16`, iperf3 `3.18`, SDK `12.9.0`.
- ✅ Dockerfile's `tar | grep -q '^lib/iperf3$'` sanity gate is exemplary.
- 🟢 **Extend the sanity gate** to also assert: (a) `axperf` binary present, (b) `manifest.json` at archive root, (c) `lib/iperf3` is mode 0755 in the archive (`tar -tvzf | grep -E 'rwx.*iperf3'`).
- ✅ Manifest fields all conform; `LISTEN_PORT 8083` matches `target` in the proxy entry.
- 🟢 **Optional: add `requiredAxisOsVersion`** — common in newer SDK examples that use OS-12-only features. Currently missing.

---

## 3. Server-side .NET

### 3.1 Code quality

- ✅ All JSON I/O via `Results.Json` / `JsonSerializer.Serialize` — no manual JSON construction.
- ✅ File writes are atomic (temp+rename via `File.Replace` / `File.Move`) in `DeviceRegistry`, `SettingsStore`, `CustomProfilesStore`, `TaskSchedulerService`.
- 🔴 **`Web/RunTracker.cs:35`** — fire-and-forget `Task.Run` with `ct: default`. No way to cancel from the UI; host shutdown doesn't propagate. (See Critical #3.)
- 🔴 **`Iperf/Iperf3Runner.cs:38-60`** — async stdout/stderr readers race with `WaitForExitAsync`. Output can be truncated on cancel. (See Critical #4.)
- 🟡 **`Web/InstallJobTracker.cs:74`** — `Log` is iterated by JSON serialization without taking `LogLock`. Live install can throw `InvalidOperationException("Collection was modified")` mid-serialize. Snapshot before returning, or wrap getter to copy under lock.
- 🟡 **`Web/WebHost.cs:425`** (PATCH `/api/runs/...`) — writes via plain `File.WriteAllTextAsync` (no temp+rename). Concurrent reads via `GET /api/runs/.../{file}` may see a torn write.
- 🟡 **`History/RunHistoryStore.cs:32-34`** — initial run write is direct, not atomic. Path is brand-new (timestamp filename) so collision is unlikely; inconsistent with the rest of the codebase.
- 🟡 **Empty `catch { }` blocks** in `Cli/RunSavedRunner.cs:78`, `Web/WebHost.cs:506`, `Acap/AcapInstaller.cs:157`, `Acap/AcapInstaller.cs:203`, `Profiles/ProfileRunner.cs:121`, `Vapix/VapixClient.cs:211` — most are best-effort cleanup, but each silently drops `OperationCanceledException` and `OutOfMemoryException` too. Narrow with `catch (Exception ex) when (ex is not OperationCanceledException)`.
- 🟡 **Cancellation plumbing gaps**: `Web/WebHost.cs:269` (`/refresh`) and `History/RunHistoryStore.cs` reads use `default` instead of `http.RequestAborted`.
- 🟡 **`Profiles/ProfileRunner.cs:120`** — post-cancel `/abort` uses `CancellationToken.None`; bound it to ~5 s with a `CancellationTokenSource.CancelAfter`.
- 🟢 **`Profiles/ProfileRunner.cs:155`** — bare `catch` in `WaitForState` swallows `OperationCanceledException` and obscures real diagnostics. Narrow.
- 🟢 **`Scheduling/TaskSchedulerService.cs:58`** — `LastError` includes a full stack trace, which round-trips back to the UI via `/api/schedules`. Strip the trace from the surfaced field; keep it on a `[JsonIgnore]` field.

### 3.2 Security

- ✅ DPAPI scope `CurrentUser` (`Devices/DpapiSecret.cs:31`).
- ✅ TLS bypass per-device, opt-out via PATCH; no global accept-all-certs.
- ✅ Process spawning uses `UseShellExecute = false` + `ArgumentList` → no shell injection (`Iperf/Iperf3Runner.cs:25-33`).
- ✅ Path traversal: `Path.GetFileName` strips `..`; `Path.GetFullPath`+`StartsWith` confirms containment.
- 🔴 **CSRF on `GET /api/devices/{id}/pcap`** (Critical #5).
- 🔴 **Missing security headers** (Critical #6).
- 🟡 **Aggregate run list unbounded** — `GET /api/runs?scope=all` reads every history file on disk. With 100 cameras × 1000 runs × ~5 MB → 500 GB. Per-device list is capped at 100 (`Web/WebHost.cs:354`); aggregate isn't. Add `.Take(500)` after sort or accept a `limit` param. (`Web/WebHost.cs:386`)
- 🟡 **Pcap stream has no overall byte cap.** Buffer is 64 KB and client cancellation aborts cleanly, but a misbehaving camera could stream forever. Belt-and-braces cap (e.g. 2 GB) with a clean abort. (`Web/WebHost.cs:241`)
- 🟡 **Range-parser overflow** on `GET /api/runs?range=`. `int.TryParse` accepts up to int.MaxValue; `TimeSpan.FromDays(int.MaxValue)` overflows → 500. Cap at e.g. `n <= 365`. (`Web/WebHost.cs:374`)
- 🟢 **Username length cap** missing on PATCH (`Web/WebHost.cs:166`).
- ✅ Logging hygiene: no credentials, no full HTTP bodies, no PII.
- ✅ `wwwroot/app.js` always uses `Content-Type: application/json` for body-bearing requests; ASP.NET refuses cross-origin form-encoded posts. Combined with localhost binding, simple-form CSRF is blocked.

### 3.3 Threading / concurrency

- ✅ No `await` while holding `lock`.
- 🟡 `Devices/DeviceRegistry.cs:55-56` — `_byId[…] = rec; Save();` mutation+save aren't single-locked. Two concurrent `Upsert`s can interleave; effect is benign (slightly redundant disk I/O), worth a comment.
- 🟡 `Profiles/CustomProfilesStore.cs:39-48` — `Upsert` holds `_gate` while calling `Save` which does sync I/O. Light enough.
- 🟡 `Scheduling/TaskSchedulerService.cs:115-158` — `ApplyToWindows` (COM-interop, sync) runs outside `_gate`. Two concurrent `Upsert`s with the same id race on Task Scheduler registration. Rare manual op; low priority.
- 🟡 Sync I/O on hot paths in `DeviceRegistry`/`SettingsStore`/`CustomProfilesStore` — async endpoints block a thread-pool thread on disk. Fine at this scale.

### 3.4 ASP.NET / Kestrel hardening

- ✅ Single-file extraction quirk handled (`Web/WebHost.cs:45-56` — `ContentRoot` and `WebRoot` pinned to .exe directory).
- ✅ Anti-forgery tokens not necessary (JSON content-type invariant + localhost binding).
- 🟡 No explicit `MaxRequestBodySize` / `KeepAliveTimeout` / `MinResponseDataRate` — Kestrel defaults apply (good Slowloris protection).
- 🔴 No CSP / XFO / XCTO headers (Critical #6).

---

## 4. Top recommendations (ranked, with effort)

Combined and re-ordered across both sides:

1. 🔴 **`Iperf/Iperf3Runner.cs:38-60` — fix stdout/stderr truncation.** Replace `BeginOutputReadLine` with `Task<string>` readers; `Task.WhenAll` with `WaitForExitAsync`. Risks data loss on cancel/early-exit. **20 min.**
2. 🔴 **`iperf_runner.c:344` — gate `kill()` on `pid > 0`** after lock release; never reach `kill(-1, …)`. **5 min.**
3. 🔴 **`axperf.c:357` — `json_escape()` `local_uri` and `request_method`** in the 404 body. **10 min.**
4. 🔴 **`Web/WebHost.cs:187` — change pcap to `POST`** and update `wwwroot/app.js` caller. **10 min.**
5. 🔴 **Add security headers middleware** (`Content-Security-Policy`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`) in `Web/WebHost.cs`. CSP allows `'self'` + `fonts.googleapis.com` + `fonts.gstatic.com`. **15 min.**
6. 🔴 **`Web/RunTracker.cs:35` — wire `CancellationToken`** through `RunInfo`; expose `DELETE /api/runs/{runId}`. Solves "stuck run" UX too. **30 min.**
7. 🟡 **`Web/InstallJobTracker.cs:74` — snapshot `Log` under `LogLock`** before serialising. **15 min.**
8. 🟡 **`Web/WebHost.cs:386` — cap aggregate `/api/runs` results** to `Take(500)` or accept `limit`. **5 min.**
9. 🟡 **`Web/WebHost.cs:241` — add overall byte cap** (e.g. 2 GB) on the pcap stream. **5 min.**
10. 🟡 **`iperf_runner.c:330` — `g_child_alive` flag** to close TOCTOU on the abort path. **30 min.**
11. 🟡 **`axperf.c:221` — decide on `duration_s`** (enforce or remove from API + docs). **15 min docs change.**
12. 🟡 **`Web/WebHost.cs:425` — atomic write** for PATCH-run JSON. **5 min.**
13. 🟡 **Narrow empty `catch`** blocks across both sides to exclude `OperationCanceledException`. **15 min total.**
14. 🟢 **Camera build sanity gate** — also assert `axperf` binary, `manifest.json`, and `lib/iperf3` mode 0755. **10 min.**
15. 🟢 **Re-enable** `-Wbad-function-cast -Winline -Wdisabled-optimization -W` in `app/Makefile`. **2 min + fix any new warnings.**
16. 🟢 **Strip stack-trace from `Schedule.LastError`** before serialising; keep full trace in a `[JsonIgnore]` field. **5 min.**

**Total estimated effort to clear all 🔴: ~90 min. All 🔴+🟡: ~3.5 h.**

---

## 5. Out of scope / explicitly accepted

These came up in the audit but represent deliberate product decisions:

- **Single-tier admin-only reverse proxy** on the camera. The user has explicitly declined to split into viewer+admin tiers; tracked but not recommended.
- **`DataProtectionScope.CurrentUser`** for credential storage. Cross-machine portability is a non-goal for v1; documented in README.
- **Self-signed cert default-trust** when adding cameras. Per-device toggle exists; the default is intentional for the "lab and customer-site" workflow.
- **Localhost-only Kestrel binding**. RDP-into-the-host workflow assumed; no plan to expose externally.
- **Embedded `cygwin1.dll`** on Windows for iperf3. Antivirus exclusion documented; alternative is a native Windows iperf3 build, deferred.

---

## Files audited

- `src/acap/{Dockerfile, .dockerignore}`
- `src/acap/app/{manifest.json, Makefile, axperf.c, iperf_runner.c, iperf_runner.h, html/index.html}`
- `src/server-net/Axperf.Server.csproj`, `Program.cs`, `Bootstrap.cs`, `AppPaths.cs`
- `src/server-net/{Acap, Devices, Vapix, Iperf, Profiles, History, Scheduling, Settings, Web, Cli}/*.cs`
- `src/server-net/wwwroot/{index.html, app.css, app.js}`
- `_ACAP/standards/{acap-development-standards.md, acap-security-audit.md}`
- `_ACAP/learnings/guides/*.md`
- spot-check vs `_ACAP/acap-native-sdk-examples/{web-server, web-server-using-fastcgi, vapix, curl-openssl}`
