using System.Data.Common;
using DotNet.Testcontainers.Networks;
using MySqlConnector;
using Testcontainers.MySql;

namespace MasonLab.Vault.Database.Testing;

/// <summary>MySQL (DatabaseImages.MySql) with the vault's mysql-database-plugin.</summary>
public sealed class MySqlVaultFixture : VaultDatabaseFixture
{
    private const string RootPassword = "mysql-root";
    private MySqlContainer? mysql;

    public override DbProviderFactory Factory => MySqlConnectorFactory.Instance;

    public override string DynamicPrefix => "v-";

    public override string CurrentUserSql => "SELECT SUBSTRING_INDEX(CURRENT_USER(), '@', 1)";

    public override async Task<bool> LoginExistsAsync(string name) =>
        Convert.ToInt64(await ScalarAdminAsync($"SELECT count(*) FROM mysql.user WHERE user = '{name}'"), System.Globalization.CultureInfo.InvariantCulture) > 0;

    public override async Task CreateLoginAsync(string name, string password)
    {
        await ExecuteAdminAsync($"CREATE USER '{name}'@'%' IDENTIFIED BY '{password}'");
        await ExecuteAdminAsync($"GRANT SELECT ON test.* TO '{name}'@'%'");
    }

    public override Task SetPasswordAsync(string name, string password) => ExecuteAdminAsync($"ALTER USER '{name}'@'%' IDENTIFIED BY '{password}'");

    public override Task DropLoginAsync(string name) => ExecuteAdminAsync($"DROP USER '{name}'@'%'");

    protected override async Task<string> StartDatabaseAsync(INetwork network)
    {
        mysql = new MySqlBuilder(DatabaseImages.MySql)
            .WithNetwork(network)
            .WithNetworkAliases(DatabaseAlias)
            .WithUsername("root")
            .WithPassword(RootPassword)
            .Build();
        await mysql.StartAsync();
        return mysql.GetConnectionString();
    }

    protected override async ValueTask DisposeDatabaseAsync()
    {
        if (mysql is not null)
        {
            await mysql.DisposeAsync();
        }
    }

    protected override object PluginConfig() => new
    {
        plugin_name = "mysql-database-plugin",
        connection_url = $"{{{{username}}}}:{{{{password}}}}@tcp({DatabaseAlias}:3306)/?tls=skip-verify",
        username = "root",
        password = RootPassword,
        allowed_roles = "*",
        verify_connection = true,
    };

    protected override object DynamicStatements() => new
    {
        creation_statements = new[] { "CREATE USER '{{name}}'@'%' IDENTIFIED BY '{{password}}';", "GRANT SELECT ON test.* TO '{{name}}'@'%';" },
    };

    protected override object StaticRoleBody(string name) => new
    {
        db_name = DatabaseAlias,
        username = name,
        rotation_period = "3600s",
        rotation_statements = new[] { "ALTER USER '{{name}}'@'%' IDENTIFIED BY '{{password}}';" },
    };
}
