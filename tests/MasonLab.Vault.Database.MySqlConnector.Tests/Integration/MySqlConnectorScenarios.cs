using System.Data.Common;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.MySqlConnector;
using MySqlConnector;

namespace MasonLab.Vault.Database.MySqlConnector.Tests.Integration;

public sealed class MySqlConnectorScenarios(MySqlVaultFixture fixture)
    : ProviderScenarios<MySqlVaultFixture>(fixture), IClassFixture<MySqlVaultFixture>
{
    protected override DbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultMySqlDataSource.Create(connectionString, provider);

    // A plain MySqlDataSource over a static role: the periodic password provider picks up a rotation within its interval.
    [Fact]
    public async Task A_plain_MySqlDataSource_follows_a_static_rotation()
    {
        Fixture.Require();
        var role = await Fixture.CreateStaticRoleAsync("st_plain");
        using var provider = Fixture.NewProvider(role, o => o.StaticRecheckInterval = TimeSpan.FromSeconds(1));
        await using var source = new MySqlDataSourceBuilder(Fixture.Unpooled)
            .UseVaultCredentials(provider, TimeSpan.FromSeconds(1))
            .Build();
        Assert.Equal(role, await Fixture.CurrentUserAsync(source));
        var before = provider.Current!.Password;

        await Fixture.RotateAsync(role);
        await Waits.ForAsync(async () =>
        {
            await provider.GetCredentialsAsync(TestContext.Current.CancellationToken);
            return provider.Current!.Password != before;
        }, TimeSpan.FromSeconds(10));
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        Assert.Equal(role, await Fixture.CurrentUserAsync(source));
    }
}
