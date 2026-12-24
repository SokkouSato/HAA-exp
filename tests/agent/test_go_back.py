"""Replay loading -> dungeon list -> home at the real GoBack action boundary."""

from contextlib import redirect_stdout
import io
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import numpy as np

from agent_modules import load_agent_module


def _make_bgr_frame(*, homepage: bool = False) -> np.ndarray:
    img = np.zeros((720, 1280, 3), dtype=np.uint8)
    if homepage:
        img[620:670, 770:830] = (4, 248, 252)
    return img


class RealFrameScreen:
    def __init__(
        self, frames, *, recognitions=None, action_transitions=None, action_success=True
    ):
        self.frames = list(frames)
        self.frame_idx = 0
        self.recognitions = recognitions or {}
        self.action_transitions = action_transitions or {}
        self.action_success = action_success
        self.recognized_entries = []
        self.actions = []
        self.tasks = []
        self.controller = SimpleNamespace(
            post_screencap=self.capture, cached_image=None
        )
        self.tasker = SimpleNamespace(controller=self.controller, stopping=False)

    def capture(self):
        idx = min(self.frame_idx, len(self.frames) - 1)
        self.controller.cached_image = self.frames[idx]
        if self.frame_idx < len(self.frames) - 1:
            self.frame_idx += 1
        return Mock()

    def run_recognition(self, entry, image, pipeline_override=None):
        self.recognized_entries.append(entry)
        handler = self.recognitions.get(entry)
        if callable(handler):
            return handler(image, pipeline_override)
        return SimpleNamespace(best_result=None, hit=False)

    def run_action(
        self, entry, box=(0, 0, 0, 0), reco_detail="", pipeline_override=None
    ):
        self.actions.append((entry, box))
        transition = self.action_transitions.get(entry)
        if callable(transition):
            transition(self)
        return SimpleNamespace(success=self.action_success)

    def run_task(self, entry, pipeline_override=None):
        self.tasks.append(entry)
        transition = self.action_transitions.get(entry)
        if callable(transition):
            transition(self)
        return SimpleNamespace(status=SimpleNamespace(succeeded=self.action_success))


class ReturnScreen:
    def __init__(self, loading_frames=2, stuck_back=False):
        self.loading_frames = loading_frames
        self.stuck_back = stuck_back
        self.screen = "loading" if loading_frames else "dungeon-list"
        self.back_checked_on = []
        self.clicked = 0
        self.controller = SimpleNamespace(
            post_screencap=self.capture, cached_image=None
        )
        self.tasker = SimpleNamespace(controller=self.controller, stopping=False)

    def capture(self):
        self.controller.cached_image = self.screen
        if self.screen == "loading":
            self.loading_frames -= 1
            if self.loading_frames == 0:
                self.screen = "dungeon-list"
        return Mock()

    def run_recognition(self, entry, image, pipeline_override):
        expected = pipeline_override[entry]["recognition"]["param"]["expected"]
        if expected == "LOADING":
            hit = image == "loading"
        else:
            self.back_checked_on.append(image)
            hit = image == "dungeon-list"
        return SimpleNamespace(
            best_result=SimpleNamespace(box=[32, 45, 64, 36]) if hit else None
        )

    def run_action(self, *args, **kwargs):
        self.clicked += 1
        if not self.stuck_back:
            self.screen = "home"
        return SimpleNamespace(success=True)


class GoBackTests(unittest.TestCase):
    def setUp(self):
        self.module = load_agent_module("agent/custom/action/go_back.py")
        self.argv = SimpleNamespace(
            node_name="Global.GoBackToHomePage", custom_action_param='"返回"'
        )

    def run_action(self, screen):
        with patch.object(self.module.time, "sleep"), redirect_stdout(io.StringIO()):
            return self.module.GoBack().run(screen, self.argv)

    def test_rechecks_back_after_loading_disappears(self):
        screen = ReturnScreen(loading_frames=4)
        self.assertTrue(self.run_action(screen))
        self.assertIn("dungeon-list", screen.back_checked_on)
        self.assertEqual(screen.clicked, 1)
        self.assertEqual(screen.screen, "home")
        # LOADING 是高频轮询状态，所有提示均走 DEBUG，INFO 只保留最终返回结果。
        loading_infos = [
            call
            for call in self.module.logger.info.call_args_list
            if call.args and "加载" in str(call.args[0])
        ]
        self.assertEqual(loading_infos, [])
        loading_debugs = [
            call
            for call in self.module.logger.debug.call_args_list
            if call.args and "加载" in str(call.args[0])
        ]
        self.assertTrue(loading_debugs)

    def test_direct_return_still_works(self):
        screen = ReturnScreen(loading_frames=0)
        self.assertTrue(self.run_action(screen))
        self.assertEqual(screen.clicked, 1)

    def test_loading_checks_timeout_and_cleans_up(self):
        screen = ReturnScreen(loading_frames=20)
        self.module.timeout_mgr.check_timeout.side_effect = [False, False, True]
        self.assertFalse(self.run_action(screen))
        self.assertEqual(screen.clicked, 0)
        self.module.timeout_mgr.stop_monitoring.assert_called_once_with(
            self.argv.node_name
        )

    def test_cancelled_task_does_not_click(self):
        screen = ReturnScreen(loading_frames=0)
        screen.tasker.stopping = True
        self.assertFalse(self.run_action(screen))
        self.assertEqual(screen.clicked, 0)

    def test_stuck_back_button_is_bounded(self):
        screen = ReturnScreen(loading_frames=0, stuck_back=True)
        self.assertFalse(self.run_action(screen))
        self.assertEqual(screen.clicked, 15)

    def test_real_frame_unrecognized_blocking_modal_returns_false_with_zero_clicks(
        self,
    ):
        modal_frame = _make_bgr_frame(homepage=False)
        screen = RealFrameScreen([modal_frame])
        with (
            patch.object(self.module.time, "sleep") as sleep_mock,
            redirect_stdout(io.StringIO()),
        ):
            ok = self.module.GoBack().run(screen, self.argv)
        self.assertFalse(ok)
        self.assertEqual(screen.actions, [])
        # Must probe known global modals and run bounded settle rechecks even when clicks == 0.
        for modal_node in self.module.GoBack.MODAL_RECOVERY_NODES:
            self.assertIn(modal_node, screen.recognized_entries)
        self.assertEqual(
            sleep_mock.call_count,
            self.module.GoBack.MAX_SETTLE_RECHECKS,
        )
        self.module.timeout_mgr.stop_monitoring.assert_called_once_with(
            self.argv.node_name
        )

    def test_real_frame_back_click_followed_by_unrecognized_modal_returns_false(self):
        sub_frame = _make_bgr_frame(homepage=False)
        modal_frame = _make_bgr_frame(homepage=False)
        # initial sub -> reconfirm sub -> post-click unrecognized modal
        screen = RealFrameScreen(
            [sub_frame, sub_frame, modal_frame],
            recognitions={
                "UtilsOCR": lambda image, override: (
                    SimpleNamespace(
                        best_result=SimpleNamespace(box=[32, 45, 64, 36], text="返回")
                    )
                    if image is sub_frame
                    and override["UtilsOCR"]["recognition"]["param"]["expected"]
                    != "LOADING"
                    else SimpleNamespace(best_result=None)
                )
            },
        )
        self.assertFalse(self.run_action(screen))
        self.assertEqual([a[0] for a in screen.actions], ["UtilsClick"])

    def test_real_frame_blank_transition_recovers_to_homepage_during_settle_recheck(
        self,
    ):
        blank_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        screen = RealFrameScreen([blank_frame, home_frame])
        with (
            patch.object(self.module.time, "sleep") as sleep_mock,
            redirect_stdout(io.StringIO()),
        ):
            ok = self.module.GoBack().run(screen, self.argv)
        self.assertTrue(ok)
        self.assertEqual(screen.actions, [])
        self.assertEqual(
            [c.args[0] for c in sleep_mock.call_args_list],
            [self.module.GoBack.BLANK_TRANSITION_RECHECK_SECONDS],
        )

    def test_real_frame_dismisses_known_modal_and_confirms_homepage(self):
        modal_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        screen = RealFrameScreen(
            [modal_frame],
            recognitions={
                "Global.LoginReward.Ok": lambda image, _override: (
                    SimpleNamespace(
                        hit=True, best_result=SimpleNamespace(box=[540, 420, 180, 70])
                    )
                    if image is modal_frame
                    else SimpleNamespace(hit=False, best_result=None)
                ),
            },
            action_transitions={
                "Global.LoginReward.Ok": lambda s: s.frames.__setitem__(0, home_frame),
            },
        )
        self.assertTrue(self.run_action(screen))
        self.assertEqual(
            screen.actions, [("Global.LoginReward.Ok", [540, 420, 180, 70])]
        )

    def test_real_frame_dismisses_network_error_modal_and_confirms_homepage(self):
        error_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        screen = RealFrameScreen(
            [error_frame],
            recognitions={
                "Global.NetworkError": lambda image, _override: (
                    SimpleNamespace(
                        hit=True, best_result=SimpleNamespace(box=[400, 300, 480, 60])
                    )
                    if image is error_frame
                    else SimpleNamespace(hit=False, best_result=None)
                ),
                "Global.GetRidOfNetworkError": lambda image, _override: (
                    SimpleNamespace(
                        hit=True, best_result=SimpleNamespace(box=[560, 460, 160, 60])
                    )
                    if image is error_frame
                    else SimpleNamespace(hit=False, best_result=None)
                ),
            },
            action_transitions={
                "Global.GetRidOfNetworkError": lambda s: s.frames.__setitem__(
                    0, home_frame
                ),
            },
        )
        self.assertTrue(self.run_action(screen))
        self.assertEqual(
            screen.actions, [("Global.GetRidOfNetworkError", [560, 460, 160, 60])]
        )

    def test_real_frame_persistent_modal_is_bounded_and_returns_false(self):
        modal_frame = _make_bgr_frame(homepage=False)
        screen = RealFrameScreen(
            [modal_frame],
            recognitions={
                "Global.AnnouncementShutdown": lambda _image, _override: (
                    SimpleNamespace(
                        hit=True, best_result=SimpleNamespace(box=[540, 560, 180, 60])
                    )
                ),
            },
        )
        self.assertFalse(self.run_action(screen))
        self.assertEqual(
            len(screen.actions),
            self.module.GoBack.MAX_MODAL_DISMISS_ATTEMPTS,
        )

    def test_real_frame_loading_then_back_click_then_homepage_confirmation(self):
        loading_frame = _make_bgr_frame(homepage=False)
        sub_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        screen = RealFrameScreen(
            [loading_frame, sub_frame, sub_frame, home_frame],
            recognitions={
                "UtilsOCR": lambda image, override: (
                    SimpleNamespace(
                        best_result=SimpleNamespace(
                            box=[30, 620, 120, 30], text="LOADING"
                        )
                    )
                    if image is loading_frame
                    and override["UtilsOCR"]["recognition"]["param"]["expected"]
                    == "LOADING"
                    else (
                        SimpleNamespace(
                            best_result=SimpleNamespace(
                                box=[32, 45, 64, 36], text="返回"
                            )
                        )
                        if image is sub_frame
                        and override["UtilsOCR"]["recognition"]["param"]["expected"]
                        != "LOADING"
                        else SimpleNamespace(best_result=None)
                    )
                )
            },
        )
        self.assertTrue(self.run_action(screen))
        self.assertEqual([a[0] for a in screen.actions], ["UtilsClick"])

    def test_real_frame_recovers_from_settlement_page_via_return_to_quests_not_replay(
        self,
    ):
        settlement_frame = _make_bgr_frame(homepage=False)
        quest_list_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        state = {"stage": "settlement"}

        def recognize_ocr(image, override):
            expected = override["UtilsOCR"]["recognition"]["param"]["expected"]
            if isinstance(expected, str):
                expected = [expected]
            if state["stage"] == "settlement":
                if any("回任务画面" in pat for pat in expected):
                    return SimpleNamespace(
                        best_result=SimpleNamespace(
                            box=[1030, 605, 210, 75], text="回任务画面"
                        )
                    )
                return SimpleNamespace(best_result=None)
            if state["stage"] == "quest_list":
                if any("返回" in pat for pat in expected):
                    return SimpleNamespace(
                        best_result=SimpleNamespace(box=[32, 45, 64, 36], text="返回")
                    )
                return SimpleNamespace(best_result=None)
            return SimpleNamespace(best_result=None)

        screen = RealFrameScreen(
            [settlement_frame], recognitions={"UtilsOCR": recognize_ocr}
        )

        def on_click(s):
            box = s.actions[-1][1]
            if list(box) == [1030, 605, 210, 75]:
                state["stage"] = "quest_list"
                s.frames[0] = quest_list_frame
            elif list(box) == [32, 45, 64, 36]:
                state["stage"] = "home"
                s.frames[0] = home_frame

        screen.action_transitions["UtilsClick"] = on_click
        self.assertTrue(self.run_action(screen))
        self.assertEqual(
            [list(a[1]) for a in screen.actions],
            [[1030, 605, 210, 75], [32, 45, 64, 36]],
        )

    def test_real_frame_recovers_from_touch_screen_then_settlement_to_home(self):
        touch_frame = _make_bgr_frame(homepage=False)
        settlement_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        state = {"stage": "touch"}

        def recognize_ocr(image, override):
            expected = override["UtilsOCR"]["recognition"]["param"]["expected"]
            if isinstance(expected, str):
                expected = [expected]
            if state["stage"] == "touch" and any("TOUCH" in pat for pat in expected):
                return SimpleNamespace(
                    best_result=SimpleNamespace(
                        box=[480, 640, 260, 45], text="TOUCH SCREEN"
                    )
                )
            if state["stage"] == "settlement" and any(
                "回任务画面" in pat for pat in expected
            ):
                return SimpleNamespace(
                    best_result=SimpleNamespace(
                        box=[1030, 605, 210, 75], text="回任务画面"
                    )
                )
            return SimpleNamespace(best_result=None)

        screen = RealFrameScreen(
            [touch_frame], recognitions={"UtilsOCR": recognize_ocr}
        )

        def on_click(s):
            box = s.actions[-1][1]
            if list(box) == [480, 640, 260, 45]:
                state["stage"] = "settlement"
                s.frames[0] = settlement_frame
            elif list(box) == [1030, 605, 210, 75]:
                state["stage"] = "home"
                s.frames[0] = home_frame

        screen.action_transitions["UtilsClick"] = on_click
        self.assertTrue(self.run_action(screen))
        self.assertEqual(len(screen.actions), 2)

    def test_real_frame_defeat_modal_clicks_retreat_never_transient_stone_revive(self):
        defeat_frame = _make_bgr_frame(homepage=False)
        home_frame = _make_bgr_frame(homepage=True)
        state = {"stage": "defeat"}

        def recognize_ocr(image, override):
            expected = override["UtilsOCR"]["recognition"]["param"]["expected"]
            if isinstance(expected, str):
                expected = [expected]
            if state["stage"] == "defeat":
                if any("全队已被打倒" in pat for pat in expected):
                    return SimpleNamespace(
                        best_result=SimpleNamespace(
                            box=[320, 210, 620, 40],
                            text="我方全队已被打倒。要使用转光石复活吗？",
                        )
                    )
                if any("撤退" in pat for pat in expected):
                    return SimpleNamespace(
                        best_result=SimpleNamespace(
                            box=[440, 455, 360, 45], text="撤退（将失去AP）"
                        )
                    )
            return SimpleNamespace(best_result=None)

        screen = RealFrameScreen(
            [defeat_frame], recognitions={"UtilsOCR": recognize_ocr}
        )

        def on_click(s):
            state["stage"] = "home"
            s.frames[0] = home_frame

        screen.action_transitions["UtilsClick"] = on_click
        self.assertTrue(self.run_action(screen))
        self.assertEqual([list(a[1]) for a in screen.actions], [[440, 455, 360, 45]])


if __name__ == "__main__":
    unittest.main()
