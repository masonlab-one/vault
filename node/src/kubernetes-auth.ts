/** Signs in with the pod's service account token (`POST auth/{mount}/login`). */
export interface KubernetesAuth {
  /** Names the auth method. */
  readonly method: 'kubernetes';
  /** The vault role to sign in as. */
  readonly role: string;
  /**
   * The service account token file, read again at every sign-in;
   * `/var/run/secrets/kubernetes.io/serviceaccount/token` when not set.
   */
  readonly tokenFile?: string;
  /** The auth mount path; `kubernetes` when not set. */
  readonly mount?: string;
}
