"""Unit tests for HAA_SESSION_STATE_PATH cross-process session state sync."""

from __future__ import annotations

import copy
import dataclasses
import gc
import importlib
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace as NS
import unittest
from unittest.mock import patch
import weakref

_TESTS_AGENT_DIR = str(Path(__file__).resolve().parent)
if _TESTS_AGENT_DIR not in sys.path:
    sys.path.insert(0, _TESTS_AGENT_DIR)

load_agent_module = importlib.import_module("agent_modules").load_agent_module


class _WeakTasker:
    def __init__(self, label: str) -> None:
        self.label = label


class _WeakContext:
    def __init__(self, tasker: object) -> None:
        self.tasker = tasker


EXPECTED_PR3_NATIVE_SESSION_FIELDS = (
    "is_first_run",
    "combat_set",
    "select_support_fast",
    "auto_combat_mode",
    "current_lang",
    "current_quest_name",
    "show_support",
    "counter",
    "completed_runs",
    "stage_ap_cost",
    "consumed_ap",
    "remaining_ap",
    "ap_upper_limit",
    "last_loot_summary",
    "last_loot_run_index",
    "challenge_goal_mode",
    "challenge_goal_value",
    "leader_pos",
    "drink_times",
)


class SessionStateSyncTests(unittest.TestCase):
    def setUp(self) -> None:
        self._saved_env = os.environ.get("HAA_SESSION_STATE_PATH")
        os.environ.pop("HAA_SESSION_STATE_PATH", None)
        self.mod = load_agent_module("agent/utils/info_share.py")

    def tearDown(self) -> None:
        if self._saved_env is None:
            os.environ.pop("HAA_SESSION_STATE_PATH", None)
        else:
            os.environ["HAA_SESSION_STATE_PATH"] = self._saved_env

    def test_unset_or_empty_env_performs_zero_disk_io(self) -> None:
        for env_val in (None, "", "   "):
            with self.subTest(env_val=env_val):
                if env_val is None:
                    os.environ.pop("HAA_SESSION_STATE_PATH", None)
                else:
                    os.environ["HAA_SESSION_STATE_PATH"] = env_val

                self.assertIsNone(self.mod.get_session_state_path())
                self.assertIsNone(self.mod.load_session_state_file())
                self.assertFalse(self.mod.save_session_state_file(None, {"counter": 2}))

                with (
                    patch(
                        "builtins.open", side_effect=AssertionError("unexpected open")
                    ),
                    patch("os.open", side_effect=AssertionError("unexpected os.open")),
                    patch(
                        "os.replace",
                        side_effect=AssertionError("unexpected os.replace"),
                    ),
                ):
                    shared = self.mod.InfoShare()
                    ctx = _WeakContext(_WeakTasker("no-sync"))
                    sess = shared.session_for(ctx)
                    sess.show_support = True
                    sess.is_first_run = True
                    sess.counter = 4
                    sess.drink_times["Half"] = 2
                    sess.leader_pos.append(120)
                    sess.reset_battle_state()
                    sess.reset_all()
                    shared.clear_session(ctx)
                    shared.clear_all_sessions()

                    action = self.mod.InfoShareAction()
                    self.assertTrue(
                        action.run(
                            ctx,
                            NS(
                                custom_action_param=json.dumps(
                                    {"combat_set": True, "counter": 3}
                                )
                            ),
                        )
                    )
                    self.mod.clear_session_state(ctx)

    def test_pr3_native_session_schema_round_trip_and_unknown_field_preservation(
        self,
    ) -> None:
        self.assertEqual(
            self.mod.SESSION_STATE_SYNC_FIELDS, EXPECTED_PR3_NATIVE_SESSION_FIELDS
        )

        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "run_sessions" / "intent-pr3.json"
            os.environ["HAA_SESSION_STATE_PATH"] = str(state_file)

            native_payload = {
                "is_first_run": True,
                "combat_set": True,
                "select_support_fast": True,
                "auto_combat_mode": True,
                "current_lang": "en_us",
                "current_quest_name": "stage-7-1",
                "show_support": True,
                "counter": 5,
                "completed_runs": 4,
                "stage_ap_cost": 20,
                "consumed_ap": 80,
                "remaining_ap": 42,
                "ap_upper_limit": 160,
                "last_loot_summary": "gold x10",
                "last_loot_run_index": 4,
                "challenge_goal_mode": "consume_ap",
                "challenge_goal_value": 100,
                "leader_pos": [120, 340],
                "drink_times": {
                    "All": 1,
                    "Half": 2,
                    "Mini": 3,
                    "Ranpoil": 4,
                    "RestoredAP": 72,
                },
                "future_wave2_flag": True,
                "nested_ext": {"schema_rev": 2, "tags": ["wave2", "hybrid"]},
            }
            state_file.parent.mkdir(parents=True, exist_ok=True)
            state_file.write_text(json.dumps(native_payload), encoding="utf-8")

            shared = self.mod.InfoShare(single_tasker_mode=True)
            ctx = _WeakContext(_WeakTasker("hybrid-1"))
            session = shared.session_for(ctx)

            # Every single NativeSessionState field matches 100%.
            self.assertTrue(session.is_first_run)
            self.assertTrue(session.combat_set)
            self.assertTrue(session.select_support_fast)
            self.assertTrue(session.auto_combat_mode)
            self.assertEqual(session.current_lang, "en_us")
            self.assertEqual(session.current_quest_name, "stage-7-1")
            self.assertTrue(session.show_support)
            self.assertEqual(session.counter, 5)
            self.assertEqual(session.completed_runs, 4)
            self.assertEqual(session.stage_ap_cost, 20)
            self.assertEqual(session.consumed_ap, 80)
            self.assertEqual(session.remaining_ap, 42)
            self.assertEqual(session.ap_upper_limit, 160)
            self.assertEqual(session.last_loot_summary, "gold x10")
            self.assertEqual(session.last_loot_run_index, 4)
            self.assertEqual(session.challenge_goal_mode, "consume_ap")
            self.assertEqual(session.challenge_goal_value, 100)
            self.assertEqual(session.leader_pos, [120, 340])
            self.assertEqual(
                session.drink_times,
                {
                    "All": 1,
                    "Half": 2,
                    "Mini": 3,
                    "Ranpoil": 4,
                    "RestoredAP": 72,
                },
            )

            # Simulate an external writer updating an unknown forward-compatible field.
            disk_obj = json.loads(state_file.read_text(encoding="utf-8"))
            disk_obj["future_wave3_metric"] = {"ms": 18}
            state_file.write_text(json.dumps(disk_obj), encoding="utf-8")

            # Mutate scalars, nullable int, dict in-place, and list in-place.
            session.consumed_ap = 100
            session.completed_runs = 5
            session.remaining_ap = None
            session.drink_times["Half"] = 3
            session.leader_pos.append(560)

            persisted = json.loads(state_file.read_text(encoding="utf-8"))
            self.assertNotIn("IGNORE_LIST", persisted)
            self.assertEqual(persisted["consumed_ap"], 100)
            self.assertEqual(persisted["completed_runs"], 5)
            self.assertIsNone(persisted["remaining_ap"])
            self.assertEqual(persisted["drink_times"]["Half"], 3)
            self.assertEqual(persisted["drink_times"]["RestoredAP"], 72)
            self.assertEqual(persisted["leader_pos"], [120, 340, 560])
            # Unknown forward-compatible fields preserved (both initial and external).
            self.assertTrue(persisted["future_wave2_flag"])
            self.assertEqual(
                persisted["nested_ext"], {"schema_rev": 2, "tags": ["wave2", "hybrid"]}
            )
            self.assertEqual(persisted["future_wave3_metric"], {"ms": 18})

            # Zero orphan .tmp files remain in directory.
            tmp_files = list(state_file.parent.glob("*.tmp"))
            self.assertEqual(tmp_files, [])

            # Standard library copy/asdict compatibility holds on synced containers.
            as_dict = dataclasses.asdict(session)
            self.assertEqual(as_dict["leader_pos"], [120, 340, 560])
            self.assertEqual(type(session.drink_times.copy()), dict)
            self.assertEqual(type(session.leader_pos.copy()), list)
            self.assertEqual(type(copy.deepcopy(session.drink_times)), dict)
            self.assertEqual(type(copy.deepcopy(session.leader_pos)), list)

    def test_reset_battle_state_and_reset_all_persist_atomically_and_keep_unknowns(
        self,
    ) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "session.json"
            os.environ["HAA_SESSION_STATE_PATH"] = str(state_file)

            initial = {
                "is_first_run": True,
                "combat_set": True,
                "select_support_fast": True,
                "auto_combat_mode": True,
                "current_lang": "jp",
                "current_quest_name": "event-ex",
                "show_support": True,
                "counter": 9,
                "completed_runs": 8,
                "stage_ap_cost": 30,
                "consumed_ap": 240,
                "remaining_ap": 15,
                "ap_upper_limit": 200,
                "last_loot_summary": "drop",
                "last_loot_run_index": 8,
                "challenge_goal_mode": "runs",
                "challenge_goal_value": 10,
                "leader_pos": [50, 60],
                "drink_times": {
                    "All": 2,
                    "Half": 1,
                    "Mini": 0,
                    "Ranpoil": 3,
                    "RestoredAP": 90,
                },
                "engine_future_token": "keep-me",
            }
            state_file.write_text(json.dumps(initial), encoding="utf-8")

            shared = self.mod.InfoShare(single_tasker_mode=True)
            session = shared.session_for(_WeakContext(_WeakTasker("reset-t")))

            real_replace = os.replace
            replace_calls = 0

            def _counting_replace(src, dst):
                nonlocal replace_calls
                replace_calls += 1
                return real_replace(src, dst)

            with patch("os.replace", side_effect=_counting_replace):
                session.reset_battle_state()

            # Single batched atomic write for reset_battle_state().
            self.assertEqual(replace_calls, 1)

            after_battle = json.loads(state_file.read_text(encoding="utf-8"))
            self.assertFalse(after_battle["combat_set"])
            self.assertFalse(after_battle["auto_combat_mode"])
            self.assertEqual(after_battle["counter"], 1)
            self.assertEqual(after_battle["completed_runs"], 0)
            self.assertEqual(after_battle["stage_ap_cost"], 0)
            self.assertEqual(after_battle["consumed_ap"], 0)
            self.assertIsNone(after_battle["remaining_ap"])
            self.assertEqual(after_battle["ap_upper_limit"], 0)
            self.assertEqual(after_battle["last_loot_summary"], "")
            self.assertEqual(after_battle["last_loot_run_index"], 0)
            self.assertEqual(after_battle["challenge_goal_mode"], "")
            self.assertEqual(after_battle["challenge_goal_value"], 0)
            self.assertEqual(after_battle["leader_pos"], [])
            self.assertEqual(
                after_battle["drink_times"],
                {"All": 0, "Half": 0, "Mini": 0, "Ranpoil": 0},
            )
            # Non-battle session fields and unknown fields preserved.
            self.assertTrue(after_battle["is_first_run"])
            self.assertTrue(after_battle["select_support_fast"])
            self.assertEqual(after_battle["current_lang"], "jp")
            self.assertEqual(after_battle["current_quest_name"], "event-ex")
            self.assertTrue(after_battle["show_support"])
            self.assertEqual(after_battle["engine_future_token"], "keep-me")

            replace_calls = 0
            with patch("os.replace", side_effect=_counting_replace):
                session.reset_all()

            self.assertEqual(replace_calls, 1)
            after_all = json.loads(state_file.read_text(encoding="utf-8"))
            self.assertTrue(after_all["is_first_run"])
            self.assertFalse(after_all["select_support_fast"])
            self.assertEqual(after_all["current_lang"], "")
            self.assertEqual(after_all["current_quest_name"], "")
            self.assertFalse(after_all["show_support"])
            self.assertEqual(after_all["engine_future_token"], "keep-me")

    def test_clear_session_and_clear_all_do_not_resurrect_deleted_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "ephemeral.json"
            os.environ["HAA_SESSION_STATE_PATH"] = str(state_file)

            shared = self.mod.InfoShare(single_tasker_mode=True)
            ctx = _WeakContext(_WeakTasker("teardown"))
            sess = shared.session_for(ctx)
            sess.counter = 6
            self.assertTrue(state_file.exists())

            # Simulate HAA-engine NativeSessionStore.EndRun deleting the file before Python teardown.
            state_file.unlink()
            self.assertFalse(state_file.exists())

            shared.clear_session(ctx)
            self.assertFalse(state_file.exists())

            shared.clear_all_sessions()
            self.assertFalse(state_file.exists())

    def test_info_share_action_batches_writes_and_handles_synced_types(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "action_session.json"
            os.environ["HAA_SESSION_STATE_PATH"] = str(state_file)

            self.mod.info_share.clear_all_sessions()
            ctx = _WeakContext(_WeakTasker("action-sync"))
            action = self.mod.InfoShareAction()

            real_replace = os.replace
            replace_calls = 0

            def _counting_replace(src, dst):
                nonlocal replace_calls
                replace_calls += 1
                return real_replace(src, dst)

            payload = {
                "combat_set": True,
                "current_lang": "en_us",
                "counter": 3,
                "remaining_ap": 55,
                "leader_pos": [10, 20],
                "drink_times": {"All": 1, "Half": 0, "Mini": 0, "Ranpoil": 0},
            }
            try:
                with patch("os.replace", side_effect=_counting_replace):
                    self.assertTrue(
                        action.run(ctx, NS(custom_action_param=json.dumps(payload)))
                    )
                self.assertEqual(replace_calls, 1)

                disk = json.loads(state_file.read_text(encoding="utf-8"))
                self.assertTrue(disk["combat_set"])
                self.assertEqual(disk["current_lang"], "en_us")
                self.assertEqual(disk["counter"], 3)
                self.assertEqual(disk["remaining_ap"], 55)
                self.assertEqual(disk["leader_pos"], [10, 20])
                self.assertEqual(disk["drink_times"]["All"], 1)

                # Bool must not overwrite int field in InfoShareAction.
                self.assertTrue(
                    action.run(
                        ctx, NS(custom_action_param=json.dumps({"counter": True}))
                    )
                )
                self.assertEqual(self.mod.get_session_state(ctx).counter, 3)

                # Nullable remaining_ap can be cleared back to None.
                self.assertTrue(
                    action.run(
                        ctx, NS(custom_action_param=json.dumps({"remaining_ap": None}))
                    )
                )
                self.assertIsNone(
                    json.loads(state_file.read_text(encoding="utf-8"))["remaining_ap"]
                )
            finally:
                self.mod.info_share.clear_all_sessions()

    def test_apply_from_dict_strict_type_guards_match_native_session_state(
        self,
    ) -> None:
        session = self.mod.SessionState()
        session.counter = 4
        session.combat_set = True
        session.current_lang = "cn"
        session.remaining_ap = 30

        session.apply_from_dict(
            {
                "counter": True,  # bool must be ignored for int
                "combat_set": 1,  # int must be ignored for bool
                "current_lang": 123,  # int must be ignored for str
                "remaining_ap": False,  # bool must be ignored for int | None
                "leader_pos": [10, True, "bad", 20],
                "drink_times": {"All": 2, "BadBool": True, "BadStr": "5"},
            }
        )

        self.assertEqual(session.counter, 4)
        self.assertTrue(session.combat_set)
        self.assertEqual(session.current_lang, "cn")
        self.assertEqual(session.remaining_ap, 30)
        self.assertEqual(session.leader_pos, [10, 20])
        self.assertEqual(session.drink_times, {"All": 2})

    def test_corrupt_missing_and_non_object_files_are_fail_safe(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            missing = Path(tmpdir) / "does_not_exist.json"
            self.mod.logger.warning.reset_mock()
            self.assertIsNone(self.mod.load_session_state_file(missing))
            self.mod.logger.warning.assert_not_called()

            empty_file = Path(tmpdir) / "empty.json"
            empty_file.write_text("   \n\t ", encoding="utf-8")
            self.assertIsNone(self.mod.load_session_state_file(empty_file))

            corrupt_file = Path(tmpdir) / "corrupt.json"
            corrupt_file.write_text("{truncated", encoding="utf-8")
            self.mod.logger.warning.reset_mock()
            self.assertIsNone(self.mod.load_session_state_file(corrupt_file))
            self.mod.logger.warning.assert_called()

            list_file = Path(tmpdir) / "list.json"
            list_file.write_text("[1, 2, 3]", encoding="utf-8")
            self.mod.logger.warning.reset_mock()
            self.assertIsNone(self.mod.load_session_state_file(list_file))
            self.mod.logger.warning.assert_called()

            # Existing in-memory session values survive a corrupt file load cleanly.
            sess = self.mod.SessionState(counter=7, current_lang="tw")
            self.assertFalse(sess.sync_from_file(corrupt_file))
            self.assertEqual(sess.counter, 7)
            self.assertEqual(sess.current_lang, "tw")

    def test_windows_permission_error_bounded_retry_on_save_and_load(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "retry_session.json"
            real_replace = os.replace
            attempts = 0

            def _flaky_replace(src, dst):
                nonlocal attempts
                attempts += 1
                if attempts < 3:
                    raise PermissionError("sharing violation")
                return real_replace(src, dst)

            with (
                patch("os.replace", side_effect=_flaky_replace),
                patch.object(self.mod.time, "sleep") as mock_sleep,
            ):
                ok = self.mod.save_session_state_file(
                    state_file,
                    {"counter": 11, "combat_set": True},
                    max_attempts=5,
                    retry_delay_s=0.001,
                )

            self.assertTrue(ok)
            self.assertEqual(attempts, 3)
            self.assertEqual(mock_sleep.call_count, 2)
            self.assertEqual(list(Path(tmpdir).glob("*.tmp")), [])
            self.assertEqual(
                json.loads(state_file.read_text(encoding="utf-8"))["counter"], 11
            )

            # Exhausted write retries fail safely and clean up all .tmp files.
            with (
                patch("os.replace", side_effect=PermissionError("locked forever")),
                patch.object(self.mod.time, "sleep") as mock_sleep_fail,
            ):
                ok_fail = self.mod.save_session_state_file(
                    state_file,
                    {"counter": 99},
                    max_attempts=3,
                    retry_delay_s=0.001,
                )

            self.assertFalse(ok_fail)
            self.assertEqual(mock_sleep_fail.call_count, 2)
            self.assertEqual(list(Path(tmpdir).glob("*.tmp")), [])
            # Previous committed file stays intact!
            self.assertEqual(
                json.loads(state_file.read_text(encoding="utf-8"))["counter"], 11
            )

            # Flaky read retries recover cleanly on transient PermissionError.
            real_open = open
            read_attempts = 0

            def _flaky_open(path, mode="r", *args, **kwargs):
                nonlocal read_attempts
                if str(path) == str(state_file) and "r" in mode:
                    read_attempts += 1
                    if read_attempts < 3:
                        raise PermissionError("reader sharing violation")
                return real_open(path, mode, *args, **kwargs)

            with (
                patch("builtins.open", side_effect=_flaky_open),
                patch.object(self.mod.time, "sleep") as mock_read_sleep,
            ):
                loaded = self.mod.load_session_state_file(
                    state_file,
                    max_attempts=5,
                    retry_delay_s=0.001,
                )

            self.assertIsNotNone(loaded)
            self.assertEqual(loaded["counter"], 11)
            self.assertEqual(read_attempts, 3)
            self.assertEqual(mock_read_sleep.call_count, 2)

    def test_hybrid_cross_step_sync_mirrors_pr3_maa_adapter_contract(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "intent-session-run-1.json"
            os.environ["HAA_SESSION_STATE_PATH"] = str(state_file)

            # Step 1: C# NativeSessionStore.BeginRun + Native InfoShareAction writes file.
            native_initial = self.mod.SessionState().to_sync_dict()
            native_initial.update(
                {
                    "combat_set": True,
                    "current_lang": "en_us",
                    "challenge_goal_mode": "consume_ap",
                    "challenge_goal_value": 40,
                }
            )
            state_file.write_text(json.dumps(native_initial), encoding="utf-8")

            # Step 2: Python fallback handler reads via session_for() and updates AP progress.
            shared = self.mod.InfoShare(single_tasker_mode=True)
            sess = shared.session_for(_WeakContext(_WeakTasker("py-step-1")))
            self.assertTrue(sess.combat_set)
            self.assertEqual(sess.current_lang, "en_us")
            self.assertEqual(sess.challenge_goal_mode, "consume_ap")
            self.assertEqual(sess.challenge_goal_value, 40)

            with sess.batch_sync():
                sess.consumed_ap = 40
                sess.completed_runs = 2
                sess.stage_ap_cost = 20

            # Step 3: C# CounterAction reads updated disk state and increments counter.
            disk_for_cs = json.loads(state_file.read_text(encoding="utf-8"))
            self.assertEqual(disk_for_cs["consumed_ap"], 40)
            self.assertEqual(disk_for_cs["completed_runs"], 2)
            self.assertEqual(disk_for_cs["stage_ap_cost"], 20)
            disk_for_cs["counter"] = 3
            state_file.write_text(json.dumps(disk_for_cs), encoding="utf-8")

            # Step 4: Next Python handler call observes C#'s updated counter=3.
            sess2 = shared.session_for(_WeakContext(_WeakTasker("py-step-2")))
            self.assertEqual(sess2.counter, 3)
            self.assertEqual(sess2.consumed_ap, 40)

    def test_100_weakref_contexts_finalize_with_zero_residual_when_sync_enabled(
        self,
    ) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            state_file = Path(tmpdir) / "weakref_sync.json"
            os.environ["HAA_SESSION_STATE_PATH"] = str(state_file)

            shared = self.mod.InfoShare()
            total = 100
            finalized_contexts = 0
            finalized_taskers = 0
            finalized_sessions = 0

            def _mark_ctx() -> None:
                nonlocal finalized_contexts
                finalized_contexts += 1

            def _mark_tasker() -> None:
                nonlocal finalized_taskers
                finalized_taskers += 1

            def _mark_session() -> None:
                nonlocal finalized_sessions
                finalized_sessions += 1

            holders: list[_WeakContext] = []
            for idx in range(total):
                tasker = _WeakTasker(f"sync-tasker-{idx}")
                ctx = _WeakContext(tasker)
                sess = shared.session_for(ctx)
                if idx == 0:
                    sess.counter = 2
                    sess.drink_times["Half"] = 1
                    sess.leader_pos.append(10)
                weakref.finalize(ctx, _mark_ctx)
                weakref.finalize(tasker, _mark_tasker)
                weakref.finalize(sess, _mark_session)
                holders.append(ctx)
                del sess, tasker, ctx

            self.assertEqual(shared.active_session_count(), total)
            holders.clear()
            del holders
            gc.collect()
            gc.collect()

            self.assertEqual(finalized_contexts, total)
            self.assertEqual(finalized_taskers, total)
            self.assertEqual(finalized_sessions, total)
            self.assertEqual(shared.active_session_count(), 0)


if __name__ == "__main__":
    unittest.main()
