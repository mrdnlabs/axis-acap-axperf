# Third-party components

The test kit combines the project's MIT-licensed code with these upstream components. Camera packages include the upstream iperf, CivetWeb and cJSON license texts in their package LICENSE file.

| Component | Version / source | License information |
| --- | --- | --- |
| iperf3 camera build | 3.22, commit `926bd905501b792bd082d2200d1d1a84aa543e3a` | [ESnet license](https://github.com/esnet/iperf/blob/3.22/LICENSE) |
| Windows iperf3 distribution | [userdocs 3.22 release](https://github.com/userdocs/iperf3-static/releases/tag/3.22), pinned archive and file hashes | [Upstream iperf source](https://github.com/esnet/iperf/tree/3.22) |
| CivetWeb | v1.16, commit `d7ba35bbb649209c66e582d5a0244ba988a15159` | [MIT license](https://github.com/civetweb/civetweb/blob/v1.16/LICENSE.md) |
| cJSON | Included in the pinned iperf source, also linked into camera API | [Source/license header](https://github.com/esnet/iperf/blob/3.22/src/cjson.c) |
| Cygwin runtime | From the pinned Windows iperf release | [Cygwin licensing and source](https://cygwin.com/licensing.html) |
| .NET / ASP.NET Core | 10.0.15 in this tested self-contained build | [.NET license](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT), [third-party notices](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT) |
| TaskScheduler library | 2.11.0 | [Project and license](https://github.com/dahall/TaskScheduler) |
| ProtectedData package | 8.0.0 | [dotnet runtime source](https://github.com/dotnet/runtime) |

Build-time/test tools (the SDK containers, Python, Playwright and the test browser) are not included in the runtime test kit. Source and build instructions for axperf accompany its repository; retain component notices when redistributing a derived package.
