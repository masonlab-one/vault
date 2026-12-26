import type { Clock } from './clock.ts';
import { CredentialLifecycle } from './credential-lifecycle.ts';
import type { CredentialProviderServices } from './credential-provider-services.ts';
import type { DatabaseCredentials } from './database-credentials.ts';
import { resolveOptions } from './resolve-options.ts';
import type { ResolvedOptions } from './resolved-options.ts';
import { SystemClock } from './system-clock.ts';
import type { TimerHandle } from './timer-handle.ts';
import type { VaultCall } from './vault-call.ts';
import { VaultCredentialError } from './vault-credential-error.ts';
import type { VaultDatabaseOptions } from './vault-database-options.ts';
import { VaultHttp } from './vault-http.ts';
import type { VaultLogger } from './vault-logger.ts';

const maxWaits = 3;
const keeperPollMs = 1_000;
const silent: VaultLogger = {
  debug: () => undefined,
  info: () => undefined,
  warn: () => undefined,
  error: () => undefined,
};

/**
 * Reads a database login from the vault's database secrets engine (HashiCorp Vault or OpenBao) and keeps it fresh.
 *
 * - Static roles: the password is cached until a little after the vault's next rotation, and at most
 *   `staticRecheckIntervalMs`; it is read again in the background while the cached one is still served.
 * - Dynamic roles: the lease is renewed before it ends; when the role's max TTL caps it, a new user is issued while the
 *   old one still works, and the old lease is revoked after `retiredPoolDrainTimeMs`.
 * - Concurrent reads share one vault call. The vault token is renewed, or the provider signs in again, as needed.
 *
 * Use it with `withVaultCredentials` from `@masonlab/vault/pg` or `@masonlab/vault/mysql2`, or call
 * {@link VaultDatabaseCredentialProvider.get} yourself. Call {@link VaultDatabaseCredentialProvider.close} on
 * shutdown, after closing the pools that use it.
 */
export class VaultDatabaseCredentialProvider {
  /** The options with their defaults filled in. */
  readonly options: VaultDatabaseOptions;
  /** The provider's clock; the times of {@link DatabaseCredentials} are its values. */
  readonly clock: Clock;
  private readonly resolved: ResolvedOptions;
  private readonly logger: VaultLogger;
  private readonly http: VaultHttp;
  private readonly state: CredentialLifecycle;
  private refreshing: Promise<DatabaseCredentials> | undefined;
  private readonly background = new Set<Promise<unknown>>();
  private readonly retiring = new Map<number, { login: DatabaseCredentials; timer: TimerHandle }>();
  private nextKey = 0;
  private keeper: TimerHandle | undefined;
  private keeping = false;
  private closed = false;

  /**
   * Creates the provider; no vault call is made until the first read.
   *
   * @param options - Where the login comes from.
   * @param services - The fetch function, clock and logger; each has a default.
   * @throws TypeError when an option is missing or out of range.
   */
  constructor(options: VaultDatabaseOptions, services: CredentialProviderServices = {}) {
    this.resolved = resolveOptions(options);
    const { namespace, ...rest } = this.resolved;
    this.options = Object.freeze(namespace === undefined ? rest : { ...rest, namespace });
    this.clock = services.clock ?? new SystemClock();
    this.logger = services.logger ?? silent;
    this.http = new VaultHttp(this.resolved, services.fetch ?? globalThis.fetch.bind(globalThis));
    this.state = new CredentialLifecycle(this.resolved, this.logger);
  }

  /** The login last read, or undefined before the first read. Makes no vault call. */
  get current(): DatabaseCredentials | undefined {
    return this.state.current;
  }

  /**
   * When the provider started serving the held login past its planned end because the vault could not be reached
   * (`serveHeldLoginWhileVaultUnavailable`), in the clock's milliseconds; undefined while the vault serves logins. A
   * health check can report degraded while it is set.
   */
  get vaultUnavailableSince(): number | undefined {
    return this.state.unavailableSince;
  }

  /** The number of replaced logins whose lease waits for its drain time to end. */
  get pendingRetirements(): number {
    return this.retiring.size;
  }

  /**
   * The login to use now; waits only when there is none or it has expired (and is not being served through a vault
   * outage).
   *
   * @returns The login.
   * @throws {@link VaultCredentialError} when the vault could not give a login and no valid one is held.
   * @throws Error when the provider is closed.
   */
  async get(): Promise<DatabaseCredentials> {
    const login = await this.read(false);
    this.startKeeper();
    return login;
  }

  /**
   * The database rejected `rejected`: the next read goes to the vault (a dynamic role issues a new login).
   *
   * @param rejected - The login the database refused.
   * @returns True when reading again is worth a retry; false, changing nothing, when the held login was itself read
   * after a rejection less than `invalidationGapMs` ago.
   */
  invalidate(rejected: DatabaseCredentials): boolean {
    return this.state.invalidate(rejected, this.clock.now());
  }

  /**
   * Stops background work and revokes the leases of replaced logins and, for a dynamic role, of the current login.
   * Close the pools that use the provider first. Revocation needs `revokeRetiredLeases`; a failure is logged.
   */
  async close(): Promise<void> {
    if (this.closed) return;
    this.closed = true;
    this.keeper?.cancel();
    const retiring = [...this.retiring.values()];
    this.retiring.clear();
    await Promise.allSettled([...this.background]);
    for (const { login, timer } of retiring) {
      timer.cancel();
      await this.revoke(login);
    }
    const current = this.state.current;
    if (current?.kind === 'dynamic' && this.resolved.revokeRetiredLeases) await this.revoke(current);
  }

  /** Closes the provider; for `await using`. */
  async [Symbol.asyncDispose](): Promise<void> {
    await this.close();
  }

  private async read(eager: boolean): Promise<DatabaseCredentials> {
    let result: DatabaseCredentials | undefined;
    for (let attempt = 0; attempt < maxWaits; attempt++) {
      if (this.closed) throw new Error('The vault database credential provider is closed.');
      const held = this.state.current;
      const action = this.state.decide(this.clock.now(), this.refreshing !== undefined);
      if (held !== undefined && (action === 'serve' || (action === 'serve-and-refresh' && !eager))) {
        if (action === 'serve-and-refresh') void this.spawn(held);
        return held;
      }
      result = await (this.refreshing ?? this.spawn(held));
      if (eager) return result;
    }
    if (result === undefined) throw new Error('unreachable');
    return result;
  }

  private spawn(held: DatabaseCredentials | undefined): Promise<DatabaseCredentials> {
    const task = this.refresh(held);
    this.refreshing = task;
    this.track(task);
    return task;
  }

  private track(task: Promise<unknown>): void {
    const settled = task.then(
      () => undefined,
      () => undefined, // A background refresh nobody awaits must not become an unhandled rejection.
    );
    this.background.add(settled);
    void settled.finally(() => this.background.delete(settled));
  }

  private async refresh(held: DatabaseCredentials | undefined): Promise<DatabaseCredentials> {
    const forced = this.state.reissue;
    let fresh: DatabaseCredentials;
    try {
      fresh = await this.state.fetch(held, forced, this.clock, (call) => this.http.send(call));
    } catch (error) {
      this.refreshing = undefined;
      if (error instanceof VaultCredentialError) return this.state.failed(held, error, this.clock.now(), forced);
      throw error;
    }
    this.state.succeeded(held, fresh, forced, this.clock.now());
    this.refreshing = undefined;
    const retired = this.state.retiredBy(held, fresh);
    if (retired !== undefined) this.retire(retired, fresh);
    return fresh;
  }

  private retire(login: DatabaseCredentials, replacement: DatabaseCredentials): void {
    const drain = this.resolved.retiredPoolDrainTimeMs;
    this.logger.info(
      `Switched to the database login ${replacement.username}; connections of ${login.username} are drained for ` +
        `${(drain / 1000).toFixed(0)} s and its lease then revoked`,
    );
    if (this.closed) return;
    const key = this.nextKey++;
    const timer = this.clock.setTimer(drain, () => {
      const entry = this.retiring.get(key);
      this.retiring.delete(key);
      if (entry !== undefined && !this.closed) this.track(this.revoke(entry.login));
    });
    this.retiring.set(key, { login, timer });
  }

  private async revoke(login: DatabaseCredentials): Promise<void> {
    const call: VaultCall | undefined = this.state.revokeCall(login);
    if (call === undefined) return;
    try {
      await this.http.send(call);
    } catch (error) {
      this.logger.warn(
        `Revoking the lease of the retired database login ${login.username} failed: ${(error as Error).message}`,
      );
      return;
    }
    this.logger.debug(`Revoked the lease of the retired database login ${login.username}`);
  }

  private startKeeper(): void {
    if (!this.resolved.keepLoginFresh || this.keeping || this.closed) return;
    this.keeping = true;
    this.scheduleKeeper();
  }

  private scheduleKeeper(): void {
    if (this.closed) return;
    const held = this.state.current;
    const now = this.clock.now();
    let delay = held === undefined ? keeperPollMs : Math.max(held.refreshAt - now, keeperPollMs);
    if (held !== undefined && now < this.state.retryNotBefore) {
      delay = Math.max(this.state.retryNotBefore - now, keeperPollMs);
    }
    this.keeper = this.clock.setTimer(delay, () => {
      if (!this.closed) this.track(this.keepFresh());
    });
  }

  private async keepFresh(): Promise<void> {
    const held = this.state.current;
    const due = held === undefined || this.clock.now() >= held.refreshAt;
    try {
      await this.read(due);
    } catch (error) {
      this.logger.debug(`Keeping the database login fresh failed: ${(error as Error).message}`);
    }
    this.scheduleKeeper();
  }
}
