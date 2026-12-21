using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using Testcontainers.MongoDb;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// MongoDB (DatabaseImages.MongoDB) with authentication and HashiCorp Vault's mongodb-database-plugin on one Docker network, with the database
/// secrets engine, a dynamic role and AppRole auth set up. OpenBao ships no MongoDB plugin, so this fixture always runs
/// HashiCorp Vault (VAULT_IMAGE when it names a hashicorp/vault image). Without Docker the tests skip locally and fail
/// when CI=true.
/// </summary>
public sealed class MongoVaultFixture : IAsyncLifetime
{
    public const string DynamicRole = "dynamic";
    public const string AppDatabase = "app";
    private const string DatabaseAlias = "db";
    private const string RootUser = "root";
    private const string RootPassword = "mongo-root-pw";

    private INetwork? network;
    private IContainer? vault;
    private MongoDbContainer? mongo;
    private MongoClient? admin;

    public string? Unavailable { get; private set; }

    public static string VaultImage => Environment.GetEnvironmentVariable("VAULT_IMAGE") is { } image && image.StartsWith("hashicorp/vault", StringComparison.Ordinal)
        ? image
        : "hashicorp/vault:2.2.2";

    public Uri VaultAddress { get; private set; } = null!;

    public HttpClient Root { get; private set; } = null!;

    /// <summary>Host and port, without a login: the login comes from the vault.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    public string AppRoleId { get; private set; } = string.Empty;

    public string AppSecretId { get; private set; } = string.Empty;

    public IMongoClient Admin => admin!;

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
    public VaultDatabaseCredentialProvider NewProvider(string role, Action<VaultDatabaseOptions>? configure = null)
    {
        var options = new VaultDatabaseOptions { Address = VaultAddress, Token = VaultDatabaseFixture.RootToken, Role = role };
        configure?.Invoke(options);
        return new VaultDatabaseCredentialProvider(options);
    }

    /// <summary>A MongoDB user, with readWrite on the app database, managed by a new static role of the same name.</summary>
    public async Task<string> CreateStaticRoleAsync(string name)
    {
        await Admin.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "createUser", name },
            { "pwd", "Init" + Guid.NewGuid().ToString("N")[..16] },
            { "roles", new BsonArray { new BsonDocument { { "role", "readWrite" }, { "db", AppDatabase } } } },
        });
        await PostAsync($"database/static-roles/{name}", new { db_name = DatabaseAlias, username = name, rotation_period = "3600s" });
        return name;
    }

    public Task RotateAsync(string staticRole) => PostAsync($"database/rotate-role/{staticRole}", new { });

    public Task RevokeLeaseAsync(string leaseId) => PutAsync("sys/leases/revoke", new { lease_id = leaseId });

    /// <summary>The user the client's connection is authenticated as.</summary>
    public static async Task<string> CurrentUserAsync(IMongoClient client, CancellationToken cancellationToken)
    {
        var status = await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("connectionStatus", 1), cancellationToken: cancellationToken);
        return status["authInfo"]["authenticatedUsers"].AsBsonArray.Single()["user"].AsString;
    }

    public async Task<bool> LoginExistsAsync(string name)
    {
        var info = await Admin.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("usersInfo", name));
        return info["users"].AsBsonArray.Count > 0;
    }

    public async ValueTask DisposeAsync()
    {
        admin?.Dispose();
        Root?.Dispose();
        if (vault is not null)
        {
            await vault.DisposeAsync();
        }

        if (mongo is not null)
        {
            await mongo.DisposeAsync();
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
        mongo = new MongoDbBuilder(DatabaseImages.MongoDB)
            .WithNetwork(network)
            .WithNetworkAliases(DatabaseAlias)
            .WithUsername(RootUser)
            .WithPassword(RootPassword)
            .Build();
        vault = new ContainerBuilder(VaultImage)
            .WithNetwork(network)
            .WithEnvironment("VAULT_DEV_ROOT_TOKEN_ID", VaultDatabaseFixture.RootToken)
            .WithEnvironment("VAULT_DEV_LISTEN_ADDRESS", "0.0.0.0:8200")
            .WithEnvironment("SKIP_SETCAP", "true")
            .WithCommand("server", "-dev")
            .WithPortBinding(8200, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8200).ForPath("/v1/sys/health")))
            .Build();
        await Task.WhenAll(mongo.StartAsync(), vault.StartAsync());
        admin = new MongoClient(mongo.GetConnectionString());
        ConnectionString = $"mongodb://{mongo.Hostname}:{mongo.GetMappedPublicPort(27017)}/?directConnection=true";
        VaultAddress = new Uri($"http://{vault.Hostname}:{vault.GetMappedPublicPort(8200)}");
        Root = new HttpClient { BaseAddress = new Uri(VaultAddress, "/v1/") };
        Root.DefaultRequestHeaders.Add("X-Vault-Token", VaultDatabaseFixture.RootToken);

        await PostAsync("sys/mounts/database", new { type = "database" });
        await PostAsync($"database/config/{DatabaseAlias}", new
        {
            plugin_name = "mongodb-database-plugin",
            connection_url = $"mongodb://{{{{username}}}}:{{{{password}}}}@{DatabaseAlias}:27017/admin",
            username = RootUser,
            password = RootPassword,
            allowed_roles = "*",
            verify_connection = true,
        });
        await PostAsync($"database/roles/{DynamicRole}", new
        {
            db_name = DatabaseAlias,
            creation_statements = new[] { $$"""{"db":"admin","roles":[{"role":"readWrite","db":"{{AppDatabase}}"}]}""" },
            default_ttl = "6s",
            max_ttl = "12s",
        });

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
