from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from pathlib import Path
import re
from utils import (
    logger,
    timeout_mgr,
    data_io,
    act_mgr,
    match_mgr,
    proj_path,
    info_share,
    ActionContext,
)

try:
    import numpy as np
except (ImportError, ModuleNotFoundError):
    np = None

try:
    from utils import avatar_identifier
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu_ai

    _ai_path = Path(__file__).resolve().parents[2] / "utils" / "avatar_identifier.py"
    if _ai_path.is_file():
        _ai_spec = _ilu_ai.spec_from_file_location("haa_avatar_identifier", _ai_path)
        avatar_identifier = _ilu_ai.module_from_spec(_ai_spec)
        _ai_spec.loader.exec_module(avatar_identifier)
    else:
        avatar_identifier = None

try:
    from utils import tiny_ocr_ctypes
except (ImportError, ModuleNotFoundError):
    tiny_ocr_ctypes = None

try:
    from utils.resource_repo import resource_repo
except (ImportError, ModuleNotFoundError):
    resource_repo = None


@AgentServer.custom_action("Formation")
class Formation(CustomAction):
    CHARACTER_GRID_ROI = [20, 110, 1020, 580]
    AR_GRID_ROI = [15, 110, 770, 580]
    TEAM_BTN_ROI = [298, 0, 145, 85]
    TEAM_CLOSE_ROI = [998, 4, 277, 196]
    TEAM_MODAL_STATUS_ROI = [1015, 195, 200, 475]
    TEAM_MODAL_ROW_BTN_ROIS = (
        (1035, 202, 168, 82),
        (1035, 325, 168, 83),
        (1035, 448, 168, 83),
        (1035, 572, 168, 83),
    )
    TEAM_MODAL_SLOT_X = (543, 639, 735, 831, 927)
    TEAM_MODAL_SLOT_W = 88
    TEAM_MODAL_SLOT_H = 88
    TEAM_MODAL_ACTIVE_EXPECTED = ["选择中", "選擇中", "選択中", "Selected"]
    TEAM_BTN_EXPECTED = [
        "选择队伍",
        "队伍选择",
        "^选择$",
        "^队伍$",
        "Select Team",
        "^Select$",
        "^Team$",
        "選擇隊伍",
        "^選擇$",
        "^隊伍$",
        "チーム選択",
        "チーム",
        "^選択$",
        "^チーム$",
    ]

    def __init__(self):
        super().__init__()
        self.DATA_PATH = proj_path.AUTO_COMBAT_DIR
        self.CHAR_DATA = (
            resource_repo.get_char_data() if resource_repo else None
        ) or data_io.read_data(proj_path.CHAR_FILE)
        self.CHAR_LOWSTAR_DATA = (
            resource_repo.get_char_lowstar_data() if resource_repo else None
        ) or data_io.read_data(proj_path.CHAR_LOWSTAR_FILE)
        self.AR_DATA = (
            resource_repo.get_ar_data() if resource_repo else None
        ) or data_io.read_data(proj_path.AR_FILE)
        self.UI_DATA = (
            resource_repo.get_ui_data() if resource_repo else None
        ) or data_io.read_data(proj_path.UI_FILE)
        self.TITLE_ROI = [20, 95, 1035, 55]
        # 解散队伍位于左上角返回按钮右侧，右侧相邻按钮为队伍选择。
        self.DISBAND_ROI = [170, 0, 135, 90]
        self.LOADING_ROI = [9, 572, 522, 148]
        self.SUPPORT_RANK_ROI = [40, 165, 110, 545]
        # 1280x720 编队界面右下角的 TOTAL COST 数值区域。
        # 只读取数值区域，避免把角色卡片上的 9/35、1/30 等等级文本当成队伍消耗。
        self.TEAM_COST_ROI = [1120, 495, 155, 75]
        self.COST_ERROR_ROI = [390, 220, 490, 170]
        self.COST_CONFIRM_ROI = [520, 430, 270, 130]

    @staticmethod
    def _session(context: Context):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    def _detect_lang_once(
        self, context: Context, roi: list[int], ignore: list | None = None
    ) -> str:
        session = self._session(context)
        cached = getattr(session, "current_lang", "")
        if cached in ("jp", "cn", "tw", "en"):
            return cached
        return act_mgr.detect_lang(context, roi, ignore)

    def _ensure_auto_combat_disabled(self, context: Context) -> None:
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        auto_mode = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": [863, 5, 157, 82],
                            "expected": "ON",
                        }
                    }
                }
            },
        )
        if getattr(auto_mode, "best_result", None):
            logger.info("当前已处于自动战斗模式，正在关闭...")
            context.run_action(
                "UtilsClick",
                auto_mode.best_result.box,
                pipeline_override={
                    "UtilsClick": {
                        "action": {"param": {"target": auto_mode.best_result.box}}
                    }
                },
            )
        else:
            logger.info("当前未处于自动战斗模式，无需关闭")
        self._session(context).auto_combat_mode = False

    def _normalize_template_path(self, raw_path):
        return act_mgr.normalize_template_path(raw_path) or ""

    @staticmethod
    def _normalize_character_id(char_id):
        if isinstance(char_id, int):
            return f"{char_id:02d}"
        if char_id is None:
            return ""
        char_id = str(char_id).strip()
        return char_id.zfill(2) if char_id.isdigit() else char_id

    @staticmethod
    def _format_slot_label(pos: int) -> str:
        if pos == 1:
            return "队长位(#1)"
        if pos in (2, 3, 4):
            return f"出战位(#{pos})"
        if pos == 5:
            return "替补位1(#5)"
        if pos == 6:
            return "替补位2(#6)"
        return f"槽位(#{pos})"

    def _format_character_display(self, character: dict) -> str:
        name = str(character.get("name", "")).strip()
        cid = self._normalize_character_id(character.get("id"))
        elem = str(character.get("element", "")).strip()
        if avatar_identifier is not None:
            try:
                cid_int = int(cid) if cid and cid.isdigit() else 0
                label = avatar_identifier.format_character_label(name, cid_int)
                if label:
                    if elem and not cid_int:
                        elem_zh = avatar_identifier.format_element_label(elem)
                        return f"{label}（{elem_zh}）"
                    return label
            except Exception:
                pass
        if cid:
            return f"{name} #{cid}"
        if elem:
            return f"{name} ({elem})"
        return name or "未知角色"

    @staticmethod
    def _normalize_title_boxes(raw_results: list, min_slots: int = 0) -> list:
        """按横坐标排序并合并同一槽位被拆碎的 OCR 文本框；若尾部 SUB 标题因对比度漏检则按槽距补齐。"""
        items = [
            r
            for r in (raw_results or [])
            if getattr(r, "box", None) and len(r.box) == 4
        ]
        items.sort(key=lambda x: x.box[0])
        deduped = []
        for item in items:
            if not deduped:
                deduped.append(item)
                continue
            prev = deduped[-1]
            if abs(item.box[0] - prev.box[0]) < 80:
                prev_is_sup = match_mgr.fuzzy_match(
                    getattr(prev, "text", ""), "SUPPORT"
                )
                cur_is_sup = match_mgr.fuzzy_match(getattr(item, "text", ""), "SUPPORT")
                if cur_is_sup and not prev_is_sup:
                    deduped[-1] = item
                elif not prev_is_sup and getattr(item, "score", 0) > getattr(
                    prev, "score", 0
                ):
                    deduped[-1] = item
            else:
                deduped.append(item)

        target_slots = min(6, max(min_slots, len(deduped)))
        if 2 <= len(deduped) < target_slots:
            gaps = [
                deduped[i + 1].box[0] - deduped[i].box[0]
                for i in range(len(deduped) - 1)
                if 130 <= (deduped[i + 1].box[0] - deduped[i].box[0]) <= 215
            ]
            step = int(round(sum(gaps) / len(gaps))) if gaps else 172
            from types import SimpleNamespace

            # 1) 先在中间漏检的槽位间隔内插值补齐（避免后续 SUPPORT 槽位左移错位）
            filled = [deduped[0]]
            for item in deduped[1:]:
                prev_box = filled[-1].box
                dx = item.box[0] - prev_box[0]
                missing = int(round(dx / step)) - 1
                if missing > 0 and dx >= int(round(step * 1.6)):
                    for m in range(1, missing + 1):
                        if len(filled) >= target_slots:
                            break
                        interp_x = prev_box[0] + int(round(dx * m / (missing + 1)))
                        filled.append(
                            SimpleNamespace(
                                text="MEMBER",
                                box=[interp_x, prev_box[1], prev_box[2], prev_box[3]],
                                score=0.8,
                            )
                        )
                filled.append(item)
            deduped = filled

            # 2) 若头部或尾部仍不足，按步距补齐
            while len(deduped) < target_slots:
                last_box = deduped[-1].box
                next_x = last_box[0] + step
                if next_x > 1060:
                    first_box = deduped[0].box
                    prev_x = first_box[0] - step
                    if prev_x < 10:
                        break
                    deduped.insert(
                        0,
                        SimpleNamespace(
                            text="LEADER",
                            box=[prev_x, first_box[1], first_box[2], first_box[3]],
                            score=0.8,
                        ),
                    )
                    continue
                deduped.append(
                    SimpleNamespace(
                        text="SUB",
                        box=[next_x, last_box[1], last_box[2], last_box[3]],
                        score=0.8,
                    )
                )
        return deduped

    def _get_character_info(self, character):
        """返回角色筛选信息和是否为低星角色。"""
        if not isinstance(character, dict):
            return {}, False

        name = str(character.get("name", "")).strip()
        element = str(character.get("element", "")).strip()
        if element:
            lowstar_data = self.CHAR_LOWSTAR_DATA.get(name, {})
            variant = lowstar_data.get(element, {})
            if not isinstance(variant, dict):
                variant = {}
            info = dict(lowstar_data) if isinstance(lowstar_data, dict) else {}
            info.update(variant)
            info["element"] = element
            if info.get("weapon") == "varies":
                info["weapon"] = variant.get("weapon", "")
            return info, True

        char_id = self._normalize_character_id(character.get("id"))
        char_data = self.CHAR_DATA.get(name, {})
        if not isinstance(char_data, dict):
            return {}, False
        info = char_data.get(char_id, {})
        return (info if isinstance(info, dict) else {}), False

    @staticmethod
    def _path_exists_with_jpg_fallback(candidate: Path) -> bool:
        if candidate.exists():
            return True
        if candidate.suffix.lower() == ".png":
            return candidate.with_suffix(".jpg").exists()
        return False

    def _template_path_exists(self, raw_path):
        normalized_path = self._normalize_template_path(raw_path)
        if not normalized_path:
            return False

        path = Path(normalized_path)
        if path.is_absolute():
            return self._path_exists_with_jpg_fallback(path)

        roots = (
            proj_path.IMAGE_DIR,
            proj_path.RESOURCE_DIR / "base" / "image",
            proj_path.RESOURCE_DIR / "image",
        )
        return any(self._path_exists_with_jpg_fallback(root / path) for root in roots)

    def _validate_team_resources(self, team_data):
        """阻止索引或模板不完整时进入无效编队。"""
        errors = []
        if not self.UI_DATA:
            errors.append(f"缺少 UI 索引: {proj_path.UI_FILE}")

        role_items = [
            (key, value)
            for key, value in team_data.items()
            if key != "community"
            and str(key).upper() != "SUPPORT"
            and isinstance(value, dict)
        ]
        if not role_items:
            return errors

        for role_key, character in role_items:
            name = str(character.get("name", "")).strip()
            info, _ = self._get_character_info(character)
            if not name or not info:
                errors.append(f"{role_key}: 角色索引不存在 ({name})")
                continue

            if not self._template_path_exists(info.get("path")):
                errors.append(f"{role_key}: 角色模板不存在 ({name})")

            element = info.get("element")
            rarity = info.get("rarity")
            weapon = info.get("weapon")
            if self.UI_DATA:
                if not self.UI_DATA.get("element", {}).get(element):
                    errors.append(f"{role_key}: 属性筛选模板不存在 ({element})")
                if not self.UI_DATA.get("rarity", {}).get(str(rarity)):
                    errors.append(f"{role_key}: 稀有度筛选模板不存在 ({rarity})")
                if not self.UI_DATA.get("weapon", {}).get(weapon):
                    errors.append(f"{role_key}: 武器筛选模板不存在 ({weapon})")

            ar_name = character.get("AR")
            if ar_name:
                ar_data = self.AR_DATA.get(ar_name, {})
                if not isinstance(ar_data, dict) or not ar_data.get("path"):
                    errors.append(f"{role_key}: AR 索引不存在 ({ar_name})")
                elif not self._template_path_exists(ar_data.get("path")):
                    errors.append(f"{role_key}: AR 模板不存在 ({ar_name})")

        community = team_data.get("community")
        if community and not self._get_community_template_path(community):
            errors.append(f"工会模板不存在 ({community})")

        return errors

    @staticmethod
    def _normalize_ocr_text(text):
        translation = str.maketrans(
            {
                "編": "编",
                "隊": "队",
                "組": "组",
                "請": "请",
                "減": "减",
                "確": "确",
                "認": "认",
                "過": "过",
                "値": "值",
            }
        )
        normalized = str(text or "").lower().translate(translation)
        return re.sub(r"[\s\u3000，。,.！？!：:；;（）()\"'“”‘’]", "", normalized)

    @classmethod
    def _is_cost_error_text(cls, text):
        normalized = cls._normalize_ocr_text(text)
        if not normalized:
            return False

        chinese_or_japanese = (
            "超" in normalized
            and any(token in normalized for token in ("编队", "编成", "编组"))
            and any(
                token in normalized
                for token in ("消耗", "コスト", "cost", "上限", "最大")
            )
        )
        reduce_cost = "减少" in normalized and any(
            token in normalized for token in ("消耗", "コスト", "cost")
        )
        english = "cost" in normalized and any(
            token in normalized
            for token in ("exceed", "maximum", "limit", "reduce", "over")
        )
        return chinese_or_japanese or reduce_cost or english

    @classmethod
    def _is_confirm_text(cls, text):
        normalized = cls._normalize_ocr_text(text)
        return normalized in {
            "确定",
            "确认",
            "ok",
            "confirm",
            "close",
            "閉じる",
        }

    @staticmethod
    def _parse_team_cost_text(text):
        """解析编队界面上的“当前消耗/最大消耗”，不依赖账号等级。"""
        if not text:
            return None

        normalized = str(text).strip()
        normalized = normalized.replace("／", "/").replace("∕", "/")
        normalized = normalized.replace("丨", "/").replace("|", "/")
        match = re.search(r"(?<!\d)(\d{1,3})\s*/\s*(\d{1,3})(?!\d)", normalized)
        if not match:
            return None

        return int(match.group(1)), int(match.group(2))

    @staticmethod
    def _extract_cost_text_crops(roi_bgr):
        """Extract vertical text bands (bottom-first) from TEAM_COST_ROI via pure NumPy."""
        sub = roi_bgr[::3, ::3].reshape(-1, 3)
        bg = np.partition(sub, sub.shape[0] // 2, axis=0)[sub.shape[0] // 2].astype(
            np.int16
        )
        fg = np.max(np.abs(roi_bgr.astype(np.int16) - bg), axis=2)
        row_ink = fg.max(axis=1)
        peak = int(row_ink.max()) if row_ink.size else 0
        if peak < 35:
            return []
        thr = max(35.0, 0.30 * peak)
        idx = np.flatnonzero(row_ink >= thr)
        if not idx.size:
            return []
        splits = np.flatnonzero(np.diff(idx) > 3) + 1
        h, w = roi_bgr.shape[:2]
        bands = []
        for seg in np.split(idx, splits):
            y0, y1 = int(seg[0]), int(seg[-1]) + 1
            if (y1 - y0) < 8:
                continue
            py0, py1 = max(0, y0 - 4), min(h, y1 + 4)
            col_ink = fg[py0:py1].max(axis=0)
            nz = np.flatnonzero(col_ink >= thr)
            if nz.size:
                px0, px1 = max(0, int(nz[0]) - 6), min(w, int(nz[-1]) + 6)
            else:
                px0, px1 = 0, w
            if (px1 - px0) >= 8:
                bands.append(roi_bgr[py0:py1, px0:px1])
        if not bands:
            return [roi_bgr]
        # Numeric "xx/yy" sits below "TOTAL COST", so check lower bands first.
        return list(reversed(bands))[:3]

    def _read_team_cost_tiny(self, image, engine=None, min_conf: float = 0.70):
        """Try reading TEAM_COST_ROI directly via Tiny DLL (~1.5 ms); returns None on fallback."""
        if (
            np is None
            or not isinstance(image, np.ndarray)
            or image.ndim != 3
            or image.shape != (720, 1280, 3)
            or image.dtype != np.uint8
        ):
            return None
        try:
            x, y, w, h = self.TEAM_COST_ROI
            roi_bgr = image[y : y + h, x : x + w]
            crops = self._extract_cost_text_crops(roi_bgr)
            if not crops:
                return None
            if engine is None:
                if tiny_ocr_ctypes is None:
                    return None
                engine = tiny_ocr_ctypes.try_get_engine(max_w=256)
                if engine is None:
                    return None
            # Check bottom-most band first at W=96 (~1.3 ms); only scan upper bands if needed.
            text, conf = engine.recognize_bgr(crops[0], width=96, digit_only=False)
            if conf is not None and float(conf) >= min_conf:
                cost = self._parse_team_cost_text(text)
                if cost is not None and cost[1] > 0:
                    return cost
            if len(crops) > 1:
                results = engine.recognize_batch_bgr(
                    crops[1:], width=96, digit_only=False
                )
                for text, conf in results:
                    if conf is None or float(conf) < min_conf:
                        continue
                    cost = self._parse_team_cost_text(text)
                    if cost is not None and cost[1] > 0:
                        return cost
        except Exception as exc:
            logger.debug(
                f"Formation TOTAL COST Tiny DLL 直读失败，回退 UtilsOCR: {exc}"
            )
        return None

    def _read_team_cost(self, context, retries=3):
        """从当前编队画面读取动态队伍消耗上限。"""
        for attempt in range(1, retries + 1):
            context.tasker.controller.post_screencap().wait()
            current_image = context.tasker.controller.cached_image
            tiny_cost = self._read_team_cost_tiny(current_image)
            if tiny_cost is not None:
                logger.info(
                    f"动态编队消耗: {tiny_cost[0]}/{tiny_cost[1]} "
                    f"(TinyOCR, 第 {attempt}/{retries} 次读取)"
                )
                return tiny_cost

            result = context.run_recognition(
                "UtilsOCR",
                current_image,
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {
                                "threshold": 0.7,
                                "roi": self.TEAM_COST_ROI,
                                "expected": [""],
                            }
                        }
                    }
                },
            )

            for candidate in result.all_results:
                cost = self._parse_team_cost_text(getattr(candidate, "text", ""))
                if cost:
                    logger.info(
                        f"动态编队消耗: {cost[0]}/{cost[1]} "
                        f"(第 {attempt}/{retries} 次读取)"
                    )
                    return cost

            if attempt < retries:
                if not ActionContext.sleep_probe(context, attempt - 1):
                    break

        logger.warning("未能从编队界面读取动态消耗上限")
        return None

    def _dismiss_cost_error(self, context):
        """仅在确认超限正文存在时关闭弹窗，并返回弹窗是否出现。"""
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        message_result = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "threshold": 0.7,
                            "roi": self.COST_ERROR_ROI,
                            "expected": [""],
                        }
                    }
                }
            },
        )

        message_text = " ".join(
            str(getattr(candidate, "text", ""))
            for candidate in message_result.all_results
        )
        if not self._is_cost_error_text(message_text):
            return False

        confirm_result = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "threshold": 0.7,
                            "roi": self.COST_CONFIRM_ROI,
                            "expected": [""],
                        }
                    }
                }
            },
        )
        confirm_result = next(
            (
                candidate
                for candidate in confirm_result.all_results
                if self._is_confirm_text(getattr(candidate, "text", ""))
            ),
            None,
        )
        if not confirm_result:
            logger.error("检测到编队消耗超限提示，但未识别到确认按钮")
            return True

        confirm_box = getattr(confirm_result, "box", None)
        if not confirm_box or len(confirm_box) < 4:
            logger.error(f"编队消耗超限确认按钮位置无效: {confirm_box}")
            return True

        context.run_action(
            "UtilsClick",
            confirm_box,
            pipeline_override={
                "UtilsClick": {
                    "action": {
                        "param": {
                            "target": confirm_box,
                        }
                    }
                }
            },
        )
        logger.info("已关闭编队消耗超限提示")
        return True

    def _get_community_template_path(self, community):
        """优先使用索引，索引未生成时回退到仓库内的标准工会图片路径。"""
        indexed_path = self._normalize_template_path(
            self.UI_DATA.get("community", {}).get(community, "")
        )
        if indexed_path and self._template_path_exists(indexed_path):
            return indexed_path
        if indexed_path:
            logger.warning(f"工会索引路径不存在: {community} -> {indexed_path}")

        fallback = f"fight/community/community_{community}.png"
        if self._template_path_exists(fallback):
            logger.warning(f"未找到工会索引 {community}，使用标准模板路径: {fallback}")
            return fallback
        return ""

    def _select_community(self, context, community_name):
        community_path = self._get_community_template_path(community_name)
        if not community_path:
            return False
        entered = context.run_task(
            "UtilsFeatureMatch",
            pipeline_override={
                "UtilsFeatureMatch": {
                    "recognition": {
                        "param": {
                            "roi": [1086, 87, 189, 400],
                            "template": "fight/community/community_empty.png",
                        }
                    },
                    "action": {"type": "Click"},
                }
            },
        )
        if not act_mgr.task_succeeded(entered):
            logger.error("无法进入工会选择界面")
            return False
        for _ in range(6):
            for begin, end, timeout in (
                ([970, 642, 70, 27], [961, 39, 88, 22], 10000),
                ([966, 100, 68, 24], [970, 642, 70, 27], 0),
            ):
                if context.tasker.stopping:
                    return False
                selected = context.run_task(
                    "UtilsFeatureMatch",
                    pipeline_override={
                        "UtilsFeatureMatch": {
                            "recognition": {"param": {"template": str(community_path)}},
                            "action": {"type": "Click"},
                            "timeout": timeout,
                        }
                    },
                )
                if act_mgr.task_succeeded(selected):
                    language = self._detect_lang_once(context, [199, 23, 540, 51])
                    marker = {
                        "jp": "設定",
                        "cn": "设定",
                        "tw": "設定",
                        "en": "Activate",
                    }.get(language)
                    if marker is None:
                        logger.error(f"无法识别工会界面语言: {language}")
                        return False
                    confirmed = context.run_task(
                        "UtilsOCR",
                        pipeline_override={
                            "UtilsOCR": {
                                "recognition": {
                                    "param": {
                                        "roi": [403, 624, 348, 96],
                                        "expected": marker,
                                    }
                                },
                                "action": {"type": "Click"},
                            }
                        },
                    )
                    if not act_mgr.task_succeeded(confirmed):
                        logger.error(f"确认工会失败: {community_name}")
                        return False
                    return True
                swiped = context.run_action(
                    "UtilsSwipe",
                    box=[961, 100, 88, 540],
                    pipeline_override={
                        "UtilsSwipe": {
                            "action": {
                                "type": "Swipe",
                                "param": {"begin": begin, "end": end},
                            }
                        }
                    },
                )
                if swiped is None or not swiped.success:
                    logger.error(f"滑动工会列表失败: {community_name}")
                    return False
        logger.error(f"未找到工会: {community_name}")
        return False

    @staticmethod
    def _safe_go_back_home(context: Context) -> None:
        """编队失败后尝试退回主页，避免后续任务卡在编队弹窗；但仍向框架返回 False 标记本任务失败。"""
        try:
            tasker = getattr(context, "tasker", None)
            if tasker is not None and getattr(tasker, "stopping", False):
                return
            run_task = getattr(context, "run_task", None)
            if callable(run_task):
                run_task("Global.GoBackToHomePage")
        except Exception:
            pass

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                self._safe_go_back_home(context)
                return False
            ok = self._run_impl(context, argv)
            if not ok:
                self._safe_go_back_home(context)
            return ok
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

    @staticmethod
    def _normalize_param(raw_param) -> str:
        """规范化编队方案参数，过滤空字符串、空白、null 与空 JSON 对象。"""
        if raw_param is None or isinstance(raw_param, (dict, list, bool)):
            return ""
        text = str(raw_param).strip()
        if not text:
            return ""
        if (text.startswith('"') and text.endswith('"')) or (
            text.startswith("'") and text.endswith("'")
        ):
            text = text[1:-1].strip()
        if text.lower() in ("", "null", "none", "{}"):
            return ""
        return text

    def _has_formation_title(self, context: Context, current_image) -> bool:
        """检查编队槽位标题区是否存在 LEADER / MEMBER / SUPPORT / SUB。"""
        res = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "threshold": 0.7,
                            "roi": self.TITLE_ROI,
                            "expected": [""],
                        }
                    }
                }
            },
        )
        items = (
            (
                getattr(res, "all_results", None)
                or getattr(res, "filtered_results", None)
                or []
            )
            if res
            else []
        )
        for item in items:
            txt = str(getattr(item, "text", "") or "").strip().upper()
            if any(tok in txt for tok in ("LEADER", "SUPPORT", "MEMBER", "SUB")):
                return True
        return False

    def _detect_loading_or_support_screen(
        self, context: Context, current_image
    ) -> tuple[bool, bool]:
        """判断当前画面是否仍在 LOADING 或仍停留在助战选择列表。"""
        loading_res = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": self.LOADING_ROI,
                            "expected": "LOADING",
                        }
                    }
                }
            },
        )
        if loading_res is not None and getattr(loading_res, "best_result", None):
            return True, False

        rank_res = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": self.SUPPORT_RANK_ROI,
                            "expected": ["RANK", "Rank"],
                        }
                    }
                }
            },
        )
        if rank_res is not None and (
            getattr(rank_res, "best_result", None)
            or getattr(rank_res, "filtered_results", None)
        ):
            return False, True
        return False, False

    def _wait_for_formation_ready(self, context: Context, max_probes: int = 6):
        """在解散旧队伍前确认已真正进入编队界面，并尽量提前读取当前队伍消耗。

        返回 (is_ready, pre_cost)：
        - 若成功读到 TOTAL COST，立即可确认已在编队界面，且可用于判断队伍是否已空（cost[0] == 0）；
        - 若仍在 LOADING，按阶梯短等直至进入编队界面；
        - 若仍停留在助战选择界面或始终未进入编队界面，快速失败并明确报错，避免等待 20s 后误报「未找到解散按钮」。
        """
        pre_cost = self._read_team_cost(context, retries=2)
        if pre_cost is not None:
            return True, pre_cost

        support_seen = 0
        for probe_idx in range(max_probes):
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False, None
            context.tasker.controller.post_screencap().wait()
            current_image = context.tasker.controller.cached_image

            is_loading, is_support = self._detect_loading_or_support_screen(
                context, current_image
            )
            if is_loading:
                logger.debug(
                    f"进入编队界面加载中，等待完成... ({probe_idx + 1}/{max_probes})"
                )
                if not ActionContext.sleep_probe(context, probe_idx):
                    return False, None
                pre_cost = self._read_team_cost(context, retries=1)
                if pre_cost is not None:
                    return True, pre_cost
                continue

            if self._has_formation_title(context, current_image):
                return True, None

            if is_support:
                support_seen += 1
                if support_seen >= 2:
                    logger.error(
                        "尚未进入编队界面（当前仍停留在助战选择界面），已中止编队"
                    )
                    return False, None
                if not ActionContext.sleep_probe(context, probe_idx, schedule=(0.35,)):
                    return False, None
                pre_cost = self._read_team_cost(context, retries=1)
                if pre_cost is not None:
                    return True, pre_cost
                continue

            if probe_idx + 1 < max_probes:
                if not ActionContext.sleep_probe(
                    context, probe_idx, schedule=(0.3, 0.4, 0.5)
                ):
                    return False, None
                pre_cost = self._read_team_cost(context, retries=1)
                if pre_cost is not None:
                    return True, pre_cost

        logger.error("尚未进入编队界面（未检测到编队消耗或槽位标题），已中止编队")
        return False, None

    @staticmethod
    def _get_support_target_pos(team_info: dict) -> int:
        for key, val in team_info.items():
            if str(key).upper() == "SUPPORT" and isinstance(val, dict):
                explicit_pos = val.get("position")
                if isinstance(explicit_pos, int) and 1 <= explicit_pos <= 6:
                    return explicit_pos
                if isinstance(explicit_pos, str) and explicit_pos.isdigit():
                    p = int(explicit_pos)
                    if 1 <= p <= 6:
                        return p
        pos = 1
        for key in team_info.keys():
            if key in ["LEADER", "community"]:
                continue
            if str(key).isdigit() and 2 <= int(key) <= 6:
                pos = max(pos + 1, int(key))
                continue
            pos += 1
            if str(key).upper() == "SUPPORT":
                return min(6, max(2, pos))
        return 6

    @staticmethod
    def _build_target_role_map(
        team_info: dict, support_pos_hint: int
    ) -> dict[int, str]:
        role_map: dict[int, str] = {}
        leader_val = team_info.get("LEADER")
        if isinstance(leader_val, dict) and str(leader_val.get("name", "")).strip():
            role_map[1] = "LEADER"
        role_map[support_pos_hint] = "SUPPORT"

        seq_pos = 1
        for key, val in team_info.items():
            if key in ("LEADER", "community") or str(key).upper() == "SUPPORT":
                if str(key).upper() == "SUPPORT":
                    seq_pos = max(seq_pos + 1, support_pos_hint)
                continue
            if not isinstance(val, dict) or not str(val.get("name", "")).strip():
                continue
            key_str = str(key).strip()
            if key_str.isdigit() and 2 <= int(key_str) <= 6:
                target_pos = int(key_str)
                seq_pos = max(seq_pos + 1, target_pos)
            else:
                seq_pos += 1
                while seq_pos in role_map and seq_pos < 6:
                    seq_pos += 1
                target_pos = min(6, seq_pos)
            role_map[target_pos] = key_str
        return role_map

    @staticmethod
    def _build_combat_role_plan(
        target_map: dict[int, str],
        support_source: int | None,
        support_target: int,
        total_slots: int,
    ) -> dict[int, tuple[int, str]]:
        """返回 {当前屏幕槽位 current_pos: (最终逻辑槽位 final_pos, role_key)}，确保空前排不会把替补位前移。"""

        def _runtime_pos_to_final_pos(pos: int) -> int:
            if not support_source or support_source == support_target:
                return pos
            if support_source < support_target:
                if support_source < pos <= support_target:
                    return pos - 1
                return pos
            if support_target <= pos < support_source:
                return pos + 1
            return pos

        plan: dict[int, tuple[int, str]] = {}
        for pos in range(1, total_slots + 1):
            if support_source and pos == support_source:
                continue
            final_pos = _runtime_pos_to_final_pos(pos)
            role_key = target_map.get(final_pos)
            if not role_key or role_key == "SUPPORT":
                continue
            plan[pos] = (final_pos, role_key)
        return plan

    @staticmethod
    def _is_real_nonblank_image(image) -> bool:
        shape = getattr(image, "shape", None)
        if image is None or not isinstance(shape, tuple) or len(shape) < 3:
            return False
        if np is not None and isinstance(image, np.ndarray):
            return float(image.std()) >= 1.0
        return True

    @staticmethod
    def _extract_slot_portrait_crops(image, col_x: int, col_w: int) -> list:
        """从编队槽位卡片区域截取居中正方形头像裁剪块，供 avatar_identifier 快速匹配。"""
        if np is None or not isinstance(image, np.ndarray) or image.ndim < 3:
            return []
        img_h, img_w = image.shape[:2]
        box_size = max(48, min(116, col_w - 24))
        x0 = max(0, min(img_w - box_size, col_x + (col_w - box_size) // 2))
        x1 = min(img_w, x0 + box_size)
        crops = []
        for y0 in (170, 210, 250):
            if y0 + box_size > img_h:
                continue
            crop = image[y0 : y0 + box_size, x0:x1]
            if crop.shape[0] >= 32 and crop.shape[1] >= 32:
                crops.append(crop)
        return crops

    @staticmethod
    def _avatar_v2_ready() -> bool:
        return (
            avatar_identifier is not None
            and hasattr(avatar_identifier, "load_v2_index")
            and avatar_identifier.load_v2_index() is not None
        )

    def _verify_slot_character(
        self, context: Context, current_image, col_x: int, col_w: int, character: dict
    ) -> bool:
        """校验单个编队槽位卡片是否匹配目标角色；优先 avatar_identifier 快识，未确认时回退 TraverseMatch。"""
        if not isinstance(character, dict):
            return False
        expected_name = str(character.get("name", "")).strip().lower()
        if not expected_name:
            return False
        expected_id = self._normalize_character_id(character.get("id"))
        expected_id_int = int(expected_id) if expected_id.isdigit() else 0
        expected_elem = str(character.get("element", "")).strip().lower()

        if self._avatar_v2_ready() and self._is_real_nonblank_image(current_image):
            for crop in self._extract_slot_portrait_crops(current_image, col_x, col_w):
                try:
                    hit = avatar_identifier.identify_avatar_fast(crop)
                except Exception as exc:
                    logger.debug(f"编队槽位 avatar_identifier 校验异常: {exc}")
                    hit = None
                if not hit or not hit.get("matched"):
                    continue
                got_name = str(hit.get("character_name") or "").strip().lower()
                got_id = int(hit.get("character_id") or 0)
                got_elem = str(hit.get("element") or "").strip().lower()
                elem_unknown = bool(hit.get("element_unknown"))
                if got_name != expected_name:
                    continue
                if expected_id_int > 0 and (got_id == 0 or got_id != expected_id_int):
                    continue
                if expected_elem and (elem_unknown or got_elem != expected_elem):
                    continue
                return True

        roi_x = max(1, col_x)
        roi_w = max(20, col_w - (roi_x - col_x))
        slot_roi = [roi_x, 145, roi_w, 440]
        choose_finish = context.run_recognition(
            "TraverseMatch",
            current_image,
            pipeline_override={
                "TraverseMatch": {
                    "recognition": {
                        "type": "Custom",
                        "param": {
                            "custom_recognition": "TraverseMatch",
                            "custom_recognition_param": {
                                "name": expected_name,
                                "id": expected_id,
                                "element": expected_elem,
                                "roi": slot_roi,
                                "single_target": True,
                            },
                        },
                    }
                }
            },
        )
        choose_results = list(getattr(choose_finish, "filtered_results", []) or [])
        if len(choose_results) == 1:
            cand_box = getattr(choose_results[0], "box", None)
            if (
                cand_box
                and len(cand_box) >= 4
                and cand_box[2] >= 20
                and cand_box[3] >= 20
                and not (
                    cand_box[0] == 0
                    and cand_box[1] == 0
                    and cand_box[2] == 1
                    and cand_box[3] == 1
                )
            ):
                return True
        return False

    def _verify_slot_ar(
        self, context: Context, current_image, col_x: int, col_w: int, ar_name: str
    ) -> bool:
        """校验单个编队槽位底部装备的 AR 卡是否与目标一致。"""
        ar_data = self.AR_DATA.get(ar_name, "")
        if not isinstance(ar_data, dict):
            return False
        ar_path = self._normalize_template_path(ar_data.get("path"))
        if not ar_path:
            return False

        if (
            self._avatar_v2_ready()
            and hasattr(avatar_identifier, "identify_ar_fast")
            and self._is_real_nonblank_image(current_image)
            and np is not None
            and isinstance(current_image, np.ndarray)
        ):
            img_h, img_w = current_image.shape[:2]
            x0 = max(0, col_x + 15)
            x1 = min(img_w, col_x + max(40, col_w - 15))
            y0, y1 = 585, min(img_h, 681)
            if x1 - x0 >= 32 and y1 - y0 >= 32:
                try:
                    ar_hit = avatar_identifier.identify_ar_fast(
                        current_image[y0:y1, x0:x1]
                    )
                    if ar_hit and ar_hit.get("matched"):
                        return str(ar_hit.get("ar_key") or "") == ar_name
                except Exception as exc:
                    logger.debug(f"编队槽位 AR 快识异常: {exc}")

        ar_res = context.run_recognition(
            "UtilsFeatureMatch",
            current_image,
            pipeline_override={
                "UtilsFeatureMatch": {
                    "recognition": {
                        "param": {
                            "template": str(ar_path),
                            "roi": [col_x, 585, col_w, 96],
                        }
                    }
                }
            },
        )
        return bool(
            ar_res
            and (getattr(ar_res, "hit", False) or getattr(ar_res, "best_result", None))
        )

    _OCCUPIED_BOTTOM_OCR_RE = re.compile(
        r"(?:^|\b)ar(?:\b|卡|装備|装备|カード)|ar\s*card|\bselect\b|\d+\s*/\s*\d+|^\d{3,6}\s*[↑↓]?$",
        re.IGNORECASE,
    )

    @classmethod
    def _is_occupied_bottom_ocr_text(cls, text: str) -> bool:
        """判断底栏 OCR 文本是否来自真实出战角色（排除空槽位静态标签 Level/S.A.Lv/Skill Lv/HP/ATK）。"""
        norm = str(text or "").strip()
        if not norm:
            return False
        return bool(cls._OCCUPIED_BOTTOM_OCR_RE.search(norm))

    def _check_slot_has_extra_member(
        self, current_image, col_x: int, col_w: int, bottom_ocr_items: list
    ) -> bool:
        """检查预期为空的槽位是否存在多余角色（底栏实装特征 OCR 或头像识别命中）。"""
        for item in bottom_ocr_items:
            box = getattr(item, "box", None)
            if not box or len(box) < 4:
                continue
            cx = box[0] + box[2] / 2
            if col_x <= cx <= col_x + col_w:
                if self._is_occupied_bottom_ocr_text(getattr(item, "text", "")):
                    return True

        if self._avatar_v2_ready() and self._is_real_nonblank_image(current_image):
            for crop in self._extract_slot_portrait_crops(current_image, col_x, col_w):
                if (
                    np is not None
                    and isinstance(crop, np.ndarray)
                    and float(crop.std()) < 20.0
                ):
                    continue
                try:
                    hit = avatar_identifier.identify_avatar_fast(crop)
                    if (
                        hit
                        and hit.get("matched")
                        and float(hit.get("score", 1.0)) >= 0.90
                    ):
                        return True
                except Exception:
                    continue
        return False

    @staticmethod
    def _is_modal_slot_blank_white(crop) -> bool:
        """队伍选择弹窗空槽位呈浅灰白底纹（mean>=195, std<24），纯 NumPy 零开销判空。"""
        return (
            np is not None
            and isinstance(crop, np.ndarray)
            and crop.ndim >= 3
            and crop.size > 0
            and float(crop.mean()) >= 195.0
            and float(crop.std()) < 24.0
        )

    def _is_team_modal_open(self, context: Context) -> tuple[bool, object]:
        capture = context.tasker.controller.post_screencap().wait()
        if hasattr(capture, "status") and not getattr(
            capture.status, "succeeded", True
        ):
            return False, None
        image = context.tasker.controller.cached_image

        close_res = context.run_recognition("Global.TeamSelectClose", image)
        if close_res is not None and getattr(close_res, "hit", False):
            return True, image

        x_res = context.run_recognition(
            "UtilsTemplateMatch",
            image,
            pipeline_override={
                "UtilsTemplateMatch": {
                    "recognition": {
                        "param": {
                            "template": "fight/team_exist.png",
                            "threshold": 0.8,
                            "roi": self.TEAM_CLOSE_ROI,
                        }
                    }
                }
            },
        )
        if x_res is not None and (
            getattr(x_res, "hit", False) or getattr(x_res, "best_result", None)
        ):
            return True, image
        return False, image

    def _open_team_modal_for_check(self, context: Context) -> bool:
        already_open, _ = self._is_team_modal_open(context)
        if already_open:
            return True

        open_res = context.run_task(
            "UtilsOCR",
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "type": "OCR",
                        "param": {
                            "expected": self.TEAM_BTN_EXPECTED,
                            "roi": self.TEAM_BTN_ROI,
                        },
                    },
                    "action": {"type": "Click"},
                    "timeout": 4000,
                }
            },
        )
        if not act_mgr.task_succeeded(open_res):
            return False

        for poll_idx in range(4):
            if not ActionContext.sleep_probe(
                context, poll_idx, schedule=(0.3, 0.35, 0.4)
            ):
                return False
            opened, _ = self._is_team_modal_open(context)
            if opened:
                return True
        return False

    def _close_team_modal_for_check(self, context: Context) -> bool:
        clicks = 0
        for attempt in range(8):
            if getattr(getattr(context, "tasker", None), "stopping", False):
                return False
            capture = context.tasker.controller.post_screencap().wait()
            if hasattr(capture, "status") and not getattr(
                capture.status, "succeeded", True
            ):
                return False
            image = context.tasker.controller.cached_image

            close_res = context.run_recognition("Global.TeamSelectClose", image)
            close_box = None
            if close_res is not None and getattr(close_res, "hit", False):
                close_box = getattr(close_res, "box", None) or getattr(
                    getattr(close_res, "best_result", None), "box", None
                )
            else:
                x_res = context.run_recognition(
                    "UtilsTemplateMatch",
                    image,
                    pipeline_override={
                        "UtilsTemplateMatch": {
                            "recognition": {
                                "param": {
                                    "template": "fight/team_exist.png",
                                    "threshold": 0.8,
                                    "roi": self.TEAM_CLOSE_ROI,
                                }
                            }
                        }
                    },
                )
                if x_res is not None and (
                    getattr(x_res, "hit", False) or getattr(x_res, "best_result", None)
                ):
                    best_x = getattr(x_res, "best_result", None)
                    close_box = getattr(best_x, "box", None) or getattr(
                        x_res, "box", None
                    )

            if not close_box or len(close_box) < 4:
                return True

            if clicks >= 3:
                break
            clicked = context.run_action(
                "UtilsClick",
                list(close_box),
                pipeline_override={
                    "UtilsClick": {"action": {"param": {"target": list(close_box)}}}
                },
            )
            if clicked is None or not getattr(clicked, "success", True):
                return False
            clicks += 1
            if not ActionContext.sleep_probe(context, attempt, schedule=(0.35,)):
                return False
        return False

    def _find_active_modal_row_box(
        self, context: Context, image, lang: str = "cn"
    ) -> list[int] | None:
        """在队伍选择弹窗右侧窄 ROI 内定位「选择中」按钮位置。"""
        if (
            lang == "cn"
            and tiny_ocr_ctypes is not None
            and np is not None
            and isinstance(image, np.ndarray)
            and image.ndim == 3
            and image.shape == (720, 1280, 3)
            and image.dtype == np.uint8
            and self._is_real_nonblank_image(image)
        ):
            try:
                engine = tiny_ocr_ctypes.try_get_engine(max_w=256)
                if engine is not None:
                    crops = [
                        image[y : y + h, x : x + w]
                        for x, y, w, h in self.TEAM_MODAL_ROW_BTN_ROIS
                    ]
                    results = engine.recognize_batch_bgr(
                        crops, width=160, digit_only=False
                    )
                    for roi, (txt, conf) in zip(
                        self.TEAM_MODAL_ROW_BTN_ROIS, results or [], strict=False
                    ):
                        cleaned = str(txt or "").strip()
                        if (
                            conf is not None
                            and float(conf) >= 0.70
                            and "选择中" in cleaned
                        ):
                            return list(roi)
            except Exception as exc:
                logger.debug(
                    f"队伍选择弹窗 TinyOCR 定位选择中失败，回退窄域 OCR: {exc}"
                )

        status_res = context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": self.TEAM_MODAL_STATUS_ROI,
                            "expected": self.TEAM_MODAL_ACTIVE_EXPECTED,
                        }
                    }
                }
            },
        )
        best = getattr(status_res, "best_result", None) if status_res else None
        box = getattr(best, "box", None) if best is not None else None
        if box and len(box) >= 4:
            return [int(box[0]), int(box[1]), int(box[2]), int(box[3])]
        return None

    def _verify_modal_slot_character(
        self,
        context: Context,
        image,
        x0: int,
        y0: int,
        character: dict,
    ) -> bool:
        """在队伍选择弹窗紧凑头像格内校验角色是否与目标一致。"""
        if not isinstance(character, dict):
            return False
        expected_name = str(character.get("name", "")).strip().lower()
        if not expected_name:
            return False
        expected_id = self._normalize_character_id(character.get("id"))
        expected_id_int = int(expected_id) if expected_id.isdigit() else 0
        expected_elem = str(character.get("element", "")).strip().lower()

        w, h = self.TEAM_MODAL_SLOT_W, self.TEAM_MODAL_SLOT_H
        if (
            np is not None
            and isinstance(image, np.ndarray)
            and image.ndim >= 3
            and self._is_real_nonblank_image(image)
        ):
            img_h, img_w = image.shape[:2]
            cx0 = max(0, min(img_w - 1, x0))
            cy0 = max(0, min(img_h - 1, y0))
            cx1 = min(img_w, cx0 + w)
            cy1 = min(img_h, cy0 + h)
            crop = image[cy0:cy1, cx0:cx1]
            if self._is_modal_slot_blank_white(crop):
                return False

            if self._avatar_v2_ready() and crop.shape[0] >= 32 and crop.shape[1] >= 32:
                candidates = []
                if crop.shape[0] >= 40 and crop.shape[1] >= 40:
                    candidates.append(crop[2:-2, 2:-2])
                candidates.append(crop)
                for patch in candidates:
                    try:
                        hit = avatar_identifier.identify_avatar_fast(patch)
                    except Exception as exc:
                        logger.debug(f"队伍弹窗头像识别异常: {exc}")
                        hit = None
                    if not hit or not hit.get("matched"):
                        continue
                    got_name = str(hit.get("character_name") or "").strip().lower()
                    got_id = int(hit.get("character_id") or 0)
                    got_elem = str(hit.get("element") or "").strip().lower()
                    elem_unknown = bool(hit.get("element_unknown"))
                    if got_name != expected_name:
                        continue
                    if expected_id_int > 0 and (
                        got_id == 0 or got_id != expected_id_int
                    ):
                        continue
                    if expected_elem and (elem_unknown or got_elem != expected_elem):
                        continue
                    return True

        slot_roi = [max(1, x0), max(1, y0), w, h]
        choose_finish = context.run_recognition(
            "TraverseMatch",
            image,
            pipeline_override={
                "TraverseMatch": {
                    "recognition": {
                        "type": "Custom",
                        "param": {
                            "custom_recognition": "TraverseMatch",
                            "custom_recognition_param": {
                                "name": expected_name,
                                "id": expected_id,
                                "element": expected_elem,
                                "roi": slot_roi,
                                "single_target": True,
                            },
                        },
                    }
                }
            },
        )
        choose_results = list(getattr(choose_finish, "filtered_results", []) or [])
        if len(choose_results) == 1:
            cand_box = getattr(choose_results[0], "box", None)
            if (
                cand_box
                and len(cand_box) >= 4
                and cand_box[2] >= 20
                and cand_box[3] >= 20
                and not (
                    cand_box[0] == 0
                    and cand_box[1] == 0
                    and cand_box[2] == 1
                    and cand_box[3] == 1
                )
            ):
                return True
        return False

    def _check_modal_slot_has_extra_member(self, image, x0: int, y0: int) -> bool:
        """检查队伍选择弹窗中预期为空的槽位是否存在多余角色头像。"""
        if (
            np is None
            or not isinstance(image, np.ndarray)
            or image.ndim < 3
            or not self._is_real_nonblank_image(image)
        ):
            return False
        img_h, img_w = image.shape[:2]
        cx0 = max(0, min(img_w - 1, x0))
        cy0 = max(0, min(img_h - 1, y0))
        cx1 = min(img_w, cx0 + self.TEAM_MODAL_SLOT_W)
        cy1 = min(img_h, cy0 + self.TEAM_MODAL_SLOT_H)
        crop = image[cy0:cy1, cx0:cx1]
        if (
            crop.size == 0
            or self._is_modal_slot_blank_white(crop)
            or float(crop.std()) < 20.0
        ):
            return False

        if self._avatar_v2_ready():
            patch = (
                crop[2:-2, 2:-2]
                if crop.shape[0] >= 40 and crop.shape[1] >= 40
                else crop
            )
            try:
                hit = avatar_identifier.identify_avatar_fast(patch)
                if hit and hit.get("matched") and float(hit.get("score", 1.0)) >= 0.88:
                    return True
            except Exception:
                pass
        return float(crop.std()) >= 35.0 and float(crop.mean()) < 195.0

    def _is_current_team_matching(
        self,
        context: Context,
        team_data: dict,
        pre_cost: tuple[int, int] | None,
    ) -> bool:
        """先点击队伍选择弹出列表，用极小 ROI 定位「选择中」行及紧凑头像校验当前队伍是否一致。"""
        if pre_cost is not None and pre_cost[0] == 0:
            logger.debug("当前队伍编队消耗为 0，需要重新编队")
            return False

        ctrl = getattr(getattr(context, "tasker", None), "controller", None)
        current_image = (
            getattr(ctrl, "cached_image", None) if ctrl is not None else None
        )
        if not self._is_real_nonblank_image(current_image):
            logger.debug("当前编队截图无效或为空白，回退标准编队流程")
            return False

        support_target_pos = self._get_support_target_pos(team_data)
        target_role_map = self._build_target_role_map(team_data, support_target_pos)
        own_slots = sorted(
            pos for pos, rkey in target_role_map.items() if rkey != "SUPPORT"
        )
        expected_chars = [
            (
                pos,
                team_data.get("LEADER")
                if target_role_map[pos] == "LEADER"
                else team_data.get(target_role_map[pos]),
            )
            for pos in own_slots
        ]
        if not expected_chars or len(expected_chars) > len(self.TEAM_MODAL_SLOT_X):
            logger.debug("目标队伍自有角色数量超出弹窗槽位上限，回退标准编队流程")
            return False

        if not self._open_team_modal_for_check(context):
            logger.debug("未能打开队伍选择弹窗校验同队状态，回退标准编队流程")
            return False

        lang = str(getattr(self._session(context), "current_lang", "") or "cn")
        modal_matched = False
        closed_ok = False
        try:
            active_btn_box = None
            modal_image = None
            max_pages = 4
            for page_idx in range(max_pages):
                if getattr(getattr(context, "tasker", None), "stopping", False):
                    return False
                capture = context.tasker.controller.post_screencap().wait()
                if hasattr(capture, "status") and not getattr(
                    capture.status, "succeeded", True
                ):
                    return False
                modal_image = context.tasker.controller.cached_image
                if not self._is_real_nonblank_image(modal_image):
                    return False

                active_btn_box = self._find_active_modal_row_box(
                    context, modal_image, lang=lang
                )
                if active_btn_box is not None:
                    break

                if page_idx + 1 < max_pages:
                    context.run_action(
                        "UtilsSwipe",
                        box=self.TEAM_MODAL_STATUS_ROI,
                        pipeline_override={
                            "UtilsSwipe": {
                                "action": {
                                    "type": "Swipe",
                                    "param": {
                                        "begin": [450, 560, 10, 10],
                                        "end": [450, 220, 10, 10],
                                    },
                                }
                            }
                        },
                    )
                    if not ActionContext.sleep_probe(context, 0, schedule=(0.35,)):
                        return False

            if active_btn_box is None or modal_image is None:
                logger.debug("队伍选择弹窗中未定位到「选择中」行，回退标准编队流程")
                return False

            img_h = modal_image.shape[0]
            row_cy = int(active_btn_box[1] + active_btn_box[3] // 2)
            row_y0 = max(0, min(img_h - self.TEAM_MODAL_SLOT_H, row_cy - 44))

            for idx, (pos, current_char) in enumerate(expected_chars):
                x0 = self.TEAM_MODAL_SLOT_X[idx]
                if not self._verify_modal_slot_character(
                    context, modal_image, x0, row_y0, current_char
                ):
                    char_disp = (
                        self._format_character_display(current_char)
                        if isinstance(current_char, dict)
                        else str(target_role_map[pos])
                    )
                    logger.info(
                        f"当前队伍{self._format_slot_label(pos)}与目标角色「{char_disp}」不一致，准备重新编队"
                    )
                    return False

            for extra_idx in range(len(expected_chars), len(self.TEAM_MODAL_SLOT_X)):
                x0 = self.TEAM_MODAL_SLOT_X[extra_idx]
                if self._check_modal_slot_has_extra_member(modal_image, x0, row_y0):
                    logger.info("当前队伍存在多余成员，准备重新编队")
                    return False

            modal_matched = True
        finally:
            closed_ok = self._close_team_modal_for_check(context)

        if not modal_matched:
            return False
        if not closed_ok:
            logger.warning("校验同队后关闭队伍选择弹窗失败，回退标准编队流程")
            return False

        # 关闭弹窗后如有配置工会或 AR，再用极轻量特征匹配核对（全程零底栏大面积 OCR）。
        need_post_check = bool(team_data.get("community")) or any(
            isinstance(char_cfg, dict) and char_cfg.get("AR")
            for _, char_cfg in expected_chars
        )
        if not need_post_check:
            return True

        capture = context.tasker.controller.post_screencap().wait()
        if hasattr(capture, "status") and not getattr(
            capture.status, "succeeded", True
        ):
            return False
        formation_image = context.tasker.controller.cached_image
        if not self._is_real_nonblank_image(formation_image):
            return False

        team_community = team_data.get("community")
        if team_community:
            community_path = self._get_community_template_path(team_community)
            if not community_path:
                logger.info(f"目标工会模板「{team_community}」不可用，准备重新编队")
                return False
            comm_res = context.run_recognition(
                "UtilsFeatureMatch",
                formation_image,
                pipeline_override={
                    "UtilsFeatureMatch": {
                        "recognition": {
                            "param": {
                                "roi": [1086, 87, 189, 400],
                                "template": str(community_path),
                            }
                        }
                    }
                },
            )
            if not (
                comm_res
                and (
                    getattr(comm_res, "hit", False)
                    or getattr(comm_res, "best_result", None)
                )
            ):
                logger.info(
                    f"当前队伍工会与目标「{team_community}」不一致，准备重新编队"
                )
                return False

        ar_slots = [
            (pos, char_cfg.get("AR"))
            for pos, char_cfg in expected_chars
            if isinstance(char_cfg, dict) and char_cfg.get("AR")
        ]
        if ar_slots:
            raw_title = context.run_recognition(
                "UtilsOCR",
                formation_image,
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {"threshold": 0.6, "roi": self.TITLE_ROI}
                        }
                    }
                },
            )
            raw_titles = (
                list(getattr(raw_title, "filtered_results", None) or [])
                if raw_title
                else []
            )
            title_results = self._normalize_title_boxes(raw_titles, min_slots=6)
            if len(title_results) < 6:
                return False
            support_source_pos = next(
                (
                    idx + 1
                    for idx, title in enumerate(title_results)
                    if match_mgr.fuzzy_match(title.text, "SUPPORT")
                ),
                None,
            )
            if support_source_pos != support_target_pos:
                logger.info(
                    f"当前队伍助战槽位(#{support_source_pos})与目标(#{support_target_pos})不一致，准备重新编队"
                )
                return False
            img_w = formation_image.shape[1]
            half_w = 82
            for pos, ar_name in ar_slots:
                title = title_results[pos - 1]
                cx = int(title.box[0] + title.box[2] // 2)
                col_x = max(0, cx - half_w)
                col_w = min(img_w - col_x, 2 * half_w)
                if not self._verify_slot_ar(
                    context, formation_image, col_x, col_w, ar_name
                ):
                    logger.info(
                        f"当前队伍{self._format_slot_label(pos)}装备 AR 与目标「{ar_name}」不一致，准备重新编队"
                    )
                    return False

        return True

    def _run_impl(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        ar_list = []
        click_box = [0, 0, 120, 120]
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        param = self._normalize_param(argv.custom_action_param)
        logger.debug(f"目标文件: {param}")
        if not param:
            logger.info("未指定配队方案，沿用当前所选队伍")
            return True
        try:
            raw_data = data_io.find_target_files(self.DATA_PATH, param)
            if not isinstance(raw_data, dict):
                logger.error(f"未找到有效配队文件: {param}")
                return False
            team_data = raw_data.get("team", None)
            logger.debug(f"助战数据: {team_data}")
        except Exception as e:
            logger.error(f"查找目标文件失败: {e}")
            return False
        if not team_data:
            logger.warning("无team数据, 跳过角色选择")
            return True

        own_roles = [
            key
            for key, value in team_data.items()
            if key != "community"
            and str(key).upper() != "SUPPORT"
            and isinstance(value, dict)
            and value.get("name")
        ]
        if not own_roles:
            logger.info("配队未指定自有角色（仅含助战规则），保留当前队伍")
            return True

        resource_errors = self._validate_team_resources(team_data)
        if resource_errors:
            logger.error(
                "编队资源未就绪，未执行解散队伍: " + "; ".join(resource_errors)
            )
            return False

        ready, pre_cost = self._wait_for_formation_ready(context)
        if not ready:
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        if self._is_current_team_matching(context, team_data, pre_cost):
            logger.success(
                f"当前队伍与目标配队一致（{param}），跳过解散与重编，直接选择该队伍进入战斗"
            )
            self._ensure_auto_combat_disabled(context)
            return True

        lang_mode = self._detect_lang_once(
            context,
            [1087, 88, 191, 633],
            ignore=getattr(self._session(context), "IGNORE_LIST", []),
        )
        markers = {
            "jp": [["編成解散", "解散"], "OK", "OK"],
            "cn": [["解散队伍", "解散"], "OK", "确定"],
            "tw": [["解散編組", "解散"], "OK", "OK"],
            "en": [["Disband"], "OK", "OK"],
        }.get(lang_mode)
        if markers is None:
            logger.error("无法确定编队界面语言")
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        # 若当前队伍已为空（TOTAL COST 为 0，助战不占消耗），无需点击可能置灰/无弹窗的解散按钮
        initial_team_cost = None
        if pre_cost is not None and pre_cost[0] == 0:
            logger.info(
                f"当前队伍为空 ({pre_cost[0]}/{pre_cost[1]})，无需解散，直接开始新编组..."
            )
            initial_team_cost = pre_cost
        else:
            # 清除可能存在的旧数据
            logger.info("正在解散旧队伍...")
            disband_result = context.run_task(
                "UtilsOCR",
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {"roi": self.DISBAND_ROI, "expected": markers[0]}
                        },
                        "action": {"type": "Click"},
                        "timeout": 5000,
                    }
                },
            )
            if not act_mgr.task_succeeded(disband_result):
                recheck_cost = self._read_team_cost(context, retries=1)
                if recheck_cost is not None and recheck_cost[0] == 0:
                    logger.info(
                        f"未找到解散按钮但当前队伍已为空 ({recheck_cost[0]}/{recheck_cost[1]})，跳过解散继续编组..."
                    )
                    initial_team_cost = recheck_cost
                else:
                    logger.error("解散旧队伍失败：未找到解散按钮")
                    timeout_mgr.stop_monitoring(argv.node_name)
                    return False
            else:
                disband_result = context.run_task(
                    "UtilsOCR",
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {
                                "param": {
                                    "roi": [261, 401, 748, 218],
                                    "expected": markers[1],
                                }
                            },
                            "action": {"type": "Click"},
                            "timeout": 8000,
                        }
                    },
                )
                if not act_mgr.task_succeeded(disband_result):
                    recheck_cost = self._read_team_cost(context, retries=1)
                    if recheck_cost is not None and recheck_cost[0] == 0:
                        logger.info(
                            f"解散确认未弹出且当前队伍已为空 ({recheck_cost[0]}/{recheck_cost[1]})，继续编组..."
                        )
                        initial_team_cost = recheck_cost
                    else:
                        logger.error("解散旧队伍失败：未找到第一次确认按钮")
                        timeout_mgr.stop_monitoring(argv.node_name)
                        return False
                else:
                    disband_result = context.run_task(
                        "UtilsOCR",
                        pipeline_override={
                            "UtilsOCR": {
                                "recognition": {
                                    "param": {
                                        "roi": [261, 401, 748, 218],
                                        "expected": markers[2],
                                    }
                                },
                                "action": {"type": "Click"},
                                "timeout": 8000,
                            }
                        },
                    )
                    if not act_mgr.task_succeeded(disband_result):
                        logger.error("解散旧队伍失败：未找到完成确认按钮")
                        timeout_mgr.stop_monitoring(argv.node_name)
                        return False
                    logger.info("旧队伍已解散，开始新编组...")

        if initial_team_cost is None:
            initial_team_cost = self._read_team_cost(context)
        if not initial_team_cost:
            logger.error("无法读取账号动态编队消耗，停止编队以避免使用错误上限")
            timeout_mgr.stop_monitoring(argv.node_name)
            return False
        logger.info(
            f"账号当前编队消耗上限为 {initial_team_cost[1]}，"
            "后续按界面实时值校验，不使用固定上限"
        )

        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image

        raw_title = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {"param": {"threshold": 0.75, "roi": self.TITLE_ROI}}
                }
            },
        )
        if raw_title is None:
            logger.error("无法识别编队槽位标题，未继续编队")
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        support_target_pos = self._get_support_target_pos(team_data)
        target_role_map = self._build_target_role_map(team_data, support_target_pos)
        max_required_slot = max(target_role_map.keys(), default=1)

        title_results = self._normalize_title_boxes(
            getattr(raw_title, "filtered_results", []) or [],
            min_slots=max_required_slot,
        )
        raw_title.filtered_results = title_results

        support_source_pos = None
        for idx, title in enumerate(raw_title.filtered_results):
            if match_mgr.fuzzy_match(title.text, "SUPPORT"):
                support_source_pos = idx + 1
                break

        if support_source_pos is None:
            logger.error("未识别到当前 SUPPORT 槽位，未继续编队")
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        combat_role_plan = self._build_combat_role_plan(
            target_role_map,
            support_source_pos,
            support_target_pos,
            len(title_results),
        )

        expected_combat_roles = sum(
            1 for k, v in target_role_map.items() if v != "SUPPORT"
        )
        if len(combat_role_plan) != expected_combat_roles:
            logger.error(
                f"编队槽位识别不完整: 识别到 {len(title_results)} 个槽位，"
                f"需配置角色 {expected_combat_roles} 个（最高槽位 #{max_required_slot}），未继续编队"
            )
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        logger.info(
            f"助战来源位置={support_source_pos}, 助战目标位置={support_target_pos}"
        )
        logger.info(f"战斗角色槽位计划={combat_role_plan}")

        # 按各槽位精确坐标填入角色（包含前排 #1~#4 与替补位 #5~#6）
        for idx, title in enumerate(title_results):
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            lowstar_mode = False
            current_pos = idx + 1
            logger.info(f"当前位置标题: {title.text}")
            logger.info(f"当前序号: {current_pos}")

            # 运行时当前 SUPPORT 槽位始终跳过，留给最后换位处理
            if match_mgr.fuzzy_match(title.text, "SUPPORT"):
                logger.info(f"跳过运行时助战槽位: {current_pos}")
                continue

            planned = combat_role_plan.get(current_pos)
            if not planned:
                logger.info(f"位置 {current_pos} 未配置角色，跳过")
                continue

            final_slot_pos, role_key = planned
            slot_label = self._format_slot_label(final_slot_pos)
            current_char = (
                team_data.get("LEADER")
                if role_key == "LEADER"
                else team_data.get(role_key, None)
            )
            if not current_char:
                logger.info(f"{slot_label} 的角色 {role_key} 缺少队伍数据，跳过")
                continue

            char_display = self._format_character_display(current_char)
            logger.info(f"正在配置 {slot_label}: {char_display} ({current_char})")
            click_box[0] = title.box[0] - 35
            click_box[1] = title.box[1] + 105
            context.run_action(
                "UtilsClick",
                click_box,
                pipeline_override={
                    "UtilsClick": {"action": {"param": {"target": click_box}}}
                },
            )
            current_char_name = current_char.get("name", "")
            current_char_ar = current_char.get("AR", None)
            current_char_id = self._normalize_character_id(current_char.get("id"))
            current_lowchar_element = current_char.get("element", "")
            current_char_info, lowstar_mode = self._get_character_info(current_char)
            current_char_element = current_char_info.get("element", "")
            current_char_rarity = current_char_info.get("rarity", 0)
            current_char_weapon = current_char_info.get("weapon", "")

            logger.info(f"当前角色稀有度: {current_char_rarity}")
            logger.info(f"当前角色属性: {current_char_element}")
            logger.info(f"当前角色武器: {current_char_weapon}")
            if not act_mgr.choose_filter(
                context,
                current_char_element,
                current_char_rarity,
                current_char_weapon,
            ):
                logger.error(f"编队失败：{slot_label}筛选角色「{char_display}」失败")
                timeout_mgr.stop_monitoring(argv.node_name)
                return False

            target_box = None
            max_char_pages = 3
            for page_idx in range(max_char_pages):
                if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                    return False
                context.tasker.controller.post_screencap().wait()
                current_image = context.tasker.controller.cached_image
                choose_finish = context.run_recognition(
                    "TraverseMatch",
                    current_image,
                    pipeline_override={
                        "TraverseMatch": {
                            "recognition": {
                                "type": "Custom",
                                "param": {
                                    "custom_recognition": "TraverseMatch",
                                    "custom_recognition_param": {
                                        "name": current_char_name,
                                        "id": current_char_id,
                                        "element": current_lowchar_element,
                                        "roi": self.CHARACTER_GRID_ROI,
                                        "single_target": True,
                                    },
                                },
                            }
                        }
                    },
                )
                choose_results = list(
                    getattr(choose_finish, "filtered_results", []) or []
                )
                if len(choose_results) == 1:
                    cand_box = choose_results[0].box
                    if (
                        cand_box
                        and len(cand_box) >= 4
                        and cand_box[2] >= 20
                        and cand_box[3] >= 20
                        and not (
                            cand_box[0] == 0
                            and cand_box[1] == 0
                            and cand_box[2] == 1
                            and cand_box[3] == 1
                        )
                    ):
                        target_box = cand_box
                        break

                if page_idx + 1 < max_char_pages:
                    swiped = context.run_action(
                        "UtilsSwipe",
                        box=self.CHARACTER_GRID_ROI,
                        pipeline_override={
                            "UtilsSwipe": {
                                "action": {
                                    "type": "Swipe",
                                    "param": {
                                        "begin": [530, 560, 10, 10],
                                        "end": [530, 180, 10, 10],
                                    },
                                }
                            }
                        },
                    )
                    if swiped is None or not getattr(swiped, "success", True):
                        break

            if not target_box:
                logger.error(
                    f"编队失败：{slot_label}未找到角色「{char_display}」，请确认账号已拥有该角色"
                )
                timeout_mgr.stop_monitoring(argv.node_name)
                return False

            logger.info(f"{char_display} 的目标点击框: {target_box}")
            context.run_action(
                "UtilsClick",
                target_box,
                pipeline_override={
                    "UtilsClick": {"action": {"param": {"target": target_box}}}
                },
            )

            updated_team_cost = self._read_team_cost(context)
            if self._dismiss_cost_error(context):
                logger.error(
                    f"编队失败：{slot_label}角色「{char_display}」触发编队消耗限制，"
                    "请使用更低消耗角色或调整配队方案"
                )
                timeout_mgr.stop_monitoring(argv.node_name)
                return False

            if updated_team_cost and updated_team_cost[0] > updated_team_cost[1]:
                self._dismiss_cost_error(context)
                logger.error(
                    f"编队失败：选入{slot_label}角色「{char_display}」后消耗 "
                    f"{updated_team_cost[0]}/{updated_team_cost[1]} 超出账号上限"
                )
                timeout_mgr.stop_monitoring(argv.node_name)
                return False

            if not updated_team_cost:
                logger.error(
                    f"编队失败：{slot_label}选择角色「{char_display}」后未能返回编队界面，"
                    "该角色可能已在队伍其他位置或账号未拥有该角色"
                )
                timeout_mgr.stop_monitoring(argv.node_name)
                return False

            # 只有角色确认加入队伍后才记录 AR 及对应槽位横坐标，避免后续与 SUPPORT 槽位错位。
            ar_list.append((title.box[0], current_char_ar))

        # 其他槽位填充完成后，再处理 SUPPORT 槽位换位
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        support_title = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {"param": {"threshold": 0.75, "roi": self.TITLE_ROI}}
                }
            },
        )
        support_results = self._normalize_title_boxes(
            getattr(support_title, "filtered_results", []) or [],
            min_slots=max(support_target_pos, len(title_results)),
        )
        if not support_results:
            logger.error("填充角色后无法识别编队槽位标题，未执行 SUPPORT 换位")
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        support_source_pos = None
        support_source_box = None
        for idx, title in enumerate(support_results):
            if match_mgr.fuzzy_match(title.text, "SUPPORT"):
                support_source_pos = idx + 1
                support_source_box = title.box
                break

        if support_source_pos is None or not support_source_box:
            logger.error("填充角色后未识别到 SUPPORT 槽位，未执行换位")
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        if (
            support_source_pos
            and support_source_box
            and support_source_pos != support_target_pos
            and 1 <= support_target_pos <= len(support_results)
        ):
            support_target_box = support_results[support_target_pos - 1].box
            print(
                f"[DEBUG] 填充后移动 SUPPORT: 来源={support_source_pos}, 目标={support_target_pos}"
            )
            context.run_action(
                "UtilsSwipe",
                box=self.TITLE_ROI,
                pipeline_override={
                    "UtilsSwipe": {
                        "action": {
                            "type": "Swipe",
                            "param": {
                                "begin": support_source_box,
                                "end": support_target_box,
                            },
                        }
                    }
                },
            )

        team_community = team_data.get("community")
        if team_community and not self._select_community(context, team_community):
            timeout_mgr.stop_monitoring(argv.node_name)
            return False

        # 选择AR
        if ar_list and not self._select_ar_cards(context, ar_list):
            return False

        self._ensure_auto_combat_disabled(context)
        logger.success(f"队伍编成完成（{param}）")
        return True

    def _select_ar_cards(
        self, context: Context, ar_list: list[tuple[int, str | None]]
    ) -> bool:
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        ar_select = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": [21, 585, 1033, 96],
                            "expected": "AR",
                        }
                    }
                }
            },
        )
        ar_results = list(getattr(ar_select, "filtered_results", []) or [])
        used_ar_indices = set()
        for slot_x, ar in ar_list:
            pos = None
            best_dist = None
            for idx, candidate in enumerate(ar_results):
                if idx in used_ar_indices:
                    continue
                dist = abs(candidate.box[0] - slot_x)
                if best_dist is None or dist < best_dist:
                    best_dist = dist
                    pos = (idx, candidate)
            if pos is None or (best_dist is not None and best_dist > 180):
                logger.warning(f"未定位到槽位 x={slot_x} 对应的 AR 按钮，跳过: {ar}")
                continue
            used_ar_indices.add(pos[0])
            pos = pos[1]
            break_time = 0
            logger.info(f"当前 AR: {ar}")
            logger.info(f"当前 AR 位置: {pos.box}")
            if not ar:
                logger.info("当前角色未指定 AR，保留默认配置")
                continue
            current_ar_data = self.AR_DATA.get(ar, "")
            if not isinstance(current_ar_data, dict):
                logger.error(f"AR 索引数据无效: {ar}")
                continue
            current_ar_rarity = current_ar_data.get("rarity", 0)
            ar_path = self._normalize_template_path(current_ar_data.get("path"))
            if not ar_path:
                logger.error(f"AR 模板路径无效: {ar}")
                continue
            context.run_action(
                "UtilsClick",
                pos.box,
                pipeline_override={
                    "UtilsClick": {"action": {"param": {"target": pos.box}}}
                },
            )
            if not act_mgr.choose_filter(
                context, rarity=current_ar_rarity, AR_mode=True
            ):
                logger.error(f"编队失败：筛选 AR 卡「{ar}」失败")
                return False
            while True:
                if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                    return False
                context.tasker.controller.post_screencap().wait()
                current_image = context.tasker.controller.cached_image
                choose_ar = context.run_recognition(
                    "UtilsFeatureMatch",
                    current_image,
                    pipeline_override={
                        "UtilsFeatureMatch": {
                            "recognition": {
                                "param": {
                                    "template": str(ar_path),
                                    "roi": self.AR_GRID_ROI,
                                }
                            },
                        }
                    },
                )
                logger.info(f"AR 选择结果: {choose_ar}")
                if not choose_ar.best_result:
                    logger.warning(f"选择 AR 失败: {ar}，正在重试...")
                    break_time += 1
                    context.run_action(
                        "UtilsSwipe",
                        box=[783, 74, 140, 500],
                        pipeline_override={
                            "UtilsSwipe": {
                                "action": {
                                    "type": "Swipe",
                                    "param": {
                                        "begin": [803, 418, 10, 10],
                                        "end": [803, 74, 10, 10],
                                    },
                                }
                            }
                        },
                    )
                    if break_time >= 20:
                        logger.warning(
                            f"未找到 AR 卡「{ar}」，请确认账号已拥有该 AR 卡，已跳过装备"
                        )
                        context.run_action(
                            "UtilsClick",
                            [30, 30, 40, 40],
                            pipeline_override={
                                "UtilsClick": {
                                    "action": {"param": {"target": [30, 30, 40, 40]}}
                                }
                            },
                        )
                        break
                else:
                    for click_idx in range(2):
                        context.run_action(
                            "UtilsClick",
                            choose_ar.best_result.box,
                            pipeline_override={
                                "UtilsClick": {
                                    "action": {
                                        "param": {"target": choose_ar.best_result.box}
                                    }
                                }
                            },
                        )
                        if not ActionContext.sleep_probe(context, click_idx):
                            return False
                    break
        return True
