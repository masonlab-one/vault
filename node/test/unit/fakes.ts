import type { Clock, TimerHandle } from '../../src/public-api.ts';

/** A clock the test moves by hand. */
export class FakeClock implements Clock {
  time = 1_000_000;
  private timers: { at: number; callback: () => void; cancelled: boolean }[] = [];

  now(): number {
    return this.time;
  }

  setTimer(delayMs: number, callback: () => void): TimerHandle {
    const timer = { at: this.time + delayMs, callback, cancelled: false };
    this.timers.push(timer);
    return {
      cancel: () => {
        timer.cancelled = true;
      },
    };
  }

  /** Moves time forward and runs the timers that came due. */
  advance(ms: number): void {
    this.time += ms;
    const due = this.timers.filter((timer) => !timer.cancelled && timer.at <= this.time);
    this.timers = this.timers.filter((timer) => !due.includes(timer));
    for (const timer of due) timer.callback();
  }
}

export interface Recorded {
  method: string;
  path: string;
  token: string | null;
  namespace: string | null;
  body: unknown;
}

type Handler = (request: Recorded) => { status?: number; body?: unknown } | undefined;

/** A vault that answers from a list of handlers and records every request. */
export class FakeVault {
  readonly requests: Recorded[] = [];
  private readonly handlers: Handler[] = [];
  leaseCounter = 0;

  on(handler: Handler): this {
    this.handlers.unshift(handler);
    return this;
  }

  paths(): string[] {
    return this.requests.map((request) => `${request.method} ${request.path}`);
  }

  readonly fetch: typeof fetch = (input, init) => {
    const url = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url);
    const headers = new Headers(init?.headers);
    const request: Recorded = {
      method: init?.method ?? 'GET',
      path: url.pathname.replace(/^\/v1\//, ''),
      token: headers.get('X-Vault-Token'),
      namespace: headers.get('X-Vault-Namespace'),
      body: typeof init?.body === 'string' ? JSON.parse(init.body) : undefined,
    };
    this.requests.push(request);
    for (const handler of this.handlers) {
      const answer = handler(request);
      if (answer !== undefined) {
        const status = answer.status ?? 200;
        return Promise.resolve(
          new Response(answer.body === undefined ? null : JSON.stringify(answer.body), { status }),
        );
      }
    }
    return Promise.resolve(new Response(JSON.stringify({ errors: ['no handler'] }), { status: 404 }));
  };
}

/** A vault with token lookup, static and dynamic roles. */
export function standardVault(): FakeVault {
  const vault = new FakeVault();
  let rotation = 0;
  vault
    .on((r) => (r.path === 'auth/token/lookup-self' ? { body: { data: { renewable: false, ttl: 0 } } } : undefined))
    .on((r) =>
      r.path === 'database/static-creds/orders'
        ? { body: { data: { username: 'orders_app', password: `pw-${String(rotation++)}`, ttl: 3600 } } }
        : undefined,
    )
    .on((r) => {
      if (r.path !== 'database/creds/orders') return undefined;
      const n = ++vault.leaseCounter;
      return {
        body: {
          lease_id: `database/creds/orders/lease-${String(n)}`,
          lease_duration: 300,
          renewable: true,
          data: { username: `v-orders-${String(n)}`, password: `secret-${String(n)}` },
        },
      };
    })
    .on((r) => (r.path === 'sys/leases/revoke' ? { status: 204 } : undefined));
  return vault;
}

export const silentLogger = {
  debug: () => undefined,
  info: () => undefined,
  warn: () => undefined,
  error: () => undefined,
};

/** Lets pending promise callbacks run. */
export const flush = async (): Promise<void> => {
  for (let i = 0; i < 10; i++) await Promise.resolve();
  await new Promise((resolve) => setImmediate(resolve));
};
