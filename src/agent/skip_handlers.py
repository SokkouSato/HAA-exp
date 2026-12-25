"""Dual-track handler registration filter controlled by HAA_AGENT_SKIP_HANDLERS."""

from __future__ import annotations

from collections.abc import Iterable, Iterator
from contextlib import contextmanager
import os
import re
import sys
from typing import Any

ENV_SKIP_HANDLERS = "HAA_AGENT_SKIP_HANDLERS"
_GUARD_ATTR = "_haa_skip_handler_guard"
_SEPARATOR_RE = re.compile(r"[,;]+")


def parse_skip_handlers(raw: str | None = None) -> frozenset[str]:
    """Parse comma/semicolon-separated handler names (exact case-sensitive match)."""
    if raw is None:
        raw = os.environ.get(ENV_SKIP_HANDLERS, "")
    if not raw or not raw.strip():
        return frozenset()
    return frozenset(
        token for part in _SEPARATOR_RE.split(raw) if (token := part.strip())
    )


def has_active_skip_guard(agent_server: Any) -> bool:
    """Return True if a SkipHandlerRegistrationGuard is currently active on agent_server."""
    return getattr(agent_server, _GUARD_ATTR, None) is not None


class SkipHandlerRegistrationGuard:
    """Temporarily skips matching AgentServer custom_action/custom_recognition registrations."""

    def __init__(
        self,
        agent_server: Any,
        skip_handlers: Iterable[str],
    ) -> None:
        self._agent_server = agent_server
        self.skip_set: frozenset[str] = frozenset(
            name for name in skip_handlers if isinstance(name, str) and name
        )
        self.skipped: list[str] = []
        self._installed = False
        self._saved_attrs: dict[str, tuple[bool, Any]] = {}

    def install(self) -> bool:
        """Install registration filter on AgentServer; returns False when no-op."""
        if not self.skip_set or self._installed:
            return False
        if has_active_skip_guard(self._agent_server):
            return False

        is_type = isinstance(self._agent_server, type)
        for attr in ("custom_action", "custom_recognition"):
            orig_callable = getattr(self._agent_server, attr, None)
            if not callable(orig_callable):
                continue

            if is_type:
                had_own = attr in self._agent_server.__dict__
                raw_attr = self._agent_server.__dict__.get(attr)
            else:
                had_own = True
                raw_attr = orig_callable
            self._saved_attrs[attr] = (had_own, raw_attr)

            wrapped = self._make_wrapper(orig_callable)
            setattr(
                self._agent_server,
                attr,
                staticmethod(wrapped) if is_type else wrapped,
            )

        setattr(self._agent_server, _GUARD_ATTR, self)
        self._installed = True
        return True

    def _make_wrapper(self, original_decorator_factory: Any) -> Any:
        skip_set = self.skip_set
        skipped = self.skipped

        def _wrapped(name: str):
            if name in skip_set:

                def _noop_decorator(cls: Any) -> Any:
                    if name not in skipped:
                        skipped.append(name)
                    return cls

                return _noop_decorator
            return original_decorator_factory(name)

        return _wrapped

    def uninstall(self) -> None:
        """Restore original AgentServer decorator attributes."""
        if not self._installed:
            return
        try:
            for attr, (had_own, raw_attr) in self._saved_attrs.items():
                if had_own:
                    setattr(self._agent_server, attr, raw_attr)
                elif hasattr(self._agent_server, attr):
                    delattr(self._agent_server, attr)
        finally:
            self._saved_attrs.clear()
            if getattr(self._agent_server, _GUARD_ATTR, None) is self:
                delattr(self._agent_server, _GUARD_ATTR)
            self._installed = False

    def format_summary(self) -> str | None:
        """Return a concise single-line summary if any handlers were skipped."""
        if not self.skipped:
            return None
        names = ", ".join(sorted(self.skipped))
        return f"{ENV_SKIP_HANDLERS} skipped {len(self.skipped)} handler(s): {names}"

    def log_summary(self, logger: Any) -> str | None:
        """Log a concise single-line summary of skipped handlers via logger."""
        if logger is None:
            return self.format_summary()
        summary = self.format_summary()
        if summary is not None:
            logger.info(summary)
            return summary
        if self.skip_set:
            configured = ", ".join(sorted(self.skip_set))
            logger.debug(
                f"{ENV_SKIP_HANDLERS} matched 0 handlers (configured: {configured})"
            )
        return None

    def __enter__(self) -> SkipHandlerRegistrationGuard:
        self.install()
        return self

    def __exit__(self, *_exc: object) -> bool:
        self.uninstall()
        return False


@contextmanager
def activate_skip_handlers_for_import(
    agent_server: Any = None,
    raw: str | None = None,
    logger: Any = None,
) -> Iterator[SkipHandlerRegistrationGuard | None]:
    """Context manager for direct package imports when HAA_AGENT_SKIP_HANDLERS is set."""
    skip_set = parse_skip_handlers(raw)
    if not skip_set:
        yield None
        return

    if agent_server is None:
        try:
            from maa.agent.agent_server import AgentServer as resolved_server
        except ImportError:
            yield None
            return
        agent_server = resolved_server

    existing = getattr(agent_server, _GUARD_ATTR, None)
    if existing is not None:
        yield existing
        return

    guard = SkipHandlerRegistrationGuard(agent_server, skip_set)
    guard.install()
    try:
        yield guard
    finally:
        guard.uninstall()
        resolved_logger = logger
        if resolved_logger is None:
            resolved_logger = getattr(sys.modules.get("utils"), "logger", None)
        if resolved_logger is not None:
            guard.log_summary(resolved_logger)
