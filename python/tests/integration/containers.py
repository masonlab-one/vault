"""Docker containers for the integration tests, started with the docker CLI."""

from __future__ import annotations

import os
import shutil
import subprocess
import time
import uuid
from collections.abc import Callable
from dataclasses import dataclass
from typing import Any

import httpx
import psycopg
import pymysql
import pytest

OPENBAO = "openbao/openbao:2.7.4"
HASHICORP_VAULT = "hashicorp/vault:2.2.2"
# The newest releases by default; CI runs the integration tests again with the oldest supported ones.
POSTGRES = os.environ.get("POSTGRES_IMAGE") or "postgres:19"
MYSQL = os.environ.get("MYSQL_IMAGE") or "mysql:9.7"
ROOT_TOKEN = "dev-root-token"  # a throwaway dev-mode vault's root token


def is_ci() -> bool:
    return os.environ.get("CI", "").lower() == "true"


def require_docker() -> None:
    """Skips locally and fails with CI=true when Docker cannot run containers."""
    problem = None
    if shutil.which("docker") is None:
        problem = "the docker command is not installed"
    else:
        result = subprocess.run(["docker", "info"], capture_output=True, text=True, check=False)
        if result.returncode != 0:
            problem = "the Docker daemon is not reachable"
    if problem is not None:
        if is_ci():
            pytest.fail(f"Integration tests need Docker, but {problem} (CI=true makes this a failure).")
        pytest.skip(f"Docker is not available ({problem}); set CI=true to make this a failure.")


def docker(*args: str) -> str:
    result = subprocess.run(["docker", *args], capture_output=True, text=True, check=False)
    if result.returncode != 0:
        raise RuntimeError(f"docker {args[0]} failed: {result.stderr.strip()}")
    return result.stdout.strip()


def unique(prefix: str) -> str:
    return f"{prefix}-{uuid.uuid4().hex[:8]}"


def wait_until(what: str, attempt: Callable[[], object], timeout: float = 120.0) -> None:
    deadline = time.monotonic() + timeout
    last: Exception | None = None
    while time.monotonic() < deadline:
        try:
            attempt()
            return
        except Exception as error:  # noqa: BLE001
            last = error
            time.sleep(0.5)
    raise RuntimeError(f"{what} did not become ready: {last!r}")


class Container:
    def __init__(self, image: str, network: str, alias: str, port: int, env: dict[str, str], *args: str) -> None:
        self.name = unique(f"vsa-{alias}")
        command = ["run", "-d", "--rm", "--name", self.name, "--network", network, "--network-alias", alias]
        command += ["-p", f"127.0.0.1::{port}"]
        for key, value in env.items():
            command += ["-e", f"{key}={value}"]
        docker(*command, image, *args)
        mapped = docker("port", self.name, f"{port}/tcp").splitlines()[0]
        self.port = int(mapped.rsplit(":", 1)[1])

    def stop(self) -> None:
        subprocess.run(["docker", "rm", "-f", self.name], capture_output=True, check=False)


@dataclass
class Database:
    """A database server reachable from the host and, as ``alias``, from the vault."""

    kind: str  # "pg" or "my"
    container: Container
    admin_password: str

    @property
    def port(self) -> int:
        return self.container.port

    def admin(self, sql: str, args: tuple[Any, ...] = ()) -> list[tuple[Any, ...]]:
        if self.kind == "pg":
            with (
                psycopg.connect(
                    host="127.0.0.1",
                    port=self.port,
                    user="postgres",
                    password=self.admin_password,
                    dbname="postgres",
                    autocommit=True,
                ) as connection,
                connection.cursor() as cursor,
            ):
                cursor.execute(sql, args or None)
                return list(cursor.fetchall()) if cursor.description else []
        connection = pymysql.connect(
            host="127.0.0.1",
            port=self.port,
            user="root",
            password=self.admin_password,
            database="test",
            autocommit=True,
        )
        try:
            with connection.cursor() as cursor:
                cursor.execute(sql, args or None)
                return list(cursor.fetchall())
        finally:
            connection.close()

    def create_login(self, name: str, password: str) -> None:
        if self.kind == "pg":
            self.admin(f"CREATE ROLE \"{name}\" LOGIN PASSWORD '{password}'")
        else:
            self.admin(f"CREATE USER '{name}'@'%' IDENTIFIED BY '{password}'")
            self.admin(f"GRANT SELECT ON test.* TO '{name}'@'%'")

    def login_exists(self, name: str) -> bool:
        if self.kind == "pg":
            return bool(self.admin("SELECT 1 FROM pg_roles WHERE rolname = %s", (name,)))
        return bool(self.admin("SELECT 1 FROM mysql.user WHERE user = %s", (name,)))

    def plugin_config(self) -> dict[str, Any]:
        if self.kind == "pg":
            return {
                "plugin_name": "postgresql-database-plugin",
                "connection_url": "postgresql://{{username}}:{{password}}@pg:5432/postgres?sslmode=disable",
                "username": "postgres",
                "password": self.admin_password,
                "allowed_roles": "*",
            }
        return {
            "plugin_name": "mysql-database-plugin",
            "connection_url": "{{username}}:{{password}}@tcp(my:3306)/?tls=skip-verify",
            "username": "root",
            "password": self.admin_password,
            "allowed_roles": "*",
        }

    def creation_statements(self) -> list[str]:
        if self.kind == "pg":
            return ["CREATE ROLE \"{{name}}\" WITH LOGIN PASSWORD '{{password}}' VALID UNTIL '{{expiration}}';"]
        return ["CREATE USER '{{name}}'@'%' IDENTIFIED BY '{{password}}';", "GRANT SELECT ON test.* TO '{{name}}'@'%';"]

    def static_role_body(self, name: str) -> dict[str, Any]:
        body: dict[str, Any] = {"db_name": self.kind, "username": name, "rotation_period": "3600s"}
        if self.kind == "my":
            body["rotation_statements"] = ["ALTER USER '{{name}}'@'%' IDENTIFIED BY '{{password}}';"]
        return body


def start_postgres(network: str) -> Database:
    password = "postgres-admin-pw"
    container = Container(POSTGRES, network, "pg", 5432, {"POSTGRES_PASSWORD": password})
    database = Database("pg", container, password)
    wait_until("PostgreSQL", lambda: database.admin("SELECT 1"))
    return database


def start_mysql(network: str) -> Database:
    password = "mysql-admin-pw"
    container = Container(MYSQL, network, "my", 3306, {"MYSQL_ROOT_PASSWORD": password, "MYSQL_DATABASE": "test"})
    database = Database("my", container, password)
    wait_until("MySQL", lambda: database.admin("SELECT 1"), timeout=180)
    return database


@dataclass
class Vault:
    """A dev-mode vault with the database secrets engine set up for every database and AppRole auth."""

    image: str
    container: Container
    role_id: str = ""
    secret_id: str = ""

    @property
    def address(self) -> str:
        return f"http://127.0.0.1:{self.container.port}"

    def call(self, method: str, path: str, body: dict[str, Any] | None = None) -> dict[str, Any]:
        response = httpx.request(
            method, f"{self.address}/v1/{path}", headers={"X-Vault-Token": ROOT_TOKEN}, json=body, timeout=30
        )
        if response.status_code >= 400:
            raise RuntimeError(f"vault {method} {path} failed: {response.status_code} {response.text}")
        return response.json() if response.content else {}

    def create_static_role(self, database: Database, name: str) -> None:
        database.create_login(name, "Init-" + uuid.uuid4().hex[:12] + "Aa1")
        self.call("POST", f"database/static-roles/{name}", database.static_role_body(name))

    def rotate(self, role: str) -> None:
        self.call("POST", f"database/rotate-role/{role}", {})

    def revoke(self, lease_id: str) -> None:
        self.call("PUT", "sys/leases/revoke", {"lease_id": lease_id})


def start_vault(image: str, network: str, databases: list[Database]) -> Vault:
    env = {
        "BAO_DEV_ROOT_TOKEN_ID": ROOT_TOKEN,
        "BAO_DEV_LISTEN_ADDRESS": "0.0.0.0:8200",
        "VAULT_DEV_ROOT_TOKEN_ID": ROOT_TOKEN,
        "VAULT_DEV_LISTEN_ADDRESS": "0.0.0.0:8200",
        "SKIP_SETCAP": "true",
    }
    container = Container(image, network, unique("vault"), 8200, env, "server", "-dev")
    vault = Vault(image, container)
    wait_until(image, lambda: httpx.get(f"{vault.address}/v1/sys/health", timeout=2).raise_for_status())
    vault.call("POST", "sys/mounts/database", {"type": "database"})
    for database in databases:
        vault.call("POST", f"database/config/{database.kind}", database.plugin_config())
        for role, ttl, max_ttl in (("dynamic", "1h", "2h"), ("short", "4s", "8s")):
            vault.call(
                "POST",
                f"database/roles/{database.kind}-{role}",
                {
                    "db_name": database.kind,
                    "creation_statements": database.creation_statements(),
                    "default_ttl": ttl,
                    "max_ttl": max_ttl,
                },
            )
    vault.call("POST", "sys/auth/approle", {"type": "approle"})
    policy = """
        path "database/static-creds/*" { capabilities = ["read"] }
        path "database/creds/*" { capabilities = ["read"] }
        path "sys/leases/renew" { capabilities = ["update"] }
        path "sys/leases/revoke" { capabilities = ["update"] }
    """
    vault.call("PUT", "sys/policies/acl/app", {"policy": policy})
    vault.call("POST", "auth/approle/role/app", {"token_policies": ["app"], "token_ttl": "1h", "token_max_ttl": "4h"})
    vault.role_id = vault.call("GET", "auth/approle/role/app/role-id")["data"]["role_id"]
    vault.secret_id = vault.call("POST", "auth/approle/role/app/secret-id", {})["data"]["secret_id"]
    return vault
