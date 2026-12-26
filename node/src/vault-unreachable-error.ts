import { VaultCredentialError } from './vault-credential-error.ts';

/** The vault did not answer: a failed connection or a timeout. Internal; callers see a VaultCredentialError. */
export class VaultUnreachableError extends VaultCredentialError {}
