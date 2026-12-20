#!/usr/bin/env bash
# Tags wasm2cs releases and publishes a GitHub release for each new tag:
# - every past release in scripts/release-history.txt that has no tag yet, oldest first;
# - the checked-out commit as v<Version> (Directory.Build.props), unless that tag already exists.
# tag.yml runs it on every push to main, so merging a version bump is the release.
# --dry-run prints what it would do and changes nothing.
# Needs git, gh (GH_TOKEN with contents: write) and GITHUB_REPOSITORY.
set -euo pipefail

dry_run=
[ "${1:-}" = "--dry-run" ] && dry_run=1

root=$(cd "$(dirname "$0")/.." && pwd)
repo=${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is not set}
semver='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'

if [ -z "$dry_run" ] && [ "${GITHUB_REF:-}" != "refs/heads/main" ]; then
	echo "release-tag: only main is tagged (GITHUB_REF is '${GITHUB_REF:-}'); use --dry-run elsewhere" >&2
	exit 1
fi

# Every v* tag.
tags=$(gh api "repos/$repo/git/matching-refs/tags/v" --jq '.[].ref | sub("^refs/tags/"; "")')
has_tag() { printf '%s\n' "$tags" | grep -qx "$1"; }
latest() { printf '%s\n' "$tags" | sed '/^$/d' | sort -V | tail -n 1; }
higher() { [ "$(printf '%s\n%s\n' "$1" "$2" | sort -V | tail -n 1)" = "$2" ] && [ "$1" != "$2" ]; }

# make_release <tag> <sha> <notes or empty for generated notes>
make_release() {
	local tag=$1 sha=$2 notes=$3 prev
	prev=$(latest)
	if [ -n "$prev" ] && ! higher "$prev" "$tag"; then
		echo "release-tag: $tag is not higher than the latest tag $prev" >&2
		exit 1
	fi
	if [ -n "$dry_run" ]; then
		echo "release-tag: would tag $sha as $tag (previous: ${prev:-none}) and publish its release"
	else
		gh api "repos/$repo/git/refs" -f ref="refs/tags/$tag" -f sha="$sha" >/dev/null </dev/null
		local args=(--repo "$repo" --verify-tag --title "$tag")
		case "$tag" in *-*) args+=(--prerelease) ;; esac
		if [ -n "$notes" ]; then
			args+=(--notes "$notes")
		else
			args+=(--generate-notes ${prev:+--notes-start-tag "$prev"})
		fi
		gh release create "$tag" "${args[@]}" >/dev/null </dev/null
		echo "release-tag: tagged $sha as $tag and published its release"
	fi
	tags=$(printf '%s\n%s\n' "$tags" "$tag")
}

current=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' "$root/Directory.Build.props" | head -n 1)

# Past releases.
while read -r version sha note; do
	case "$version" in '' | '#'*) continue ;; esac
	printf '%s' "$version" | grep -Eq "$semver" || { echo "release-tag: release-history.txt: '$version' is not a semantic version" >&2; exit 1; }
	notes="Tagged after the fact: the wasm2cs commit that ${note:-a past release} translated its kernel with."
	if has_tag "v$version"; then
		# GITHUB_TOKEN cannot create a tag on a commit whose workflows differ from main's (that
		# needs the workflows permission), so past tags are pushed by a person; give each its release.
		if ! gh release view "v$version" --repo "$repo" >/dev/null 2>&1 </dev/null; then
			if [ -n "$dry_run" ]; then
				echo "release-tag: would publish the release of the existing tag v$version"
			else
				gh release create "v$version" --repo "$repo" --verify-tag --title "v$version" --notes "$notes" "--latest=$([ "$version" = "$current" ] && echo true || echo false)" >/dev/null </dev/null
				echo "release-tag: published the release of the existing tag v$version"
			fi
		fi
		continue
	fi
	gh api "repos/$repo/commits/$sha" --jq .sha >/dev/null </dev/null
	make_release "v$version" "$sha" "$notes"
done < "$root/scripts/release-history.txt"

# The current version.
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' "$root/Directory.Build.props" | head -n 1)
if ! printf '%s' "$version" | grep -Eq "$semver"; then
	echo "release-tag: <Version> in Directory.Build.props is '$version', not a semantic version" >&2
	exit 1
fi
if has_tag "v$version"; then
	echo "release-tag: v$version already exists; nothing more to do"
	exit 0
fi
make_release "v$version" "$(git -C "$root" rev-parse HEAD)" ""
