#!/usr/bin/env bash
# Fetch the upstream Grayjay.Desktop sources we build against, pinned to a known
# commit. We never vendor Grayjay's code into this repo - we reference it.
#
# Usage: scripts/bootstrap.sh
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GRAYJAY_DIR="$ROOT/grayjay"
GRAYJAY_REPO="${GRAYJAY_REPO:-https://gitlab.futo.org/videostreaming/Grayjay.Desktop.git}"
GRAYJAY_REF="${GRAYJAY_REF:-e13f4fe05ab57cfbb321b2c2787f6c0532dbe3b2}"

# --- Keep Git LFS out of the checkout -----------------------------------------
# Upstream tracks its native binaries in Git LFS, but a headless build does not need LFS to
# succeed: scripts/native-deps.sh fetches the two or three binaries that are actually used
# straight from the repository's LFS endpoint, and verifies them by sha256 afterwards.
#
# LFS still breaks the checkout on a machine where it is configured but not installed, which is
# what a fresh machine looks like once an earlier `git lfs install` has written filter entries
# into ~/.gitconfig: git runs `git-lfs filter-process`, the binary is not there, and the checkout
# stops partway through. That is worse than it sounds, because the abort happens before the
# submodules are initialised, so the build then fails on types that live in them.
#
# Clearing the filter commands below keeps every machine on the same path: the checkout leaves
# 130-byte pointer files and scripts/native-deps.sh materialises the real bytes afterwards.
LFS_OFF=(
  -c filter.lfs.process=
  -c filter.lfs.smudge=
  -c filter.lfs.clean=
  -c filter.lfs.required=false
)
if command -v git-lfs >/dev/null 2>&1; then
  echo "[bootstrap] git-lfs found; native binaries still come from scripts/native-deps.sh"
else
  echo "[bootstrap] git-lfs not installed; checkout leaves pointer files for scripts/native-deps.sh"
fi

if [ -d "$GRAYJAY_DIR/.git" ]; then
  echo "[bootstrap] grayjay/ already present - fetching pinned ref"
  git "${LFS_OFF[@]}" -C "$GRAYJAY_DIR" fetch --tags origin || true
else
  echo "[bootstrap] cloning $GRAYJAY_REPO -> grayjay/"
  git "${LFS_OFF[@]}" clone "$GRAYJAY_REPO" "$GRAYJAY_DIR"
fi

echo "[bootstrap] checking out $GRAYJAY_REF"
git "${LFS_OFF[@]}" -C "$GRAYJAY_DIR" checkout "$GRAYJAY_REF"

echo "[bootstrap] initialising nested submodules (Grayjay.Engine, SyncServer, FUTO.MDNS, JustCef)"
git "${LFS_OFF[@]}" -C "$GRAYJAY_DIR" submodule update --init --recursive

# --- Materialise the LFS-tracked native deps ---------------------------------
# Without this, deps/<rid>/ffmpeg, libcurlshim.so and libcurl-impersonate.so stay as
# 130-byte pointer files and the features that need them fail at runtime.
if [ "${SKIP_NATIVE_DEPS:-0}" != "1" ]; then
  echo "[bootstrap] fetching LFS native deps (ffmpeg, libcurlshim, libcurl-impersonate)"
  "$ROOT/scripts/native-deps.sh" || {
    echo "[bootstrap] WARNING: could not fetch native deps; downloads and browser-impersonating" >&2
    echo "            plugin HTTP may fail. Retry with scripts/native-deps.sh" >&2
  }
fi

echo "[bootstrap] done."
echo
echo "Runtime native deps:"
echo "  ffmpeg:            $(command -v ffmpeg || echo 'bundled copy in deps/ (see above)')"
echo "  libcurlshim.so / libcurl-impersonate.so: fetched by scripts/native-deps.sh"
