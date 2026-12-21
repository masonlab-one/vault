using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using RabbitMQ.Client;

namespace MasonLab.Vault.RabbitMQ;

/// <summary>
/// The credentials provider of one holder connection: its first handshake uses the login the holder opened it for, and
/// every later handshake (automatic recovery) the vault's login of the moment. <see cref="Login"/> is the login the
/// connection last signed in with, so the holder knows which user a recovered connection runs as.
/// </summary>
internal sealed class PinnedCredentials(VaultDatabaseCredentialProvider provider, DatabaseCredentials first, string name) : ICredentialsProvider
{
    private readonly Lock gate = new();
    private DatabaseCredentials login = first;
    private bool handedOut;

    public string Name { get; } = name;

    /// <summary>The login of the connection's last handshake.</summary>
    public DatabaseCredentials Login
    {
        get
        {
            lock (gate)
            {
                return login;
            }
        }
    }

    public async Task<Credentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
    {
        DatabaseCredentials next;
        bool initial;
        lock (gate)
        {
            initial = !handedOut;
            handedOut = true;
            next = login;
        }

        if (!initial)
        {
            next = await provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                login = next;
            }
        }

        return VaultRabbitMQCredentialsProvider.ToCredentials(Name, next, provider.TimeProvider);
    }
}
