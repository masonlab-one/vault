import type { ResolvedOptions } from './resolved-options.ts';
import type { VaultDatabaseOptions } from './vault-database-options.ts';

const trimmed = (value: string | undefined): string => (value ?? '').replace(/^[\s/]+|[\s/]+$/g, '');

function authProblems(options: VaultDatabaseOptions): string[] {
  const auth = options.auth as VaultDatabaseOptions['auth'] | undefined;
  switch (auth?.method) {
    case 'token':
      return (auth.token ?? '').trim() || auth.tokenFile ? [] : ['Token auth needs token or tokenFile.'];
    case 'approle': {
      const problems: string[] = [];
      if (!(auth.roleId as string | undefined)?.trim()) problems.push('AppRole auth needs roleId.');
      if (!auth.secretId && !auth.secretIdFile) problems.push('AppRole auth needs secretId or secretIdFile.');
      if (auth.mount !== undefined && !trimmed(auth.mount)) problems.push('AppRole auth needs a mount.');
      return problems;
    }
    case 'kubernetes': {
      const problems: string[] = [];
      if (!(auth.role as string | undefined)?.trim()) problems.push('Kubernetes auth needs role.');
      if (auth.tokenFile !== undefined && !auth.tokenFile.trim()) problems.push('Kubernetes auth needs tokenFile.');
      if (auth.mount !== undefined && !trimmed(auth.mount)) problems.push('Kubernetes auth needs a mount.');
      return problems;
    }
    default:
      return ["auth must be a token, AppRole or Kubernetes auth ({ method: 'token' | 'approle' | 'kubernetes' })."];
  }
}

/**
 * Fills in the defaults and checks the options. Internal.
 *
 * @param options - The options as given.
 * @returns The options with defaults.
 * @throws TypeError when an option is missing or out of range; the message lists every problem.
 */
export function resolveOptions(options: VaultDatabaseOptions): ResolvedOptions {
  const resolved: ResolvedOptions = {
    address: options.address,
    role: options.role,
    auth: options.auth,
    roleKind: options.roleKind ?? 'static',
    mount: options.mount ?? 'database',
    namespace: options.namespace?.trim() ? options.namespace : undefined,
    refreshRatio: options.refreshRatio ?? 2 / 3,
    staticRecheckIntervalMs: options.staticRecheckIntervalMs ?? 60_000,
    rotationGraceMs: options.rotationGraceMs ?? 2_000,
    failureRetryDelayMs: options.failureRetryDelayMs ?? 15_000,
    serveHeldLoginWhileVaultUnavailable: options.serveHeldLoginWhileVaultUnavailable ?? false,
    invalidationGapMs: options.invalidationGapMs ?? 5_000,
    retiredPoolDrainTimeMs: options.retiredPoolDrainTimeMs ?? 30_000,
    revokeRetiredLeases: options.revokeRetiredLeases ?? true,
    keepLoginFresh: options.keepLoginFresh ?? false,
    requestTimeoutMs: options.requestTimeoutMs ?? 10_000,
  };
  const problems: string[] = [];
  let url: URL | undefined;
  try {
    url = new URL(resolved.address);
  } catch {
    url = undefined;
  }
  if (!url || (url.protocol !== 'http:' && url.protocol !== 'https:')) {
    problems.push('address must be an absolute http or https URL, such as https://vault.example.com:8200.');
  }
  if (!trimmed(resolved.mount)) problems.push('mount must name the database secrets engine mount.');
  if (!(resolved.role as string | undefined)?.trim()) problems.push('role must name the database role to read.');
  problems.push(...authProblems(options));
  if (!['static', 'dynamic'].includes(resolved.roleKind)) {
    problems.push("roleKind must be 'static' or 'dynamic'.");
  }
  if (!(resolved.refreshRatio >= 0.1 && resolved.refreshRatio <= 0.95)) {
    problems.push('refreshRatio must be between 0.1 and 0.95.');
  }
  for (const name of ['staticRecheckIntervalMs', 'requestTimeoutMs'] as const) {
    if (!(resolved[name] > 0)) problems.push(`${name} must be positive.`);
  }
  for (const name of [
    'rotationGraceMs',
    'failureRetryDelayMs',
    'invalidationGapMs',
    'retiredPoolDrainTimeMs',
  ] as const) {
    if (!(resolved[name] >= 0)) problems.push(`${name} must not be negative.`);
  }
  if (problems.length > 0) {
    throw new TypeError(`The vault database options are not usable: ${problems.join(' ')}`);
  }
  return resolved;
}
