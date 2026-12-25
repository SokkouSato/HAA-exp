from collections import OrderedDict
from collections.abc import Mapping
from contextlib import contextmanager, nullcontext
import copy
import ctypes
from dataclasses import dataclass, field
import json
import os
import threading
import time
from typing import Any, Iterator
import uuid
import weakref
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import logger

try:
    from maa.event_sink import NotificationType
    from maa.tasker import TaskerEventSink
except Exception:  # pragma: no cover - fallback when maa event sink is stubbed
    from enum import IntEnum

    class NotificationType(IntEnum):  # type: ignore[no-redef]
        Unknown = 0
        Starting = 1
        Succeeded = 2
        Failed = 3
        Cancelled = 4

    class TaskerEventSink:  # type: ignore[no-redef]
        def on_tasker_task(self, tasker, noti_type, detail) -> None:
            pass


_MAX_HANDLE_SESSIONS = 64
_MAX_FALLBACK_SESSIONS = 32
_UNSET = object()

ENV_SESSION_STATE_PATH = "HAA_SESSION_STATE_PATH"
_SESSION_IO_MAX_ATTEMPTS = 5
_SESSION_IO_RETRY_DELAY_S = 0.015
_SESSION_FILE_IO_LOCK = threading.RLock()

# Exact 19-field schema shared with HAA-engine NativeSessionState.cs (PR #3).
SESSION_STATE_SYNC_FIELDS: tuple[str, ...] = (
    "is_first_run",
    "combat_set",
    "select_support_fast",
    "auto_combat_mode",
    "current_lang",
    "current_quest_name",
    "show_support",
    "counter",
    "completed_runs",
    "stage_ap_cost",
    "consumed_ap",
    "remaining_ap",
    "ap_upper_limit",
    "last_loot_summary",
    "last_loot_run_index",
    "challenge_goal_mode",
    "challenge_goal_value",
    "leader_pos",
    "drink_times",
)
_SYNC_FIELD_SET = frozenset(SESSION_STATE_SYNC_FIELDS)
_BOOL_SYNC_FIELDS = (
    "is_first_run",
    "combat_set",
    "select_support_fast",
    "auto_combat_mode",
    "show_support",
)
_STR_SYNC_FIELDS = (
    "current_lang",
    "current_quest_name",
    "last_loot_summary",
    "challenge_goal_mode",
)
_INT_SYNC_FIELDS = (
    "counter",
    "completed_runs",
    "stage_ap_cost",
    "consumed_ap",
    "ap_upper_limit",
    "last_loot_run_index",
    "challenge_goal_value",
)


def _is_strict_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _normalize_sync_path(path: str | os.PathLike[str] | None) -> str | None:
    if path is None:
        return None
    text = os.fspath(path)
    if not isinstance(text, str):
        return None
    stripped = text.strip()
    return stripped or None


def get_session_state_path(path: str | os.PathLike[str] | None = None) -> str | None:
    """Resolve active HAA_SESSION_STATE_PATH; returns None when disabled/unset."""
    if path is not None:
        return _normalize_sync_path(path)
    return _normalize_sync_path(os.environ.get(ENV_SESSION_STATE_PATH))


def _read_json_dict_unlocked(
    file_path: str,
    *,
    max_attempts: int = _SESSION_IO_MAX_ATTEMPTS,
    retry_delay_s: float = _SESSION_IO_RETRY_DELAY_S,
) -> dict[str, Any] | None:
    if not os.path.exists(file_path):
        return None

    attempts = max(1, int(max_attempts))
    delay = max(0.0, float(retry_delay_s))

    for attempt in range(attempts):
        try:
            with open(file_path, "r", encoding="utf-8") as fh:
                raw = fh.read()
            if not raw.strip():
                return None
            parsed = json.loads(raw)
            if isinstance(parsed, dict):
                return parsed
            logger.warning(
                f"会话状态文件根节点不是 JSON 对象 ({file_path}): {type(parsed).__name__}"
            )
            return None
        except FileNotFoundError:
            return None
        except (PermissionError, OSError) as exc:
            if attempt + 1 < attempts:
                time.sleep(delay)
                continue
            logger.warning(f"读取会话状态文件失败 ({file_path}): {exc}")
            return None
        except (json.JSONDecodeError, ValueError, UnicodeDecodeError) as exc:
            logger.warning(f"解析会话状态文件失败 ({file_path}): {exc}")
            return None
    return None


def load_session_state_file(
    path: str | os.PathLike[str] | None = None,
    *,
    max_attempts: int = _SESSION_IO_MAX_ATTEMPTS,
    retry_delay_s: float = _SESSION_IO_RETRY_DELAY_S,
) -> dict[str, Any] | None:
    """Read JSON object from HAA_SESSION_STATE_PATH with bounded Windows retry."""
    resolved = get_session_state_path(path)
    if not resolved:
        return None
    with _SESSION_FILE_IO_LOCK:
        return _read_json_dict_unlocked(
            resolved,
            max_attempts=max_attempts,
            retry_delay_s=retry_delay_s,
        )


def save_session_state_file(
    path: str | os.PathLike[str] | None,
    data: Mapping[str, Any],
    *,
    preserve_unknown_fields: bool = True,
    max_attempts: int = _SESSION_IO_MAX_ATTEMPTS,
    retry_delay_s: float = _SESSION_IO_RETRY_DELAY_S,
) -> bool:
    """Atomically write JSON session state via same-dir .tmp -> os.replace with bounded retry."""
    resolved = get_session_state_path(path)
    if not resolved:
        return False

    attempts = max(1, int(max_attempts))
    delay = max(0.0, float(retry_delay_s))

    with _SESSION_FILE_IO_LOCK:
        merged: dict[str, Any] = {}
        for key, value in data.items():
            if key not in _SYNC_FIELD_SET:
                merged[key] = copy.deepcopy(value)

        if preserve_unknown_fields:
            existing = _read_json_dict_unlocked(
                resolved,
                max_attempts=attempts,
                retry_delay_s=delay,
            )
            if existing:
                for key, value in existing.items():
                    if key not in _SYNC_FIELD_SET:
                        merged[key] = value

        for key in SESSION_STATE_SYNC_FIELDS:
            if key in data:
                merged[key] = data[key]

        abs_path = os.path.abspath(resolved)
        parent_dir = os.path.dirname(abs_path) or "."
        try:
            os.makedirs(parent_dir, exist_ok=True)
        except OSError as exc:
            logger.warning(f"创建会话状态目录失败 ({parent_dir}): {exc}")
            return False

        encoded = json.dumps(merged, ensure_ascii=False, indent=2).encode("utf-8")

        for attempt in range(attempts):
            tmp_path = os.path.join(parent_dir, f".session.{uuid.uuid4().hex}.tmp")
            try:
                fd = os.open(
                    tmp_path,
                    os.O_WRONLY | os.O_CREAT | os.O_EXCL,
                    0o600,
                )
                with os.fdopen(fd, "wb") as fh:
                    fh.write(encoded)
                    fh.flush()
                    os.fsync(fh.fileno())
                os.replace(tmp_path, abs_path)
                return True
            except (PermissionError, OSError) as exc:
                if attempt + 1 < attempts:
                    time.sleep(delay)
                    continue
                logger.warning(f"写入会话状态文件失败 ({abs_path}): {exc}")
                return False
            finally:
                if os.path.exists(tmp_path):
                    try:
                        os.unlink(tmp_path)
                    except OSError:
                        pass
        return False


class _SyncedDict(dict):
    """dict subclass notifying its weak-referenced SessionState on in-place mutations."""

    def __init__(self, *args, owner_ref=None, **kwargs) -> None:
        super().__init__(*args, **kwargs)
        self._owner_ref = owner_ref

    def _before_mutate(self) -> None:
        ref = self._owner_ref
        if ref is None:
            return
        owner = ref()
        if owner is not None:
            owner._ensure_synced_before_mutation()

    def _after_mutate(self) -> None:
        ref = self._owner_ref
        if ref is None:
            return
        owner = ref()
        if owner is not None:
            owner._on_sync_field_mutated()

    def __setitem__(self, key, value) -> None:
        self._before_mutate()
        super().__setitem__(key, value)
        self._after_mutate()

    def __delitem__(self, key) -> None:
        self._before_mutate()
        super().__delitem__(key)
        self._after_mutate()

    def clear(self) -> None:
        self._before_mutate()
        super().clear()
        self._after_mutate()

    def pop(self, *args, **kwargs):
        self._before_mutate()
        result = super().pop(*args, **kwargs)
        self._after_mutate()
        return result

    def popitem(self):
        self._before_mutate()
        result = super().popitem()
        self._after_mutate()
        return result

    def setdefault(self, key, default=None):
        self._before_mutate()
        existed = key in self
        result = super().setdefault(key, default)
        if not existed:
            self._after_mutate()
        return result

    def update(self, *args, **kwargs) -> None:
        self._before_mutate()
        super().update(*args, **kwargs)
        self._after_mutate()

    def __ior__(self, other):
        self._before_mutate()
        result = super().__ior__(other)
        self._after_mutate()
        return result

    def copy(self) -> dict:
        return dict(self)

    def __deepcopy__(self, memo) -> dict:
        return copy.deepcopy(dict(self), memo)


class _SyncedList(list):
    """list subclass notifying its weak-referenced SessionState on in-place mutations."""

    def __init__(self, iterable=(), *, owner_ref=None) -> None:
        super().__init__(iterable)
        self._owner_ref = owner_ref

    def _before_mutate(self) -> None:
        ref = self._owner_ref
        if ref is None:
            return
        owner = ref()
        if owner is not None:
            owner._ensure_synced_before_mutation()

    def _after_mutate(self) -> None:
        ref = self._owner_ref
        if ref is None:
            return
        owner = ref()
        if owner is not None:
            owner._on_sync_field_mutated()

    def __setitem__(self, index, value) -> None:
        self._before_mutate()
        super().__setitem__(index, value)
        self._after_mutate()

    def __delitem__(self, index) -> None:
        self._before_mutate()
        super().__delitem__(index)
        self._after_mutate()

    def append(self, value) -> None:
        self._before_mutate()
        super().append(value)
        self._after_mutate()

    def extend(self, values) -> None:
        self._before_mutate()
        super().extend(values)
        self._after_mutate()

    def insert(self, index, value) -> None:
        self._before_mutate()
        super().insert(index, value)
        self._after_mutate()

    def pop(self, index=-1):
        self._before_mutate()
        result = super().pop(index)
        self._after_mutate()
        return result

    def remove(self, value) -> None:
        self._before_mutate()
        super().remove(value)
        self._after_mutate()

    def clear(self) -> None:
        self._before_mutate()
        super().clear()
        self._after_mutate()

    def reverse(self) -> None:
        self._before_mutate()
        super().reverse()
        self._after_mutate()

    def sort(self, *args, **kwargs) -> None:
        self._before_mutate()
        super().sort(*args, **kwargs)
        self._after_mutate()

    def __iadd__(self, other):
        self._before_mutate()
        result = super().__iadd__(other)
        self._after_mutate()
        return result

    def __imul__(self, other):
        self._before_mutate()
        result = super().__imul__(other)
        self._after_mutate()
        return result

    def copy(self) -> list:
        return list(self)

    def __deepcopy__(self, memo) -> list:
        return copy.deepcopy(list(self), memo)


def _resolve_owner(context) -> object | None:
    """Resolve the session owner object from a Context or direct Tasker/stand-in."""
    if context is None:
        return None
    tasker = getattr(context, "tasker", _UNSET)
    if tasker is not _UNSET:
        return tasker
    return context


def _native_handle_key(owner: object) -> int | None:
    """Return non-zero native pointer value for MaaFramework Tasker handles."""
    handle = getattr(owner, "_handle", None)
    if isinstance(handle, ctypes.c_void_p) and handle.value:
        return int(handle.value)
    if isinstance(handle, int) and not isinstance(handle, bool) and handle > 0:
        return handle
    return None


DEFAULT_IGNORE_LIST = [
    "ATK",
    "DEF",
    "HP",
    "SP",
    "CD",
    "Energy",
    "Shield",
    "Damage",
    "Heal",
    "Buff",
    "Debuff",
    "进行度",
    "進行度",
    "COMPELETED",
    "x100",
]


def _default_drink_times() -> dict[str, int]:
    return {
        "All": 0,
        "Half": 0,
        "Mini": 0,
        "Ranpoil": 0,
    }


@dataclass
class SessionState:
    """单次 Tasker 会话的隔离状态，避免跨任务串味。"""

    is_first_run: bool = False
    combat_set: bool = False
    select_support_fast: bool = False
    auto_combat_mode: bool = False
    current_lang: str = ""
    current_quest_name: str = ""
    show_support: bool = False
    counter: int = 1
    completed_runs: int = 0
    stage_ap_cost: int = 0
    consumed_ap: int = 0
    remaining_ap: int | None = None
    ap_upper_limit: int = 0
    last_loot_summary: str = ""
    last_loot_run_index: int = 0
    challenge_goal_mode: str = ""
    challenge_goal_value: int = 0
    leader_pos: list = field(default_factory=list)
    IGNORE_LIST: list[str] = field(default_factory=lambda: list(DEFAULT_IGNORE_LIST))
    drink_times: dict[str, int] = field(default_factory=_default_drink_times)

    def __post_init__(self) -> None:
        object.__setattr__(self, "_extra_sync_fields", {})
        object.__setattr__(self, "_explicit_sync_path", _UNSET)
        object.__setattr__(self, "_sync_loaded_path", None)
        object.__setattr__(self, "_sync_suspended", 0)
        object.__setattr__(self, "_sync_dirty", False)
        if isinstance(self.drink_times, dict) and not isinstance(
            self.drink_times, _SyncedDict
        ):
            object.__setattr__(
                self,
                "drink_times",
                _SyncedDict(self.drink_times, owner_ref=weakref.ref(self)),
            )
        if isinstance(self.leader_pos, list) and not isinstance(
            self.leader_pos, _SyncedList
        ):
            object.__setattr__(
                self,
                "leader_pos",
                _SyncedList(self.leader_pos, owner_ref=weakref.ref(self)),
            )
        object.__setattr__(self, "_sync_ready", True)

    def _resolve_sync_path(
        self, path: str | os.PathLike[str] | None = None
    ) -> str | None:
        if path is not None:
            return _normalize_sync_path(path)
        explicit = self.__dict__.get("_explicit_sync_path", _UNSET)
        if explicit is not _UNSET:
            return explicit
        return get_session_state_path()

    @contextmanager
    def _suspend_sync(self) -> Iterator[None]:
        current = self.__dict__.get("_sync_suspended", 0)
        object.__setattr__(self, "_sync_suspended", current + 1)
        try:
            yield
        finally:
            object.__setattr__(self, "_sync_suspended", current)

    @contextmanager
    def batch_sync(self) -> Iterator[None]:
        """Batch multiple SessionState mutations into a single atomic file save."""
        outer = self.__dict__.get("_sync_suspended", 0) == 0
        if outer:
            object.__setattr__(self, "_sync_dirty", False)
        with self._suspend_sync():
            yield
        if outer and self.__dict__.get("_sync_dirty", False):
            object.__setattr__(self, "_sync_dirty", False)
            self.sync_to_file()

    def _ensure_synced_before_mutation(self) -> None:
        if not self.__dict__.get("_sync_ready", False):
            return
        if self.__dict__.get("_sync_suspended", 0) > 0:
            return
        path = self._resolve_sync_path()
        if not path or self.__dict__.get("_sync_loaded_path") == path:
            return
        self.sync_from_file(path)

    def _on_sync_field_mutated(self) -> None:
        if not self.__dict__.get("_sync_ready", False):
            return
        if self.__dict__.get("_sync_suspended", 0) > 0:
            object.__setattr__(self, "_sync_dirty", True)
            return
        path = self._resolve_sync_path()
        if not path:
            return
        self.sync_to_file(path)

    def __setattr__(self, name: str, value: Any) -> None:
        sync_ready = self.__dict__.get("_sync_ready", False)
        is_synced_field = name in _SYNC_FIELD_SET
        if (
            sync_ready
            and is_synced_field
            and self.__dict__.get("_sync_suspended", 0) == 0
        ):
            self._ensure_synced_before_mutation()

        if name == "drink_times" and isinstance(value, dict):
            if not isinstance(value, _SyncedDict) or value._owner_ref is None:
                value = _SyncedDict(value, owner_ref=weakref.ref(self))
        elif name == "leader_pos" and isinstance(value, list):
            if not isinstance(value, _SyncedList) or value._owner_ref is None:
                value = _SyncedList(value, owner_ref=weakref.ref(self))

        object.__setattr__(self, name, value)

        if sync_ready and is_synced_field:
            self._on_sync_field_mutated()

    def to_sync_dict(self, *, include_extra: bool = True) -> dict[str, Any]:
        """Serialize SessionState matching HAA-engine NativeSessionState.ToJsonObject()."""
        payload: dict[str, Any] = {}
        extra = self.__dict__.get("_extra_sync_fields")
        if include_extra and isinstance(extra, dict) and extra:
            payload.update(copy.deepcopy(extra))

        payload.update(
            {
                "is_first_run": bool(self.is_first_run),
                "combat_set": bool(self.combat_set),
                "select_support_fast": bool(self.select_support_fast),
                "auto_combat_mode": bool(self.auto_combat_mode),
                "current_lang": str(self.current_lang),
                "current_quest_name": str(self.current_quest_name),
                "show_support": bool(self.show_support),
                "counter": int(self.counter),
                "completed_runs": int(self.completed_runs),
                "stage_ap_cost": int(self.stage_ap_cost),
                "consumed_ap": int(self.consumed_ap),
                "remaining_ap": (
                    None if self.remaining_ap is None else int(self.remaining_ap)
                ),
                "ap_upper_limit": int(self.ap_upper_limit),
                "last_loot_summary": str(self.last_loot_summary),
                "last_loot_run_index": int(self.last_loot_run_index),
                "challenge_goal_mode": str(self.challenge_goal_mode),
                "challenge_goal_value": int(self.challenge_goal_value),
                "leader_pos": [int(v) for v in self.leader_pos if _is_strict_int(v)],
                "drink_times": {
                    str(k): int(v)
                    for k, v in self.drink_times.items()
                    if isinstance(k, str) and _is_strict_int(v)
                },
            }
        )
        return payload

    def apply_from_dict(self, data: Mapping[str, Any]) -> None:
        """Apply JSON dict matching NativeSessionState.ApplyFromJsonObject()."""
        if not isinstance(data, Mapping):
            return

        with self._suspend_sync():
            for field_name in _BOOL_SYNC_FIELDS:
                if field_name in data and isinstance(data[field_name], bool):
                    object.__setattr__(self, field_name, data[field_name])

            for field_name in _STR_SYNC_FIELDS:
                if field_name in data and isinstance(data[field_name], str):
                    object.__setattr__(self, field_name, data[field_name])

            for field_name in _INT_SYNC_FIELDS:
                if field_name in data and _is_strict_int(data[field_name]):
                    object.__setattr__(self, field_name, data[field_name])

            if "remaining_ap" in data:
                raw_rem = data["remaining_ap"]
                if raw_rem is None:
                    object.__setattr__(self, "remaining_ap", None)
                elif _is_strict_int(raw_rem):
                    object.__setattr__(self, "remaining_ap", raw_rem)

            if "leader_pos" in data and isinstance(data["leader_pos"], list):
                parsed_pos = [el for el in data["leader_pos"] if _is_strict_int(el)]
                if isinstance(self.leader_pos, _SyncedList):
                    list.clear(self.leader_pos)
                    list.extend(self.leader_pos, parsed_pos)
                else:
                    object.__setattr__(
                        self,
                        "leader_pos",
                        _SyncedList(parsed_pos, owner_ref=weakref.ref(self)),
                    )

            if "drink_times" in data and isinstance(data["drink_times"], dict):
                parsed_drinks = {
                    dk: dv
                    for dk, dv in data["drink_times"].items()
                    if isinstance(dk, str) and _is_strict_int(dv)
                }
                if isinstance(self.drink_times, _SyncedDict):
                    dict.clear(self.drink_times)
                    dict.update(self.drink_times, parsed_drinks)
                else:
                    object.__setattr__(
                        self,
                        "drink_times",
                        _SyncedDict(parsed_drinks, owner_ref=weakref.ref(self)),
                    )

            extra = self.__dict__.get("_extra_sync_fields")
            if not isinstance(extra, dict):
                extra = {}
                object.__setattr__(self, "_extra_sync_fields", extra)
            for key, value in data.items():
                if key not in _SYNC_FIELD_SET:
                    extra[key] = copy.deepcopy(value)

    def sync_from_file(self, path: str | os.PathLike[str] | None = None) -> bool:
        """Load latest session state from HAA_SESSION_STATE_PATH if present."""
        resolved = self._resolve_sync_path(path)
        if not resolved:
            return False
        object.__setattr__(self, "_sync_loaded_path", resolved)
        data = load_session_state_file(resolved)
        if data is None:
            return False
        self.apply_from_dict(data)
        return True

    def sync_to_file(self, path: str | os.PathLike[str] | None = None) -> bool:
        """Persist current session state atomically to HAA_SESSION_STATE_PATH."""
        resolved = self._resolve_sync_path(path)
        if not resolved:
            return False
        object.__setattr__(self, "_sync_loaded_path", resolved)
        return save_session_state_file(
            resolved,
            self.to_sync_dict(include_extra=True),
            preserve_unknown_fields=True,
        )

    def reset_battle_state(self) -> None:
        """重置单次作战会话状态，避免跨任务串联污染。"""
        self._ensure_synced_before_mutation()
        with self._suspend_sync():
            self.combat_set = False
            self.auto_combat_mode = False
            self.leader_pos = []
            self.counter = 1
            self.completed_runs = 0
            self.stage_ap_cost = 0
            self.consumed_ap = 0
            self.remaining_ap = None
            self.ap_upper_limit = 0
            self.last_loot_summary = ""
            self.last_loot_run_index = 0
            self.challenge_goal_mode = ""
            self.challenge_goal_value = 0
            self.drink_times = _default_drink_times()
        self._on_sync_field_mutated()

    def reset_all(self) -> None:
        with self._suspend_sync():
            self.combat_set = False
            self.select_support_fast = False
            self.auto_combat_mode = False
            self.current_lang = ""
            self.current_quest_name = ""
            self.show_support = False
            self.counter = 1
            self.completed_runs = 0
            self.stage_ap_cost = 0
            self.consumed_ap = 0
            self.remaining_ap = None
            self.ap_upper_limit = 0
            self.last_loot_summary = ""
            self.last_loot_run_index = 0
            self.challenge_goal_mode = ""
            self.challenge_goal_value = 0
            self.leader_pos = []
            self.drink_times = _default_drink_times()
        self._on_sync_field_mutated()


class InfoShare(SessionState):
    IGNORE_LIST = list(DEFAULT_IGNORE_LIST)

    def __init__(
        self,
        *,
        max_handle_sessions: int = _MAX_HANDLE_SESSIONS,
        max_fallback_sessions: int = _MAX_FALLBACK_SESSIONS,
        single_tasker_mode: bool = False,
        session_state_path: str | os.PathLike[str] | None = None,
    ) -> None:
        super().__init__()
        if session_state_path is not None:
            object.__setattr__(
                self,
                "_explicit_sync_path",
                _normalize_sync_path(session_state_path),
            )
        self._lock = threading.RLock()
        self._sessions: weakref.WeakKeyDictionary[object, SessionState] = (
            weakref.WeakKeyDictionary()
        )
        self._unhashable_weak_sessions: dict[int, tuple[weakref.ref, SessionState]] = {}
        self._handle_sessions: OrderedDict[int, SessionState] = OrderedDict()
        self._owned_handle_refs: dict[int, weakref.ref] = {}
        self._fallback_sessions: OrderedDict[int, tuple[object, SessionState]] = (
            OrderedDict()
        )
        self._max_handle_sessions = max(1, int(max_handle_sessions))
        self._max_fallback_sessions = max(1, int(max_fallback_sessions))
        self.single_tasker_mode = bool(single_tasker_mode)
        self._single_session_active = False

    def _new_child_session_locked(self) -> SessionState:
        session = SessionState(is_first_run=self.is_first_run)
        explicit = self.__dict__.get("_explicit_sync_path", _UNSET)
        if explicit is not _UNSET:
            object.__setattr__(session, "_explicit_sync_path", explicit)
        return session

    def _sync_session_from_disk_if_enabled(self, session: SessionState) -> SessionState:
        sync_path = self._resolve_sync_path()
        if sync_path:
            session.sync_from_file(sync_path)
        return session

    def _reset_session_on_clear_locked(self, session: SessionState) -> None:
        sync_path = self._resolve_sync_path()
        if sync_path and os.path.exists(sync_path):
            session.reset_all()
            return
        with session._suspend_sync():
            session.reset_all()

    def _prune_dead_unhashable_locked(self) -> None:
        dead_keys = [
            key
            for key, (ref, _) in self._unhashable_weak_sessions.items()
            if ref() is None
        ]
        for key in dead_keys:
            self._unhashable_weak_sessions.pop(key, None)

    def _get_or_create_handle_session_locked(
        self,
        owner: object,
        handle_key: int,
    ) -> SessionState:
        session = self._handle_sessions.get(handle_key)
        if session is not None:
            self._handle_sessions.move_to_end(handle_key)
            return session

        session = self._new_child_session_locked()
        self._handle_sessions[handle_key] = session
        if getattr(owner, "_own", False):
            self_ref = weakref.ref(self)

            def _evict_owned_handle(
                dead_ref, _key=handle_key, _self_ref=self_ref
            ) -> None:
                inst = _self_ref()
                if inst is None:
                    return
                with inst._lock:
                    if inst._owned_handle_refs.get(_key) is dead_ref:
                        inst._owned_handle_refs.pop(_key, None)
                        inst._handle_sessions.pop(_key, None)

            try:
                self._owned_handle_refs[handle_key] = weakref.ref(
                    owner, _evict_owned_handle
                )
            except TypeError:
                pass

        while len(self._handle_sessions) > self._max_handle_sessions:
            evicted_key, _ = self._handle_sessions.popitem(last=False)
            self._owned_handle_refs.pop(evicted_key, None)
        return session

    def session_for(self, context=None) -> SessionState:
        """返回与当前 Tasker/上下文绑定的独立 SessionState；单 Tasker 进程模式复用共享状态。"""
        owner = _resolve_owner(context)
        if owner is None:
            return self._sync_session_from_disk_if_enabled(self)

        with self._lock:
            if self.single_tasker_mode:
                self._single_session_active = True
                return self._sync_session_from_disk_if_enabled(self)

            handle_key = _native_handle_key(owner)
            if handle_key is not None:
                return self._sync_session_from_disk_if_enabled(
                    self._get_or_create_handle_session_locked(owner, handle_key)
                )

            # 1) 首选 WeakKeyDictionary：对弱引用且可哈希对象零强引用，GC 自动清理
            try:
                return self._sync_session_from_disk_if_enabled(self._sessions[owner])
            except KeyError:
                session = self._new_child_session_locked()
                self._sessions[owner] = session
                return self._sync_session_from_disk_if_enabled(session)
            except TypeError:
                pass

            # 2) 对弱引用但不可哈希对象（如未设置 unsafe_hash 的 dataclass）使用 weakref.ref 回调清理
            obj_id = id(owner)
            cached_weak = self._unhashable_weak_sessions.get(obj_id)
            if cached_weak is not None and cached_weak[0]() is owner:
                return self._sync_session_from_disk_if_enabled(cached_weak[1])

            self_ref = weakref.ref(self)

            def _evict_unhashable(dead_ref, _key=obj_id, _self_ref=self_ref) -> None:
                inst = _self_ref()
                if inst is None:
                    return
                with inst._lock:
                    entry = inst._unhashable_weak_sessions.get(_key)
                    if entry is not None and entry[0] is dead_ref:
                        inst._unhashable_weak_sessions.pop(_key, None)

            try:
                owner_ref = weakref.ref(owner, _evict_unhashable)
            except TypeError:
                owner_ref = None

            if owner_ref is not None:
                session = self._new_child_session_locked()
                self._unhashable_weak_sessions[obj_id] = (owner_ref, session)
                return self._sync_session_from_disk_if_enabled(session)

            # 3) 对不可弱引用对象（如测试替身 SimpleNamespace）使用有界 LRU 兜底，并支持显式清理
            cached_fallback = self._fallback_sessions.get(obj_id)
            if cached_fallback is not None and cached_fallback[0] is owner:
                self._fallback_sessions.move_to_end(obj_id)
                return self._sync_session_from_disk_if_enabled(cached_fallback[1])

            session = self._new_child_session_locked()
            self._fallback_sessions[obj_id] = (owner, session)
            while len(self._fallback_sessions) > self._max_fallback_sessions:
                self._fallback_sessions.popitem(last=False)
            return self._sync_session_from_disk_if_enabled(session)

    def has_session(self, context) -> bool:
        """检查指定上下文/Tasker 当前是否持有独立会话（不触发创建）。"""
        owner = _resolve_owner(context)
        if owner is None:
            return False

        with self._lock:
            if self.single_tasker_mode:
                return self._single_session_active

            handle_key = _native_handle_key(owner)
            if handle_key is not None:
                return handle_key in self._handle_sessions

            try:
                _ = self._sessions[owner]
                return True
            except KeyError:
                return False
            except TypeError:
                pass

            obj_id = id(owner)
            cached_weak = self._unhashable_weak_sessions.get(obj_id)
            if cached_weak is not None and cached_weak[0]() is owner:
                return True

            cached_fallback = self._fallback_sessions.get(obj_id)
            return cached_fallback is not None and cached_fallback[0] is owner

    def clear_session(self, context=None) -> bool:
        """显式立即清理指定上下文/Tasker 对应的会话（不依赖 GC）。"""
        owner = _resolve_owner(context)
        if owner is None:
            with self._lock:
                self._single_session_active = False
                self._reset_session_on_clear_locked(self)
            return False

        with self._lock:
            if self.single_tasker_mode:
                was_active = self._single_session_active
                self._single_session_active = False
                self._reset_session_on_clear_locked(self)
                return was_active

            handle_key = _native_handle_key(owner)
            if handle_key is not None:
                self._owned_handle_refs.pop(handle_key, None)
                removed = self._handle_sessions.pop(handle_key, None)
                if removed is not None:
                    self._reset_session_on_clear_locked(removed)
                    return True
                return False

            try:
                removed = self._sessions.pop(owner)
                self._reset_session_on_clear_locked(removed)
                return True
            except KeyError:
                return False
            except TypeError:
                pass

            obj_id = id(owner)
            cached_weak = self._unhashable_weak_sessions.get(obj_id)
            if cached_weak is not None and cached_weak[0]() is owner:
                self._unhashable_weak_sessions.pop(obj_id, None)
                self._reset_session_on_clear_locked(cached_weak[1])
                return True

            cached_fallback = self._fallback_sessions.get(obj_id)
            if cached_fallback is not None and cached_fallback[0] is owner:
                self._fallback_sessions.pop(obj_id, None)
                self._reset_session_on_clear_locked(cached_fallback[1])
                return True
            return False

    def cleanup(self, context=None) -> bool:
        """clear_session 的语义别名，用于任务结束/取消/异常退出的显式回收。"""
        return self.clear_session(context)

    def reset_session(self, context=None) -> None:
        self.clear_session(context)

    def clear_all_sessions(self) -> int:
        """清空所有隔离会话并重置默认状态，返回清理的隔离会话总数。"""
        with self._lock:
            self._prune_dead_unhashable_locked()
            removed_sessions: list[SessionState] = list(self._sessions.values())
            removed_sessions.extend(
                session for _, session in self._unhashable_weak_sessions.values()
            )
            removed_sessions.extend(self._handle_sessions.values())
            removed_sessions.extend(
                session for _, session in self._fallback_sessions.values()
            )

            self._sessions.clear()
            self._unhashable_weak_sessions.clear()
            self._handle_sessions.clear()
            self._owned_handle_refs.clear()
            self._fallback_sessions.clear()

            for session in removed_sessions:
                with session._suspend_sync():
                    session.reset_all()
            self._single_session_active = False
            with self._suspend_sync():
                self.reset_all()
            return len(removed_sessions)

    def active_session_count(self) -> int:
        """返回当前仍驻留的隔离会话数量。"""
        with self._lock:
            self._prune_dead_unhashable_locked()
            return (
                len(self._sessions)
                + len(self._unhashable_weak_sessions)
                + len(self._handle_sessions)
                + len(self._fallback_sessions)
            )

    @contextmanager
    def session_scope(self, context=None) -> Iterator[SessionState]:
        """任务级会话上下文管理器：正常完成、取消或异常退出均立即显式清理。"""
        session = self.session_for(context)
        try:
            yield session
        finally:
            self.clear_session(context)


info_share = InfoShare()


def load_session_state(
    session: SessionState | None = None,
    path: str | os.PathLike[str] | None = None,
    *,
    context=None,
    shared=None,
) -> bool:
    """Explicitly load latest JSON state from HAA_SESSION_STATE_PATH into a SessionState."""
    target = (
        session if session is not None else get_session_state(context, shared=shared)
    )
    sync_fn = getattr(target, "sync_from_file", None)
    if callable(sync_fn):
        return bool(sync_fn(path))
    return False


def save_session_state(
    session: SessionState | None = None,
    path: str | os.PathLike[str] | None = None,
    *,
    context=None,
    shared=None,
) -> bool:
    """Explicitly persist a SessionState atomically to HAA_SESSION_STATE_PATH."""
    target = (
        session if session is not None else get_session_state(context, shared=shared)
    )
    sync_fn = getattr(target, "sync_to_file", None)
    if callable(sync_fn):
        return bool(sync_fn(path))
    return False


def get_session_state(context=None, shared=None) -> SessionState:
    """获取当前会话状态；测试注入非 InfoShare 替身时直接复用替身。"""
    target = shared if shared is not None else info_share
    resolver = getattr(target, "session_for", None)
    if callable(resolver):
        return resolver(context)
    return target


def clear_session_state(context=None, shared=None) -> bool:
    """显式清理当前会话状态；返回是否移除了独立会话。"""
    target = shared if shared is not None else info_share
    clear_fn = getattr(target, "clear_session", None)
    if callable(clear_fn):
        return bool(clear_fn(context))
    reset_fn = getattr(target, "reset_session", None)
    if callable(reset_fn):
        reset_fn(context)
        return False
    battle_reset = getattr(target, "reset_battle_state", None)
    if callable(battle_reset):
        battle_reset()
    return False


def cleanup_session_state(context=None, shared=None) -> bool:
    """clear_session_state 的语义别名。"""
    return clear_session_state(context, shared=shared)


def reset_session_state(context=None, shared=None) -> None:
    clear_session_state(context, shared=shared)


@contextmanager
def session_scope(context=None, shared=None) -> Iterator[SessionState]:
    """模块级会话作用域，兼容 InfoShare 及测试注入替身。"""
    target = shared if shared is not None else info_share
    scope_fn = getattr(target, "session_scope", None)
    if callable(scope_fn):
        with scope_fn(context) as session:
            yield session
        return
    session = get_session_state(context, shared=target)
    try:
        yield session
    finally:
        clear_session_state(context, shared=target)


class InfoShareTaskerSink(TaskerEventSink):
    """在 MaaFramework 任务结束、失败或取消时立即显式清理对应 Tasker 会话。"""

    _TERMINAL_TYPES = (
        NotificationType.Succeeded,
        NotificationType.Failed,
        NotificationType.Cancelled,
    )

    def __init__(self, shared: InfoShare | None = None) -> None:
        super().__init__()
        self._shared = shared

    def on_tasker_task(self, tasker, noti_type: NotificationType, detail) -> None:
        if noti_type in self._TERMINAL_TYPES:
            target = self._shared if self._shared is not None else info_share
            target.clear_session(tasker)


def register_tasker_lifecycle_sink(
    agent_server=AgentServer,
    shared: InfoShare | None = None,
) -> InfoShareTaskerSink | None:
    """在 AgentServer 上注册任务生命周期监听器，任务完成/失败/取消时立即清理会话。"""
    add_sink = getattr(agent_server, "add_tasker_sink", None)
    if not callable(add_sink):
        return None
    set_props = getattr(agent_server, "_set_api_properties", None)
    if callable(set_props):
        set_props()
    sink = InfoShareTaskerSink(shared=shared)
    add_sink(sink)
    return sink


@AgentServer.custom_action("InfoShareAction")
class InfoShareAction(CustomAction):
    def __init__(self):
        super().__init__()

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        raw_param = getattr(argv, "custom_action_param", None)
        if raw_param is None:
            return True
        if isinstance(raw_param, dict):
            param = raw_param
        elif isinstance(raw_param, str):
            stripped = raw_param.strip()
            if not stripped or stripped.lower() in ('""', "null", "none"):
                return True
            try:
                param = json.loads(stripped)
            except (TypeError, ValueError):
                logger.warning(
                    f"参数格式错误, 无法解析 InfoShareAction 参数: {raw_param!r}"
                )
                return True
            if param is None or (isinstance(param, str) and not param.strip()):
                return True
        else:
            param = raw_param

        session = get_session_state(context)

        if isinstance(param, dict):
            batch_fn = getattr(session, "batch_sync", None)
            batch_ctx = batch_fn() if callable(batch_fn) else nullcontext()
            with batch_ctx:
                for key, value in param.items():
                    if hasattr(session, key):
                        raw_value = getattr(session, key, None)
                        logger.info(f"存在键 {key}")

                        if key == "remaining_ap" and (
                            value is None or _is_strict_int(value)
                        ):
                            logger.info(f"类型匹配, 更新 {key} 的值为 {value}")
                            setattr(session, key, value)
                            continue

                        expected_type = type(raw_value)
                        if expected_type is _SyncedDict:
                            expected_type = dict
                        elif expected_type is _SyncedList:
                            expected_type = list

                        type_ok = isinstance(value, expected_type) and not (
                            expected_type is int and isinstance(value, bool)
                        )
                        if type_ok:
                            logger.info(f"类型匹配, 更新 {key} 的值为 {value}")
                            setattr(session, key, value)
                        else:
                            logger.warning(
                                f"类型不匹配, 无法更新 {key} 的值. 期望类型: {expected_type}, 实际类型: {type(value)}"
                            )

                    else:
                        logger.warning(f"SessionState 中不存在键 {key}, 无法更新")
        else:
            logger.warning(
                f"参数格式错误, 接收到 InfoShareAction 参数: {param}, 类型为: {type(param)}"
            )
        return True
