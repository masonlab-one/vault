import type { Clock } from './clock.ts';
import type { VaultLogger } from './vault-logger.ts';

/** What a provider uses besides its options; every member has a default. */
export interface CredentialProviderServices {
  /** Sends the vault requests; the global `fetch` when not set (pass undici's to use a custom CA or proxy agent). */
  readonly fetch?: typeof fetch;
  /** The time source and timer; a `SystemClock` when not set. */
  readonly clock?: Clock;
  /** Where to log; nothing is logged when not set. */
  readonly logger?: VaultLogger;
}
