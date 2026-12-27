#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# Full command-surface test for grayjay-cli.
#
# tests/Grayjay.Cli.Tests covers the CLI's logic in-process (argument parsing,
# the API client, the window provider, the host bootstrap, the registry). This
# script is the other half: it runs EVERY command and option against the real
# engine, the real Grayjay profile and the open internet, and checks exit codes
# and output shape.
#
# Every write is paired with a restore step (installed plugins, enable/disable,
# subscriptions, playlists, settings, persist keys), so a passing run leaves the
# profile as it found it. The two exceptions are documented in the final report.
#
# Usage: tests/command-matrix.sh
#   CLI_DLL=<path>          use a different build (default: Debug net8.0)
#   CLI_TIMEOUT=<seconds>   cap each CLI invocation (default 180)
#   SEARCH_QUERY=<query>    query used for the search/channel/video checks
#   GRAYJAY_TEST_SERVER_MODE=1  also test `serve --server` (binds all interfaces)
#   GRAYJAY_MATRIX_DOWNLOAD=1   also run a real `download` (opt-in: it transfers a video
#                               into the shared profile; the check deletes it again)
# ---------------------------------------------------------------------------
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CLI_DLL="${CLI_DLL:-$ROOT/src/Grayjay.Cli/bin/Debug/net8.0/grayjay-cli.dll}"
WORK="${WORK:-/tmp/opencode/matrix}"
SEARCH_QUERY="${SEARCH_QUERY:-grayjay}"
PROFILE="${GRAYJAY_PROFILE_DIR:-$HOME/.local/share/Grayjay}"
REGISTRY="$PROFILE/cli-daemon.json"
PERSIST_FILE="$PROFILE/uiPersistence"

# The enabled-plugin set, snapshotted before anything runs. Upstream prunes it whenever a
# plugin is not loadable at that instant (StatePlatform.UpdateAvailableClients, which
# SourceDelete triggers), so an install/delete cycle here can silently disable a plugin the
# user had. The cleanup puts this back verbatim.
ENABLED_SNAPSHOT="$(cat "$PROFILE/enabledClients" 2>/dev/null || true)"

CLI=(dotnet "$CLI_DLL")
mkdir -p "$WORK"
OUT=""; ERR=""; CODE=0

PASS=0; FAIL=0; SKIP=0
FAILED=()

c_ok=$'\033[32m'; c_bad=$'\033[31m'; c_skip=$'\033[33m'; c_hdr=$'\033[1m'; c_off=$'\033[0m'

ok()   { PASS=$((PASS+1)); printf '  %s✓%s %s\n' "$c_ok" "$c_off" "$1"; }
bad()  { FAIL=$((FAIL+1)); FAILED+=("$1"); printf '  %s✗%s %s\n' "$c_bad" "$c_off" "$1"; [ -n "${2:-}" ] && printf '      %s\n' "$(printf '%s' "$2" | head -c 400 | tr '\n' ' ')"; return 0; }
skip() { SKIP=$((SKIP+1)); printf '  %s-%s %s\n' "$c_skip" "$c_off" "$1"; }
section() { printf '\n%s%s%s\n' "$c_hdr" "$1" "$c_off"; }
die() { printf '\n%s%s%s\n' "$c_bad" "$1" "$c_off"; exit 2; }

# Run the CLI, capturing exit code plus stdout/stderr.
# Every command is bounded. A command that finishes its work and then never returns is
# indistinguishable from a working one except that the shell never comes back, so the bound is
# what turns that into an ordinary failure (exit 124) instead of a stuck test run.
CLI_TIMEOUT="${CLI_TIMEOUT:-180}"
run() {
    OUT_FILE="$WORK/out.txt"; ERR_FILE="$WORK/err.txt"
    timeout "$CLI_TIMEOUT" "${CLI[@]}" "$@" >"$OUT_FILE" 2>"$ERR_FILE"
    CODE=$?
    OUT="$(cat "$OUT_FILE")"
    ERR="$(cat "$ERR_FILE")"
    return 0
}
run_env() {
    local var="$1"; shift
    OUT_FILE="$WORK/out.txt"; ERR_FILE="$WORK/err.txt"
    env "$var" "${CLI[@]}" "$@" >"$OUT_FILE" 2>"$ERR_FILE"
    CODE=$?
    OUT="$(cat "$OUT_FILE")"
    ERR="$(cat "$ERR_FILE")"
    return 0
}

assert_code() {
    if [ "$CODE" = "$2" ]; then ok "$1"; else bad "$1 (exit $CODE, wanted $2)" "$ERR"; fi
}
assert_has() {  # on stdout
    if printf '%s' "$OUT" | grep -qF -- "$2"; then ok "$1"; else bad "$1 (stdout lacks '$2')" "$OUT"; fi
}
assert_err_has() {
    if printf '%s' "$ERR" | grep -qF -- "$2"; then ok "$1"; else bad "$1 (stderr lacks '$2')" "$ERR"; fi
}
assert_err_lacks() {
    if printf '%s' "$ERR" | grep -qF -- "$2"; then bad "$1 (stderr contains '$2')" "$ERR"; else ok "$1"; fi
}
assert_matches() {
    if printf '%s' "$OUT" | grep -qE -- "$2"; then ok "$1"; else bad "$1 (stdout does not match /$2/)" "$OUT"; fi
}
assert_json() {
    if printf '%s' "$OUT" | python3 -c 'import json,sys; json.load(sys.stdin)' 2>/dev/null; then ok "$1"; else bad "$1 (stdout is not JSON)" "$OUT"; fi
}
# assert_py <label> <python expression over `d`> -- pipe $OUT into python, `d` = parsed JSON
assert_py() {
    local label="$1" expr="$2"
    local result
    result="$(printf '%s' "$OUT" | python3 -c "
import json,sys
d=json.load(sys.stdin)
def ci(o,k):
    if isinstance(o,dict):
        for kk,vv in o.items():
            if kk.lower()==k.lower(): return vv
    return None
print('__OK__' if ($expr) else '__NO__')
" 2>/dev/null)"
    if [ "$result" = "__OK__" ]; then ok "$label"; else bad "$label (python check failed: $expr)" "$OUT"; fi
}
py_from_out() { printf '%s' "$OUT" | python3 -c "$1"; }
urlencode() { python3 -c 'import urllib.parse,sys;print(urllib.parse.quote(sys.argv[1],safe=""))' "$1"; }

command -v python3 >/dev/null || die "python3 is required for the JSON assertions"
[ -f "$CLI_DLL" ] || die "CLI not built: $CLI_DLL
Run: dotnet build $ROOT/Grayjay.Cli.slnx"

printf '%sGrayjay CLI command matrix%s\n' "$c_hdr" "$c_off"
printf '  cli         : %s\n' "$CLI_DLL"
printf '  profile     : %s\n' "$PROFILE"
printf '  search query: %s\n' "$SEARCH_QUERY"

# ---------------------------------------------------------------------------
section "0. Preconditions"
# ---------------------------------------------------------------------------
run plugins list --json
assert_code "plugins list --json" 0
assert_json "plugins list --json is JSON"

PLUGIN_ID="$(py_from_out '
import json,sys
d=json.load(sys.stdin)
for it in d if isinstance(d,list) else []:
    cfg=it.get("config") or it.get("Config") or {}
    pid=cfg.get("id") or cfg.get("ID")
    if pid: print(pid); break
' 2>/dev/null)"

AUTO_ENABLED=""
if [ -z "$PLUGIN_ID" ]; then
    # Fresh profile: enable one installed plugin so the content commands can run.
    run api GET Sources/Sources
    INSTALLED_ID="$(py_from_out '
import json,sys
d=json.load(sys.stdin)
for it in d if isinstance(d,list) else []:
    pid=it.get("id") or it.get("ID")
    if pid: print(pid); break
' 2>/dev/null)"
    [ -n "$INSTALLED_ID" ] || die "No Grayjay plugin is installed at all; install one first (see: grayjay-cli plugins official)."
    run plugins enable "$INSTALLED_ID"
    assert_code "plugins enable (precondition: enabling an installed plugin)" 0
    PLUGIN_ID="$INSTALLED_ID"
    AUTO_ENABLED="$INSTALLED_ID"
else
    ok "at least one plugin is enabled ($PLUGIN_ID)"
fi

# ---------------------------------------------------------------------------
section "1. Meta commands"
# ---------------------------------------------------------------------------
run version
assert_code "version" 0
assert_has "version prints the CLI name" "grayjay-cli"
assert_has "version prints the data directory" "data directory:"

# The engine writes some startup lines at Verbose on its own, whatever the setting says, and
# `version` reads the settings without booting the host. Without the console gate installed that
# early, they landed on a plain run.
assert_err_lacks "version is quiet on a plain run" "[INFO]"
run version --verbose
assert_code "version --verbose" 0
assert_err_has "version --verbose shows the engine's own logging" "[INFO]"

for h in help -h --help; do
    run "$h"
    assert_code "$h" 0
    assert_has "$h prints usage on stdout" "Usage: grayjay-cli"
done

run help download
assert_code "help <command>" 0
assert_has "help <command> prints that command's parameters" "--manifest"
assert_has "help <command> points at the global options" "Global options apply here too"

run help downloads
assert_code "help <command> with subcommands" 0
assert_has "help <command> lists every form of the command" "downloads active"

run download --help
assert_code "--help after a command" 0
assert_has "--help after a command prints its parameters" "--manifest"

run help nosuchcommand
assert_code "help <unknown command>" 1
assert_err_has "help <unknown command> is named" "unknown command: nosuchcommand"

run doctor
assert_code "doctor" 0
assert_has "doctor reports dotnet" "dotnet     :"
assert_has "doctor reports the server it booted" "server     :"
assert_has "doctor reports the plugin count" "plugins    :"
assert_has "doctor reports login availability" "login      :"

run
assert_code "no arguments" 1
assert_err_has "no arguments prints usage on stderr" "Usage: grayjay-cli"

run frobnicate
assert_code "unknown command" 1
assert_err_has "unknown command is named" "unknown command: frobnicate"

# ---------------------------------------------------------------------------
section "2. api passthrough"
# ---------------------------------------------------------------------------
run api GET Sources/SourceStates
assert_code "api GET" 0
assert_json "api GET returns JSON"

run api Sources/SourceStates
assert_code "api (no method) defaults to GET" 0
assert_json "api (no method) returns JSON"

run api GET Sources/SourceStates --compact
assert_code "api --compact" 0
assert_py "api --compact is a single line" "isinstance(d,list)"

if [ "$(printf '%s' "$OUT" | wc -l)" -eq 0 ]; then ok "api --compact is one line"; else bad "api --compact is one line (found newlines)"; fi

PLAYLIST_ID="selftest-$(date +%s)"
run api POST Playlists/CreateOrUpdate --body "{\"id\":\"$PLAYLIST_ID\",\"name\":\"grayjay-cli selftest\"}"
assert_code "api POST --body (creates a playlist)" 0

run playlists get "$PLAYLIST_ID"
assert_code "playlists get <id> (created playlist)" 0
assert_has "playlists get returns the created playlist" "grayjay-cli selftest"

run api DELETE "Playlists/Delete?id=$PLAYLIST_ID"
assert_code "api DELETE (removes the test playlist)" 0

run playlists get "$PLAYLIST_ID"
assert_code "playlists get after delete" 0
[ "$(printf '%s' "$OUT" | tr -d '[:space:]')" = "null" ] && ok "deleted playlist is gone" || bad "deleted playlist is gone" "$OUT"

# ---------------------------------------------------------------------------
section "3. plugins"
# ---------------------------------------------------------------------------
run plugins list
assert_code "plugins list" 0
assert_matches "plugins list names a plugin id" '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}'

run plugins
assert_code "plugins (default subcommand)" 0

run plugins list --json
assert_code "plugins list --json" 0
assert_py "plugins list --json is a non-empty array" "isinstance(d,list) and len(d)>0"

run plugins details "$PLUGIN_ID"
assert_code "plugins details <id>" 0
assert_json "plugins details returns JSON"

run plugins official --json
assert_code "plugins official (network)" 0
assert_py "plugins official lists installable plugins" "isinstance(d,list) and len(d)>0"

OFFICIAL_ID="$(py_from_out '
import json,sys
d=json.load(sys.stdin)
for it in d if isinstance(d,list) else []:
    pid=it.get("id") or it.get("ID")
    if pid: print(pid); break
' 2>/dev/null)"

if [ -z "$OFFICIAL_ID" ]; then
    skip "plugins install-official (no installable official plugin reported)"
else
    ok "picked official plugin $OFFICIAL_ID for the install/enable/disable/delete cycle"

    run plugins install-official "$OFFICIAL_ID"
    assert_code "plugins install-official <id>" 0

    run plugins list --json
    assert_py "installed plugin appears in plugins list" "any((ci(it,'id') or ci(ci(it,'config') or {},'id'))=='$OFFICIAL_ID' for it in (d if isinstance(d,list) else []))"

    run plugins details "$OFFICIAL_ID"
    assert_code "plugins details for the installed plugin" 0

    run plugins disable "$OFFICIAL_ID"
    assert_code "plugins disable <id>" 0

    run plugins list --json
    assert_py "disabled plugin is no longer enabled" "not any((ci(it,'id') or ci(ci(it,'config') or {},'id'))=='$OFFICIAL_ID' for it in (d if isinstance(d,list) else []))"

    run plugins enable "$OFFICIAL_ID"
    assert_code "plugins enable <id>" 0

    run plugins list --json
    assert_py "re-enabled plugin is enabled again" "any((ci(it,'id') or ci(ci(it,'config') or {},'id'))=='$OFFICIAL_ID' for it in (d if isinstance(d,list) else []))"

    run plugins delete "$OFFICIAL_ID"
    assert_code "plugins delete <id> (restores the install set)" 0

    run plugins list --json
    assert_py "deleted plugin is gone" "not any((ci(it,'id') or ci(ci(it,'config') or {},'id'))=='$OFFICIAL_ID' for it in (d if isinstance(d,list) else []))"
fi

run plugins install
assert_code "plugins install without a url" 1
assert_err_has "plugins install usage" "usage: grayjay-cli plugins install"

# ---------------------------------------------------------------------------
section "4. search"
# ---------------------------------------------------------------------------
run search "$SEARCH_QUERY" --json --wait 30000
assert_code "search <query> --json" 0
assert_json "search returns JSON"
assert_py "search returned results" "isinstance(ci(d,'Results'),list) and len(ci(d,'Results'))>0"
assert_py "search resolved at least one row (lazy pager + /ws)" "any(r.get('url') and r.get('name') for r in ci(d,'Results'))"

VIDEO_URL="$(py_from_out '
import json,sys
d=json.load(sys.stdin)
def ci(o,k):
    if isinstance(o,dict):
        for kk,vv in o.items():
            if kk.lower()==k.lower(): return vv
    return None
for r in (ci(d,"Results") or []):
    if r.get("url") and r.get("name"): print(r["url"]); break
' 2>/dev/null)"

run search "$SEARCH_QUERY" --type channel --json --wait 30000
assert_code "search --type channel" 0
assert_json "search --type channel returns JSON"

CHANNEL_URL="$(py_from_out '
import json,sys
d=json.load(sys.stdin)
def ci(o,k):
    if isinstance(o,dict):
        for kk,vv in o.items():
            if kk.lower()==k.lower(): return vv
    return None
for r in (ci(d,"Results") or []):
    if r.get("url") and r.get("name"): print(r["url"]); break
' 2>/dev/null)"

for t in playlist; do
    run search "$SEARCH_QUERY" --type "$t" --json --wait 30000
    assert_code "search --type $t" 0
    assert_json "search --type $t returns JSON"
done

run search "$SEARCH_QUERY" --all --json --wait 30000
assert_code "search --all" 0
assert_py "search --all flattens into an array" "isinstance(d,list)"

run search "$SEARCH_QUERY" --wait 30000
assert_code "search (text output)" 0
assert_has "search text output is labelled" "search results"

run search "$SEARCH_QUERY" --json --wait 1000
assert_code "search --wait 1000 (short wait)" 0
assert_json "search with a short wait still returns a pager"

[ -n "$VIDEO_URL" ] && ok "picked a video url: $VIDEO_URL" || bad "could not pick a video url from search"
[ -n "$CHANNEL_URL" ] && ok "picked a channel url: $CHANNEL_URL" || bad "could not pick a channel url from search"

# ---------------------------------------------------------------------------
section "5. home"
# ---------------------------------------------------------------------------
run home --json --wait 30000
assert_code "home --json" 0
assert_py "home returned rows" "isinstance(ci(d,'Results'),list) and len(ci(d,'Results'))>0"
assert_py "home resolved at least one row" "any(r.get('url') and r.get('name') for r in ci(d,'Results'))"

count_rows() { printf '%s' "$OUT" | python3 -c '
import json,sys
d=json.load(sys.stdin)
for k,v in d.items():
    if k.lower()=="results": print(len(v)); break
' 2>/dev/null; }

run home --json --page-size 20 --wait 30000
assert_code "home --page-size 20" 0
HOME_20="$(count_rows)"

run home --json --page-size 5 --wait 30000
assert_code "home --page-size 5" 0
assert_py "home --page-size 5 returns rows" "len(ci(d,'Results'))>=1"
HOME_5="$(count_rows)"
# Plugins only honour initialPageSize as a hint, so assert the request does not ask for
# more than requested relative to the explicit 20 baseline; the exact transmission of the
# query parameter is covered deterministically by the xUnit fake-server test.
if [ -n "$HOME_5" ] && [ -n "$HOME_20" ] && [ "$HOME_5" -le "$HOME_20" ]; then
    ok "home --page-size 5 is not larger than --page-size 20 ($HOME_5 <= $HOME_20 rows)"
else
    bad "home --page-size comparison (page-size 5: ${HOME_5:-?} rows, page-size 20: ${HOME_20:-?} rows)"
fi

run home --wait 30000
assert_code "home (text output)" 0
assert_has "home text output is labelled" "home"

run home --all --json --wait 30000
assert_code "home --all" 0
assert_py "home --all flattens into an array" "isinstance(d,list)"

# ---------------------------------------------------------------------------
section "6. channel / video / post / play / comments"
# ---------------------------------------------------------------------------
if [ -n "$CHANNEL_URL" ]; then
    run channel "$CHANNEL_URL"
    assert_code "channel <url>" 0
    assert_has "channel text output is labelled" "channel"

    run channel "$CHANNEL_URL" --json
    assert_code "channel --json" 0
    assert_json "channel --json returns JSON"

    run channel "$CHANNEL_URL" --content --json
    assert_code "channel --content" 0
    assert_json "channel --content returns JSON"
    assert_py "channel --content returned rows" "any(r.get('url') and r.get('name') for r in ci(d,'Results'))"

    # A post url is only discoverable here: posts cannot be searched for, and a video
    # url is not a post.
    POST_URL="$(py_from_out '
import json,sys
d=json.load(sys.stdin)
def ci(o,k):
    if isinstance(o,dict):
        for kk,vv in o.items():
            if kk.lower()==k.lower(): return vv
    return None
for r in (ci(d,"Results") or []):
    if r.get("url") and (ci(r,"contentType")==2 or ci(r,"textType") is not None):
        print(r["url"]); break
' 2>/dev/null)"
    [ -n "$POST_URL" ] && ok "picked a post url: $POST_URL" || skip "post (this channel has no posts)"

    run channel "$CHANNEL_URL" --content
    assert_code "channel --content (text output)" 0
    assert_has "channel --content text output is labelled" "channel content"
    assert_matches "channel --content rows say what they are" '^- \[(video|post|live)\]'

    run channel "$CHANNEL_URL" --content --all --json
    assert_code "channel --content --all" 0
    assert_py "channel --content --all flattens into an array" "isinstance(d,list)"
else
    skip "channel / channel --content (no channel url discovered)"
    POST_URL=""
fi

if [ -n "$VIDEO_URL" ]; then
    run video "$VIDEO_URL"
    assert_code "video <url>" 0
    assert_has "video text output is labelled" "video"

    run video "$VIDEO_URL" --json
    assert_code "video --json" 0
    assert_json "video --json returns JSON"
    # Details/VideoLoad returns { video: PlatformVideoDetails, local, superseded }; the
    # name lives under the wrapped video object.
    assert_py "video details carry a name" "bool(ci(ci(d,'video') or d,'name'))"

    run play "$VIDEO_URL" --json
    assert_code "play <url>" 0
    assert_json "play returns JSON"
    # Details/SourceAuto returns the upstream source descriptor; for HLS the URL is served by
    # the server itself, so --json carries the server-relative /details/... path (text mode
    # prints the absolute form via ResolveUrl).
    assert_py "play returned a playable url (absolute or server-relative)" "(ci(d,'url') or '').startswith('http') or (ci(d,'url') or '').startswith('/details/')"

    run play "$VIDEO_URL"
    assert_code "play (text output)" 0
    assert_matches "play text output prints an absolute url" '^https?://'

    run comments "$VIDEO_URL" --json
    assert_code "comments <url> --json" 0
    assert_json "comments returns JSON"

    run comments "$VIDEO_URL" --all --json
    assert_code "comments --all" 0
    assert_py "comments --all flattens into an array" "isinstance(d,list)"

    run comments "$VIDEO_URL"
    assert_code "comments (text output)" 0
    assert_has "comments text output is labelled" "comments"
else
    skip "video/play/comments (no video url discovered)"
fi

if [ -n "${POST_URL:-}" ]; then
    run post "$POST_URL"
    assert_code "post <url>" 0
    assert_matches "post text output is not json" '^[^{]'

    run post "$POST_URL" --json
    assert_code "post <url> --json" 0
    assert_json "post --json returns JSON"
    # Details/PostLoad returns { post: PlatformPostDetails }.
    assert_py "post details carry a name" "bool(ci(ci(d,'post') or d,'name'))"

    # A video url is not a post: upstream must refuse it cleanly, not crash.
    if [ -n "$VIDEO_URL" ]; then
        run post "$VIDEO_URL" --json
        if [ "$CODE" = 3 ]; then
            assert_err_has "post <video url> carries the upstream reason" "Unsupported content type"
        else
            bad "post <video url> should be refused (exit $CODE, wanted 3)" "$ERR"
        fi
    fi
else
    skip "post <url> (no post url discovered)"
fi

run post
assert_code "post without a url" 1
assert_err_has "post usage" "usage: grayjay-cli post <url>"

run comments
assert_code "comments without a url" 1
assert_err_has "comments usage" "usage: grayjay-cli comments"

# ---------------------------------------------------------------------------
section "7. history / playlists / downloads / subscriptions"
# ---------------------------------------------------------------------------
run history
assert_code "history" 0
assert_has "history text output is labelled" "history"

run history --json
assert_code "history --json" 0
assert_json "history --json returns JSON"

run history --all --json
assert_code "history --all" 0
assert_py "history --all flattens into an array" "isinstance(d,list)"

run playlists
assert_code "playlists" 0
assert_has "playlists text output is labelled" "playlists"

run playlists --json
assert_code "playlists --json" 0
assert_py "playlists returns an array" "isinstance(d,list)"

run playlists get definitely-not-a-playlist
assert_code "playlists get <unknown id>" 0
[ "$(printf '%s' "$OUT" | tr -d '[:space:]')" = "null" ] && ok "unknown playlist is a null body" || bad "unknown playlist is a null body" "$OUT"

run downloads list
assert_code "downloads list" 0
assert_json "downloads list returns JSON"

if [ -n "$VIDEO_URL" ]; then
    run downloads sources "$VIDEO_URL"
    assert_code "downloads sources <url>" 0
    assert_json "downloads sources returns JSON"
fi

run downloads sources
assert_code "downloads sources without a url" 1
assert_err_has "downloads usage" "usage: grayjay-cli downloads"

run downloads active
assert_code "downloads active" 0
assert_json "downloads active returns JSON"

run download
assert_code "download without a url" 1
assert_err_has "download usage" "usage: grayjay-cli download <url>"

# A real transfer writes files into the shared data directory and needs a plugin that can serve
# the url, so it is opt-in. The check removes what it downloaded through the API afterwards,
# which also deletes the files.
if [ -n "$VIDEO_URL" ] && [ "${GRAYJAY_MATRIX_DOWNLOAD:-0}" = "1" ]; then
    run download "$VIDEO_URL" --wait "${GRAYJAY_MATRIX_DOWNLOAD_WAIT:-180000}" --json
    assert_code "download <url>" 0

    # A browser-backed plugin (YouTube and friends) leaves the CEF child's own log lines on
    # stdout, so the payload is the first JSON value in the stream rather than all of it.
    DLOAD="$(py_from_out '
import json,sys
raw=sys.stdin.read().lstrip()
d,_=json.JSONDecoder().raw_decode(raw)
paths=[s.get("filePath") for s in (d.get("videoSources") or []) + (d.get("audioSources") or [])]
print(json.dumps({"id":d.get("id"),"paths":[p for p in paths if p]}))
' 2>/dev/null)"

    if [ "$(printf '%s' "$DLOAD" | python3 -c 'import json,sys; print("yes" if json.load(sys.stdin).get("paths") else "no")' 2>/dev/null)" = "yes" ]; then
        ok "download reported a local file"
    else
        bad "download reported a local file" "$DLOAD"
    fi

    DLOAD_BODY="$(printf '%s' "$DLOAD" | python3 -c 'import json,sys; print(json.dumps(json.load(sys.stdin).get("id")))' 2>/dev/null)"
    if [ -n "$DLOAD_BODY" ] && [ "$DLOAD_BODY" != "null" ]; then
        run api POST "Download/DeleteDownload" --body "$DLOAD_BODY"
        assert_code "download cleanup (restores state)" 0
    else
        bad "download --json did not carry the platform id needed for cleanup" "$DLOAD"
    fi
else
    skip "download <url> (set GRAYJAY_MATRIX_DOWNLOAD=1, with a video url, to run a real transfer)"
fi

run subscriptions list
assert_code "subscriptions list" 0
assert_json "subscriptions list returns JSON"

if [ -n "$CHANNEL_URL" ]; then
    ENC="$(urlencode "$CHANNEL_URL")"
    run subscriptions subscribe "$CHANNEL_URL"
    assert_code "subscriptions subscribe <url>" 0

    run api GET "Subscriptions/IsSubscribed?url=$ENC"
    assert_code "IsSubscribed after subscribe" 0
    assert_has "subscribe is recorded" "true"

    run subscriptions latest --json
    assert_code "subscriptions latest --json" 0
    assert_json "subscriptions latest returns JSON"

    run subscriptions latest --all --json
    assert_code "subscriptions latest --all" 0
    assert_py "subscriptions latest --all flattens into an array" "isinstance(d,list)"

    run subscriptions unsubscribe "$CHANNEL_URL"
    assert_code "subscriptions unsubscribe <url> (restores state)" 0

    run api GET "Subscriptions/IsSubscribed?url=$ENC"
    assert_code "IsSubscribed after unsubscribe" 0
    assert_has "unsubscribe is recorded" "false"
else
    skip "subscriptions subscribe/unsubscribe/latest (no channel url discovered)"
fi

run subscriptions frobnicate
assert_code "subscriptions unknown subcommand" 1
assert_err_has "subscriptions unknown subcommand is named" "unknown subscriptions subcommand"

# ---------------------------------------------------------------------------
section "8. settings"
# ---------------------------------------------------------------------------
run settings get
assert_code "settings get" 0
assert_py "settings get returns an object" "isinstance(d,dict) and len(d)>0"

run settings source-get "$PLUGIN_ID"
assert_code "settings source-get <id>" 0
assert_json "settings source-get returns JSON"

# Flip one source setting and put it back, so the write path is proven and the
# profile is untouched afterwards.
read -r SRC_KEY SRC_ORIG SRC_NEW <<<"$(printf '%s' "$OUT" | python3 -c '
import json,sys
d=json.load(sys.stdin)
o=None
for k,v in d.items():
    if k.lower()=="object": o=v
if not isinstance(o,dict) or not o: print(""); raise SystemExit
def as_bool(v):
    s=str(v).strip().lower()
    return {"true":True,"false":False,"1":True,"0":False}.get(s)
for k,v in o.items():
    b=as_bool(v)
    if b is not None:
        print(k, str(v).lower(), ("false" if b else "true")); break
else:
    k,v=list(o.items())[0]; print(k, str(v).lower(), str(v).lower())
' 2>/dev/null)"

if [ -n "${SRC_KEY:-}" ]; then
    run settings source-set "$PLUGIN_ID" "$SRC_KEY" "$SRC_NEW"
    assert_code "settings source-set <id> <key> <value>" 0
    assert_has "source-set reports success" "true"

    run settings source-get "$PLUGIN_ID"
    assert_py "source-set value is readable back" "str(ci(ci(d,'object') or {},'$SRC_KEY')).lower()=='$SRC_NEW'"

    run settings source-set "$PLUGIN_ID" "$SRC_KEY" "$SRC_ORIG"
    assert_code "settings source-set restore" 0

    run settings source-get "$PLUGIN_ID"
    assert_py "source setting restored to its original value" "str(ci(ci(d,'object') or {},'$SRC_KEY')).lower()=='$SRC_ORIG'"
else
    skip "settings source-set (no source setting found to flip)"
fi

PERSIST_EXISTED=0
[ -f "$PERSIST_FILE" ] && PERSIST_EXISTED=1
PERSIST_KEY="grayjay.cli.selftest"

run settings set "$PERSIST_KEY" true
assert_code "settings set <key> <value>" 0

run api GET "Settings/PersistGet?key=$PERSIST_KEY"
assert_code "read the persisted key back" 0
assert_has "persisted value is readable" "true"

# Clean up: remove the key we added (upstream exposes no delete endpoint).
if [ "$PERSIST_EXISTED" = "1" ]; then
    if python3 - "$PERSIST_FILE" "$PERSIST_KEY" <<'PY'
import json,sys
path,key=sys.argv[1],sys.argv[2]
d=json.load(open(path))
d.pop(key,None)
json.dump(d,open(path,"w"))
PY
    then ok "persist key removed from the existing store"; else bad "persist key removed from the existing store"; fi
else
    if rm -f "$PERSIST_FILE"; then ok "test persist store removed (it did not exist before)"; else bad "test persist store removed"; fi
fi

# ---------------------------------------------------------------------------
section "9. serve / --attach / --base-url"
# ---------------------------------------------------------------------------
serve_json="$WORK/serve.json"
serve_err="$WORK/serve.err"
rm -f "$serve_json" "$serve_err"

"${CLI[@]}" serve >"$serve_json" 2>"$serve_err" &
SERVE_PID=$!

DAEMON_URL=""; DAEMON_TOKEN=""
for _ in $(seq 1 120); do
    if [ -s "$serve_json" ]; then
        DAEMON_URL="$(python3 -c 'import json,sys
try: print(json.load(open(sys.argv[1])).get("url",""))
except Exception: print("")' "$serve_json" 2>/dev/null)"
        DAEMON_TOKEN="$(python3 -c 'import json,sys
try: print(json.load(open(sys.argv[1])).get("token",""))
except Exception: print("")' "$serve_json" 2>/dev/null)"
        [ -n "$DAEMON_URL" ] && [ -n "$DAEMON_TOKEN" ] && break
    fi
    sleep 0.5
done

if [ -z "$DAEMON_URL" ]; then
    bad "serve printed its url/token" "$(head -c 400 "$serve_json" 2>/dev/null)"
    kill "$SERVE_PID" 2>/dev/null
else
    ok "serve printed url/token ($DAEMON_URL)"
    printf '%s' "$DAEMON_TOKEN" | grep -qE '^[0-9a-f]{32}$' && ok "serve generated a 32-hex-char token" || bad "serve generated a 32-hex-char token" "$DAEMON_TOKEN"
    [ -f "$REGISTRY" ] && ok "serve wrote the daemon registry" || bad "serve wrote the daemon registry"

    run --attach plugins list
    assert_code "--attach plugins list" 0

    run --attach plugins list --json
    assert_code "--attach plugins list --json" 0
    assert_json "--attach returns JSON"

    run --attach api GET Sources/SourceStates
    assert_code "--attach api GET" 0

    run api GET Sources/SourceStates --base-url "$DAEMON_URL" --token "$DAEMON_TOKEN"
    assert_code "--base-url/--token target a running server" 0

    run api GET Sources/Sources --base-url "$DAEMON_URL" --token wrong-token
    assert_code "a bad token fails with exit code 3" 3

    run --attach --window-id alt plugins list
    assert_code "--attach --window-id" 0

    kill -TERM "$SERVE_PID" 2>/dev/null
    wait "$SERVE_PID" 2>/dev/null
    SERVE_CODE=$?
    [ "$SERVE_CODE" = "0" ] && ok "serve exits 0 on SIGTERM" || bad "serve exits 0 on SIGTERM (exit $SERVE_CODE)"
    [ ! -f "$REGISTRY" ] && ok "SIGTERM removed the daemon registry" || bad "SIGTERM removed the daemon registry"

    run --attach plugins list
    assert_code "--attach without a daemon fails" 1
    assert_err_has "--attach without a daemon explains why" "No running daemon found"
fi

# serve with an explicit token (the other half of the token option).
rm -f "$serve_json"
"${CLI[@]}" serve --token matrix-selftest-token >"$serve_json" 2>"$serve_err" &
SERVE_PID=$!
EXPLICIT_TOKEN=""
for _ in $(seq 1 120); do
    EXPLICIT_TOKEN="$(python3 -c 'import json,sys
try: print(json.load(open(sys.argv[1])).get("token",""))
except Exception: print("")' "$serve_json" 2>/dev/null)"
    [ -n "$EXPLICIT_TOKEN" ] && break
    sleep 0.5
done
if [ "$EXPLICIT_TOKEN" = "matrix-selftest-token" ]; then ok "serve --token uses the supplied token"; else bad "serve --token uses the supplied token" "$EXPLICIT_TOKEN"; fi
kill -TERM "$SERVE_PID" 2>/dev/null; wait "$SERVE_PID" 2>/dev/null

# serve --no-token: the token check is dropped for clients that cannot send the _token header
# (an external media player opening a playback url). The registry and the printed token follow.
rm -f "$serve_json"
"${CLI[@]}" serve --no-token >"$serve_json" 2>"$serve_err" &
SERVE_PID=$!
NOTOKEN_URL=""; NOTOKEN_TOKEN="set"
for _ in $(seq 1 120); do
    if [ -s "$serve_json" ]; then
        NOTOKEN_URL="$(python3 -c 'import json,sys
try: print(json.load(open(sys.argv[1])).get("url","") or "")
except Exception: print("")' "$serve_json" 2>/dev/null)"
        NOTOKEN_TOKEN="$(python3 -c 'import json,sys
try: print(json.load(open(sys.argv[1])).get("token") or "")
except Exception: print("set")' "$serve_json" 2>/dev/null)"
        [ -n "$NOTOKEN_URL" ] && break
    fi
    sleep 0.5
done
if [ -n "$NOTOKEN_URL" ]; then
    ok "serve --no-token printed its url ($NOTOKEN_URL)"
    [ -z "$NOTOKEN_TOKEN" ] && ok "serve --no-token prints no token" || bad "serve --no-token prints no token" "$NOTOKEN_TOKEN"

    # The point of the flag: a request with no header at all is served, where the default
    # server answers 550. Done over the socket rather than through the CLI, which always
    # would have a token if one existed.
    NOTOKEN_CODE="$(python3 -c 'import sys,urllib.request
try:
    print(urllib.request.urlopen(sys.argv[1], timeout=20).status)
except Exception as e:
    print(getattr(e, "code", type(e).__name__))' "$NOTOKEN_URL/Sources/SourceStates" 2>/dev/null)"
    [ "$NOTOKEN_CODE" = "200" ] && ok "an untoken'd request is served when the check is off" || bad "an untoken'd request is served when the check is off" "$NOTOKEN_CODE"
else
    bad "serve --no-token printed its url" "$(head -c 400 "$serve_json" 2>/dev/null)"
fi
kill -TERM "$SERVE_PID" 2>/dev/null; wait "$SERVE_PID" 2>/dev/null

if [ "${GRAYJAY_TEST_SERVER_MODE:-0}" = "1" ]; then
    rm -f "$serve_json"
    "${CLI[@]}" serve --server >"$serve_json" 2>"$serve_err" &
    SERVE_PID=$!
    SERVER_URL=""
    for _ in $(seq 1 120); do
        SERVER_URL="$(python3 -c 'import json,sys
try: print(json.load(open(sys.argv[1])).get("url",""))
except Exception: print("")' "$serve_json" 2>/dev/null)"
        [ -n "$SERVER_URL" ] && break
        sleep 0.5
    done
    case "$SERVER_URL" in *:11338*) ok "serve --server binds port 11338 ($SERVER_URL)";; *) bad "serve --server binds port 11338" "$SERVER_URL";; esac
    kill -TERM "$SERVE_PID" 2>/dev/null; wait "$SERVE_PID" 2>/dev/null
else
    skip "serve --server (opt-in: set GRAYJAY_TEST_SERVER_MODE=1)"
fi

# ---------------------------------------------------------------------------
section "10. windows / login"
# ---------------------------------------------------------------------------
run_env GRAYJAY_CLI_NO_WINDOWS=1 login "$PLUGIN_ID"
assert_code "login without a window provider" 2
assert_err_has "login explains the missing provider" "Grayjay.Cli.Login"

run login
assert_code "login without an id" 1
assert_err_has "login usage" "usage: grayjay-cli login"

run logout "$PLUGIN_ID"
assert_code "logout <id>" 0

run logout
assert_code "logout without an id" 1
assert_err_has "logout usage" "usage: grayjay-cli logout"

if [ -x "$ROOT/tests/login-fixture.sh" ]; then
    if "$ROOT/tests/login-fixture.sh" >"$WORK/login-fixture.log" 2>&1; then
        ok "tests/login-fixture.sh: plugin install + browser login + cookie persistence + delete"
    else
        bad "tests/login-fixture.sh" "$(tail -20 "$WORK/login-fixture.log")"
    fi
else
    skip "tests/login-fixture.sh (not executable)"
fi

# ---------------------------------------------------------------------------
section "11. cleanup"
# ---------------------------------------------------------------------------
if [ -n "$AUTO_ENABLED" ]; then
    run plugins disable "$AUTO_ENABLED"
    assert_code "restore: disable the plugin the matrix enabled" 0
else
    skip "restore: nothing to disable (no plugin was enabled by the matrix)"
fi

# The disable above only undoes what this run enabled. A plugin the user already had can still
# have been dropped from enabledClients (upstream prunes it for anything not loadable at that
# instant), so write the snapshot back. No server is running by now, so the file stands.
if [ -n "$ENABLED_SNAPSHOT" ]; then
    if printf '%s' "$ENABLED_SNAPSHOT" >"$PROFILE/enabledClients"; then
        ok "restore: enabled plugin set left as found"
    else
        bad "restore: enabled plugin set left as found" "could not write $PROFILE/enabledClients"
    fi
fi

if [ -f "$REGISTRY" ]; then
    bad "cleanup: no daemon registry left behind" "$REGISTRY"
else
    ok "cleanup: no daemon registry left behind"
fi

# ---------------------------------------------------------------------------
printf '\n%sSummary%s\n' "$c_hdr" "$c_off"
printf '  passed: %d\n  failed: %d\n  skipped: %d\n' "$PASS" "$FAIL" "$SKIP"
if [ "$FAIL" -gt 0 ]; then
    printf '\n  %sFailed checks:%s\n' "$c_bad" "$c_off"
    for f in "${FAILED[@]}"; do printf '    - %s\n' "$f"; done
    exit 1
fi
printf '\n  %sAll checks passed.%s\n' "$c_ok" "$c_off"
exit 0
