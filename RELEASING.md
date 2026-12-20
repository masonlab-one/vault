# Releasing

How a change reaches nuget.org. No API key is stored anywhere; publishing uses nuget.org trusted publishing.

## Flow

```mermaid
sequenceDiagram
    autonumber
    actor Dev as Contributor
    actor M as Maintainer
    participant GH as GitHub
    participant CI as ci workflow
    participant RW as release workflow
    participant NG as nuget.org

    Dev->>GH: Pull request to main
    GH->>CI: test, format check, pack
    CI-->>GH: required check "dotnet"
    M->>GH: Squash-merge
    M->>GH: Create release with tag vX.Y.Z on main
    GH->>RW: push tag v*
    RW->>RW: Fail unless the tag is on main
    RW-->>M: Waits for "nuget" environment approval
    M->>RW: Approve
    RW->>RW: dotnet test, then dotnet pack -p:Version=X.Y.Z (all eight packages)
    RW->>NG: NuGet/login trades the GitHub OIDC token for a 1-hour key
    RW->>NG: dotnet nuget push (skip duplicates)
```

## Before tagging

1. In every package, move entries from `PublicAPI.Unshipped.txt` to `PublicAPI.Shipped.txt` (previews before 1.0.0
   may keep them unshipped).
2. Rename `[Unreleased]` in `CHANGELOG.md` to the version and date, and add a fresh `[Unreleased]`.
3. Merge that change to `main`.

## Guards

- `main` is protected: no force-push, no deletion, pull request and the `dotnet` check required.
- The release job refuses tags that are not on `main`.
- The `nuget` environment needs a maintainer's approval before anything is published.
- A version on nuget.org cannot be deleted, only unlisted. Use a new version to fix a bad release.
- All packages share one version and are published together, so a provider package never runs on a core it was not
  tested with.
