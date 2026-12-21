using System.Data.Common;
using DotNet.Testcontainers.Networks;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MasonLab.Vault.Database.Testing;

/// <summary>PostgreSQL (DatabaseImages.Postgres) with the vault's postgresql-database-plugin.</summary>
public sealed class PostgresVaultFixture : VaultDatabaseFixture
{
    private const string SuperPassword = "postgres-super";
    private PostgreSqlContainer? postgres;

    public override DbProviderFactory Factory => NpgsqlFactory.Instance;

    public override string DynamicPrefix => "v-";

    public override string CurrentUserSql => "SELECT current_user::text";

    public override async Task<bool> LoginExistsAsync(string name) =>
        Convert.ToInt64(await ScalarAdminAsync($"SELECT count(*) FROM pg_roles WHERE rolname = '{name}'"), System.Globalization.CultureInfo.InvariantCulture) > 0;

    public override Task CreateLoginAsync(string name, string password) => ExecuteAdminAsync($"CREATE ROLE \"{name}\" LOGIN PASSWORD '{password}'");

    public override Task SetPasswordAsync(string name, string password) => ExecuteAdminAsync($"ALTER ROLE \"{name}\" PASSWORD '{password}'");

    public override Task DropLoginAsync(string name) => ExecuteAdminAsync($"DROP ROLE \"{name}\"");

    protected override async Task<string> StartDatabaseAsync(INetwork network)
    {
        postgres = new PostgreSqlBuilder(DatabaseImages.Postgres)
            .WithNetwork(network)
            .WithNetworkAliases(DatabaseAlias)
            .WithPassword(SuperPassword)
            .Build();
        await postgres.StartAsync();
        return postgres.GetConnectionString();
    }

    protected override async ValueTask DisposeDatabaseAsync()
    {
        if (postgres is not null)
        {
            await postgres.DisposeAsync();
        }
    }

    protected override object PluginConfig() => new
    {
        plugin_name = "postgresql-database-plugin",
        connection_url = $"postgresql://{{{{username}}}}:{{{{password}}}}@{DatabaseAlias}:5432/postgres?sslmode=disable",
        username = "postgres",
        password = SuperPassword,
        allowed_roles = "*",
        verify_connection = true,
    };

    protected override object DynamicStatements() => new
    {
        creation_statements = new[] { "CREATE ROLE \"{{name}}\" WITH LOGIN PASSWORD '{{password}}' VALID UNTIL '{{expiration}}';" },
    };

    protected override object StaticRoleBody(string name) => new { db_name = DatabaseAlias, username = name, rotation_period = "3600s" };
}
