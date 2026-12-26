import type { VaultAuth } from './vault-auth.ts';
import type { VaultRoleKind } from './vault-role-kind.ts';

/** The options with every default filled in. Internal. */
export interface ResolvedOptions {
  readonly address: string;
  readonly role: string;
  readonly auth: VaultAuth;
  readonly roleKind: VaultRoleKind;
  readonly mount: string;
  readonly namespace: string | undefined;
  readonly refreshRatio: number;
  readonly staticRecheckIntervalMs: number;
  readonly rotationGraceMs: number;
  readonly failureRetryDelayMs: number;
  readonly serveHeldLoginWhileVaultUnavailable: boolean;
  readonly invalidationGapMs: number;
  readonly retiredPoolDrainTimeMs: number;
  readonly revokeRetiredLeases: boolean;
  readonly keepLoginFresh: boolean;
  readonly requestTimeoutMs: number;
}
