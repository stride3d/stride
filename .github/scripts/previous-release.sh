#!/usr/bin/env bash
# previous-release.sh <tag> <tag-match> [<range-end>]
#
# Prints the tag of the release before <tag>, among the tags that match <tag-match> ('releases/*'),
# or nothing when there is none. It is the previous release by version, which may be on its release
# branch rather than an ancestor of <range-end>:
#  - a prerelease (4.5.15-beta) starts from the previous release of its X.Y, beta or stable
#    (4.5.14-beta, else 4.5.13); the first one of its X.Y (4.5.11-beta), from the previous
#    stable release (4.4.4);
#  - a stable release (4.5.13), from the previous stable release (4.4.4), skipping the
#    prereleases;
#  - an empty <tag>, for a branch or a commit (master), from the highest stable release that
#    doesn't contain <range-end>.
# Only X.Y.Z[.W] versions count, so old tags such as launcher/22 are never picked.
#
# <tag> may not exist yet: <range-end>, its commit, is then needed when no stable release is found.
set -euo pipefail

TAG="$1"
TAG_MATCH="$2"
TO="${3:-$TAG}"
FROM=""

if [ -n "$TAG" ]; then
  TO_VERSION="${TAG##*/}"
  BASE="${TO_VERSION%%-*}"
  MAJOR_MINOR_OF_TO=$(cut -d. -f1-2 <<< "$BASE")
  # The highest tag whose version (v) passes the awk condition $2 and sorts below $1. sort -V
  # compares digit runs as numbers (beta10 > beta9, 4.4.10 > 4.4.9).
  tag_below() {
    { git tag --list "$TAG_MATCH" | awk -F/ -v to="$TO_VERSION" -v base="$BASE" -v mm="$MAJOR_MINOR_OF_TO" "{ v = \$NF } $2 { print v \"\t\" \$0 }"
      printf '%s\t\n' "$1"; } \
      | sort -t$'\t' -k1,1V | awk -F'\t' '$2 == "" && !done { print prev; done = 1 } { prev = $2 }'
  }
  [ "$TO_VERSION" != "$BASE" ] && FROM=$(tag_below "$TO_VERSION" 'index(v, mm ".") == 1 && v ~ /^[0-9]+(\.[0-9]+)+(-.+)?$/ && v != to && v != base')
  [ -z "$FROM" ] && FROM=$(tag_below "$BASE" 'v ~ /^[0-9]+(\.[0-9]+)+$/ && split(v, p, ".") >= 3 && v != base')
else
  FROM=$(git tag --list "$TAG_MATCH" --no-contains "$TO" 2>/dev/null | awk -F/ '$NF ~ /^[0-9]+(\.[0-9]+)+$/ && split($NF, p, ".") >= 3' \
    | sort -V | tail -n 1 || true)
fi
# Last resort (no stable release): nearest matching tag of any kind.
[ -z "$FROM" ] && FROM=$(git describe --tags --abbrev=0 --match "$TAG_MATCH" "$TO^" 2>/dev/null || true)
echo "$FROM"
