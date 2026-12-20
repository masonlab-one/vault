using System.Data.Common;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.Oracle;

namespace MasonLab.Vault.Database.Oracle.Tests.Integration;

// Oracle Database 23ai Free; the vault API is simulated in process (no Oracle plugin ships in a vault image), backed by
// real Oracle users.
public sealed class OracleScenarios(OracleVaultFixture fixture)
    : ProviderScenarios<OracleVaultFixture>(fixture), IClassFixture<OracleVaultFixture>
{
    protected override DbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultOracle.CreateDataSource(connectionString, provider);
}
