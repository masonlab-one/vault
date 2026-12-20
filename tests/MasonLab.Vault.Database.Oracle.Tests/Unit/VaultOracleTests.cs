using System.Data.Common;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.Oracle;
using Microsoft.Extensions.DependencyInjection;
using Oracle.ManagedDataAccess.Client;

namespace MasonLab.Vault.Database.Oracle.Tests.Unit;

public sealed class VaultOracleTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_login_goes_into_ODP_NETs_connection_string_and_the_old_one_is_removed()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("APP_USER", "pw-1", 300));
        await using var source = VaultOracle.CreateDataSource("Data Source=db:1521/FREEPDB1;User Id=old;Password=old", h.Provider);

        await h.Provider.GetCredentialsAsync(Cancel);
        var withLogin = new OracleConnectionStringBuilder(source.GetConnectionString());

        Assert.DoesNotContain("old", source.ConnectionString, StringComparison.Ordinal);
        Assert.Equal("APP_USER", withLogin.UserID);
        Assert.Equal("pw-1", withLogin.Password);
        Assert.Equal("db:1521/FREEPDB1", withLogin.DataSource);
        Assert.IsType<OracleConnection>(source.CreateConnection());
    }

    [Fact]
    public void The_hooks_name_ODP_NETs_keys_and_failure()
    {
        Assert.Equal("User Id", VaultOracle.Hooks.UsernameKey);
        Assert.Equal(1017, VaultOracle.InvalidLogonError);
        Assert.False(VaultOracle.IsAuthenticationFailure(new TimeoutException()));
        Assert.False(VaultOracle.IsAuthenticationFailure(new FakeLoginException()));
        Assert.NotNull(VaultOracle.Hooks.ClearPool);
    }

    [Fact]
    public void Registers_an_Oracle_data_source()
    {
        using var services = new ServiceCollection()
            .AddVaultOracleDataSource("Data Source=db:1521/FREEPDB1", o =>
            {
                o.Address = new Uri("http://vault.test");
                o.Role = "app";
                o.Token = "t";
            })
            .BuildServiceProvider();

        var source = services.GetRequiredService<VaultDbDataSource>();

        Assert.Same(source, services.GetRequiredService<DbDataSource>());
        Assert.Same(OracleClientFactory.Instance, source.Factory);
        Assert.Same(VaultOracle.Hooks, source.Hooks);
    }
}
