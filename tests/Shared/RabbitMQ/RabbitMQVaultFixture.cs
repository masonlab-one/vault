using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Testcontainers.RabbitMq;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// RabbitMQ 4 with the management plugin (the secrets engine creates and deletes users through its HTTP API) and a
/// dev-mode vault on one Docker network, with the RabbitMQ secrets engine mounted twice: <c>rabbitmq</c> with short leases
/// (6 s, max TTL 12 s) to watch renewals and new users, and <c>rabbitmq-long</c> with one-hour leases. OpenBao by default;
/// set VAULT_IMAGE=hashicorp/vault:2.x for Vault (both ship the engine). Without Docker the tests skip locally and fail
/// when CI=true.
/// </summary>
public sealed class RabbitMQVaultFixture : IAsyncLifetime
{
    public const string Role = "app";
    public const string ShortMount = "rabbitmq";
    public const string LongMount = "rabbitmq-long";
    private const string BrokerAlias = "rabbit";
    private const string AdminUser = "admin";
    private const string AdminPassword = "rabbit-admin-pw";

    private INetwork? network;
    private IContainer? vault;
    private RabbitMqContainer? rabbit;

    public string? Unavailable { get; private set; }

    public static string VaultImage => Environment.GetEnvironmentVariable("VAULT_IMAGE") is { Length: > 0 } image ? image : "openbao/openbao:2.7.4";

    public Uri VaultAddress { get; private set; } = null!;

    public HttpClient Root { get; private set; } = null!;

    /// <summary>The broker's management API, signed in as the admin.</summary>
    public HttpClient Management { get; private set; } = null!;

    /// <summary>An amqp:// URI without a login: the login comes from the vault.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    public string AppRoleId { get; private set; } = string.Empty;

    public string AppSecretId { get; private set; } = string.Empty;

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

    /// <summary>A provider for the role on <paramref name="mount"/>, signed in with the root token.</summary>
    public VaultDatabaseCredentialProvider NewProvider(string mount, Action<VaultDatabaseOptions>? configure = null)
    {
        var options = new VaultDatabaseOptions
        {
            Address = VaultAddress,
            Token = VaultDatabaseFixture.RootToken,
            Mount = mount,
            Role = Role,
            RoleKind = VaultRoleKind.Dynamic,
        };
        configure?.Invoke(options);
        return new VaultDatabaseCredentialProvider(options);
    }

    public async Task RevokeLeaseAsync(string leaseId)
    {
        using var response = await Root.PutAsync("sys/leases/revoke", JsonContent.Create(new { lease_id = leaseId }));
        await EnsureAsync(response, "sys/leases/revoke");
    }

    public async Task<bool> UserExistsAsync(string name)
    {
        using var response = await Management.GetAsync($"users/{Uri.EscapeDataString(name)}");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        response.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>The users of the broker's open connections, as the management API lists them.</summary>
    public async Task<IReadOnlyList<string>> ConnectionUsersAsync()
    {
        var connections = await Management.GetFromJsonAsync<JsonElement>("connections");
        return connections.EnumerateArray().Select(c => c.GetProperty("user").GetString()!).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        Root?.Dispose();
        Management?.Dispose();
        if (vault is not null)
        {
            await vault.DisposeAsync();
        }

        if (rabbit is not null)
        {
            await rabbit.DisposeAsync();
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
        rabbit = new RabbitMqBuilder("rabbitmq:4-management")
            .WithNetwork(network)
            .WithNetworkAliases(BrokerAlias)
            .WithUsername(AdminUser)
            .WithPassword(AdminPassword)
            .WithPortBinding(15672, true)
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
        await Task.WhenAll(rabbit.StartAsync(), vault.StartAsync());
        ConnectionString = $"amqp://{rabbit.Hostname}:{rabbit.GetMappedPublicPort(5672)}/";
        Management = new HttpClient { BaseAddress = new Uri($"http://{rabbit.Hostname}:{rabbit.GetMappedPublicPort(15672)}/api/") };
        Management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{AdminUser}:{AdminPassword}")));
        await WaitForManagementAsync();
        VaultAddress = new Uri($"http://{vault.Hostname}:{vault.GetMappedPublicPort(8200)}");
        Root = new HttpClient { BaseAddress = new Uri(VaultAddress, "/v1/") };
        Root.DefaultRequestHeaders.Add("X-Vault-Token", VaultDatabaseFixture.RootToken);

        foreach (var (mount, ttl, maxTtl) in new[] { (ShortMount, 6, 12), (LongMount, 3600, 7200) })
        {
            await PostAsync($"sys/mounts/{mount}", new { type = "rabbitmq" });
            await PostAsync($"{mount}/config/connection", new
            {
                connection_uri = $"http://{BrokerAlias}:15672",
                username = AdminUser,
                password = AdminPassword,
                verify_connection = true,
            });
            await PostAsync($"{mount}/config/lease", new { ttl, max_ttl = maxTtl });
            await PostAsync($"{mount}/roles/{Role}", new
            {
                vhosts = """{"/":{"configure":".*","write":".*","read":".*"}}""",
            });
        }

        await PostAsync("sys/auth/approle", new { type = "approle" });
        await PutAsync("sys/policies/acl/app", new
        {
            policy = """
                path "rabbitmq/creds/*" { capabilities = ["read"] }
                path "rabbitmq-long/creds/*" { capabilities = ["read"] }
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

    // The AMQP port opens before the management plugin listens.
    private async Task WaitForManagementAsync()
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            try
            {
                using var response = await Management.GetAsync("overview");
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException) when (DateTime.UtcNow < until)
            {
                // Not listening yet.
            }

            if (DateTime.UtcNow >= until)
            {
                throw new InvalidOperationException("The RabbitMQ management API did not come up.");
            }

            await Task.Delay(500);
        }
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
