"""The error raised when the vault cannot give a database login."""


class VaultCredentialError(Exception):
    """Reading, renewing or revoking a database login, or signing in to the vault, failed.

    The message names the step and the HTTP status, never a token, secret ID or password.
    """

    def __init__(self, message: str, status_code: int | None = None) -> None:
        """Creates the error.

        Args:
            message: What failed, without secrets.
            status_code: The vault's HTTP status, or None when the vault was not reached.
        """
        super().__init__(message)
        self.status_code = status_code
        """The vault's HTTP status, or None when the vault was not reached or answered with an unusable body."""
