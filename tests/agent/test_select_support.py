"""Issue #4: no-match selection must not poison later action invocations."""

import importlib.util
import json
from pathlib import Path
import sys
from types import ModuleType, SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

from agent_modules import ROOT, load_agent_module


def load_timeout():
    # Use the real shared timer without importing the runtime logger/config.
    logger_module = ModuleType("support_test_utils.logger")
    logger_module.logger = Mock()
    spec = importlib.util.spec_from_file_location(
        "support_test_utils.timeout", ROOT / "src/agent/utils/timeout.py"
    )
    module = importlib.util.module_from_spec(spec)
    with patch.dict(sys.modules, {"support_test_utils.logger": logger_module}):
        spec.loader.exec_module(module)
    return module


class SelectSupportTests(unittest.TestCase):
    def setUp(self):
        self.timeout = load_timeout()
        self.shared = NS(select_support_fast=True)
        helper = load_agent_module(
            "agent/utils/action_helpers.py", info_share=self.shared
        )
        self.module = load_agent_module(
            "agent/custom/action/select_support.py",
            info_share=self.shared,
            act_mgr=helper.act_mgr,
            timeout_mgr=self.timeout.timeout_mgr,
            proj_path=NS(
                AUTO_COMBAT_DIR="unused",
                UI_FILE="unused",
                CHAR_FILE="unused",
                IMAGE_DIR=Path("unused"),
            ),
        )
        self.module.match_mgr.group_info.return_value = (
            ["first"],
            [[45, 190, 400, 150]],
        )
        self.module.match_mgr.merge_res_dicts.side_effect = lambda old, new: {
            **old,
            **new,
        }
        self.action = self.module.SelectSupport()
        self.ctx = Mock()
        self.miss = NS(box=None, best_result=None)
        self.ctx.run_recognition.return_value = self.miss
        self.argv = NS(
            node_name="Global.AutoCombat.SelectSupport",
            custom_action_param=json.dumps(
                {"ATK": "", "HP": "", "Level": "", "Skill": "", "name": "", "id": 0}
            ),
        )

    def run_at(self, now):
        with patch.object(self.timeout.time, "time", return_value=now):
            return self.action.run(self.ctx, self.argv)

    def assert_clean(self):
        self.assertNotIn(
            self.argv.node_name, self.timeout.timeout_mgr._monitoring_tasks
        )

    def set_match(self):
        box = [100, 200, 40, 40]
        detail = {
            "kyouma": {"02": {"res_1": {"box": box, "Level": "70", "ATK": "9000"}}}
        }
        result = NS(box=box, best_result=NS(detail=detail))
        self.argv.custom_action_param = json.dumps({"name": "kyouma", "id": 2})
        self.ctx.run_recognition.return_value = result
        return result

    def test_no_match_retries_after_timeout_window_in_both_modes(self):
        # Same action instance and real timer, as in the Android Agent process.
        for fast, now in [(True, 1000), (True, 1843.868), (False, 2046.395)]:
            with self.subTest(fast=fast, now=now):
                self.shared.select_support_fast = fast
                before = self.ctx.run_recognition.call_count
                self.assertFalse(self.run_at(now))
                self.assertGreater(self.ctx.run_recognition.call_count, before)
                self.assert_clean()
        self.module.logger.exception.assert_not_called()
        self.ctx.tasker.controller.post_click.assert_not_called()

    def test_success_after_previous_no_match(self):
        self.assertFalse(self.run_at(1000))
        self.set_match()
        self.assertTrue(self.run_at(1843.868))
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def test_normal_matching_still_clicks_in_both_modes(self):
        self.set_match()
        for fast in (True, False):
            with self.subTest(fast=fast):
                self.shared.select_support_fast = fast
                self.ctx.tasker.controller.post_click.reset_mock()
                self.assertTrue(self.run_at(1000))
                self.ctx.tasker.controller.post_click.assert_called_once()
                self.assert_clean()

    def test_json_support_configuration_still_works(self):
        self.set_match()
        self.argv.custom_action_param = json.dumps("default.json")
        self.module.data_io.find_target_files.return_value = {
            "team": {"SUPPORT": {"name": "kyouma", "id": 2}}
        }
        self.assertTrue(self.run_at(1000))
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def set_element_filter(self):
        self.argv.custom_action_param = json.dumps({"name": "kyouma", "id": 2})
        self.action.CHAR_DATA = {"kyouma": {"02": {"element": "fire"}}}
        self.action.UI_DATA = {"support": {"fire": "fight/support/support_fire.png"}}

    def test_element_fallback_no_match_is_clean(self):
        self.set_element_filter()
        for fast in (True, False):
            with self.subTest(fast=fast):
                self.shared.select_support_fast = fast
                self.assertFalse(self.run_at(1000))
                self.assert_clean()
        self.module.logger.exception.assert_not_called()
        self.ctx.tasker.controller.post_click.assert_not_called()

    def test_element_fallback_match_still_clicks(self):
        hit = self.set_match()
        self.set_element_filter()
        self.ctx.run_recognition.side_effect = [self.miss, self.miss, hit]
        self.module.match_mgr.group_info.side_effect = [
            (["first"], []),
            (["first"], []),
            (["filtered"], [[45, 190, 400, 150]]),
        ]
        self.assertTrue(self.run_at(1000))
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def test_recognition_exception_returns_failure_and_allows_retry(self):
        self.ctx.run_recognition.side_effect = RuntimeError("recognition failed")
        self.assertFalse(self.run_at(1000))
        self.assert_clean()
        self.module.logger.exception.assert_called_once()
        self.ctx.tasker.controller.post_click.assert_not_called()
        self.ctx.run_recognition.side_effect = None
        self.set_match()
        self.assertTrue(self.run_at(1843.868))
        self.assert_clean()

    def test_invalid_json_returns_failure_and_cleans_timer(self):
        self.argv.custom_action_param = "{invalid"
        self.assertFalse(self.run_at(1000))
        self.assert_clean()
        self.ctx.tasker.controller.post_click.assert_not_called()

    def test_expired_timer_is_cleared_on_failure(self):
        self.timeout.timeout_mgr._monitoring_tasks[self.argv.node_name] = 1000
        self.assertFalse(self.run_at(1843.868))
        self.assert_clean()
        self.ctx.run_recognition.assert_not_called()
        self.set_match()
        self.assertTrue(self.run_at(1850))
        self.assert_clean()

    def test_empty_filter_fields_are_skipped_and_multi_page_composite_scoring_picks_best(
        self,
    ):
        # 用户只填 ATK，其余字段留空；开启 fast 模式仍会扫多页并按属性克制 + 战力择优
        self.action.UI_DATA = {
            "support": {
                "default": "fight/support/support_default.png",
                "water": "fight/support/support_water.png",
            }
        }
        self.shared.select_support_fast = True
        self.shared.current_quest_name = "突破界限的试炼·火 (3)"
        self.argv.custom_action_param = json.dumps(
            {
                "name": "",
                "id": "",
                "AR": "",
                "Level": "",
                "Skill": "",
                "HP": "",
                "ATK": "2000",
            }
        )

        def ocr_card(level, atk, y):
            return NS(
                box=[730, y, 250, 140],
                best_result=NS(text=atk),
                all_results=[
                    NS(text="Level", box=[740, y + 10, 50, 20]),
                    NS(text="Skill/S.A.Lv", box=[740, y + 40, 80, 20]),
                    NS(text="HP", box=[740, y + 70, 30, 20]),
                    NS(text="ATK", box=[740, y + 100, 40, 20]),
                ],
                filtered_results=[
                    NS(text=f"{level}/{level}", box=[850, y + 10, 45, 20]),
                    NS(text="100/1", box=[850, y + 40, 45, 20]),
                    NS(text="8000", box=[850, y + 70, 45, 20]),
                    NS(text=atk, box=[855, y + 100, 50, 20]),
                ],
            )

        self.action._relocate_selected_box = lambda ctx: [730, 175, 250, 140]
        self.module.match_mgr.group_info.side_effect = [
            (["p0"], [[45, 175, 400, 150]]),
            (["p1"], [[45, 175, 400, 150]]),
            (["p2"], [[45, 175, 400, 150]]),
        ]
        self.ctx.run_recognition.side_effect = [
            self.miss,
            ocr_card("35", "1800", 175),
            self.miss,
            ocr_card("80", "4500", 175),
            self.miss,
            ocr_card("65", "3200", 175),
        ]
        self.assertTrue(self.run_at(1000))
        # 验证优中选优选中了第1页的80级4500攻水属性助战，且优先切到了 water 克制属性页
        templates = [
            c.kwargs["pipeline_override"]["UtilsTemplateMatch"]["recognition"]["param"][
                "template"
            ]
            for c in self.ctx.run_task.call_args_list
        ]
        self.assertEqual(templates[0], "fight/support/support_water.png")
        self.assertEqual(self.action.swipe_time, 1)
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def test_choose_best_prefers_counter_element_and_skips_blank_limits(self):
        helper = load_agent_module(
            "agent/utils/action_helpers.py", info_share=self.shared
        )
        results = {
            "_any": {
                "00": {
                    "res_0": {
                        "Level": 70,
                        "ATK": 3000,
                        "HP": 9000,
                        "Skill": 100,
                        "S.A.Lv": 1,
                        "element": "wood",
                    },
                    "res_1": {
                        "Level": 70,
                        "ATK": 3000,
                        "HP": 9000,
                        "Skill": 100,
                        "S.A.Lv": 1,
                        "element": "water",
                    },
                }
            }
        }
        picked = helper.act_mgr.choose_best(
            results,
            {"ATK": 2000, "Level": "", "AR": ""},
            ["ATK"],
            mode="best",
            preferred_element="water",
        )
        self.assertEqual(picked, "res_1")

    def test_choose_best_highest_atk_prefers_max_atk_over_level_and_element(self):
        helper = load_agent_module(
            "agent/utils/action_helpers.py", info_share=self.shared
        )
        results = {
            "_any": {
                "00": {
                    "res_0": {
                        "Level": 90,
                        "ATK": 5100,
                        "HP": 12000,
                        "Skill": 100,
                        "S.A.Lv": 10,
                        "element": "water",
                    },
                    "res_1": {
                        "Level": 70,
                        "ATK": 7221,
                        "HP": 6862,
                        "Skill": 100,
                        "S.A.Lv": 1,
                        "element": "fire",
                    },
                }
            }
        }
        picked = helper.act_mgr.choose_best(
            results,
            {"ATK": "", "Level": ""},
            [],
            mode="highest_atk",
            preferred_element="water",
        )
        self.assertEqual(picked, "res_1")

    def test_choose_best_highest_atk_does_not_use_composite_tiebreakers(self):
        helper = load_agent_module(
            "agent/utils/action_helpers.py", info_share=self.shared
        )
        results = {
            "_any": {
                "00": {
                    # 先扫描到的同 ATK 卡片应保持优先，不能因等级/属性综合分更高而换成 res_1。
                    "res_0": {
                        "Level": 60,
                        "ATK": 7000,
                        "HP": 6000,
                        "Skill": 80,
                        "S.A.Lv": 1,
                        "element": "fire",
                    },
                    "res_1": {
                        "Level": 90,
                        "ATK": 7000,
                        "HP": 12000,
                        "Skill": 100,
                        "S.A.Lv": 10,
                        "element": "water",
                    },
                }
            }
        }
        picked = helper.act_mgr.choose_best(
            results,
            {},
            [],
            mode="highest_atk",
            preferred_element="water",
        )
        self.assertEqual(picked, "res_0")

    def test_default_fast_selection_uses_highest_atk_end_to_end(self):
        class _FakeArray:
            shape = (720, 1280, 3)

        self.ctx.tasker.controller.cached_image = _FakeArray()
        candidates = [
            {
                "box": [730, 175, 220, 140],
                "Level": 90,
                "ATK": 5100,
                "HP": 12000,
                "Skill": 100,
                "S.A.Lv": 10,
                "element": "water",
            },
            {
                "box": [730, 335, 220, 140],
                "Level": 70,
                "ATK": 7221,
                "HP": 6862,
                "Skill": 100,
                "S.A.Lv": 1,
                "element": "fire",
            },
        ]

        def fake_page_scan(_context, _image, _support, _element, page, _global_idx):
            page_index = page // 3
            if page_index >= len(candidates):
                return [], [f"p{page_index}"]
            return [dict(candidates[page_index])], [f"p{page_index}"]

        # 默认参数 select_mode=best + fast=True，实际必须进入 highest_atk，而非综合评分。
        self.shared.select_support_fast = True
        with patch.object(
            self.action, "_scan_live_page_cards", side_effect=fake_page_scan
        ):
            selected = self.action._scan_and_select_support(
                self.ctx,
                {},
                [],
                "best",
                [45, 190, 400, 530],
                preferred_element="water",
            )
        self.assertTrue(selected)
        self.assertEqual(self.action.raw_box, candidates[1]["box"])
        self.assertEqual(self.action.swipe_time, 1)

    def test_live_page_scan_skips_no_member_keeps_no_equipment_and_targets_card_body(
        self,
    ):
        class _FakeArray:
            shape = (720, 1280, 3)

        fake_img = _FakeArray()
        self.ctx.tasker.controller.cached_image = fake_img
        ocr_items = [
            # Card 1 (y=170..325): NO MEMBER -> must be skipped
            NS(text="ひろ", box=[45, 195, 81, 43]),
            NS(text="RANK", box=[62, 250, 47, 20]),
            NS(text="55", box=[58, 270, 58, 42]),
            NS(text="NO", box=[518, 222, 39, 20]),
            NS(text="MEMBER", box=[492, 251, 89, 19]),
            NS(text="Level", box=[730, 197, 59, 24]),
            # Card 2 (y=335..495): NO EQUIPMENT -> valid card with Skill OCR typo Skil/.A.Lv
            NS(text="渡渡鳥", box=[45, 360, 120, 45]),
            NS(text="RANK", box=[62, 413, 47, 20]),
            NS(text="103", box=[58, 435, 60, 40]),
            NS(text="EQUIPMENT", box=[609, 411, 107, 21]),
            NS(text="NO", box=[645, 389, 37, 23]),
            NS(text="Level", box=[730, 360, 60, 25]),
            NS(text="80/90", box=[827, 360, 59, 26]),
            NS(text="Skil/.A.Lv", box=[730, 390, 82, 24]),
            NS(text="100/1", box=[829, 390, 58, 26]),
            NS(text="HP", box=[730, 419, 38, 27]),
            NS(text="12136", box=[825, 419, 62, 26]),
            NS(text="ATK", box=[730, 450, 47, 26]),
            NS(text="6540", box=[834, 450, 53, 27]),
        ]
        self.ctx.run_recognition.return_value = NS(
            all_results=ocr_items, filtered_results=ocr_items
        )
        cards, fps = self.action._scan_live_page_cards(
            self.ctx, fake_img, None, "water", 0, 0
        )
        self.assertEqual(fps, ["ひろ", "渡渡鳥"])
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0]["Level"], 80)
        self.assertEqual(cards[0]["Skill"], 100)
        self.assertEqual(cards[0]["S.A.Lv"], 1)
        self.assertEqual(cards[0]["HP"], 12136)
        self.assertEqual(cards[0]["ATK"], 6540)
        # Click box must target the card body [730..950], never the SUPPORT inspect button [1120+]
        self.assertEqual(cards[0]["box"][0], 730)
        self.assertLess(cards[0]["box"][0] + cards[0]["box"][2], 1000)

    def test_live_support_tab_skips_when_active_or_clicks_exact_element_x(self):
        class _FakeArray:
            shape = (720, 1280, 3)

        fake_img = _FakeArray()
        self.ctx.tasker.controller.cached_image = fake_img
        self.ctx.run_recognition.return_value = NS(
            all_results=[NS(text="选择属性 水", box=[18, 100, 80, 30])]
        )
        self.assertTrue(
            self.action._click_support_tab(
                self.ctx, "fight/support/support_water.png", element="water"
            )
        )
        self.ctx.tasker.controller.post_click.assert_not_called()

        self.ctx.run_recognition.return_value = NS(
            all_results=[NS(text="FREE", box=[38, 125, 40, 35])]
        )
        with patch.object(self.action, "_wait_support_ready"):
            self.assertTrue(
                self.action._click_support_tab(
                    self.ctx, "fight/support/support_water.png", element="water"
                )
            )
        self.ctx.tasker.controller.post_click.assert_called_once_with(278, 131)

    def test_group_avatar_info_skips_default_kyouma_when_param_empty(self):
        recutils_helper = load_agent_module(
            "agent/custom/reco/recutils.py",
            info_share=self.shared,
            proj_path=NS(
                AUTO_COMBAT_DIR="unused",
                UI_FILE="unused",
                CHAR_FILE="unused",
                CHAR_LOWSTAR_FILE="unused",
                AR_FILE="unused",
                IMAGE_DIR=Path("unused"),
            ),
        )
        reco = recutils_helper.GroupAvatarInfo()
        res_none = reco.analyze(
            self.ctx, NS(image=object(), custom_recognition_param="null")
        )
        res_empty = reco.analyze(
            self.ctx, NS(image=object(), custom_recognition_param="{}")
        )
        self.assertIsNone(res_none.box)
        self.assertIsNone(res_empty.box)
        self.ctx.run_recognition.assert_not_called()

    def test_v2_rule_p03_sa_aliases_require_ocr_while_plain_atk_stays_fast(self):
        import numpy as np

        sr = self.module.support_rules
        fake_frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.ctx.tasker.stopping = False
        self.ctx.tasker.controller.cached_image = fake_frame
        self.ctx.tasker.controller.post_screencap.return_value.wait.return_value = None
        self.ctx.tasker.controller.post_click.return_value.wait.return_value = None
        self.shared.select_support_fast = True

        sample_card = {
            "Level": 80,
            "Skill": 100,
            "S.A.Lv": 80,
            "HP": 9000,
            "ATK": 8500,
            "AR_Lv": 0,
            "box": [730, 210, 220, 90],
            "_band": [190, 320],
            "_identity": {"player": "p1", "HP": 9000, "ATK": 8500, "Level": 80},
        }

        for label, raw_rule, expect_require_ocr in [
            (
                "sa_filter",
                {
                    "custom_filter": True,
                    "filter_expression": "sa >= 50",
                    "sort": {"mode": "atk"},
                },
                True,
            ),
            (
                "salv_score",
                {"sort": {"mode": "expression", "expression": "salv * 100 + atk"}},
                True,
            ),
            (
                "plain_atk",
                {
                    "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                    "sort": {"mode": "atk"},
                },
                False,
            ),
        ]:
            with self.subTest(case=label):
                seen_hints = []

                def fake_scan(_ctx, _img, hint, _tab, _poff, _gidx, _seen=seen_hints):
                    _seen.append(hint)
                    return [dict(sample_card)], ["p1"]

                rule = sr.normalize_support_rule({"rule": raw_rule})
                with (
                    patch.object(self.action, "_click_support_tab", return_value=True),
                    patch.object(self.action, "_ensure_info_view", return_value=True),
                    patch.object(
                        self.action, "_scan_live_page_cards", side_effect=fake_scan
                    ),
                    patch.object(self.action, "_identify_winner_card_if_needed"),
                ):
                    self.assertTrue(self.action._run_v2_rule(self.ctx, rule, {}))
                self.assertEqual(len(seen_hints), 1)
                if expect_require_ocr:
                    self.assertEqual(seen_hints[0], {"_require_ocr": True})
                else:
                    self.assertIsNone(seen_hints[0])

    def test_relocate_selected_box_routes_by_info_view_mode(self):
        import numpy as np

        fake_frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.ctx.tasker.controller.cached_image = fake_frame
        self.ctx.tasker.controller.post_screencap.return_value.wait.return_value = None

        # info1 mode must call _scan_info1_fields (NEVER _scan_live_page_cards) and match by Level + AR_Lv
        self.action._best_identity = {"player": "", "Level": 85, "AR_Lv": 50}
        info1_card = {
            "box": [730, 350, 220, 90],
            "_identity": {"player": "I1_85_50_10", "Level": 85, "AR_Lv": 50},
        }
        with (
            patch.object(
                self.action,
                "_scan_info1_fields",
                return_value=([info1_card], ["I1_85_50_10"]),
            ) as m_i1,
            patch.object(self.action, "_scan_live_page_cards") as m_i2,
        ):
            box1 = self.action._relocate_selected_box(self.ctx, view_mode=1)
        self.assertEqual(box1, [730, 350, 220, 90])
        m_i1.assert_called_once()
        m_i2.assert_not_called()

        # info2 mode must call _scan_live_page_cards and match by HP + ATK + Level
        self.action._best_identity = {
            "player": "",
            "Level": 85,
            "HP": 11240,
            "ATK": 12568,
        }
        info2_card = {
            "box": [730, 198, 220, 90],
            "_identity": {
                "player": "F85_11240_12568_10",
                "Level": 85,
                "HP": 11240,
                "ATK": 12568,
            },
        }
        with (
            patch.object(self.action, "_scan_info1_fields") as m_i1b,
            patch.object(
                self.action,
                "_scan_live_page_cards",
                return_value=([info2_card], ["F85_11240_12568_10"]),
            ) as m_i2b,
        ):
            box2 = self.action._relocate_selected_box(self.ctx, view_mode=2)
        self.assertEqual(box2, [730, 198, 220, 90])
        m_i2b.assert_called_once()
        m_i1b.assert_not_called()

    def _make_view_harness(
        self, *, initial_mode: int = 2, toggle_box=None, drop_toggles=None
    ):
        """Build a stateful mock context that simulates emulator screencaps, toggle clicks, and view OCR."""
        import numpy as np

        btn_box = list(toggle_box or [1060, 108, 120, 36])
        drop_set = set(drop_toggles or ())
        state = {
            "mode": initial_mode,
            "screencaps": 0,
            "view_ocr": 0,
            "toggle_clicks": 0,
            "all_clicks": [],
            "sleep_total": 0.0,
            "frame_seq": 0,
            "frames": {},
        }

        ctx = Mock()
        ctx.tasker.stopping = False

        def post_screencap():
            state["screencaps"] += 1
            state["frame_seq"] += 1
            frame = np.full((720, 1280, 3), state["frame_seq"] % 255, dtype=np.uint8)
            state["frames"][id(frame)] = (state["frame_seq"], state["mode"])
            ctx.tasker.controller.cached_image = frame
            return NS(wait=lambda: None)

        def post_click(x, y):
            state["all_clicks"].append((x, y))
            bx, by, bw, bh = btn_box
            if bx <= x <= bx + bw and by <= y <= by + bh:
                state["toggle_clicks"] += 1
                if state["toggle_clicks"] not in drop_set:
                    state["mode"] = 1 if state["mode"] == 2 else 2
            return NS(wait=lambda: None)

        def run_recognition(name, img, pipeline_override=None):
            roi = (
                ((pipeline_override or {}).get("UtilsOCR") or {})
                .get("recognition", {})
                .get("param", {})
                .get("roi")
            )
            if name == "UtilsOCR" and roi == [913, 94, 362, 65]:
                state["view_ocr"] += 1
                _, frame_mode = state["frames"].get(id(img), (0, state["mode"]))
                return NS(all_results=[NS(text=f"信息{frame_mode}", box=list(btn_box))])
            return NS(all_results=[])

        ctx.tasker.controller.post_screencap.side_effect = post_screencap
        ctx.tasker.controller.post_click.side_effect = post_click
        ctx.run_recognition.side_effect = run_recognition
        return ctx, state

    def test_v2_single_view_reuses_frame_and_skips_redundant_view_checks(self):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        for label, search_level, max_pages, _expected_tabs, expected_pages in [
            ("1tab_4pages_mode2", "free", 4, 1, 4),
            ("12tabs_11pages_mode2", 12, 11, 12, 132),
        ]:
            with self.subTest(case=label):
                ctx, state = self._make_view_harness(initial_mode=2)
                page_counter = {"n": 0}
                scroll_view_modes = []
                rule = sr.normalize_support_rule(
                    {
                        "rule": {
                            "search_level": search_level,
                            "max_pages_per_tab": max_pages,
                            "filters": [{"field": "ATK", "op": "gte", "value": 99999}],
                            "sort": {"mode": "atk"},
                            "fallback": "fail",
                        }
                    }
                )

                def fake_info2(
                    _ctx,
                    img,
                    _hint,
                    tab,
                    poff,
                    _gidx,
                    _counter=page_counter,
                    _state=state,
                ):
                    _counter["n"] += 1
                    _, frame_mode = _state["frames"][id(img)]
                    self.assertEqual(frame_mode, 2)
                    pid = f"{tab}_p{poff}_{_counter['n']}"
                    card = {
                        "Level": 80,
                        "Skill": 100,
                        "S.A.Lv": 80,
                        "HP": 9000,
                        "ATK": 8500,
                        "AR_Lv": 0,
                        "box": [730, 210, 220, 90],
                        "_band": [190, 320],
                        "_identity": {
                            "player": pid,
                            "HP": 9000,
                            "ATK": 8500,
                            "Level": 80,
                        },
                    }
                    return [card], [pid]

                with (
                    patch.object(self.action, "_click_support_tab", return_value=True),
                    patch.object(self.action, "_swipe_support_list"),
                    patch.object(
                        self.action,
                        "_scroll_support_to_top",
                        side_effect=lambda _c, swipes_hint=3, view_mode=2, _modes=scroll_view_modes: (
                            _modes.append(view_mode)
                        ),
                    ),
                    patch.object(
                        self.action, "_scan_live_page_cards", side_effect=fake_info2
                    ),
                    patch.object(
                        self.module.time,
                        "sleep",
                        side_effect=lambda s, _st=state: _st.__setitem__(
                            "sleep_total", _st["sleep_total"] + s
                        ),
                    ),
                ):
                    ok = self.action._run_v2_rule(ctx, rule, {})

                self.assertFalse(ok)
                self.assertEqual(page_counter["n"], expected_pages)
                self.assertEqual(state["screencaps"], expected_pages)
                self.assertEqual(state["view_ocr"], 1)
                self.assertEqual(state["toggle_clicks"], 0)
                self.assertAlmostEqual(state["sleep_total"], 0.0, places=5)
                self.assertEqual(scroll_view_modes, [])

    def test_v2_dual_view_alternates_scans_reuses_frames_and_merges_info1_to_info2(
        self,
    ):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        for label, search_level, max_pages, start_mode, expected_pages in [
            ("1tab_4pages_start_mode2", "free", 4, 2, 4),
            ("1tab_4pages_start_mode1", "free", 4, 1, 4),
            ("12tabs_11pages_start_mode2", 12, 11, 2, 132),
        ]:
            with self.subTest(case=label):
                ctx, state = self._make_view_harness(initial_mode=start_mode)
                scan_order = []
                enrich_frame_modes = []
                scroll_view_modes = []
                captured_candidates = []

                rule = sr.normalize_support_rule(
                    {
                        "rule": {
                            "search_level": search_level,
                            "max_pages_per_tab": max_pages,
                            "filters": [
                                {"field": "ATK", "op": "gte", "value": 99999},
                                {"field": "AR_Lv", "op": "gte", "value": 50},
                            ],
                            "sort": {"mode": "atk"},
                            "fallback": "fail",
                        }
                    }
                )

                def fake_info2(
                    _ctx, img, _hint, tab, poff, _gidx, _state=state, _order=scan_order
                ):
                    _, frame_mode = _state["frames"][id(img)]
                    self.assertEqual(frame_mode, 2)
                    _order.append(("info2", tab, poff))
                    # Card 0 matches by player identity; Card 1 matches by _band vertical center (<=35px)
                    c0 = {
                        "Level": 80,
                        "Skill": 100,
                        "S.A.Lv": 80,
                        "HP": 9000,
                        "ATK": 8500,
                        "AR_Lv": 0,
                        "box": [730, 210, 220, 90],
                        "_band": [190, 320],
                        "_identity": {
                            "player": f"{tab}_{poff}_p0",
                            "HP": 9000,
                            "ATK": 8500,
                            "Level": 80,
                        },
                    }
                    c1 = {
                        "Level": 85,
                        "Skill": 100,
                        "S.A.Lv": 80,
                        "HP": 9500,
                        "ATK": 9200,
                        "AR_Lv": 0,
                        "box": [730, 410, 220, 90],
                        "_band": [390, 520],
                        "_identity": {
                            "player": "",
                            "HP": 9500,
                            "ATK": 9200,
                            "Level": 85,
                        },
                    }
                    return [c0, c1], [f"{tab}_{poff}_p0", f"{tab}_{poff}_p1"]

                def fake_info1(
                    _ctx,
                    img,
                    tab,
                    poff,
                    _gidx,
                    _state=state,
                    _order=scan_order,
                    **_kwargs,
                ):
                    _, frame_mode = _state["frames"][id(img)]
                    self.assertEqual(frame_mode, 1)
                    _order.append(("info1", tab, poff))
                    i0 = {
                        "Level": 0,
                        "AR_Lv": 75,
                        "is_friend": True,
                        "_band": [195, 325],
                        "_identity": {"player": f"{tab}_{poff}_p0"},
                    }
                    i1 = {
                        "Level": 0,
                        "AR_Lv": 90,
                        "is_friend": False,
                        "_band": [400, 530],
                        "_identity": {"player": ""},
                    }
                    return [i0, i1], [f"I1_{tab}_{poff}_0", f"I1_{tab}_{poff}_1"]

                def fake_enrich(
                    _ctx,
                    img,
                    cards,
                    *_args,
                    _state=state,
                    _modes=enrich_frame_modes,
                    _captured=captured_candidates,
                    **_kwargs,
                ):
                    _, frame_mode = _state["frames"][id(img)]
                    _modes.append(frame_mode)
                    _captured.extend(cards)

                with (
                    patch.object(self.action, "_click_support_tab", return_value=True),
                    patch.object(self.action, "_swipe_support_list"),
                    patch.object(
                        self.action,
                        "_scroll_support_to_top",
                        side_effect=lambda _c, swipes_hint=3, view_mode=2, _modes=scroll_view_modes: (
                            _modes.append(view_mode)
                        ),
                    ),
                    patch.object(
                        self.action, "_scan_live_page_cards", side_effect=fake_info2
                    ),
                    patch.object(
                        self.action, "_scan_info1_fields", side_effect=fake_info1
                    ),
                    patch.object(
                        self.action,
                        "_enrich_cards_with_character_and_ar",
                        side_effect=fake_enrich,
                    ),
                    patch.object(
                        self.module.time,
                        "sleep",
                        side_effect=lambda s, _st=state: _st.__setitem__(
                            "sleep_total", _st["sleep_total"] + s
                        ),
                    ),
                ):
                    ok = self.action._run_v2_rule(ctx, rule, {})

                self.assertFalse(ok)
                self.assertEqual(state["screencaps"], expected_pages * 2)
                self.assertEqual(state["view_ocr"], expected_pages + 1)
                self.assertEqual(state["toggle_clicks"], expected_pages)
                self.assertAlmostEqual(
                    state["sleep_total"], expected_pages * 0.35, places=5
                )
                # Every page enriches with the info2 frame and merged AR_Lv / is_friend fields
                self.assertEqual(enrich_frame_modes, [2] * expected_pages)
                self.assertEqual(len(captured_candidates), expected_pages * 2)
                for idx in range(0, len(captured_candidates), 2):
                    self.assertEqual(captured_candidates[idx]["AR_Lv"], 75)
                    self.assertTrue(captured_candidates[idx]["is_friend"])
                    self.assertEqual(captured_candidates[idx + 1]["AR_Lv"], 90)
                    self.assertFalse(captured_candidates[idx + 1]["is_friend"])
                # Verify alternating order on the first 4 pages
                if expected_pages == 4:
                    views_only = [entry[0] for entry in scan_order]
                    if start_mode == 2:
                        self.assertEqual(
                            views_only,
                            [
                                "info2",
                                "info1",
                                "info1",
                                "info2",
                                "info2",
                                "info1",
                                "info1",
                                "info2",
                            ],
                        )
                    else:
                        self.assertEqual(
                            views_only,
                            [
                                "info1",
                                "info2",
                                "info2",
                                "info1",
                                "info1",
                                "info2",
                                "info2",
                                "info1",
                            ],
                        )

    def test_v2_dual_view_retries_dropped_toggle_without_corrupting_cards(self):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        # Drop toggle click #1 (page 0: mode 2 -> mode 1 fails once, then retry succeeds)
        ctx, state = self._make_view_harness(initial_mode=2, drop_toggles={1})
        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "free",
                    "max_pages_per_tab": 2,
                    "filters": [
                        {"field": "ATK", "op": "gte", "value": 8000},
                        {"field": "AR_Lv", "op": "gte", "value": 80},
                    ],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }
        )

        def fake_info2(_ctx, img, _hint, _tab, poff, _gidx):
            _, frame_mode = state["frames"][id(img)]
            self.assertEqual(frame_mode, 2)
            atk = 8500 if poff == 0 else 9500
            return [
                {
                    "Level": 80,
                    "Skill": 100,
                    "S.A.Lv": 80,
                    "HP": 9000,
                    "ATK": atk,
                    "AR_Lv": 0,
                    "box": [730, 210, 220, 90],
                    "_band": [190, 320],
                    "_identity": {
                        "player": f"p{poff}",
                        "HP": 9000,
                        "ATK": atk,
                        "Level": 80,
                    },
                }
            ], [f"p{poff}"]

        def fake_info1(_ctx, img, _tab, poff, _gidx, **_kwargs):
            _, frame_mode = state["frames"][id(img)]
            self.assertEqual(frame_mode, 1)
            return [
                {
                    "Level": 0,
                    "AR_Lv": 88,
                    "is_friend": True,
                    "_band": [192, 322],
                    "_identity": {"player": f"p{poff}"},
                }
            ], [f"I1_p{poff}"]

        with (
            patch.object(self.action, "_click_support_tab", return_value=True),
            patch.object(self.action, "_swipe_support_list"),
            patch.object(self.action, "_scroll_support_to_top"),
            patch.object(
                self.action, "_relocate_selected_box", return_value=[730, 210, 220, 90]
            ),
            patch.object(self.action, "_scan_live_page_cards", side_effect=fake_info2),
            patch.object(self.action, "_scan_info1_fields", side_effect=fake_info1),
            patch.object(self.action, "_identify_winner_card_if_needed"),
            patch.object(
                self.module.time,
                "sleep",
                side_effect=lambda s: state.__setitem__(
                    "sleep_total", state["sleep_total"] + s
                ),
            ),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertTrue(ok)
        # Page 0: 1 dropped click + 1 retry click = 2 clicks; Page 1: 1 click -> total 3 toggle clicks
        self.assertEqual(state["toggle_clicks"], 3)
        self.assertEqual(self.action._best_identity["player"], "p3")

    def test_v2_winner_relocation_aligns_view_when_last_page_ends_in_mode1(self):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        # Start in mode 1, scan 2 pages:
        # Page 0: info1 -> toggle -> info2 (ends in mode 2)
        # Page 1: info2 -> toggle -> info1 (ends in mode 1!)
        # Winner is on page 0 -> must scroll to top with view_mode=1, then align to mode 2 before relocate!
        ctx, state = self._make_view_harness(initial_mode=1)
        scroll_modes = []
        reloc_observed = []

        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "free",
                    "max_pages_per_tab": 2,
                    "filters": [
                        {"field": "ATK", "op": "gte", "value": 8000},
                        {"field": "AR_Lv", "op": "gte", "value": 50},
                    ],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }
        )

        def fake_info2(_ctx, img, _hint, _tab, poff, _gidx):
            _, frame_mode = state["frames"][id(img)]
            self.assertEqual(frame_mode, 2)
            atk = 9900 if poff == 0 else 8100
            return [
                {
                    "Level": 80,
                    "Skill": 100,
                    "S.A.Lv": 80,
                    "HP": 9000,
                    "ATK": atk,
                    "AR_Lv": 0,
                    "box": [730, 210, 220, 90],
                    "_band": [190, 320],
                    "_identity": {
                        "player": f"p{poff}",
                        "HP": 9000,
                        "ATK": atk,
                        "Level": 80,
                    },
                }
            ], [f"p{poff}"]

        def fake_info1(_ctx, img, _tab, poff, _gidx, **_kwargs):
            _, frame_mode = state["frames"][id(img)]
            self.assertEqual(frame_mode, 1)
            return [
                {
                    "Level": 0,
                    "AR_Lv": 80,
                    "is_friend": False,
                    "_band": [190, 320],
                    "_identity": {"player": f"p{poff}"},
                }
            ], [f"I1_p{poff}"]

        def fake_relocate(_ctx, view_mode=2):
            reloc_observed.append((view_mode, state["mode"]))
            return [730, 210, 220, 90]

        with (
            patch.object(self.action, "_click_support_tab", return_value=True),
            patch.object(self.action, "_swipe_support_list"),
            patch.object(
                self.action,
                "_scroll_support_to_top",
                side_effect=lambda _c, swipes_hint=3, view_mode=2: scroll_modes.append(
                    (view_mode, state["mode"])
                ),
            ),
            patch.object(
                self.action, "_relocate_selected_box", side_effect=fake_relocate
            ),
            patch.object(self.action, "_scan_live_page_cards", side_effect=fake_info2),
            patch.object(self.action, "_scan_info1_fields", side_effect=fake_info1),
            patch.object(self.action, "_identify_winner_card_if_needed"),
            patch.object(self.module.time, "sleep"),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertTrue(ok)
        self.assertEqual(scroll_modes, [(1, 1)])
        self.assertEqual(reloc_observed, [(2, 2)])
        # 2 toggles during scanning + 1 toggle to align back to mode 2 for relocation
        self.assertEqual(state["toggle_clicks"], 3)

    def test_v2_page0_readiness_recovery_reverifies_view_mode(self):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        ctx, state = self._make_view_harness(initial_mode=2)
        scan_calls = {"n": 0}
        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "free",
                    "max_pages_per_tab": 1,
                    "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }
        )

        def fake_info2(_ctx, img, _hint, _tab, _poff, _gidx):
            scan_calls["n"] += 1
            if scan_calls["n"] == 1:
                return [], []
            return [
                {
                    "Level": 80,
                    "Skill": 100,
                    "S.A.Lv": 80,
                    "HP": 9000,
                    "ATK": 8800,
                    "AR_Lv": 0,
                    "box": [730, 210, 220, 90],
                    "_band": [190, 320],
                    "_identity": {"player": "p0", "HP": 9000, "ATK": 8800, "Level": 80},
                }
            ], ["p0"]

        with (
            patch.object(self.action, "_click_support_tab", return_value=True),
            patch.object(self.action, "_wait_support_ready") as m_wait,
            patch.object(self.action, "_scan_live_page_cards", side_effect=fake_info2),
            patch.object(self.action, "_identify_winner_card_if_needed"),
            patch.object(self.module.time, "sleep"),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertTrue(ok)
        m_wait.assert_called_once()
        self.assertEqual(scan_calls["n"], 2)
        # Initial page-0 verification + post-readiness re-verification = 2 view OCR checks
        self.assertEqual(state["view_ocr"], 2)

    def test_v2_rule_prunes_tabs_to_free_and_target_element_when_constrained(self):
        sr = self.module.support_rules
        self.shared.select_support_fast = False
        self.action.CHAR_DATA = {
            "masakado": {"02": {"element": "world"}},
            "moritaka": {"01": {"element": "fire"}, "04": {"element": "dark"}},
        }

        sample_card = {
            "Level": 80,
            "Skill": 100,
            "S.A.Lv": 80,
            "HP": 9000,
            "ATK": 8500,
            "AR_Lv": 0,
            "element": "fire",
            "character_name": "masakado",
            "character_id": 2,
            "box": [730, 210, 220, 90],
            "_band": [190, 320],
            "_identity": {"player": "p0", "HP": 9000, "ATK": 8500, "Level": 80},
        }

        cases = [
            (
                "filter_element_fire_all",
                {
                    "rule": {
                        "search_level": "all",
                        "filters": [{"field": "element", "op": "eq", "value": "fire"}],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
                ["default", "fire"],
            ),
            (
                "filter_zh_world_numeric_12",
                {
                    "rule": {
                        "search_level": 12,
                        "filters": [{"field": "element", "op": "eq", "value": "世界"}],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
                ["default", "world"],
            ),
            (
                "filter_element_all_major",
                {
                    "rule": {
                        "search_level": "major",
                        "filters": [{"field": "element", "op": "eq", "value": "全"}],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
                ["default", "all"],
            ),
            (
                "custom_expr_hero_all",
                {
                    "rule": {
                        "search_level": "all",
                        "custom_filter": True,
                        "filter_expression": 'ELEM == "英雄" && ATK >= 7000',
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
                ["default", "hero"],
            ),
            (
                "raw_element_light_all",
                {
                    "element": "天",
                    "rule": {
                        "search_level": "all",
                        "filters": [{"field": "ATK", "op": "gte", "value": 7000}],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    },
                },
                ["default", "light"],
            ),
            (
                "single_variant_char_world_all",
                {
                    "rule": {
                        "search_level": "all",
                        "filters": [
                            {
                                "field": "character",
                                "op": "eq",
                                "value": "masakado",
                                "variant_id": 2,
                            }
                        ],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
                ["default", "world"],
            ),
        ]

        for label, raw_payload, expected_tabs in cases:
            with self.subTest(case=label):
                ctx, _state = self._make_view_harness(initial_mode=2)
                clicked_tabs: list[str] = []
                rule = sr.normalize_support_rule(raw_payload)

                def fake_click(_ctx, _tpl, element=None, _tabs=clicked_tabs):
                    _tabs.append(element or "")
                    return True

                with (
                    patch.object(
                        self.action, "_click_support_tab", side_effect=fake_click
                    ),
                    patch.object(self.action, "_swipe_support_list"),
                    patch.object(self.action, "_scroll_support_to_top"),
                    patch.object(
                        self.action,
                        "_scan_live_page_cards",
                        return_value=([dict(sample_card)], ["p0"]),
                    ),
                ):
                    self.action._run_v2_rule(ctx, rule, raw_payload)

                self.assertEqual(clicked_tabs, expected_tabs)

    def test_v2_rule_keeps_full_tabs_when_no_single_element_constrained(self):
        sr = self.module.support_rules
        self.shared.select_support_fast = False
        self.action.CHAR_DATA = {
            "moritaka": {"01": {"element": "fire"}, "04": {"element": "dark"}},
        }

        unconstrained_cases = [
            (
                "no_element_filter",
                {
                    "rule": {
                        "search_level": "all",
                        "max_pages_per_tab": 1,
                        "filters": [{"field": "ATK", "op": "gte", "value": 99999}],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
            ),
            (
                "or_two_elements",
                {
                    "rule": {
                        "search_level": "all",
                        "max_pages_per_tab": 1,
                        "filters": [
                            {
                                "logic": "is",
                                "field": "element",
                                "op": "eq",
                                "value": "fire",
                            },
                            {
                                "logic": "or",
                                "field": "element",
                                "op": "eq",
                                "value": "water",
                            },
                        ],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
            ),
            (
                "not_element",
                {
                    "rule": {
                        "search_level": "all",
                        "max_pages_per_tab": 1,
                        "filters": [
                            {
                                "logic": "not",
                                "field": "element",
                                "op": "eq",
                                "value": "fire",
                            },
                        ],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
            ),
            (
                "multi_element_char_without_variant",
                {
                    "rule": {
                        "search_level": "all",
                        "max_pages_per_tab": 1,
                        "filters": [
                            {"field": "character", "op": "eq", "value": "moritaka"},
                        ],
                        "sort": {"mode": "atk"},
                        "fallback": "fail",
                    }
                },
            ),
        ]

        for label, raw_payload in unconstrained_cases:
            with self.subTest(case=label):
                ctx, _state = self._make_view_harness(initial_mode=2)
                clicked_tabs: list[str] = []
                rule = sr.normalize_support_rule(raw_payload)

                def fake_click(_ctx, _tpl, element=None, _tabs=clicked_tabs):
                    _tabs.append(element or "")
                    return True

                with (
                    patch.object(
                        self.action, "_click_support_tab", side_effect=fake_click
                    ),
                    patch.object(self.action, "_swipe_support_list"),
                    patch.object(self.action, "_scroll_support_to_top"),
                    patch.object(
                        self.action,
                        "_scan_live_page_cards",
                        return_value=([], ["p0"]),
                    ),
                ):
                    self.action._run_v2_rule(ctx, rule, raw_payload)

                self.assertEqual(len(clicked_tabs), 12)
                self.assertEqual(clicked_tabs[0], "default")

    def test_v2_serpentine_scan_alternates_down_up_across_tabs_without_scroll_to_top(
        self,
    ):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        # 3 tabs (default -> fire -> water) in dual view, 3 pages per tab:
        # Tab 0 (default): down, down (scroll_depth 0 -> 2)
        # Tab 1 (fire):    up,   up   (scroll_depth 2 -> 0) — NO scroll_to_top!
        # Tab 2 (water):   down, down (scroll_depth 0 -> 2) — NO scroll_to_top!
        # Winner is on Tab 1 (fire) at _scan_page=1 (middle page)
        self.action.CHAR_DATA = {
            "c1": {"01": {"element": "fire"}},
        }
        ctx, state = self._make_view_harness(initial_mode=2)
        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "custom",
                    "search_elements": ["default", "fire", "water"],
                    "max_pages_per_tab": 3,
                    "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }
        )

        # Simulate per-tab 3-page lists (page 0=top, 1=mid, 2=bot) tracked by swipe direction
        tab_state = {"tab": "default", "pos": 0}
        swipe_dirs_by_tab: list[tuple[str, bool]] = []
        visited_pages: list[tuple[str, int]] = []
        scroll_top_calls: list[int] = []

        def fake_click_tab(_ctx, _tpl, element=None):
            tab_state["tab"] = element or "default"
            return True

        def fake_swipe(_ctx, down=True):
            swipe_dirs_by_tab.append((tab_state["tab"], bool(down)))
            tab_state["pos"] = max(0, min(2, tab_state["pos"] + (1 if down else -1)))

        def fake_info2(_ctx, _img, _hint, tab, _poff, _gidx):
            pos = tab_state["pos"]
            visited_pages.append((tab, pos))
            atk = 9999 if (tab == "fire" and pos == 1) else 8500
            pid = f"{tab}_pos{pos}"
            return [
                {
                    "Level": 80,
                    "Skill": 100,
                    "S.A.Lv": 80,
                    "HP": 9000,
                    "ATK": atk,
                    "AR_Lv": 0,
                    "box": [730, 210, 220, 90],
                    "_band": [190, 320],
                    "_identity": {"player": pid, "HP": 9000, "ATK": atk, "Level": 80},
                }
            ], [pid]

        with (
            patch.object(self.action, "_click_support_tab", side_effect=fake_click_tab),
            patch.object(self.action, "_swipe_support_list", side_effect=fake_swipe),
            patch.object(
                self.action,
                "_scroll_support_to_top",
                side_effect=lambda _c, swipes_hint=3, view_mode=2: (
                    scroll_top_calls.append(swipes_hint)
                ),
            ),
            patch.object(self.action, "_scan_live_page_cards", side_effect=fake_info2),
            patch.object(
                self.action, "_relocate_selected_box", return_value=[730, 210, 220, 90]
            ),
            patch.object(self.action, "_identify_winner_card_if_needed"),
            patch.object(self.module.time, "sleep"),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertTrue(ok)
        # During scanning: default goes down, fire goes up, water goes down;
        # after scanning ends at Tab 2 pos=2, winner relocation swipes down 1 page from top.
        self.assertEqual(
            swipe_dirs_by_tab,
            [
                ("default", True),
                ("default", True),
                ("fire", False),
                ("fire", False),
                ("water", True),
                ("water", True),
                ("fire", True),
            ],
        )
        self.assertEqual(
            visited_pages,
            [
                ("default", 0),
                ("default", 1),
                ("default", 2),
                ("fire", 2),
                ("fire", 1),
                ("fire", 0),
                ("water", 0),
                ("water", 1),
                ("water", 2),
            ],
        )
        # Only 1 scroll_to_top at the very end for winner relocation, ZERO during tab switches
        self.assertEqual(scroll_top_calls, [2])
        self.assertEqual(self.action._best_identity["player"], "fire_pos1")

    def test_v2_serpentine_scan_handles_early_top_bottom_and_dual_view_winner_on_last_tab(
        self,
    ):
        sr = self.module.support_rules
        self.shared.select_support_fast = False

        ctx, state = self._make_view_harness(initial_mode=2)
        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "custom",
                    "search_elements": ["default", "fire"],
                    "max_pages_per_tab": 3,
                    "filters": [
                        {"field": "ATK", "op": "gte", "value": 8000},
                        {"field": "AR_Lv", "op": "gte", "value": 50},
                    ],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }
        )
        tab_state = {"tab": "default", "pos": 0}
        swipe_dirs: list[tuple[str, bool]] = []
        scroll_top_calls: list[int] = []

        def fake_click_tab(_ctx, _tpl, element=None):
            tab_state["tab"] = element or "default"
            return True

        def fake_swipe(_ctx, down=True):
            swipe_dirs.append((tab_state["tab"], bool(down)))
            tab_state["pos"] = max(0, min(2, tab_state["pos"] + (1 if down else -1)))

        def fake_info2(_ctx, _img, _hint, tab, _poff, _gidx):
            pos = tab_state["pos"]
            atk = 9800 if (tab == "fire" and pos == 2) else 8400
            pid = f"{tab}_{pos}"
            return [
                {
                    "Level": 80,
                    "Skill": 100,
                    "S.A.Lv": 80,
                    "HP": 9000,
                    "ATK": atk,
                    "AR_Lv": 0,
                    "box": [730, 210, 220, 90],
                    "_band": [190, 320],
                    "_identity": {"player": pid, "HP": 9000, "ATK": atk, "Level": 80},
                }
            ], [pid]

        def fake_info1(_ctx, _img, tab, _poff, _gidx, **_kw):
            pos = tab_state["pos"]
            return [
                {
                    "Level": 0,
                    "AR_Lv": 80,
                    "is_friend": True,
                    "_band": [192, 322],
                    "_identity": {"player": f"{tab}_{pos}"},
                }
            ], [f"I1_{tab}_{pos}"]

        # Last tab ("fire") scans up (pos 2 -> 1 -> 0) ending with scroll_depth=0,
        # while winner is on "fire" at _scan_page=2 -> MUST relocate even though winner_tab == active_tab!
        with (
            patch.object(self.action, "_click_support_tab", side_effect=fake_click_tab),
            patch.object(self.action, "_swipe_support_list", side_effect=fake_swipe),
            patch.object(
                self.action,
                "_scroll_support_to_top",
                side_effect=lambda _c, swipes_hint=3, view_mode=2: (
                    scroll_top_calls.append(swipes_hint)
                ),
            ),
            patch.object(self.action, "_scan_live_page_cards", side_effect=fake_info2),
            patch.object(self.action, "_scan_info1_fields", side_effect=fake_info1),
            patch.object(
                self.action, "_relocate_selected_box", return_value=[730, 210, 220, 90]
            ),
            patch.object(self.action, "_identify_winner_card_if_needed"),
            patch.object(self.module.time, "sleep"),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertTrue(ok)
        self.assertEqual(scroll_top_calls, [])
        self.assertEqual(
            swipe_dirs,
            [
                ("default", True),
                ("default", True),
                ("fire", False),
                ("fire", False),
                ("fire", True),
                ("fire", True),
            ],
        )
        self.assertEqual(self.action._best_identity["player"], "fire_2")

    def test_v2_serpentine_scan_returns_to_first_tab_and_verifies_target_character(
        self,
    ):
        import numpy as np

        sr = self.module.support_rules
        self.shared.select_support_fast = False
        self.action.CHAR_DATA = {
            "jackfrost": {"02": {"element": "light"}},
            "marchosias": {"03": {"element": "fire"}},
        }
        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "custom",
                    "search_elements": ["default", "light"],
                    "max_pages_per_tab": 2,
                    "filters": [
                        {"field": "ATK", "op": "gte", "value": 7000},
                        {
                            "field": "character",
                            "op": "eq",
                            "value": "jackfrost",
                            "variant_id": 2,
                        },
                    ],
                    "sort": {"mode": "hp_plus_atk"},
                    "fallback": "best_score",
                }
            }
        )

        # Simulate two tabs where the same friend puts Jack Frost on tab 1 ("default")
        # and Marchosias in the exact same slot/stats on tab 2 ("light"), plus a
        # dropped first click when switching back from "light" to "default".
        sim = {
            "tab": "default",
            "pos": 0,
            "drop_return_clicks": 1,
            "clicks": [],
            "frames": {},
            "seq": 0,
        }
        tab_labels = {"default": "FREE", "light": "选择属性 天"}

        ctx = Mock()
        ctx.tasker.stopping = False

        def post_screencap():
            sim["seq"] += 1
            frame = np.full((720, 1280, 3), sim["seq"] % 250 + 1, dtype=np.uint8)
            sim["frames"][id(frame)] = (sim["tab"], sim["pos"])
            ctx.tasker.controller.cached_image = frame
            return NS(wait=lambda: None)

        def post_click(x, y):
            sim["clicks"].append((sim["tab"], x, y))
            if y == 131:
                if abs(x - 410) <= 10:
                    sim["tab"] = "light"
                elif abs(x - 145) <= 10:
                    if sim["drop_return_clicks"] > 0:
                        sim["drop_return_clicks"] -= 1
                    else:
                        sim["tab"] = "default"
            return NS(wait=lambda: None)

        def run_recognition(name, img, pipeline_override=None):
            roi = (
                ((pipeline_override or {}).get("UtilsOCR") or {})
                .get("recognition", {})
                .get("param", {})
                .get("roi")
            )
            tab_on_frame, _ = sim["frames"].get(id(img), (sim["tab"], sim["pos"]))
            if name == "UtilsOCR" and roi == [10, 90, 95, 75]:
                return NS(
                    all_results=[
                        NS(text=tab_labels[tab_on_frame], box=[18, 100, 80, 30])
                    ]
                )
            if name == "UtilsOCR" and roi == [913, 94, 362, 65]:
                return NS(all_results=[NS(text="信息2", box=[1060, 108, 120, 36])])
            return NS(all_results=[])

        ctx.tasker.controller.post_screencap.side_effect = post_screencap
        ctx.tasker.controller.post_click.side_effect = post_click
        ctx.run_recognition.side_effect = run_recognition

        def fake_swipe(_ctx, down=True):
            sim["pos"] = max(0, min(1, sim["pos"] + (1 if down else -1)))

        def fake_scan(_ctx, img, _hint, _tab, _poff, _gidx):
            tab_on_frame, pos_on_frame = sim["frames"][id(img)]
            if tab_on_frame == "default" and pos_on_frame == 0:
                card = {
                    "Level": 90,
                    "Skill": 100,
                    "S.A.Lv": 10,
                    "HP": 12489,
                    "ATK": 7675,
                    "AR_Lv": 0,
                    "character_name": "jackfrost",
                    "character_id": 2,
                    "element": "light",
                    "box": [730, 433, 220, 95],
                    "_band": [411, 543],
                    "_identity": {
                        "player": "P_shared",
                        "Level": 90,
                        "HP": 12489,
                        "ATK": 7675,
                    },
                }
                return [card], ["P_shared_default_p0"]
            if tab_on_frame == "light" and pos_on_frame == 0:
                # Same player and same slot/stats on tab 2, but different character!
                card = {
                    "Level": 90,
                    "Skill": 100,
                    "S.A.Lv": 10,
                    "HP": 12489,
                    "ATK": 7675,
                    "AR_Lv": 0,
                    "character_name": "marchosias",
                    "character_id": 3,
                    "element": "light",
                    "box": [730, 433, 220, 95],
                    "_band": [411, 543],
                    "_identity": {
                        "player": "P_shared",
                        "Level": 90,
                        "HP": 12489,
                        "ATK": 7675,
                    },
                }
                return [card], ["P_shared_light_p0"]
            card = {
                "Level": 80,
                "Skill": 100,
                "S.A.Lv": 1,
                "HP": 8000,
                "ATK": 7100,
                "AR_Lv": 0,
                "character_name": "moritaka",
                "character_id": 5,
                "element": "fire",
                "box": [730, 210, 220, 90],
                "_band": [188, 315],
                "_identity": {
                    "player": f"other_{tab_on_frame}_{pos_on_frame}",
                    "Level": 80,
                    "HP": 8000,
                    "ATK": 7100,
                },
            }
            return [card], [f"other_{tab_on_frame}_{pos_on_frame}"]

        with (
            patch.object(self.action, "_wait_support_ready"),
            patch.object(self.action, "_swipe_support_list", side_effect=fake_swipe),
            patch.object(self.action, "_scan_live_page_cards", side_effect=fake_scan),
            patch.object(self.action, "_enrich_cards_with_character_and_ar"),
            patch.object(self.action, "_identify_winner_card_if_needed"),
            patch.object(self.module.time, "sleep"),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertTrue(ok)
        # Final card click must happen on "default" tab inside Jack Frost's box, never on "light"
        card_clicks = [(t, x, y) for (t, x, y) in sim["clicks"] if y != 131]
        self.assertEqual(len(card_clicks), 1)
        clicked_tab, cx, cy = card_clicks[0]
        self.assertEqual(clicked_tab, "default")
        self.assertTrue(730 <= cx <= 950)
        self.assertTrue(433 <= cy <= 528)

    def test_v2_relocate_rejects_mismatched_character_and_aborts_on_stuck_tab(self):
        import numpy as np

        sr = self.module.support_rules
        self.shared.select_support_fast = False
        self.action._best_identity = {
            "player": "P_shared",
            "Level": 90,
            "HP": 12489,
            "ATK": 7675,
            "character_name": "jackfrost",
            "character_id": 2,
            "tab": "default",
        }
        fake_frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.ctx.tasker.controller.cached_image = fake_frame
        self.ctx.tasker.controller.post_screencap.return_value.wait.return_value = None

        wrong_card = {
            "Level": 90,
            "HP": 12489,
            "ATK": 7675,
            "character_name": "marchosias",
            "character_id": 3,
            "box": [730, 433, 220, 95],
            "_band": [411, 543],
            "_identity": {
                "player": "P_shared",
                "Level": 90,
                "HP": 12489,
                "ATK": 7675,
            },
        }
        with patch.object(
            self.action,
            "_scan_live_page_cards",
            return_value=([wrong_card], ["P_shared"]),
        ):
            self.assertIsNone(self.action._relocate_selected_box(self.ctx, view_mode=2))

        # Also verify _run_v2_rule aborts without clicking if returning to winner_tab fails verification
        rule = sr.normalize_support_rule(
            {
                "rule": {
                    "search_level": "custom",
                    "search_elements": ["default", "light"],
                    "max_pages_per_tab": 1,
                    "filters": [{"field": "ATK", "op": "gte", "value": 7000}],
                    "sort": {"mode": "atk"},
                    "fallback": "best_score",
                }
            }
        )
        state = {"tab": "default", "clicks": []}
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = fake_frame
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = None
        ctx.tasker.controller.post_click.side_effect = lambda x, y: (
            state["clicks"].append((x, y)) or NS(wait=lambda: None)
        )
        ctx.run_recognition.return_value = NS(all_results=[])

        def fake_scan_tabs(_ctx, _img, _hint, tab, _poff, _gidx):
            state["tab"] = tab
            atk = 9000 if tab == "default" else 7500
            return [
                {
                    "Level": 90,
                    "Skill": 100,
                    "S.A.Lv": 10,
                    "HP": 12000,
                    "ATK": atk,
                    "AR_Lv": 0,
                    "character_name": "jackfrost" if tab == "default" else "marchosias",
                    "character_id": 2 if tab == "default" else 3,
                    "box": [730, 433, 220, 95],
                    "_band": [411, 543],
                    "_identity": {
                        "player": f"p_{tab}",
                        "Level": 90,
                        "HP": 12000,
                        "ATK": atk,
                    },
                }
            ], [f"p_{tab}"]

        with (
            patch.object(self.action, "_click_support_tab", return_value=True),
            patch.object(self.action, "_verify_support_tab_active", return_value=False),
            patch.object(self.action, "_wait_support_ready"),
            patch.object(
                self.action, "_scan_live_page_cards", side_effect=fake_scan_tabs
            ),
            patch.object(self.action, "_enrich_cards_with_character_and_ar"),
        ):
            ok = self.action._run_v2_rule(ctx, rule, {})

        self.assertFalse(ok)
        # Only tab retry click (y=131), zero card clicks
        self.assertEqual([c for c in state["clicks"] if c[1] != 131], [])


if __name__ == "__main__":
    unittest.main()
