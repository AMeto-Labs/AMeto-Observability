#!/usr/bin/env bash
# Downloads released builds of the server for this machine, checks them against their SHA256SUMS and unpacks them:
#   get-release.sh <directory> v1.0.2 v1.0.7.47 …      ->  <directory>/v1.0.2/Ameto.Server(.exe)
# Needs the GitHub CLI, signed in or not: the repository is public.
set -euo pipefail
repository=AMeto-Labs/AMeto-Observability
into=$1; shift
case "$(uname -s)" in
  Linux) kind=linux-x64.tar.gz ;;
  *)     kind=win-x64.zip ;;
esac

if [ $# -ne 1 ]; then
  # One run for each: a step that fails ends a run at once, which it would not do in a function called with "||" after it.
  failed=0
  for tag in "$@"; do bash "$0" "$into" "$tag" || { echo "$tag FAILED"; failed=1; }; done
  exit $failed
fi

tag=$1
file="ameto-$tag-$kind"
dl="$into/dl/$tag"
if [ -d "$into/$tag" ]; then echo "$tag is there"; exit; fi
rm -rf "$into/$tag.part"
mkdir -p "$dl" "$into/$tag.part"
gh release download "$tag" --repo "$repository" --dir "$dl" --clobber --pattern "$file" --pattern SHA256SUMS.txt
(cd "$dl" && grep " \\*\\?$file\$" SHA256SUMS.txt | sha256sum --check --quiet --strict)
case $kind in
  *.zip) unzip -q "$dl/$file" -d "$into/$tag.part" ;;
  *)     tar -xzf "$dl/$file" -C "$into/$tag.part" ;;
esac
mv "$into/$tag.part" "$into/$tag"
rm -r "$dl"
echo "$tag is ready"
