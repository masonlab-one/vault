import { randomBytes } from 'node:crypto';
import mysql from 'mysql2/promise';
import pg from 'pg';
import { afterAll, afterEach, beforeAll, describe, expect, it } from 'vitest';
import { withVaultCredentials as withMysql } from '../../src/mysql2/public-api.ts';
import { withVaultCredentials as withPg } from '../../src/pg/public-api.ts';
import {
  VaultDatabaseCredentialProvider,
  type DatabaseCredentials,
  type VaultAuth,
  type VaultDatabaseOptions,
} from '../../src/public-api.ts';
import {
  type Database,
  docker,
  dockerProblem,
  eventually,
  HASHICORP_VAULT,
  isCi,
  OPENBAO,
  ROOT_TOKEN,
  startMysql,
  startPostgres,
  startVault,
  unique,
  type Vault,
} from './containers.ts';

const problem = dockerProblem();
if (problem !== undefined && isCi()) throw new Error(`Integration tests need Docker, but ${problem} (CI=true).`);
const suite = problem === undefined ? describe : describe.skip;

interface Pool {
  user(): Promise<string>;
  end(): Promise<void>;
}

function pgPool(database: Database, provider: VaultDatabaseCredentialProvider): Pool {
  const pool = withPg(new pg.Pool({ host: '127.0.0.1', port: database.port, database: 'postgres', max: 2 }), provider);
  return {
    user: async () => (await pool.query<{ u: string }>('SELECT current_user AS u')).rows[0]?.u ?? '',
    end: () => pool.end(),
  };
}

function mysqlPool(database: Database, provider: VaultDatabaseCredentialProvider): Pool {
  const pool = withMysql(
    mysql.createPool({
      host: '127.0.0.1',
      port: database.port,
      database: 'test',
      connectionLimit: 2,
      allowPublicKeyRetrieval: true,
    }),
    provider,
  );
  return {
    user: async () => {
      const [rows] = await pool.query<mysql.RowDataPacket[]>('SELECT CURRENT_USER() AS u');
      return String(rows[0]?.['u'] ?? '').split('@')[0] ?? '';
    },
    end: () => pool.end(),
  };
}

let network = '';
const databases: Database[] = [];
const vaults = new Map<string, Vault>();

suite('pools signed in by the vault', () => {
  beforeAll(async () => {
    network = unique('vn-net');
    docker('network', 'create', network);
    databases.push(await startPostgres(network));
    databases.push(await startMysql(network));
    for (const image of [OPENBAO, HASHICORP_VAULT]) vaults.set(image, await startVault(image, network, databases));
  });

  afterAll(() => {
    for (const vault of vaults.values()) vault.container.stop();
    for (const database of databases) database.container.stop();
    if (network) {
      try {
        docker('network', 'rm', network);
      } catch {
        // containers still detaching
      }
    }
  });

  describe.each([
    ['openbao', OPENBAO],
    ['vault', HASHICORP_VAULT],
  ])('%s', (_vaultName, image) => {
    describe.each([
      ['node-postgres', 'pg' as const],
      ['mysql2', 'my' as const],
    ])('%s', (_driver, kind) => {
      let provider: VaultDatabaseCredentialProvider | undefined;
      let pool: Pool | undefined;
      const vault = (): Vault => vaults.get(image)!;
      const database = (): Database => databases.find((d) => d.kind === kind)!;

      const open = (
        role: string,
        roleKind: 'static' | 'dynamic',
        extra: Partial<VaultDatabaseOptions> = {},
        auth?: VaultAuth,
      ) => {
        provider = new VaultDatabaseCredentialProvider({
          address: vault().address,
          role,
          roleKind,
          auth: auth ?? { method: 'token', token: ROOT_TOKEN },
          ...extra,
        });
        pool = kind === 'pg' ? pgPool(database(), provider) : mysqlPool(database(), provider);
      };
      const reopenPool = async (): Promise<void> => {
        await pool?.end();
        pool = kind === 'pg' ? pgPool(database(), provider!) : mysqlPool(database(), provider!);
      };
      const current = (): DatabaseCredentials => provider!.current!;
      const staticName = (): string => `s${randomBytes(5).toString('hex')}`;

      afterEach(async () => {
        await pool?.end();
        await provider?.close();
        pool = undefined;
        provider = undefined;
      });

      it('signs in with a static role', async () => {
        const name = staticName();
        await vault().createStaticRole(database(), name);
        open(name, 'static');
        expect(await pool!.user()).toBe(name);
      });

      it('follows a static rotation through a rejected login', async () => {
        const name = staticName();
        await vault().createStaticRole(database(), name);
        open(name, 'static');
        expect(await pool!.user()).toBe(name);
        const before = current();
        await vault().rotate(name); // the cached password is now wrong, and stays cached for the recheck interval
        expect(await pool!.user()).toBe(name); // the pooled connection is kept
        await reopenPool();
        expect(await pool!.user()).toBe(name); // rejected, read again, connect retried
        expect(current().password).not.toBe(before.password);
      });

      it('issues a user per lease with a dynamic role', async () => {
        open(`${kind}-dynamic`, 'dynamic');
        const user = await pool!.user();
        expect(user.startsWith('v-')).toBe(true);
        expect(current().leaseId).toBeDefined();
        expect(current().username).toBe(user);
      });

      it('recycles pooled connections of a replaced user and revokes its lease', async () => {
        open(`${kind}-dynamic`, 'dynamic', { retiredPoolDrainTimeMs: 500 });
        const first = await pool!.user();
        expect(provider!.invalidate(current())).toBe(true);
        const second = await pool!.user(); // the pooled connection of the first user is closed at checkout
        expect(second).not.toBe(first);
        expect(second.startsWith('v-')).toBe(true);
        await eventually(async () => !(await database().loginExists(first)));
      });

      it('replaces a lease revoked early on the next connect', async () => {
        open(`${kind}-dynamic`, 'dynamic');
        const first = await pool!.user();
        await vault().revoke(current().leaseId!); // an operator revokes the lease: the vault drops the user
        await reopenPool();
        const second = await pool!.user(); // rejected, invalidated, a new user issued, connect retried
        expect(second).not.toBe(first);
      });

      it('signs in with AppRole', async () => {
        open(
          `${kind}-dynamic`,
          'dynamic',
          {},
          { method: 'approle', roleId: vault().roleId, secretId: vault().secretId },
        );
        expect((await pool!.user()).startsWith('v-')).toBe(true);
      });

      it('renews the lease, then issues a new user before the max TTL ends', async () => {
        // Lease 4 s, max TTL 8 s: renewed at 2/3 of the lease, then a new user before the max TTL ends.
        open(`${kind}-short`, 'dynamic', { keepLoginFresh: true, retiredPoolDrainTimeMs: 0 });
        const first = await pool!.user();
        await eventually(() => provider?.current !== undefined && provider.current.username !== first, 15_000);
        const second = await pool!.user();
        expect(second).not.toBe(first);
        await eventually(async () => !(await database().loginExists(first)), 15_000);
      });
    });
  });
});
