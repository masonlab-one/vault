import type { Pool as CallbackPool, PoolConnection as CallbackConnection } from 'mysql2';
import type { Pool as PromisePool } from 'mysql2/promise';
import type { DatabaseCredentials } from '../database-credentials.ts';
import { isAuthenticationFailure } from '../is-authentication-failure.ts';
import type { VaultDatabaseCredentialProvider } from '../vault-database-credential-provider.ts';
import type { VaultPoolSettings } from '../vault-pool-settings.ts';

type GetConnectionCallback = (error: NodeJS.ErrnoException | null, connection?: CallbackConnection) => void;

interface CorePool {
  getConnection(callback: GetConnectionCallback): void;
  config: { connectionConfig: { user?: string; password?: string }; connectionLimit?: number };
}

const patched = new WeakSet<object>();

/**
 * Makes every new connection of a mysql2 pool sign in with the provider's current login. Works with `createPool`
 * from `mysql2` and from `mysql2/promise`.
 *
 * - Before each checkout the pool's `user` and `password` are set from the provider, so a new connection always uses
 *   the current login. Leave both out of the pool config.
 * - When the database rejects the login (error `1045`), the login is invalidated, a fresh one read and the connect
 *   tried once more.
 * - Dynamic roles: an idle connection of a replaced user is closed when it is next checked out. Connections in use keep
 *   working until released; the replaced lease is revoked after the drain time.
 * - Static roles: pooled connections stay; a rotated password applies to new connections.
 *
 * `pool.query`, `pool.execute`, `pool.getConnection` and libraries on top of the pool (Drizzle, Kysely) all go
 * through it.
 *
 * @param pool - The pool, created without `user` and `password`.
 * @param provider - Where the login comes from. One provider may serve several pools.
 * @param settings - How a rejected login is recognised.
 * @returns `pool`, for chaining.
 */
export function withVaultCredentials<T extends CallbackPool | PromisePool>(
  pool: T,
  provider: VaultDatabaseCredentialProvider,
  settings: VaultPoolSettings = {},
): T {
  // A promise pool wraps the callback pool that makes the connections.
  const core = ('pool' in pool ? pool.pool : pool) as unknown as CorePool;
  if (patched.has(core)) throw new TypeError('withVaultCredentials was already applied to this pool.');
  patched.add(core);
  const rejected = settings.isAuthenticationFailure ?? isAuthenticationFailure;
  const original = core.getConnection.bind(core);
  const config = core.config.connectionConfig;
  const limit = (core.config.connectionLimit ?? 10) + 3;
  // The user each connection signed in as. Older mysql2 releases share one config object between connections, so
  // `connection.config.user` cannot tell.
  const signedInAs = new WeakMap<CallbackConnection, string>();

  const apply = (login: DatabaseCredentials): void => {
    config.user = login.username;
    Object.defineProperty(config, 'password', {
      configurable: true,
      enumerable: false,
      writable: true,
      value: login.password,
    });
  };

  const take = (): Promise<CallbackConnection> =>
    new Promise((resolve, reject) => {
      original((error, connection) => {
        if (error) reject(error);
        else if (connection === undefined) reject(new Error('The pool gave no connection.'));
        else resolve(connection);
      });
    });

  const checkout = async (): Promise<CallbackConnection> => {
    let retried = false;
    for (let attempt = 0; attempt < limit; attempt++) {
      const login = await provider.get();
      apply(login);
      let connection: CallbackConnection;
      try {
        connection = await take();
      } catch (error) {
        if (retried || !rejected(error) || !provider.invalidate(login)) throw error;
        retried = true;
        continue;
      }
      // A connection seen for the first time was opened just now, with the login set above.
      if (!signedInAs.has(connection)) signedInAs.set(connection, login.username);
      const current = provider.current?.username ?? login.username;
      if (signedInAs.get(connection) === current) return connection;
      // A connection of a replaced dynamic user: close it and take another.
      connection.destroy();
    }
    throw new Error('Could not check out a connection that signs in with the current vault login.');
  };

  core.getConnection = (callback: GetConnectionCallback): void => {
    checkout().then(
      (connection) => {
        callback(null, connection);
      },
      (error: unknown) => {
        callback(error instanceof Error ? error : new Error(String(error)));
      },
    );
  };
  return pool;
}
