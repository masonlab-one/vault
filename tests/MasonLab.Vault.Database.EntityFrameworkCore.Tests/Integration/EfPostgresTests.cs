using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Npgsql;
using Microsoft.EntityFrameworkCore;

namespace MasonLab.Vault.Database.EntityFrameworkCore.Tests.Integration;

public sealed class EfPostgresTests(PostgresVaultFixture fixture) : EfScenarios<PostgresVaultFixture>(fixture), IClassFixture<PostgresVaultFixture>
{
    protected override DbDriverHooks Hooks => VaultNpgsql.Hooks;

    protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString) => options.UseNpgsql(connectionString);
}
