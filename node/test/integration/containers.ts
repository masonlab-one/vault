import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import mysql from 'mysql2/promise';
import pg from 'pg';

export const OPENBAO = 'openbao/openbao:2.7.4';
export const HASHICORP_VAULT = 'hashicorp/vault:2.2.2';
// The newest releases by default; CI runs the integration tests again with the oldest supported ones.
export const POSTGRES = process.env['POSTGRES_IMAGE'] ?? 'postgres:19';
export const MYSQL = process.env['MYSQL_IMAGE'] ?? 'mysql:9.7';
export const ROOT_TOKEN = 'dev-root-token'; // a throwaway dev-mode vault's root token

export const isCi = (): boolean => (process.env['CI'] ?? '').toLowerCase() === 'true';

/** Why Docker cannot run containers, or undefined when it can. */
export function dockerProblem(): string | undefined {
  try {
    execFileSync('docker', ['info'], { stdio: 'ignore' });
    return undefined;
  } catch {
    return 'Docker is not available';
  }
}

export const docker = (...args: string[]): string =>
  execFileSync('docker', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();

export const unique = (prefix: string): string => `${prefix}-${randomBytes(4).toString('hex')}`;

export async function waitUntil(what: string, attempt: () => Promise<unknown>, timeoutMs = 180_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last: unknown;
  while (Date.now() < deadline) {
    try {
      await attempt();
      return;
    } catch (error) {
      last = error;
      await new Promise((resolve) => setTimeout(resolve, 500));
    }
  }
  throw new Error(`${what} did not become ready: ${String(last)}`);
}

export async function eventually(check: () => boolean | Promise<boolean>, withinMs = 10_000): Promise<void> {
  const deadline = Date.now() + withinMs;
  while (Date.now() < deadline) {
    if (await check()) return;
    await new Promise((resolve) => setTimeout(resolve, 200));
  }
  throw new Error('The condition did not hold in time.');
}

export class Container {
  readonly name: string;
  readonly port: number;

  constructor(
    image: string,
    network: string,
    alias: string,
    port: number,
    env: Record<string, string>,
    ...args: string[]
  ) {
    this.name = unique(`vn-${alias}`);
    const command = ['run', '-d', '--rm', '--name', this.name, '--network', network, '--network-alias', alias];
    command.push('-p', `127.0.0.1::${String(port)}`);
    for (const [key, value] of Object.entries(env)) command.push('-e', `${key}=${value}`);
    docker(...command, image, ...args);
    const mapped = docker('port', this.name, `${String(port)}/tcp`).split('\n')[0] ?? '';
    this.port = Number(mapped.slice(mapped.lastIndexOf(':') + 1));
  }

  stop(): void {
    try {
      docker('rm', '-f', this.name);
    } catch {
      // already gone
    }
  }
}

export type Kind = 'pg' | 'my';

export class Database {
  constructor(
    readonly kind: Kind,
    readonly container: Container,
    readonly adminPassword: string,
  ) {}

  get port(): number {
    return this.container.port;
  }

  async admin(sql: string, args: unknown[] = []): Promise<unknown[]> {
    if (this.kind === 'pg') {
      const client = new pg.Client({
        host: '127.0.0.1',
        port: this.port,
        user: 'postgres',
        password: this.adminPassword,
        database: 'postgres',
      });
      await client.connect();
      try {
        return (await client.query(sql, args)).rows as unknown[];
      } finally {
        await client.end();
      }
    }
    const connection = await mysql.createConnection({
      host: '127.0.0.1',
      port: this.port,
      user: 'root',
      password: this.adminPassword,
      database: 'test',
      // A local test container without TLS: accept the server's RSA key for caching_sha2_password.
      allowPublicKeyRetrieval: true,
    });
    try {
      const [rows] = await connection.query(sql, args);
      return Array.isArray(rows) ? rows : [];
    } finally {
      await connection.end();
    }
  }

  async createLogin(name: string, password: string): Promise<void> {
    if (this.kind === 'pg') {
      await this.admin(`CREATE ROLE "${name}" LOGIN PASSWORD '${password}'`);
    } else {
      await this.admin(`CREATE USER '${name}'@'%' IDENTIFIED BY '${password}'`);
      await this.admin(`GRANT SELECT ON test.* TO '${name}'@'%'`);
    }
  }

  async loginExists(name: string): Promise<boolean> {
    const rows =
      this.kind === 'pg'
        ? await this.admin('SELECT 1 FROM pg_roles WHERE rolname = $1', [name])
        : await this.admin('SELECT 1 FROM mysql.user WHERE user = ?', [name]);
    return rows.length > 0;
  }

  pluginConfig(): Record<string, unknown> {
    if (this.kind === 'pg') {
      return {
        plugin_name: 'postgresql-database-plugin',
        connection_url: 'postgresql://{{username}}:{{password}}@pg:5432/postgres?sslmode=disable',
        username: 'postgres',
        password: this.adminPassword,
        allowed_roles: '*',
      };
    }
    return {
      plugin_name: 'mysql-database-plugin',
      connection_url: '{{username}}:{{password}}@tcp(my:3306)/?tls=skip-verify',
      username: 'root',
      password: this.adminPassword,
      allowed_roles: '*',
    };
  }

  creationStatements(): string[] {
    if (this.kind === 'pg') {
      return [`CREATE ROLE "{{name}}" WITH LOGIN PASSWORD '{{password}}' VALID UNTIL '{{expiration}}';`];
    }
    return [`CREATE USER '{{name}}'@'%' IDENTIFIED BY '{{password}}';`, `GRANT SELECT ON test.* TO '{{name}}'@'%';`];
  }

  staticRoleBody(name: string): Record<string, unknown> {
    const body: Record<string, unknown> = { db_name: this.kind, username: name, rotation_period: '3600s' };
    if (this.kind === 'my') body['rotation_statements'] = [`ALTER USER '{{name}}'@'%' IDENTIFIED BY '{{password}}';`];
    return body;
  }
}

export async function startPostgres(network: string): Promise<Database> {
  const password = 'postgres-admin-pw';
  const database = new Database(
    'pg',
    new Container(POSTGRES, network, 'pg', 5432, { POSTGRES_PASSWORD: password }),
    password,
  );
  await waitUntil('PostgreSQL', () => database.admin('SELECT 1'));
  return database;
}

export async function startMysql(network: string): Promise<Database> {
  const password = 'mysql-admin-pw';
  const container = new Container(MYSQL, network, 'my', 3306, {
    MYSQL_ROOT_PASSWORD: password,
    MYSQL_DATABASE: 'test',
  });
  const database = new Database('my', container, password);
  await waitUntil('MySQL', () => database.admin('SELECT 1'), 240_000);
  return database;
}

export class Vault {
  roleId = '';
  secretId = '';

  constructor(
    readonly image: string,
    readonly container: Container,
  ) {}

  get address(): string {
    return `http://127.0.0.1:${String(this.container.port)}`;
  }

  async call(method: string, path: string, body?: unknown): Promise<Record<string, unknown>> {
    const init: RequestInit = { method, headers: { 'X-Vault-Token': ROOT_TOKEN } };
    if (body !== undefined) init.body = JSON.stringify(body);
    const response = await fetch(`${this.address}/v1/${path}`, init);
    const text = await response.text();
    if (response.status >= 400) throw new Error(`vault ${method} ${path} failed: ${String(response.status)} ${text}`);
    return text ? (JSON.parse(text) as Record<string, unknown>) : {};
  }

  async createStaticRole(database: Database, name: string): Promise<void> {
    await database.createLogin(name, `Init-${randomBytes(6).toString('hex')}Aa1`);
    await this.call('POST', `database/static-roles/${name}`, database.staticRoleBody(name));
  }

  async rotate(role: string): Promise<void> {
    await this.call('POST', `database/rotate-role/${role}`, {});
  }

  async revoke(leaseId: string): Promise<void> {
    await this.call('PUT', 'sys/leases/revoke', { lease_id: leaseId });
  }
}

export async function startVault(image: string, network: string, databases: Database[]): Promise<Vault> {
  const env = {
    BAO_DEV_ROOT_TOKEN_ID: ROOT_TOKEN,
    BAO_DEV_LISTEN_ADDRESS: '0.0.0.0:8200',
    VAULT_DEV_ROOT_TOKEN_ID: ROOT_TOKEN,
    VAULT_DEV_LISTEN_ADDRESS: '0.0.0.0:8200',
    SKIP_SETCAP: 'true',
  };
  const vault = new Vault(image, new Container(image, network, unique('vault'), 8200, env, 'server', '-dev'));
  await waitUntil(image, async () => {
    const response = await fetch(`${vault.address}/v1/sys/health`);
    if (!response.ok) throw new Error(String(response.status));
  });
  await vault.call('POST', 'sys/mounts/database', { type: 'database' });
  for (const database of databases) {
    await vault.call('POST', `database/config/${database.kind}`, database.pluginConfig());
    for (const [role, ttl, maxTtl] of [
      ['dynamic', '1h', '2h'],
      ['short', '4s', '8s'],
    ] as const) {
      await vault.call('POST', `database/roles/${database.kind}-${role}`, {
        db_name: database.kind,
        creation_statements: database.creationStatements(),
        default_ttl: ttl,
        max_ttl: maxTtl,
      });
    }
  }
  await vault.call('POST', 'sys/auth/approle', { type: 'approle' });
  const policy = `
    path "database/static-creds/*" { capabilities = ["read"] }
    path "database/creds/*" { capabilities = ["read"] }
    path "sys/leases/renew" { capabilities = ["update"] }
    path "sys/leases/revoke" { capabilities = ["update"] }
  `;
  await vault.call('PUT', 'sys/policies/acl/app', { policy });
  await vault.call('POST', 'auth/approle/role/app', { token_policies: ['app'], token_ttl: '1h', token_max_ttl: '4h' });
  const roleIdAnswer = await vault.call('GET', 'auth/approle/role/app/role-id');
  vault.roleId = (roleIdAnswer['data'] as { role_id: string }).role_id;
  const secretAnswer = await vault.call('POST', 'auth/approle/role/app/secret-id', {});
  vault.secretId = (secretAnswer['data'] as { secret_id: string }).secret_id;
  return vault;
}
