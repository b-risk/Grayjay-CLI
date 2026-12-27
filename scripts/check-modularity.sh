#!/usr/bin/env bash
# Checks that this repository contains only CLI code.
#
# The upstream application is cloned into grayjay/ by scripts/bootstrap.sh and is
# git-ignored, so the CLI reaches it through ProjectReference only. This script fails
# if that ever changes: vendored upstream trees, upstream source files in the index,
# or CLI code that reimplements an upstream namespace.
#
# Usage: scripts/check-modularity.sh
set -uo pipefail

cd "$(dirname "$0")/.." || exit 2

status=0
fail() { echo "FAIL: $*" >&2; status=1; }

echo "Modularity check"

# 1. The upstream checkout must not be part of the repository.
if ! grep -qE '^/grayjay/$' .gitignore 2>/dev/null; then
  fail "grayjay/ is not ignored in .gitignore"
fi

vendored=$(git ls-files | grep -E '^(grayjay|upstream)/' || true)
if [ -n "$vendored" ]; then
  fail "upstream files are tracked:"
  echo "$vendored" | sed 's/^/  /' >&2
fi

# 2. No tracked source may define an upstream namespace. Upstream types are used, not copied.
reimplemented=$(git grep -lE '^[[:space:]]*namespace[[:space:]]+Grayjay\.(ClientServer|Engine|Desktop)(\.|$|;)' -- '*.cs' || true)
if [ -n "$reimplemented" ]; then
  fail "these files reimplement upstream namespaces:"
  echo "$reimplemented" | sed 's/^/  /' >&2
fi

# 3. Every reference to upstream must be a ProjectReference into the cloned tree,
#    and the standalone HTTP client must have no reference at all.
refs=$(git grep -hE '<ProjectReference' -- '*.csproj' || true)
# ProjectReference paths use backslashes on Windows and forward slashes elsewhere, so
# match on the directory name only.
bad_refs=$(printf '%s\n' "$refs" | grep -v 'grayjay' | grep -v 'Grayjay\.Cli' || true)
if [ -n "$bad_refs" ]; then
  fail "project references that point outside the CLI and the cloned upstream tree:"
  printf '%s\n' "$bad_refs" | sed 's/^/  /' >&2
fi

if git grep -qE '<ProjectReference' -- 'src/Grayjay.Cli.Client/*.csproj'; then
  fail "Grayjay.Cli.Client must stay a plain HTTP client with no Grayjay assembly reference"
fi

# 4. The upstream checkout, when present, must be unmodified.
if [ -d grayjay ]; then
  dirty=$(git status --porcelain -- grayjay | wc -l | tr -d ' ')
  if [ "$dirty" != "0" ]; then
    fail "$dirty modified or untracked entries inside the cloned upstream tree"
  fi
  echo "  cloned upstream tree: present, unmodified"
else
  echo "  cloned upstream tree: absent (run scripts/bootstrap.sh to build)"
fi

echo "  tracked files: $(git ls-files | wc -l | tr -d ' ')"
echo "  upstream files tracked: $(git ls-files | grep -cE '^(grayjay|upstream)/' || true) (expected 0)"
echo "  references into the cloned tree: $(printf '%s\n' "$refs" | grep -c 'grayjay' || true)"
printf '%s\n' "$refs" | grep 'grayjay' | sed 's/^[[:space:]]*/    /' || true

if [ "$status" -eq 0 ]; then
  echo "PASS: the repository contains CLI code only"
else
  echo "Modularity check failed" >&2
fi

exit "$status"
