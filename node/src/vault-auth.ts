import type { AppRoleAuth } from './app-role-auth.ts';
import type { KubernetesAuth } from './kubernetes-auth.ts';
import type { TokenAuth } from './token-auth.ts';

/** How the provider signs in to the vault. */
export type VaultAuth = TokenAuth | AppRoleAuth | KubernetesAuth;
