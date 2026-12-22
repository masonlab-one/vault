/** The vault could not give a database login: unreachable, refused the request, or answered without a login. */
export class VaultCredentialError extends Error {
  /** The HTTP status of a refused request; undefined when no answer came. */
  readonly statusCode: number | undefined;

  /**
   * Creates the error.
   *
   * @param message - What failed; never holds a password, token or secret ID.
   * @param statusCode - The HTTP status of a refused request.
   */
  constructor(message: string, statusCode?: number) {
    super(message);
    this.name = 'VaultCredentialError';
    this.statusCode = statusCode;
  }
}
