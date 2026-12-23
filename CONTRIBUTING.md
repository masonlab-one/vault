# Contributing

Thanks for helping. A few rules keep the packages small and dependable:

1. **Small and dependency-light.** The core depends only on the `Microsoft.Extensions.*` abstractions and talks to the
   vault with a plain `HttpClient`. Each provider package adds exactly one driver (or EF Core Relational, the MongoDB EF
   Core provider, RabbitMQ.Client or StackExchange.Redis). Open an issue before adding a dependency.
2. **Generic first.** Behaviour every driver needs lives in the core (`VaultDataSource`, `VaultDbDataSource`,
   `LoginRetirement`, `DbDriverHooks`). A provider package only overrides what its driver does better: error codes,
   pool clearing, a password callback.
3. **Tests first.** Every behaviour change comes with a test, run on every target framework. Unit tests use a fake vault
   handler, a fake ADO.NET driver and `FakeTimeProvider`; integration tests start the database and a dev-mode vault in
   Docker. A new provider package gets the shared `ProviderScenarios` against its real database.
4. **Layers.** The core keeps its source in `Domain/`, `Application/` and `Infrastructure/`, one type per file, the
   namespace following the folder; Domain references nothing of ours, Application references Domain, Infrastructure
   both, and no layer references a driver. Provider packages are flat: one folder, one namespace. `LayeringTests` and
   `FileShapeTests` check this.
5. **Public API.** Each package tracks its public surface in `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`. A
   build fails if you add, change or remove a public member without updating them (run
   `dotnet format analyzers src/<package> --diagnostics RS0016` to add new entries). Removing or changing a shipped
   entry is a breaking change.
6. **No secrets in text.** Never log or put in an exception message a token, secret ID or password.
7. **Changelog.** Add a line under `[Unreleased]` in `CHANGELOG.md`.
8. **Link the issue.** Write `For #16` on its own line in the pull request, not `Fixes #16`: an issue closes when the
   release with its fix is published, not at merge.

No contributor licence agreement is needed: contributions are accepted under the project's MIT OR Apache-2.0 licence.

## Reporting security issues

See [SECURITY.md](SECURITY.md). Please don't open a public issue.

## Build and test

You need the .NET 11 SDK (it builds the .NET 10 target too) and Docker for the integration tests.

```sh
dotnet test --max-parallel-test-modules 2
```

The integration tests start PostgreSQL 19, SQL Server 2025, MySQL 9.7, Oracle AI Database 26ai Free, MongoDB 9, RabbitMQ
4 (with the management plugin) and Redis 8 (with ACLs), each beside a dev-mode vault (OpenBao by default). SQL Server
and MongoDB always run HashiCorp Vault, because OpenBao ships no SQL Server or MongoDB plugin; Oracle runs against the
vault HTTP API simulated in the test suite, because neither vault image ships the Oracle plugin. RabbitMQ runs the
vault's RabbitMQ secrets engine and Redis the `redis-database-plugin`, which both images ship. Limiting parallel test
modules keeps memory in check. Without Docker the integration tests are skipped locally; with `CI=true` they fail
instead. To run them against HashiCorp Vault instead of OpenBao, set `VAULT_IMAGE=hashicorp/vault:<version>`.

CI runs the SQL and MongoDB integration tests a second time on the oldest supported releases. To do the same, set
`POSTGRES_IMAGE=postgres:17`, `SQLSERVER_IMAGE=mcr.microsoft.com/mssql/server:2022-latest`, `MYSQL_IMAGE=mysql:8.4` and
`MONGODB_IMAGE=mongo:8` (the Python and Node.js tests read `POSTGRES_IMAGE` and `MYSQL_IMAGE` too).

The build treats warnings as errors, and `dotnet format --verify-no-changes` must be clean.

## Python

The PyPI package `masonlab-vault-sqlalchemy` lives in `python/`. The same rules apply, in Python terms:

1. **Small and dependency-light.** It depends on SQLAlchemy and httpx only; drivers are the app's choice. Open an issue
   before adding a dependency.
2. **One public class per module**, re-exported from `masonlab_vault_sqlalchemy/__init__.py`; private helpers live in
   `_`-prefixed modules. Everything is typed (`py.typed`), and `mypy --strict` must pass.
3. **Sync and asyncio together.** A behaviour change goes into the shared, I/O-free login state and refresh steps
   (`_lifecycle.py`), so `VaultDatabaseCredentialProvider` and `AsyncVaultDatabaseCredentialProvider` stay alike, with
   a test for each.
4. **Tests.** Unit tests use the in-process fake vault and `FakeClock` in `tests/fakes.py`; integration tests start
   PostgreSQL 19, MySQL 9.7, OpenBao 2.7.4 and HashiCorp Vault 2.2.2 with the `docker` command and run every scenario
   for psycopg, asyncpg, PyMySQL and aiomysql against both vaults.
5. **Changelog.** Add a line under `[Unreleased]` in `python/CHANGELOG.md`.

You need [uv](https://docs.astral.sh/uv/) and Docker:

```sh
cd python
uv sync
uv run ruff format --check && uv run ruff check && uv run mypy
uv run pytest
```

Without Docker the integration tests are skipped locally; with `CI=true` they fail instead. CI also runs the suite on
Python 3.11 with the lowest allowed SQLAlchemy and httpx (`uv pip install --resolution lowest-direct`).

## Node.js

The npm package `@masonlab/vault` lives in `node/`. The same rules apply, in TypeScript terms:

1. **No runtime dependencies.** The vault is reached with the built-in `fetch`; `pg` and `mysql2` are optional peer
   dependencies. Open an issue before adding a dependency.
2. **One exported unit per file**, the file named after it in kebab case, re-exported from a `public-api.ts` per entry
   point (`.`, `./pg`, `./mysql2`); `test/unit/file-shape.spec.ts` checks it. ESLint runs the strict type-checked
   rules, and `npm run api` keeps the API reports in `node/etc/` in step.
3. **Same behaviour as the other packages.** The login state and refresh steps in `credential-lifecycle.ts` follow the
   .NET and Python ones; a change there goes into all three.
4. **Tests.** Unit tests use the fake vault and `FakeClock` in `test/unit/fakes.ts`; integration tests start
   PostgreSQL 19, MySQL 9.7, OpenBao 2.7.4 and HashiCorp Vault 2.2.2 with the `docker` command and run every scenario
   through real pg and mysql2 pools against both vaults.
5. **Changelog.** Add a line under `[Unreleased]` in `node/CHANGELOG.md`.

You need Node.js 22.17 or later and Docker:

```sh
cd node
npm ci
npm run format:check && npm run lint && npm run typecheck
npm test
```

Without Docker the integration tests are skipped locally; with `CI=true` they fail instead. CI also runs the suite with
the oldest supported drivers (pg 8.13, mysql2 3.11) against PostgreSQL 17 and MySQL 8.4.

## Releasing (maintainers)

The full release flow, with the checks each step runs, is in
[RELEASING.md](https://github.com/masonlab-one/vault/blob/main/RELEASING.md), with sections for the PyPI and npm packages.
