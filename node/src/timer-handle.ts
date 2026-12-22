/** A scheduled call that can be cancelled. */
export interface TimerHandle {
  /** Cancels the call if it has not run yet. */
  cancel(): void;
}
