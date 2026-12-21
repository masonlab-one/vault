using System.Net;
using System.Reflection;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis.Tests.Unit;

/// <summary>
/// An <see cref="IConnectionMultiplexer"/> with no Redis behind it, built as a <see cref="DispatchProxy"/>: it keeps the
/// configuration it was opened with (as StackExchange.Redis does, so a later handshake reads the login of the moment),
/// reports <see cref="Connected"/> as set by the test, raises its connection-failed event on demand, and closes and
/// disposes. Everything else returns a default.
/// </summary>
public class FakeMultiplexer : DispatchProxy
{
    private readonly List<EventHandler<ConnectionFailedEventArgs>> failed = [];

    public ConfigurationOptions Configuration { get; private set; } = null!;

    /// <summary>The user name of the handshake that opened it.</summary>
    public string OpenedAs { get; private set; } = string.Empty;

    public bool Connected { get; set; } = true;

    public bool Closed { get; private set; }

    public bool Disposed { get; private set; }

    public IConnectionMultiplexer Multiplexer => (IConnectionMultiplexer)(object)this;

    public static FakeMultiplexer Open(ConfigurationOptions configuration)
    {
        var fake = (FakeMultiplexer)(object)Create<IConnectionMultiplexer, FakeMultiplexer>();
        fake.Configuration = configuration;
        fake.OpenedAs = configuration.User ?? string.Empty;
        return fake;
    }

    /// <summary>Drops the connection, as Redis does when the user is deleted or the network fails.</summary>
    public void Fail(ConnectionFailureType type = ConnectionFailureType.SocketClosed)
    {
        Connected = false;
        var args = new ConnectionFailedEventArgs(this, new DnsEndPoint("redis.test", 6379), ConnectionType.Interactive, type, new RedisConnectionException(type, CommandFlags.None, type.ToString()), "fake");
        foreach (var handler in failed.ToList())
        {
            handler(this, args);
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        switch (targetMethod.Name)
        {
            case "get_IsConnected":
                return Connected && !Closed;
            case "CloseAsync":
                Closed = true;
                return Task.CompletedTask;
            case "Close":
                Closed = true;
                return null;
            case "DisposeAsync":
                Closed = true;
                Disposed = true;
                return ValueTask.CompletedTask;
            case "Dispose":
                Closed = true;
                Disposed = true;
                return null;
            case "add_ConnectionFailed":
                failed.Add((EventHandler<ConnectionFailedEventArgs>)args![0]!);
                return null;
            case "remove_ConnectionFailed":
                failed.Remove((EventHandler<ConnectionFailedEventArgs>)args![0]!);
                return null;
            default:
                if (targetMethod.ReturnType == typeof(Task))
                {
                    return Task.CompletedTask;
                }

                return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
        }
    }
}
