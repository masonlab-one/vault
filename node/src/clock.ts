import type { TimerHandle } from './timer-handle.ts';

/** Where a provider reads the time and schedules its timers; replace it in tests to control time. */
export interface Clock {
  /** The current time in milliseconds; only differences between values are used. */
  now(): number;
  /**
   * Runs `callback` once after `delayMs`.
   *
   * @param delayMs - Milliseconds to wait; zero or more.
   * @param callback - The call to run. It must not throw.
   * @returns A handle that cancels the call.
   */
  setTimer(delayMs: number, callback: () => void): TimerHandle;
}
