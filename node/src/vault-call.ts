/** One vault request; `step` names it in errors. Internal. */
export interface VaultCall {
  readonly method: 'GET' | 'POST' | 'PUT';
  readonly path: string;
  readonly token: string | undefined;
  readonly body: Readonly<Record<string, unknown>> | undefined;
  readonly step: string;
}
