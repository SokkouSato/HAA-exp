from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from pathlib import Path
import json
import re
from utils import logger, timeout_mgr, info_share, data_io

try:
    import numpy as np
except (ImportError, ModuleNotFoundError):
    np = None

try:
    from utils import tiny_ocr_ctypes
except (ImportError, ModuleNotFoundError):
    tiny_ocr_ctypes = None

try:
    from utils import ap_goal
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu_ag

    _ag_path = Path(__file__).resolve().parents[2] / "utils" / "ap_goal.py"
    _ag_spec = _ilu_ag.spec_from_file_location("haa_ap_goal", _ag_path)
    ap_goal = _ilu_ag.module_from_spec(_ag_spec)
    _ag_spec.loader.exec_module(ap_goal)


_TEXT_VARIANT_PAIRS = (
    ("（", "("),
    ("）", ")"),
    ("试", "試"),
    ("炼", "煉"),
    ("击", "擊"),
    ("斩", "斬"),
    ("横", "橫"),
    ("无", "無"),
)


def _text_variants(text):
    variants = [text]
    for left, right in _TEXT_VARIANT_PAIRS:
        expanded = []
        for value in variants:
            for candidate in (
                value,
                value.replace(left, right),
                value.replace(right, left),
            ):
                if candidate not in expanded:
                    expanded.append(candidate)
        variants = expanded
    return variants


def normalize_brackets(data):
    """Generate OCR aliases for mixed simplified/traditional text and brackets."""
    if not data:
        return None

    if isinstance(data, list):
        result = []
        for item in data:
            normalized = normalize_brackets(item)
            if normalized is None:
                continue
            values = normalized if isinstance(normalized, list) else [normalized]
            for value in values:
                if value not in result:
                    result.append(value)
        return result

    variants = _text_variants(str(data))
    return variants[0] if len(variants) == 1 else variants


@AgentServer.custom_action("QuestSelect")
class QuestSelect(CustomAction):
    QUEST_ROI = [494, 3, 779, 671]

    def __init__(self):
        super().__init__()
        self.last_len = 0

    @classmethod
    def _recognize_quests(cls, context: Context, expected):
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        return context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": cls.QUEST_ROI,
                            "expected": expected,
                            "order_by": "Vertical",
                        }
                    }
                }
            },
        )

    @classmethod
    def _swipe_list(cls, context: Context, begin, end, end_hold: int = 0):
        param = {"begin": begin, "end": end}
        if end_hold is not None:
            param["end_hold"] = end_hold
        return context.run_action(
            "UtilsSwipe",
            box=cls.QUEST_ROI,
            pipeline_override={"UtilsSwipe": {"action": {"param": param}}},
        )

    @staticmethod
    def _extract_row_ap_cost(
        context: Context,
        ocr_res,
        selected_box,
        lang: str = "cn",
    ) -> int:
        """从当前选定关卡行提取单次消耗体力（优先复用已识别 OCR 结果，缺失时才读当前行）。"""
        box_y = (
            int(selected_box[1])
            if isinstance(selected_box, (list, tuple)) and len(selected_box) >= 4
            else None
        )
        box_h = (
            int(selected_box[3])
            if isinstance(selected_box, (list, tuple)) and len(selected_box) >= 4
            else 40
        )

        # 1) 优先从本轮已执行的 QuestSelect OCR 结果中匹配同一行/相邻文本
        items = (
            (
                getattr(ocr_res, "all_results", None)
                or getattr(ocr_res, "filtered_results", None)
                or []
            )
            if ocr_res is not None
            else []
        )
        best_cost = None
        best_dist = None
        for item in items:
            cost = ap_goal.parse_stage_ap_cost(getattr(item, "text", "") or "")
            if cost is None:
                continue
            ibox = getattr(item, "box", None)
            if box_y is None or not ibox or len(ibox) < 4:
                return cost
            iy_center = ibox[1] + ibox[3] / 2.0
            if (box_y - 15) <= iy_center <= (box_y + box_h + 70):
                dist = abs(iy_center - (box_y + box_h / 2.0))
                if best_dist is None or dist < best_dist:
                    best_dist = dist
                    best_cost = cost
        if best_cost is not None:
            return best_cost

        # 2) 仅当存在真实 1280x720 截图且选定坐标有效时，补一次行级精确读数
        ctrl = getattr(getattr(context, "tasker", None), "controller", None)
        frame = getattr(ctrl, "cached_image", None) if ctrl is not None else None
        if (
            box_y is None
            or np is None
            or not isinstance(frame, np.ndarray)
            or frame.ndim != 3
            or frame.shape != (720, 1280, 3)
            or frame.dtype != np.uint8
        ):
            return 0

        row_y = max(0, box_y - 10)
        row_h = min(720 - row_y, max(85, box_h + 65))
        if lang == "cn" and tiny_ocr_ctypes is not None:
            try:
                engine = tiny_ocr_ctypes.try_get_engine(max_w=560)
                if engine is not None:
                    crop = frame[row_y : row_y + row_h, 720:1060]
                    text, conf = engine.recognize_bgr(crop, width=256, digit_only=False)
                    if conf is not None and float(conf) >= 0.70:
                        cost = ap_goal.parse_stage_ap_cost(text)
                        if cost is not None:
                            return cost
            except Exception:
                pass

        if getattr(getattr(context, "tasker", None), "stopping", False):
            return 0
        row_ocr = context.run_recognition(
            "UtilsOCR",
            frame,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": [494, row_y, 779, row_h],
                            "expected": [""],
                        }
                    }
                }
            },
        )
        row_items = (
            (
                getattr(row_ocr, "all_results", None)
                or getattr(row_ocr, "filtered_results", None)
                or []
            )
            if row_ocr is not None
            else []
        )
        for item in row_items:
            cost = ap_goal.parse_stage_ap_cost(getattr(item, "text", "") or "")
            if cost is not None:
                return cost
        return 0

    @classmethod
    def _record_quest_context(
        cls,
        context: Context,
        folder_name,
        selected_text: str = "",
        selected_box=None,
        ocr_res=None,
    ) -> None:
        resolver = getattr(info_share, "session_for", None)
        session = resolver(context) if callable(resolver) else info_share
        folder_desc = (
            " ".join(folder_name)
            if isinstance(folder_name, list)
            else str(folder_name or "")
        )
        quest_name = f"{folder_desc} {selected_text}".strip()
        if hasattr(session, "current_quest_name"):
            session.current_quest_name = quest_name
        if hasattr(session, "stage_ap_cost"):
            lang = str(getattr(session, "current_lang", "") or "cn")
            cost = cls._extract_row_ap_cost(context, ocr_res, selected_box, lang=lang)
            session.stage_ap_cost = cost
            try:
                resources = data_io.read_app_state("resources", {})
                ap_goal.seed_session_ap_from_resources(session, resources)
            except Exception:
                pass
            rem_ap = getattr(session, "remaining_ap", None)
            upper_ap = ap_goal.safe_nonneg_int(getattr(session, "ap_upper_limit", 0), 0)
            if cost > 0:
                rem_hint = (
                    f"，当前剩余体力 {rem_ap}/{upper_ap}"
                    if rem_ap is not None and upper_ap > 0
                    else (f"，当前剩余体力 {rem_ap}" if rem_ap is not None else "")
                )
                logger.info(f"选关识别到单局消耗体力 {cost} 体力{rem_hint}")

    @staticmethod
    def _click_box(context: Context, box):
        return context.run_action(
            "UtilsClick",
            box,
            pipeline_override={"UtilsClick": {"action": {"param": {"target": box}}}},
        )

    @staticmethod
    def _valid_box(box) -> list[int] | None:
        if not isinstance(box, (list, tuple)) and not hasattr(box, "__getitem__"):
            return None
        try:
            coords = [int(box[i]) for i in range(4)]
        except (TypeError, IndexError, ValueError):
            return None
        if coords[2] <= 0 or coords[3] <= 0:
            return None
        return coords

    @classmethod
    def _row_text_for_result(cls, res, all_results) -> str:
        """合并同一水平行的相邻 OCR 片段（如标题与右侧拆分的 '(3)' 难度后缀）。"""
        base_text = (getattr(res, "text", "") or "").strip()
        rbox = cls._valid_box(getattr(res, "box", None))
        if rbox is None or not all_results:
            return base_text

        rx, ry, _rw, rh = rbox
        ry_center = ry + rh / 2.0
        fragments: list[tuple[int, str]] = []
        for other in all_results:
            otext = (getattr(other, "text", "") or "").strip()
            if not otext:
                continue
            obox = cls._valid_box(getattr(other, "box", None))
            if obox is None:
                continue
            ox, oy, _ow, oh = obox
            oy_center = oy + oh / 2.0
            # 排除左侧目录角标数字（如文件夹图标上的 '3'），仅合并同行及右侧碎片
            if abs(oy_center - ry_center) <= 22.0 and ox >= rx - 15:
                fragments.append((ox, otext))

        if not fragments:
            return base_text
        fragments.sort(key=lambda item: item[0])
        merged = "".join(text for _, text in fragments).strip()
        return merged or base_text

    @classmethod
    def _find_matching_result(cls, ocr_res, difficulty_candidates):
        """优先直接匹配单框文本，未命中时再结合同行 all_results 碎片匹配难度。"""
        filtered = getattr(ocr_res, "filtered_results", None) or []
        if not filtered:
            return None
        all_results = getattr(ocr_res, "all_results", None) or filtered

        for res in filtered:
            res_text = (getattr(res, "text", "") or "").strip()
            if cls._matches_difficulty(res_text, difficulty_candidates):
                return res, res_text

        for res in filtered:
            res_text = (getattr(res, "text", "") or "").strip()
            row_text = cls._row_text_for_result(res, all_results)
            if row_text != res_text and cls._matches_difficulty(
                row_text, difficulty_candidates
            ):
                return res, row_text

        return None

    @staticmethod
    def _matches_difficulty(res_text: str, difficulty_candidates) -> bool:
        normalized_text = normalize_brackets(res_text)
        candidates = (
            normalized_text if isinstance(normalized_text, list) else [normalized_text]
        )
        return any(d in text for text in candidates for d in difficulty_candidates)

    @staticmethod
    def _snapshot_texts(ocr_res) -> tuple:
        results = (
            getattr(ocr_res, "all_results", None)
            or getattr(ocr_res, "filtered_results", None)
            or []
        )
        return tuple((getattr(r, "text", "") or "").strip() for r in results)

    def _scroll_to_top_smart(
        self, context: Context, folder_name, difficulty_candidates, tile_mode: bool
    ):
        """先探测当前视野，未命中再向上回顶；列表停滚或命中目标即提前退出。"""
        max_top_swipes = 3 if tile_mode else 5
        prev_snapshot = None
        for idx in range(max_top_swipes):
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return None
            probe = self._recognize_quests(context, folder_name)
            if tile_mode:
                if getattr(probe, "best_result", None):
                    return probe
            else:
                if self._find_matching_result(probe, difficulty_candidates) is not None:
                    return probe

            snapshot = self._snapshot_texts(probe)
            if idx > 0 and snapshot and snapshot == prev_snapshot:
                logger.info(
                    f"列表已到达顶部（连续两屏内容一致），停止上滑（共 {idx} 次）"
                )
                break
            prev_snapshot = snapshot
            logger.info(f"初始向上滑动定位顶部 ({idx + 1}/{max_top_swipes})...")
            self._swipe_list(
                context, [816, 120, 37, 26], [839, 551, 37, 25], end_hold=0
            )
        return None

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False
            return self._run_impl(context, argv)
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

    @classmethod
    def _consume_ap_budget_allows_enter(cls, context: Context) -> bool:
        """在选关进入前预检 consume_ap 预算：target<=0 或 next_cost>remaining 时警告并跳过。"""
        resolver = getattr(info_share, "session_for", None)
        session = resolver(context) if callable(resolver) else info_share
        goal_mode, target_ap = ap_goal.resolve_challenge_goal(context, session)
        if goal_mode != ap_goal.GOAL_MODE_CONSUME_AP:
            return True
        consumed = ap_goal.safe_nonneg_int(getattr(session, "consumed_ap", 0), 0)
        stage_cost = ap_goal.safe_nonneg_int(getattr(session, "stage_ap_cost", 0), 0)
        should_stop, reason = ap_goal.should_stop_consume_ap(
            target_ap, consumed, stage_cost
        )
        if should_stop:
            logger.warning(reason)
            return False
        return True

    def _select_matched_quest(
        self,
        context: Context,
        folder_name,
        res,
        matched_text: str,
        ocr_res,
    ) -> bool:
        self._record_quest_context(
            context,
            folder_name,
            matched_text,
            selected_box=getattr(res, "box", None),
            ocr_res=ocr_res,
        )
        if not self._consume_ap_budget_allows_enter(context):
            return False
        self._click_box(context, res.box)
        logger.success(f"选定关卡：{matched_text}")
        return True

    def _run_impl(self, context: Context, argv: CustomAction.RunArg) -> bool:
        if not self._consume_ap_budget_allows_enter(context):
            return False
        param = json.loads(argv.custom_action_param)
        logger.debug(f"原始参数: {param}")
        tile_mode = False
        folder_name = normalize_brackets(param.get("name", ""))
        raw_diff = param.get("difficulty", "")
        if isinstance(raw_diff, str):
            m_num = re.fullmatch(r"[nN]\s*(\d+)", raw_diff.strip())
            if m_num:
                n = m_num.group(1)
                raw_diff = [f"（{n}）", f"({n})", raw_diff.strip()]
        difficulty = normalize_brackets(raw_diff)
        difficulty = (
            difficulty + "級" if difficulty in ["初", "中", "上"] else difficulty
        )
        if not difficulty:
            logger.debug("平铺模式")
            tile_mode = True

        logger.debug(f"目标任务名: {folder_name}")
        logger.debug(f"目标难度: {difficulty}")
        difficulty_candidates = (
            difficulty if isinstance(difficulty, list) else [difficulty]
        )
        difficulty_candidates = [
            d for d in difficulty_candidates if isinstance(d, str) and d
        ]
        logger.debug(f"难度候选: {difficulty_candidates}")
        if not folder_name and not difficulty_candidates:
            logger.error("未配置目标关卡名称或难度关键词，跳过盲滑直接返回失败")
            return False

        early_hit = self._scroll_to_top_smart(
            context, folder_name, difficulty_candidates, tile_mode
        )
        if early_hit is not None:
            if tile_mode and getattr(early_hit, "best_result", None):
                return self._select_matched_quest(
                    context,
                    folder_name,
                    early_hit.best_result,
                    getattr(early_hit.best_result, "text", ""),
                    early_hit,
                )
            matched_early = self._find_matching_result(early_hit, difficulty_candidates)
            if matched_early is not None:
                res, matched_text = matched_early
                return self._select_matched_quest(
                    context, folder_name, res, matched_text, early_hit
                )

        i = 0
        prev_empty_snapshot = None
        empty_stall_count = 0
        while i < 30 and not tile_mode:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            logger.debug(f"主循环A 迭代第 {i} 次")
            get_quest = self._recognize_quests(context, folder_name)
            results = getattr(get_quest, "filtered_results", None) or []
            if results:
                prev_empty_snapshot = None
                empty_stall_count = 0
                logger.info(f"识别到的任务: {results}")
            else:
                logger.info("未识别到任何任务")

            if results:
                matched = self._find_matching_result(get_quest, difficulty_candidates)
                if matched is not None:
                    res, matched_text = matched
                    logger.info(
                        f"检查难度匹配: OCR结果='{matched_text}' vs 难度候选={difficulty_candidates} -> 匹配"
                    )
                    return self._select_matched_quest(
                        context, folder_name, res, matched_text, get_quest
                    )

                all_cur = getattr(get_quest, "all_results", None) or results
                for res in results:
                    row_text = self._row_text_for_result(res, all_cur)
                    logger.info(
                        f"检查难度匹配: OCR结果='{row_text}' vs 难度候选={difficulty_candidates} -> 不匹配"
                    )

                logger.info("当前屏幕的所有结果都不匹配")

                # 分组标题比子关卡向左缩进；标题在底部时先滚动会把它移出屏幕。
                if len(results) == 1 and results[0].box[0] <= 700:
                    header = results[0]
                    result_to_expand = header

                    # 标题靠近底部时，先确认子关卡是否已经展开但在屏幕外。
                    if header.box[1] >= 450:
                        logger.info(f"分组标题位于底部，先上滑确认展开状态: {header}")
                        self._swipe_list(
                            context,
                            [933, 603, 24, 18],
                            [927, 460, 30, 24],
                            end_hold=None,
                        )
                        probed_quest = self._recognize_quests(context, folder_name)
                        probed_results = (
                            getattr(probed_quest, "filtered_results", None) or []
                        )
                        if probed_results:
                            probed_match = self._find_matching_result(
                                probed_quest, difficulty_candidates
                            )
                            if probed_match is not None:
                                res, matched_text = probed_match
                                logger.info(
                                    f"上滑探测发现目标难度，直接选择: {matched_text}"
                                )
                                return self._select_matched_quest(
                                    context,
                                    folder_name,
                                    res,
                                    matched_text,
                                    probed_quest,
                                )

                            if not (
                                len(probed_results) == 1
                                and probed_results[0].box[0] <= 700
                            ):
                                logger.info("上滑探测发现子关卡，保留当前展开状态")
                                get_quest = probed_quest
                                results = probed_results
                                result_to_expand = None
                            else:
                                result_to_expand = probed_results[0]
                        else:
                            logger.info("上滑探测未识别到结果，暂不点击标题")
                            result_to_expand = None

                    if result_to_expand is not None:
                        logger.info(
                            f"仅识别到折叠分组标题，点击展开: {result_to_expand}"
                        )
                        self._click_box(context, result_to_expand.box)
                        logger.info("已展开分组，返回重新识别...")
                        i += 1
                        continue

                # 检查是否只识别了1个子关卡（可能是任务被关闭了）
                elif len(results) == 1:
                    logger.info("仅识别1个子关卡，判断是否任务被关闭...")
                    self._swipe_list(
                        context, [927, 460, 30, 24], [933, 603, 24, 18], end_hold=None
                    )
                    get_quest = self._recognize_quests(context, folder_name)
                    after_results = getattr(get_quest, "filtered_results", None) or []
                    if len(after_results) == 1:
                        logger.info("滑动后仍是1个结果，任务确实是关闭的，点击展开...")
                        for res in after_results:
                            self._click_box(context, res.box)
                        logger.info("已点击展开，返回重新识别...")
                    else:
                        logger.info("滑动后结果数增加，说明任务已展开或找到了新任务")
                else:
                    logger.info("识别到多个结果但都不匹配，先向上滑动查找目标...")
                    self.last_len = len(results)
                    self._swipe_list(
                        context, [933, 603, 24, 18], [927, 460, 30, 24], end_hold=None
                    )
                    get_quest = self._recognize_quests(context, folder_name)
                    swipe_match = self._find_matching_result(
                        get_quest, difficulty_candidates
                    )
                    if swipe_match is not None:
                        res, matched_text = swipe_match
                        logger.info(f"滑动后发现目标难度，直接选择: {matched_text}")
                        return self._select_matched_quest(
                            context, folder_name, res, matched_text, get_quest
                        )
                    up_results = getattr(get_quest, "filtered_results", None) or []
                    if self.last_len > len(up_results):
                        logger.info("结果数减少，说明目标已经过了，向下返回...")
                        self._swipe_list(
                            context,
                            [840, 47, 40, 23],
                            [832, 327, 59, 35],
                            end_hold=None,
                        )
                        i += 1
                        continue

                # 继续滑动
                logger.info("向下滑动继续查找...")
                self._swipe_list(
                    context, [839, 551, 37, 25], [816, 120, 37, 26], end_hold=None
                )
            else:
                empty_snapshot = self._snapshot_texts(get_quest)
                if empty_snapshot and empty_snapshot == prev_empty_snapshot:
                    empty_stall_count += 1
                    if empty_stall_count >= 2:
                        logger.info("列表已到达底部且连续未变化，提前结束查找")
                        return False
                else:
                    empty_stall_count = 0
                prev_empty_snapshot = empty_snapshot
                logger.info("未识别到任何任务，向下滑动...")
                self._swipe_list(
                    context, [832, 327, 59, 35], [840, 47, 40, 23], end_hold=None
                )

            i += 1

        while i < 30 and tile_mode:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            logger.debug(f"主循环B 迭代第 {i} 次")
            get_quest = self._recognize_quests(context, folder_name)

            if get_quest and get_quest.best_result:
                return self._select_matched_quest(
                    context,
                    folder_name,
                    get_quest.best_result,
                    getattr(get_quest.best_result, "text", ""),
                    get_quest,
                )
            else:
                logger.info("未识别到任何任务，向下滑动...")
                self._swipe_list(
                    context, [796, 611, 20, 20], [796, 66, 20, 20], end_hold=None
                )

            i += 1

        logger.info("========== 主循环已执行30次，任务失败 ==========")
        return False
