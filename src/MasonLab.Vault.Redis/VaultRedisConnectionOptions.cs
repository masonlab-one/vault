using StackExchange.Redis;

namespace MasonLab.Vault.Redis;

/// <summary>How <see cref="VaultRedisConnection"/> follows the vault's login and retires a replaced one.</summary>
public sealed class VaultRedisConnectionOptions
{
    /// <summary>
    /// Dynamic roles: how long a replaced user's lease is kept after the connections were re-authenticated as the new
    /// user, so a connection that could not be re-authenticated in place can finish what it is doing; the lease is then
    /// revoked, and Redis closes the connections still signed in as that user (they reconnect as the new one). Keep it
    /// shorter than the time a re-issued lease has left (a third of the max TTL with the default refresh ratio). Default
    /// 30 seconds.
    /// </summary>
    public TimeSpan RetiredLoginDrainTime { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Once connected, read the login again at each refresh time in the background: a dynamic lease is renewed while it
    /// can be, a new user is signed in before the old lease ends, and a rotated static password is in place before the
    /// next reconnect needs it, even when the application does not ask for the multiplexer in between. Default true.
    /// </summary>
    public bool KeepLoginFresh { get; set; } = true;

    /// <summary>
    /// How long after the multiplexer reports a failed connection it must still be disconnected before the login is
    /// checked: a second, short-lived connection signs in with it, and when Redis rejects it (<c>WRONGPASS</c>, the
    /// password was rotated or the user deleted) the login is read from the vault again and written into the
    /// multiplexer, whose own reconnect then signs in with it. The check repeats, at doubling intervals up to a minute,
    /// while the multiplexer stays disconnected. Default 2 seconds.
    /// </summary>
    public TimeSpan RejectedLoginCheckDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Further set-up of the StackExchange.Redis configuration (TLS, timeouts, client name, retry policy, logging). Runs
    /// once, on the holder's own copy, when the holder is created. The user name and password come from the vault: any
    /// set here are replaced.
    /// </summary>
    public Action<ConfigurationOptions>? ConfigureOptions { get; set; }

    /// <summary>Lists what is out of range; empty when the options are usable.</summary>
    /// <returns>One line per problem.</returns>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (RetiredLoginDrainTime < TimeSpan.Zero)
        {
            problems.Add("RetiredLoginDrainTime must not be negative.");
        }

        if (RejectedLoginCheckDelay <= TimeSpan.Zero)
        {
            problems.Add("RejectedLoginCheckDelay must be positive.");
        }

        return problems;
    }
}
