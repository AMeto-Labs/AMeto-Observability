#!/usr/bin/env bash
# Whether a version is to carry `latest`, for a step's outputs: latest=true or latest=false.
#
#   is-latest.sh <version>
#
# A demo build never is. A release is, unless a newer one is out: a job of an older release that is
# run again after that must not take `latest` back. So it is asked where `latest` is set, and not
# once for the whole run.
set -euo pipefail

version="${1:?the version}"
final='^v[0-9]+(\.[0-9]+){2,3}$'
latest=false
if [[ "$version" =~ $final ]]; then
  tags=$(git ls-remote --tags --refs origin 'refs/tags/v*')
  newest=$( { sed 's|.*refs/tags/||' <<< "$tags" | grep -E "$final" || true; echo "$version"; } | sort -V | tail -1)
  if [[ "$newest" == "$version" ]]; then latest=true; fi
fi
echo "latest=$latest"
