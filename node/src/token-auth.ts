/**
 * Signs in with a vault token, given or read from a file.
 *
 * The provider looks the token up (`auth/token/lookup-self`) to learn its TTL and renews it when it is renewable; a
 * policy without `lookup-self` makes it use the token as it is.
 */
export interface TokenAuth {
  /** Names the auth method. */
  readonly method: 'token';
  /** The vault token. Give this or {@link TokenAuth.tokenFile}. */
  readonly token?: string;
  /** A file holding the token, read again at every sign-in, so a token a Vault Agent sink renews is used. */
  readonly tokenFile?: string;
}
