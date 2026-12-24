"""Regression tests for MENU-first OCR gating in AutoCombat._detect_complete."""

import re
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

import numpy as np

from agent_modules import load_agent_module


def _ocr_area(roi):
    return roi[2] * roi[3]


def _make_menu_frame(*, menu_bgr=(220, 220, 220), bg_bgr=(30, 30, 30)) -> np.ndarray:
    frame = np.zeros((720, 1280, 3), dtype=np.uint8)
    frame[:, :] = bg_bgr
    frame[10:56, 12:124] = menu_bgr
    return frame


class CombatMenuGatingTests(unittest.TestCase):
    def setUp(self):
        self.shared = NS(
            combat_set=True,
            auto_combat_mode=True,
            leader_pos=[],
            current_lang="cn",
        )
        helper = load_agent_module(
            "agent/utils/action_helpers.py", info_share=self.shared
        )
        self.module = load_agent_module(
            "agent/custom/action/auto_combat.py",
            info_share=self.shared,
            act_mgr=helper.act_mgr,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
        )
        self.action = self.module.AutoCombat()
        self.ocr_calls = []
        self.clicks = []
        self.screen_items = []
        self.ctx = self._make_context()

    def _make_context(self):
        ctx = NS(
            tasker=NS(stopping=False, controller=Mock()),
            run_recognition=Mock(side_effect=self._recognize),
            run_action=Mock(side_effect=self._click),
        )
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = NS(
            succeeded=True
        )
        ctx.tasker.controller.cached_image = "fake_frame"
        return ctx

    def _recognize(self, name, image, pipeline_override):
        param = pipeline_override[name]["recognition"]["param"]
        roi = list(param.get("roi", [0, 0, 1280, 720]))
        expected = param.get("expected", [""])
        if isinstance(expected, str):
            expected = [expected]
        self.ocr_calls.append(
            {"name": name, "roi": roi, "expected": expected, "pixels": _ocr_area(roi)}
        )

        hits = [
            NS(text=text, box=box, score=1.0)
            for text, box in self.screen_items
            if roi[0] <= box[0] < roi[0] + roi[2]
            and roi[1] <= box[1] < roi[1] + roi[3]
            and any(re.search(pattern, text) for pattern in expected)
        ]
        return NS(
            best_result=hits[0] if hits else None,
            filtered_results=hits,
            all_results=hits,
        )

    def _click(self, name, box=None, pipeline_override=None):
        target = pipeline_override[name]["action"]["param"]["target"]
        self.clicks.append((name, target))
        return NS(success=True)

    def test_active_combat_with_menu_visible_runs_single_toolbar_ocr_only(self):
        self.screen_items = [("MENU", [30, 16, 80, 30])]
        self.action._exit_confirm_hits = 1

        completed = self.action._detect_complete(self.ctx)

        self.assertFalse(completed)
        self.assertFalse(self.action.if_complete)
        self.assertFalse(self.action.if_failed)
        self.assertFalse(self.action._defeat_detected)
        self.assertFalse(self.action.detect_complete_error)
        self.assertEqual(self.action._exit_confirm_hits, 0)
        self.assertEqual(
            len(self.ocr_calls), 1, f"Expected 1 UtilsOCR call, got {self.ocr_calls}"
        )
        self.assertEqual(self.ocr_calls[0]["name"], "UtilsOCR")
        self.assertEqual(self.ocr_calls[0]["roi"], [0, 0, 640, 66])
        self.assertEqual(self.ocr_calls[0]["pixels"], 42240)
        self.assertNotIn([120, 80, 1040, 560], [c["roi"] for c in self.ocr_calls])

    def test_menu_absent_detects_complete_res_and_clicks_without_duplicate_menu(self):
        self.screen_items = [("TOUCH SCREEN", [500, 650, 200, 30])]

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertTrue(self.action.if_complete)
        self.assertFalse(self.action.if_failed)
        self.assertEqual(self.clicks, [("UtilsClick", [500, 650, 200, 30])])
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls].count(self.action.toolbar_roi), 1
        )

    def test_menu_absent_detects_back_res_without_duplicate_menu(self):
        self.screen_items = [("再突入", [1050, 560, 120, 40])]

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertTrue(self.action.if_complete)
        self.assertFalse(self.action.if_failed)
        self.assertEqual(self.clicks, [])
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls].count(self.action.toolbar_roi), 1
        )

    def test_menu_absent_detects_defeat_without_duplicate_menu(self):
        self.screen_items = [("GAME OVER", [400, 200, 300, 60])]

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertFalse(self.action.if_complete)
        self.assertTrue(self.action.if_failed)
        self.assertTrue(self.action._defeat_detected)
        self.assertIn("GAME OVER", self.action.failure_reason)
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls].count(self.action.toolbar_roi), 1
        )
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls],
            [
                [0, 0, 640, 66],
                [424, 635, 426, 61],
                [1020, 490, 240, 210],
                [120, 80, 1040, 560],
            ],
        )

    def test_menu_absent_detects_quest_return_without_duplicate_menu(self):
        self.screen_items = [("回任务画面", [450, 320, 220, 50])]

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertFalse(self.action.if_complete)
        self.assertTrue(self.action.if_failed)
        self.assertFalse(self.action._defeat_detected)
        self.assertIn("回任务画面", self.action.failure_reason)
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls].count(self.action.toolbar_roi), 1
        )
        self.assertEqual(len(self.ocr_calls), 5)

    def test_menu_absent_requires_two_consecutive_top_back_hits_without_duplicate_menu(
        self,
    ):
        self.screen_items = [("返回", [20, 20, 70, 40])]

        # First hit: confirm count becomes 1, not yet failed.
        self.assertFalse(self.action._detect_complete(self.ctx))
        self.assertEqual(self.action._exit_confirm_hits, 1)
        self.assertFalse(self.action.if_failed)
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls].count(self.action.toolbar_roi), 1
        )
        self.assertEqual(len(self.ocr_calls), 6)

        # Brief animation recovery: MENU reappears -> resets hit counter to 0 in 1 OCR call.
        self.ocr_calls.clear()
        self.screen_items = [("MENU", [30, 16, 80, 30]), ("返回", [20, 20, 70, 40])]
        self.assertFalse(self.action._detect_complete(self.ctx))
        self.assertEqual(self.action._exit_confirm_hits, 0)
        self.assertFalse(self.action.if_failed)
        self.assertEqual(len(self.ocr_calls), 1)

        # Two consecutive frames with MENU absent and top-left 返回 -> triggers manual exit.
        self.ocr_calls.clear()
        self.screen_items = [("返回", [20, 20, 70, 40])]
        self.assertFalse(self.action._detect_complete(self.ctx))
        self.assertEqual(self.action._exit_confirm_hits, 1)
        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertTrue(self.action.if_failed)
        self.assertFalse(self.action.if_complete)
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls].count(self.action.toolbar_roi), 2
        )

    def test_optional_periodic_defeat_check_runs_on_configured_interval(self):
        self.action._active_defeat_check_interval = 5
        self.screen_items = [
            ("MENU", [30, 16, 80, 30]),
            ("DEFEAT", [400, 220, 200, 50]),
        ]

        for tick in range(1, 5):
            self.ocr_calls.clear()
            self.assertFalse(self.action._detect_complete(self.ctx))
            self.assertEqual(
                len(self.ocr_calls), 1, f"Tick {tick} should only check MENU"
            )

        self.ocr_calls.clear()
        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertTrue(self.action.if_failed)
        self.assertTrue(self.action._defeat_detected)
        self.assertEqual(
            [c["roi"] for c in self.ocr_calls], [[0, 0, 640, 66], [120, 80, 1040, 560]]
        )

    def test_stopping_during_menu_recognition_exits_immediately(self):
        def stop_on_menu(name, image, pipeline_override):
            self.ctx.tasker.stopping = True
            return self._recognize(name, image, pipeline_override)

        self.ctx.run_recognition = Mock(side_effect=stop_on_menu)
        self.screen_items = []

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertTrue(self.action.if_complete)
        self.assertEqual(len(self.ocr_calls), 1)
        self.assertEqual(self.ocr_calls[0]["roi"], [0, 0, 640, 66])

    def test_menu_recognition_returning_none_sets_detect_complete_error(self):
        self.ctx.run_recognition = Mock(return_value=None)

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertTrue(self.action.detect_complete_error)
        self.assertFalse(self.action.if_complete)
        self.assertFalse(self.action.if_failed)

    def test_bright_menu_real_frame_keeps_single_toolbar_ocr_gating(self):
        self.ctx.tasker.controller.cached_image = _make_menu_frame(
            menu_bgr=(215, 215, 215)
        )
        self.screen_items = [("MENU", [30, 16, 80, 30])]

        self.assertFalse(self.action._detect_complete(self.ctx))
        self.assertFalse(self.action.if_failed)
        self.assertFalse(self.action._defeat_detected)
        self.assertEqual(len(self.ocr_calls), 1)
        self.assertEqual(self.ocr_calls[0]["roi"], [0, 0, 640, 66])

    def test_dimmed_menu_under_defeat_modal_detects_wipe_and_clicks_retreat_not_revive(
        self,
    ):
        # Simulate Unity dark modal scrim over MENU button (mean ~45, p90 ~45)
        self.ctx.tasker.controller.cached_image = _make_menu_frame(
            menu_bgr=(45, 45, 45), bg_bgr=(15, 15, 15)
        )
        self.screen_items = [
            ("MENU", [30, 16, 80, 30]),
            ("我方全队已被打倒。要使用转光石复活吗？", [320, 210, 620, 40]),
            ("用转光石×1复活", [440, 360, 360, 45]),
            ("撤退（将失去AP）", [440, 455, 360, 45]),
        ]

        self.assertTrue(self.action._detect_complete(self.ctx))
        self.assertFalse(self.action.if_complete)
        self.assertTrue(self.action.if_failed)
        self.assertTrue(self.action._defeat_detected)
        self.assertIn([120, 80, 1040, 560], [c["roi"] for c in self.ocr_calls])

        # Retreat handler must click ONLY 撤退（将失去AP） and never 用转光石×1复活
        def retreat_click(name, box=None, pipeline_override=None):
            res = self._click(name, box=box, pipeline_override=pipeline_override)
            # After retreat click, transition to top-left 返回 screen
            self.screen_items = [("返回", [20, 20, 70, 40])]
            return res

        self.ctx.run_action = Mock(side_effect=retreat_click)
        with patch.object(self.module.ActionContext, "sleep_probe", return_value=True):
            self.assertTrue(self.action._handle_defeat_retreat(self.ctx, max_steps=4))

        self.assertEqual(self.clicks, [("UtilsClick", [440, 455, 360, 45])])
        self.assertNotIn(("UtilsClick", [440, 360, 360, 45]), self.clicks)

    def test_dimmed_menu_during_enable_options_detects_defeat_without_clicking_menu(
        self,
    ):
        self.ctx.tasker.controller.cached_image = _make_menu_frame(
            menu_bgr=(40, 40, 40), bg_bgr=(12, 12, 12)
        )
        self.screen_items = [
            ("MENU", [30, 16, 80, 30]),
            ("我方全队已被打倒。要使用转光石复活吗？", [320, 210, 620, 40]),
        ]

        with patch.object(self.module.ActionContext, "sleep_probe", return_value=True):
            ok = self.action._enable_options(self.ctx, "Global.AutoCombat")

        self.assertFalse(ok)
        self.assertTrue(self.action.if_failed)
        self.assertTrue(self.action._defeat_detected)
        self.assertEqual(self.clicks, [])


if __name__ == "__main__":
    unittest.main()
