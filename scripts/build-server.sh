#!/usr/bin/env bash
# Windows companion and ACAP build; run from Windows or WSL.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
if command -v powershell.exe >/dev/null 2>&1; then
  exec powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w "$ROOT/scripts/build.ps1")"
fi
echo 'Run scripts/build.ps1 with PowerShell on Windows (.NET 10 SDK and Docker required).' >&2
exit 2
