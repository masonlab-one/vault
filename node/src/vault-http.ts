import type { ResolvedOptions } from './resolved-options.ts';
import type { VaultCall } from './vault-call.ts';
import { VaultCredentialError } from './vault-credential-error.ts';
import { VaultUnreachableError } from './vault-unreachable-error.ts';

const maxErrorLength = 200;

function errorsOf(text: string): string {
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch {
    return '';
  }
  const errors = (parsed as { errors?: unknown } | null)?.errors;
  if (!Array.isArray(errors) || errors.length === 0) return '';
  const joined = errors.map(String).join('; ');
  return `: ${joined.length > maxErrorLength ? `${joined.slice(0, maxErrorLength)}...` : joined}`;
}

/** Sends vault requests and turns every failure into a {@link VaultCredentialError} without secrets. Internal. */
export class VaultHttp {
  private readonly root: string;
  private readonly authority: string;

  constructor(
    private readonly options: ResolvedOptions,
    private readonly fetchFn: typeof fetch,
  ) {
    this.root = `${options.address.replace(/\/+$/, '')}/v1/`;
    this.authority = new URL(options.address).origin;
  }

  async send(call: VaultCall): Promise<Record<string, unknown>> {
    const headers: Record<string, string> = {};
    if (call.token !== undefined) headers['X-Vault-Token'] = call.token;
    if (this.options.namespace !== undefined) headers['X-Vault-Namespace'] = this.options.namespace;
    const init: RequestInit = {
      method: call.method,
      headers,
      signal: AbortSignal.timeout(this.options.requestTimeoutMs),
    };
    if (call.body !== undefined) {
      headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(call.body);
    }
    let response: Response;
    let text: string;
    try {
      response = await this.fetchFn(this.root + call.path, init);
      text = await response.text();
    } catch (error) {
      const name = error instanceof Error ? error.name : typeof error;
      if (name === 'TimeoutError' || name === 'AbortError') {
        throw new VaultUnreachableError(`The ${call.step} at ${this.authority} timed out.`);
      }
      throw new VaultUnreachableError(
        `The ${call.step} could not reach the vault at ${this.authority}: connection failed (${name}).`,
      );
    }
    const status = response.status;
    if (status >= 200 && status < 300) {
      if (status === 204 || !text.trim()) return {};
      let parsed: unknown;
      try {
        parsed = JSON.parse(text);
      } catch {
        parsed = undefined;
      }
      if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
        // The body is never echoed: it could hold a password.
        throw new VaultCredentialError(
          `The vault answered the ${call.step} with a body that is not the expected JSON.`,
        );
      }
      return parsed as Record<string, unknown>;
    }
    const meaning =
      status === 503
        ? ' (sealed or in standby)'
        : status === 403
          ? ' (permission denied or the token is no longer valid)'
          : '';
    throw new VaultCredentialError(
      `The vault refused the ${call.step} at ${call.path}: HTTP ${String(status)}${meaning}${errorsOf(text)}.`,
      status,
    );
  }
}
