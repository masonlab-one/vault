using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using StackExchange.Redis;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// Redis 8 with ACLs (the default user needs a password, and a <c>vault</c> user manages the others) and a dev-mode vault
/// on one Docker network, with the database secrets engine's redis-database-plugin, two dynamic roles (<c>dynamic</c>:
/// leases of 6 s, max TTL 12 s; <c>dynamic-long</c>: one hour) and AppRole auth set up. OpenBao by default; set
/// VAULT_IMAGE=hashicorp/vault:2.x for Vault (both ship the plugin). Without Docker the tests skip locally and fail when
/// CI=true.
/// </summary>
public sealed class RedisVaultFixture : IAsyncLifetime
{
    public const string DynamicRole = "dynamic";
    public const string LongDynamicRole = "dynamic-long";
    public const string RedisImage = "redis:8";
    private const string DatabaseAlias = "db";
    private const string AdminPassword = "redis-admin-pw";
    private const string VaultUser = "vault";
    private const string VaultUserPassword = "redis-vault-pw";

    // Every key, every channel, every command: what the tests need, not a production role.
    private const string AclRules = """["~*", "&*", "+@all"]""";

    private INetwork? network;
    private IContainer? vault;
    private IContainer? redis;
    private ConnectionMultiplexer? admin;

    public string? Unavailable { get; private set; }

    public static string VaultImage => Environment.GetEnvironmentVariable("VAULT_IMAGE") is { Length: > 0 } image ? image : "openbao/openbao:2.7.4";

    public Uri VaultAddress { get; private set; } = null!;

    public HttpClient Root { get; private set; } = null!;

    /// <summary>Host and port, without a login: the login comes from the vault.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    public string AppRoleId { get; private set; } = string.Empty;

    public string AppSecretId { get; private set; } = string.Empty;

    /// <summary>The default user, with admin commands allowed.</summary>
    public IServer Admin => admin!.GetServers().Single();

    public async ValueTask InitializeAsync()
    {
        try
        {
            await StartAsync();
        }
        catch (Exception exception) when (!VaultDatabaseFixture.IsCi && exception is DockerUnavailableException)
        {
            Unavailable = $"Docker is not available ({exception.GetType().Name}: {exception.Message})";
        }
    }

    public void Require()
    {
        if (Unavailable is not null)
        {
            Assert.Skip(Unavailable + "; set CI=true to make this a failure.");
        }
    }

    /// <summary>A provider for <paramref name="role"/>, signed in with the root token.</summary>
    public VaultDatabaseCredentialProvider NewProvider(string role, VaultRoleKind kind, Action<VaultDatabaseOptions>? configure = null)
    {
        var options = new VaultDatabaseOptions { Address = VaultAddress, Token = VaultDatabaseFixture.RootToken, Role = role, RoleKind = kind };
        configure?.Invoke(options);
        return new VaultDatabaseCredentialProvider(options);
    }

    /// <summary>A Redis ACL user, allowed everything, managed by a new static role of the same name.</summary>
    public async Task<string> CreateStaticRoleAsync(string name)
    {
        await Admin.ExecuteAsync("ACL", "SETUSER", name, "on", ">Init" + Guid.NewGuid().ToString("N")[..16], "~*", "&*", "+@all");
        await PostAsync($"database/static-roles/{name}", new { db_name = DatabaseAlias, username = name, rotation_period = "3600s" });
        return name;
    }

    public Task RotateAsync(string staticRole) => PostAsync($"database/rotate-role/{staticRole}", new { });

    public Task RevokeLeaseAsync(string leaseId) => PutAsync("sys/leases/revoke", new { lease_id = leaseId });

    /// <summary>The user a multiplexer's interactive connection is signed in as.</summary>
    public static async Task<string> WhoAmIAsync(IConnectionMultiplexer connection) =>
        (string)(await connection.GetDatabase().ExecuteAsync("ACL", "WHOAMI"))!;

    public async Task<bool> UserExistsAsync(string name) =>
        ((RedisResult[])(await Admin.ExecuteAsync("ACL", "USERS"))!).Any(user => (string?)user == name);

    /// <summary>The users of the client connections other than the admin's.</summary>
    public async Task<IReadOnlyList<string>> ConnectedUsersAsync()
    {
        var clients = await Admin.ClientListAsync();
        return clients
            .Select(c => System.Text.RegularExpressions.Regex.Match(c.Raw ?? string.Empty, @"\buser=(\S+)").Groups[1].Value)
            .Where(user => user is not "default" and not VaultUser)
            .ToList();
    }

    /// <summary>Closes every connection signed in as <paramref name="user"/>, as a network failure would.</summary>
    public Task KillConnectionsAsync(string user) => Admin.ExecuteAsync("CLIENT", "KILL", "USER", user);

    public async ValueTask DisposeAsync()
    {
        if (admin is not null)
        {
            await admin.DisposeAsync();
        }

        Root?.Dispose();
        if (vault is not null)
        {
            await vault.DisposeAsync();
        }

        if (redis is not null)
        {
            await redis.DisposeAsync();
        }

        if (network is not null)
        {
            await network.DisposeAsync();
        }
    }

    private async Task StartAsync()
    {
        network = new NetworkBuilder().Build();
        await network.CreateAsync();
        redis = new ContainerBuilder(RedisImage)
            .WithNetwork(network)
            .WithNetworkAliases(DatabaseAlias)
            .WithCommand("redis-server", "--requirepass", AdminPassword)
            .WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
            .Build();
        vault = new ContainerBuilder(VaultImage)
            .WithNetwork(network)
            .WithEnvironment("BAO_DEV_ROOT_TOKEN_ID", VaultDatabaseFixture.RootToken)
            .WithEnvironment("BAO_DEV_LISTEN_ADDRESS", "0.0.0.0:8200")
            .WithEnvironment("VAULT_DEV_ROOT_TOKEN_ID", VaultDatabaseFixture.RootToken)
            .WithEnvironment("VAULT_DEV_LISTEN_ADDRESS", "0.0.0.0:8200")
            .WithEnvironment("SKIP_SETCAP", "true")
            .WithCommand("server", "-dev")
            .WithPortBinding(8200, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8200).ForPath("/v1/sys/health")))
            .Build();
        await Task.WhenAll(redis.StartAsync(), vault.StartAsync());
        ConnectionString = $"{redis.Hostname}:{redis.GetMappedPublicPort(6379)}";
        admin = await ConnectionMultiplexer.ConnectAsync($"{ConnectionString},password={AdminPassword},allowAdmin=true,name=admin");
        await Admin.ExecuteAsync("ACL", "SETUSER", VaultUser, "on", ">" + VaultUserPassword, "~*", "&*", "+@all");

        VaultAddress = new Uri($"http://{vault.Hostname}:{vault.GetMappedPublicPort(8200)}");
        Root = new HttpClient { BaseAddress = new Uri(VaultAddress, "/v1/") };
        Root.DefaultRequestHeaders.Add("X-Vault-Token", VaultDatabaseFixture.RootToken);

        await PostAsync("sys/mounts/database", new { type = "database" });
        await PostAsync($"database/config/{DatabaseAlias}", new
        {
            plugin_name = "redis-database-plugin",
            host = DatabaseAlias,
            port = 6379,
            username = VaultUser,
            password = VaultUserPassword,
            allowed_roles = "*",
            verify_connection = true,
        });
        await PostAsync($"database/roles/{DynamicRole}", new { db_name = DatabaseAlias, creation_statements = AclRules, default_ttl = "6s", max_ttl = "12s" });
        await PostAsync($"database/roles/{LongDynamicRole}", new { db_name = DatabaseAlias, creation_statements = AclRules, default_ttl = "1h", max_ttl = "4h" });

        await PostAsync("sys/auth/approle", new { type = "approle" });
        await PutAsync("sys/policies/acl/app", new
        {
            policy = """
                path "database/static-creds/*" { capabilities = ["read"] }
                path "database/creds/*" { capabilities = ["read"] }
                path "sys/leases/renew" { capabilities = ["update"] }
                path "sys/leases/revoke" { capabilities = ["update"] }
                """,
        });
        await PostAsync("auth/approle/role/app", new { token_policies = new[] { "app" }, token_ttl = "1h", token_max_ttl = "4h" });
        using (var roleId = await Root.GetAsync("auth/approle/role/app/role-id"))
        {
            await EnsureAsync(roleId, "role-id");
            AppRoleId = (await roleId.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("role_id").GetString()!;
        }

        using var secret = await Root.PostAsync("auth/approle/role/app/secret-id", JsonContent.Create(new { }));
        await EnsureAsync(secret, "secret-id");
        AppSecretId = (await secret.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("secret_id").GetString()!;
    }

    private async Task PostAsync(string path, object body)
    {
        using var response = await Root.PostAsync(path, JsonContent.Create(body));
        await EnsureAsync(response, path);
    }

    private async Task PutAsync(string path, object body)
    {
        using var response = await Root.PutAsync(path, JsonContent.Create(body));
        await EnsureAsync(response, path);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string path)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Vault set-up {path} failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }
}
