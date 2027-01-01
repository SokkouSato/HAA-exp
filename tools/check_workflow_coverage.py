"""Automated gate verifying CI and exp-release workflows cover major repo capabilities."""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from pathlib import Path
import re
import sys

REPO_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_EXP_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "exp-release.yml"
DEFAULT_CI_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "ci.yml"
DEFAULT_AVATAR_V2 = REPO_ROOT / "assets" / "index" / "avatar_descriptors_v2.npz"


@dataclass(frozen=True)
class CheckItem:
    id: str
    description: str
    target: str
    tokens: tuple[str, ...]


EXP_REQUIRED_CHECKS = (
    CheckItem(
        id="native_tiny_ocr_build",
        description="rec_tiny.cpp compiled to haa_ocr_tiny.dll",
        target="exp-release.yml",
        tokens=("rec_tiny.cpp", "haa_ocr_tiny.dll"),
    ),
    CheckItem(
        id="v6_models_and_pack",
        description="fetch_v6_ocr_models.py and pack_v6_tiny.py producing rec_v6_tiny.f16.bin",
        target="exp-release.yml",
        tokens=("fetch_v6_ocr_models.py", "pack_v6_tiny.py", "rec_v6_tiny.f16.bin"),
    ),
    CheckItem(
        id="avatar_index_v2_asserted",
        description="exp-release.yml asserts avatar_descriptors_v2.npz in packaged bundle",
        target="exp-release.yml",
        tokens=("assets/index/avatar_descriptors_v2.npz",),
    ),
    CheckItem(
        id="exp_build_flags",
        description="--ocr-profile (v6-small) and --include-tiny-ocr build switches",
        target="exp-release.yml",
        tokens=("--ocr-profile", "v6-small", "--include-tiny-ocr"),
    ),
    CheckItem(
        id="lean_jpg_avatars_flag",
        description="lean_jpg_avatars input, --lean-jpg-avatars switch, and catalog_icons.json verification",
        target="exp-release.yml",
        tokens=("lean_jpg_avatars", "--lean-jpg-avatars", "catalog_icons.json"),
    ),
    CheckItem(
        id="gates_in_exp_release",
        description="check_fr_dp_matrix.py and check_workflow_coverage.py gates",
        target="exp-release.yml",
        tokens=("check_fr_dp_matrix.py", "check_workflow_coverage.py"),
    ),
    CheckItem(
        id="tests_and_portable_verify",
        description="haa_build.py test-all and verify_portable.py",
        target="exp-release.yml",
        tokens=("haa_build.py test-all", "verify_portable.py"),
    ),
    CheckItem(
        id="perf_diagnose_gate",
        description="HAA_PERF_TRACE offline probe and perf_diagnose.py latency/fallback gate",
        target="exp-release.yml",
        tokens=("perf_diagnose.py", "HAA_PERF_TRACE"),
    ),
    CheckItem(
        id="tag_trigger_and_concurrency",
        description="exp-release.yml handles v* tag pushes with unified haa-release concurrency",
        target="exp-release.yml",
        tokens=("tags:", "v*", "haa-release-"),
    ),
    CheckItem(
        id="build_provenance_attestation",
        description="exp-release.yml attests release ZIP provenance with actions/attest-build-provenance",
        target="exp-release.yml",
        tokens=("actions/attest-build-provenance",),
    ),
    CheckItem(
        id="haa_text_ocr_compile",
        description="exp-release.yml compile-verifies HAA32-multi haa_text.dll",
        target="exp-release.yml",
        tokens=("src/native/ocr_text", "haa_text.dll"),
    ),
    CheckItem(
        id="zero_python_engine_and_nsh",
        description="exp-release.yml integrates pinned HAA-engine and HAA-nsh binaries",
        target="exp-release.yml",
        tokens=(
            "SokkouSato/HAA-engine",
            "SokkouSato/HAA-nsh",
            "--zero-python",
            "--engine-exe",
            "--nsh-dir",
        ),
    ),
    CheckItem(
        id="webp_atlas_png_twin",
        description="exp-release.yml asserts the PNG atlas twin shipped for WPF icon consumers",
        target="exp-release.yml",
        tokens=("avatars_atlas.png",),
    ),
)

CI_REQUIRED_CHECKS = (
    CheckItem(
        id="gates_in_ci",
        description="ci.yml runs check_fr_dp_matrix.py and check_workflow_coverage.py",
        target="ci.yml",
        tokens=("check_fr_dp_matrix.py", "check_workflow_coverage.py"),
    ),
    CheckItem(
        id="native_tiny_ocr_build",
        description="ci.yml compiles rec_tiny.cpp to haa_ocr_tiny.dll",
        target="ci.yml",
        tokens=("rec_tiny.cpp", "haa_ocr_tiny.dll"),
    ),
    CheckItem(
        id="v6_models_and_pack",
        description="ci.yml runs fetch_v6_ocr_models.py and pack_v6_tiny.py producing rec_v6_tiny.f16.bin",
        target="ci.yml",
        tokens=("fetch_v6_ocr_models.py", "pack_v6_tiny.py", "rec_v6_tiny.f16.bin"),
    ),
    CheckItem(
        id="haa_text_ocr_compile",
        description="ci.yml compile-verifies HAA32-multi haa_text.dll",
        target="ci.yml",
        tokens=("src/native/ocr_text", "haa_text.dll"),
    ),
    CheckItem(
        id="zero_python_engine_and_nsh",
        description="ci.yml verifies zero-Python HAA-engine + HAA-nsh portable smoke bundle",
        target="ci.yml",
        tokens=(
            "SokkouSato/HAA-engine",
            "SokkouSato/HAA-nsh",
            "--zero-python",
            "--engine-exe",
            "--nsh-dir",
        ),
    ),
)


def _has_v_tag_push_trigger(workflow_text: str) -> bool:
    try:
        import yaml
    except ImportError:
        yaml = None

    if yaml is not None:
        try:
            data = yaml.safe_load(workflow_text)
        except Exception:
            data = None
        if isinstance(data, dict):
            on_cfg = data.get("on") if "on" in data else data.get(True)
            if isinstance(on_cfg, dict):
                push_cfg = on_cfg.get("push")
                if isinstance(push_cfg, dict):
                    tags = push_cfg.get("tags")
                    if isinstance(tags, str):
                        return "v*" in tags
                    if isinstance(tags, list):
                        return any(isinstance(t, str) and "v*" in t for t in tags)
            return False

    has_push = bool(re.search(r"^\s*push\s*:", workflow_text, flags=re.MULTILINE))
    has_v_tag = bool(
        re.search(
            r"tags\s*:[^\n]*v\*|^\s*-\s*['\"]?v\*['\"]?",
            workflow_text,
            flags=re.MULTILINE,
        )
    )
    return has_push and has_v_tag


def check_coverage(
    *,
    exp_workflow: Path = DEFAULT_EXP_WORKFLOW,
    ci_workflow: Path = DEFAULT_CI_WORKFLOW,
    avatar_v2: Path = DEFAULT_AVATAR_V2,
    workflows_dir: Path | None = None,
) -> list[str]:
    errors: list[str] = []

    if not avatar_v2.is_file():
        errors.append(f"[MISSING_ASSET] Required asset not found: {avatar_v2}")

    if not exp_workflow.is_file():
        errors.append(f"[MISSING_WORKFLOW] Not found: {exp_workflow}")
        exp_text = ""
    else:
        exp_text = exp_workflow.read_text(encoding="utf-8")

    if not ci_workflow.is_file():
        errors.append(f"[MISSING_WORKFLOW] Not found: {ci_workflow}")
        ci_text = ""
    else:
        ci_text = ci_workflow.read_text(encoding="utf-8")

    if exp_text:
        for item in EXP_REQUIRED_CHECKS:
            missing = [tok for tok in item.tokens if tok not in exp_text]
            if missing:
                errors.append(
                    f"[MISSING_TOKEN] {item.target} ({item.id}): {item.description} - missing: {', '.join(missing)}"
                )

    if ci_text:
        for item in CI_REQUIRED_CHECKS:
            missing = [tok for tok in item.tokens if tok not in ci_text]
            if missing:
                errors.append(
                    f"[MISSING_TOKEN] {item.target} ({item.id}): {item.description} - missing: {', '.join(missing)}"
                )

    scan_dir = workflows_dir if workflows_dir is not None else exp_workflow.parent
    if scan_dir.is_dir():
        exp_resolved = exp_workflow.resolve()
        for wf_path in sorted(scan_dir.iterdir()):
            if not wf_path.is_file() or wf_path.suffix.lower() not in {".yml", ".yaml"}:
                continue
            if wf_path.resolve() == exp_resolved:
                continue
            wf_text = wf_path.read_text(encoding="utf-8")
            if _has_v_tag_push_trigger(wf_text):
                errors.append(
                    f"[DUPLICATE_TAG_TRIGGER] {wf_path.name} defines a v* tag push trigger; "
                    f"only {exp_workflow.name} may publish v* tags"
                )

    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Verify workflow coverage for major repository updates."
    )
    parser.add_argument("--exp-workflow", type=Path, default=DEFAULT_EXP_WORKFLOW)
    parser.add_argument("--ci-workflow", type=Path, default=DEFAULT_CI_WORKFLOW)
    parser.add_argument("--avatar-v2", type=Path, default=DEFAULT_AVATAR_V2)
    args = parser.parse_args(argv)

    errors = check_coverage(
        exp_workflow=args.exp_workflow,
        ci_workflow=args.ci_workflow,
        avatar_v2=args.avatar_v2,
    )
    if errors:
        for err in errors:
            print(err, file=sys.stderr)
        return 1

    print(
        f"[OK] Workflow coverage verified "
        f"({len(EXP_REQUIRED_CHECKS)} exp-release checks, {len(CI_REQUIRED_CHECKS)} ci checks, avatar v2 present)."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
