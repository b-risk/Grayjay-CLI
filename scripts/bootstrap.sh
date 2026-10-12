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

# --- Make git-lfs failures non-fatal -----------------------------------------
# We only need managed (C#/JS) sources for a headless build, plus a few LFS-tracked
# binaries which scripts/native-deps.sh fetches explicitly at the end of this script.
# A PATH shim makes any git-lfs filter invocation a no-op so checkouts never fail.
SHIM_DIR="$ROOT/.tools"
if ! command -v git-lfs >/dev/null 2>&1; then
  mkdir -p "$SHIM_DIR"
  printf '#!/bin/sh\nexit 0\n' > "$SHIM_DIR/git-lfs"
  chmod +x "$SHIM_DIR/git-lfs"
  export PATH="$SHIM_DIR:$PATH"
  echo "[bootstrap] git-lfs not installed; using no-op shim at $SHIM_DIR/git-lfs"
fi

if [ -d "$GRAYJAY_DIR/.git" ]; then
  echo "[bootstrap] grayjay/ already present - fetching pinned ref"
  git -C "$GRAYJAY_DIR" fetch --tags origin || true
else
  echo "[bootstrap] cloning $GRAYJAY_REPO -> grayjay/"
  git clone "$GRAYJAY_REPO" "$GRAYJAY_DIR"
fi

echo "[bootstrap] checking out $GRAYJAY_REF"
git -C "$GRAYJAY_DIR" checkout "$GRAYJAY_REF"

echo "[bootstrap] initialising nested submodules (Grayjay.Engine, SyncServer, FUTO.MDNS, JustCef)"
git -C "$GRAYJAY_DIR" submodule update --init --recursive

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
