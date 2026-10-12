#!/usr/bin/env bash
# Materialise the Git-LFS-tracked native binaries that upstream ships next to
# Grayjay.ClientServer (ffmpeg, libcurlshim.so, libcurl-impersonate.so, ...).
#
# Why this exists: the pinned Grayjay.Desktop checkout stores these files in Git LFS.
# A plain `git clone`/rsync leaves 130-byte pointer files behind, so plugin HTTP that
# impersonates a browser (libcurl-impersonate) and any media muxing/downloading that
# shells out to ffmpeg would silently fail. This script fetches the *real* bytes straight
# from the repository's LFS endpoint and verifies them by sha256.
#
# Usage:
#   scripts/native-deps.sh [--rid linux-x64] [--all]
#
#   (no args)   fetch the deps a headless CLI actually needs: ffmpeg, libcurlshim.so,
#               libcurl-impersonate.so
#   --all       materialise every LFS pointer in the deps directory (adds
#               FUTO.Updater.Client, libsteam_api.so, ...)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GRAYJAY_REPO="${GRAYJAY_REPO:-https://gitlab.futo.org/videostreaming/Grayjay.Desktop.git}"

RID=""
FETCH_ALL=0
while [ $# -gt 0 ]; do
  case "$1" in
    --rid) RID="${2:?--rid needs a value}"; shift 2 ;;
    --rid=*) RID="${1#*=}"; shift ;;
    --all) FETCH_ALL=1; shift ;;
    -h|--help) sed -n '2,26p' "$0"; exit 0 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$RID" ]; then
  case "$(uname -m)" in
    x86_64|amd64) RID="linux-x64" ;;
    aarch64|arm64) RID="linux-arm64" ;;
    *) echo "unsupported architecture $(uname -m); pass --rid" >&2; exit 2 ;;
  esac
fi

DEPS_DIR="$ROOT/grayjay/Grayjay.ClientServer/deps/$RID"
if [ ! -d "$DEPS_DIR" ]; then
  echo "[native-deps] $DEPS_DIR does not exist - run scripts/bootstrap.sh first" >&2
  exit 1
fi

WANTED_DEFAULT="ffmpeg libcurlshim.so libcurl-impersonate.so"

RID="$RID" DEPS_DIR="$DEPS_DIR" WANTED_DEFAULT="$WANTED_DEFAULT" FETCH_ALL="$FETCH_ALL" \
GRAYJAY_REPO="$GRAYJAY_REPO" python3 - <<'PY'
import hashlib, json, os, sys, urllib.request

rid     = os.environ["RID"]
deps    = os.environ["DEPS_DIR"]
wanted  = os.environ["WANTED_DEFAULT"].split()
all_    = os.environ["FETCH_ALL"] == "1"
repo    = os.environ["GRAYJAY_REPO"]

def read_pointer(path):
    """Return (oid, size) when `path` is a Git-LFS pointer, else None."""
    try:
        with open(path, "r", errors="replace") as handle:
            lines = handle.read(200).splitlines()
    except OSError:
        return None
    if not lines or not lines[0].startswith("version https://git-lfs"):
        return None
    oid = size = None
    for line in lines:
        if line.startswith("oid sha256:"):
            oid = line.split(":", 1)[1].strip()
        elif line.startswith("size "):
            size = int(line.split(" ", 1)[1].strip())
    return (oid, size) if oid and size is not None else None

names = sorted(os.listdir(deps)) if all_ else wanted
targets = []
for name in names:
    path = os.path.join(deps, name)
    if not os.path.isfile(path):
        continue
    pointer = read_pointer(path)
    if pointer is None:
        print(f"[native-deps] {name}: already materialised, skipping")
        continue
    targets.append((name, path, pointer[0], pointer[1]))

if not targets:
    print("[native-deps] nothing to fetch")
    sys.exit(0)

batch = {
    "operation": "download",
    "transfers": ["basic"],
    "objects": [{"oid": oid, "size": size} for _, _, oid, size in targets],
}

endpoint = repo.rstrip("/") + ".git/info/lfs/objects/batch" if not repo.endswith(".git") else repo + "/info/lfs/objects/batch"
body = json.dumps(batch).encode()
request = urllib.request.Request(
    endpoint,
    data=body,
    headers={
        "Accept": "application/vnd.git-lfs+json",
        "Content-Type": "application/vnd.git-lfs+json",
        "User-Agent": "grayjay-cli-native-deps/1",
    },
)
with urllib.request.urlopen(request, timeout=120) as response:
    payload = json.load(response)

objects = {obj["oid"]: obj for obj in payload.get("objects", [])}

for name, path, oid, size in targets:
    obj = objects.get(oid)
    if obj is None or "actions" not in obj:
        print(f"[native-deps] {name}: LFS server did not offer a download", file=sys.stderr)
        sys.exit(1)

    print(f"[native-deps] {name}: fetching {size} bytes ({rid})", flush=True)
    request = urllib.request.Request(obj["actions"]["download"]["href"], headers={"User-Agent": "grayjay-cli-native-deps/1"})
    with urllib.request.urlopen(request, timeout=1800) as response, open(path + ".part", "wb") as handle:
        digest = hashlib.sha256()
        while True:
            chunk = response.read(1 << 20)
            if not chunk:
                break
            digest.update(chunk)
            handle.write(chunk)

    if digest.hexdigest() != oid:
        os.unlink(path + ".part")
        print(f"[native-deps] {name}: sha256 mismatch, discarded", file=sys.stderr)
        sys.exit(1)

    os.replace(path + ".part", path)
    os.chmod(path, 0o755)
    print(f"[native-deps] {name}: ok (sha256 verified)")
PY

echo "[native-deps] done"
