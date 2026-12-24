from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from pathlib import Path
from utils import info_share, logger
import json

try:
    from utils import ap_goal
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu_ag

    _ag_path = Path(__file__).resolve().parents[2] / "utils" / "ap_goal.py"
    _ag_spec = _ilu_ag.spec_from_file_location("haa_ap_goal", _ag_path)
    ap_goal = _ilu_ag.module_from_spec(_ag_spec)
    _ag_spec.loader.exec_module(ap_goal)


@AgentServer.custom_action("Counter")
class Counter(CustomAction):
    def __init__(self):
        super().__init__()

    @staticmethod
    def _session(context: Context):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    @staticmethod
    def _parse_args(argv: CustomAction.RunArg) -> tuple[int, bool]:
        raw_param = getattr(argv, "custom_action_param", 0)
        if isinstance(raw_param, dict):
            raw = raw_param
        elif isinstance(raw_param, (int, float)):
            raw = int(raw_param)
        elif not raw_param or not str(raw_param).strip():
            raw = 0
        else:
            raw = json.loads(raw_param)

        if isinstance(raw, dict):
            if "target" in raw:
                target = ap_goal.safe_nonneg_int(raw.get("target"), 0)
            elif raw.get("challenge_goal_mode") == ap_goal.GOAL_MODE_CONSUME_AP:
                target = 999
            elif raw.get("challenge_goal_mode") == ap_goal.GOAL_MODE_CHALLENGE_COUNT:
                target = ap_goal.safe_nonneg_int(raw.get("challenge_goal_value"), 0)
            else:
                target = 0
            reset = bool(raw.get("reset", False)) or (
                target == 0
                and raw.get("challenge_goal_mode") != ap_goal.GOAL_MODE_CONSUME_AP
            )
            return target, reset
        target = int(raw)
        reset = argv.node_name == "Global.AutoCombat.CountClear" or target == 0
        return target, reset

    @staticmethod
    def _reset_after_finish(session) -> None:
        if hasattr(session, "reset_battle_state"):
            session.reset_battle_state()
        else:
            session.counter = 1

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        target, should_reset = self._parse_args(argv)
        session = self._session(context)

        if should_reset:
            session.counter = 1
            return True

        goal_mode, goal_value = ap_goal.resolve_challenge_goal(
            context, session, getattr(argv, "custom_action_param", None)
        )
        if goal_mode == ap_goal.GOAL_MODE_CONSUME_AP:
            consumed_ap = ap_goal.safe_nonneg_int(getattr(session, "consumed_ap", 0), 0)
            completed_runs = ap_goal.safe_nonneg_int(
                getattr(session, "completed_runs", 0), 0
            )
            stage_ap_cost = ap_goal.safe_nonneg_int(
                getattr(session, "stage_ap_cost", 0), 0
            )
            effective_consumed = max(consumed_ap, completed_runs * stage_ap_cost)
            should_stop, reason = ap_goal.should_stop_consume_ap(
                goal_value, effective_consumed, stage_ap_cost
            )
            if should_stop:
                if goal_value <= 0:
                    logger.warning(reason)
                else:
                    logger.info(f"{reason}（已完成 {completed_runs} 局），结束连战")
                self._reset_after_finish(session)
                return False

        current_count = session.counter
        print(f"[COUNTER] count={current_count} target={target}", flush=True)

        if current_count < target:
            session.counter = current_count + 1
            return True
        self._reset_after_finish(session)
        return False
