"""Recognising a database's refusal of a login."""

import re
from collections.abc import Iterator

_SQLSTATES = frozenset({"28P01", "28000"})
_MYSQL_ACCESS_DENIED = 1045
_SQL_SERVER_LOGIN_FAILED = 18456
_ORACLE_INVALID_LOGIN = 1017
# libpq reports no SQLSTATE for a failed connect (psycopg, psycopg2): match PostgreSQL's English server messages.
_LIBPQ_REJECTION = re.compile(r'FATAL:\s+(password authentication failed for user|role "[^"]*" does not exist)')


def is_authentication_failure(error: BaseException) -> bool:
    """True when ``error``, or an exception it wraps, says the database refused the user name and password.

    Recognised: PostgreSQL SQLSTATE ``28P01`` and ``28000`` (psycopg, psycopg2, asyncpg, pg8000), MySQL and MariaDB
    error ``1045`` (PyMySQL, mysqlclient, aiomysql, asyncmy, MySQL Connector), SQL Server error ``18456`` and SQLSTATE
    ``28000`` (pyodbc, pymssql), and Oracle ``ORA-01017`` (python-oracledb). libpq reports no SQLSTATE when a connect
    fails, so for psycopg and psycopg2 the server's English message (``password authentication failed for user``, or
    ``role "…" does not exist``) is matched; a server with another ``lc_messages`` needs your own predicate. Pass your
    own predicate to :func:`use_vault_credentials` for any other driver too.

    Args:
        error: The exception a connect raised.

    Returns:
        True for a rejected login; False for anything else, such as a network failure or a missing database.
    """
    return any(_is_rejection(e) for e in _chain(error))


def _chain(error: BaseException) -> Iterator[BaseException]:
    seen: set[int] = set()
    pending: list[BaseException] = [error]
    while pending and len(seen) < 16:
        current = pending.pop()
        if id(current) in seen:
            continue
        seen.add(id(current))
        yield current
        for linked in (getattr(current, "orig", None), current.__cause__, current.__context__):
            if isinstance(linked, BaseException):
                pending.append(linked)


def _is_rejection(error: BaseException) -> bool:
    for name in ("sqlstate", "pgcode"):
        value = getattr(error, name, None)
        if isinstance(value, str) and value in _SQLSTATES:
            return True
    if type(error).__module__.startswith(("psycopg", "psycopg2")) and _LIBPQ_REJECTION.search(str(error)):
        return True
    args = error.args
    first = args[0] if args else None
    if isinstance(first, int) and not isinstance(first, bool):
        return first in (_MYSQL_ACCESS_DENIED, _SQL_SERVER_LOGIN_FAILED)
    if isinstance(first, str) and first in _SQLSTATES:
        return True  # pyodbc: ('28000', '[28000] ... Login failed for user ...')
    if isinstance(first, tuple) and first and first[0] == _SQL_SERVER_LOGIN_FAILED:
        return True  # pymssql: ((18456, b'Login failed ...'),)
    code = getattr(first, "code", None)  # python-oracledb: the first argument is an _Error with .code
    if code == _ORACLE_INVALID_LOGIN or getattr(first, "full_code", None) == "ORA-01017":
        return True
    # pg8000: the first argument holds the server's error fields.
    return isinstance(first, dict) and first.get("C") in _SQLSTATES
