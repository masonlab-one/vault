import { describe, expect, it } from 'vitest';
import {
  VaultCredentialError,
  VaultDatabaseCredentialProvider,
  type VaultDatabaseOptions,
} from '../../src/public-api.ts';
import { FakeClock, type FakeVault, flush, standardVault } from './fakes.ts';

const base: VaultDatabaseOptions = {
  address: 'http://vault.test:8200',
  role: 'orders',
  auth: { method: 'token', token: 'root-token' },
  roleKind: 'dynamic',
  serveHeldLoginWhileVaultUnavailable: true,
};

const sealed = { status: 503, body: { errors: ['Vault is sealed'] } };

interface Logged {
  level: string;
  message: string;
}

function setUp(options: Partial<VaultDatabaseOptions> = {}) {
  const vault = standardVault();
  const clock = new FakeClock();
  const logs: Logged[] = [];
  const log = (level: string) => (message: string) => logs.push({ level, message });
  const network = { down: false };
  const fetch: typeof globalThis.fetch = (input, init) =>
    network.down ? Promise.reject(new TypeError('fetch failed')) : vault.fetch(input, init);
  const logger = { debug: log('debug'), info: log('info'), warn: log('warn'), error: log('error') };
  const provider = new VaultDatabaseCredentialProvider({ ...base, ...options }, { fetch, clock, logger });
  return { provider, vault, clock, logs, network };
}

/** Answers every login read (and renewal) with `answer` from now on. */
function failReads(vault: FakeVault, answer: { status: number; body: unknown }): void {
  vault.on((r) => (r.path.includes('creds') || r.path === 'sys/leases/renew' ? answer : undefined));
}

const reads = (vault: FakeVault): number => vault.paths().filter((path) => path.includes('creds/')).length;

describe('vault outages', () => {
  it('serves the held dynamic login past its end while the vault is sealed', async () => {
    const { provider: p, vault, clock, logs } = setUp();
    const first = await p.get();
    failReads(vault, sealed);
    clock.advance(301_000);

    expect(await p.get()).toBe(first);
    expect(p.vaultUnavailableSince).toBe(clock.now());
    expect(logs.filter((l) => l.level === 'warn' && l.message.includes('past its planned end'))).toHaveLength(1);
  });

  it('serves the held login when the vault cannot be reached', async () => {
    const { provider: p, clock, network } = setUp();
    const first = await p.get();
    network.down = true;
    clock.advance(301_000);

    expect(await p.get()).toBe(first);
    expect(p.vaultUnavailableSince).toBe(clock.now());
  });

  it('does not serve an expired login without the option', async () => {
    const { provider: p, vault, clock } = setUp({ serveHeldLoginWhileVaultUnavailable: false });
    await p.get();
    failReads(vault, sealed);
    clock.advance(301_000);

    const error = await p.get().catch((caught: unknown) => caught);
    expect((error as VaultCredentialError).statusCode).toBe(503);
    expect(p.vaultUnavailableSince).toBeUndefined();
  });

  it('still fails on a vault refusal', async () => {
    const { provider: p, vault, clock } = setUp();
    await p.get();
    failReads(vault, { status: 403, body: { errors: ['permission denied'] } });
    clock.advance(301_000);

    const error = await p.get().catch((caught: unknown) => caught);
    expect(error).toBeInstanceOf(VaultCredentialError);
    expect((error as VaultCredentialError).statusCode).toBe(403);
    expect(p.vaultUnavailableSince).toBeUndefined();
  });

  it('does not wait on reads, and tries the vault again after the retry delay', async () => {
    const { provider: p, vault, clock, logs } = setUp();
    await p.get();
    failReads(vault, sealed);
    clock.advance(301_000);
    await p.get();
    const tries = reads(vault);

    for (let i = 0; i < 5; i++) await p.get();
    expect(reads(vault)).toBe(tries);

    clock.advance(15_000);
    await p.get();
    await flush();
    expect(reads(vault)).toBe(tries + 1);
    expect(logs.some((l) => l.level === 'debug' && l.message.includes('still cannot be reached'))).toBe(true);
    expect(logs.filter((l) => l.level === 'warn' && l.message.includes('past its planned end'))).toHaveLength(1);
  });

  it('replaces the held login with the first one the vault serves again', async () => {
    const { provider: p, vault, clock, logs } = setUp();
    const first = await p.get();
    failReads(vault, sealed);
    clock.advance(301_000);
    await p.get();
    vault.on((r) =>
      r.path === 'database/creds/orders'
        ? {
            status: 200,
            body: {
              lease_id: 'database/creds/orders/lease-new',
              lease_duration: 300,
              renewable: true,
              data: { username: 'v-orders-new', password: 'secret-new' },
            },
          }
        : undefined,
    );

    clock.advance(15_000);
    expect(await p.get()).toBe(first);
    await flush();
    expect((await p.get()).username).toBe('v-orders-new');
    expect(p.vaultUnavailableSince).toBeUndefined();
    expect(logs.some((l) => l.level === 'info' && l.message.includes('The vault answered again'))).toBe(true);
  });

  it('drops a login the database rejects, even during an outage', async () => {
    const { provider: p, vault, clock, logs } = setUp();
    const first = await p.get();
    failReads(vault, sealed);
    clock.advance(301_000);
    await p.get();

    expect(p.invalidate(first)).toBe(true);
    await expect(p.get()).rejects.toBeInstanceOf(VaultCredentialError);
    expect(p.vaultUnavailableSince).toBeUndefined();
    expect(logs.some((l) => l.message.includes('Stopped serving the held database login'))).toBe(true);
  });

  it('serves a static password across its rotation time while the vault is sealed', async () => {
    const { provider: p, vault, clock } = setUp({ roleKind: 'static', staticRecheckIntervalMs: 7_200_000 });
    const first = await p.get();
    failReads(vault, sealed);
    clock.advance(3_600_000 + 2_001);

    expect((await p.get()).password).toBe(first.password);
    expect(p.vaultUnavailableSince).toBeDefined();
  });
});
