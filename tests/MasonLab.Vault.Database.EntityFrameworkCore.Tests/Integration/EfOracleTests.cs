using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Oracle;
using Microsoft.EntityFrameworkCore;

namespace MasonLab.Vault.Database.EntityFrameworkCore.Tests.Integration;

// Oracle with the in-process simulated vault (no Oracle plugin ships in a vault image).
public sealed class EfOracleTests(OracleVaultFixture fixture) : EfScenarios<OracleVaultFixture>(fixture), IClassFixture<OracleVaultFixture>
{
    protected override DbDriverHooks Hooks => VaultOracle.Hooks;

    protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString) => options.UseOracle(connectionString);
}
