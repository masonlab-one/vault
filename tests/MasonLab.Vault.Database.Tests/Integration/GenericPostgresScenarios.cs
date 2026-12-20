using System.Data.Common;
using MasonLab.Vault.Database.Infrastructure;
using Npgsql;

namespace MasonLab.Vault.Database.Tests.Integration;

// The generic path alone: VaultDbDataSource over Npgsql's factory with the default hooks (SQLSTATE 28P01 is the failure test).
public sealed class GenericPostgresScenarios(PostgresVaultFixture fixture)
    : ProviderScenarios<PostgresVaultFixture>(fixture), IClassFixture<PostgresVaultFixture>
{
    protected override DbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultDbDataSource.Create(NpgsqlFactory.Instance, connectionString, provider);
}
