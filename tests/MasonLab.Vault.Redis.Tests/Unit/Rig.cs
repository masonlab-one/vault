using MasonLab.Vault.Redis;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis.Tests.Unit;

/// <summary>
/// A holder over a fake vault, a fake clock and fake multiplexers: the multiplexer the holder keeps, the short-lived
/// ones its login checks open, and the users its open connections were signed in again as.
/// </summary>
public sealed class Rig : IAsyncDisposable
{
    public const string Address = "redis.test:6379,user=someone,password=not-from-the-vault";

    private readonly List<FakeMultiplexer> opened = [];
    private readonly List<FakeMultiplexer> probes = [];
    private readonly List<string> reauthenticated = [];

    public Rig(Harness harness, VaultRedisConnectionOptions? options, Func<string?, string?, bool>? refuse = null, ConfigurationOptions? configuration = null)
    {
        Harness = harness;
        Holder = configuration is null
            ? VaultRedisConnection.Create(Address, harness.Provider, options, null)
            : VaultRedisConnection.Create(configuration, harness.Provider, options, null);
        Refuse = refuse;
        Holder.Connect = (config, _) =>
        {
            if (Refuse?.Invoke(config.User, config.Password) == true)
            {
                throw new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, CommandFlags.None, "It was not possible to connect to the redis server(s). There was an authentication failure: WRONGPASS");
            }

            var fake = FakeMultiplexer.Open(config);
            fake.Connected = !StartDisconnected;
            lock (opened)
            {
                (ReferenceEquals(config, Holder.Configuration) ? opened : probes).Add(fake);
            }

            return Task.FromResult(fake.Multiplexer);
        };
        Holder.Reauthenticate = _ =>
        {
            lock (reauthenticated)
            {
                reauthenticated.Add(Holder.Configuration.User!);
            }

            return Task.FromResult(2);
        };
    }

    public Harness Harness { get; }

    public VaultRedisConnection Holder { get; }

    /// <summary>Which user name and password Redis rejects; null accepts every login.</summary>
    public Func<string?, string?, bool>? Refuse { get; set; }

    /// <summary>Open the holder's multiplexers disconnected, as with abortConnect=false and Redis unreachable.</summary>
    public bool StartDisconnected { get; set; }

    public IReadOnlyList<FakeMultiplexer> Opened => Snapshot(opened);

    public IReadOnlyList<FakeMultiplexer> Probes => Snapshot(probes);

    public IReadOnlyList<string> Reauthenticated
    {
        get
        {
            lock (reauthenticated)
            {
                return [.. reauthenticated];
            }
        }
    }

    public ValueTask DisposeAsync() => Holder.DisposeAsync();

    private IReadOnlyList<FakeMultiplexer> Snapshot(List<FakeMultiplexer> list)
    {
        lock (opened)
        {
            return [.. list];
        }
    }
}
