using System.Data.Common;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.Npgsql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace MasonLab.Vault.Database.Npgsql.Tests.Unit;

public sealed class RegistrationTests
{
    [Fact]
    public void Registers_the_provider_and_data_sources_as_singletons()
    {
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddVaultNpgsqlDataSource("Host=db;Database=app;Username=ignored;Password=ignored", o =>
            {
                o.Address = new Uri("http://vault.test");
                o.Role = "app";
                o.Token = "t";
            });
        using var provider = services.BuildServiceProvider();

        var source = provider.GetRequiredService<VaultNpgsqlDataSource>();

        Assert.Same(source, provider.GetRequiredService<DbDataSource>());
        Assert.Same(provider.GetRequiredService<VaultDatabaseCredentialProvider>(), source.Provider);
        Assert.DoesNotContain("ignored", source.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("Host=db", source.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void NpgsqlDataSource_is_refused_for_a_dynamic_role()
    {
        var services = new ServiceCollection().AddVaultNpgsqlDataSource("Host=db", o =>
        {
            o.Address = new Uri("http://vault.test");
            o.Role = "app";
            o.Token = "t";
            o.RoleKind = VaultRoleKind.Dynamic;
        });
        using var provider = services.BuildServiceProvider();

        var failure = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<NpgsqlDataSource>());

        Assert.Contains("static roles and key-value secrets only", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseVaultCredentials_refuses_a_dynamic_role()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);

        Assert.Throws<NotSupportedException>(() => new NpgsqlDataSourceBuilder("Host=db").UseVaultCredentials(h.Provider));
    }

    [Fact]
    public void UseVaultCredentials_sets_the_user_and_name_and_drops_the_password()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var builder = new NpgsqlDataSourceBuilder("Host=db;Password=old");

        builder.UseVaultCredentials(h.Provider);

        Assert.Equal("app_user", builder.ConnectionStringBuilder.Username);
        Assert.Null(builder.ConnectionStringBuilder.Password);
        Assert.Equal("vault:database/app", builder.Name);
        using var source = builder.Build();
        Assert.NotNull(source);
    }

    [Fact]
    public void UseVaultCredentials_takes_a_key_value_secret()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.KeyValue;
            o.Mount = "secret";
            o.Role = "orders/db";
            o.KeyValueUsername = "orders_app";
        });
        h.Vault.On("GET /v1/secret/data/orders/db", FakeVault.KeyValue("""{"password":"pw-1"}"""));
        var builder = new NpgsqlDataSourceBuilder("Host=db;Password=old");

        builder.UseVaultCredentials(h.Provider);

        Assert.Equal("orders_app", builder.ConnectionStringBuilder.Username);
        Assert.Null(builder.ConnectionStringBuilder.Password);
        Assert.Equal("vault:secret/orders/db", builder.Name);
    }

    [Fact]
    public async Task A_dynamic_data_source_builds_a_pool_per_login_and_drains_the_old_one()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(30);
        });
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        await using var source = VaultNpgsqlDataSource.Create("Host=db", h.Provider);

        var first = source.Current;
        Assert.Same(first, source.Current);
        Assert.Contains("v-app-1", first.ConnectionString, StringComparison.Ordinal);

        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        var second = source.Current;

        Assert.NotSame(first, second);
        Assert.Contains("v-app-2", second.ConnectionString, StringComparison.Ordinal);
        Assert.Equal(0, h.Vault.Count("PUT /v1/sys/leases/revoke"));

        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await h.SettleAsync(_ => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);
        Assert.Contains("database/creds/app/1", h.Vault.Requests.Single(r => r.Route == "PUT /v1/sys/leases/revoke").Body, StringComparison.Ordinal);
        Assert.Contains(h.Logs, l => l.Message.Contains("Switched to the database login v-app-2", StringComparison.Ordinal));
    }

    [Fact]
    public void The_hooks_name_Npgsqls_keys_and_failures()
    {
        Assert.Equal("Username", VaultNpgsql.Hooks.UsernameKey);
        Assert.True(VaultNpgsql.IsAuthenticationFailure(new PostgresException("bad", "FATAL", "FATAL", PostgresErrorCodes.InvalidPassword)));
        Assert.False(VaultNpgsql.IsAuthenticationFailure(new PostgresException("gone", "FATAL", "FATAL", PostgresErrorCodes.InvalidCatalogName)));
        using var connection = new NpgsqlConnection("Host=db;Username=u;Password=p");
        VaultNpgsql.Hooks.ClearPool!(connection);
    }
}
