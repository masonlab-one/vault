import { readFile } from 'node:fs/promises';
import type { Clock } from './clock.ts';
import type { DatabaseCredentials } from './database-credentials.ts';
import { makeCredentials } from './make-credentials.ts';
import type { ResolvedOptions } from './resolved-options.ts';
import type { VaultCall } from './vault-call.ts';
import { VaultCredentialError } from './vault-credential-error.ts';
import type { VaultLogger } from './vault-logger.ts';
import { VaultUnreachableError } from './vault-unreachable-error.ts';

type Answer = Record<string, unknown>;
type Send = (call: VaultCall) => Promise<Answer>;

interface VaultToken {
  readonly value: string;
  readonly renewable: boolean;
  readonly expiresAt: number | undefined;
  readonly refreshAt: number | undefined;
}

const defaultKubernetesTokenFile = '/var/run/secrets/kubernetes.io/serviceaccount/token';

const segments = (path: string): string =>
  path
    .split('/')
    .filter((part) => part.trim() !== '')
    .map(encodeURIComponent)
    .join('/');

const section = (answer: Answer, name: string): Answer => {
  const value = answer[name];
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Answer) : {};
};

const numberOf = (value: unknown): number => (typeof value === 'number' && Number.isFinite(value) ? value : 0);

/** A positive number of seconds as milliseconds, or undefined. */
const secondsToMs = (value: unknown): number | undefined => {
  const seconds = numberOf(value);
  return seconds > 0 ? seconds * 1000 : undefined;
};

const seconds = (ms: number): string => (ms / 1000).toFixed(0);

/** The vault did not answer, or answered that it cannot serve now (5xx); a refusal (4xx) is not an outage. */
const isUnavailable = (error: VaultCredentialError): boolean =>
  error instanceof VaultUnreachableError || (error.statusCode !== undefined && error.statusCode >= 500);

async function readSecretFile(path: string | undefined, what: string): Promise<string> {
  if (path === undefined) throw new VaultCredentialError(`No ${what} is set.`);
  let value: string;
  try {
    value = (await readFile(path, 'utf8')).trim();
  } catch (error) {
    const code = (error as { code?: unknown }).code;
    throw new VaultCredentialError(
      `The ${what} ${path} cannot be read (${typeof code === 'string' ? code : 'error'}).`,
    );
  }
  if (!value) throw new VaultCredentialError(`The ${what} ${path} is empty.`);
  return value;
}

/**
 * Holds the current login and decides when to read, renew or re-issue it. The provider runs one refresh at a time.
 * Internal.
 */
export class CredentialLifecycle {
  current: DatabaseCredentials | undefined;
  reissue = false;
  fromRejection = false;
  retryNotBefore = Number.NEGATIVE_INFINITY;
  /** When the held login started being served past its end because the vault could not be reached. */
  unavailableSince: number | undefined;
  private token: VaultToken | undefined;
  private issuingToken: string | undefined;

  constructor(
    readonly options: ResolvedOptions,
    private readonly logger: VaultLogger,
  ) {}

  /** What a read at `now` does: serve the held login, serve it and refresh in the background, or wait. */
  decide(now: number, refreshing: boolean): 'serve' | 'serve-and-refresh' | 'wait' {
    const held = this.current;
    if (held !== undefined && (now < held.expiresAt || (this.unavailableSince !== undefined && !this.reissue))) {
      return now >= held.refreshAt && !refreshing && now >= this.retryNotBefore ? 'serve-and-refresh' : 'serve';
    }
    return 'wait';
  }

  /** The database rejected `rejected`: the next read goes to the vault. True when a retry is worth it. */
  invalidate(rejected: DatabaseCredentials, now: number): boolean {
    const held = this.current;
    if (held === undefined) return false;
    if (held.username !== rejected.username || held.password !== rejected.password) return true;
    if (this.reissue) return true;
    if (this.fromRejection && now - held.issuedAt < this.options.invalidationGapMs) return false;
    this.reissue = true;
    this.current = makeCredentials({ ...held, password: held.password, refreshAt: now, expiresAt: now });
    this.logger.info(
      `The database rejected the password of the database login ${held.username}; reading the login from the vault again`,
    );
    return true;
  }

  /** Stores a login a refresh read; a rejection seen while a plain refresh ran keeps the next read forced. */
  succeeded(held: DatabaseCredentials | undefined, fresh: DatabaseCredentials, forced: boolean, now: number): void {
    this.retryNotBefore = Number.NEGATIVE_INFINITY;
    if (this.unavailableSince !== undefined) {
      this.logger.info(
        `The vault answered again after ${seconds(now - this.unavailableSince)} s; the database login ` +
          `${fresh.username} replaces the one held during the outage`,
      );
      this.unavailableSince = undefined;
    }
    if (this.reissue && !forced) {
      this.current = makeCredentials({ ...fresh, password: fresh.password, refreshAt: now, expiresAt: now });
      return;
    }
    this.current = fresh;
    this.reissue = false;
    this.fromRejection = forced;
    if (held?.username === fresh.username && held.password !== fresh.password) {
      this.logger.info(`The vault rotated the password of the database login ${fresh.username}`);
    }
    this.logger.debug(
      `Read the ${fresh.kind} database login ${fresh.username} (refresh in ${seconds(fresh.refreshAt - now)} s, ` +
        `expires in ${seconds(fresh.expiresAt - now)} s)`,
    );
  }

  /**
   * A refresh failed: keeps `held` while it is valid, or past its end through a vault outage when
   * `serveHeldLoginWhileVaultUnavailable` is set; otherwise throws `error`.
   */
  failed(
    held: DatabaseCredentials | undefined,
    error: VaultCredentialError,
    now: number,
    forced: boolean,
  ): DatabaseCredentials {
    this.retryNotBefore = now + this.options.failureRetryDelayMs;
    if (held !== undefined && now < held.expiresAt) {
      this.logger.warn(
        `Refreshing the database login ${held.username} failed, keeping it for ${seconds(held.expiresAt - now)} s: ` +
          error.message,
      );
      return held;
    }
    const since = this.unavailableSince;
    if (held !== undefined && !forced && this.options.serveHeldLoginWhileVaultUnavailable && isUnavailable(error)) {
      if (since === undefined) {
        this.unavailableSince = now;
        this.logger.warn(
          `The vault cannot be reached; serving the database login ${held.username} past its planned end until the ` +
            `vault answers or the database rejects it: ${error.message}`,
        );
      } else {
        this.logger.debug(
          `The vault still cannot be reached after ${seconds(now - since)} s; still serving the database login ` +
            `${held.username}: ${error.message}`,
        );
      }
      return held;
    }
    if (since !== undefined) {
      this.unavailableSince = undefined;
      this.logger.warn(`Stopped serving the held database login: ${error.message}`);
    }
    this.logger.error(`Reading the database login from the vault failed: ${error.message}`);
    throw error;
  }

  /** The login `fresh` replaces whose lease is revoked after the drain time, if any. */
  retiredBy(held: DatabaseCredentials | undefined, fresh: DatabaseCredentials): DatabaseCredentials | undefined {
    if (held?.leaseId === undefined || held.username === fresh.username) return undefined;
    return this.options.revokeRetiredLeases ? held : undefined;
  }

  /** The call that revokes `login`'s lease, or undefined when it has none or no token is held. */
  revokeCall(login: DatabaseCredentials): VaultCall | undefined {
    if (login.leaseId === undefined || this.token === undefined) return undefined;
    return {
      method: 'PUT',
      path: 'sys/leases/revoke',
      token: this.token.value,
      body: { lease_id: login.leaseId },
      step: 'lease revocation',
    };
  }

  /** The vault calls of one refresh: sign in if needed, renew the lease, or read a login. */
  async fetch(
    held: DatabaseCredentials | undefined,
    forced: boolean,
    clock: Clock,
    send: Send,
  ): Promise<DatabaseCredentials> {
    const options = this.options;
    let signedIn = await this.ensureToken(clock, false, send);
    if (
      options.roleKind === 'dynamic' &&
      !forced &&
      held?.leaseId !== undefined &&
      held.renewable &&
      clock.now() < held.expiresAt &&
      this.issuingToken === signedIn.value
    ) {
      const renewed = await this.tryRenew(signedIn, held, held.leaseId, clock, send);
      if (renewed !== undefined) return renewed;
    }

    let answer: Answer;
    try {
      answer = await send(this.readCall(signedIn));
    } catch (error) {
      if (!(error instanceof VaultCredentialError) || error.statusCode !== 403) throw error;
      // A revoked or expired token: sign in again once.
      this.logger.debug('The vault refused the cached token; signing in again');
      signedIn = await this.ensureToken(clock, true, send);
      answer = await send(this.readCall(signedIn));
    }

    const isStatic = options.roleKind === 'static';
    const data = section(answer, 'data');
    const username = data['username'];
    const password = data['password'];
    if (typeof username !== 'string' || !username || typeof password !== 'string' || !password) {
      throw new VaultCredentialError(`The vault holds no database login at ${this.credsPath()}.`);
    }
    const durationMs = (isStatic ? numberOf(data['ttl']) : numberOf(answer['lease_duration'])) * 1000;
    const leaseId = typeof answer['lease_id'] === 'string' && answer['lease_id'] ? answer['lease_id'] : undefined;
    const fresh = this.time(
      username,
      password,
      leaseId,
      answer['renewable'] === true,
      durationMs,
      signedIn,
      clock.now(),
    );
    if (!isStatic) {
      this.issuingToken = signedIn.value;
      this.logger.info(
        `The vault issued the database login ${fresh.username} (lease ${seconds(fresh.leaseDurationMs)} s, ` +
          `refresh in ${seconds(fresh.refreshAt - fresh.issuedAt)} s)`,
      );
    }
    return fresh;
  }

  private credsPath(): string {
    const kind = this.options.roleKind === 'static' ? 'static-creds' : 'creds';
    return `${segments(this.options.mount)}/${kind}/${encodeURIComponent(this.options.role)}`;
  }

  private readCall(token: VaultToken): VaultCall {
    return {
      method: 'GET',
      path: this.credsPath(),
      token: token.value,
      body: undefined,
      step: 'database credentials read',
    };
  }

  private async tryRenew(
    signedIn: VaultToken,
    held: DatabaseCredentials,
    leaseId: string,
    clock: Clock,
    send: Send,
  ): Promise<DatabaseCredentials | undefined> {
    let answer: Answer;
    try {
      answer = await send({
        method: 'PUT',
        path: 'sys/leases/renew',
        token: signedIn.value,
        body: { lease_id: leaseId, increment: Math.trunc(held.leaseDurationMs / 1000) },
        step: 'lease renewal',
      });
    } catch (error) {
      if (!(error instanceof VaultCredentialError)) throw error;
      this.logger.debug(`Renewing the lease of ${held.username} failed, issuing a new login: ${error.message}`);
      return undefined;
    }
    const grantedMs = numberOf(answer['lease_duration']) * 1000;
    if (grantedMs < held.leaseDurationMs) {
      // The role's max TTL caps the lease: issue the next login while this one still works.
      this.logger.info(
        `The lease of the database login ${held.username} reached its maximum TTL (${seconds(grantedMs)} s granted); ` +
          'issuing a new login',
      );
      return undefined;
    }
    this.logger.debug(`Renewed the lease of the database login ${held.username} for ${seconds(grantedMs)} s`);
    return this.time(held.username, held.password, leaseId, held.renewable, grantedMs, signedIn, clock.now());
  }

  private time(
    username: string,
    password: string,
    leaseId: string | undefined,
    renewable: boolean,
    durationMs: number,
    signedIn: VaultToken,
    now: number,
  ): DatabaseCredentials {
    const options = this.options;
    if (options.roleKind === 'static') {
      // The password stays valid until the vault's next rotation; re-read a little after it, and at least every
      // recheck interval so a rotation made by hand is seen.
      const rotation = now + Math.max(durationMs, 0) + options.rotationGraceMs;
      const recheck = now + options.staticRecheckIntervalMs;
      return makeCredentials({
        kind: 'static',
        username,
        password,
        leaseId: undefined,
        renewable: false,
        leaseDurationMs: durationMs,
        issuedAt: now,
        refreshAt: Math.min(rotation, recheck),
        expiresAt: rotation,
      });
    }
    // A lease dies with the token that created it, so the token's expiry bounds it too.
    let end = now + durationMs;
    if (signedIn.expiresAt !== undefined && signedIn.expiresAt < end) end = signedIn.expiresAt;
    return makeCredentials({
      kind: 'dynamic',
      username,
      password,
      leaseId,
      renewable,
      leaseDurationMs: durationMs,
      issuedAt: now,
      refreshAt: now + (end - now) * options.refreshRatio,
      expiresAt: end,
    });
  }

  private async ensureToken(clock: Clock, force: boolean, send: Send): Promise<VaultToken> {
    const held = this.token;
    let now = clock.now();
    if (!force && held !== undefined && (held.refreshAt === undefined || now < held.refreshAt)) return held;
    if (!force && held?.renewable === true && held.expiresAt !== undefined && now < held.expiresAt) {
      try {
        const answer = await send({
          method: 'POST',
          path: 'auth/token/renew-self',
          token: held.value,
          body: {},
          step: 'token renewal',
        });
        const auth = section(answer, 'auth');
        const ttlMs = secondsToMs(auth['lease_duration']);
        now = clock.now();
        if (ttlMs === undefined || now + ttlMs > held.expiresAt) {
          this.logger.debug(`Renewed the vault token (TTL ${ttlMs === undefined ? 'none' : seconds(ttlMs)} s)`);
          return this.remember(held.value, auth['renewable'] === true, ttlMs, now);
        }
        // The token's max TTL is reached: sign in again below.
      } catch (error) {
        if (!(error instanceof VaultCredentialError)) throw error;
        // Sign in again below.
      }
    }
    const [value, renewable, ttlMs] = await this.login(send);
    this.logger.debug(`Signed in to the vault (token TTL ${ttlMs === undefined ? 'none' : seconds(ttlMs)} s)`);
    return this.remember(value, renewable, ttlMs, clock.now());
  }

  private remember(value: string, renewable: boolean, ttlMs: number | undefined, now: number): VaultToken {
    const token: VaultToken =
      ttlMs !== undefined && ttlMs > 0
        ? { value, renewable, expiresAt: now + ttlMs, refreshAt: now + ttlMs * this.options.refreshRatio }
        : { value, renewable, expiresAt: undefined, refreshAt: undefined };
    this.token = token;
    return token;
  }

  private async login(send: Send): Promise<[string, boolean, number | undefined]> {
    const auth = this.options.auth;
    switch (auth.method) {
      case 'token': {
        const token = auth.token?.trim() ? auth.token.trim() : await readSecretFile(auth.tokenFile, 'token file');
        let answer: Answer;
        try {
          answer = await send({
            method: 'GET',
            path: 'auth/token/lookup-self',
            token,
            body: undefined,
            step: 'token lookup',
          });
        } catch (error) {
          if (!(error instanceof VaultCredentialError) || error.statusCode !== 403) throw error;
          // A policy without lookup-self: use the token as it is, without renewing it.
          return [token, false, undefined];
        }
        const data = section(answer, 'data');
        return [token, data['renewable'] === true, secondsToMs(data['ttl'])];
      }
      case 'approle': {
        const secretId = auth.secretId ?? (await readSecretFile(auth.secretIdFile, 'secret ID file'));
        return this.loginWith(
          auth.mount ?? 'approle',
          { role_id: auth.roleId, secret_id: secretId },
          'AppRole login',
          send,
        );
      }
      case 'kubernetes': {
        const jwt = await readSecretFile(
          auth.tokenFile ?? defaultKubernetesTokenFile,
          'Kubernetes service account token file',
        );
        return this.loginWith(auth.mount ?? 'kubernetes', { role: auth.role, jwt }, 'Kubernetes login', send);
      }
    }
  }

  private async loginWith(
    mount: string,
    body: Record<string, unknown>,
    step: string,
    send: Send,
  ): Promise<[string, boolean, number | undefined]> {
    const answer = await send({ method: 'POST', path: `auth/${segments(mount)}/login`, token: undefined, body, step });
    const auth = section(answer, 'auth');
    const token = auth['client_token'];
    if (typeof token !== 'string' || !token) {
      throw new VaultCredentialError(`The vault answered the ${step} without a token.`);
    }
    return [token, auth['renewable'] === true, secondsToMs(auth['lease_duration'])];
  }
}
