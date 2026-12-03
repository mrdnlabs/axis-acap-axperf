#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
mkdir -p "$ROOT/build/tests"
chmod +x "$ROOT/tests/fake_iperf.py"
gcc -std=c11 -Wall -Wextra -Werror -fsanitize=address,undefined -g -pthread \
  "$ROOT/tests/runner_test.c" "$ROOT/src/acap/app/iperf_runner.c" -o "$ROOT/build/tests/runner-test"
ASAN_OPTIONS=detect_leaks=1 "$ROOT/build/tests/runner-test" "$ROOT/tests/fake_iperf.py"
