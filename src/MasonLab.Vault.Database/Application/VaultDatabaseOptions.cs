using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Application;

/// <summary>Where the database login comes from and how the vault is signed in to. Works with Vault and OpenBao alike.</summary>
public sealed class VaultDatabaseOptions
{
    /// <summary>The usual configuration section name, <c>VaultDatabase</c>.</summary>
    public const string SectionName = "VaultDatabase";

    /// <summary>The vault's address, for example <c>https://vault.example.com:8200</c>. Required.</summary>
    public Uri? Address { get; set; }

    /// <summary>The vault namespace (Vault Enterprise, OpenBao namespaces), sent as <c>X-Vault-Namespace</c>; null for none.</summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// The mount path of the database secrets engine, or of the KV version 2 engine for <see cref="VaultRoleKind.KeyValue"/>.
    /// Default <c>database</c>.
    /// </summary>
    public string Mount { get; set; } = "database";

    /// <summary>
    /// The role to read, or for <see cref="VaultRoleKind.KeyValue"/> the secret's path inside the mount (without
    /// <c>data/</c>, for example <c>orders/database</c>). Required.
    /// </summary>
    public string? Role { get; set; }

    /// <summary>
    /// Static role (fixed login, rotating password), dynamic role (a new login per lease) or a KV version 2 secret (fixed
    /// login, password changed by hand). Default static.
    /// </summary>
    public VaultRoleKind RoleKind { get; set; } = VaultRoleKind.Static;

    /// <summary>
    /// <see cref="VaultRoleKind.KeyValue"/>: the database user name to use, when the secret holds only the password. When
    /// null, the user name is read from the secret's <see cref="KeyValueUsernameKey"/>.
    /// </summary>
    public string? KeyValueUsername { get; set; }

    /// <summary><see cref="VaultRoleKind.KeyValue"/>: the key of the user name in the secret. Default <c>username</c>.</summary>
    public string KeyValueUsernameKey { get; set; } = "username";

    /// <summary><see cref="VaultRoleKind.KeyValue"/>: the key of the password in the secret. Default <c>password</c>.</summary>
    public string KeyValuePasswordKey { get; set; } = "password";

    /// <summary>How to sign in to the vault. Default <see cref="VaultAuthMethod.Token"/>.</summary>
    public VaultAuthMethod AuthMethod { get; set; } = VaultAuthMethod.Token;

    /// <summary>The auth mount path; null uses the method's default (<c>approle</c> or <c>kubernetes</c>).</summary>
    public string? AuthMount { get; set; }

    /// <summary>The vault token (token auth). Give this or <see cref="TokenFile"/>.</summary>
    public string? Token { get; set; }

    /// <summary>A file holding the vault token (token auth), read again at every sign-in, so a token an agent renews is used.</summary>
    public string? TokenFile { get; set; }

    /// <summary>The AppRole role ID (AppRole auth). Required for AppRole.</summary>
    public string? RoleId { get; set; }

    /// <summary>The AppRole secret ID (AppRole auth). Give this or <see cref="SecretIdFile"/>.</summary>
    public string? SecretId { get; set; }

    /// <summary>A file holding the AppRole secret ID, read again at every sign-in.</summary>
    public string? SecretIdFile { get; set; }

    /// <summary>The vault role to sign in as (Kubernetes auth). Required for Kubernetes.</summary>
    public string? KubernetesRole { get; set; }

    /// <summary>The service account token file (Kubernetes auth), read again at every sign-in.</summary>
    public string KubernetesTokenFile { get; set; } = "/var/run/secrets/kubernetes.io/serviceaccount/token";

    /// <summary>
    /// The share of a lease or token TTL after which it is renewed (or a new one issued) in the background, between 0.1
    /// and 0.95. Default 2/3.
    /// </summary>
    public double RefreshRatio { get; set; } = 2.0 / 3.0;

    /// <summary>
    /// The longest a static role's or key-value secret's password is reused without asking the vault, so a rotation made
    /// by hand (or a new secret version) is picked up too. Default one minute.
    /// </summary>
    public TimeSpan StaticRecheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after a static role's scheduled rotation the password is read again; the vault rotates on a ticker, so a
    /// password due now may still be the old one for a moment. Default 2 seconds.
    /// </summary>
    public TimeSpan RotationGrace { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>After a failed background refresh, how long the last login is kept before the next try. Default 15 seconds.</summary>
    public TimeSpan FailureRetryDelay { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Keeps serving the held login past its planned end (a dynamic lease's expiry, a static role's rotation) while the
    /// vault cannot be reached: a failed connection, a timeout, or a 5xx answer such as 503 when sealed. The vault is tried
    /// again every <see cref="FailureRetryDelay"/>, and the first login it serves replaces the held one. A login the
    /// database rejects is still dropped (see <see cref="Infrastructure.VaultDatabaseCredentialProvider.Invalidate"/>), and a
    /// vault refusal (4xx, such as 403 for a revoked token or role) still fails. The login is held in memory only.
    /// <see cref="Infrastructure.VaultDatabaseCredentialProvider.VaultUnavailableSince"/> tells when serving it began.
    /// Default false: past its end, a login is not served without the vault.
    /// </summary>
    public bool ServeHeldLoginWhileVaultUnavailable { get; set; }

    /// <summary>
    /// A login read because the database rejected the previous one is not thrown away again within this time, so a vault
    /// that keeps serving a wrong password costs one read per gap, not one per failed open. Default 5 seconds.
    /// </summary>
    public TimeSpan InvalidationGap { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Dynamic roles: how long a replaced login's connection pool keeps serving connections already handed out before it
    /// is disposed and its lease revoked. Default 30 seconds.
    /// </summary>
    public TimeSpan RetiredPoolDrainTime { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Dynamic roles: revoke a replaced login's lease once its pool is drained. Default true.</summary>
    public bool RevokeRetiredLeases { get; set; } = true;

    /// <summary>The timeout of each vault request. Default 10 seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The name given to data sources built for this role (Npgsql and MySqlConnector use it in their logs and traces,
    /// and Npgsql to match rejected logins); null uses <c>vault:{Mount}/{Role}</c>.
    /// </summary>
    public string? DataSourceName { get; set; }

    internal string EffectiveAuthMount => (AuthMount ?? AuthMethod switch
    {
        VaultAuthMethod.Kubernetes => "kubernetes",
        _ => "approle",
    }).Trim('/');

    /// <summary>The data source name in use: <see cref="DataSourceName"/>, or <c>vault:{Mount}/{Role}</c> when it is null.</summary>
    public string EffectiveDataSourceName => DataSourceName ?? $"vault:{Mount.Trim('/')}/{Role}";

    /// <summary>Lists what is missing or out of range; empty when the options are usable.</summary>
    /// <returns>One line per problem.</returns>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (Address is not { IsAbsoluteUri: true })
        {
            problems.Add("Address must be an absolute URI, such as https://vault.example.com:8200.");
        }

        if (string.IsNullOrWhiteSpace(Mount))
        {
            problems.Add("Mount must name the database secrets engine mount (or the KV v2 mount for a KeyValue role).");
        }

        if (string.IsNullOrWhiteSpace(Role))
        {
            problems.Add("Role must name the database role to read (or the secret's path for a KeyValue role).");
        }

        if (RoleKind == VaultRoleKind.KeyValue)
        {
            if (string.IsNullOrWhiteSpace(KeyValuePasswordKey))
            {
                problems.Add("A KeyValue role needs KeyValuePasswordKey.");
            }

            if (string.IsNullOrWhiteSpace(KeyValueUsername) && string.IsNullOrWhiteSpace(KeyValueUsernameKey))
            {
                problems.Add("A KeyValue role needs KeyValueUsername or KeyValueUsernameKey.");
            }
        }

        switch (AuthMethod)
        {
            case VaultAuthMethod.Token when string.IsNullOrWhiteSpace(Token) && string.IsNullOrWhiteSpace(TokenFile):
                problems.Add("Token auth needs Token or TokenFile.");
                break;
            case VaultAuthMethod.AppRole when string.IsNullOrWhiteSpace(RoleId):
                problems.Add("AppRole auth needs RoleId.");
                break;
            case VaultAuthMethod.AppRole when string.IsNullOrWhiteSpace(SecretId) && string.IsNullOrWhiteSpace(SecretIdFile):
                problems.Add("AppRole auth needs SecretId or SecretIdFile.");
                break;
            case VaultAuthMethod.Kubernetes when string.IsNullOrWhiteSpace(KubernetesRole):
                problems.Add("Kubernetes auth needs KubernetesRole.");
                break;
            case VaultAuthMethod.Kubernetes when string.IsNullOrWhiteSpace(KubernetesTokenFile):
                problems.Add("Kubernetes auth needs KubernetesTokenFile.");
                break;
            default:
                break;
        }

        if (!Enum.IsDefined(AuthMethod))
        {
            problems.Add($"AuthMethod {AuthMethod} is not a known method.");
        }

        if (!Enum.IsDefined(RoleKind))
        {
            problems.Add($"RoleKind {RoleKind} is not a known kind.");
        }

        if (RefreshRatio is < 0.1 or > 0.95 || double.IsNaN(RefreshRatio))
        {
            problems.Add("RefreshRatio must be between 0.1 and 0.95.");
        }

        foreach (var (name, value) in new[]
        {
            (nameof(StaticRecheckInterval), StaticRecheckInterval),
            (nameof(RequestTimeout), RequestTimeout),
        })
        {
            if (value <= TimeSpan.Zero)
            {
                problems.Add($"{name} must be positive.");
            }
        }

        foreach (var (name, value) in new[]
        {
            (nameof(RotationGrace), RotationGrace),
            (nameof(FailureRetryDelay), FailureRetryDelay),
            (nameof(InvalidationGap), InvalidationGap),
            (nameof(RetiredPoolDrainTime), RetiredPoolDrainTime),
        })
        {
            if (value < TimeSpan.Zero)
            {
                problems.Add($"{name} must not be negative.");
            }
        }

        return problems;
    }
}
