using System.Data.Common;
using DotNet.Testcontainers.Networks;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.Oracle;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// Oracle Database 23ai Free with a <see cref="SimulatedVault"/>: neither Vault nor OpenBao ships an Oracle plugin in its
/// image (HashiCorp's is a separate binary that needs Oracle Instant Client), so the vault API is answered in process,
/// backed by real Oracle users.
/// </summary>
public sealed class OracleVaultFixture : VaultDatabaseFixture
{
    private const string AdminPassword = "oracle-admin";
    private OracleContainer? oracle;

    public override DbProviderFactory Factory => OracleClientFactory.Instance;

    public override string DynamicPrefix => "V_DYN_";

    public override string CurrentUserSql => "SELECT USER FROM DUAL";

    protected override bool UseSimulatedVault => true;

    public override string NameOf(string name) => name.ToUpperInvariant();

    public override async Task<bool> LoginExistsAsync(string name) =>
        Convert.ToInt64(await ScalarAdminAsync($"SELECT count(*) FROM all_users WHERE username = '{name.ToUpperInvariant()}'"), System.Globalization.CultureInfo.InvariantCulture) > 0;

    public override async Task CreateLoginAsync(string name, string password)
    {
        await ExecuteAdminAsync($"CREATE USER {name} IDENTIFIED BY \"{password}\"");
        await ExecuteAdminAsync($"GRANT CREATE SESSION TO {name}");
    }

    public override Task SetPasswordAsync(string name, string password) => ExecuteAdminAsync($"ALTER USER {name} IDENTIFIED BY \"{password}\"");

    public override async Task DropLoginAsync(string name)
    {
        // A user with sessions cannot be dropped: end them first, as the vault's revocation does. KILL SESSION can
        // return before the session is gone, so DROP USER may still meet ORA-01940 for a moment: kill again and retry.
        for (var attempt = 1; ; attempt++)
        {
            await ExecuteAdminAsync($"""
                BEGIN
                  FOR s IN (SELECT sid, serial# AS serial FROM v$session WHERE username = '{name.ToUpperInvariant()}') LOOP
                    BEGIN
                      EXECUTE IMMEDIATE 'ALTER SYSTEM KILL SESSION ''' || s.sid || ',' || s.serial || ''' IMMEDIATE';
                    EXCEPTION WHEN OTHERS THEN NULL;
                    END;
                  END LOOP;
                END;
                """);
            try
            {
                await ExecuteAdminAsync($"DROP USER {name} CASCADE");
                return;
            }
            catch (OracleException e) when (e.Number == 1940 && attempt < 40)
            {
                await Task.Delay(250);
            }
        }
    }

    protected override async Task<string> StartDatabaseAsync(INetwork network)
    {
        oracle = new OracleBuilder("gvenzl/oracle-free:23-slim")
            .WithNetwork(network)
            .WithNetworkAliases(DatabaseAlias)
            .WithPassword(AdminPassword)
            .Build();
        await oracle.StartAsync();
        var builder = new OracleConnectionStringBuilder(oracle.GetConnectionString()) { UserID = "system", Password = AdminPassword };
        return builder.ConnectionString;
    }

    protected override async ValueTask DisposeDatabaseAsync()
    {
        if (oracle is not null)
        {
            await oracle.DisposeAsync();
        }
    }

    protected override object PluginConfig() => throw new NotSupportedException();

    protected override object DynamicStatements() => throw new NotSupportedException();

    protected override object StaticRoleBody(string name) => throw new NotSupportedException();
}
