namespace MasonLab.Vault.Database.Domain;

/// <summary>
/// The vault did not serve a database login: it refused the sign-in or the read, could not be reached, or answered with
/// something that is not a login. Messages never hold a token, secret ID or password.
/// </summary>
public sealed class VaultCredentialException : Exception
{
    /// <summary>Creates the exception.</summary>
    public VaultCredentialException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What failed.</param>
    public VaultCredentialException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    /// <param name="message">What failed.</param>
    /// <param name="innerException">The cause.</param>
    public VaultCredentialException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception with the HTTP status the vault answered.</summary>
    /// <param name="message">What failed.</param>
    /// <param name="statusCode">The vault's HTTP status code.</param>
    public VaultCredentialException(string message, int statusCode)
        : base(message) => StatusCode = statusCode;

    /// <summary>The vault's HTTP status code, when it answered.</summary>
    public int? StatusCode { get; }
}
