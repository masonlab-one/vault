using System.Data.Common;
using DotNet.Testcontainers.Networks;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// SQL Server (DatabaseImages.SqlServer) with the vault's mssql-database-plugin. OpenBao ships no SQL Server plugin, so this fixture always runs
/// HashiCorp Vault (VAULT_IMAGE when it names a hashicorp/vault image).
/// </summary>
public sealed class SqlServerVaultFixture : VaultDatabaseFixture
{
    private const string SaPassword = "Vault-Test-Sa-1";
    private MsSqlContainer? sqlServer;

    public override string VaultImage => Environment.GetEnvironmentVariable("VAULT_IMAGE") is { } image && image.StartsWith("hashicorp/vault", StringComparison.Ordinal)
        ? image
        : "hashicorp/vault:2.2.2";

    public override DbProviderFactory Factory => SqlClientFactory.Instance;

    public override string DynamicPrefix => "v-";

    public override string CurrentUserSql => "SELECT SUSER_SNAME()";

    public override async Task<bool> LoginExistsAsync(string name) =>
        Convert.ToInt32(await ScalarAdminAsync($"SELECT count(*) FROM sys.server_principals WHERE name = N'{name}'"), System.Globalization.CultureInfo.InvariantCulture) > 0;

    public override Task CreateLoginAsync(string name, string password) => ExecuteAdminAsync($"CREATE LOGIN [{name}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF");

    public override Task SetPasswordAsync(string name, string password) => ExecuteAdminAsync($"ALTER LOGIN [{name}] WITH PASSWORD = N'{password}'");

    public override Task DropLoginAsync(string name) => ExecuteAdminAsync($"DROP LOGIN [{name}]");

    protected override async Task<string> StartDatabaseAsync(INetwork network)
    {
        sqlServer = new MsSqlBuilder(DatabaseImages.SqlServer)
            .WithNetwork(network)
            .WithNetworkAliases(DatabaseAlias)
            .WithPassword(SaPassword)
            .Build();
        await sqlServer.StartAsync();
        return sqlServer.GetConnectionString();
    }

    protected override async ValueTask DisposeDatabaseAsync()
    {
        if (sqlServer is not null)
        {
            await sqlServer.DisposeAsync();
        }
    }

    protected override object PluginConfig() => new
    {
        plugin_name = "mssql-database-plugin",
        connection_url = $"sqlserver://{{{{username}}}}:{{{{password}}}}@{DatabaseAlias}:1433",
        username = "sa",
        password = SaPassword,
        allowed_roles = "*",
        verify_connection = true,
    };

    protected override object DynamicStatements() => new
    {
        creation_statements = new[] { "CREATE LOGIN [{{name}}] WITH PASSWORD = '{{password}}';" },
    };

    protected override object StaticRoleBody(string name) => new { db_name = DatabaseAlias, username = name, rotation_period = "3600s" };
}
