using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.EntityFrameworkCore;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MasonLab.Vault.Database.EntityFrameworkCore.Tests.Integration;

/// <summary>EF Core contexts on a real database, configured with a login-less connection string and UseVaultCredentials.</summary>
public abstract class EfScenarios<TFixture>(TFixture fixture)
    where TFixture : VaultDatabaseFixture
{
    protected static CancellationToken Cancel => TestContext.Current.CancellationToken;

    protected abstract DbDriverHooks Hooks { get; }

    protected abstract void UseDatabase(DbContextOptionsBuilder options, string connectionString);

    [Fact]
    public async Task A_static_role_connects_through_EF_Core_and_a_rotation_is_recovered_by_the_retry()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("ef_static");
        using var provider = fixture.NewProvider(role);
        Assert.Equal(fixture.NameOf(role), await UserAsync(provider, fixture.Unpooled));
        Assert.Equal(fixture.NameOf(role), User(provider, fixture.Unpooled));
        var before = provider.Current!.Password;

        await fixture.RotateAsync(role);

        Assert.Equal(fixture.NameOf(role), await UserAsync(provider, fixture.Unpooled));
        Assert.NotEqual(before, provider.Current!.Password);
    }

    [Fact]
    public async Task A_revoked_dynamic_login_is_replaced_on_the_next_open()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(VaultDatabaseFixture.DynamicRole, o => o.RoleKind = VaultRoleKind.Dynamic);
        var first = await UserAsync(provider, fixture.Unpooled);

        await fixture.RevokeLeaseAsync(provider.Current!.LeaseId!);
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(first), TimeSpan.FromSeconds(10));

        var second = await UserAsync(provider, fixture.Unpooled);
        Assert.NotEqual(first, second);
        Assert.StartsWith(fixture.DynamicPrefix, second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dynamic_role_moves_to_new_logins_and_the_old_ones_are_revoked()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(VaultDatabaseFixture.DynamicRole, o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RefreshRatio = 0.5;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(1);
        });
        var users = new List<string>();

        var until = DateTime.UtcNow.AddSeconds(16);
        while (DateTime.UtcNow < until)
        {
            users.Add(await UserAsync(provider, fixture.ConnectionString));
            await Task.Delay(250, Cancel);
        }

        var distinct = users.Distinct(StringComparer.Ordinal).ToList();
        Assert.True(distinct.Count >= 2, $"Expected a new login, saw {string.Join(", ", distinct)}");
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(distinct[0]), TimeSpan.FromSeconds(15));
    }

    private ProbeContext Context(VaultDatabaseCredentialProvider provider, string connectionString)
    {
        var options = new DbContextOptionsBuilder<ProbeContext>();
        UseDatabase(options, connectionString);
        options.UseVaultCredentials(provider, Hooks);
        return new ProbeContext(options.Options);
    }

    private async Task<string> UserAsync(VaultDatabaseCredentialProvider provider, string connectionString)
    {
        await using var context = Context(provider, connectionString);
        await context.Database.OpenConnectionAsync(Cancel);
        try
        {
            return await fixture.CurrentUserAsync(context.Database.GetDbConnection());
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private string User(VaultDatabaseCredentialProvider provider, string connectionString)
    {
        using var context = Context(provider, connectionString);
        context.Database.OpenConnection();
        try
        {
            using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = fixture.CurrentUserSql;
            return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
        }
        finally
        {
            context.Database.CloseConnection();
        }
    }

    public sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options);
}
