using System.Reflection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MasonLab.Vault.RabbitMQ.Tests.Unit;

/// <summary>
/// An <see cref="IConnection"/> with no broker behind it, built as a <see cref="DispatchProxy"/>: it records the user its
/// handshake signed in with, closes and disposes, and raises its shutdown and recovery-error events on demand.
/// Everything else returns a default.
/// </summary>
public class FakeConnection : DispatchProxy
{
    private readonly List<AsyncEventHandler<ShutdownEventArgs>> shutdown = [];
    private readonly List<AsyncEventHandler<ConnectionRecoveryErrorEventArgs>> recoveryErrors = [];

    public string User { get; private set; } = string.Empty;

    public bool Closed { get; private set; }

    public bool Disposed { get; private set; }

    public IConnection Connection => (IConnection)(object)this;

    /// <summary>Signs in through the factory's credentials provider, as a handshake would, and returns the connection.</summary>
    public static async Task<FakeConnection> OpenAsync(ConnectionFactory factory, CancellationToken cancellationToken)
    {
        var credentials = await factory.CredentialsProvider!.GetCredentialsAsync(cancellationToken);
        var fake = (FakeConnection)(object)Create<IConnection, FakeConnection>();
        fake.User = credentials.UserName;
        return fake;
    }

    public async Task RaiseShutdownAsync(ShutdownEventArgs args)
    {
        Closed = true;
        foreach (var handler in shutdown.ToList())
        {
            await handler(this, args);
        }
    }

    public async Task RaiseRecoveryErrorAsync(Exception exception)
    {
        foreach (var handler in recoveryErrors.ToList())
        {
            await handler(this, new ConnectionRecoveryErrorEventArgs(exception));
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        switch (targetMethod.Name)
        {
            case "get_IsOpen":
                return !Closed;
            case "CloseAsync":
                Closed = true;
                return Task.CompletedTask;
            case "DisposeAsync":
                Closed = true;
                Disposed = true;
                return ValueTask.CompletedTask;
            case "Dispose":
                Closed = true;
                Disposed = true;
                return null;
            case "add_ConnectionShutdownAsync":
                shutdown.Add((AsyncEventHandler<ShutdownEventArgs>)args![0]!);
                return null;
            case "add_ConnectionRecoveryErrorAsync":
                recoveryErrors.Add((AsyncEventHandler<ConnectionRecoveryErrorEventArgs>)args![0]!);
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
