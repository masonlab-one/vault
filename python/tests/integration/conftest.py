from __future__ import annotations

from collections.abc import Iterator

import pytest

from tests.integration.containers import (
    HASHICORP_VAULT,
    OPENBAO,
    Database,
    Vault,
    docker,
    require_docker,
    start_mysql,
    start_postgres,
    start_vault,
    unique,
)


def pytest_collection_modifyitems(items: list[pytest.Item]) -> None:
    for item in items:
        if "integration" in str(item.path):
            item.add_marker(pytest.mark.integration)


@pytest.fixture(scope="session")
def network() -> Iterator[str]:
    require_docker()
    name = unique("vsa-net")
    docker("network", "create", name)
    yield name
    docker("network", "rm", name)


@pytest.fixture(scope="session")
def databases(network: str) -> Iterator[dict[str, Database]]:
    started: list[Database] = []
    try:
        started.append(start_postgres(network))
        started.append(start_mysql(network))
        yield {database.kind: database for database in started}
    finally:
        for database in started:
            database.container.stop()


@pytest.fixture(scope="session", params=[OPENBAO, HASHICORP_VAULT], ids=["openbao", "vault"])
def vault(request: pytest.FixtureRequest, network: str, databases: dict[str, Database]) -> Iterator[Vault]:
    started = start_vault(request.param, network, list(databases.values()))
    yield started
    started.container.stop()
