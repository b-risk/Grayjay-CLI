#!/usr/bin/env bash
# End-to-end test for plugin login + cookie persistence.
#
# It installs a local fixture plugin (tests/fixtures/login-plugin) whose login page sets a
# session cookie and then continues to a completion URL - exactly the shape a real provider
# has - and asserts that grayjay-cli:
#
#   1. installs the plugin,
#   2. reports it as logged out,
#   3. completes the login flow through the Playwright window provider (real Chromium,
#      real request/cookie capture, upstream's own capture logic),
#   4. still reports logged-in from a *separate process* (auth was persisted, encrypted),
#   5. clears the stored auth on logout.
#
# The browser runs headless, so no display or human is needed. The plugin is removed again
# at the end unless SKIP_CLEANUP=1.
#
# Note: the CLI deliberately uses the shared Grayjay profile (~/.local/share/Grayjay), so
# this test touches the same data directory a desktop install would use.
#
# Usage: tests/login-fixture.sh
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PORT="${PORT:-8099}"
PLUGIN_ID="9f1c1b6e-0000-4000-8000-00000000f1ac"
FIXTURE_SRC="$ROOT/tests/fixtures/login-plugin"

CLI_DLL="${CLI_DLL:-$ROOT/src/Grayjay.Cli/bin/Debug/net8.0/grayjay-cli.dll}"
if [ ! -f "$CLI_DLL" ]; then
  echo "[test] building CLI first"
  dotnet build "$ROOT/Grayjay.Cli.slnx" -v q >/dev/null
fi

cli() { dotnet "$CLI_DLL" "$@"; }

fail() { echo "[test] FAIL: $*" >&2; exit 1; }
pass() { echo "[test] ok: $*"; }

has_logged_in() {
  cli api GET Sources/SourceStates 2>/dev/null | python3 -c "
import json, sys
want = '$PLUGIN_ID'
for entry in json.load(sys.stdin):
    if (entry.get('config') or {}).get('id') == want:
        print('true' if entry.get('hasLoggedIn') else 'false')
        sys.exit(0)
print('absent')
"
}

WORK="$(mktemp -d)"
SERVER_PID=""
cleanup() {
  [ -n "$SERVER_PID" ] && kill "$SERVER_PID" 2>/dev/null || true
  rm -rf "$WORK"
  if [ "${SKIP_CLEANUP:-0}" != "1" ]; then
    cli plugins delete "$PLUGIN_ID" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

echo "[test] serving fixture on 127.0.0.1:$PORT"
cp "$FIXTURE_SRC"/* "$WORK/"
sed -i "s/__PORT__/$PORT/g" "$WORK/FixtureConfig.json"
(cd "$WORK" && python3 -m http.server "$PORT" --bind 127.0.0.1 >"$WORK/http.log" 2>&1) &
SERVER_PID=$!

for _ in $(seq 1 40); do
  curl -sf -o /dev/null "http://localhost:$PORT/FixtureConfig.json" && break
  sleep 0.25
done
curl -sf -o /dev/null "http://localhost:$PORT/FixtureConfig.json" || fail "fixture http server did not start"

echo "[test] installing fixture plugin"
cli plugins install "http://localhost:$PORT/FixtureConfig.json" >/dev/null 2>&1 || fail "plugin install failed"
pass "plugin installed"

[ "$(has_logged_in)" = "false" ] || fail "expected the plugin to start logged out (got $(has_logged_in))"
pass "plugin starts logged out"

echo "[test] logging in (headless Chromium)"
LOGIN_RESULT="$(GRAYJAY_CLI_BROWSER_HEADLESS=1 cli login "$PLUGIN_ID" 2>/dev/null | tail -1)" || fail "login command failed"
[ "$LOGIN_RESULT" = "true" ] || fail "login returned '$LOGIN_RESULT' instead of true"
pass "login flow completed"

[ "$(has_logged_in)" = "true" ] || fail "auth did not persist (separate process reports $(has_logged_in))"
pass "auth persisted across processes (encrypted store)"

echo "[test] logging out"
cli logout "$PLUGIN_ID" >/dev/null 2>&1 || fail "logout failed"
[ "$(has_logged_in)" = "false" ] || fail "logout did not clear auth (reports $(has_logged_in))"
pass "logout cleared stored auth"

echo
echo "[test] PASS - plugin login, encrypted cookie persistence and logout all work end to end"
