/** How a pool hook treats connect errors. */
export interface VaultPoolSettings {
  /**
   * Recognises a rejected login, after which the login is read again and the connect retried once;
   * `isAuthenticationFailure` when not set.
   */
  readonly isAuthenticationFailure?: (error: unknown) => boolean;
}
