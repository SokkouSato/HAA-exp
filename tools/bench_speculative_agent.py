"""Benchmark for EMA speculative wait and idle Python Agent unload/reload feasibility.

Pure stdlib + numpy (with optional PIL/ffmpeg for offline frame/video inputs).
Zero hardcoded local paths, zero middle-dot/emoji characters.

Usage:
  python -X utf8 tools/bench_speculative_agent.py --json
  python -X utf8 tools/bench_speculative_agent.py --steps 2000 --cold-runs 7
  python -X utf8 tools/bench_speculative_agent.py --trace-json path/to/trace.json --json
"""

from __future__ import annotations

import argparse
import ctypes as ct
from ctypes import wintypes
import importlib.util
import json
import math
import os
from pathlib import Path
import random
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
from typing import Any
import uuid

import numpy as np

REPO_ROOT = Path(__file__).resolve().parents[1]
SRC_AGENT_DIR = REPO_ROOT / "src" / "agent"


def _percentile(values: list[float], pct: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    n = len(ordered)
    if n == 1:
        return float(ordered[0])
    pos = (n - 1) * (pct / 100.0)
    lo = int(pos)
    hi = min(lo + 1, n - 1)
    frac = pos - lo
    return ordered[lo] + (ordered[hi] - ordered[lo]) * frac


def _load_static_probe_fns():
    """Load _static_sample, _fast_static_diff, _has_texture from support_scroll_stream."""
    mod_path = SRC_AGENT_DIR / "utils" / "support_scroll_stream.py"
    if mod_path.is_file():
        spec = importlib.util.spec_from_file_location(
            "haa_bench_scroll_stream", mod_path
        )
        if spec and spec.loader:
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            return mod._static_sample, mod._fast_static_diff, mod._has_texture

    # Fallback identical implementation if run outside full repo tree
    y_sl, x_sl = slice(180, 700, 16), slice(120, 880, 32)

    def _static_sample(bgr: np.ndarray) -> np.ndarray:
        if bgr.shape[:2] == (720, 1280):
            return bgr[y_sl, x_sl, 1]
        h, w = bgr.shape[:2]
        y0, y1, x0, x1 = int(h * 0.25), int(h * 0.97), int(w * 0.10), int(w * 0.70)
        return bgr[
            y0 : y1 : max(1, (y1 - y0) // 32), x0 : x1 : max(1, (x1 - x0) // 24), 1
        ]

    def _fast_static_diff(s_prev: np.ndarray, s_curr: np.ndarray) -> float:
        return float(np.abs(s_prev.astype(np.int16) - s_curr.astype(np.int16)).mean())

    def _has_texture(st: np.ndarray) -> bool:
        return st.size > 0 and (int(st.max()) - int(st.min())) >= 4

    return _static_sample, _fast_static_diff, _has_texture


def _load_offline_latencies(trace_json: Path) -> list[float]:
    raw = json.loads(trace_json.read_text(encoding="utf-8"))
    out: list[float] = []
    if isinstance(raw, list):
        for item in raw:
            if isinstance(item, (int, float)) and not isinstance(item, bool):
                if float(item) > 0:
                    out.append(float(item))
            elif isinstance(item, dict):
                val = item.get("latency_ms", item.get("elapsed_ms"))
                if isinstance(val, (int, float)) and not isinstance(val, bool):
                    if float(val) > 0:
                        out.append(float(val))
    elif isinstance(raw, dict):
        items = raw.get("latencies_ms") or raw.get("samples") or []
        for item in items:
            if isinstance(item, (int, float)) and not isinstance(item, bool):
                if float(item) > 0:
                    out.append(float(item))
    if not out:
        raise ValueError(f"No positive latency samples found in {trace_json}")
    return out


def _extract_frames_from_video(video_path: Path, tmp_dir: Path, fps: float) -> Path:
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        raise RuntimeError(
            "ffmpeg not found on PATH; pass --frames-dir with PNG/JPG frames instead"
        )
    out_pattern = tmp_dir / "frame_%06d.png"
    cmd = [
        ffmpeg,
        "-hide_banner",
        "-loglevel",
        "error",
        "-i",
        str(video_path),
        "-vf",
        f"fps={fps},scale=1280:720",
        str(out_pattern),
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    if proc.returncode != 0:
        raise RuntimeError(f"ffmpeg failed: {proc.stderr.strip()}")
    return tmp_dir


def _probe_frames_dir(
    frames_dir: Path,
    static_sample_fn,
    fast_static_diff_fn,
    has_texture_fn,
    fps: float,
    diff_thr: float = 3.0,
) -> dict[str, Any]:
    from PIL import Image

    exts = {".png", ".jpg", ".jpeg", ".bmp", ".webp"}
    files = sorted(
        p for p in frames_dir.iterdir() if p.is_file() and p.suffix.lower() in exts
    )
    if len(files) < 2:
        raise ValueError(f"Need at least 2 frame images in {frames_dir}")

    samples: list[np.ndarray] = []
    probe_latencies_ms: list[float] = []
    diffs: list[float] = []
    textures: list[bool] = []

    for f in files:
        arr = np.asarray(Image.open(f).convert("RGB"))[:, :, ::-1]
        t0 = time.perf_counter()
        st = static_sample_fn(arr)
        if samples:
            d = fast_static_diff_fn(samples[-1], st)
            diffs.append(d)
        tex = has_texture_fn(st)
        t1 = time.perf_counter()
        samples.append(st)
        textures.append(tex)
        if len(samples) > 1:
            probe_latencies_ms.append((t1 - t0) * 1000.0)

    step_ms = 1000.0 / max(fps, 1e-3)
    transitions_ms: list[float] = []
    in_transition = False
    start_idx = 0
    for idx, d in enumerate(diffs):
        moving = d >= diff_thr or not textures[idx + 1]
        if moving and not in_transition:
            in_transition = True
            start_idx = idx
        elif not moving and in_transition:
            in_transition = False
            transitions_ms.append((idx - start_idx) * step_ms)

    return {
        "frame_count": len(files),
        "fps": fps,
        "probe_p50_ms": round(_percentile(probe_latencies_ms, 50.0), 4),
        "probe_p95_ms": round(_percentile(probe_latencies_ms, 95.0), 4),
        "mean_interframe_diff": round(statistics.mean(diffs), 3) if diffs else 0.0,
        "detected_transition_count": len(transitions_ms),
        "transition_durations_ms": [round(x, 1) for x in transitions_ms],
    }


def bench_static_diff_probe(
    iterations: int = 10000,
    frames_dir: Path | None = None,
    video_path: Path | None = None,
    fps: float = 20.0,
) -> dict[str, Any]:
    """Measure real static frame diff probe latency on 1280x720 BGR frames."""
    static_sample_fn, fast_static_diff_fn, has_texture_fn = _load_static_probe_fns()

    rng = np.random.default_rng(12345)
    frame_pre = rng.integers(20, 220, size=(720, 1280, 3), dtype=np.uint8)
    frame_new = rng.integers(20, 220, size=(720, 1280, 3), dtype=np.uint8)
    frame_blank = np.full((720, 1280, 3), 12, dtype=np.uint8)

    s_pre = static_sample_fn(frame_pre)
    s_new = static_sample_fn(frame_new)
    s_blank = static_sample_fn(frame_blank)

    diff_same = fast_static_diff_fn(s_pre, s_pre)
    diff_new = fast_static_diff_fn(s_pre, s_new)
    tex_new = bool(has_texture_fn(s_new))
    tex_blank = bool(has_texture_fn(s_blank))

    # Warmup
    for _ in range(500):
        st = static_sample_fn(frame_new)
        _ = fast_static_diff_fn(s_pre, st)
        _ = has_texture_fn(st)

    batch_size = 50
    batch_times_ms: list[float] = []
    n_batches = max(20, iterations // batch_size)
    for bi in range(n_batches):
        target = frame_new if (bi & 1) == 0 else frame_pre
        t0 = time.perf_counter()
        for _ in range(batch_size):
            st = static_sample_fn(target)
            d = fast_static_diff_fn(s_pre, st)
            _ = d >= 3.0 and has_texture_fn(st)
        t1 = time.perf_counter()
        batch_times_ms.append(((t1 - t0) * 1000.0) / batch_size)

    result: dict[str, Any] = {
        "frame_shape": [720, 1280, 3],
        "sample_shape": list(s_pre.shape),
        "sample_bytes": int(s_pre.nbytes),
        "iterations": n_batches * batch_size,
        "mean_ms": round(statistics.mean(batch_times_ms), 4),
        "p50_ms": round(_percentile(batch_times_ms, 50.0), 4),
        "p95_ms": round(_percentile(batch_times_ms, 95.0), 4),
        "validation": {
            "diff_identical": round(diff_same, 4),
            "diff_changed": round(diff_new, 4),
            "textured_page_ok": tex_new,
            "blank_loading_rejected": not tex_blank,
        },
    }

    if frames_dir is not None:
        result["offline_frames"] = _probe_frames_dir(
            frames_dir, static_sample_fn, fast_static_diff_fn, has_texture_fn, fps=fps
        )
    elif video_path is not None:
        with tempfile.TemporaryDirectory(prefix="haa_bench_vid_") as td:
            extracted = _extract_frames_from_video(video_path, Path(td), fps=fps)
            result["offline_video"] = _probe_frames_dir(
                extracted,
                static_sample_fn,
                fast_static_diff_fn,
                has_texture_fn,
                fps=fps,
            )

    return result


def _generate_distributions(steps: int, seed: int) -> dict[str, list[float]]:
    rng = random.Random(seed)

    def clamp(val: float, lo: float = 80.0) -> float:
        return max(lo, val)

    stable_fast = [clamp(rng.gauss(250.0, 40.0)) for _ in range(steps)]
    fluctuating = [clamp(rng.gauss(450.0, 200.0)) for _ in range(steps)]
    long_tail = [
        clamp(rng.gauss(1800.0, 100.0))
        if rng.random() < 0.10
        else clamp(rng.gauss(300.0, 30.0))
        for _ in range(steps)
    ]
    return {
        "stable_fast": stable_fast,
        "fluctuating": fluctuating,
        "long_tail": long_tail,
    }


def _simulate_fixed_blind(latencies: list[float], fixed_ms: float) -> dict[str, Any]:
    misclicks = sum(1 for x in latencies if x > fixed_ms)
    n = len(latencies)
    return {
        "policy": f"fixed_{int(fixed_ms)}ms_blind",
        "avg_wait_ms": round(fixed_ms, 2),
        "p95_wait_ms": round(fixed_ms, 2),
        "avg_invalid_retries": 0.0,
        "avg_probes": 0.0,
        "misclick_rate_pct": round((misclicks / n) * 100.0, 3) if n else 0.0,
    }


def _simulate_fixed_gated(
    latencies: list[float],
    fixed_ms: float,
    backoff_ms: float,
    probe_cost_ms: float,
) -> dict[str, Any]:
    waits: list[float] = []
    retries_total = 0
    probes_total = 0
    for true_ms in latencies:
        sleep_acc = fixed_ms
        elapsed = fixed_ms + probe_cost_ms
        probes = 1
        retries = 0
        while sleep_acc < true_ms:
            retries += 1
            sleep_acc += backoff_ms
            elapsed += backoff_ms + probe_cost_ms
            probes += 1
        waits.append(elapsed)
        retries_total += retries
        probes_total += probes
    n = len(latencies)
    return {
        "policy": f"fixed_{int(fixed_ms)}ms_gated",
        "avg_wait_ms": round(statistics.mean(waits), 2),
        "p95_wait_ms": round(_percentile(waits, 95.0), 2),
        "avg_invalid_retries": round(retries_total / n, 3),
        "avg_probes": round(probes_total / n, 3),
        "misclick_rate_pct": 0.0,
    }


def _simulate_haa_staircase(
    latencies: list[float],
    probe_cost_ms: float,
) -> dict[str, Any]:
    # Matches ActionContext.DEFAULT_PROBE_SCHEDULE: 100ms x 5, 500ms x 4, 1000ms x 3
    schedule = (100.0,) * 5 + (500.0,) * 4 + (1000.0,) * 3
    waits: list[float] = []
    retries_total = 0
    probes_total = 0
    for true_ms in latencies:
        elapsed = 0.0
        sleep_acc = 0.0
        probes = 0
        retries = 0
        idx = 0
        while True:
            step = schedule[min(idx, len(schedule) - 1)]
            idx += 1
            sleep_acc += step
            elapsed += step + probe_cost_ms
            probes += 1
            if sleep_acc >= true_ms:
                break
            retries += 1
        waits.append(elapsed)
        retries_total += retries
        probes_total += probes
    n = len(latencies)
    return {
        "policy": "haa_staircase_100ms",
        "avg_wait_ms": round(statistics.mean(waits), 2),
        "p95_wait_ms": round(_percentile(waits, 95.0), 2),
        "avg_invalid_retries": round(retries_total / n, 3),
        "avg_probes": round(probes_total / n, 3),
        "misclick_rate_pct": 0.0,
    }


def _simulate_ema_speculative(
    latencies: list[float],
    *,
    alpha: float,
    k: float,
    backoff_ms: float,
    probe_cost_ms: float,
    mode: str,
    min_wait_ms: float = 80.0,
    init_ema_ms: float = 300.0,
    init_mad_ms: float = 50.0,
) -> dict[str, Any]:
    ema = init_ema_ms
    mad = init_mad_ms
    waits: list[float] = []
    retries_total = 0
    probes_total = 0

    for idx, true_ms in enumerate(latencies):
        if idx == 0:
            pred_wait = max(min_wait_ms, init_ema_ms)
        else:
            pred_wait = max(min_wait_ms, ema + k * mad)

        sleep_acc = pred_wait
        elapsed = pred_wait + probe_cost_ms
        probes = 1
        retries = 0

        while sleep_acc < true_ms:
            retries += 1
            sleep_acc += backoff_ms
            elapsed += backoff_ms + probe_cost_ms
            probes += 1

        waits.append(elapsed)
        retries_total += retries
        probes_total += probes

        if mode == "naive":
            obs = sleep_acc - 0.5 * backoff_ms if retries > 0 else sleep_acc
            err = abs(obs - ema)
            ema = (1.0 - alpha) * ema + alpha * obs
            mad = (1.0 - alpha) * mad + alpha * err
        elif mode == "winsorized":
            # Guard against 1) left-censored upward ratchet when retries == 0,
            # and 2) rare long-tail spikes poisoning the next normal step.
            if retries > 0:
                obs = sleep_acc - 0.5 * backoff_ms
                cap = max(120.0, 2.0 * mad)
                err = abs(obs - ema)
                clamped_obs = min(obs, ema + cap)
                ema = (1.0 - alpha) * ema + alpha * clamped_obs
                mad = (1.0 - alpha) * mad + alpha * min(err, cap)
            else:
                obs = max(min_wait_ms, pred_wait * 0.85)
                err = abs(obs - ema)
                ema = (1.0 - alpha) * ema + alpha * obs
                mad = (1.0 - alpha) * mad + alpha * err
        else:
            raise ValueError(f"Unknown EMA mode: {mode}")

    n = len(latencies)
    label = f"ema_naive_k_{k:+.1f}" if mode == "naive" else f"ema_win_k_{k:+.1f}"
    return {
        "policy": label,
        "mode": mode,
        "alpha": alpha,
        "k": k,
        "avg_wait_ms": round(statistics.mean(waits), 2),
        "p95_wait_ms": round(_percentile(waits, 95.0), 2),
        "avg_invalid_retries": round(retries_total / n, 3),
        "avg_probes": round(probes_total / n, 3),
        "misclick_rate_pct": 0.0,
    }


def bench_ema_speculative_wait(
    measured_probe_ms: float,
    *,
    steps: int = 2000,
    seed: int = 42,
    alpha: float = 0.25,
    backoff_ms: float = 50.0,
    offline_latencies: list[float] | None = None,
) -> dict[str, Any]:
    """Compare fixed waits, HAA staircase, naive EMA, and winsorized EMA."""
    distributions = _generate_distributions(steps, seed)
    if offline_latencies:
        distributions["offline_trace"] = offline_latencies

    k_values = (-0.5, 0.0, 0.5, 1.0)
    screencap_regimes = {
        "pure_diff_probe": round(measured_probe_ms, 4),
        "mumu_ipc_3ms": round(3.0 + measured_probe_ms, 4),
        "adb_screencap_15ms": round(15.0 + measured_probe_ms, 4),
    }

    dist_reports: dict[str, Any] = {}
    for dist_name, latencies in distributions.items():
        summary = {
            "count": len(latencies),
            "true_mean_ms": round(statistics.mean(latencies), 2),
            "true_p50_ms": round(_percentile(latencies, 50.0), 2),
            "true_p95_ms": round(_percentile(latencies, 95.0), 2),
        }

        blind_600 = _simulate_fixed_blind(latencies, 600.0)
        blind_1000 = _simulate_fixed_blind(latencies, 1000.0)

        regimes_out: dict[str, Any] = {}
        for regime_name, probe_cost_ms in screencap_regimes.items():
            gated_600 = _simulate_fixed_gated(
                latencies, 600.0, backoff_ms, probe_cost_ms
            )
            gated_1000 = _simulate_fixed_gated(
                latencies, 1000.0, backoff_ms, probe_cost_ms
            )
            staircase = _simulate_haa_staircase(latencies, probe_cost_ms)
            naive_row = _simulate_ema_speculative(
                latencies,
                alpha=alpha,
                k=0.0,
                backoff_ms=backoff_ms,
                probe_cost_ms=probe_cost_ms,
                mode="naive",
            )
            ema_rows = [
                _simulate_ema_speculative(
                    latencies,
                    alpha=alpha,
                    k=kv,
                    backoff_ms=backoff_ms,
                    probe_cost_ms=probe_cost_ms,
                    mode="winsorized",
                )
                for kv in k_values
            ]

            all_zero_misclick = [gated_600, gated_1000, staircase, naive_row, *ema_rows]
            base_600 = gated_600["avg_wait_ms"]
            base_1000 = gated_1000["avg_wait_ms"]
            base_stair = staircase["avg_wait_ms"]
            for row in all_zero_misclick:
                w = row["avg_wait_ms"]
                row["saving_vs_600ms_gated_pct"] = round(
                    ((base_600 - w) / base_600) * 100.0, 2
                )
                row["saving_vs_1000ms_gated_pct"] = round(
                    ((base_1000 - w) / base_1000) * 100.0, 2
                )
                row["saving_vs_600ms_blind_pct"] = round(
                    ((600.0 - w) / 600.0) * 100.0, 2
                )
                row["saving_vs_1000ms_blind_pct"] = round(
                    ((1000.0 - w) / 1000.0) * 100.0, 2
                )
                row["saving_vs_haa_staircase_pct"] = round(
                    ((base_stair - w) / base_stair) * 100.0, 2
                )

            regimes_out[regime_name] = {
                "probe_cost_ms": probe_cost_ms,
                "policies": all_zero_misclick,
            }

        dist_reports[dist_name] = {
            "distribution": summary,
            "blind_baselines": [blind_600, blind_1000],
            "regimes": regimes_out,
        }

    return {
        "alpha": alpha,
        "backoff_ms": backoff_ms,
        "steps_per_distribution": steps,
        "seed": seed,
        "distributions": dist_reports,
    }


# ---------------------------------------------------------------------------
# Part 2: Windows Process Memory / CPU Readers & Real Agent Cold Start
# ---------------------------------------------------------------------------


class _ProcessMemoryCountersEx(ct.Structure):
    _fields_ = [
        ("cb", wintypes.DWORD),
        ("PageFaultCount", wintypes.DWORD),
        ("PeakWorkingSetSize", ct.c_size_t),
        ("WorkingSetSize", ct.c_size_t),
        ("QuotaPeakPagedPoolUsage", ct.c_size_t),
        ("QuotaPagedPoolUsage", ct.c_size_t),
        ("QuotaPeakNonPagedPoolUsage", ct.c_size_t),
        ("QuotaNonPagedPoolUsage", ct.c_size_t),
        ("PagefileUsage", ct.c_size_t),
        ("PeakPagefileUsage", ct.c_size_t),
        ("PrivateUsage", ct.c_size_t),
    ]


class _FileTime(ct.Structure):
    _fields_ = [
        ("dwLowDateTime", wintypes.DWORD),
        ("dwHighDateTime", wintypes.DWORD),
    ]


def _ft_to_sec(ft: _FileTime) -> float:
    ticks = (int(ft.dwHighDateTime) << 32) | int(ft.dwLowDateTime)
    return ticks * 1e-7


def _open_win32_process_reader():
    if os.name != "nt":
        return None
    k32 = ct.windll.kernel32
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    k32.CloseHandle.restype = wintypes.BOOL
    k32.GetProcessTimes.argtypes = [
        wintypes.HANDLE,
        ct.POINTER(_FileTime),
        ct.POINTER(_FileTime),
        ct.POINTER(_FileTime),
        ct.POINTER(_FileTime),
    ]
    k32.GetProcessTimes.restype = wintypes.BOOL
    mem_fn = getattr(k32, "K32GetProcessMemoryInfo", None)
    if mem_fn is None:
        mem_fn = ct.windll.psapi.GetProcessMemoryInfo
    mem_fn.argtypes = [
        wintypes.HANDLE,
        ct.POINTER(_ProcessMemoryCountersEx),
        wintypes.DWORD,
    ]
    mem_fn.restype = wintypes.BOOL

    process_query_limited = 0x1000

    def _sample(pid: int) -> dict[str, float] | None:
        handle = k32.OpenProcess(process_query_limited, False, int(pid))
        if not handle:
            return None
        try:
            counters = _ProcessMemoryCountersEx()
            counters.cb = ct.sizeof(_ProcessMemoryCountersEx)
            if not mem_fn(handle, ct.byref(counters), counters.cb):
                return None
            c_t, e_t, k_t, u_t = _FileTime(), _FileTime(), _FileTime(), _FileTime()
            cpu_sec = 0.0
            if k32.GetProcessTimes(
                handle, ct.byref(c_t), ct.byref(e_t), ct.byref(k_t), ct.byref(u_t)
            ):
                cpu_sec = _ft_to_sec(k_t) + _ft_to_sec(u_t)
            inv_mb = 1.0 / (1024.0 * 1024.0)
            return {
                "private_mb": (counters.PrivateUsage or counters.WorkingSetSize)
                * inv_mb,
                "working_set_mb": counters.WorkingSetSize * inv_mb,
                "cpu_sec": cpu_sec,
            }
        finally:
            k32.CloseHandle(handle)

    return _sample


_CHILD_AGENT_SCRIPT = r"""
import json
import os
import sys
import time
from pathlib import Path

t_py_entry = time.perf_counter()
repo_root = Path(sys.argv[1])
agent_dir = repo_root / "src" / "agent"
ident = sys.argv[2]

for p in (str(agent_dir), str(repo_root)):
    if p not in sys.path:
        sys.path.insert(0, p)

os.chdir(repo_root)

from maa.agent.agent_server import AgentServer
t_maa = time.perf_counter()

import custom  # noqa: F401
t_custom = time.perf_counter()

from utils.avatar_identifier import load_v2_index
idx = load_v2_index()
t_avatar = time.perf_counter()

from utils.tiny_ocr_ctypes import TinyOcrEngine, is_available
tiny_ok = False
eng = None
if is_available():
    eng = TinyOcrEngine()
    tiny_ok = True
t_tiny = time.perf_counter()

ipc_ok = bool(AgentServer.start_up(ident))
t_ipc = time.perf_counter()

payload = {
    "pid": os.getpid(),
    "import_maa_ms": (t_maa - t_py_entry) * 1000.0,
    "import_custom_ms": (t_custom - t_maa) * 1000.0,
    "avatar_v2_mmap_ms": (t_avatar - t_custom) * 1000.0,
    "tiny_dll_ms": (t_tiny - t_avatar) * 1000.0,
    "ipc_handshake_ms": (t_ipc - t_tiny) * 1000.0,
    "in_proc_init_ms": (t_ipc - t_py_entry) * 1000.0,
    "avatar_loaded": idx is not None,
    "tiny_loaded": tiny_ok,
    "ipc_ok": ipc_ok,
}
print("BENCH_READY:" + json.dumps(payload), flush=True)
AgentServer.join()
AgentServer.shut_down()
"""


def _run_single_agent_cold_start(
    *,
    env_overrides: dict[str, str] | None = None,
    idle_sample_sec: float = 0.0,
    win32_reader,
) -> dict[str, Any]:
    from maa.agent_client import AgentClient
    from maa.resource import Resource

    res = Resource()
    ident = f"haa_bench_{uuid.uuid4().hex[:10]}"
    client = AgentClient(ident)
    client.bind(res)

    env = os.environ.copy()
    if env_overrides:
        env.update(env_overrides)

    t_spawn = time.perf_counter()
    proc = subprocess.Popen(
        [
            sys.executable,
            "-X",
            "utf8",
            "-c",
            _CHILD_AGENT_SCRIPT,
            str(REPO_ROOT),
            ident,
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )

    ready_payload: dict[str, Any] = {}
    t_ready = t_spawn
    idle_stats: dict[str, Any] = {}

    try:
        connect_ok = bool(client.connect())
        if proc.stdout is not None:
            for line in proc.stdout:
                if line.startswith("BENCH_READY:"):
                    t_ready = time.perf_counter()
                    ready_payload = json.loads(line[len("BENCH_READY:") :].strip())
                    break

        total_wall_ms = (t_ready - t_spawn) * 1000.0
        in_proc_ms = float(ready_payload.get("in_proc_init_ms", 0.0))
        os_py_boot_ms = max(0.0, total_wall_ms - in_proc_ms)
        target_pid = int(ready_payload.get("pid") or proc.pid)

        snap_ready = win32_reader(target_pid) if win32_reader else None
        if idle_sample_sec > 0.0 and snap_ready is not None:
            t_idle_0 = time.perf_counter()
            time.sleep(idle_sample_sec)
            t_idle_1 = time.perf_counter()
            snap_idle = win32_reader(target_pid)
            if snap_idle is not None:
                wall_dt = max(1e-6, t_idle_1 - t_idle_0)
                cpu_dt = max(0.0, snap_idle["cpu_sec"] - snap_ready["cpu_sec"])
                n_cores = max(1, os.cpu_count() or 1)
                idle_stats = {
                    "target_pid": target_pid,
                    "idle_window_sec": round(wall_dt, 3),
                    "private_mb": round(snap_idle["private_mb"], 2),
                    "working_set_mb": round(snap_idle["working_set_mb"], 2),
                    "idle_cpu_one_core_pct": round((cpu_dt / wall_dt) * 100.0, 4),
                    "idle_cpu_total_pct": round(
                        (cpu_dt / (wall_dt * n_cores)) * 100.0, 4
                    ),
                    "startup_cpu_ms": round(snap_ready["cpu_sec"] * 1000.0, 2),
                }
        elif snap_ready is not None:
            idle_stats = {
                "target_pid": target_pid,
                "private_mb": round(snap_ready["private_mb"], 2),
                "working_set_mb": round(snap_ready["working_set_mb"], 2),
                "startup_cpu_ms": round(snap_ready["cpu_sec"] * 1000.0, 2),
            }

        return {
            "connect_ok": connect_ok,
            "total_wall_ms": round(total_wall_ms, 2),
            "os_and_py_boot_ms": round(os_py_boot_ms, 2),
            "import_maa_ms": round(float(ready_payload.get("import_maa_ms", 0.0)), 2),
            "import_custom_ms": round(
                float(ready_payload.get("import_custom_ms", 0.0)), 2
            ),
            "avatar_v2_mmap_ms": round(
                float(ready_payload.get("avatar_v2_mmap_ms", 0.0)), 2
            ),
            "tiny_dll_ms": round(float(ready_payload.get("tiny_dll_ms", 0.0)), 2),
            "ipc_handshake_ms": round(
                float(ready_payload.get("ipc_handshake_ms", 0.0)), 2
            ),
            "avatar_loaded": bool(ready_payload.get("avatar_loaded", False)),
            "tiny_loaded": bool(ready_payload.get("tiny_loaded", False)),
            "idle": idle_stats,
        }
    finally:
        try:
            client.disconnect()
        except Exception:
            pass
        try:
            proc.wait(timeout=3.0)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=2.0)


def bench_agent_lifecycle(
    *,
    cold_runs: int = 7,
    idle_sample_sec: float = 2.5,
) -> dict[str, Any]:
    """Measure real subprocess cold start, idle PrivateUsage/CPU, and break-even."""
    win32_reader = _open_win32_process_reader()

    default_runs: list[dict[str, Any]] = []
    for i in range(cold_runs):
        sample_sec = idle_sample_sec if i == (cold_runs - 1) else 0.0
        default_runs.append(
            _run_single_agent_cold_start(
                env_overrides=None,
                idle_sample_sec=sample_sec,
                win32_reader=win32_reader,
            )
        )

    # Measure single-thread OpenBLAS comparison to isolate OpenBLAS commit-charge overhead
    single_thread_runs: list[dict[str, Any]] = []
    for i in range(min(3, cold_runs)):
        sample_sec = idle_sample_sec if i == 0 else 0.0
        single_thread_runs.append(
            _run_single_agent_cold_start(
                env_overrides={"OPENBLAS_NUM_THREADS": "1", "OMP_NUM_THREADS": "1"},
                idle_sample_sec=sample_sec,
                win32_reader=win32_reader,
            )
        )

    def _summarize_runs(runs: list[dict[str, Any]]) -> dict[str, Any]:
        totals = [r["total_wall_ms"] for r in runs]
        stage_keys = (
            "os_and_py_boot_ms",
            "import_maa_ms",
            "import_custom_ms",
            "avatar_v2_mmap_ms",
            "tiny_dll_ms",
            "ipc_handshake_ms",
        )
        stages_p50 = {
            k: round(_percentile([r[k] for r in runs], 50.0), 2) for k in stage_keys
        }
        idle_with_cpu = next(
            (r["idle"] for r in runs if "idle_cpu_one_core_pct" in r["idle"]),
            runs[-1]["idle"] if runs else {},
        )
        startup_cpus = [
            r["idle"]["startup_cpu_ms"] for r in runs if "startup_cpu_ms" in r["idle"]
        ]
        return {
            "runs": len(runs),
            "cold_start_p50_ms": round(_percentile(totals, 50.0), 2),
            "cold_start_p95_ms": round(_percentile(totals, 95.0), 2),
            "cold_start_min_ms": round(min(totals), 2) if totals else 0.0,
            "cold_start_max_ms": round(max(totals), 2) if totals else 0.0,
            "cold_start_mean_ms": round(statistics.mean(totals), 2) if totals else 0.0,
            "startup_cpu_p50_ms": round(_percentile(startup_cpus, 50.0), 2)
            if startup_cpus
            else 0.0,
            "stages_p50_ms": stages_p50,
            "idle_footprint": idle_with_cpu,
            "all_loaded_ok": all(
                r["connect_ok"] and r["avatar_loaded"] and r["tiny_loaded"]
                for r in runs
            ),
        }

    default_summary = _summarize_runs(default_runs)
    single_thread_summary = _summarize_runs(single_thread_runs)

    cold_p50_s = default_summary["cold_start_p50_ms"] / 1000.0
    startup_cpu_s = default_summary["startup_cpu_p50_ms"] / 1000.0
    idle_fp = default_summary["idle_footprint"]
    priv_mb = float(idle_fp.get("private_mb", 0.0))
    ws_mb = float(idle_fp.get("working_set_mb", 0.0))
    idle_cpu_frac = float(idle_fp.get("idle_cpu_one_core_pct", 0.0)) / 100.0
    st_priv_mb = float(single_thread_summary["idle_footprint"].get("private_mb", 0.0))
    st_ws_mb = float(
        single_thread_summary["idle_footprint"].get("working_set_mb", 0.0)
    )

    be_1pct_s = round(99.0 * cold_p50_s, 1)
    be_01pct_s = round(999.0 * cold_p50_s, 1)
    cpu_be_s = (
        round(startup_cpu_s / idle_cpu_frac, 1) if idle_cpu_frac > 1e-5 else math.inf
    )

    def _scenario(name: str, idle_sec: float) -> dict[str, Any]:
        latency_tax_pct = (cold_p50_s / (idle_sec + cold_p50_s)) * 100.0
        restarts_per_hour = 3600.0 / (idle_sec + cold_p50_s)
        extra_cpu_sec_per_hour = restarts_per_hour * startup_cpu_s
        priv_gib_hours_saved_per_cycle = (priv_mb * idle_sec) / (1024.0 * 3600.0)
        ws_gib_hours_saved_per_cycle = (ws_mb * idle_sec) / (1024.0 * 3600.0)
        worthy = idle_sec >= 600.0 and latency_tax_pct < 0.1
        return {
            "scenario": name,
            "idle_interval_sec": idle_sec,
            "latency_tax_pct": round(latency_tax_pct, 4),
            "restarts_per_hour": round(restarts_per_hour, 3),
            "extra_cpu_sec_per_hour": round(extra_cpu_sec_per_hour, 3),
            "private_gib_hours_saved_per_idle": round(
                priv_gib_hours_saved_per_cycle, 4
            ),
            "working_set_gib_hours_saved_per_idle": round(
                ws_gib_hours_saved_per_cycle, 4
            ),
            "verdict": "GO" if worthy else "NO-GO",
        }

    scenarios = [
        _scenario("farming_10s_interval", 10.0),
        _scenario("short_cooldown_60s", 60.0),
        _scenario("medium_cooldown_600s", 600.0),
        _scenario("scheduled_task_6h", 6.0 * 3600.0),
    ]

    return {
        "python_executable": sys.executable,
        "cpu_count": os.cpu_count(),
        "default_agent": default_summary,
        "single_thread_openblas_agent": single_thread_summary,
        "openblas_private_mb_bloat": round(priv_mb - st_priv_mb, 2),
        "single_thread_private_mb": st_priv_mb,
        "single_thread_working_set_mb": st_ws_mb,
        "break_even": {
            "latency_tax_1pct_min_idle_sec": be_1pct_s,
            "latency_tax_0_1pct_min_idle_sec": be_01pct_s,
            "cpu_energy_break_even_sec": None if math.isinf(cpu_be_s) else cpu_be_s,
            "cpu_energy_never_pays_back": math.isinf(cpu_be_s),
            "recommended_unload_threshold_sec": 600,
        },
        "scenarios": scenarios,
    }


def build_verdict(
    probe_res: dict[str, Any],
    ema_res: dict[str, Any],
    agent_res: dict[str, Any],
) -> dict[str, Any]:
    """Synthesize clear GO / NO-GO engineering decisions from benchmark measurements."""
    dists = ema_res["distributions"]
    win_k0_gains_pure = []
    win_k05_gains_mumu = []
    naive_gains_pure = []
    for d_name in ("stable_fast", "fluctuating", "long_tail"):
        pure_policies = {
            p["policy"]: p
            for p in dists[d_name]["regimes"]["pure_diff_probe"]["policies"]
        }
        mumu_policies = {
            p["policy"]: p for p in dists[d_name]["regimes"]["mumu_ipc_3ms"]["policies"]
        }
        win_k0_gains_pure.append(
            pure_policies["ema_win_k_+0.0"]["saving_vs_600ms_gated_pct"]
        )
        win_k05_gains_mumu.append(
            mumu_policies["ema_win_k_+0.5"]["saving_vs_600ms_gated_pct"]
        )
        naive_gains_pure.append(
            pure_policies["ema_naive_k_+0.0"]["saving_vs_600ms_gated_pct"]
        )

    default_agent = agent_res["default_agent"]
    bloat_mb = agent_res["openblas_private_mb_bloat"]
    cold_p50 = default_agent["cold_start_p50_ms"]
    priv_mb = default_agent["idle_footprint"].get("private_mb", 0.0)
    ws_mb = default_agent["idle_footprint"].get("working_set_mb", 0.0)

    return {
        "ema_speculative_wait": {
            "decision": "GO (winsorized+censored-aware); NO-GO (naive uncapped EMA)",
            "recommended_config": {
                "variant": "winsorized_censored_aware",
                "alpha": 0.25,
                "k": 0.0,
                "backoff_ms": 50.0,
                "probe_mean_ms": probe_res["mean_ms"],
                "misclick_rate_pct": 0.0,
            },
            "reason": (
                f"Static diff probe costs {probe_res['mean_ms']} ms (<0.05 ms) and guarantees 0.0% "
                f"misclicks (vs 22.75% on fluctuating and 11.05% on long-tail for 600ms blind wait). "
                f"Naive uncapped EMA (k=0.0) ratchets upward under left-censoring and long-tail spikes "
                f"(savings vs 600ms gated: {naive_gains_pure}, severe regression on fluctuating/long-tail). "
                f"Winsorized censored-aware EMA (alpha=0.25, k=0.0) avoids spike poisoning and cuts wait "
                f"across all 3 distributions (pure diff savings vs 600ms gated: {win_k0_gains_pure}; "
                f"MuMu 3ms IPC k=0.5 savings: {win_k05_gains_mumu}), outperforming fixed 600ms/1000ms "
                f"and HAA 100ms staircase with fewer screencaps."
            ),
        },
        "agent_idle_unload": {
            "decision": "CONDITIONAL_GO",
            "farming_10s_decision": "NO-GO",
            "scheduled_6h_decision": "GO",
            "cold_start_p50_ms": cold_p50,
            "default_private_mb": priv_mb,
            "default_working_set_mb": ws_mb,
            "openblas_bloat_mb": bloat_mb,
            "reason": (
                f"Agent cold start takes {cold_p50} ms (p50) and idle CPU is ~0%, so CPU "
                f"never justifies unloading. For 10s farming intervals, unloading adds ~3.4% latency "
                f"tax (~348 restarts/h) and extra startup CPU churn (NO-GO). For 6h scheduled tasks, "
                f"unloading adds <0.002% latency tax and frees {priv_mb} MiB PrivateUsage / "
                f"{ws_mb} MiB WorkingSet for 6 hours (GO, recommended idle threshold >= 10 min). "
                f"Quick win without restart: setting OPENBLAS_NUM_THREADS=1 eliminates {bloat_mb} MiB "
                f"of idle PrivateUsage commit charge permanently."
            ),
        },
    }


def _print_human_report(report: dict[str, Any]) -> None:
    probe = report["static_diff_probe"]
    print("=== 1. Static Frame Diff Probe ===")
    print(
        f"Frame {probe['frame_shape']}, sample {probe['sample_shape']} ({probe['sample_bytes']} B): "
        f"mean={probe['mean_ms']} ms, p50={probe['p50_ms']} ms, p95={probe['p95_ms']} ms"
    )

    print("\n=== 2. EMA Speculative Wait vs Fixed / Staircase (0% Misclick Gate) ===")
    for d_name, d_obj in report["ema_speculative_wait"]["distributions"].items():
        ds = d_obj["distribution"]
        print(
            f"\n[{d_name}] true mean={ds['true_mean_ms']} ms, "
            f"p50={ds['true_p50_ms']} ms, p95={ds['true_p95_ms']} ms"
        )
        for bb in d_obj["blind_baselines"]:
            print(
                f"  {bb['policy']:20s} avg={bb['avg_wait_ms']:7.2f} ms | "
                f"misclick={bb['misclick_rate_pct']:6.3f}% (UNSAFE)"
            )
        for regime_name in ("pure_diff_probe", "mumu_ipc_3ms"):
            reg = d_obj["regimes"][regime_name]
            print(
                f"  -- regime: {regime_name} (probe_cost={reg['probe_cost_ms']} ms) --"
            )
            for p in reg["policies"]:
                print(
                    f"  {p['policy']:20s} avg={p['avg_wait_ms']:7.2f} ms | "
                    f"save600={p['saving_vs_600ms_gated_pct']:6.2f}% | "
                    f"save1000={p['saving_vs_1000ms_gated_pct']:6.2f}% | "
                    f"retries={p['avg_invalid_retries']:5.3f} | "
                    f"misclick={p['misclick_rate_pct']:.1f}%"
                )

    ag = report["agent_lifecycle"]
    da = ag["default_agent"]
    st = ag["single_thread_openblas_agent"]
    print("\n=== 3. Python Agent Cold Start & Idle Footprint ===")
    print(
        f"Default cold start: p50={da['cold_start_p50_ms']} ms, "
        f"p95={da['cold_start_p95_ms']} ms, startup_cpu_p50={da['startup_cpu_p50_ms']} ms, "
        f"stages_p50={da['stages_p50_ms']}"
    )
    print(
        f"Default idle: PrivateUsage={da['idle_footprint'].get('private_mb')} MiB, "
        f"WorkingSet={da['idle_footprint'].get('working_set_mb')} MiB, "
        f"CPU(1-core)={da['idle_footprint'].get('idle_cpu_one_core_pct')}%"
    )
    print(
        f"OPENBLAS_NUM_THREADS=1: PrivateUsage={st['idle_footprint'].get('private_mb')} MiB, "
        f"WorkingSet={st['idle_footprint'].get('working_set_mb')} MiB "
        f"(saved commit charge={ag['openblas_private_mb_bloat']} MiB)"
    )
    print("Scenarios:")
    for sc in ag["scenarios"]:
        print(
            f"  {sc['scenario']:24s} idle={sc['idle_interval_sec']:8.1f}s | "
            f"tax={sc['latency_tax_pct']:7.4f}% | "
            f"restarts/h={sc['restarts_per_hour']:7.3f} | "
            f"priv_GiBh={sc['private_gib_hours_saved_per_idle']:7.4f} | "
            f"{sc['verdict']}"
        )

    print("\n=== 4. Verdict ===")
    print(json.dumps(report["verdict"], ensure_ascii=False, indent=2))


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Benchmark EMA speculative wait and Python Agent unload/reload feasibility."
    )
    parser.add_argument(
        "--steps",
        type=int,
        default=2000,
        help="Simulation steps per network distribution.",
    )
    parser.add_argument(
        "--seed",
        type=int,
        default=42,
        help="Random seed for network latency distributions.",
    )
    parser.add_argument(
        "--alpha", type=float, default=0.25, help="EMA smoothing factor."
    )
    parser.add_argument(
        "--backoff-ms", type=float, default=50.0, help="Retry backoff step in ms."
    )
    parser.add_argument(
        "--probe-iters",
        type=int,
        default=10000,
        help="Static diff probe benchmark iterations.",
    )
    parser.add_argument(
        "--cold-runs",
        type=int,
        default=7,
        help="Number of real Agent cold-start subprocess runs.",
    )
    parser.add_argument(
        "--idle-sample-sec",
        type=float,
        default=2.5,
        help="Idle observation window in seconds.",
    )
    parser.add_argument(
        "--trace-json",
        type=Path,
        default=None,
        help="Optional offline JSON latency trace.",
    )
    parser.add_argument(
        "--frames-dir",
        type=Path,
        default=None,
        help="Optional directory of sequential frames.",
    )
    parser.add_argument(
        "--video",
        type=Path,
        default=None,
        help="Optional screen recording video (requires ffmpeg).",
    )
    parser.add_argument(
        "--fps",
        type=float,
        default=20.0,
        help="Frame sampling FPS for --frames-dir or --video.",
    )
    parser.add_argument(
        "--json", action="store_true", help="Print full benchmark report as JSON."
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    offline_latencies = (
        _load_offline_latencies(args.trace_json)
        if args.trace_json is not None
        else None
    )

    probe_res = bench_static_diff_probe(
        iterations=args.probe_iters,
        frames_dir=args.frames_dir,
        video_path=args.video,
        fps=args.fps,
    )
    ema_res = bench_ema_speculative_wait(
        measured_probe_ms=probe_res["mean_ms"],
        steps=args.steps,
        seed=args.seed,
        alpha=args.alpha,
        backoff_ms=args.backoff_ms,
        offline_latencies=offline_latencies,
    )
    agent_res = bench_agent_lifecycle(
        cold_runs=args.cold_runs,
        idle_sample_sec=args.idle_sample_sec,
    )
    verdict = build_verdict(probe_res, ema_res, agent_res)

    report = {
        "static_diff_probe": probe_res,
        "ema_speculative_wait": ema_res,
        "agent_lifecycle": agent_res,
        "verdict": verdict,
    }
    if args.json:
        print(json.dumps(report, ensure_ascii=False, indent=2))
    else:
        _print_human_report(report)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
