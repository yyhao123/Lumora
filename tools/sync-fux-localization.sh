#!/usr/bin/env bash
# Check (or refresh) the verbatim FUXGen2 localization copies.
#
# The recorded commit and git blob SHA-1 of each file live in
# tools/fux-localization-sync.txt. This script never writes into a
# FUXGen2 checkout. See the note file for why there are 8 files.
#
#   tools/sync-fux-localization.sh
#       Verify Shiguang.Localization matches the recorded blobs.
#
#   tools/sync-fux-localization.sh --check /path/to/FUXGen2
#       Also byte-compare those files with FuX.Core.Aot/ in that checkout.
#
#   tools/sync-fux-localization.sh --copy /path/to/FUXGen2
#       Copy FuX.Core.Aot/<path> into Shiguang.Localization/<path>, then
#       require the bytes to still match the recorded commit. A newer
#       FUXGen2 commit will fail this check until the note is updated
#       on purpose. Copy never writes under the FUXGen2 path.

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
NOTE="$ROOT/tools/fux-localization-sync.txt"
DEST="$ROOT/Shiguang.Localization"

if [[ ! -f "$NOTE" ]]; then
  echo "missing $NOTE" >&2
  exit 1
fi

commit=""
declare -a RELS=()
declare -A SHAS=()
while IFS= read -r line || [[ -n "$line" ]]; do
  [[ "$line" =~ ^[[:space:]]*# ]] && continue
  [[ -z "${line//[[:space:]]/}" ]] && continue
  if [[ "$line" =~ ^commit[[:space:]]+([0-9a-f]{40})$ ]]; then
    commit="${BASH_REMATCH[1]}"
    continue
  fi
  if [[ "$line" =~ ^([0-9a-f]{40})[[:space:]]+([^[:space:]]+)$ ]]; then
    sha="${BASH_REMATCH[1]}"
    rel="${BASH_REMATCH[2]}"
    RELS+=("$rel")
    SHAS["$rel"]="$sha"
    continue
  fi
  echo "unrecognized line in $NOTE: $line" >&2
  exit 1
done < "$NOTE"

if [[ -z "$commit" || ${#RELS[@]} -eq 0 ]]; then
  echo "note file is missing a commit or file list" >&2
  exit 1
fi

usage() {
  echo "usage: tools/sync-fux-localization.sh [--check DIR | --copy DIR]" >&2
  exit 2
}

mode="verify"
fux_root=""
if [[ $# -eq 0 ]]; then
  mode="verify"
elif [[ $# -eq 2 && "$1" == "--check" ]]; then
  mode="check"
  fux_root="$2"
elif [[ $# -eq 2 && "$1" == "--copy" ]]; then
  mode="copy"
  fux_root="$2"
else
  usage
fi

real_dest="$(cd "$DEST" && pwd)"
if [[ -n "$fux_root" ]]; then
  if [[ ! -d "$fux_root/FuX.Core.Aot" ]]; then
    echo "not a FUXGen2 checkout (missing FuX.Core.Aot): $fux_root" >&2
    exit 1
  fi
  real_fux="$(cd "$fux_root" && pwd)"
  case "$real_dest" in
    "$real_fux"|"$real_fux"/*)
      echo "refusing to write inside the FUXGen2 checkout: $real_fux" >&2
      exit 1
      ;;
  esac
fi

if [[ "$mode" == "copy" ]]; then
  for rel in "${RELS[@]}"; do
    src="$real_fux/FuX.Core.Aot/$rel"
    target="$real_dest/$rel"
    if [[ ! -f "$src" ]]; then
      echo "missing source file: $src" >&2
      exit 1
    fi
    mkdir -p "$(dirname "$target")"
    cp -- "$src" "$target"
  done
fi

failed=0
for rel in "${RELS[@]}"; do
  target="$real_dest/$rel"
  if [[ ! -f "$target" ]]; then
    echo "missing copy: $target" >&2
    failed=1
    continue
  fi
  actual="$(git hash-object -- "$target")"
  if [[ "$actual" != "${SHAS[$rel]}" ]]; then
    echo "blob mismatch: $rel" >&2
    echo "  recorded ${SHAS[$rel]}" >&2
    echo "  actual   $actual" >&2
    failed=1
  fi
  if [[ -n "$fux_root" ]]; then
    src="$real_fux/FuX.Core.Aot/$rel"
    if [[ ! -f "$src" ]]; then
      echo "missing source file: $src" >&2
      failed=1
    elif ! cmp -s -- "$src" "$target"; then
      echo "bytes differ from FUXGen2 checkout: $rel" >&2
      failed=1
    fi
  fi
done

if [[ "$failed" -ne 0 ]]; then
  echo "localization copies do not match FUXGen2 $commit" >&2
  exit 1
fi

echo "Shiguang.Localization matches FUXGen2 $commit (${#RELS[@]} files)"
