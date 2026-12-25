"""Unit tests for battle run logs: repeat count, AP consumed/remaining, and settlement loot."""

from __future__ import annotations

import json
import re
import time
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

import numpy as np

from agent_modules import load_agent_module


_FORBIDDEN_CHAR_RE = re.compile(r"[\u00b7\U0001f300-\U0001faff\u2600-\u27bf]")


def _make_settlement_frame() -> np.ndarray:
    """Create a synthetic 1280x720 settlement frame with bright text cells in 2 loot slots."""
    img = np.full((720, 1280, 3), 40, dtype=np.uint8)
    # Paint dark card + white text strokes in GET COIN & 2 GET ITEM cells
    img[110:145, 340:500] = 240
    for col in range(2):
        x0 = 329 + col * 166
        img[335:365, x0 + 15 : x0 + 95] = 245
    return img


class CombatRunLogsTests(unittest.TestCase):
    def setUp(self):
        self.info_mod = load_agent_module("agent/utils/info_share.py")
        self.shared = self.info_mod.InfoShare(single_tasker_mode=True)
        self.ap_goal = load_agent_module("agent/utils/ap_goal.py")
        self.helper = load_agent_module(
            "agent/utils/action_helpers.py", info_share=self.shared
        )

    def _assert_clean_chinese_log(self, msg: str) -> None:
        self.assertTrue(msg.strip())
        self.assertIsNone(
            _FORBIDDEN_CHAR_RE.search(msg),
            f"Log contains forbidden middot or emoji: {msg!r}",
        )

    def test_ap_goal_session_seed_consume_restore_and_format(self):
        sess = self.shared.session_for(NS(tasker=NS(_handle=101)))
        now = time.time()
        seeded = self.ap_goal.seed_session_ap_from_resources(
            sess,
            {"AP": {"value": 72, "upper_limit": 72, "last_updated": now - 60}},
            now_ts=now,
        )
        self.assertTrue(seeded)
        self.assertEqual(sess.remaining_ap, 72)
        self.assertEqual(sess.ap_upper_limit, 72)

        self.ap_goal.record_ap_consumed(sess, 45)
        self.assertEqual(sess.consumed_ap, 45)
        self.assertEqual(sess.remaining_ap, 27)

        self.ap_goal.record_ap_restored(sess, 36)
        self.assertEqual(sess.remaining_ap, 63)

        msg = self.ap_goal.format_battle_run_log(
            2,
            target_runs=5,
            stage_cost=45,
            consumed_ap=90,
            remaining_ap=sess.remaining_ap,
            ap_upper_limit=sess.ap_upper_limit,
            loot_summary="金币 +155000，掉落 2 项 (x25000/x30000)",
        )
        self._assert_clean_chinese_log(msg)
        self.assertIn("第 2/5 次连战完成", msg)
        self.assertIn("本次消耗 45 体力", msg)
        self.assertIn("累计消耗 90 体力", msg)
        self.assertIn("剩余体力 63/72", msg)
        self.assertIn("获得战利品：金币 +155000，掉落 2 项 (x25000/x30000)", msg)

    def test_stale_resources_are_ignored_safely(self):
        sess = self.shared.session_for(NS(tasker=NS(_handle=102)))
        now = time.time()
        seeded = self.ap_goal.seed_session_ap_from_resources(
            sess,
            {"AP": {"value": 50, "upper_limit": 72, "last_updated": now - 7200}},
            now_ts=now,
            max_age_sec=1800,
        )
        self.assertFalse(seeded)
        self.assertIsNone(sess.remaining_ap)

    def test_parse_replay_confirm_ap(self):
        cost, cur, upper = self.ap_goal.parse_replay_confirm_ap("体力：45（持有 63/72)")
        self.assertEqual((cost, cur, upper), (45, 63, 72))

    def test_extract_settlement_loot_tiny_and_fail_safe_degradation(self):
        frame = _make_settlement_frame()
        fake_engine = Mock(
            recognize_bgr=Mock(return_value=("+155000", 0.99)),
            recognize_batch_bgr=Mock(return_value=[("×25000", 0.92), ("x30000", 0.95)]),
        )
        summary = self.ap_goal.extract_settlement_loot(
            Mock(), frame, engine=fake_engine
        )
        self.assertEqual(summary, "金币 +155000，掉落 2 项 (x25000/x30000)")
        self._assert_clean_chinese_log(summary)

        # Invalid/blank frame degrades silently with zero OCR calls
        self.assertEqual(self.ap_goal.extract_settlement_loot(Mock(), "bad"), "")
        self.assertEqual(
            self.ap_goal.extract_settlement_loot(
                Mock(), np.zeros((720, 1280, 3), dtype=np.uint8)
            ),
            "",
        )

        # Engine exception degrades silently without raising
        broken_engine = Mock(recognize_bgr=Mock(side_effect=RuntimeError("boom")))
        self.assertEqual(
            self.ap_goal.extract_settlement_loot(Mock(), frame, engine=broken_engine),
            "",
        )

    def test_auto_combat_and_counter_emit_run_ap_and_loot_logs(self):
        data_io_mock = Mock(
            read_data=Mock(return_value={}),
            find_target_files=Mock(return_value=None),
            read_app_state=Mock(
                return_value={
                    "AP": {"value": 72, "upper_limit": 72, "last_updated": time.time()}
                }
            ),
        )
        ac_mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            info_share=self.shared,
            act_mgr=self.helper.act_mgr,
            data_io=data_io_mock,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
        )
        ct_mod = load_agent_module(
            "agent/custom/action/counter.py",
            info_share=self.shared,
        )

        ac = ac_mod.AutoCombat()
        ct = ct_mod.Counter()
        ctx = Mock()
        ctx.tasker = NS(
            _handle=201,
            stopping=False,
            controller=Mock(
                cached_image=_make_settlement_frame(),
                post_screencap=Mock(
                    return_value=NS(wait=Mock(return_value=NS(succeeded=True)))
                ),
            ),
        )
        ctx.run_task.return_value = NS(status=NS(succeeded=True))
        ctx.run_action.return_value = NS(success=True)
        ctx.get_node_data.return_value = {
            "action": {
                "param": {
                    "custom_action_param": json.dumps(
                        {
                            "challenge_goal_mode": "challenge_count",
                            "challenge_goal_value": 2,
                        }
                    )
                }
            }
        }

        sess = self.shared.session_for(ctx)
        sess.combat_set = True
        sess.auto_combat_mode = True
        sess.stage_ap_cost = 45

        def recognize(entry, image, pipeline_override=None):
            roi = (
                (pipeline_override or {})
                .get(entry, {})
                .get("recognition", {})
                .get("param", {})
                .get("roi")
            )
            if roi == [1020, 490, 240, 210]:
                hit = NS(text="再次挑战", box=[1040, 520, 140, 45], score=0.99)
                return NS(best_result=hit, filtered_results=[hit], all_results=[hit])
            return NS(best_result=None, filtered_results=[], all_results=[])

        ctx.run_recognition.side_effect = recognize
        fake_engine = Mock(
            recognize_bgr=Mock(return_value=("+155000", 0.99)),
            recognize_batch_bgr=Mock(return_value=[("×25000", 0.92), ("x30000", 0.95)]),
        )
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))

        ac_mod.logger.info.reset_mock()
        ct_mod.logger.info.reset_mock()
        with (
            patch.object(ac_mod.ap_goal, "tiny_ocr_ctypes", fake_tiny),
            patch.object(ac_mod.ActionContext, "sleep_probe", return_value=True),
        ):
            ok = ac.run(ctx, NS(node_name="Global.AutoCombat", custom_action_param=""))
        self.assertTrue(ok)
        self.assertEqual(sess.completed_runs, 1)
        self.assertEqual(sess.consumed_ap, 45)
        self.assertEqual(sess.remaining_ap, 27)

        ac_logs = [str(c.args[0]) for c in ac_mod.logger.info.call_args_list if c.args]
        summary_line = next((m for m in ac_logs if "第 1/2 次连战完成" in m), "")
        self.assertTrue(summary_line, ac_logs)
        self._assert_clean_chinese_log(summary_line)
        self.assertIn("本次消耗 45 体力", summary_line)
        self.assertIn("累计消耗 45 体力", summary_line)
        self.assertIn("剩余体力 27/72", summary_line)
        self.assertIn(
            "获得战利品：金币 +155000，掉落 2 项 (x25000/x30000)", summary_line
        )

        cont = ct.run(
            ctx,
            NS(
                node_name="Global.AutoCombat.Count",
                custom_action_param=json.dumps(
                    {
                        "challenge_goal_mode": "challenge_count",
                        "challenge_goal_value": 2,
                    }
                ),
            ),
        )
        self.assertTrue(cont)
        ct_logs = [str(c.args[0]) for c in ct_mod.logger.info.call_args_list if c.args]
        self.assertTrue(any("1/2" in m and "2/2" in m for m in ct_logs), ct_logs)
        for line in ct_logs:
            self._assert_clean_chinese_log(line)

    def test_quest_select_and_combat_drink_track_remaining_ap(self):
        now = time.time()
        data_io_mock = Mock(
            read_data=Mock(return_value={}),
            read_app_state=Mock(
                return_value={
                    "AP": {"value": 27, "upper_limit": 72, "last_updated": now}
                }
            ),
        )
        qs_mod = load_agent_module(
            "agent/custom/action/quest_select.py",
            info_share=self.shared,
            data_io=data_io_mock,
        )
        cd_mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
        )

        ctx = Mock()
        ctx.tasker = NS(
            _handle=301,
            stopping=False,
            controller=Mock(
                cached_image=None,
                post_screencap=Mock(
                    return_value=NS(wait=Mock(return_value=NS(succeeded=True)))
                ),
            ),
        )
        ctx.run_action.return_value = NS(success=True)
        ctx.run_task.return_value = NS(status=NS(succeeded=True))
        selected = NS(text="赚取金币的打工（3）", box=[650, 560, 260, 38])
        cost_3 = NS(text="消耗体力：45", box=[760, 590, 180, 30])
        ctx.run_recognition.return_value = NS(
            best_result=selected,
            filtered_results=[selected],
            all_results=[selected, cost_3],
        )

        qs = qs_mod.QuestSelect()
        qs_mod.logger.info.reset_mock()
        self.assertTrue(
            qs.run(
                ctx,
                NS(
                    node_name="DailyRes.Coin.Entry",
                    custom_action_param=json.dumps(
                        {"name": "金币", "difficulty": ["（3）"]}
                    ),
                ),
            )
        )
        sess = self.shared.session_for(ctx)
        self.assertEqual(sess.stage_ap_cost, 45)
        self.assertEqual(sess.remaining_ap, 27)
        self.assertEqual(sess.ap_upper_limit, 72)

        cd = cd_mod.CombatDrink()
        cd._record_use("Half", context=ctx, restore_ap=36)
        self.assertEqual(sess.remaining_ap, 63)


if __name__ == "__main__":
    unittest.main()
