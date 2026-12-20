using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MasonLab.Vault.Database.EntityFrameworkCore.Tests.Integration;

public sealed class EfSqlServerTests(SqlServerVaultFixture fixture) : EfScenarios<SqlServerVaultFixture>(fixture), IClassFixture<SqlServerVaultFixture>
{
    protected override DbDriverHooks Hooks => VaultSqlClient.Hooks;

    protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString) => options.UseSqlServer(connectionString);
}
