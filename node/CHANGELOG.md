# Changelog

All notable changes to `@masonlab/vault` are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). The npm package has its own version and release tags
(`npm-v*`), separate from the .NET and Python packages.

## [Unreleased]

## [0.1.0] - 2026-12-22

The first release.

### Added

- `VaultDatabaseCredentialProvider`: database logins from the HashiCorp Vault or OpenBao database secrets engine,
  static roles (password cached until a little after the next rotation) and dynamic roles (lease renewed, a new user
  issued before the max TTL, the old lease revoked after a drain time). Token, AppRole and Kubernetes sign-in, with the
  vault token renewed. Concurrent reads share one vault call; passwords never show in logs or JSON.
- `@masonlab/vault/pg`: `withVaultCredentials` for node-postgres pools, and so for Prisma (`@prisma/adapter-pg`),
  Drizzle and Kysely on top of them.
- `@masonlab/vault/mysql2`: `withVaultCredentials` for mysql2 pools, callback and promise.
- `isAuthenticationFailure`: recognises a rejected login from pg, mysql2, tedious and oracledb.
- Tested against OpenBao 2.7.4 and HashiCorp Vault 2.2.2 with PostgreSQL 17 and 19 and MySQL 8.4 and 9.7, on the
  oldest (pg 8.13, mysql2 3.11) and newest supported drivers.
