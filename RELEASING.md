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
    RW->>RW: Fail unless the tag is on main and CHANGELOG.md has the version
    RW->>RW: dotnet test, then dotnet pack -p:Version=X.Y.Z (all ten packages)
    RW-->>M: Waits for "nuget" environment approval
    M->>RW: Approve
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
- The release workflow refuses tags that are not on `main` or have no section in `CHANGELOG.md`.
- The `nuget` environment needs a maintainer's approval before anything is published.
- A version on nuget.org cannot be deleted, only unlisted. Use a new version to fix a bad release.
- All packages share one version and are published together, so a provider package never runs on a core it was not
  tested with.
- After a release is published, the `issues` workflow comments the version on the issues fixed in it and closes them:
  `area: node` issues on `npm-v*` tags, `area: python` ones on `py-v*` tags, the other areas on `v*` tags.

## Python (PyPI)

`masonlab-vault-sqlalchemy` in `python/` has its own version and is released on its own, from tags `py-v<version>`
(`py-v0.1.0`). The .NET workflow listens to `v*` tags only, so a Python tag never publishes the NuGet packages, and a
.NET tag never publishes to PyPI. Publishing uses PyPI trusted publishing: no API token is stored anywhere.

```mermaid
sequenceDiagram
    autonumber
    actor M as Maintainer
    participant GH as GitHub
    participant RW as release-pypi workflow
    participant PyPI as pypi.org

    M->>GH: Create release with tag py-vX.Y.Z on main
    GH->>RW: push tag py-v*
    RW->>RW: verify: tag on main, tag equals the version in python/pyproject.toml, CHANGELOG has it
    RW->>RW: build: lint, type check, unit and integration tests, uv build
    RW-->>M: Waits for "pypi" environment approval
    M->>RW: Approve
    RW->>PyPI: pypa/gh-action-pypi-publish trades the GitHub OIDC token for a short-lived token, uploads
```

### Before tagging a Python release

1. Set `version` in `python/pyproject.toml` (PEP 440, such as `0.1.0` or `0.2.0rc1`).
2. In `python/CHANGELOG.md`, rename `[Unreleased]` to `[X.Y.Z] - YYYY-MM-DD` and add a fresh `[Unreleased]`.
3. Run `uv lock` in `python/` if dependencies changed, and merge that change to `main`.
4. Create a GitHub release with the tag `py-vX.Y.Z` on `main` (mark a release candidate as a pre-release).

### First release: register the pending publisher

PyPI only accepts a trusted publisher for a project that exists, or a pending one for a project not yet created. Before
the first `py-v*` tag, once:

1. Sign in to <https://pypi.org> with the account that will own the project (two-factor authentication on).
2. Open **Your account** > **Publishing** (<https://pypi.org/manage/account/publishing/>).
3. Under **Add a new pending publisher**, choose the **GitHub** tab and fill in:
   - **PyPI Project Name:** `masonlab-vault-sqlalchemy`
   - **Owner:** `masonlab-one`
   - **Repository name:** `vault`
   - **Workflow name:** `release-pypi.yml`
   - **Environment name:** `pypi`
4. Select **Add**. The first successful run of `release-pypi.yml` creates the project and turns the pending publisher
   into a normal one. A pending publisher does not reserve the name: release soon after adding it.
5. In GitHub, **Settings** > **Environments** > **New environment** `pypi`: add the maintainers as required reviewers
   and, under deployment branches and tags, allow only tags matching `py-v*`.
6. Add the `python` check to the required status checks of the `main` ruleset, beside `dotnet`.

### Python guards

- The `verify` job refuses a tag that is not on `main`, or whose version differs from `python/pyproject.toml`.
- The `pypi` environment needs a maintainer's approval before anything is uploaded.
- A file on PyPI can never be replaced, even after a release is deleted. Fix a bad release with a new version (or yank
  it on PyPI).

## Node.js (npm)

`@masonlab/vault` in `node/` has its own version and is released on its own, from tags `npm-v<version>`
(`npm-v0.1.0`). The .NET workflow listens to `v*` tags and the Python one to `py-v*`, so an npm tag publishes nothing
else. Publishing uses npm trusted publishing: no token is stored anywhere, and every version carries a provenance
statement.

```mermaid
sequenceDiagram
    autonumber
    actor M as Maintainer
    participant GH as GitHub
    participant RW as release-npm workflow
    participant NPM as npmjs.com

    M->>GH: Create release with tag npm-vX.Y.Z on main
    GH->>RW: push tag npm-v*
    RW->>RW: verify: tag on main, tag equals node/package.json version, CHANGELOG has it, lint, tests, API report
    RW-->>M: Waits for "npm" environment approval
    M->>RW: Approve
    RW->>NPM: npm publish --provenance trades the GitHub OIDC token for a short-lived token
```

### Before tagging an npm release

1. Set `version` in `node/package.json` (and run `npm install` in `node/` to update the lock file).
2. In `node/CHANGELOG.md`, rename `[Unreleased]` to `[X.Y.Z] - YYYY-MM-DD` and add a fresh `[Unreleased]`.
3. Merge that change to `main`, then create a GitHub release with the tag `npm-vX.Y.Z` on `main` (mark a release
   candidate as a pre-release; it goes to the `next` dist-tag).

### First release: create the package and its trusted publisher

npm only accepts a trusted publisher for a package that exists. Before the first `npm-v*` tag, once:

1. From a machine signed in to npm as an owner of the `@masonlab` scope, publish a placeholder: in an empty folder,
   `npm init --scope=@masonlab -y`, set `"name": "@masonlab/vault"` and `"version": "0.0.0"`, then
   `npm publish --access public`.
2. On <https://www.npmjs.com/package/@masonlab/vault/access>, under **Trusted Publisher**, choose **GitHub Actions** and
   fill in: **Organization or user** `masonlab-one`, **Repository** `vault`, **Workflow filename** `release-npm.yml`,
   **Environment name** `npm`. Allow `npm publish`.
3. In GitHub, **Settings** > **Environments** > **New environment** `npm`: add the maintainers as required reviewers
   and, under deployment branches and tags, allow only tags matching `npm-v*`.
4. Add the `node` check to the required status checks of the `main` ruleset, beside `dotnet` and `python`.

### npm guards

- The `verify` job refuses a tag that is not on `main`, or whose version differs from `node/package.json`.
- The `npm` environment needs a maintainer's approval before anything is published.
- A version on npm can never be republished, even after it is unpublished. Fix a bad release with a new version (or
  deprecate it).
