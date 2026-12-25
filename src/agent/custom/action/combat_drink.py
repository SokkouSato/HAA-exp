from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from pathlib import Path
from types import SimpleNamespace
import json
import re
import unicodedata
from utils import logger, timeout_mgr, act_mgr, proj_path, info_share, ActionContext

try:
    from utils import ap_goal
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu_ag

    _ag_path = Path(__file__).resolve().parents[2] / "utils" / "ap_goal.py"
    _ag_spec = _ilu_ag.spec_from_file_location("haa_ap_goal", _ag_path)
    ap_goal = _ilu_ag.module_from_spec(_ag_spec)
    _ag_spec.loader.exec_module(ap_goal)

try:
    import numpy as np
except (ImportError, ModuleNotFoundError):
    np = None

try:
    from utils import tiny_ocr_ctypes
except (ImportError, ModuleNotFoundError):
    tiny_ocr_ctypes = None


try:
    from utils import perf_telemetry as _pt

    _perf_span = getattr(_pt, "safe_span", None) or _pt.span
except Exception:

    class _NoopSpan:
        def set(self, **_kw):
            return self

        def __enter__(self):
            return self

        def __exit__(self, *_a):
            return False

    def _perf_span(*_a, **_kw):
        return _NoopSpan()


try:
    from utils.resource_repo import CONFIRM_BACK_MARKERS
except (ImportError, ModuleNotFoundError):
    CONFIRM_BACK_MARKERS = {
        "jp": ["OK", "戻る"],
        "cn": ["确定", "返回"],
        "tw": ["OK", "返回"],
        "en": ["OK", "Back"],
    }


AP_PRIORITY = ("Mini", "Half", "All")
DEFAULT_RESTORE_AP = {
    "Mini": 10,
    "Half": 36,
    "All": 72,
}
ITEM_DISPLAY_NAMES = {
    "Mini": "微体力",
    "Half": "半体力",
    "All": "全体力",
    "Ranpoil": "灯油(DP)",
}
DIALOG_OCR_ROI = [260, 130, 820, 490]
QUEST_AP_COST_ROI = [600, 260, 560, 420]
QUEST_AP_TINY_ROW_ROIS = (
    [760, 335, 260, 50],
    [760, 466, 260, 50],
    [760, 598, 260, 50],
)
ROW_MERGE_Y_TOLERANCE = 30
RESTORED_AP_KEY = "RestoredAP"
GOAL_MODE_CONSUME_AP = ap_goal.GOAL_MODE_CONSUME_AP
GOAL_MODE_CHALLENGE_COUNT = ap_goal.GOAL_MODE_CHALLENGE_COUNT
VALID_GOAL_MODES = ap_goal.VALID_GOAL_MODES
MAX_PLAUSIBLE_STAGE_AP_COST = ap_goal.MAX_PLAUSIBLE_STAGE_AP_COST
STAMINA_TINY_ROW_ROIS = (
    [470, 236, 440, 38],
    [470, 324, 440, 38],
    [470, 412, 440, 38],
    [470, 500, 440, 38],
)
STAMINA_TINY_BATCH_WIDTH = 480
STAMINA_TINY_MIN_CONF = 0.70

_STONE_MARKERS = (
    "转光石",
    "轉光石",
    "転光石",
    "transient stone",
    "transientstone",
)
_STONE_WORD_RE = re.compile(r"\bstone\b", re.IGNORECASE)
_MINI_MARKERS = (
    "微体力",
    "微體力",
    "小体力",
    "小體力",
    "スタミナミニ",
    "ミニ",
    "minor",
    "mini",
)
_HALF_MARKERS = (
    "半体力",
    "半體力",
    "中体力",
    "中體力",
    "スタミナハーフ",
    "ハーフ",
    "major",
    "half",
)
_ALL_MARKERS = (
    "全体力",
    "全體力",
    "大体力",
    "大體力",
    "全回復",
    "フル",
    "スタミナドリンク",
    "stamina drink",
    "stamina potion",
    "full",
)

_RESTORE_PLUS_RE = re.compile(r"\+\s*(\d+)")
_RESTORE_LABEL_RE = re.compile(
    r"(?:体力|體力|スタミナ|stamina|ap)\s*(?:を|[:：])?\s*\+?\s*(\d+)", re.IGNORECASE
)
_RESTORE_RECOVER_RE = re.compile(r"\brecover\s*\+?\s*(\d+)", re.IGNORECASE)

_REMAINING_PATTERNS = (
    re.compile(r"(?:剩余|剩餘|残り|残|余)\s*[:：]?\s*(\d+)"),
    re.compile(r"(\d+)\s*(?:left|remaining)\b", re.IGNORECASE),
    re.compile(r"\b(?:left|remaining)\s*[:：]?\s*(\d+)", re.IGNORECASE),
    re.compile(r"\(\s*[xX×]?\s*(\d+)\s*(?:个|個|本)?\s*\)"),
)

parse_stage_ap_cost = ap_goal.parse_stage_ap_cost


def try_detect_stage_ap_cost_tiny(
    image,
    lang: str = "cn",
    engine=None,
    min_conf: float = STAMINA_TINY_MIN_CONF,
) -> int | None:
    """简中关卡消耗体力 Tiny DLL 快速读数，任意异常或置信度不足返回 None 安全回退。"""
    if lang != "cn":
        return None
    if (
        np is None
        or not isinstance(image, np.ndarray)
        or image.ndim != 3
        or image.shape != (720, 1280, 3)
        or image.dtype != np.uint8
    ):
        return None
    try:
        if engine is None:
            if tiny_ocr_ctypes is None:
                return None
            engine = tiny_ocr_ctypes.try_get_engine(max_w=560)
            if engine is None:
                return None
        crops = [image[y : y + h, x : x + w] for x, y, w, h in QUEST_AP_TINY_ROW_ROIS]
        batch_results = engine.recognize_batch_bgr(
            crops,
            width=256,
            digit_only=False,
        )
        if not batch_results:
            return None
        parsed_costs: list[int] = []
        for text, conf in batch_results:
            cleaned = str(text or "").strip()
            if not cleaned or conf is None or float(conf) < min_conf:
                continue
            cost = parse_stage_ap_cost(cleaned)
            if cost is not None:
                parsed_costs.append(cost)
        return parsed_costs[-1] if parsed_costs else None
    except Exception as exc:
        logger.debug(f"关卡消耗体力 Tiny DLL 直读失败，安全回退: {exc}")
        return None


_safe_nonneg_int = ap_goal.safe_nonneg_int


def _parse_bool(value, default: bool = False) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    if isinstance(value, str):
        lowered = value.strip().lower()
        if lowered in ("true", "1", "yes", "on"):
            return True
        if lowered in ("false", "0", "no", "off", ""):
            return False
    return default


def _normalize_box(box) -> list[int] | None:
    if box is None:
        return None
    try:
        coords = [int(box[i]) for i in range(4)]
    except (TypeError, IndexError, ValueError):
        return None
    if coords[2] <= 0 or coords[3] <= 0:
        return None
    return coords


def _join_row_texts(parts: list[str]) -> str:
    merged = ""
    for part in parts:
        piece = (part or "").strip()
        if not piece:
            continue
        if (
            merged
            and merged[-1].isascii()
            and merged[-1].isalnum()
            and piece[0].isascii()
            and piece[0].isalnum()
        ):
            merged += " " + piece
        else:
            merged += piece
    return merged


def _group_ocr_rows(results) -> list[dict]:
    """将同一水平行被 OCR 拆散的文字块合并为完整选项行与联合点击框。"""
    entries = []
    unboxed = []
    for item in results or []:
        if isinstance(item, str):
            text = item
            box = None
        else:
            text = getattr(item, "text", "") or ""
            box = _normalize_box(getattr(item, "box", None))
        if not text.strip():
            continue
        if box is None:
            unboxed.append({"text": text.strip(), "box": None})
        else:
            y_center = box[1] + box[3] / 2.0
            entries.append((y_center, box[0], text, box))

    entries.sort(key=lambda row: (row[0], row[1]))
    clusters: list[dict] = []
    for y_center, x_left, text, box in entries:
        placed = False
        for cluster in clusters:
            if abs(y_center - cluster["y_center"]) <= ROW_MERGE_Y_TOLERANCE:
                cluster["items"].append((x_left, text, box))
                n = len(cluster["items"])
                cluster["y_center"] = (cluster["y_center"] * (n - 1) + y_center) / n
                placed = True
                break
        if not placed:
            clusters.append({"y_center": y_center, "items": [(x_left, text, box)]})

    rows = []
    for cluster in sorted(clusters, key=lambda c: c["y_center"]):
        items = sorted(cluster["items"], key=lambda it: it[0])
        min_x = min(it[2][0] for it in items)
        min_y = min(it[2][1] for it in items)
        max_x = max(it[2][0] + it[2][2] for it in items)
        max_y = max(it[2][1] + it[2][3] for it in items)
        rows.append(
            {
                "text": _join_row_texts([it[1] for it in items]),
                "box": [min_x, min_y, max_x - min_x, max_y - min_y],
            }
        )
    rows.extend(unboxed)
    return rows


def classify_potion_row(text: str) -> str | None:
    """识别弹窗选项行所属体力药类别；转光石与标题行一律返回 None。"""
    norm = unicodedata.normalize("NFKC", text or "").strip()
    if not norm:
        return None
    low = norm.lower()
    if any(marker in low for marker in _STONE_MARKERS) or _STONE_WORD_RE.search(low):
        return None
    if any(marker in low for marker in _MINI_MARKERS):
        return "Mini"
    if any(marker in low for marker in _HALF_MARKERS):
        return "Half"
    if any(marker in low for marker in _ALL_MARKERS):
        return "All"
    return None


def parse_restore_ap(text: str) -> int | None:
    """从单行 OCR 文本解析单瓶恢复体力值（如 +10 / +36 / +72）。"""
    norm = unicodedata.normalize("NFKC", text or "")
    for pattern in (_RESTORE_PLUS_RE, _RESTORE_LABEL_RE, _RESTORE_RECOVER_RE):
        match = pattern.search(norm)
        if match:
            val = int(match.group(1))
            if val > 0:
                return val
    return None


def parse_remaining_count(text: str) -> int | None:
    """从单行 OCR 文本解析药水剩余数量（支持简中/繁中/日文/英文）。"""
    norm = unicodedata.normalize("NFKC", text or "")
    for pattern in _REMAINING_PATTERNS:
        match = pattern.search(norm)
        if match:
            return max(0, int(match.group(1)))
    return None


def parse_stamina_dialog(ocr_results) -> dict[str, dict]:
    """解析体力不足弹窗中的微/半/全体力药库存、单瓶恢复量与点击框（绝不包含转光石）。"""
    parsed: dict[str, dict] = {}
    for row in _group_ocr_rows(ocr_results):
        item = classify_potion_row(row["text"])
        if item is None:
            continue
        restore_ap = parse_restore_ap(row["text"])
        remaining = parse_remaining_count(row["text"])
        parsed[item] = {
            "item": item,
            "present": True,
            "restore_ap": restore_ap,
            "remaining": remaining if remaining is not None else 0,
            "box": row["box"],
            "text": row["text"],
        }

    all_ap = parsed.get("All", {}).get("restore_ap")
    half_ap = parsed.get("Half", {}).get("restore_ap")
    fallback_restore = {
        "Mini": DEFAULT_RESTORE_AP["Mini"],
        "Half": max(1, all_ap // 2) if all_ap else DEFAULT_RESTORE_AP["Half"],
        "All": half_ap * 2 if half_ap else DEFAULT_RESTORE_AP["All"],
    }

    inventory: dict[str, dict] = {}
    for item in AP_PRIORITY:
        entry = parsed.get(item)
        if entry is None:
            inventory[item] = {
                "item": item,
                "present": False,
                "restore_ap": fallback_restore[item],
                "remaining": 0,
                "box": None,
                "text": "",
            }
        else:
            if not entry["restore_ap"]:
                entry["restore_ap"] = fallback_restore[item]
            inventory[item] = entry
    return inventory


def _is_stone_row_text(text: str) -> bool:
    norm = unicodedata.normalize("NFKC", text or "").strip().lower()
    if not norm:
        return False
    return any(marker in norm for marker in _STONE_MARKERS) or bool(
        _STONE_WORD_RE.search(norm)
    )


def try_scan_stamina_dialog_tiny(
    image,
    lang: str = "cn",
    engine=None,
    min_conf: float = STAMINA_TINY_MIN_CONF,
) -> dict[str, dict] | None:
    """CN stamina popup fast-path via single recognize_batch_bgr; returns None on any anomaly to fallback."""
    if lang != "cn":
        return None
    if (
        np is None
        or not isinstance(image, np.ndarray)
        or image.ndim != 3
        or image.shape != (720, 1280, 3)
        or image.dtype != np.uint8
    ):
        return None
    try:
        if engine is None:
            if tiny_ocr_ctypes is None:
                return None
            engine = tiny_ocr_ctypes.try_get_engine(max_w=560)
            if engine is None:
                return None
        crops = [image[y : y + h, x : x + w] for x, y, w, h in STAMINA_TINY_ROW_ROIS]
        batch_results = engine.recognize_batch_bgr(
            crops,
            width=STAMINA_TINY_BATCH_WIDTH,
            digit_only=False,
        )
        if not batch_results or len(batch_results) != len(STAMINA_TINY_ROW_ROIS):
            return None

        synthetic_items = []
        seen_potions: set[str] = set()
        saw_stone = False
        for roi, item in zip(STAMINA_TINY_ROW_ROIS, batch_results, strict=False):
            text, conf = item
            cleaned = str(text or "").strip()
            if not cleaned or conf is None or float(conf) < min_conf:
                return None
            if _is_stone_row_text(cleaned):
                saw_stone = True
            else:
                kind = classify_potion_row(cleaned)
                if kind is None or kind in seen_potions:
                    return None
                if (
                    parse_restore_ap(cleaned) is None
                    or parse_remaining_count(cleaned) is None
                ):
                    return None
                seen_potions.add(kind)
            synthetic_items.append(SimpleNamespace(text=cleaned, box=list(roi)))

        if not saw_stone or seen_potions != set(AP_PRIORITY):
            return None

        inventory = parse_stamina_dialog(synthetic_items)
        if not all(inventory[k]["present"] for k in AP_PRIORITY):
            return None
        if not (
            inventory["All"]["restore_ap"]
            >= inventory["Half"]["restore_ap"]
            >= inventory["Mini"]["restore_ap"]
            > 0
        ):
            return None
        return inventory
    except Exception as exc:
        logger.debug(f"CombatDrink Tiny DLL 直读失败，回退 UtilsOCR: {exc}")
        return None


@AgentServer.custom_action("CombatDrink")
class CombatDrink(CustomAction):
    def __init__(self):
        super().__init__()
        self.all_res = {}
        self.last_fingerprint = []
        self.DATA_PATH = proj_path.AUTO_COMBAT_DIR
        self.IGNORE_LIST = info_share.IGNORE_LIST
        self.DRINK_ITEMS = {
            "All": "apRecoveryAll.png",
            "Half": "apRecoveryHalf.png",
            "Mini": "apRecoveryMini.png",
        }
        self._active_context = None

    def _session(self, context=None):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    @property
    def drink_times(self):
        return self._session(self._active_context).drink_times

    def _get_restored_ap(self, context=None) -> int:
        drinks = self._session(context or self._active_context).drink_times
        return _safe_nonneg_int(drinks.get(RESTORED_AP_KEY, 0), 0)

    def _get_consumed_ap(self, context=None) -> int:
        session = self._session(context or self._active_context)
        return _safe_nonneg_int(getattr(session, "consumed_ap", 0), 0)

    def _get_completed_runs(self, context=None) -> int:
        session = self._session(context or self._active_context)
        completed_runs = _safe_nonneg_int(getattr(session, "completed_runs", 0), 0)
        counter_val = _safe_nonneg_int(getattr(session, "counter", 1), 1)
        return max(completed_runs, max(0, counter_val - 1))

    def _resolve_stage_ap_cost(
        self, context, session, param: dict, *, lang: str = "cn", image=None
    ) -> int:
        """获取或识别单次关卡消耗体力（优先级：显式参数 -> 会话缓存 -> Tiny/OCR 读数 -> 安全回退 0）。"""
        explicit = _safe_nonneg_int(param.get("stage_ap_cost"), 0)
        if 1 <= explicit <= MAX_PLAUSIBLE_STAGE_AP_COST:
            if hasattr(session, "stage_ap_cost"):
                session.stage_ap_cost = explicit
            return explicit

        cached = _safe_nonneg_int(getattr(session, "stage_ap_cost", 0), 0)
        if 1 <= cached <= MAX_PLAUSIBLE_STAGE_AP_COST:
            return cached

        frame = image
        if frame is None and context is not None:
            try:
                frame = getattr(
                    getattr(getattr(context, "tasker", None), "controller", None),
                    "cached_image",
                    None,
                )
            except Exception:
                frame = None

        if frame is not None:
            tiny_cost = try_detect_stage_ap_cost_tiny(frame, lang=lang)
            if tiny_cost is not None:
                if hasattr(session, "stage_ap_cost"):
                    session.stage_ap_cost = tiny_cost
                logger.info(f"识别到当前关卡单次消耗体力: {tiny_cost} AP")
                return tiny_cost

            if context is not None and not getattr(
                getattr(context, "tasker", None), "stopping", False
            ):
                # 仅在传入显式未弹窗截图或探测场景调用 OCR；弹窗期间安全跳过以免增加额外开销。
                if param.get("probe_stage_ap_ocr"):
                    ocr_res = self._ocr(context, frame, list(QUEST_AP_COST_ROI), [""])
                    results = []
                    if ocr_res is not None:
                        results = (
                            getattr(ocr_res, "filtered_results", None)
                            or getattr(ocr_res, "all_results", None)
                            or []
                        )
                    parsed_costs = [
                        cost
                        for row in _group_ocr_rows(results)
                        if (cost := parse_stage_ap_cost(row["text"])) is not None
                    ]
                    if parsed_costs:
                        cost = parsed_costs[-1]
                        if hasattr(session, "stage_ap_cost"):
                            session.stage_ap_cost = cost
                        logger.info(f"OCR 识别到当前关卡单次消耗体力: {cost} AP")
                        return cost
        return 0

    def _record_use(self, item, context=None, restore_ap: int | None = None):
        session = self._session(context or self._active_context)
        drinks = session.drink_times
        drinks[item] = drinks.get(item, 0) + 1
        if restore_ap is not None and restore_ap > 0:
            drinks[RESTORED_AP_KEY] = _safe_nonneg_int(
                drinks.get(RESTORED_AP_KEY, 0), 0
            ) + int(restore_ap)
            ap_goal.record_ap_restored(session, int(restore_ap))

    @staticmethod
    def _parse_action_param(raw_param) -> dict:
        if isinstance(raw_param, dict):
            return dict(raw_param)
        if not raw_param:
            return {}
        try:
            parsed = json.loads(raw_param)
        except (TypeError, ValueError):
            logger.warning(f"无法解析体力补给参数，已安全回退为不使用: {raw_param!r}")
            return {}
        return parsed if isinstance(parsed, dict) else {}

    @staticmethod
    def _click(context, box):
        box = [box[i] for i in range(4)]
        result = context.run_action(
            "UtilsClick",
            box,
            pipeline_override={"UtilsClick": {"action": {"param": {"target": box}}}},
        )
        return result is not None and result.success

    @staticmethod
    def _ocr(context, image, roi, expected):
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {"param": {"roi": roi, "expected": expected}}
                }
            },
        )

    def _scan_stamina_dialog(self, context, lang: str | None = None) -> dict[str, dict]:
        context.tasker.controller.post_screencap().wait()
        image = context.tasker.controller.cached_image
        resolved_lang = (
            lang
            if lang is not None
            else getattr(self._session(context), "current_lang", "")
        )
        with _perf_span(
            "combat_drink_parse",
            backend="utils_ocr",
            lang=resolved_lang,
            fallback=False,
        ) as sp:
            tiny_eligible = (
                resolved_lang == "cn"
                and np is not None
                and isinstance(image, np.ndarray)
                and image.ndim == 3
                and image.shape == (720, 1280, 3)
                and image.dtype == np.uint8
            )
            tiny_inventory = try_scan_stamina_dialog_tiny(image, lang=resolved_lang)
            if tiny_inventory is not None:
                sp.set(backend="tiny_dll", fallback=False)
                return tiny_inventory
            sp.set(backend="utils_ocr", fallback=tiny_eligible)
            ocr_res = self._ocr(context, image, list(DIALOG_OCR_ROI), [""])
            results = []
            if ocr_res is not None:
                results = (
                    getattr(ocr_res, "filtered_results", None)
                    or getattr(ocr_res, "all_results", None)
                    or []
                )
            return parse_stamina_dialog(results)

    def _dp_transition_seen(self, context, image):
        # 只凭确认文字消失无法确认恢复：DP 提示也必须消失，且已进入后续画面。
        prompt = self._ocr(context, image, [328, 172, 622, 84], "DP")
        if prompt is None or prompt.best_result:
            return False
        loading = self._ocr(context, image, [9, 572, 522, 148], "LOADING")
        if loading is not None and loading.best_result:
            return True
        battle = self._ocr(context, image, [0, 0, 640, 66], "MENU")
        if battle is not None and battle.best_result:
            return True
        support = context.run_recognition(
            "UtilsTemplateMatch",
            image,
            pipeline_override={
                "UtilsTemplateMatch": {
                    "recognition": {
                        "param": {
                            "template": "fight/support/support_default.png",
                            "roi": [110, 93, 799, 72],
                        }
                    }
                }
            },
        )
        return support is not None and bool(support.best_result)

    def _close_popup(self, context, markers, is_pre_drink: bool):
        context.run_task(
            "UtilsOCR",
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": [0, 0, 175, 133],
                            "expected": markers[1],
                        }
                    },
                    "action": {
                        "type": "Click",
                    },
                }
            },
        )
        if is_pre_drink and not getattr(
            getattr(context, "tasker", None), "stopping", False
        ):
            try:
                context.run_task("Global.GoBackToHomePage")
            except Exception:
                pass

    @staticmethod
    def _is_ranpoil_empty_ocr(ocr_res) -> bool:
        """仅当弹窗 OCR 明确显示剩余数量为 0 时判定灯油耗尽，避免误伤 'DP: 0'。"""
        items = list(getattr(ocr_res, "all_results", None) or [])
        best = getattr(ocr_res, "best_result", None)
        if best is not None and best not in items:
            items.insert(0, best)
        for item in items:
            text = getattr(item, "text", "") or ""
            if text and parse_remaining_count(text) == 0:
                return True
        return False

    def drink(
        self,
        context,
        item,
        drink_limit,
        markers,
        target_box=None,
        restore_ap: int | None = None,
    ):
        if drink_limit is not None:
            limit_val = _safe_nonneg_int(drink_limit.get(item, 0), 0)
            if limit_val <= self.drink_times.get(item, 0):
                logger.info(f"{ITEM_DISPLAY_NAMES.get(item, item)} 已达到使用上限")
                return False

        click_box = _normalize_box(target_box)
        if click_box is None:
            context.tasker.controller.post_screencap().wait()
            image = context.tasker.controller.cached_image
            if item == "Ranpoil":
                itemin = self._ocr(context, image, [328, 172, 622, 84], "DP")
                if itemin is not None and itemin.best_result:
                    if self._is_ranpoil_empty_ocr(itemin):
                        logger.warning("检测到灯油(DP) 库存为 0，无法使用")
                        return False
            else:
                itemin = context.run_recognition(
                    "UtilsTemplateMatch",
                    image,
                    pipeline_override={
                        "UtilsTemplateMatch": {
                            "recognition": {
                                "param": {
                                    "roi": [282, 125, 789, 465],
                                    "template": f"fight/recovery/{self.DRINK_ITEMS[item]}",
                                    "threshold": 0.8,
                                    "order_by": "Score",
                                }
                            }
                        }
                    },
                )
            if itemin is None or not itemin.best_result:
                return False
            click_box = itemin.best_result.box

        if not self._click(context, click_box):
            return False

        # DP 的入口点击可能直接消耗药剂；请求已发出即占用额度，后续无法确认
        # 成功时也不能再次发出同一次额度的请求。AP 在确认消耗时记账。
        if item == "Ranpoil":
            self._record_use(item, context=context)
        transition_hits = 0
        for attempt in range(10):
            if context.tasker.stopping:
                return False
            context.tasker.controller.post_screencap().wait()
            image = context.tasker.controller.cached_image
            confirm = self._ocr(context, image, [282, 348, 716, 354], markers[0])
            if (
                confirm is not None
                and confirm.best_result
                and confirm.best_result.text in markers
            ):
                if not self._click(context, confirm.best_result.box):
                    return False
                if item != "Ranpoil":
                    self._record_use(item, context=context, restore_ap=restore_ap)
                acknowledgement = context.run_task(
                    "UtilsOCR",
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {
                                "param": {
                                    "roi": [282, 348, 716, 354],
                                    "expected": markers[0],
                                }
                            },
                            "action": {"type": "Click"},
                        }
                    },
                )
                if not act_mgr.task_succeeded(acknowledgement):
                    logger.error(
                        f"{ITEM_DISPLAY_NAMES.get(item, item)} 已提交使用请求，但恢复结果未确认"
                    )
                    return False
                logger.info(f"{ITEM_DISPLAY_NAMES.get(item, item)} 使用成功")
                return True
            if item == "Ranpoil":
                transition_hits = (
                    transition_hits + 1
                    if self._dp_transition_seen(context, image)
                    else 0
                )
                if transition_hits >= 2:
                    logger.info("DP 补给后已进入后续画面")
                    return True
            if not ActionContext.sleep_probe(context, attempt):
                return False
        logger.error(f"未能确认 {ITEM_DISPLAY_NAMES.get(item, item)} 恢复成功")
        return False

    def _run_target_ap(
        self,
        context,
        session,
        target_ap: int,
        markers,
        is_pre_drink: bool,
        lang: str | None = None,
        stage_ap_cost: int = 0,
    ) -> bool:
        restored = self._get_restored_ap(context)
        consumed = self._get_consumed_ap(context)

        if target_ap <= 0:
            logger.warning(
                "目标消耗体力为 0（不做兜底），不补充体力并跳过结束当前作战任务"
            )
            self._close_popup(context, markers, is_pre_drink)
            return False

        if stage_ap_cost > 0:
            remaining_ap = ap_goal.remaining_ap_budget(target_ap, consumed)
            should_stop, stop_reason = ap_goal.should_stop_consume_ap(
                target_ap, consumed, stage_ap_cost
            )
            if should_stop:
                if consumed == 0:
                    logger.warning(stop_reason)
                else:
                    logger.info(stop_reason)
                self._close_popup(context, markers, is_pre_drink)
                return False
            remaining_need = remaining_ap
        else:
            progress_ap = max(restored, consumed)
            remaining_need = max(0, target_ap - progress_ap)
            if remaining_need <= 0:
                logger.info(
                    f"目标体力已达标（累计进度 {progress_ap}/{target_ap} 体力，已补充 {restored} / 已消耗 {consumed}），停止喝药并结束连刷"
                )
                self._close_popup(context, markers, is_pre_drink)
                return False

        if context.tasker.stopping:
            return False

        inventory = self._scan_stamina_dialog(context, lang=lang)
        mini = inventory["Mini"]
        half = inventory["Half"]
        full = inventory["All"]
        total_available_ap = (
            mini["remaining"] * mini["restore_ap"]
            + half["remaining"] * half["restore_ap"]
            + full["remaining"] * full["restore_ap"]
        )
        cost_hint = f"，单关消耗 {stage_ap_cost} 体力" if stage_ap_cost > 0 else ""
        if stage_ap_cost > 0:
            logger.info(
                f"当前体力药库存：微体力 {mini['remaining']} 个 (+{mini['restore_ap']}) / "
                f"半体力 {half['remaining']} 个 (+{half['restore_ap']}) / "
                f"全体力 {full['remaining']} 个 (+{full['restore_ap']})，"
                f"总计可补充 {total_available_ap} 体力，剩余允许消耗 {remaining_need} 体力"
                f"（已消耗 {consumed}/{target_ap}，已补充 {restored}{cost_hint}）"
            )
        else:
            logger.info(
                f"当前体力药库存：微体力 {mini['remaining']} 个 (+{mini['restore_ap']}) / "
                f"半体力 {half['remaining']} 个 (+{half['restore_ap']}) / "
                f"全体力 {full['remaining']} 个 (+{full['restore_ap']})，"
                f"总计可补充 {total_available_ap} 体力，本次目标剩余需补充 {remaining_need} 体力"
                f"（已补充 {restored}/{target_ap}{cost_hint}）"
            )

        if total_available_ap <= 0:
            if is_pre_drink:
                logger.error(
                    f"三类体力药库存均已耗尽（微/半/全均为 0，累计已补充 {restored}/{target_ap} 体力），停止本次作战"
                )
            else:
                logger.warning(
                    f"三类体力药库存均已耗尽（微/半/全均为 0，累计已补充 {restored}/{target_ap} 体力），结束连刷并返回主页"
                )
            self._close_popup(context, markers, is_pre_drink)
            return False

        for item in AP_PRIORITY:
            if context.tasker.stopping:
                return False
            entry = inventory[item]
            if entry["remaining"] <= 0:
                continue
            used_before = session.drink_times.get(item, 0)
            restore_ap = entry["restore_ap"]
            if self.drink(
                context,
                item,
                None,
                markers,
                target_box=entry["box"],
                restore_ap=restore_ap,
            ):
                new_restored = self._get_restored_ap(context)
                if stage_ap_cost > 0:
                    cur_consumed = self._get_consumed_ap(context)
                    cur_remaining = ap_goal.remaining_ap_budget(target_ap, cur_consumed)
                    logger.info(
                        f"已使用 1 瓶{ITEM_DISPLAY_NAMES[item]}补充液，恢复 +{restore_ap} 体力，"
                        f"已消耗 {cur_consumed}/{target_ap} 体力（剩余允许消耗 {cur_remaining} 体力，本轮累计补充 {new_restored} 体力）"
                    )
                else:
                    new_progress = max(new_restored, self._get_consumed_ap(context))
                    new_remaining = max(0, target_ap - new_progress)
                    logger.info(
                        f"已使用 1 瓶{ITEM_DISPLAY_NAMES[item]}补充液，恢复 +{restore_ap} 体力，"
                        f"累计进度 {new_progress}/{target_ap} 体力（剩余目标 {new_remaining} 体力）"
                    )
                return True
            # 已发送消耗请求但结果未确认时，立即结束本次补给避免重复消耗。
            if session.drink_times.get(item, 0) > used_before:
                return False

        if is_pre_drink:
            logger.error(
                f"未能成功使用可用体力药（累计已补充 {restored}/{target_ap} 体力），停止本次作战"
            )
        else:
            logger.warning(
                f"未能成功使用可用体力药（累计已补充 {restored}/{target_ap} 体力），结束连刷并返回主页"
            )
        self._close_popup(context, markers, is_pre_drink)
        return False

    def _run_challenge_count(
        self,
        context,
        session,
        target_count: int,
        markers,
        is_pre_drink: bool,
        lang: str | None = None,
    ) -> bool:
        completed = self._get_completed_runs(context)
        restored = self._get_restored_ap(context)

        if target_count <= 0:
            if is_pre_drink:
                logger.error("目标挑战次数为 0，不补充体力并停止本次作战")
            else:
                logger.warning("目标挑战次数为 0，停止补药并返回主页")
            self._close_popup(context, markers, is_pre_drink)
            return False

        if completed >= target_count:
            logger.info(
                f"目标挑战次数已达标（已完成 {completed}/{target_count} 次，累计已补充 {restored} 体力），停止喝药并结束连刷"
            )
            self._close_popup(context, markers, is_pre_drink)
            return False

        if context.tasker.stopping:
            return False

        inventory = self._scan_stamina_dialog(context, lang=lang)
        mini = inventory["Mini"]
        half = inventory["Half"]
        full = inventory["All"]
        total_available_ap = (
            mini["remaining"] * mini["restore_ap"]
            + half["remaining"] * half["restore_ap"]
            + full["remaining"] * full["restore_ap"]
        )
        logger.info(
            f"挑战次数模式（已完成 {completed}/{target_count} 次）："
            f"当前体力药库存 微体力 {mini['remaining']} (+{mini['restore_ap']}) / "
            f"半体力 {half['remaining']} (+{half['restore_ap']}) / "
            f"全体力 {full['remaining']} (+{full['restore_ap']})，"
            f"总计可补充 {total_available_ap} 体力"
        )

        if total_available_ap <= 0:
            if is_pre_drink:
                logger.error(
                    f"三类体力药库存均已耗尽（已完成 {completed}/{target_count} 次），停止本次作战"
                )
            else:
                logger.warning(
                    f"三类体力药库存均已耗尽（已完成 {completed}/{target_count} 次），结束连刷并返回主页"
                )
            self._close_popup(context, markers, is_pre_drink)
            return False

        for item in AP_PRIORITY:
            if context.tasker.stopping:
                return False
            entry = inventory[item]
            if entry["remaining"] <= 0:
                continue
            used_before = session.drink_times.get(item, 0)
            restore_ap = entry["restore_ap"]
            if self.drink(
                context,
                item,
                None,
                markers,
                target_box=entry["box"],
                restore_ap=restore_ap,
            ):
                new_restored = self._get_restored_ap(context)
                logger.info(
                    f"挑战次数模式（已完成 {completed}/{target_count} 次）："
                    f"已使用 1 瓶{ITEM_DISPLAY_NAMES[item]}补充液，恢复 +{restore_ap} 体力"
                    f"（本轮累计补充 {new_restored} 体力）"
                )
                return True
            if session.drink_times.get(item, 0) > used_before:
                return False

        if is_pre_drink:
            logger.error(
                f"未能成功使用可用体力药（已完成 {completed}/{target_count} 次），停止本次作战"
            )
        else:
            logger.warning(
                f"未能成功使用可用体力药（已完成 {completed}/{target_count} 次），结束连刷并返回主页"
            )
        self._close_popup(context, markers, is_pre_drink)
        return False

    def _run_auto_ranpoil(
        self,
        context,
        session,
        param: dict,
        markers,
        is_pre_drink: bool,
    ) -> bool:
        """地城自动使用灯油(DP)：支持无限瓶自动补给，耗尽且 fail_on_ranpoil_empty=True 时失败退出。"""
        auto_use = _parse_bool(param.get("auto_use_ranpoil"), default=False)
        fail_on_empty = _parse_bool(param.get("fail_on_ranpoil_empty"), default=True)

        goal_mode = str(param.get("challenge_goal_mode", "") or "").strip().lower()
        if goal_mode == GOAL_MODE_CHALLENGE_COUNT:
            target_count = _safe_nonneg_int(param.get("challenge_goal_value"), 0)
            completed = self._get_completed_runs(context)
            if target_count > 0 and completed >= target_count:
                logger.info(
                    f"地城挑战次数已达标（已完成 {completed}/{target_count} 次），停止使用灯油"
                )
                self._close_popup(context, markers, is_pre_drink)
                return False

        if not auto_use:
            if is_pre_drink:
                logger.info("地城未开启自动使用灯油，当前 DP 不足，停止本次地城作战")
            else:
                logger.info("地城未开启自动使用灯油，DP 已耗尽，结束连刷并返回主页")
            self._close_popup(context, markers, is_pre_drink)
            return False

        if context.tasker.stopping:
            return False

        used_before = session.drink_times.get("Ranpoil", 0)
        if self.drink(context, "Ranpoil", None, markers):
            used_now = session.drink_times.get("Ranpoil", 0)
            logger.info(f"地城自动使用灯油成功（本轮累计使用 {used_now} 瓶）")
            return True

        if fail_on_empty:
            logger.error(
                f"地城灯油库存不足或已耗尽（累计已使用 {used_before} 瓶），任务失败退出"
            )
        else:
            logger.warning(
                f"地城灯油库存不足或已耗尽（累计已使用 {used_before} 瓶），结束连刷并返回主页"
            )

        if session.drink_times.get("Ranpoil", 0) == used_before:
            self._close_popup(context, markers, is_pre_drink)
        return False

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        prev_ctx = getattr(self, "_active_context", None)
        self._active_context = context
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False

            session = self._session(context)
            param = self._parse_action_param(argv.custom_action_param)
            is_pre_drink = argv.node_name == "Global.AutoCombat.PreDrink"

            # 包含弹窗标题和返回按钮，不能只用道具数量所在的区域判断语言。
            lang = getattr(session, "current_lang", "")
            if lang not in CONFIRM_BACK_MARKERS:
                lang = act_mgr.detect_lang(
                    context, [0, 0, 1070, 595], ignore=session.IGNORE_LIST
                )
            markers = CONFIRM_BACK_MARKERS.get(lang)
            if markers is None:
                logger.error("无法确定补给界面语言")
                return False

            # -1) 地城自动使用灯油 (DP) 契约（优先于挑战目标 AP 模式）
            if "auto_use_ranpoil" in param:
                return self._run_auto_ranpoil(
                    context, session, param, markers, is_pre_drink
                )

            # 0) 挑战目标双模式（consume_ap / challenge_count，与前端契约对齐）
            goal_mode = str(param.get("challenge_goal_mode", "") or "").strip().lower()
            if goal_mode == GOAL_MODE_CHALLENGE_COUNT:
                target_count = _safe_nonneg_int(param.get("challenge_goal_value"), 0)
                if hasattr(session, "challenge_goal_mode"):
                    session.challenge_goal_mode = GOAL_MODE_CHALLENGE_COUNT
                if hasattr(session, "challenge_goal_value"):
                    session.challenge_goal_value = target_count
                return self._run_challenge_count(
                    context, session, target_count, markers, is_pre_drink, lang=lang
                )
            if goal_mode == GOAL_MODE_CONSUME_AP:
                raw_goal = param.get("challenge_goal_value")
                if raw_goal is None or raw_goal == "":
                    raw_goal = param.get("target_ap")
                target_ap = _safe_nonneg_int(raw_goal, 0)
                if hasattr(session, "challenge_goal_mode"):
                    session.challenge_goal_mode = GOAL_MODE_CONSUME_AP
                if hasattr(session, "challenge_goal_value"):
                    session.challenge_goal_value = target_ap
                stage_ap_cost = self._resolve_stage_ap_cost(
                    context, session, param, lang=lang
                )
                return self._run_target_ap(
                    context,
                    session,
                    target_ap,
                    markers,
                    is_pre_drink,
                    lang=lang,
                    stage_ap_cost=stage_ap_cost,
                )

            # 1) 目标补充体力模式（旧版 target_ap 键向后兼容）
            if "target_ap" in param:
                target_ap = _safe_nonneg_int(param.get("target_ap"), 0)
                if hasattr(session, "challenge_goal_mode"):
                    session.challenge_goal_mode = GOAL_MODE_CONSUME_AP
                if hasattr(session, "challenge_goal_value"):
                    session.challenge_goal_value = target_ap
                stage_ap_cost = self._resolve_stage_ap_cost(
                    context, session, param, lang=lang
                )
                return self._run_target_ap(
                    context,
                    session,
                    target_ap,
                    markers,
                    is_pre_drink,
                    lang=lang,
                    stage_ap_cost=stage_ap_cost,
                )

            # 2) 地城灯油 (DP) 模式
            if "Ranpoil" in param:
                dp_limit = {"Ranpoil": _safe_nonneg_int(param.get("Ranpoil"), 0)}
                logger.info(f"灯油(DP) 使用上限: {dp_limit['Ranpoil']}")
                if not context.tasker.stopping:
                    used_before = session.drink_times.get("Ranpoil", 0)
                    if self.drink(context, "Ranpoil", dp_limit, markers):
                        return True
                    if session.drink_times.get("Ranpoil", 0) > used_before:
                        return False
                if is_pre_drink:
                    logger.error("DP 不足且未配置或已用完灯油，停止本次地城作战")
                else:
                    logger.warning("DP 已耗尽（灯油使用已达上限），结束连刷并返回主页")
                self._close_popup(context, markers, is_pre_drink)
                return False

            # 3) 兼容旧配置字段（未配置或无法解析时安全回退为 0；优先按 微 -> 半 -> 全 顺序）
            legacy_limits = {
                item: _safe_nonneg_int(param.get(item, 0), 0) for item in AP_PRIORITY
            }
            if any(legacy_limits.values()):
                priority = param.get("priority")
                if not isinstance(priority, list) or not priority:
                    priority = list(AP_PRIORITY)
                logger.info(f"兼容旧版体力药次数上限: {legacy_limits}")
                for item in priority:
                    if item not in self.DRINK_ITEMS:
                        continue
                    if context.tasker.stopping:
                        return False
                    used_before = session.drink_times.get(item, 0)
                    if self.drink(context, item, legacy_limits, markers):
                        return True
                    if session.drink_times.get(item, 0) > used_before:
                        return False

            return self._run_target_ap(
                context, session, 0, markers, is_pre_drink, lang=lang
            )
        finally:
            self._active_context = prev_ctx
            timeout_mgr.stop_monitoring(argv.node_name)
