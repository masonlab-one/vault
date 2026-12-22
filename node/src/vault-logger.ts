/**
 * Where a provider writes what it does. `console` fits, and so do pino and winston loggers. Messages never hold a
 * password, token or secret ID.
 */
export interface VaultLogger {
  /** Routine detail: sign-ins, renewals, reads. */
  debug(message: string): void;
  /** A new login, a rotated password, a rejected login. */
  info(message: string): void;
  /** A failed refresh while the last login still works, a failed revocation. */
  warn(message: string): void;
  /** A failed read with no valid login left. */
  error(message: string): void;
}
