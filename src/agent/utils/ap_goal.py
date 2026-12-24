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
    re.compile(
        r"(?:消耗体力|体力消耗|消耗體力|體力消耗|消費スタミナ|スタミナ消費)\s*[:：]?\s*(\d+)"
    ),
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


def remaining_ap_budget(target_ap: int, consumed_ap: int) -> int:
    """返回目标消耗体力模式下的剩余允许消耗额度（绝不超限）。"""
    return max(0, safe_nonneg_int(target_ap, 0) - safe_nonneg_int(consumed_ap, 0))


def should_stop_consume_ap(
    target_ap: int, consumed_ap: int, stage_ap_cost: int = 0
) -> tuple[bool, str]:
    """严格判断 consume_ap 目标是否应当停止/跳过（填 0 不兜底，且绝不超过输入上限）。"""
    target = safe_nonneg_int(target_ap, 0)
    consumed = safe_nonneg_int(consumed_ap, 0)
    cost = safe_nonneg_int(stage_ap_cost, 0)
    if target <= 0:
        return True, "目标消耗体力为 0（不做兜底），直接跳过并结束当前作战任务"
    if consumed >= target:
        return True, (
            f"目标消耗体力已达标（累计消耗 {consumed}/{target} 体力），停止作战"
        )
    if cost > 0 and (consumed + cost) > target:
        return True, (
            f"剩余允许消耗额度不足一局（已消耗 {consumed}/{target} 体力，"
            f"单局消耗 {cost} 体力，继续将超限 {consumed + cost}>{target}），立即停止"
        )
    return False, ""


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
