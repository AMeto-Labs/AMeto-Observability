#!/usr/bin/env bash
# Makes the kept directories (server/bench/fixtures) again: each release over an empty directory, then the answers of v1.1.2:
#   keep.sh <bench binary> <releases> <work directory> <fixtures>
# `releases` is what get-release.sh made, with the build of commit 1879538a beside them (docs/rust/BENCH.md says how).
# Takes fourteen minutes: two of the servers wait for the roll-up of metrics, which comes every five. The first pass makes points of
# five minutes, the second one points of an hour out of them: a directory of each.
set -euo pipefail
bench=$1 releases=$2 work=$3 fixtures=$4
expected=$releases/v1.1.2
mkdir -p "$work"

one() { # tag, port, seconds of background work, settings of the release…
  local tag=$1 port=$2 rest=$3; shift 3
  if "$bench" seed --server "$releases/$tag" --release "$tag" --to "$work/seed/$tag" --port "$port" --rest "$rest" "$@" \
    && "$bench" keep --server "$expected" --directory "$work/seed/$tag" --to "$fixtures/$tag" --work "$work/keep/$tag" --port "$port"
  then echo "$tag is kept"; else echo "$tag FAILED"; return 1; fi > >(tee "$work/$tag.txt" | tail -n 1) 2>&1
}

running=()
one v1.1.2 18810 640 & running+=($!)
# Trace segments of version 4 were written by a setting alone.
one v1.0.7.84 18820 330 --setting Ameto__Traces__SegmentFormatV4=true & running+=($!)
one v1.0.2 18830 0 & running+=($!)
one v1.0.7.37 18840 0 & running+=($!)
one commit-1879538a 18850 0 & running+=($!)
one v1.0.7.65 18860 0 & running+=($!)
one v1.0.7.180 18870 0 & running+=($!)
failed=0
for id in "${running[@]}"; do wait "$id" || failed=1; done
exit $failed
