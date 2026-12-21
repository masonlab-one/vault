using MongoDB.Driver;

namespace MasonLab.Vault.Database.MongoDB;

/// <summary>How <see cref="VaultMongoClient"/> builds the MongoDB client of each login and retires a replaced one.</summary>
public sealed class VaultMongoClientOptions
{
    /// <summary>The auth source used when neither the options nor the connection string names one: <c>admin</c>.</summary>
    public const string DefaultAuthSource = "admin";

    /// <summary>
    /// The database the vault's users are created in, which MongoDB checks the password against (the <c>db</c> of the
    /// role's <c>creation_statements</c>). Null uses the connection string's <c>authSource</c>, else <c>admin</c>; the
    /// database named in the connection string's path is not used for this.
    /// </summary>
    public string? AuthSource { get; set; }

    /// <summary>
    /// How long a replaced login's <see cref="MongoClient"/> is kept before it is disposed, so operations, cursors and
    /// sessions already running on it can finish; a dynamic login's lease is revoked after it. Default two minutes.
    /// </summary>
    public TimeSpan RetiredClientDrainTime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Reads the login again in the background at each refresh time (a <see cref="Infrastructure.VaultLeaseKeeper"/>
    /// started at the holder's first use and stopped when it is disposed), so a dynamic lease is renewed, or the next
    /// login issued and its client built, while the application is idle. Without it the login is read only when an
    /// operation asks for a client: after an idle spell longer than a dynamic role's maximum TTL the first operation can
    /// be rejected once (the vault dropped the user) and retried. Default false.
    /// </summary>
    public bool KeepLoginFresh { get; set; }

    /// <summary>
    /// Further set-up of the client settings (server API, TLS, logging, cluster events). Runs once, on a copy, when the
    /// holder is created; every login's client is built from the result, with the vault's credential replacing any set
    /// here.
    /// </summary>
    public Action<MongoClientSettings>? ConfigureSettings { get; set; }

    /// <summary>Lists what is out of range; empty when the options are usable.</summary>
    /// <returns>One line per problem.</returns>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (AuthSource is not null && string.IsNullOrWhiteSpace(AuthSource))
        {
            problems.Add("AuthSource must name a database, or be null for the default.");
        }

        if (RetiredClientDrainTime < TimeSpan.Zero)
        {
            problems.Add("RetiredClientDrainTime must not be negative.");
        }

        return problems;
    }
}
