using System.Data.Common;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.SqlClient;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace MasonLab.Vault.Database.SqlClient.Tests.Unit;

public sealed class VaultSqlClientTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_login_goes_into_SqlClients_connection_string_and_the_old_one_is_removed()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw;1", 300));
        await using var source = VaultSqlClient.CreateDataSource("Server=db;Database=app;UID=old;PWD=old;TrustServerCertificate=True", h.Provider);

        await h.Provider.GetCredentialsAsync(Cancel);
        var withLogin = new SqlConnectionStringBuilder(source.GetConnectionString());

        Assert.DoesNotContain("old", source.ConnectionString, StringComparison.Ordinal);
        Assert.Equal("app_user", withLogin.UserID);
        Assert.Equal("pw;1", withLogin.Password);
        Assert.Equal("app", withLogin.InitialCatalog);
        Assert.IsType<SqlConnection>(source.CreateConnection());
    }

    [Fact]
    public void The_hooks_name_SqlClients_keys_failure_and_pool()
    {
        Assert.Equal("User ID", VaultSqlClient.Hooks.UsernameKey);
        Assert.Equal(18456, VaultSqlClient.LoginFailedError);
        Assert.False(VaultSqlClient.IsAuthenticationFailure(new TimeoutException()));
        Assert.False(VaultSqlClient.IsAuthenticationFailure(new FakeLoginException()));
        using var connection = new SqlConnection("Server=db;User ID=u;Password=p");
        VaultSqlClient.Hooks.ClearPool!(connection);
    }

    [Fact]
    public void Registers_a_SqlClient_data_source()
    {
        using var services = new ServiceCollection()
            .AddVaultSqlClientDataSource("Server=db", o =>
            {
                o.Address = new Uri("http://vault.test");
                o.Role = "app";
                o.Token = "t";
                o.RoleKind = VaultRoleKind.Dynamic;
            })
            .BuildServiceProvider();

        var source = services.GetRequiredService<VaultDbDataSource>();

        Assert.Same(source, services.GetRequiredService<DbDataSource>());
        Assert.Same(SqlClientFactory.Instance, source.Factory);
        Assert.Same(VaultSqlClient.Hooks, source.Hooks);
    }
}
