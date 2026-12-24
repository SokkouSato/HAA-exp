from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from enum import Enum
import json
import time
from utils import logger, timeout_mgr, ActionContext


class GoBackState(Enum):
    CAPTURE_AND_INSPECT = "capture_and_inspect"
    WAIT_LOADING = "wait_loading"
    RECONFIRM_AND_CLICK_BACK = "reconfirm_and_click_back"
    DISMISS_MODAL = "dismiss_modal"
    SETTLE_RECHECK = "settle_recheck"
    SUCCEEDED = "succeeded"
    FAILED = "failed"


@AgentServer.custom_action("GoBack")
class GoBack(CustomAction):
    # 返回按钮严格位于左上角 [4..189, 12..100]（右侧紧邻解散队伍按钮），避免覆盖整个主页公告横幅。
    BACK_ROI = [4, 12, 185, 88]
    LOADING_ROI = [9, 572, 522, 148]
    # 与 global.json Global.HomePage 一致的底部高亮黄色「首页」图标区域（1280x720 基准）
    HOMEPAGE_ICON_ROI = (757, 604, 92, 83)
    HOMEPAGE_YELLOW_MIN_PIXELS = 100
    MAX_BACK_CLICKS = 15
    MAX_MODAL_DISMISS_ATTEMPTS = 8
    MAX_SETTLE_RECHECKS = 2
    POST_CLICK_SETTLE_SECONDS = 0.6
    RECONFIRM_SETTLE_SECONDS = 0.25
    BLANK_TRANSITION_RECHECK_SECONDS = 0.35
    ANNOUNCEMENT_KEYWORDS = ("公告", "お知らせ", "notice", "news")
    REVIVE_GUARD_KEYWORDS = (
        "复活",
        "復活",
        "转光石",
        "轉光石",
        "転光石",
        "transient",
        "stone",
    )
    DEFEAT_PROMPT_EXPECTED = [
        "全队已被打倒",
        "全隊已被打倒",
        "已被打倒",
        "全滅しました",
        r"GAME\s*OVER",
        "DEFEAT",
        "转光石",
        "轉光石",
        "転光石",
        r"Transient\s*Stone",
        "复活",
        "復活",
    ]
    DEFEAT_RETREAT_EXPECTED = [
        r"撤退.*",
        r"放弃.*",
        r"放棄.*",
        r"リタイア.*",
        r"あきらめる.*",
        r"Give\s*Up.*",
        r"Retire.*",
        r"Quit.*",
    ]
    SETTLEMENT_RETURN_EXPECTED = [
        "回任务画面",
        "回任務畫面",
        "返回任务画面",
        "クエスト画面",
        "クエスト一覧へ",
        r"Return\s*to\s*Quests?",
        r"To\s*Quests?",
    ]
    TOUCH_SCREEN_EXPECTED = [
        "TOUCH SCREEN",
        "TOUCHSCREEN",
        "TOUCH",
    ]
    GENERIC_DISMISS_EXPECTED = [
        "^关闭$",
        "^關閉$",
        "^閉じる$",
        "^CLOSE$",
        "^Close$",
        "^取消$",
        "^Cancel$",
        "^继续$",
        "^繼續$",
        "^Continue$",
    ]
    MODAL_RECOVERY_NODES = (
        "Global.LoginReward.Ok",
        "Global.LoginReward",
        "Global.LoginReward.Header",
        "Global.AnnouncementShutdown",
        "Global.AnnouncementWebClose",
        "Global.AnnouncementListCollapse",
        "Global.NetworkError",
        "Global.GoHomePage",
    )
    COMBAT_EXIT_RECOVERY_NODES = (
        "Global.AutoCombat.FirstClearBonus",
        "Global.AutoCombat.FirstClearExit",
        "Global.AutoCombat.BackSupport",
    )

    @staticmethod
    def _is_real_image(image) -> bool:
        shape = getattr(image, "shape", None)
        return (
            image is not None
            and isinstance(shape, tuple)
            and len(shape) >= 3
            and shape[0] >= 100
            and shape[1] >= 100
        )

    @classmethod
    def _is_homepage_frame(cls, image) -> bool:
        """基于 BGR 像素快速判定是否已位于主页（底部高亮黄色「首页」图标），避免在主页误点左上角公告横幅。"""
        if not cls._is_real_image(image):
            return False
        img_h, img_w = int(image.shape[0]), int(image.shape[1])
        rx, ry, rw, rh = cls.HOMEPAGE_ICON_ROI
        x1 = max(0, int(rx * img_w / 1280))
        y1 = max(0, int(ry * img_h / 720))
        x2 = min(img_w, int((rx + rw) * img_w / 1280))
        y2 = min(img_h, int((ry + rh) * img_h / 720))
        if x2 <= x1 or y2 <= y1:
            return False
        patch = image[y1:y2, x1:x2]
        # MaaFw cached_image 为 BGR 排列；Global.HomePage 匹配高亮黄 R>=244, G>=237, B<=11
        yellow_mask = (
            (patch[:, :, 2] >= 240) & (patch[:, :, 1] >= 230) & (patch[:, :, 0] <= 20)
        )
        min_pixels = max(
            40,
            int(cls.HOMEPAGE_YELLOW_MIN_PIXELS * (img_w * img_h) / (1280 * 720)),
        )
        return int(yellow_mask.sum()) >= min_pixels

    @classmethod
    def _is_valid_back_hit(cls, back_res) -> bool:
        best = getattr(back_res, "best_result", None)
        if best is None:
            return False
        box = getattr(best, "box", None)
        if not box or len(box) < 4:
            return False
        try:
            x, y, w, h = float(box[0]), float(box[1]), float(box[2]), float(box[3])
        except (TypeError, ValueError):
            return False
        if w <= 0 or h <= 0:
            return False
        cx = x + w / 2.0
        cy = y + h / 2.0
        if not (0.0 <= cx <= 200.0 and 0.0 <= cy <= 110.0):
            return False
        text = getattr(best, "text", None)
        if isinstance(text, str) and text.strip():
            low = text.strip().lower()
            if any(kw in low for kw in cls.ANNOUNCEMENT_KEYWORDS):
                return False
        return True

    @staticmethod
    def _parse_expected(raw_param):
        if isinstance(raw_param, (list, tuple)):
            return list(raw_param)
        if not isinstance(raw_param, str):
            return "返回"
        try:
            return json.loads(raw_param)
        except (TypeError, ValueError):
            return raw_param.strip().strip('"') or "返回"

    @staticmethod
    def _sleep_stoppable(context: Context, seconds: float) -> bool:
        if getattr(getattr(context, "tasker", None), "stopping", False):
            return False
        if seconds > 0:
            time.sleep(seconds)
        return not getattr(getattr(context, "tasker", None), "stopping", False)

    def _recognize_back(self, context: Context, image, expected):
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {"roi": self.BACK_ROI, "expected": expected}
                    }
                }
            },
        )

    def _recognize_loading(self, context: Context, image):
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {"roi": self.LOADING_ROI, "expected": "LOADING"}
                    }
                }
            },
        )

    @staticmethod
    def _is_recognition_hit(res) -> bool:
        if res is None:
            return False
        hit = getattr(res, "hit", None)
        if isinstance(hit, bool):
            return hit
        return getattr(res, "best_result", None) is not None

    @staticmethod
    def _extract_hit_box(res):
        best = getattr(res, "best_result", None)
        box = getattr(best, "box", None) if best is not None else None
        if box is None:
            box = getattr(res, "box", None)
        return box if box is not None else [0, 0, 0, 0]

    def _ocr_box(self, context: Context, image, roi: list[int], expected: list[str]):
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {"param": {"roi": roi, "expected": expected}}
                }
            },
        )

    def _click_box(self, context: Context, box) -> bool:
        action_res = context.run_action(
            "UtilsClick",
            box,
            pipeline_override={"UtilsClick": {"action": {"param": {"target": box}}}},
        )
        return bool(action_res is not None and getattr(action_res, "success", False))

    @classmethod
    def _contains_revive_keyword(cls, text: str) -> bool:
        low = str(text or "").strip().lower()
        return any(kw in low for kw in cls.REVIVE_GUARD_KEYWORDS)

    def _recover_non_home_page(self, context: Context, image):
        """通用页面识别与脱困：处理全灭撤退弹窗、战斗结算页、TOUCH SCREEN 与一般关闭弹窗。"""
        # 1. 全灭/转光石复活弹窗优先处理：绝不点击转光石复活，仅允许点击撤退/放弃。
        defeat_prompt = self._ocr_box(
            context, image, [120, 80, 1040, 420], self.DEFEAT_PROMPT_EXPECTED
        )
        if getattr(defeat_prompt, "best_result", None) is not None:
            retreat_res = self._ocr_box(
                context, image, [160, 280, 960, 400], self.DEFEAT_RETREAT_EXPECTED
            )
            best_retreat = getattr(retreat_res, "best_result", None)
            if best_retreat is not None and getattr(best_retreat, "box", None):
                txt = str(getattr(best_retreat, "text", "") or "")
                if not self._contains_revive_keyword(txt):
                    logger.info(f"GoBack 检测到全灭弹窗，安全点击撤退: {txt}")
                    return "GoBack.DefeatRetreat", self._click_box(
                        context, best_retreat.box
                    )
            logger.warning(
                "GoBack 检测到复活弹窗但未定位撤退按钮，跳过点击以防误耗转光石"
            )
            return None, False

        # 2. 战斗结算页右下角「回任务画面 / Return to Quests / クエスト画面」（绝不点再次挑战）
        settlement_res = self._ocr_box(
            context, image, [960, 540, 320, 180], self.SETTLEMENT_RETURN_EXPECTED
        )
        best_settle = getattr(settlement_res, "best_result", None)
        if best_settle is not None and getattr(best_settle, "box", None):
            logger.info(
                f"GoBack 检测到结算页返回按钮: {getattr(best_settle, 'text', '')}，正在退出结算页"
            )
            return "GoBack.SettlementReturn", self._click_box(context, best_settle.box)

        # 3. 胜利/掉落过场 TOUCH SCREEN
        touch_res = self._ocr_box(
            context, image, [380, 610, 520, 110], self.TOUCH_SCREEN_EXPECTED
        )
        best_touch = getattr(touch_res, "best_result", None)
        if best_touch is not None and getattr(best_touch, "box", None):
            logger.info("GoBack 检测到结算 TOUCH SCREEN，点击继续推进")
            return "GoBack.TouchScreen", self._click_box(context, best_touch.box)

        # 4. 首通奖励 / 绿色退出 / 战友申请取消节点
        for node_name in self.COMBAT_EXIT_RECOVERY_NODES:
            if getattr(getattr(context, "tasker", None), "stopping", False):
                return None, False
            rec = context.run_recognition(node_name, image)
            if not self._is_recognition_hit(rec):
                continue
            action_res = context.run_action(node_name, self._extract_hit_box(rec))
            return node_name, bool(
                action_res is not None and getattr(action_res, "success", False)
            )

        # 5. 常规关闭/取消/继续弹窗（已前置排除转光石复活弹窗）
        dismiss_res = self._ocr_box(
            context, image, [160, 340, 960, 340], self.GENERIC_DISMISS_EXPECTED
        )
        best_dismiss = getattr(dismiss_res, "best_result", None)
        if best_dismiss is not None and getattr(best_dismiss, "box", None):
            txt = str(getattr(best_dismiss, "text", "") or "")
            if not self._contains_revive_keyword(txt):
                logger.info(f"GoBack 检测到可关闭弹窗按钮: {txt}")
                return "GoBack.GenericDismiss", self._click_box(
                    context, best_dismiss.box
                )

        return None, False

    def _dismiss_known_modal(self, context: Context, image):
        for node_name in self.MODAL_RECOVERY_NODES:
            if getattr(getattr(context, "tasker", None), "stopping", False):
                return None, False
            rec = context.run_recognition(node_name, image)
            if not self._is_recognition_hit(rec):
                continue
            if node_name == "Global.NetworkError":
                close_res = context.run_recognition(
                    "Global.GetRidOfNetworkError", image
                )
                if self._is_recognition_hit(close_res):
                    action_res = context.run_action(
                        "Global.GetRidOfNetworkError",
                        self._extract_hit_box(close_res),
                    )
                    return node_name, bool(
                        action_res is not None and getattr(action_res, "success", False)
                    )
                task_res = context.run_task("Global.GetRidOfNetworkError")
                return node_name, bool(
                    task_res is not None
                    and getattr(getattr(task_res, "status", None), "succeeded", False)
                )
            action_res = context.run_action(node_name, self._extract_hit_box(rec))
            return node_name, bool(
                action_res is not None and getattr(action_res, "success", False)
            )
        return self._recover_non_home_page(context, image)

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            param = self._parse_expected(argv.custom_action_param)
            state = GoBackState.CAPTURE_AND_INSPECT
            clicks = 0
            probe_attempt = 0
            loading_logged = False
            modal_attempts = 0
            settle_rechecks = 0
            current_image = None
            real_img = False
            pending_back_res = None

            while state not in (GoBackState.SUCCEEDED, GoBackState.FAILED):
                if state == GoBackState.CAPTURE_AND_INSPECT:
                    if clicks >= self.MAX_BACK_CLICKS:
                        logger.warning("尝试 15 次后仍未返回")
                        state = GoBackState.FAILED
                        continue
                    if context.tasker.stopping or timeout_mgr.check_timeout(
                        argv.node_name
                    ):
                        state = GoBackState.FAILED
                        continue

                    context.tasker.controller.post_screencap().wait()
                    current_image = context.tasker.controller.cached_image
                    real_img = self._is_real_image(current_image)

                    if real_img:
                        # 已到达主页时立即停止，绝不点击与返回按钮重叠的左上角「公告」横幅。
                        if self._is_homepage_frame(current_image):
                            logger.success("返回主页成功")
                            state = GoBackState.SUCCEEDED
                            continue

                        # 实机画面优先检查 LOADING，避免在加载淡出期间误点残留的「返回」坐标。
                        loading_res = self._recognize_loading(context, current_image)
                        if getattr(loading_res, "best_result", None):
                            state = GoBackState.WAIT_LOADING
                            continue

                        back_res = self._recognize_back(context, current_image, param)
                        if self._is_valid_back_hit(back_res):
                            pending_back_res = back_res
                            state = GoBackState.RECONFIRM_AND_CLICK_BACK
                            continue

                        if modal_attempts < self.MAX_MODAL_DISMISS_ATTEMPTS:
                            state = GoBackState.DISMISS_MODAL
                        else:
                            state = GoBackState.SETTLE_RECHECK
                        continue

                    # 兼容非图像占位帧（单元测试场景）
                    back_res = self._recognize_back(context, current_image, param)
                    if self._is_valid_back_hit(back_res):
                        pending_back_res = back_res
                        state = GoBackState.RECONFIRM_AND_CLICK_BACK
                        continue

                    loading_res = self._recognize_loading(context, current_image)
                    if getattr(loading_res, "best_result", None):
                        state = GoBackState.WAIT_LOADING
                        continue

                    logger.success("返回主页成功")
                    state = GoBackState.SUCCEEDED
                    continue

                if state == GoBackState.WAIT_LOADING:
                    # 加载是高频轮询状态，不输出 INFO；跨多次返回/加载也不能刷屏。
                    if not loading_logged:
                        logger.debug("页面加载中，等待完成...")
                        loading_logged = True
                    else:
                        logger.debug("仍在加载，继续等待")
                    if not ActionContext.sleep_probe(context, probe_attempt):
                        state = GoBackState.FAILED
                        continue
                    probe_attempt += 1
                    settle_rechecks = 0
                    state = GoBackState.CAPTURE_AND_INSPECT
                    continue

                if state == GoBackState.RECONFIRM_AND_CLICK_BACK:
                    back_res = pending_back_res
                    pending_back_res = None
                    # 实机点击前做短稳态复核（防 TOCTOU）：避免截到正在淡出回主页的残帧，
                    # 经 UtilsClick pre_wait_freezes 后把过期坐标直接点到主页左上角「公告」横幅上。
                    if real_img:
                        if not self._sleep_stoppable(
                            context, self.RECONFIRM_SETTLE_SECONDS
                        ):
                            state = GoBackState.FAILED
                            continue
                        context.tasker.controller.post_screencap().wait()
                        confirm_image = context.tasker.controller.cached_image
                        if self._is_homepage_frame(confirm_image):
                            logger.success("返回主页成功")
                            state = GoBackState.SUCCEEDED
                            continue
                        confirm_loading = self._recognize_loading(
                            context, confirm_image
                        )
                        if getattr(confirm_loading, "best_result", None):
                            state = GoBackState.WAIT_LOADING
                            continue
                        confirm_back = self._recognize_back(
                            context, confirm_image, param
                        )
                        if not self._is_valid_back_hit(confirm_back):
                            settle_rechecks = 0
                            state = GoBackState.CAPTURE_AND_INSPECT
                            continue
                        back_res = confirm_back

                    result = context.run_action(
                        "UtilsClick",
                        back_res.best_result.box,
                        pipeline_override={
                            "UtilsClick": {
                                "action": {
                                    "param": {"target": back_res.best_result.box}
                                }
                            }
                        },
                    )
                    if result is None or not result.success:
                        state = GoBackState.FAILED
                        continue
                    clicks += 1
                    probe_attempt = 0
                    loading_logged = False
                    settle_rechecks = 0
                    # 点击返回后等待页面过渡，防止 0ms 连点打到刚切出的主页左上角公告横幅。
                    if real_img and not self._sleep_stoppable(
                        context, self.POST_CLICK_SETTLE_SECONDS
                    ):
                        state = GoBackState.FAILED
                        continue
                    state = GoBackState.CAPTURE_AND_INSPECT
                    continue

                if state == GoBackState.DISMISS_MODAL:
                    matched_node, dismissed = self._dismiss_known_modal(
                        context, current_image
                    )
                    if matched_node is not None:
                        modal_attempts += 1
                        if dismissed:
                            logger.debug(f"GoBack 已尝试关闭弹窗节点: {matched_node}")
                            probe_attempt = 0
                            loading_logged = False
                            settle_rechecks = 0
                            if not self._sleep_stoppable(
                                context, self.POST_CLICK_SETTLE_SECONDS
                            ):
                                state = GoBackState.FAILED
                                continue
                            state = GoBackState.CAPTURE_AND_INSPECT
                            continue
                    state = GoBackState.SETTLE_RECHECK
                    continue

                if state == GoBackState.SETTLE_RECHECK:
                    if settle_rechecks < self.MAX_SETTLE_RECHECKS:
                        settle_rechecks += 1
                        if not self._sleep_stoppable(
                            context, self.BLANK_TRANSITION_RECHECK_SECONDS
                        ):
                            state = GoBackState.FAILED
                            continue
                        state = GoBackState.CAPTURE_AND_INSPECT
                    else:
                        logger.warning("未确认返回主页，停止 GoBack 并交由上层恢复")
                        state = GoBackState.FAILED
                    continue

            return state == GoBackState.SUCCEEDED
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)
