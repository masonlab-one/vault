using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace MasonLab.Vault.Database.Testing;

/// <summary>A provider over <see cref="FakeVault"/> and a fake clock.</summary>
public sealed class Harness : IDisposable
{
    public const string StaticPath = "/v1/database/static-creds/app";
    public const string DynamicPath = "/v1/database/creds/app";

    public Harness(Action<VaultDatabaseOptions>? configure = null)
    {
        Options = new VaultDatabaseOptions
        {
            Address = new Uri("http://vault.test:8200"),
            Role = "app",
            Token = "root-token",
        };
        configure?.Invoke(Options);
        Vault.On("GET /v1/auth/token/lookup-self", """{"data":{"ttl":0,"renewable":false}}""");
        Client = new HttpClient(Vault);
        Provider = new VaultDatabaseCredentialProvider(Options, Client, Clock, new CapturingLogger<VaultDatabaseCredentialProvider>(Logs));
    }

    public FakeVault Vault { get; } = new();

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    public VaultDatabaseOptions Options { get; }

    public HttpClient Client { get; }

    public VaultDatabaseCredentialProvider Provider { get; }

    public List<(LogLevel Level, string Message)> Logs { get; } = [];

    /// <summary>Waits for a background refresh to land.</summary>
    public async Task<DatabaseCredentials> SettleAsync(Func<DatabaseCredentials?, bool> until)
    {
        for (var i = 0; i < 200; i++)
        {
            if (until(Provider.Current))
            {
                return Provider.Current!;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The background refresh did not land.");
    }

    public void Dispose()
    {
        Provider.Dispose();
        Client.Dispose();
    }

    private sealed class CapturingLogger<T>(List<(LogLevel, string)> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (logs)
            {
                logs.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
