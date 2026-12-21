using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class OptionsTests
{
    [Fact]
    public void Complete_token_options_validate()
    {
        var options = new VaultDatabaseOptions { Address = new Uri("https://vault.test"), Role = "app", Token = "t" };

        Assert.Empty(options.Validate());
    }

    [Theory]
    [InlineData(VaultAuthMethod.Token, "Token auth needs Token or TokenFile.")]
    [InlineData(VaultAuthMethod.AppRole, "AppRole auth needs RoleId.")]
    [InlineData(VaultAuthMethod.Kubernetes, "Kubernetes auth needs KubernetesRole.")]
    public void Each_method_names_what_it_misses(VaultAuthMethod method, string problem)
    {
        var options = new VaultDatabaseOptions { Address = new Uri("https://vault.test"), Role = "app", AuthMethod = method };

        Assert.Contains(problem, options.Validate());
    }

    [Fact]
    public void Missing_address_role_and_bad_ranges_are_listed_together()
    {
        var options = new VaultDatabaseOptions
        {
            Token = "t",
            RefreshRatio = 1.5,
            RequestTimeout = TimeSpan.Zero,
            InvalidationGap = TimeSpan.FromSeconds(-1),
            AuthMethod = (VaultAuthMethod)42,
        };

        var problems = options.Validate();

        Assert.Contains(problems, p => p.StartsWith("Address", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("Role must", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("RefreshRatio", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("RequestTimeout", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("InvalidationGap", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("AuthMethod", StringComparison.Ordinal));
    }

    [Fact]
    public void A_key_value_role_needs_its_keys()
    {
        var options = new VaultDatabaseOptions
        {
            Address = new Uri("https://vault.test"),
            Role = "orders/db",
            Token = "t",
            RoleKind = VaultRoleKind.KeyValue,
            KeyValuePasswordKey = " ",
            KeyValueUsernameKey = string.Empty,
        };

        var problems = options.Validate();

        Assert.Contains("A KeyValue role needs KeyValuePasswordKey.", problems);
        Assert.Contains("A KeyValue role needs KeyValueUsername or KeyValueUsernameKey.", problems);

        options.KeyValuePasswordKey = "password";
        options.KeyValueUsername = "orders_app";
        Assert.Empty(options.Validate());
    }

    [Fact]
    public void The_provider_refuses_unusable_options()
    {
        var failure = Assert.Throws<ArgumentException>(() => new VaultDatabaseCredentialProvider(new VaultDatabaseOptions()));

        Assert.Contains("Address must be an absolute URI", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_default_data_source_name_names_the_mount_and_role()
    {
        Assert.Equal("vault:db/app", new VaultDatabaseOptions { Mount = "/db/", Role = "app" }.EffectiveDataSourceName);
        Assert.Equal("mine", new VaultDatabaseOptions { Role = "app", DataSourceName = "mine" }.EffectiveDataSourceName);
    }
}
