# Releasing

wasm2cs is not published as a NuGet package. Its releases are git tags
(`v0.1.0` ... `v0.21.0`, ...) with a GitHub release each, and the projects that
build on it pin a tag: [linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs)
points its `external/wasm2cs` submodule at one, the way a Go module requires a
tagged version of [wasm2go](https://github.com/goccy/wasm2go).

## Making a release

The version is `<Version>` in `Directory.Build.props`, and it follows
[semantic versioning](https://semver.org/) (0.x while the generated code's API
can still change: a change that breaks generated code or its runtime raises the
minor version, anything else the patch version).

1. In a pull request, raise `<Version>`.
2. Merge it. On the push to main, `tag.yml` (`scripts/release-tag.sh`) tags
   that commit `v<Version>` and publishes a GitHub release whose notes list the
   pull requests merged since the previous tag.

Nothing else is needed: no one pushes tags by hand, and a push to main whose
version already has a tag does nothing. Tags are never moved; a fix is a new
version.

To see what a push would do: `GITHUB_REPOSITORY=guitarrapc/wasm2cs scripts/release-tag.sh --dry-run`
(needs `gh` signed in).

## Past releases

wasm2cs had no tags until v0.21.0. The releases before it were tagged after
the fact: `scripts/release-history.txt` lists them, one per wasm2cs commit a
linuxwasm2cs release translated its kernel with (v0.1.0 for linuxwasm2cs
v0.1.0, ..., v0.21.0 for linuxwasm2cs v0.19.0; two linuxwasm2cs releases that
kept the same commit share one). `scripts/release-tag.sh` tags each listed
release that has no tag yet, so the list only ever grows by mistake: new
releases come from `<Version>`.

GitHub's workflow token cannot create a tag on a commit whose
`.github/workflows` differ from main's (that takes the `workflows`
permission), so the past tags were pushed from a clone
(`git tag v<version> <commit>` for each line, then `git push origin --tags`);
`release-tag.sh` then publishes the missing GitHub releases of tags that
exist.

## Moving a consumer to a release

In linuxwasm2cs:

```sh
git -C external/wasm2cs fetch --tags origin
git -C external/wasm2cs checkout v0.22.0
git add external/wasm2cs
```

then regenerate the kernel as its README's "Updating" says. Its CI fails when
the submodule commit is not a wasm2cs `v*` tag.
