"""Unit tests for HAA_AGENT_SKIP_HANDLERS dual-track registration filtering."""

from __future__ import annotations

import importlib
import importlib.util
import os
from pathlib import Path
import sys
from types import ModuleType
import unittest
from unittest.mock import Mock

REPO_ROOT = Path(__file__).resolve().parents[2]
AGENT_DIR = REPO_ROOT / "src" / "agent"

if str(AGENT_DIR) not in sys.path:
    sys.path.insert(0, str(AGENT_DIR))

import skip_handlers as sh  # noqa: E402

EXPECTED_CUSTOM_ACTIONS = frozenset(
    {
        "AutoCombat",
        "CloseTeamSelect",
        "CombatDrink",
        "Counter",
        "Debug",
        "DungeonFail",
        "Formation",
        "GoBack",
        "MissionLogic",
        "QuestSelect",
        "ResourceRecord",
        "SelectSupport",
        "TeamSelect",
        "WeeklyMission",
    }
)
EXPECTED_CUSTOM_RECOGNITIONS = frozenset({"GroupAvatarInfo", "TraverseMatch"})


def _make_fake_agent_server_class():
    """Create a fresh AgentServer class matching maa.agent.agent_server decorator semantics."""

    class FakeAgentServer:
        registered_actions: dict[str, object] = {}
        registered_recognitions: dict[str, object] = {}

        @staticmethod
        def custom_action(name: str):
            if not name:
                raise ValueError("Custom name must not be empty")

            def _wrapper(action_cls):
                FakeAgentServer.registered_actions[name] = action_cls()
                return action_cls

            return _wrapper

        @staticmethod
        def custom_recognition(name: str):
            if not name:
                raise ValueError("Custom name must not be empty")

            def _wrapper(reco_cls):
                FakeAgentServer.registered_recognitions[name] = reco_cls()
                return reco_cls

            return _wrapper

    return FakeAgentServer


def _make_stub_maa_modules(fake_server_cls):
    """Build lightweight in-memory maa.* modules so tests never load MaaFramework DLLs."""

    class _BaseAction:
        class RunArg:
            pass

        def __init__(self) -> None:
            pass

    class _BaseRecognition:
        class AnalyzeArg:
            pass

        class AnalyzeResult:
            def __init__(self, box=None, detail=None) -> None:
                self.box = box
                self.detail = detail

        def __init__(self) -> None:
            pass

    class _Context:
        pass

    maa_pkg = ModuleType("maa")
    maa_pkg.__path__ = []
    maa_agent_pkg = ModuleType("maa.agent")
    maa_agent_pkg.__path__ = []
    maa_agent_server = ModuleType("maa.agent.agent_server")
    maa_agent_server.AgentServer = fake_server_cls
    maa_custom_action = ModuleType("maa.custom_action")
    maa_custom_action.CustomAction = _BaseAction
    maa_custom_reco = ModuleType("maa.custom_recognition")
    maa_custom_reco.CustomRecognition = _BaseRecognition
    maa_context = ModuleType("maa.context")
    maa_context.Context = _Context

    return {
        "maa": maa_pkg,
        "maa.agent": maa_agent_pkg,
        "maa.agent.agent_server": maa_agent_server,
        "maa.custom_action": maa_custom_action,
        "maa.custom_recognition": maa_custom_reco,
        "maa.context": maa_context,
    }


def _import_custom_in_isolation(env_value: str | None):
    """Import src/agent/custom cleanly against a fresh FakeAgentServer and mock logger."""
    fake_server = _make_fake_agent_server_class()
    stub_maa = _make_stub_maa_modules(fake_server)
    mock_logger = Mock()

    saved_env = os.environ.get(sh.ENV_SKIP_HANDLERS)
    saved_modules: dict[str, ModuleType | None] = {}

    prefixes = ("custom", "utils", "maa")
    for mod_name in list(sys.modules):
        if any(mod_name == p or mod_name.startswith(p + ".") for p in prefixes):
            saved_modules[mod_name] = sys.modules.pop(mod_name)

    try:
        if env_value is None:
            os.environ.pop(sh.ENV_SKIP_HANDLERS, None)
        else:
            os.environ[sh.ENV_SKIP_HANDLERS] = env_value

        sys.modules.update(stub_maa)
        # Pre-seed utils package logger spy by loading real utils first, then swapping logger.
        utils_mod = importlib.import_module("utils")
        utils_mod.logger = mock_logger
        sys.modules["utils.logger"].logger = mock_logger

        custom_mod = importlib.import_module("custom")
        return (
            set(fake_server.registered_actions.keys()),
            set(fake_server.registered_recognitions.keys()),
            custom_mod,
            fake_server,
            mock_logger,
        )
    finally:
        for mod_name in list(sys.modules):
            if any(mod_name == p or mod_name.startswith(p + ".") for p in prefixes):
                sys.modules.pop(mod_name, None)
        for mod_name, mod_obj in saved_modules.items():
            if mod_obj is not None:
                sys.modules[mod_name] = mod_obj
        if saved_env is None:
            os.environ.pop(sh.ENV_SKIP_HANDLERS, None)
        else:
            os.environ[sh.ENV_SKIP_HANDLERS] = saved_env


def _import_main_in_isolation(env_value: str | None):
    """Execute src/agent/main.py module top-level against a fresh FakeAgentServer."""
    fake_server = _make_fake_agent_server_class()
    stub_maa = _make_stub_maa_modules(fake_server)

    saved_env = os.environ.get(sh.ENV_SKIP_HANDLERS)
    saved_modules: dict[str, ModuleType | None] = {}

    prefixes = ("custom", "utils", "maa")
    for mod_name in list(sys.modules):
        if any(mod_name == p or mod_name.startswith(p + ".") for p in prefixes):
            saved_modules[mod_name] = sys.modules.pop(mod_name)

    try:
        if env_value is None:
            os.environ.pop(sh.ENV_SKIP_HANDLERS, None)
        else:
            os.environ[sh.ENV_SKIP_HANDLERS] = env_value

        sys.modules.update(stub_maa)
        spec = importlib.util.spec_from_file_location(
            "haa_test_agent_main_entry", AGENT_DIR / "main.py"
        )
        assert spec is not None and spec.loader is not None
        main_mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(main_mod)
        return (
            set(fake_server.registered_actions.keys()),
            set(fake_server.registered_recognitions.keys()),
            fake_server,
        )
    finally:
        for mod_name in list(sys.modules):
            if any(mod_name == p or mod_name.startswith(p + ".") for p in prefixes):
                sys.modules.pop(mod_name, None)
        for mod_name, mod_obj in saved_modules.items():
            if mod_obj is not None:
                sys.modules[mod_name] = mod_obj
        if saved_env is None:
            os.environ.pop(sh.ENV_SKIP_HANDLERS, None)
        else:
            os.environ[sh.ENV_SKIP_HANDLERS] = saved_env


class AgentSkipHandlersTests(unittest.TestCase):
    def test_parse_skip_handlers_handles_empty_whitespace_and_separators(self) -> None:
        self.assertEqual(sh.parse_skip_handlers(""), frozenset())
        self.assertEqual(sh.parse_skip_handlers("   "), frozenset())
        self.assertEqual(sh.parse_skip_handlers(" , ; ,  ; "), frozenset())
        self.assertEqual(
            sh.parse_skip_handlers("Counter,ResourceRecord"),
            frozenset({"Counter", "ResourceRecord"}),
        )
        self.assertEqual(
            sh.parse_skip_handlers("  Counter ; , ResourceRecord ;  ; TraverseMatch "),
            frozenset({"Counter", "ResourceRecord", "TraverseMatch"}),
        )
        self.assertEqual(
            sh.parse_skip_handlers("counter,Counter"),
            frozenset({"counter", "Counter"}),
        )

    def test_guard_noop_when_empty_and_restores_descriptors_after_uninstall(
        self,
    ) -> None:
        fake_server = _make_fake_agent_server_class()
        orig_action_desc = fake_server.__dict__["custom_action"]
        orig_reco_desc = fake_server.__dict__["custom_recognition"]

        noop_guard = sh.SkipHandlerRegistrationGuard(fake_server, ())
        self.assertFalse(noop_guard.install())
        self.assertIs(fake_server.__dict__["custom_action"], orig_action_desc)
        self.assertIs(fake_server.__dict__["custom_recognition"], orig_reco_desc)
        self.assertFalse(sh.has_active_skip_guard(fake_server))

        instantiated: list[str] = []
        guard = sh.SkipHandlerRegistrationGuard(
            fake_server, ("Counter", "TraverseMatch")
        )
        with guard:
            self.assertTrue(sh.has_active_skip_guard(fake_server))

            @fake_server.custom_action("Counter")
            class _Counter:
                def __init__(self) -> None:
                    instantiated.append("Counter")

            @fake_server.custom_action("counter")
            class _LowerCounter:
                def __init__(self) -> None:
                    instantiated.append("counter")

            @fake_server.custom_recognition("TraverseMatch")
            class _TraverseMatch:
                def __init__(self) -> None:
                    instantiated.append("TraverseMatch")

            @fake_server.custom_recognition("GroupAvatarInfo")
            class _GroupAvatarInfo:
                def __init__(self) -> None:
                    instantiated.append("GroupAvatarInfo")

            self.assertEqual(_Counter.__name__, "_Counter")
            self.assertEqual(_TraverseMatch.__name__, "_TraverseMatch")

        self.assertFalse(sh.has_active_skip_guard(fake_server))
        self.assertIs(fake_server.__dict__["custom_action"], orig_action_desc)
        self.assertIs(fake_server.__dict__["custom_recognition"], orig_reco_desc)
        self.assertEqual(instantiated, ["counter", "GroupAvatarInfo"])
        self.assertEqual(set(fake_server.registered_actions.keys()), {"counter"})
        self.assertEqual(
            set(fake_server.registered_recognitions.keys()), {"GroupAvatarInfo"}
        )

        mock_logger = Mock()
        summary = guard.log_summary(mock_logger)
        self.assertEqual(
            summary,
            "HAA_AGENT_SKIP_HANDLERS skipped 2 handler(s): Counter, TraverseMatch",
        )
        self.assertNotIn("\u00b7", summary)
        mock_logger.info.assert_called_once_with(summary)

    def test_unset_env_registers_all_custom_handlers_identically(self) -> None:
        actions, recos, custom_mod, fake_server, mock_logger = (
            _import_custom_in_isolation(None)
        )
        self.assertEqual(actions, EXPECTED_CUSTOM_ACTIONS | {"InfoShareAction"})
        self.assertEqual(recos, EXPECTED_CUSTOM_RECOGNITIONS)
        self.assertTrue(hasattr(custom_mod, "Counter"))
        self.assertTrue(hasattr(custom_mod, "ResourceRecord"))
        self.assertFalse(sh.has_active_skip_guard(fake_server))
        for call in mock_logger.info.call_args_list:
            self.assertNotIn("HAA_AGENT_SKIP_HANDLERS", str(call))

    def test_skip_counter_and_resource_record_skips_only_exact_handlers(self) -> None:
        actions, recos, custom_mod, fake_server, mock_logger = (
            _import_custom_in_isolation("Counter,ResourceRecord")
        )
        expected_actions = (EXPECTED_CUSTOM_ACTIONS | {"InfoShareAction"}) - {
            "Counter",
            "ResourceRecord",
        }
        self.assertEqual(actions, expected_actions)
        self.assertEqual(recos, EXPECTED_CUSTOM_RECOGNITIONS)
        # Classes remain importable on custom package even when AgentServer registration is skipped.
        self.assertTrue(hasattr(custom_mod, "Counter"))
        self.assertTrue(hasattr(custom_mod, "ResourceRecord"))
        self.assertFalse(sh.has_active_skip_guard(fake_server))

        summary_calls = [
            str(call.args[0])
            for call in mock_logger.info.call_args_list
            if call.args and "HAA_AGENT_SKIP_HANDLERS" in str(call.args[0])
        ]
        self.assertEqual(len(summary_calls), 1)
        self.assertEqual(
            summary_calls[0],
            "HAA_AGENT_SKIP_HANDLERS skipped 2 handler(s): Counter, ResourceRecord",
        )

    def test_whitespace_semicolons_empty_entries_and_case_sensitivity(self) -> None:
        actions, recos, _custom_mod, _fake_server, mock_logger = (
            _import_custom_in_isolation(
                "  ; Counter , ; resourceRecord ; TraverseMatch ,  "
            )
        )
        # Exact case match: "resourceRecord" must NOT skip "ResourceRecord".
        self.assertIn("ResourceRecord", actions)
        self.assertNotIn("Counter", actions)
        self.assertNotIn("TraverseMatch", recos)
        self.assertIn("GroupAvatarInfo", recos)
        self.assertEqual(
            actions, (EXPECTED_CUSTOM_ACTIONS | {"InfoShareAction"}) - {"Counter"}
        )

        summary_calls = [
            str(call.args[0])
            for call in mock_logger.info.call_args_list
            if call.args and "HAA_AGENT_SKIP_HANDLERS" in str(call.args[0])
        ]
        self.assertEqual(len(summary_calls), 1)
        self.assertEqual(
            summary_calls[0],
            "HAA_AGENT_SKIP_HANDLERS skipped 2 handler(s): Counter, TraverseMatch",
        )

    def test_main_entry_skips_info_share_and_custom_handlers_cleanly(self) -> None:
        actions, recos, fake_server = _import_main_in_isolation(
            "InfoShareAction; Counter , ResourceRecord"
        )
        expected_actions = EXPECTED_CUSTOM_ACTIONS - {"Counter", "ResourceRecord"}
        self.assertEqual(actions, expected_actions)
        self.assertEqual(recos, EXPECTED_CUSTOM_RECOGNITIONS)
        self.assertFalse(sh.has_active_skip_guard(fake_server))


if __name__ == "__main__":
    unittest.main()
