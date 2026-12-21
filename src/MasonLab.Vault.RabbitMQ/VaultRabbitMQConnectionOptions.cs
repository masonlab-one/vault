using RabbitMQ.Client;

namespace MasonLab.Vault.RabbitMQ;

/// <summary>How <see cref="VaultRabbitMQConnection"/> opens the connection of each vault user and retires a replaced one.</summary>
public sealed class VaultRabbitMQConnectionOptions
{
    /// <summary>
    /// How long a replaced user's connection is kept open after the new user's connection is up, so publishes, consumer
    /// handlers and acknowledgements already running on it can finish; it is then closed and its lease revoked. Keep it
    /// shorter than the time a re-issued lease has left (a third of the max TTL with the default refresh ratio): the
    /// vault deletes the user when its lease ends, and RabbitMQ then closes the connection at once. Default 30 seconds.
    /// </summary>
    public TimeSpan RetiredConnectionDrainTime { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Once the first connection is open, read the login again at each refresh time in the background: the lease is
    /// renewed while it can be, and a new user's connection is opened before the old lease ends, even when the
    /// application does not ask for the connection in between (a consumer-only service). Default true.
    /// </summary>
    public bool KeepLoginFresh { get; set; } = true;

    /// <summary>
    /// Further set-up of the connection factory (host, virtual host, TLS, heartbeats, recovery, client name). Runs once,
    /// when the holder is created. The user name and password come from the vault: the factory's own, and any
    /// credentials provider set here, are replaced.
    /// </summary>
    public Action<ConnectionFactory>? ConfigureFactory { get; set; }

    /// <summary>
    /// Runs on every connection the holder opens, the first and each one for a new user, before it is handed out and
    /// before the replaced one starts draining: declare topology and start consumers here, so they move to the new
    /// user's connection. A failure closes the new connection and is thrown to the caller that asked for it.
    /// </summary>
    public Func<IConnection, CancellationToken, Task>? ConnectionOpened { get; set; }

    /// <summary>Lists what is out of range; empty when the options are usable.</summary>
    /// <returns>One line per problem.</returns>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (RetiredConnectionDrainTime < TimeSpan.Zero)
        {
            problems.Add("RetiredConnectionDrainTime must not be negative.");
        }

        return problems;
    }
}
