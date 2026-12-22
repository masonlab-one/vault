import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import {
  VaultCredentialError,
  VaultDatabaseCredentialProvider,
  type VaultDatabaseOptions,
} from '../../src/public-api.ts';
import { FakeClock, FakeVault, flush, silentLogger, standardVault } from './fakes.ts';

const base: VaultDatabaseOptions = {
  address: 'http://vault.test:8200',
  role: 'orders',
  auth: { method: 'token', token: 'root-token' },
};

function provider(options: Partial<VaultDatabaseOptions> = {}, vault = standardVault(), clock = new FakeClock()) {
  const created = new VaultDatabaseCredentialProvider(
    { ...base, ...options },
    { fetch: vault.fetch, clock, logger: silentLogger },
  );
  return { provider: created, vault, clock };
}

describe('static roles', () => {
  it('reads the login once and serves it from the cache', async () => {
    const { provider: p, vault } = provider();
    const first = await p.get();
    const second = await p.get();
    expect(first.username).toBe('orders_app');
    expect(first.password).toBe('pw-0');
    expect(second).toBe(first);
    expect(vault.paths()).toEqual(['GET auth/token/lookup-self', 'GET database/static-creds/orders']);
    expect(vault.requests[1]?.token).toBe('root-token');
  });

  it('re-reads after the recheck interval in the background and keeps serving meanwhile', async () => {
    const { provider: p, vault, clock } = provider({ staticRecheckIntervalMs: 60_000 });
    const first = await p.get();
    clock.advance(61_000);
    const served = await p.get();
    expect(served).toBe(first); // still valid until the rotation, so served while the refresh runs
    await flush();
    const next = await p.get();
    expect(next.password).toBe('pw-1');
    expect(vault.paths().filter((path) => path.includes('static-creds'))).toHaveLength(2);
  });

  it('waits for a fresh login once the rotation time has passed', async () => {
    const { provider: p, clock } = provider();
    await p.get();
    clock.advance(3_600_000 + 2_001);
    const next = await p.get();
    expect(next.password).toBe('pw-1');
  });

  it('never shows the password when logged or serialised', async () => {
    const { provider: p } = provider();
    const login = await p.get();
    expect(JSON.stringify(login)).not.toContain('pw-0');
    expect(Object.keys(login)).not.toContain('password');
  });

  it('shares one vault call between concurrent reads', async () => {
    const { provider: p, vault } = provider();
    const logins = await Promise.all([p.get(), p.get(), p.get()]);
    expect(new Set(logins).size).toBe(1);
    expect(vault.paths().filter((path) => path.includes('static-creds'))).toHaveLength(1);
  });
});

describe('dynamic roles', () => {
  it('renews the lease before it ends', async () => {
    const vault = standardVault().on((r) =>
      r.path === 'sys/leases/renew' ? { body: { lease_id: 'x', lease_duration: 300, renewable: true } } : undefined,
    );
    const { provider: p, clock } = provider({ roleKind: 'dynamic' }, vault);
    const first = await p.get();
    expect(first.username).toBe('v-orders-1');
    expect(first.leaseId).toBe('database/creds/orders/lease-1');
    clock.advance(201_000);
    await p.get();
    await flush();
    const renewed = await p.get();
    expect(renewed.username).toBe('v-orders-1');
    expect(vault.paths()).toContain('PUT sys/leases/renew');
    expect(vault.requests.find((r) => r.path === 'sys/leases/renew')?.body).toEqual({
      lease_id: 'database/creds/orders/lease-1',
      increment: 300,
    });
  });

  it('issues a new user when the max TTL caps the lease, and revokes the old lease after the drain time', async () => {
    const vault = standardVault().on((r) =>
      r.path === 'sys/leases/renew' ? { body: { lease_duration: 60, renewable: true } } : undefined,
    );
    const { provider: p, clock } = provider({ roleKind: 'dynamic', retiredPoolDrainTimeMs: 30_000 }, vault);
    await p.get();
    clock.advance(201_000);
    await p.get();
    await flush();
    const next = await p.get();
    expect(next.username).toBe('v-orders-2');
    expect(p.pendingRetirements).toBe(1);
    expect(vault.paths()).not.toContain('PUT sys/leases/revoke');
    clock.advance(30_000);
    await flush();
    expect(p.pendingRetirements).toBe(0);
    const revoke = vault.requests.find((r) => r.path === 'sys/leases/revoke');
    expect(revoke?.body).toEqual({ lease_id: 'database/creds/orders/lease-1' });
  });

  it('revokes the current lease on close', async () => {
    const { provider: p, vault } = provider({ roleKind: 'dynamic' });
    await p.get();
    await p.close();
    expect(vault.requests.at(-1)?.path).toBe('sys/leases/revoke');
    await expect(p.get()).rejects.toThrow(/closed/);
  });

  it('keeps a lease when revocation is turned off', async () => {
    const { provider: p, vault } = provider({ roleKind: 'dynamic', revokeRetiredLeases: false });
    await p.get();
    await p.close();
    expect(vault.paths()).not.toContain('PUT sys/leases/revoke');
  });

  it('keeps the login fresh in the background when asked, without traffic', async () => {
    const vault = standardVault().on((r) =>
      r.path === 'sys/leases/renew' ? { body: { lease_duration: 300, renewable: true } } : undefined,
    );
    const { provider: p, clock } = provider({ roleKind: 'dynamic', keepLoginFresh: true }, vault);
    await p.get();
    clock.advance(201_000);
    await flush();
    expect(vault.paths()).toContain('PUT sys/leases/renew');
    await p.close();
  });
});

describe('rejected logins', () => {
  it('reads a new login after the database rejects the held one', async () => {
    const { provider: p } = provider();
    const first = await p.get();
    expect(p.invalidate(first)).toBe(true);
    const next = await p.get();
    expect(next.password).toBe('pw-1');
  });

  it('does not throw away a login read after a rejection within the invalidation gap', async () => {
    const { provider: p } = provider();
    const first = await p.get();
    p.invalidate(first);
    const second = await p.get();
    expect(p.invalidate(second)).toBe(false);
    expect((await p.get()).password).toBe(second.password);
  });

  it('says a retry is worth it when a newer login is already held', async () => {
    const { provider: p } = provider();
    const first = await p.get();
    p.invalidate(first);
    await p.get();
    expect(p.invalidate(first)).toBe(true);
  });
});

describe('failures', () => {
  it('keeps the last login while it is valid when a refresh fails', async () => {
    const vault = standardVault();
    const { provider: p, clock } = provider({}, vault);
    const first = await p.get();
    vault.on((r) =>
      r.path.includes('static-creds') ? { status: 503, body: { errors: ['Vault is sealed'] } } : undefined,
    );
    clock.advance(61_000);
    await p.get();
    await flush();
    expect(await p.get()).toBe(first);
  });

  it('throws a VaultCredentialError without secrets when nothing valid is held', async () => {
    const vault = standardVault().on((r) =>
      r.path.includes('static-creds') ? { status: 403, body: { errors: ['permission denied'] } } : undefined,
    );
    const { provider: p } = provider({}, vault);
    const error = await p.get().catch((caught: unknown) => caught);
    expect(error).toBeInstanceOf(VaultCredentialError);
    expect((error as VaultCredentialError).statusCode).toBe(403);
    expect((error as Error).message).toContain('permission denied');
    expect((error as Error).message).not.toContain('root-token');
  });

  it('reports a vault that cannot be reached', async () => {
    const failing: typeof fetch = () => Promise.reject(new TypeError('fetch failed'));
    const p = new VaultDatabaseCredentialProvider(base, { fetch: failing, clock: new FakeClock() });
    await expect(p.get()).rejects.toThrow('could not reach the vault at http://vault.test:8200');
  });

  it('says when the vault holds no login', async () => {
    const vault = standardVault().on((r) => (r.path.includes('static-creds') ? { body: { data: {} } } : undefined));
    const { provider: p } = provider({}, vault);
    await expect(p.get()).rejects.toThrow('The vault holds no database login at database/static-creds/orders.');
  });
});

describe('sign-in', () => {
  it('signs in with AppRole and a secret ID file', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'vault-'));
    const file = join(dir, 'secret-id');
    writeFileSync(file, 'the-secret-id\n');
    const vault = standardVault().on((r) =>
      r.path === 'auth/approle/login'
        ? { body: { auth: { client_token: 'approle-token', renewable: true, lease_duration: 3600 } } }
        : undefined,
    );
    const { provider: p } = provider({ auth: { method: 'approle', roleId: 'role-1', secretIdFile: file } }, vault);
    await p.get();
    expect(vault.requests[0]?.body).toEqual({ role_id: 'role-1', secret_id: 'the-secret-id' });
    expect(vault.requests[1]?.token).toBe('approle-token');
  });

  it('signs in with Kubernetes', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'vault-'));
    const file = join(dir, 'token');
    writeFileSync(file, 'jwt-value');
    const vault = standardVault().on((r) =>
      r.path === 'auth/k8s/login' ? { body: { auth: { client_token: 'k8s-token', lease_duration: 600 } } } : undefined,
    );
    const { provider: p } = provider(
      { auth: { method: 'kubernetes', role: 'orders', tokenFile: file, mount: 'k8s' } },
      vault,
    );
    await p.get();
    expect(vault.requests[0]?.body).toEqual({ role: 'orders', jwt: 'jwt-value' });
  });

  it('renews a renewable token before it expires', async () => {
    const vault = standardVault()
      .on((r) =>
        r.path === 'auth/approle/login'
          ? { body: { auth: { client_token: 't1', renewable: true, lease_duration: 600 } } }
          : undefined,
      )
      .on((r) =>
        r.path === 'auth/token/renew-self' ? { body: { auth: { renewable: true, lease_duration: 600 } } } : undefined,
      );
    const { provider: p, clock } = provider(
      { auth: { method: 'approle', roleId: 'r', secretId: 's' }, staticRecheckIntervalMs: 500_000 },
      vault,
    );
    await p.get();
    clock.advance(501_000);
    await p.get();
    await flush();
    expect(vault.paths()).toContain('POST auth/token/renew-self');
    expect(vault.paths().filter((path) => path === 'POST auth/approle/login')).toHaveLength(1);
  });

  it('signs in again once when the vault refuses the cached token', async () => {
    let logins = 0;
    let refused = false;
    const vault = standardVault()
      .on((r) => {
        if (r.path !== 'auth/approle/login') return undefined;
        logins++;
        return { body: { auth: { client_token: `t${String(logins)}`, lease_duration: 0 } } };
      })
      .on((r) => {
        if (r.path === 'database/static-creds/orders' && r.token === 't1' && logins === 1 && refused) {
          return { status: 403, body: { errors: ['permission denied'] } };
        }
        return undefined;
      });
    const { provider: p, clock } = provider({ auth: { method: 'approle', roleId: 'r', secretId: 's' } }, vault);
    await p.get();
    refused = true;
    clock.advance(3_600_000 + 3_000);
    const next = await p.get();
    expect(next.username).toBe('orders_app');
    expect(logins).toBe(2);
  });

  it('uses a token whose policy has no lookup-self as it is', async () => {
    const vault = standardVault().on((r) =>
      r.path === 'auth/token/lookup-self' ? { status: 403, body: { errors: ['permission denied'] } } : undefined,
    );
    const { provider: p } = provider({}, vault);
    expect((await p.get()).username).toBe('orders_app');
  });

  it('sends the namespace header and escapes the mount and role', async () => {
    const vault = new FakeVault().on(() => ({ body: { data: { username: 'u', password: 'p', ttl: 60 } } }));
    const { provider: p } = provider({ namespace: 'team-a', mount: '/db/eu/', role: 'a b' }, vault);
    await p.get();
    expect(vault.requests[1]?.path).toBe('db/eu/static-creds/a%20b');
    expect(vault.requests[1]?.namespace).toBe('team-a');
  });
});

describe('options', () => {
  it('lists every problem', () => {
    expect(
      () =>
        new VaultDatabaseCredentialProvider({
          address: 'vault.test',
          role: ' ',
          auth: { method: 'approle', roleId: '' },
          refreshRatio: 2,
          requestTimeoutMs: 0,
        }),
    ).toThrow(
      'The vault database options are not usable: address must be an absolute http or https URL, such as ' +
        'https://vault.example.com:8200. role must name the database role to read. AppRole auth needs roleId. ' +
        'AppRole auth needs secretId or secretIdFile. refreshRatio must be between 0.1 and 0.95. ' +
        'requestTimeoutMs must be positive.',
    );
  });

  it('fills in the defaults', () => {
    const p = new VaultDatabaseCredentialProvider(base);
    expect(p.options).toMatchObject({ roleKind: 'static', mount: 'database', staticRecheckIntervalMs: 60_000 });
  });
});
