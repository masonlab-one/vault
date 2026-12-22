/** Signs in with an AppRole role ID and secret ID (`POST auth/{mount}/login`). */
export interface AppRoleAuth {
  /** Names the auth method. */
  readonly method: 'approle';
  /** The AppRole role ID. */
  readonly roleId: string;
  /** The secret ID. Give this or {@link AppRoleAuth.secretIdFile}. */
  readonly secretId?: string;
  /** A file holding the secret ID, read again at every sign-in. */
  readonly secretIdFile?: string;
  /** The auth mount path; `approle` when not set. */
  readonly mount?: string;
}
