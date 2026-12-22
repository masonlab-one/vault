import type { Clock } from './clock.ts';
import type { TimerHandle } from './timer-handle.ts';

/** Reads `performance.now()` and runs unreferenced timers: a pending timer never keeps the process alive. */
export class SystemClock implements Clock {
  /** The monotonic time in milliseconds. */
  now(): number {
    return performance.now();
  }

  /**
   * Runs `callback` after `delayMs` on an unreferenced timer.
   *
   * @param delayMs - Milliseconds to wait.
   * @param callback - The call to run.
   * @returns The timer handle.
   */
  setTimer(delayMs: number, callback: () => void): TimerHandle {
    const timer = setTimeout(callback, Math.max(0, delayMs));
    timer.unref();
    return {
      cancel: () => {
        clearTimeout(timer);
      },
    };
  }
}
