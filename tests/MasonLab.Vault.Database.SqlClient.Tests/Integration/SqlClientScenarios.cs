using System.Data.Common;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.SqlClient;

namespace MasonLab.Vault.Database.SqlClient.Tests.Integration;

// SQL Server 2022 and HashiCorp Vault's mssql-database-plugin (OpenBao has no SQL Server plugin).
public sealed class SqlClientScenarios(SqlServerVaultFixture fixture)
    : ProviderScenarios<SqlServerVaultFixture>(fixture), IClassFixture<SqlServerVaultFixture>
{
    protected override DbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultSqlClient.CreateDataSource(connectionString, provider);
}
