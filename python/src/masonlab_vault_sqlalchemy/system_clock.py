"""The default clock: monotonic time and daemon timer threads."""

import threading
import time
from collections.abc import Callable

from .clock import Cancellable


class SystemClock:
    """Reads :func:`time.monotonic` and runs timers on daemon threads; a pending timer never keeps a process alive."""

    def now(self) -> float:
        """The monotonic time in seconds."""
        return time.monotonic()

    def call_later(self, delay: float, callback: Callable[[], None]) -> Cancellable:
        """Runs ``callback`` on a daemon thread after ``delay`` seconds.

        Args:
            delay: Seconds to wait.
            callback: The call to run.

        Returns:
            The timer, which cancels the call.
        """
        timer = threading.Timer(max(delay, 0.0), callback)
        timer.daemon = True
        timer.start()
        return timer
