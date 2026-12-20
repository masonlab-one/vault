using System.Data.Common;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class RegistrationTests
{
    [Fact]
    public void Registers_the_provider_and_the_generic_data_source_as_singletons()
    {
        var clock = new FakeTimeProvider();
        var factory = new FakeDbFactory();
        using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddVaultDbDataSource(factory, "Server=db;User ID=ignored;Password=ignored", o =>
            {
                o.Address = new Uri("http://vault.test");
                o.Role = "app";
                o.Token = "t";
            })
            .BuildServiceProvider();

        var source = services.GetRequiredService<VaultDbDataSource>();

        Assert.Same(source, services.GetRequiredService<DbDataSource>());
        Assert.Same(services.GetRequiredService<VaultDatabaseCredentialProvider>(), source.Provider);
        Assert.Same(clock, source.Provider.TimeProvider);
        Assert.Same(factory, source.Factory);
        Assert.DoesNotContain("ignored", source.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void Credentials_alone_register_only_the_provider()
    {
        using var services = new ServiceCollection()
            .AddVaultDatabaseCredentials(o =>
            {
                o.Address = new Uri("http://vault.test");
                o.Role = "app";
                o.Token = "t";
            })
            .BuildServiceProvider();

        Assert.NotNull(services.GetRequiredService<VaultDatabaseCredentialProvider>());
        Assert.Null(services.GetService<DbDataSource>());
    }
}
