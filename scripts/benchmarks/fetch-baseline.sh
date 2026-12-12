#!/usr/bin/env bash
# Finds the release to compare a benchmark run with and fetches its NativeAOT
# build, for .github/workflows/benchmark.yml. The baseline is the highest
# vX.Y.Z tag that is an ancestor of HEAD and is not the tag being released.
# Its linux-x64 .tar.gz is the publish output that release shipped (minus the
# *.dbg symbols, which the size metric leaves out anyway, see
# scripts/linux/build-packages.sh), so nothing has to be published again.
#
# Usage: fetch-baseline.sh <dir>
#   dir   an empty or missing directory to download and unpack into
#
# Environment (all set by GitHub Actions except GH_TOKEN):
#   GITHUB_ENV         where the result goes: PGNIMBUS_BENCH_BASELINE_REF and
#                      PGNIMBUS_BENCH_BASELINE_PUBLISH_DIR, or
#                      PGNIMBUS_BENCH_BASELINE_NOTE saying why there are none
#   GITHUB_REPOSITORY  owner/repo
#   GITHUB_REF         refs/tags/vX.Y.Z on a release
#   GH_TOKEN           for `gh release download`; read access is enough
#
# Needs the repository's history and tags (checkout with fetch-depth: 0).
# Never fails: without a baseline the benchmark still measures this build.

set -euo pipefail

DEST="$1"

give_up() {
    echo "::warning title=No benchmark baseline::$1"
    echo "PGNIMBUS_BENCH_BASELINE_NOTE=$1" >>"$GITHUB_ENV"
    exit 0
}

# A tag with a suffix (v1.2.3-rc.1) is a prerelease and doesn't match. GitHub's
# own prerelease flag is not asked: release.yml sets it on every release, and
# it is taken off by hand later, or never.
released="${GITHUB_REF#refs/tags/}"
tag=$(git tag --list 'v*' --merged HEAD --sort=-v:refname \
    | awk -v released="$released" '/^v[0-9]+\.[0-9]+\.[0-9]+$/ && $0 != released && !found { print; found = 1 }') ||
    give_up "the tags could not be listed"
[[ -n "$tag" ]] || give_up "no earlier release tag is an ancestor of this commit"

base="pgNimbus-${tag#v}-linux-x64"
mkdir -p "$DEST"
echo "Baseline: $tag ($base.tar.gz)"
gh release download "$tag" --repo "$GITHUB_REPOSITORY" --dir "$DEST" \
    --pattern "$base.tar.gz" --pattern SHA256SUMS.txt ||
    give_up "$tag's linux-x64 build could not be downloaded"

# Exactly this file's line: `sha256sum -c` over the whole list would look for
# every other asset too.
awk -v file="$base.tar.gz" '$2 == file' "$DEST/SHA256SUMS.txt" >"$DEST/expected.txt" ||
    give_up "$tag has no SHA256SUMS.txt"
[[ -s "$DEST/expected.txt" ]] || give_up "$tag's SHA256SUMS.txt does not list $base.tar.gz"
(cd "$DEST" && sha256sum --check --strict expected.txt) ||
    give_up "$tag's linux-x64 build does not match its SHA256SUMS.txt"

tar -xzf "$DEST/$base.tar.gz" -C "$DEST" || give_up "$tag's linux-x64 build could not be unpacked"
[[ -f "$DEST/$base/PgNimbus.App" ]] || give_up "$tag's linux-x64 build holds no $base/PgNimbus.App"

{
    echo "PGNIMBUS_BENCH_BASELINE_REF=$tag"
    echo "PGNIMBUS_BENCH_BASELINE_PUBLISH_DIR=$(cd "$DEST/$base" && pwd)"
} >>"$GITHUB_ENV"
