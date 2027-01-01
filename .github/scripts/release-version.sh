#!/usr/bin/env bash
# The version a release branch names, for a workflow's outputs: release/v1.1.0 -> v1.1.0.
#
#   release-version.sh <branch> [<commit>]
#
# Prints `version=` and `previous=` (the newest release, which the release notes start from), and
# fails on a branch that names no version, and on a version that is out already or is not above the
# newest one: servers look for an update above their own version and would never be offered it.
# The pull request of the release asks this, so that the answer comes before the merge.
#
# <commit> is given after the merge. A version that is out AS THAT COMMIT is then accepted: it is
# the same release being run again.
set -euo pipefail

branch="${1:?the release branch}"
commit="${2:-}"

fail() { echo "::error::$*" >&2; exit 1; }

final='^v[0-9]+(\.[0-9]+){2,3}$'
version="${branch#release/}"
if [[ "$branch" != release/* || ! "$version" =~ $final ]]; then
  fail "'$branch' is not a release branch. main takes only release/v<version>, as release/v1.1.0; a feature goes to that branch (docs/RELEASING.md)."
fi

# Demo builds (v1.1.0-rc.1) and the tags of the sink are not releases of the server.
tags=$(git ls-remote --tags --refs origin 'refs/tags/v*')
released=$(sed 's|.*refs/tags/||' <<< "$tags" | grep -E "$final" || true)

if grep -qxF "$version" <<< "$released"; then
  at=$(awk -v ref="refs/tags/$version" '$2 == ref { print $1 }' <<< "$tags")
  if [[ -z "$commit" || "$at" != "$commit" ]]; then
    fail "$version is released already, as commit $at. Give the release a new number: a branch of another name."
  fi
fi

previous=$(grep -vxF "$version" <<< "$released" | sort -V | tail -1 || true)
if [[ -n "$previous" && "$(printf '%s\n' "$previous" "$version" | sort -V | tail -1)" != "$version" ]]; then
  fail "$version is not above $previous, the newest release: no server would be offered it as an update."
fi

echo "version=$version"
echo "previous=$previous"
