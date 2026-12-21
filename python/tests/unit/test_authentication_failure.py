import asyncpg
import psycopg
import pymysql
import pytest
import sqlalchemy.exc

from masonlab_vault_sqlalchemy import is_authentication_failure


class _CodedError(Exception):
    def __init__(self, sqlstate: str) -> None:
        super().__init__("failed")
        self.sqlstate = sqlstate


class _OracleError:
    code = 1017
    full_code = "ORA-01017"


@pytest.mark.parametrize(
    "error",
    [
        psycopg.errors.InvalidPassword("password authentication failed"),
        psycopg.errors.InvalidAuthorizationSpecification("no pg_hba.conf entry"),
        asyncpg.exceptions.InvalidPasswordError("password authentication failed"),
        pymysql.err.OperationalError(1045, "Access denied for user"),
        _CodedError("28P01"),
        Exception("28000", "[28000] Login failed for user"),
        Exception((18456, b"Login failed for user")),
        Exception(18456, "Login failed"),
        Exception(_OracleError()),
        Exception({"C": "28P01", "M": "password authentication failed"}),
    ],
)
def test_rejections(error: BaseException) -> None:
    assert is_authentication_failure(error)


@pytest.mark.parametrize(
    "error",
    [
        pymysql.err.OperationalError(2003, "Can't connect to MySQL server"),
        pymysql.err.OperationalError(1049, "Unknown database"),
        psycopg.errors.InvalidCatalogName("database does not exist"),
        ConnectionRefusedError(111, "refused"),
        Exception(True),
        Exception(),
    ],
)
def test_other_failures(error: BaseException) -> None:
    assert not is_authentication_failure(error)


def test_looks_through_sqlalchemy_wrapping_and_causes() -> None:
    orig = pymysql.err.OperationalError(1045, "Access denied")
    wrapped = sqlalchemy.exc.OperationalError("connect", {}, orig)
    assert is_authentication_failure(wrapped)
    adapted = RuntimeError("adapted")
    adapted.__cause__ = asyncpg.exceptions.InvalidPasswordError("bad")
    assert is_authentication_failure(adapted)


def test_cycles_end() -> None:
    a = RuntimeError("a")
    b = RuntimeError("b")
    a.__context__ = b
    b.__context__ = a
    assert not is_authentication_failure(a)


def test_libpq_connect_failures_are_matched_by_text() -> None:
    message = 'connection to server at "db", port 5432 failed: FATAL:  password authentication failed for user "v-1"'
    assert is_authentication_failure(psycopg.OperationalError(message))
    gone = 'connection to server at "db", port 5432 failed: FATAL:  role "v-app-1" does not exist'
    assert is_authentication_failure(psycopg.OperationalError(gone))
    missing = 'connection to server at "db", port 5432 failed: FATAL:  database "orders" does not exist'
    assert not is_authentication_failure(psycopg.OperationalError(missing))
    assert not is_authentication_failure(RuntimeError(message))  # only libpq drivers are matched by text
