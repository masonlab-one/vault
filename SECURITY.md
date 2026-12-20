# Security policy

## Supported versions

Only the latest released version on nuget.org gets security fixes. Before 1.0.0, that is the latest 0.x release.

## Reporting a vulnerability

Please **don't** open a public issue. Report it privately through GitHub's
[private vulnerability reporting](https://github.com/masonlab-one/vault-database/security/advisories/new).

Include what you found, how to reproduce it, and which version it affects. We aim to reply within 5 working days and to
agree a disclosure date with you.

## Scope

In scope: the `MasonLab.Vault.Database` packages in this repository (the core, EntityFrameworkCore, Npgsql,
SqlClient, MySqlConnector and Oracle).

## Handling secrets

The package handles a vault token, AppRole secret ID or Kubernetes service account token, and database passwords. It
keeps them in memory only, never logs them, and never puts them in an exception message: messages name the step, the
vault path and the HTTP status. `DatabaseCredentials.ToString()` leaves the password out. If you find a path where a
secret reaches a log, a message or a trace, report it as a vulnerability.

Talk to the vault over HTTPS in production. To trust a private CA, pass an `HttpClient` with your own handler to
`VaultDatabaseCredentialProvider`.
