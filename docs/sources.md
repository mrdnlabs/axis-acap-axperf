# Sources

All web and local references used in this research, with the question each one answered.

## Local references (under `/mnt/c/_ACAP/`)

| Path | Used for |
|------|----------|
| `README.md` | Index of standards and prior project notes |
| `standards/acap-project-suitability.md` | Gate-0 suitability framework |
| `standards/acap-development-standards.md` | MIT license, FastCGI vs reverse proxy, manifest conventions, Dockerfile template, security rules |
| `standards/acap-security-audit.md` | (Referenced for later audit) |
| `acap-native-sdk-examples/curl-openssl/Dockerfile` | Pattern for ACAPs using TLS / external libs (curl/openssl come from SDK image) |
| `acap-native-sdk-examples/container-example/` | Reference for Docker ACAP sidecar pattern |
| `acap-native-sdk-examples/web-server-using-fastcgi/` | Reference for FastCGI web UI pattern |
| `acap-native-sdk-examples/vapix/` | Reference for VAPIX-from-ACAP pattern |
| `stream-monitor/Dockerfile` | Concrete pattern for cross-compiling a 3rd-party C library (civetweb) inside the SDK image — same approach planned for libiperf3 |
| `stream-monitor/.env.devices` | Format for the dev-time device credentials file |
| `stream-monitor/app/` | Reference C ACAP using D-Bus credentials, VAPIX, civetweb behind reverse proxy |

## Live test device

| Endpoint | Used for |
|----------|----------|
| `http://192.0.2.10/axis-cgi/basicdeviceinfo.cgi` | Confirmed: AXIS Q3538-SLVE, Artpec-8, aarch64, OS 12.9.57 |
| `http://192.0.2.10/axis-cgi/applications/list.cgi` | Confirmed: stream_monitor, AOA, AOA, etc. already installed; signing not strictly required for installs |
| `http://192.0.2.10/axis-cgi/param.cgi?action=list&group=Network` | Confirmed: MTU 1500, RTP ports 50000-50999, TCP ECN enabled, basic_digest auth |

## Web sources

### Axis official documentation

| URL | Used for |
|-----|----------|
| https://developer.axis.com/acap/ | ACAP version 12 landing |
| https://developer.axis.com/acap/develop/ | (Hub page; not directly useful — drilled deeper) |
| https://developer.axis.com/acap/develop/manifest-schemas/general-info/ | Manifest schema versions; reverse-proxy support since 1.5.0; respawnOnFailure since 1.8.0 |
| https://developer.axis.com/acap/develop-container-applications/build-install-run/ | Docker ACAP install/run flow; **new OS 12.x products will not have container support — Native SDK is recommended** |
| https://developer.axis.com/vapix/device-configuration/firewall-configuration-api/ | Firewall REST API: FILTER/LIMIT rule types, JSON example |
| https://developer.axis.com/vapix/network-video/video-streaming/ | RTP/RTCP behavior, packet size guidance |
| https://help.axis.com/en-us/troubleshooting-streaming | Built-in `/axis-cgi/debug/debug.tgz?cmd=pcapdump=60` packet capture endpoint |
| https://help.axis.com/en-us/axis-camera-station-integrator-guide | AXIS Installation Verifier — what it tests (lost frames, storage buffer, received rate, CPU, RAM), 20-min duration, PDF report |
| https://help.axis.com/en-us/axis-camera-station-pro-integrator-guide | Confirms Installation Verifier exists in ACS Pro too |
| https://help.axis.com/en-us/axis-os-hardening-guide | AXIS OS host-based firewall introduced in OS 11.9 |
| https://www.axis.com/support/faq/FAQ116306 | Ports used by AXIS Camera Station |

### iPerf3 / libiperf

| URL | Used for |
|-----|----------|
| https://github.com/userdocs/iperf3-static | Pre-built static aarch64/armv7 iperf3 binaries (saves cross-compile work for v0 prototype) |
| https://github.com/esnet/iperf | Upstream iperf3 source, examples, libiperf API |
| https://software.es.net/iperf/ | iperf3 official docs (3.21 current) |
| https://man.archlinux.org/man/extra/iperf3/libiperf.3.en | libiperf C API reference |
| https://manpages.debian.org/unstable/libiperf-dev/libiperf.3.en.html | libiperf C API reference |
| https://deepwiki.com/esnet/iperf/5.3-json-support | iperf3 JSON output structure |
| https://archlinuxarm.org/packages/aarch64/iperf3 | Confirmation iperf3 builds and runs on aarch64 |

### GitHub repos (Axis ecosystem)

| URL | Used for |
|-----|----------|
| https://github.com/AxisCommunications/acap-native-sdk-examples | Native SDK examples — primary reference |
| https://github.com/AxisCommunications/docker-acap | Docker ACAP — fallback path; rootless, IPC/TCP socket, OS 11.10+ |
| https://github.com/AxisCommunications/docker-compose-acap | Docker Compose ACAP variant |
| https://github.com/orgs/AxisCommunications/discussions/810 | Community discussion of TCP/UDP input on Axis cameras |

### Negative results (looked, did not find)

| Searched | Result |
|----------|--------|
| Existing iperf3 ACAP on GitHub | None found in official Axis or major community repos. Green field. |
| ACS Pro Installation Verifier docs in main user manual | Not documented prominently — only surfaces in the Integrator Guide. |
| VAPIX endpoint that exposes per-stream RTP packet-loss / jitter | Not found as a public endpoint. RTCP is implemented per RFC 3550 but there is no documented "give me the RTCP stats" CGI. |
