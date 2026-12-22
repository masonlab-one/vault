import type { Pool, PoolClient } from 'pg';
import type { DatabaseCredentials } from '../database-credentials.ts';
import { isAuthenticationFailure } from '../is-authentication-failure.ts';
import type { VaultDatabaseCredentialProvider } from '../vault-database-credential-provider.ts';
import type { VaultPoolSettings } from '../vault-pool-settings.ts';

type ConnectCallback = (
  error: Error | undefined,
  client: PoolClient | undefined,
  done: (release?: unknown) => void,
) => void;
type Connect = (callback?: ConnectCallback) => Promise<PoolClient> | undefined;

const patched = new WeakSet<object>();
const noop = (): void => undefined;

/**
 * Makes every new connection of a node-postgres `Pool` sign in with the provider's current login.
 *
 * - Before each checkout the pool's `user` and `password` are set from the provider, so a new connection always uses
 *   the current login. Leave both out of the pool config.
 * - When the database rejects the login (SQLSTATE `28P01`), the login is invalidated, a fresh one read and the
 *   connect tried once more.
 * - Dynamic roles: an idle connection of a replaced user is closed when it is next checked out, so the pool fills with
 *   connections of the new user. Connections in use keep working until released; the replaced lease is revoked after
 *   the drain time.
 * - Static roles: pooled connections stay; a rotated password applies to new connections.
 *
 * `pool.query`, `pool.connect` and libraries on top of the pool (Prisma's `PrismaPg`, Drizzle, Kysely) all go
 * through it.
 *
 * @param pool - The pool, created without `user` and `password`.
 * @param provider - Where the login comes from. One provider may serve several pools.
 * @param settings - How a rejected login is recognised.
 * @returns `pool`, for chaining.
 */
export function withVaultCredentials<T extends Pool>(
  pool: T,
  provider: VaultDatabaseCredentialProvider,
  settings: VaultPoolSettings = {},
): T {
  if (patched.has(pool)) throw new TypeError('withVaultCredentials was already applied to this pool.');
  patched.add(pool);
  const rejected = settings.isAuthenticationFailure ?? isAuthenticationFailure;
  const original: () => Promise<PoolClient> = pool.connect.bind(pool);
  const options = pool.options as { user?: string; password?: string; max?: number };

  const apply = (login: DatabaseCredentials): void => {
    options.user = login.username;
    // pg-pool hides the password from logs the same way.
    Object.defineProperty(options, 'password', {
      configurable: true,
      enumerable: false,
      writable: true,
      value: login.password,
    });
  };

  const checkout = async (): Promise<PoolClient> => {
    let retried = false;
    // Every idle connection of a replaced user may be closed on the way; bounded by the pool size.
    for (let attempt = 0; attempt < (options.max ?? 10) + 3; attempt++) {
      const login = await provider.get();
      apply(login);
      let client: PoolClient;
      try {
        client = await original();
      } catch (error) {
        if (retried || !rejected(error) || !provider.invalidate(login)) throw error;
        retried = true;
        continue;
      }
      const current = provider.current?.username ?? login.username;
      if ((client as PoolClient & { user?: string }).user === current) return client;
      // A connection of a replaced dynamic user: close it and take another.
      client.release(true);
    }
    throw new Error('Could not check out a connection that signs in with the current vault login.');
  };

  function connect(callback?: ConnectCallback): Promise<PoolClient> | undefined {
    const result = checkout();
    if (callback === undefined) return result;
    result.then(
      (client) => {
        callback(undefined, client, (release?: unknown) => {
          client.release(release as Error | boolean | undefined);
        });
      },
      (error: unknown) => {
        callback(error instanceof Error ? error : new Error(String(error)), undefined, noop);
      },
    );
    return undefined;
  }

  (pool as { connect: Connect }).connect = connect;
  return pool;
}
