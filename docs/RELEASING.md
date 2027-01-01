# Releasing

```
feature ──PR──▶ release/v1.1.0 ──PR──▶ main ──▶ tag v1.1.0, GitHub Release, Docker image
feature ──PR──▶       │
                      └── by hand ──▶ v1.1.0-rc.1 for the demo servers
```

Several features go into one release. The branch of the release names its version, and its merge into `main` is the
release: nothing else changes `main`, and nothing else publishes.

| Step | What runs | Workflow |
|------|-----------|----------|
| PR of a feature into `release/v*` | the solution is built; the test classes the PR adds or changes, and those of the install scripts when it changes one; the client with its tests when `client/` is touched | `feature.yml` |
| PR of the release into `main` | the full suite, and a check that the version can be released | `tests.yml` |
| Merge of the release | the full suite on the merge commit (seconds when the PR passed on the same files), then the release | `release.yml` |
| By hand on a release branch | a demo build, without tests | `demo.yml` |

## 1. Open a release

```bash
git fetch origin
git push origin origin/main:refs/heads/release/v1.1.0
```

The version is `v` and three or four numbers, and is above the newest release.

### Its Claude sessions

Each release has a session of its own, titled `Release v1.1.0`. Each feature is a separate session **started from it**, so
that the features stand under their release as its children:

- the release's session starts the features, follows their pull requests, and takes the release through the demo builds to
  `main`. It writes no feature itself;
- a feature's session works in a worktree of its own, cut from the release branch, and ends in one pull request into that
  branch.

A worktree is cut from the local branch, which does not follow the merges by itself. Before starting a feature:

```bash
git fetch origin release/v1.1.0:release/v1.1.0
```

## 2. Put features into it

Branch from the release branch, and open the pull request **into it**, not into `main`:

```bash
gh pr create --base release/v1.1.0
```

A feature is merged once it has been read, nothing serious is open and its `feature` run is green; the owner is not asked
for each one. That run does not say that the tests the PR left alone still pass: run those that stand on the changed code
locally. What is missed shows in the pull request of the release (step 4), where it holds the whole release.

Right after the first feature is merged, open the pull request of the release into `main`, as in step 4.

A pull request moved here from another base (`gh pr edit <number> --base release/v1.1.0`) starts no run by itself:
push to it, or close and reopen it.

What the upgrade needs the reader to know goes into `.github/release-body.md`, in the PR of the feature that needs it.

## 3. Try it on the demo servers

Actions → **Demo build** → Run workflow → the release branch, or:

```bash
gh workflow run demo.yml --ref release/v1.1.0
```

Each run publishes a `v1.1.0-rc.N`. N goes up by one with every demo build and does not start again for the next release:

- `ghcr.io/ameto-labs/ameto:v1.1.0-rc.N`, and the moving tag `:rc`, which is the newest demo build of any release;
- a GitHub pre-release with the Linux archive and its checksum. If the release branch changes `.github/workflows`, GitHub
  allows no pre-release of it, and the archive is an artifact of the run.

`:latest` stays on the last release, and servers are not offered a demo build as an update. A server that runs one is
offered no update either, not even the release it became: move it by hand.

## 4. Release

```bash
gh pr create --base main --head release/v1.1.0 --title "Release v1.1.0"
```

Open it right after the first feature is merged, not when they are all in: every push to the branch from then on runs the
full suite there. Before that GitHub opens none, as the two branches are the same commit. That it is open says nothing of
when the release is made.

**Its merge publishes the version, and takes the owner's word on that very release.** So does closing or deleting a
`release/*` branch. With that word, and the features in and the run green, merge it with a **merge commit**; the release
notes list the features by their pull requests, and a squash would lose them.

The release is out in under ten minutes. If a job of it failed, "Re-run failed jobs" on that `Release` run finishes it;
the version stays.

## A fix that cannot wait

It is a release of one feature: a branch of the next free version from `main`, and the same steps. A release that was
open meanwhile takes `main` in (by a pull request into it), and a higher number if its own is now below the newest: a
branch of another name, and its pull requests moved to it.

## The sink

`Serilog.Sinks.Ameto` has a version of its own, in its `.csproj`. It goes to NuGet when a release that changes that
version reaches `main` (`publish-nuget.yml`).
