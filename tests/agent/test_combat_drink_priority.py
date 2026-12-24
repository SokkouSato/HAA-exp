"""Tests for target-AP stamina potion OCR parsing, Mini->Half->All priority, and safety guards."""

import json
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock

import numpy as np
from maa.define import Rect
from agent_modules import load_agent_module


def _ocr_box(text, box):
    return NS(text=text, box=box)


def _dialog_ocr_results(
    mini=0, half=7, full=8, stone=89, mini_ap=10, half_ap=36, full_ap=72
):
    items = [
        _ocr_box("体力不足。是否要使用道具恢复体力？", [420, 165, 440, 34]),
        _ocr_box(f"使用转光石，体力+{full_ap}（剩余{stone}个）", [455, 255, 360, 32]),
        _ocr_box(
            f"使用全体力补充液，体力+{full_ap}（剩余{full}个）", [445, 342, 410, 32]
        ),
        _ocr_box(
            f"使用半体力补充液，体力+{half_ap}（剩余{half}个）", [445, 428, 410, 32]
        ),
        _ocr_box(
            f"使用1个微体力补充液，体力+{mini_ap}（剩余{mini}个）", [440, 514, 430, 32]
        ),
    ]
    return NS(best_result=items[0], filtered_results=items, all_results=items)


class CombatDrinkTargetApTests(unittest.TestCase):
    def setUp(self):
        self.shared = NS(
            current_lang="cn",
            IGNORE_LIST=[],
            drink_times=dict(All=0, Half=0, Mini=0, Ranpoil=0),
        )
        self.module = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
        )
        self.action = self.module.CombatDrink()
        self.context = Mock()
        self.context.tasker.stopping = False
        self.context.run_action.return_value = NS(success=True)
        self.context.run_task.return_value = NS(status=NS(succeeded=True))

    def test_parse_figure3_cn_dialog_excludes_stone_and_computes_inventory(self):
        ocr_res = _dialog_ocr_results(mini=0, half=7, full=8, stone=89)
        inv = self.module.parse_stamina_dialog(ocr_res.filtered_results)

        self.assertEqual(set(inv.keys()), {"Mini", "Half", "All"})
        self.assertEqual(inv["Mini"]["remaining"], 0)
        self.assertEqual(inv["Mini"]["restore_ap"], 10)
        self.assertEqual(inv["Half"]["remaining"], 7)
        self.assertEqual(inv["Half"]["restore_ap"], 36)
        self.assertEqual(inv["All"]["remaining"], 8)
        self.assertEqual(inv["All"]["restore_ap"], 72)
        total_ap = sum(v["remaining"] * v["restore_ap"] for v in inv.values())
        self.assertEqual(total_ap, 828)

    def test_parse_merged_horizontal_ocr_fragments_and_four_languages(self):
        # Simulate PaddleOCR splitting one CN row into 3 boxes on the same Y line
        split_cn = [
            _ocr_box("使用转光石，", [455, 255, 130, 30]),
            _ocr_box("体力+72（剩余89个）", [590, 256, 200, 30]),
            _ocr_box("使用半体力补充液，", [445, 428, 210, 30]),
            _ocr_box("体力+36", [660, 429, 90, 30]),
            _ocr_box("（剩余7个）", [755, 430, 100, 30]),
        ]
        inv_cn = self.module.parse_stamina_dialog(split_cn)
        self.assertEqual(inv_cn["Half"]["remaining"], 7)
        self.assertEqual(inv_cn["Half"]["restore_ap"], 36)
        self.assertEqual(inv_cn["Half"]["box"], [445, 428, 410, 32])
        self.assertEqual(inv_cn["All"]["remaining"], 0)

        samples = {
            "tw": [
                _ocr_box("使用轉光石，體力+72（剩餘50個）", [450, 255, 360, 32]),
                _ocr_box("使用全體力補充液，體力+72（剩餘3個）", [445, 342, 400, 32]),
                _ocr_box("使用半體力補充液，體力+36（剩餘4個）", [445, 428, 400, 32]),
                _ocr_box(
                    "使用1個微體力補充液，體力+10（剩餘5個）", [440, 514, 420, 32]
                ),
            ],
            "jp": [
                _ocr_box(
                    "転光石を使用してスタミナを+72回復(残り50個)", [450, 255, 400, 32]
                ),
                _ocr_box(
                    "スタミナドリンクを使用してスタミナを+72回復(残り3個)",
                    [445, 342, 420, 32],
                ),
                _ocr_box(
                    "スタミナハーフを使用してスタミナを+36回復(残り4個)",
                    [445, 428, 420, 32],
                ),
                _ocr_box(
                    "スタミナドリンクミニを1個使用してスタミナを+10回復(残り5個)",
                    [440, 514, 440, 32],
                ),
            ],
            "en": [
                _ocr_box(
                    "Use 1 Transient Stone to recover +72 Stamina (50 left)",
                    [450, 255, 400, 32],
                ),
                _ocr_box(
                    "Use 1 Stamina Drink to recover +72 Stamina (3 left)",
                    [445, 342, 420, 32],
                ),
                _ocr_box(
                    "Use 1 Stamina Major to recover +36 Stamina (4 left)",
                    [445, 428, 420, 32],
                ),
                _ocr_box(
                    "Use 1 Stamina Minor to recover +10 Stamina (5 left)",
                    [440, 514, 420, 32],
                ),
            ],
        }
        for lang, rows in samples.items():
            with self.subTest(lang=lang):
                inv = self.module.parse_stamina_dialog(rows)
                self.assertEqual(inv["Mini"]["remaining"], 5)
                self.assertEqual(inv["Mini"]["restore_ap"], 10)
                self.assertEqual(inv["Half"]["remaining"], 4)
                self.assertEqual(inv["Half"]["restore_ap"], 36)
                self.assertEqual(inv["All"]["remaining"], 3)
                self.assertEqual(inv["All"]["restore_ap"], 72)

    def test_priority_mini_then_half_then_all_and_skips_zero_stock(self):
        # Inventory starts with Mini=1, Half=1, All=2, Stone=89; target_ap=110
        stock = {"mini": 1, "half": 1, "full": 2}
        clicked_boxes = []

        def fake_recognition(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"].get("expected")
            if expected == [""]:
                return _dialog_ocr_results(**stock)
            if expected == "确定":
                return NS(best_result=_ocr_box("确定", Rect(540, 400, 100, 40)))
            return NS(best_result=None, filtered_results=[])

        def fake_action(entry, box, pipeline_override):
            json.dumps(pipeline_override)
            clicked_boxes.append(list(box))
            # Deduct from simulated stock when potion row is clicked
            if list(box) == [440, 514, 430, 32]:
                stock["mini"] -= 1
            elif list(box) == [445, 428, 410, 32]:
                stock["half"] -= 1
            elif list(box) == [445, 342, 410, 32]:
                stock["full"] -= 1
            return NS(success=True)

        self.context.run_recognition.side_effect = fake_recognition
        self.context.run_action.side_effect = fake_action
        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps({"target_ap": 110}),
        )

        # 1st drink: Mini (+10 -> total 10/110)
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Mini"], 1)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 10)

        # 2nd drink: Mini=0 skipped -> Half (+36 -> total 46/110)
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Half"], 1)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 46)

        # 3rd drink: Mini=0, Half=0 skipped -> All (+72 -> total 118/110 >= 110)
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["All"], 1)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 118)

        # 4th popup: target already reached (118 >= 110) -> stops drinking & clicks 返回
        self.context.run_task.reset_mock()
        self.assertFalse(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["All"], 1)
        back_param = self.context.run_task.call_args.kwargs["pipeline_override"][
            "UtilsOCR"
        ]["recognition"]["param"]
        self.assertEqual(back_param["expected"], "返回")

        # Never clicked Transient Stone row [455, 255, 360, 32]
        self.assertNotIn([455, 255, 360, 32], clicked_boxes)

    def test_figure3_stock_skips_zero_mini_logs_828_and_uses_half(self):
        self.module.logger.info.reset_mock()

        def fake_recognition(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"].get("expected")
            if expected == [""]:
                return _dialog_ocr_results(mini=0, half=7, full=8, stone=89)
            if expected == "确定":
                return NS(best_result=_ocr_box("确定", [540, 400, 100, 40]))
            return NS(best_result=None, filtered_results=[])

        self.context.run_recognition.side_effect = fake_recognition
        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps({"target_ap": 100}),
        )

        self.assertTrue(self.action.run(self.context, argv))
        # Clicked Half row [445, 428, 410, 32], NOT Mini or Stone
        first_click_box = self.context.run_action.call_args_list[0].args[1]
        self.assertEqual(first_click_box, [445, 428, 410, 32])
        self.assertEqual(self.shared.drink_times["Half"], 1)
        self.assertEqual(self.shared.drink_times["Mini"], 0)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 36)

        info_logs = [
            str(c.args[0]) for c in self.module.logger.info.call_args_list if c.args
        ]
        self.assertTrue(
            any(
                "总计可补充 828 体力" in m and "剩余需补充 100 体力" in m
                for m in info_logs
            ),
            info_logs,
        )
        self.assertTrue(any("+36" in m and "36/100" in m for m in info_logs), info_logs)

    def test_all_potions_exhausted_exits_gracefully_without_clicking_stone(self):
        self.context.run_recognition.return_value = _dialog_ocr_results(
            mini=0, half=0, full=0, stone=89
        )
        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps({"target_ap": 100}),
        )

        self.assertFalse(self.action.run(self.context, argv))
        self.context.run_action.assert_not_called()
        self.assertEqual(self.shared.drink_times["Mini"], 0)
        self.assertEqual(self.shared.drink_times["Half"], 0)
        self.assertEqual(self.shared.drink_times["All"], 0)
        back_param = self.context.run_task.call_args.kwargs["pipeline_override"][
            "UtilsOCR"
        ]["recognition"]["param"]
        self.assertEqual(back_param["expected"], "返回")

    def test_zero_or_invalid_or_legacy_unparseable_params_fallback_to_zero_without_crash(
        self,
    ):
        for raw in (
            "{}",
            "",
            "{invalid json",
            json.dumps({"target_ap": 0}),
            json.dumps({"target_ap": ""}),
            json.dumps({"target_ap": "not_a_number"}),
            json.dumps({"target_ap": -50}),
            json.dumps({"All": "", "Half": "bad", "Mini": None}),
        ):
            with self.subTest(raw=raw):
                self.context.run_action.reset_mock()
                self.context.run_task.reset_mock()
                ok = self.action.run(
                    self.context,
                    NS(node_name="Global.AutoCombat.Drink1", custom_action_param=raw),
                )
                self.assertFalse(ok)
                self.context.run_action.assert_not_called()

    def test_native_boxes_and_unconfirmed_use_stop_after_first_attempt(self):
        def dispatch(entry, box, pipeline_override):
            json.dumps(pipeline_override)
            return NS(success=True)

        self.context.run_action.side_effect = dispatch
        self.context.run_recognition.side_effect = [
            _dialog_ocr_results(mini=2, half=3, full=4, stone=89),
            NS(best_result=NS(box=Rect(540, 400, 100, 40), text="确定")),
        ]
        self.context.run_task.return_value = NS(status=NS(succeeded=False))
        self.assertFalse(
            self.action.run(
                self.context,
                NS(
                    node_name="Global.AutoCombat.Drink1",
                    custom_action_param=json.dumps({"target_ap": 100}),
                ),
            )
        )
        self.assertEqual(self.shared.drink_times["Mini"], 1)
        self.assertEqual(self.shared.drink_times["Half"], 0)
        self.assertEqual(self.context.run_action.call_count, 2)

    def test_cancelled_task_does_not_attempt_potion_use(self):
        self.context.tasker.stopping = True
        self.action.drink = Mock(return_value=True)
        self.assertFalse(
            self.action.run(
                self.context,
                NS(
                    node_name="Global.AutoCombat.Drink1",
                    custom_action_param=json.dumps({"target_ap": 100}),
                ),
            )
        )
        self.action.drink.assert_not_called()

    def test_dp_ranpoil_mode_still_works_for_dungeon(self):
        self.context.run_recognition.side_effect = [
            NS(best_result=_ocr_box("DP", [400, 200, 120, 40])),
            NS(best_result=_ocr_box("确定", [540, 400, 100, 40])),
        ]
        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps({"Ranpoil": 2}),
        )
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Ranpoil"], 1)

    def test_tiny_dll_cn_fast_path_skips_utils_ocr_and_excludes_stone(self):
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("使用转光石，体力+72（剩余89个）", 0.96),
            ("使用全体力补充液，体力+72（剩余8个）", 0.97),
            ("使用半体力补充液，体力+36（剩余7个）", 0.96),
            ("使用1个微体力补充液，体力+10（剩余0个）", 0.97),
        ]
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
            tiny_ocr_ctypes=fake_tiny,
        )
        action = mod.CombatDrink()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)

        inv = action._scan_stamina_dialog(ctx, lang="cn")
        ctx.run_recognition.assert_not_called()
        fake_engine.recognize_batch_bgr.assert_called_once()
        self.assertEqual(set(inv.keys()), {"Mini", "Half", "All"})
        self.assertEqual(inv["Mini"]["remaining"], 0)
        self.assertEqual(inv["Mini"]["restore_ap"], 10)
        self.assertEqual(inv["Half"]["remaining"], 7)
        self.assertEqual(inv["Half"]["restore_ap"], 36)
        self.assertEqual(inv["Half"]["box"], [470, 412, 440, 38])
        self.assertEqual(inv["All"]["remaining"], 8)
        self.assertEqual(inv["All"]["restore_ap"], 72)

    def test_tiny_dll_non_cn_and_parse_anomaly_fallback_to_utils_ocr(self):
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("garbled text", 0.40),
            ("使用全体力补充液", 0.95),
            ("使用半体力补充液", 0.95),
            ("使用微体力补充液", 0.95),
        ]
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
            tiny_ocr_ctypes=fake_tiny,
        )
        action = mod.CombatDrink()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx.run_recognition.return_value = _dialog_ocr_results(
            mini=1, half=2, full=3, stone=89
        )

        # 1) Non-CN skips Tiny DLL completely and uses UtilsOCR
        inv_jp = action._scan_stamina_dialog(ctx, lang="jp")
        fake_engine.recognize_batch_bgr.assert_not_called()
        self.assertEqual(ctx.run_recognition.call_count, 1)
        self.assertEqual(inv_jp["Mini"]["remaining"], 1)

        # 2) CN with garbled/low-conf Tiny output falls back cleanly to UtilsOCR
        inv_cn = action._scan_stamina_dialog(ctx, lang="cn")
        fake_engine.recognize_batch_bgr.assert_called_once()
        self.assertEqual(ctx.run_recognition.call_count, 2)
        self.assertEqual(inv_cn["Half"]["remaining"], 2)

    def test_parse_stage_ap_cost_multilingual_and_excludes_restore_or_ratio(self):
        self.assertEqual(
            self.module.parse_stage_ap_cost("消耗体力：45 敌人等级：50"), 45
        )
        self.assertEqual(self.module.parse_stage_ap_cost("消耗體力：25"), 25)
        self.assertEqual(self.module.parse_stage_ap_cost("消費スタミナ:30"), 30)
        self.assertEqual(self.module.parse_stage_ap_cost("Stamina Cost: 40"), 40)
        self.assertIsNone(self.module.parse_stage_ap_cost("使用半体力补充液，体力+36"))
        self.assertIsNone(self.module.parse_stage_ap_cost("体力 36/72"))

    def test_try_detect_stage_ap_cost_tiny_reads_cost_and_falls_back_safely(self):
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("消耗体力：15", 0.95),
            ("消耗体力：25", 0.94),
            ("消耗体力：45", 0.96),
        ]
        frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.assertEqual(
            self.module.try_detect_stage_ap_cost_tiny(
                frame, lang="cn", engine=fake_engine
            ),
            45,
        )
        # Low confidence or non-CN returns None cleanly
        fake_engine.recognize_batch_bgr.return_value = [("消耗体力：45", 0.20)]
        self.assertIsNone(
            self.module.try_detect_stage_ap_cost_tiny(
                frame, lang="cn", engine=fake_engine
            )
        )
        self.assertIsNone(
            self.module.try_detect_stage_ap_cost_tiny(
                frame, lang="jp", engine=fake_engine
            )
        )

    def test_consume_ap_goal_mode_persists_across_ephemeral_int_handle_wrappers(self):
        info_mod = load_agent_module("agent/utils/info_share.py")
        real_shared = info_mod.InfoShare()
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=real_shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
        )
        action = mod.CombatDrink()

        def make_ephemeral_ctx(handle_addr: int):
            ctx = Mock()
            ctx.tasker = NS(
                _handle=handle_addr,
                _own=False,
                stopping=False,
                controller=Mock(cached_image=None),
            )
            ctx.run_action.return_value = NS(success=True)
            ctx.run_task.return_value = NS(status=NS(succeeded=True))
            ctx.run_recognition.side_effect = lambda entry, image, pipeline_override: (
                _dialog_ocr_results(mini=0, half=3, full=8, stone=90)
                if pipeline_override[entry]["recognition"]["param"].get("expected")
                == [""]
                else NS(best_result=_ocr_box("确定", [540, 400, 100, 40]))
            )
            return ctx

        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps(
                {
                    "challenge_goal_mode": "consume_ap",
                    "challenge_goal_value": 90,
                    "target_ap": 90,
                    "stage_ap_cost": 45,
                }
            ),
        )

        # 1st Drink1 with ephemeral Tasker wrapper #1 -> remaining=90 >= 45 -> drinks Half (+36)
        ctx1 = make_ephemeral_ctx(0x21D12345678)
        self.assertTrue(action.run(ctx1, argv))
        del ctx1

        # 2nd Drink1 with brand-new ephemeral wrapper #2 (same int handle) -> MUST see RestoredAP=36 and drink again
        ctx2 = make_ephemeral_ctx(0x21D12345678)
        self.assertTrue(action.run(ctx2, argv))
        self.assertEqual(real_shared.session_for(ctx2).drink_times["RestoredAP"], 72)
        # Simulate 2 runs completed -> consumed_ap = 90
        real_shared.session_for(ctx2).consumed_ap = 90
        del ctx2

        # 3rd Drink1 with ephemeral wrapper #3 -> consumed=90 >= 90 -> stops drinking!
        ctx3 = make_ephemeral_ctx(0x21D12345678)
        self.assertFalse(action.run(ctx3, argv))
        ctx3.run_action.assert_not_called()
        real_shared.clear_all_sessions()

    def test_consume_ap_goal_mode_respects_consumed_ap_from_completed_runs(self):
        self.shared.stage_ap_cost = 45
        self.shared.consumed_ap = 90  # 2 runs completed with natural AP
        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps(
                {
                    "challenge_goal_mode": "consume_ap",
                    "challenge_goal_value": 90,
                    "target_ap": 90,
                }
            ),
        )
        # Already consumed 90/90 -> stops without drinking any potion
        self.assertFalse(self.action.run(self.context, argv))
        self.context.run_action.assert_not_called()

    def test_challenge_count_goal_mode_drinks_mini_half_all_until_count_reached(self):
        self.shared.counter = 1
        self.shared.completed_runs = 0
        stock = {"mini": 1, "half": 1, "full": 1}

        def fake_recognition(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"].get("expected")
            if expected == [""]:
                return _dialog_ocr_results(**stock)
            if expected == "确定":
                return NS(best_result=_ocr_box("确定", [540, 400, 100, 40]))
            return NS(best_result=None, filtered_results=[])

        def fake_action(entry, box, pipeline_override):
            if list(box) == [440, 514, 430, 32]:
                stock["mini"] -= 1
            elif list(box) == [445, 428, 410, 32]:
                stock["half"] -= 1
            elif list(box) == [445, 342, 410, 32]:
                stock["full"] -= 1
            return NS(success=True)

        self.context.run_recognition.side_effect = fake_recognition
        self.context.run_action.side_effect = fake_action

        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps(
                {
                    "challenge_goal_mode": "challenge_count",
                    "challenge_goal_value": 2,
                }
            ),
        )

        # 0/2 completed -> drinks Mini
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Mini"], 1)

        # 1/2 completed -> Mini exhausted -> drinks Half
        self.shared.completed_runs = 1
        self.shared.counter = 2
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Half"], 1)

        # 2/2 completed -> stops drinking, closes popup
        self.shared.completed_runs = 2
        self.shared.counter = 3
        self.context.run_action.reset_mock()
        self.assertFalse(self.action.run(self.context, argv))
        self.context.run_action.assert_not_called()

    def test_consume_ap_zero_skips_with_warning_without_drinking(self):
        self.module.logger.error.reset_mock()
        self.module.logger.warning.reset_mock()
        self.module.logger.info.reset_mock()

        for node_name in ("Global.AutoCombat.PreDrink", "Global.AutoCombat.Drink1"):
            with self.subTest(node_name=node_name):
                self.context.run_action.reset_mock()
                self.context.run_task.reset_mock()
                argv = NS(
                    node_name=node_name,
                    custom_action_param=json.dumps(
                        {
                            "challenge_goal_mode": "consume_ap",
                            "challenge_goal_value": 0,
                            "target_ap": 0,
                        }
                    ),
                )
                self.assertFalse(self.action.run(self.context, argv))
                self.context.run_action.assert_not_called()

        self.module.logger.error.assert_not_called()
        warn_logs = [
            str(c.args[0]) for c in self.module.logger.warning.call_args_list if c.args
        ]
        self.assertTrue(
            any("目标消耗体力为 0" in m for m in warn_logs),
            warn_logs,
        )

    def test_counter_stops_immediately_when_next_run_would_exceed_consume_ap_goal(self):
        info_mod = load_agent_module("agent/utils/info_share.py")
        real_shared = info_mod.InfoShare()
        counter_mod = load_agent_module(
            "agent/custom/action/counter.py", info_share=real_shared
        )
        counter = counter_mod.Counter()
        ctx = Mock()
        ctx.tasker = NS(id="t-ap-45")
        ctx.get_node_data.return_value = {
            "action": {
                "type": "Custom",
                "param": {
                    "custom_action": "CombatDrink",
                    "custom_action_param": {
                        "challenge_goal_mode": "consume_ap",
                        "challenge_goal_value": 45,
                        "target_ap": 45,
                    },
                },
            }
        }
        argv = NS(node_name="Global.AutoCombat.Count", custom_action_param="999")
        session = real_shared.session_for(ctx)
        session.stage_ap_cost = 25

        # Run 1 completed: 25/45 AP -> next run would be 25+25=50 > 45 -> MUST stop after Run 1!
        session.completed_runs = 1
        session.consumed_ap = 25
        self.assertFalse(counter.run(ctx, argv))
        self.assertEqual(session.counter, 1)
        self.assertEqual(session.consumed_ap, 0)
        real_shared.clear_all_sessions()

    def test_counter_stops_immediately_when_consume_ap_is_zero(self):
        info_mod = load_agent_module("agent/utils/info_share.py")
        real_shared = info_mod.InfoShare()
        counter_mod = load_agent_module(
            "agent/custom/action/counter.py", info_share=real_shared
        )
        counter = counter_mod.Counter()
        ctx = Mock()
        ctx.tasker = NS(id="t-ap-0")
        ctx.get_node_data.return_value = {
            "action": {
                "param": {
                    "custom_action_param": {
                        "challenge_goal_mode": "consume_ap",
                        "challenge_goal_value": 0,
                        "target_ap": 0,
                    }
                }
            }
        }
        session = real_shared.session_for(ctx)
        session.stage_ap_cost = 45
        session.completed_runs = 0
        session.consumed_ap = 0
        argv = NS(node_name="Global.AutoCombat.Count", custom_action_param="999")

        self.assertFalse(counter.run(ctx, argv))
        self.assertEqual(session.counter, 1)
        real_shared.clear_all_sessions()

    def test_strict_consume_ap_scenarios_target_0_30_45_60_against_45_cost(self):
        """Covers exact user-required matrix: target=0 skip, target=30 skip, target=45->1 run, target=60->1 run."""
        info_mod = load_agent_module("agent/utils/info_share.py")
        real_shared = info_mod.InfoShare(single_tasker_mode=True)
        qs_mod = load_agent_module(
            "agent/custom/action/quest_select.py", info_share=real_shared
        )
        cd_mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=real_shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
        )
        ct_mod = load_agent_module(
            "agent/custom/action/counter.py", info_share=real_shared
        )
        qs, cd, ct = qs_mod.QuestSelect(), cd_mod.CombatDrink(), ct_mod.Counter()

        def make_ctx(target_ap: int):
            ctx = Mock()
            ctx.tasker = NS(
                _handle=0xABC,
                stopping=False,
                controller=NS(
                    cached_image=None,
                    post_screencap=Mock(return_value=NS(wait=Mock())),
                ),
            )
            ctx.run_action.return_value = NS(success=True)
            ctx.run_task.return_value = NS(status=NS(succeeded=True))
            selected = NS(text="经验值强化的授课(3)", box=[705, 552, 298, 41])
            cost_3 = NS(text="消耗体力：45", box=[856, 613, 136, 24])
            ctx.run_recognition.side_effect = (
                lambda entry, img, pipeline_override=None: (
                    NS(
                        best_result=selected,
                        filtered_results=[selected],
                        all_results=[selected, cost_3],
                    )
                    if pipeline_override[entry]["recognition"]["param"].get("roi")
                    == qs.QUEST_ROI
                    else (
                        _dialog_ocr_results(mini=0, half=0, full=9, stone=90)
                        if pipeline_override[entry]["recognition"]["param"].get(
                            "expected"
                        )
                        == [""]
                        else NS(best_result=_ocr_box("确定", [540, 400, 100, 40]))
                    )
                )
            )
            ctx.get_node_data.return_value = {
                "action": {
                    "param": {
                        "custom_action_param": {
                            "challenge_goal_mode": "consume_ap",
                            "challenge_goal_value": target_ap,
                            "target_ap": target_ap,
                        }
                    }
                }
            }
            return ctx

        # 1) target=0 -> QuestSelect skips immediately with warning, never clicks quest
        real_shared.clear_all_sessions()
        qs_mod.logger.warning.reset_mock()
        ctx0 = make_ctx(0)
        self.assertFalse(
            qs.run(
                ctx0,
                NS(
                    node_name="DailyRes.Exp.Entry",
                    custom_action_param='{"name":"经验","difficulty":"（3）"}',
                ),
            )
        )
        ctx0.run_action.assert_not_called()
        qs_mod.logger.warning.assert_called()

        # 2) target=30, cost=45 -> QuestSelect reads 45, skips before clicking; PreDrink also refuses to drink
        real_shared.clear_all_sessions()
        ctx30 = make_ctx(30)
        self.assertFalse(
            qs.run(
                ctx30,
                NS(
                    node_name="DailyRes.Exp.Entry",
                    custom_action_param='{"name":"经验","difficulty":"（3）"}',
                ),
            )
        )
        ctx30.run_action.assert_not_called()
        self.assertFalse(
            cd.run(
                ctx30,
                NS(
                    node_name="Global.AutoCombat.PreDrink",
                    custom_action_param=json.dumps(
                        {
                            "challenge_goal_mode": "consume_ap",
                            "challenge_goal_value": 30,
                        }
                    ),
                ),
            )
        )

        # 3) target=45, cost=45 -> QuestSelect enters, PreDrink allows 1 potion, after 1 run Counter & Drink1 stop strictly!
        for target_ap in (45, 60):
            with self.subTest(target_ap=target_ap):
                real_shared.clear_all_sessions()
                ctx = make_ctx(target_ap)
                self.assertTrue(
                    qs.run(
                        ctx,
                        NS(
                            node_name="DailyRes.Exp.Entry",
                            custom_action_param='{"name":"经验","difficulty":"（3）"}',
                        ),
                    )
                )
                sess = real_shared.session_for(ctx)
                self.assertEqual(sess.stage_ap_cost, 45)
                # PreDrink allowed before 1st run (consumed=0, remaining=target_ap >= 45)
                drink_argv = NS(
                    node_name="Global.AutoCombat.PreDrink",
                    custom_action_param=json.dumps(
                        {
                            "challenge_goal_mode": "consume_ap",
                            "challenge_goal_value": target_ap,
                        }
                    ),
                )
                self.assertTrue(cd.run(ctx, drink_argv))
                # 1st battle finishes -> consumed_ap = 45
                sess.completed_runs = 1
                sess.consumed_ap = 45
                # Drink1 refuses to drink another potion (remaining 0 or 15 < 45)
                self.assertFalse(
                    cd.run(
                        ctx,
                        NS(
                            node_name="Global.AutoCombat.Drink1",
                            custom_action_param=json.dumps(
                                {
                                    "challenge_goal_mode": "consume_ap",
                                    "challenge_goal_value": target_ap,
                                }
                            ),
                        ),
                    )
                )
                # Counter stops immediately after 1st battle (45+45=90 > target_ap)
                self.assertFalse(
                    ct.run(
                        ctx,
                        NS(
                            node_name="Global.AutoCombat.Count",
                            custom_action_param="999",
                        ),
                    )
                )

    def test_quest_ap_tiny_row_rois_cover_real_exp_n3_45_box(self):
        """Ensures real box [856, 613, 136, 24] ('消耗体力：45') is completely inside row 3 ROI."""
        bx, by, bw, bh = 856, 613, 136, 24
        rx, ry, rw, rh = self.module.QUEST_AP_TINY_ROW_ROIS[2]
        self.assertLessEqual(rx, bx)
        self.assertLessEqual(ry, by)
        self.assertGreaterEqual(rx + rw, bx + bw)
        self.assertGreaterEqual(ry + rh, by + bh)

    def test_quest_select_records_stage_ap_cost_from_selected_row(self):
        info_mod = load_agent_module("agent/utils/info_share.py")
        real_shared = info_mod.InfoShare()
        qs_mod = load_agent_module(
            "agent/custom/action/quest_select.py", info_share=real_shared
        )
        qs = qs_mod.QuestSelect()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = None
        selected = NS(text="赚取金币的打工（3）", box=[650, 560, 260, 38])
        cost_1 = NS(text="消耗体力：15", box=[760, 320, 180, 30])
        cost_3 = NS(text="消耗体力：45", box=[760, 590, 180, 30])
        ctx.run_recognition.return_value = NS(
            best_result=selected,
            filtered_results=[selected],
            all_results=[cost_1, selected, cost_3],
        )
        ctx.run_action.return_value = NS(success=True)

        ok = qs.run(
            ctx,
            NS(
                node_name="DailyRes.Coin.Entry",
                custom_action_param=json.dumps(
                    {"name": "金币", "difficulty": ["（3）"]}
                ),
            ),
        )
        self.assertTrue(ok)
        self.assertEqual(real_shared.session_for(ctx).stage_ap_cost, 45)
        real_shared.clear_all_sessions()

    def test_auto_use_ranpoil_true_uses_unlimited_until_empty_and_fails(self):
        # 4 consecutive DP popups succeed without hitting a fixed bottle cap
        for expected_count in range(1, 5):
            self.context.run_recognition.side_effect = [
                NS(
                    best_result=_ocr_box(
                        "使用灯油恢复DP（剩余2个）", [400, 200, 240, 40]
                    )
                ),
                NS(best_result=_ocr_box("确定", [540, 400, 100, 40])),
            ]
            argv = NS(
                node_name="Global.AutoCombat.Drink1",
                custom_action_param=json.dumps(
                    {"auto_use_ranpoil": True, "fail_on_ranpoil_empty": True}
                ),
            )
            self.assertTrue(self.action.run(self.context, argv))
            self.assertEqual(self.shared.drink_times["Ranpoil"], expected_count)

        # Case A: Ranpoil remaining == 0 -> logs error, closes popup, returns False without clicking Ranpoil
        self.module.logger.error.reset_mock()
        self.context.run_action.reset_mock()
        self.context.run_task.reset_mock()
        self.context.run_recognition.side_effect = [
            NS(best_result=_ocr_box("使用灯油恢复DP（剩余0个）", [400, 200, 240, 40]))
        ]
        argv_pre = NS(
            node_name="Global.AutoCombat.PreDrink",
            custom_action_param=json.dumps(
                {"auto_use_ranpoil": True, "fail_on_ranpoil_empty": True}
            ),
        )
        self.assertFalse(self.action.run(self.context, argv_pre))
        self.context.run_action.assert_not_called()
        self.assertEqual(self.shared.drink_times["Ranpoil"], 4)
        self.module.logger.error.assert_called_once()
        back_param = self.context.run_task.call_args_list[0].kwargs[
            "pipeline_override"
        ]["UtilsOCR"]["recognition"]["param"]
        self.assertEqual(back_param["expected"], "返回")

        # Case B: No DP recovery option found on Drink1 -> logs error, closes popup, returns False
        self.module.logger.error.reset_mock()
        self.context.run_task.reset_mock()
        self.context.run_recognition.side_effect = [
            NS(best_result=None, filtered_results=[], all_results=[])
        ]
        argv_drink = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps(
                {"auto_use_ranpoil": True, "fail_on_ranpoil_empty": True}
            ),
        )
        self.assertFalse(self.action.run(self.context, argv_drink))
        self.module.logger.error.assert_called_once()
        back_param = self.context.run_task.call_args.kwargs["pipeline_override"][
            "UtilsOCR"
        ]["recognition"]["param"]
        self.assertEqual(back_param["expected"], "返回")

    def test_auto_use_ranpoil_false_stops_without_using_ranpoil(self):
        for node_name in ("Global.AutoCombat.PreDrink", "Global.AutoCombat.Drink1"):
            with self.subTest(node_name=node_name):
                self.context.run_action.reset_mock()
                self.context.run_task.reset_mock()
                self.context.run_recognition.reset_mock()
                argv = NS(
                    node_name=node_name,
                    custom_action_param=json.dumps(
                        {"auto_use_ranpoil": False, "fail_on_ranpoil_empty": True}
                    ),
                )
                self.assertFalse(self.action.run(self.context, argv))
                self.context.run_action.assert_not_called()
                self.context.run_recognition.assert_not_called()
                self.assertEqual(self.shared.drink_times["Ranpoil"], 0)
                back_param = self.context.run_task.call_args_list[0].kwargs[
                    "pipeline_override"
                ]["UtilsOCR"]["recognition"]["param"]
                self.assertEqual(back_param["expected"], "返回")

    def test_auto_use_ranpoil_respects_challenge_count_goal_if_provided(self):
        self.shared.completed_runs = 3
        self.shared.counter = 4
        argv = NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps(
                {
                    "auto_use_ranpoil": True,
                    "fail_on_ranpoil_empty": True,
                    "challenge_goal_mode": "challenge_count",
                    "challenge_goal_value": 3,
                }
            ),
        )
        self.assertFalse(self.action.run(self.context, argv))
        self.context.run_action.assert_not_called()
        self.assertEqual(self.shared.drink_times["Ranpoil"], 0)


if __name__ == "__main__":
    unittest.main()
