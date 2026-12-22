import type { DatabaseCredentials } from './database-credentials.ts';

/**
 * Builds a login whose password is not enumerable, so it never shows in logs or JSON. Internal.
 *
 * @param login - The login's fields.
 * @returns The frozen login.
 */
export function makeCredentials(login: DatabaseCredentials): DatabaseCredentials {
  const { password, ...rest } = login;
  const result = { ...rest } as DatabaseCredentials;
  Object.defineProperty(result, 'password', { value: password, enumerable: false });
  return Object.freeze(result);
}
