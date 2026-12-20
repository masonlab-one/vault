using System.Data.Common;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// The behaviour every provider must show against a real database and vault: connect, follow a rotation, recover from a
/// rejected login, move to new dynamic logins (retiring and revoking the old ones), and replace a revoked login.
/// </summary>
public abstract class ProviderScenarios<TFixture>(TFixture fixture)
    where TFixture : VaultDatabaseFixture
{
    protected TFixture Fixture => fixture;

    protected static CancellationToken Cancel => TestContext.Current.CancellationToken;

    protected abstract DbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider);

    [Fact]
    public async Task A_static_role_connects()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_connect");
        using var provider = fixture.NewProvider(role);
        await using var source = CreateDataSource(fixture.ConnectionString, provider);

        Assert.Equal(fixture.NameOf(role), await fixture.CurrentUserAsync(source));
        Assert.Equal(fixture.NameOf(role), await fixture.CurrentUserAsync(source));
    }

    [Fact]
    public async Task A_static_rotation_is_read_again_at_the_recheck_and_connections_keep_working()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_recheck");
        using var provider = fixture.NewProvider(role, o => o.StaticRecheckInterval = TimeSpan.FromSeconds(1));
        await using var source = CreateDataSource(fixture.Unpooled, provider);
        Assert.Equal(fixture.NameOf(role), await fixture.CurrentUserAsync(source));
        var before = provider.Current!.Password;

        await fixture.RotateAsync(role);
        await Task.Delay(1200, Cancel);
        await provider.GetCredentialsAsync(Cancel);
        await Waits.ForAsync(() => provider.Current!.Password != before);

        Assert.Equal(fixture.NameOf(role), await fixture.CurrentUserAsync(source));
    }

    [Fact]
    public async Task A_rejected_static_password_is_read_again_and_the_open_retried()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_reject");
        using var provider = fixture.NewProvider(role);
        await using var source = CreateDataSource(fixture.Unpooled, provider);
        Assert.Equal(fixture.NameOf(role), await fixture.CurrentUserAsync(source));
        var before = provider.Current!.Password;

        // The cache would keep the old password for a minute; the database's rejection makes the open read the vault at once.
        await fixture.RotateAsync(role);

        Assert.Equal(fixture.NameOf(role), await fixture.CurrentUserAsync(source));
        Assert.NotEqual(before, provider.Current!.Password);
    }

    [Fact]
    public async Task A_dynamic_role_moves_to_new_logins_and_retires_the_old_ones()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(VaultDatabaseFixture.DynamicRole, o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RefreshRatio = 0.5;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(1);
        });
        await using var source = CreateDataSource(fixture.ConnectionString, provider);
        var users = new List<string>();

        // The role's lease is 6 s and its max TTL 12 s: within 16 s the lease is renewed, capped, and re-issued.
        var until = DateTime.UtcNow.AddSeconds(16);
        while (DateTime.UtcNow < until)
        {
            users.Add(await fixture.CurrentUserAsync(source));
            await Task.Delay(250, Cancel);
        }

        var distinct = users.Distinct(StringComparer.Ordinal).ToList();
        Assert.True(distinct.Count >= 2, $"Expected a new login, saw {string.Join(", ", distinct)}");
        Assert.All(distinct, u => Assert.StartsWith(fixture.DynamicPrefix, u, StringComparison.Ordinal));
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(distinct[0]), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task A_revoked_dynamic_login_is_replaced_and_the_open_retried()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(VaultDatabaseFixture.DynamicRole, o => o.RoleKind = VaultRoleKind.Dynamic);
        await using var source = CreateDataSource(fixture.Unpooled, provider);
        var first = await fixture.CurrentUserAsync(source);

        await fixture.RevokeLeaseAsync(provider.Current!.LeaseId!);
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(first), TimeSpan.FromSeconds(10));

        var second = await fixture.CurrentUserAsync(source);
        Assert.NotEqual(first, second);
        Assert.StartsWith(fixture.DynamicPrefix, second, StringComparison.Ordinal);
    }
}
