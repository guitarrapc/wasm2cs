#!/usr/bin/env bash
# Tags the checked-out commit v<Version>, the <Version> of Directory.Build.props, and publishes a
# GitHub release for it, unless that tag already exists. tag.yml runs it on every push to main,
# so merging a version bump is the release. --dry-run prints what it would do and changes nothing.
# Needs git, gh (GH_TOKEN with contents: write) and GITHUB_REPOSITORY.
set -euo pipefail

dry_run=
[ "${1:-}" = "--dry-run" ] && dry_run=1

root=$(cd "$(dirname "$0")/.." && pwd)
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' "$root/Directory.Build.props" | head -n 1)
if ! printf '%s' "$version" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'; then
	echo "release-tag: <Version> in Directory.Build.props is '$version', not a semantic version" >&2
	exit 1
fi
tag="v$version"
repo=${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is not set}
sha=$(git -C "$root" rev-parse HEAD)

# Every v* tag, newest version first.
tags=$(gh api "repos/$repo/git/matching-refs/tags/v" --jq '.[].ref | sub("^refs/tags/"; "")' | sort -V -r)
if printf '%s\n' "$tags" | grep -qx "$tag"; then
	echo "release-tag: $tag already exists; nothing to do"
	exit 0
fi
latest=$(printf '%s\n' "$tags" | grep -v '^$' | head -n 1 || true)
if [ -n "$latest" ] && [ "$(printf '%s\n%s\n' "$latest" "$tag" | sort -V | tail -n 1)" != "$tag" ]; then
	echo "release-tag: $tag is lower than the latest tag $latest: raise <Version>" >&2
	exit 1
fi

if [ -n "$dry_run" ]; then
	echo "release-tag: would tag $sha as $tag (latest: ${latest:-none}) and publish its release"
	exit 0
fi
if [ "${GITHUB_REF:-}" != "refs/heads/main" ]; then
	echo "release-tag: only main is tagged (GITHUB_REF is '${GITHUB_REF:-}'); use --dry-run elsewhere" >&2
	exit 1
fi
gh api "repos/$repo/git/refs" -f ref="refs/tags/$tag" -f sha="$sha" >/dev/null
prerelease=()
case "$version" in *-*) prerelease=(--prerelease) ;; esac
gh release create "$tag" --repo "$repo" --verify-tag --title "$tag" --generated-notes ${latest:+--notes-start-tag "$latest"} "${prerelease[@]}"
echo "release-tag: tagged $sha as $tag and published its release"
