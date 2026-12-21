"""The time source of a provider."""

from collections.abc import Callable
from typing import Protocol


class Cancellable(Protocol):
    """A scheduled call that can be cancelled."""

    def cancel(self) -> None:
        """Cancels the call if it has not run yet."""


class Clock(Protocol):
    """Where a provider reads the time and schedules its timers; replace it in tests to control time."""

    def now(self) -> float:
        """The current time in seconds; only differences between values are used."""

    def call_later(self, delay: float, callback: Callable[[], None]) -> Cancellable:
        """Runs ``callback`` once after ``delay`` seconds, on any thread.

        Args:
            delay: Seconds to wait; zero or more.
            callback: The call to run. It must not raise.

        Returns:
            A handle that cancels the call.
        """
