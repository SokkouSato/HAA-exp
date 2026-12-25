"""Shared challenge-goal and stage-AP parsing helpers across combat actions."""

from __future__ import annotations

import json
import re
import time
import unicodedata

try:
    import numpy as np
except (ImportError, ModuleNotFoundError):
    np = None

try:
    from utils import tiny_ocr_ctypes
except (ImportError, ModuleNotFoundError):
    tiny_ocr_ctypes = None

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


_REPLAY_CONFIRM_AP_RE = re.compile(
    r"(?:体力|體力|スタミナ|AP)\s*[:：]?\s*(\d+)\s*[（(]\s*(?:持有|擁有|所持|Held)?\s*(\d+)\s*/\s*(\d+)\s*[）)]",
    re.IGNORECASE,
)
_LOOT_COIN_RE = re.compile(r"\+?\s*(\d[\d,]*)")
_LOOT_ITEM_COUNT_RE = re.compile(r"[xX×]?\s*(\d[\d,]*)")

SETTLEMENT_GET_COIN_ROI = (330, 105, 250, 48)
SETTLEMENT_ITEM_CELL_ROIS = tuple(
    (329 + col * 166, 325 + row * 170, 123, 50) for row in range(2) for col in range(4)
)


def seed_session_ap_from_resources(
    session,
    resources: dict | None,
    *,
    now_ts: float | None = None,
    max_age_sec: float = 1800.0,
) -> bool:
    """用最近一次主页采集的 AP 快照初始化会话剩余体力（仅在尚未初始化时写入）。"""
    if session is None or getattr(session, "remaining_ap", None) is not None:
        return False
    if not isinstance(resources, dict):
        return False
    ap_info = resources.get("AP")
    if not isinstance(ap_info, dict):
        return False
    upper = safe_nonneg_int(ap_info.get("upper_limit"), 0)
    val = safe_nonneg_int(ap_info.get("value"), -1)
    if upper <= 0 or val < 0:
        return False
    last_updated = ap_info.get("last_updated", 0)
    try:
        updated_ts = float(last_updated or 0)
    except (TypeError, ValueError):
        updated_ts = 0.0
    if updated_ts <= 0:
        return False
    current_ts = time.time() if now_ts is None else float(now_ts)
    if (current_ts - updated_ts) > max_age_sec:
        return False
    if hasattr(session, "remaining_ap"):
        session.remaining_ap = val
    if hasattr(session, "ap_upper_limit"):
        session.ap_upper_limit = upper
    return True


def record_ap_restored(session, restore_ap: int) -> None:
    """喝药恢复体力后同步累加会话剩余体力（仅在已知当前体力基准时更新）。"""
    if session is None:
        return
    amount = safe_nonneg_int(restore_ap, 0)
    if amount <= 0:
        return
    cur = getattr(session, "remaining_ap", None)
    if cur is not None and hasattr(session, "remaining_ap"):
        session.remaining_ap = safe_nonneg_int(cur, 0) + amount


def record_ap_consumed(session, stage_cost: int) -> None:
    """单局结算完成后累加已消耗体力并扣减剩余体力估算值。"""
    if session is None:
        return
    cost = safe_nonneg_int(stage_cost, 0)
    if cost <= 0:
        return
    if hasattr(session, "consumed_ap"):
        session.consumed_ap = (
            safe_nonneg_int(getattr(session, "consumed_ap", 0), 0) + cost
        )
    cur = getattr(session, "remaining_ap", None)
    if cur is not None and hasattr(session, "remaining_ap"):
        session.remaining_ap = max(0, safe_nonneg_int(cur, 0) - cost)


def parse_replay_confirm_ap(text: str) -> tuple[int | None, int | None, int | None]:
    """解析再次挑战确认弹窗中的单次消耗与持有体力，例如 '体力：45（持有 63/72）'。"""
    norm = unicodedata.normalize("NFKC", text or "").strip()
    if not norm:
        return None, None, None
    match = _REPLAY_CONFIRM_AP_RE.search(norm)
    if not match:
        return None, None, None
    return int(match.group(1)), int(match.group(2)), int(match.group(3))


def _is_valid_settlement_bgr(image) -> bool:
    if (
        np is None
        or not isinstance(image, np.ndarray)
        or image.ndim != 3
        or image.shape != (720, 1280, 3)
        or image.dtype != np.uint8
    ):
        return False
    return float(image.std()) >= 5.0


def _cell_has_bright_count_text(crop) -> bool:
    if crop is None or crop.size == 0 or float(crop.std()) < 15.0:
        return False
    max_ch = crop.max(axis=2)
    threshold = int(max_ch.min()) + 70
    return int((max_ch > threshold).sum()) >= 20


def _format_loot_summary(coin_val: int | None, item_counts: list[str]) -> str:
    parts: list[str] = []
    if coin_val is not None and coin_val > 0:
        parts.append(f"金币 +{coin_val}")
    if item_counts:
        shown = "/".join(item_counts[:6])
        suffix = "..." if len(item_counts) > 6 else ""
        parts.append(f"掉落 {len(item_counts)} 项 ({shown}{suffix})")
    return "，".join(parts)


def extract_settlement_loot(
    context,
    image,
    *,
    allow_ocr_fallback: bool = False,
    engine=None,
) -> str:
    """从结算页以极窄 ROI 读取金币与掉落数量汇总；未命中或异常时静默降级返回空串。"""
    if not _is_valid_settlement_bgr(image):
        return ""

    coin_val: int | None = None
    item_counts: list[str] = []

    try:
        tiny_eng = engine
        if tiny_eng is None and tiny_ocr_ctypes is not None:
            tiny_eng = tiny_ocr_ctypes.try_get_engine(max_w=560)

        if tiny_eng is not None:
            cx, cy, cw, ch = SETTLEMENT_GET_COIN_ROI
            coin_crop = image[cy : cy + ch, cx : cx + cw]
            coin_txt, coin_conf = tiny_eng.recognize_bgr(
                coin_crop, width=192, digit_only=False
            )
            if coin_conf is not None and float(coin_conf) >= 0.70:
                m_coin = _LOOT_COIN_RE.search(
                    unicodedata.normalize("NFKC", coin_txt or "")
                )
                if m_coin:
                    parsed_coin = safe_nonneg_int(m_coin.group(1).replace(",", ""), 0)
                    if parsed_coin > 0:
                        coin_val = parsed_coin

            active_crops = []
            for ix, iy, iw, ih in SETTLEMENT_ITEM_CELL_ROIS:
                cell_crop = image[iy : iy + ih, ix : ix + iw]
                if _cell_has_bright_count_text(cell_crop):
                    active_crops.append(cell_crop)

            if active_crops:
                batch_res = tiny_eng.recognize_batch_bgr(
                    active_crops, width=160, digit_only=False
                )
                for txt, conf in batch_res:
                    if conf is None or float(conf) < 0.65:
                        continue
                    norm_txt = unicodedata.normalize("NFKC", txt or "").strip()
                    m_item = _LOOT_ITEM_COUNT_RE.search(norm_txt)
                    if m_item:
                        val = safe_nonneg_int(m_item.group(1).replace(",", ""), 0)
                        if val > 0:
                            item_counts.append(f"x{val}")

            summary = _format_loot_summary(coin_val, item_counts)
            if summary:
                return summary

        if (
            allow_ocr_fallback
            and context is not None
            and hasattr(context, "run_recognition")
            and not getattr(getattr(context, "tasker", None), "stopping", False)
        ):
            ocr_res = context.run_recognition(
                "UtilsOCR",
                image,
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {
                                "roi": list(SETTLEMENT_GET_COIN_ROI),
                                "expected": [""],
                            }
                        }
                    }
                },
            )
            items = (
                (
                    getattr(ocr_res, "filtered_results", None)
                    or getattr(ocr_res, "all_results", None)
                    or []
                )
                if ocr_res is not None
                else []
            )
            for item in items:
                m_coin = _LOOT_COIN_RE.search(
                    unicodedata.normalize("NFKC", getattr(item, "text", "") or "")
                )
                if m_coin:
                    parsed_coin = safe_nonneg_int(m_coin.group(1).replace(",", ""), 0)
                    if parsed_coin > 0:
                        coin_val = parsed_coin
                        break
            return _format_loot_summary(coin_val, [])
    except Exception:
        return ""

    return ""


def format_battle_run_log(
    run_index: int,
    *,
    target_runs: int = 0,
    stage_cost: int = 0,
    consumed_ap: int = 0,
    target_ap: int = 0,
    remaining_ap: int | None = None,
    ap_upper_limit: int = 0,
    loot_summary: str = "",
) -> str:
    """生成单局战斗结算摘要日志（纯中文、无中点符号与 emoji）。"""
    safe_run = max(1, safe_nonneg_int(run_index, 1))
    safe_target_runs = safe_nonneg_int(target_runs, 0)
    safe_cost = safe_nonneg_int(stage_cost, 0)
    safe_consumed = safe_nonneg_int(consumed_ap, 0)
    safe_target_ap = safe_nonneg_int(target_ap, 0)

    parts: list[str] = []
    if 0 < safe_target_runs < 999:
        parts.append(f"第 {safe_run}/{safe_target_runs} 次连战完成")
    else:
        parts.append(f"第 {safe_run} 次连战完成")

    if safe_cost > 0:
        if safe_target_ap > 0:
            parts.append(
                f"本次消耗 {safe_cost} 体力，累计消耗 {safe_consumed}/{safe_target_ap} 体力"
            )
        else:
            parts.append(f"本次消耗 {safe_cost} 体力，累计消耗 {safe_consumed} 体力")
    elif safe_consumed > 0:
        parts.append(f"累计消耗 {safe_consumed} 体力")
    else:
        parts.append("本次消耗体力 未识别")

    if remaining_ap is not None:
        safe_rem = safe_nonneg_int(remaining_ap, 0)
        safe_upper = safe_nonneg_int(ap_upper_limit, 0)
        if safe_upper > 0:
            parts.append(f"剩余体力 {safe_rem}/{safe_upper}")
        else:
            parts.append(f"剩余体力 {safe_rem}")
    else:
        parts.append("剩余体力 未获取")

    clean_loot = str(loot_summary or "").strip()
    if clean_loot:
        parts.append(f"获得战利品：{clean_loot}")
    else:
        parts.append("获得战利品：未识别到掉落明细")

    return "，".join(parts)
