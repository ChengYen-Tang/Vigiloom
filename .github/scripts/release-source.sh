#!/usr/bin/env bash
set -euo pipefail

if [[ "$GITHUB_REF" != "refs/heads/release/$1" ]]; then
  echo "Publish only from release/$1." >&2
  exit 1
fi

# A promotion is a fast-forward or a merge of master with no release-only edits.
source="$(git rev-parse HEAD)"
if ! git merge-base --is-ancestor "$source" origin/master; then
  if ! source="$(git rev-parse --verify --quiet 'HEAD^2')" ||
     ! git merge-base --is-ancestor "$source" origin/master ||
     ! git diff --quiet "$source" HEAD --; then
    echo "Merge changes into master first, then promote master to release/$1." >&2
    exit 1
  fi
fi
printf 'sha=%s\n' "$source" >> "$GITHUB_OUTPUT"
