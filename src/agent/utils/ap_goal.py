"""Shared challenge-goal and stage-AP parsing helpers across combat actions."""

from __future__ import annotations

import json
import re
import unicodedata

GOAL_MODE_CONSUME_AP = "consume_ap"
GOAL_MODE_CHALLENGE_COUNT = "challenge_count"
VALID_GOAL_MODES = (GOAL_MODE_CONSUME_AP, GOAL_MODE_CHALLENGE_COUNT)
MAX_PLAUSIBLE_STAGE_AP_COST = 200

_RESTORE_PLUS_RE = re.compile(r"\+\s*(\d+)")
_STAGE_AP_COST_PATTERNS = (
    re.compile(r"(?:消耗体力|消耗體力|消費スタミナ|スタミナ消費)\s*[:：]?\s*(\d+)"),
    re.compile(r"(?:stamina|ap)\s*(?:cost)?\s*[:：]\s*(\d+)\b", re.IGNORECASE),
    re.compile(r"(?:cost)\s*[:：]?\s*(\d+)\s*(?:ap|stamina)\b", re.IGNORECASE),
)


def safe_nonneg_int(value, default: int = 0) -> int:
    if isinstance(value, bool) or value is None:
        return default
    if isinstance(value, int):
        return value if value >= 0 else default
    if isinstance(value, float):
        iv = int(value)
        return iv if iv >= 0 else default
    text = str(value).strip()
    if not text:
        return default
    try:
        iv = int(text)
    except ValueError:
        return default
    return iv if iv >= 0 else default


def parse_stage_ap_cost(text: str) -> int | None:
    """从关卡列表/弹窗 OCR 文本解析单次关卡消耗体力（排除恢复量 +XX 与当前/上限 XX/YY）。"""
    norm = unicodedata.normalize("NFKC", text or "").strip()
    if not norm:
        return None
    if _RESTORE_PLUS_RE.search(norm) or "/" in norm:
        return None
    for pattern in _STAGE_AP_COST_PATTERNS:
        match = pattern.search(norm)
        if match:
            val = int(match.group(1))
            if 1 <= val <= MAX_PLAUSIBLE_STAGE_AP_COST:
                return val
    return None


def parse_action_param_dict(raw_param) -> dict:
    if isinstance(raw_param, dict):
        return dict(raw_param)
    if not raw_param or not isinstance(raw_param, str):
        return {}
    stripped = raw_param.strip()
    if not stripped or stripped.lower() in ("null", "none", '""'):
        return {}
    try:
        parsed = json.loads(stripped)
    except (TypeError, ValueError):
        return {}
    return parsed if isinstance(parsed, dict) else {}


def _extract_goal_from_dict(param: dict) -> tuple[str, int] | None:
    if not param:
        return None
    mode = str(param.get("challenge_goal_mode", "") or "").strip().lower()
    if mode == GOAL_MODE_CONSUME_AP:
        raw_goal = param.get("challenge_goal_value")
        if raw_goal is None or raw_goal == "":
            raw_goal = param.get("target_ap")
        return GOAL_MODE_CONSUME_AP, safe_nonneg_int(raw_goal, 0)
    if mode == GOAL_MODE_CHALLENGE_COUNT:
        return GOAL_MODE_CHALLENGE_COUNT, safe_nonneg_int(
            param.get("challenge_goal_value"), 0
        )
    if "target_ap" in param:
        return GOAL_MODE_CONSUME_AP, safe_nonneg_int(param.get("target_ap"), 0)
    return None


def resolve_challenge_goal(
    context=None, session=None, raw_param=None
) -> tuple[str, int]:
    """解析当前挑战目标模式与数值（依次检查显式参数、实时节点覆写与会话缓存）。"""
    explicit = _extract_goal_from_dict(parse_action_param_dict(raw_param))
    if explicit is not None:
        return explicit

    get_node_data = getattr(context, "get_node_data", None)
    if callable(get_node_data):
        for node_name in ("Global.AutoCombat.Drink1", "Global.AutoCombat.PreDrink"):
            try:
                node_data = get_node_data(node_name)
            except Exception:
                node_data = None
            if not isinstance(node_data, dict):
                continue
            action_cfg = node_data.get("action")
            if not isinstance(action_cfg, dict):
                continue
            action_param = action_cfg.get("param")
            if not isinstance(action_param, dict):
                continue
            node_goal = _extract_goal_from_dict(
                parse_action_param_dict(action_param.get("custom_action_param"))
            )
            if node_goal is not None:
                return node_goal

    if session is not None:
        sess_mode = (
            str(getattr(session, "challenge_goal_mode", "") or "").strip().lower()
        )
        if sess_mode == GOAL_MODE_CONSUME_AP:
            raw_val = getattr(session, "challenge_goal_value", None)
            if raw_val is None:
                raw_val = getattr(session, "target_ap", 0)
            return GOAL_MODE_CONSUME_AP, safe_nonneg_int(raw_val, 0)
        if sess_mode == GOAL_MODE_CHALLENGE_COUNT:
            return GOAL_MODE_CHALLENGE_COUNT, safe_nonneg_int(
                getattr(session, "challenge_goal_value", 0), 0
            )
        sess_target_ap = getattr(session, "target_ap", None)
        if sess_target_ap is not None and not isinstance(sess_target_ap, bool):
            if isinstance(sess_target_ap, (int, float, str)):
                return GOAL_MODE_CONSUME_AP, safe_nonneg_int(sess_target_ap, 0)

    return "", 0
