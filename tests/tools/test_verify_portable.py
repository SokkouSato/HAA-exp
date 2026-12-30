"""Unit tests for tools/verify_portable.py hard quality gates."""

from __future__ import annotations

import hashlib
import importlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

verify_portable = importlib.import_module("verify_portable")


def _seed_valid_bundle(root: Path) -> None:
    files = [
        "HAA.exe",
        "MaaFramework.dll",
        "MaaAgentClient.dll",
        "MaaAgentServer.dll",
        "MaaAdbControlUnit.dll",
        "webgpu_dawn_maa.dll",
        "assets/interface.json",
        "assets/icon.png",
        "assets/resource/base/model/ocr/det.onnx",
        "agent/main.py",
        "runtime/python/python.exe",
        "runtime/python/python312.zip",
        "runtime/python/python312._pth",
        "updater/HAA.Updater.exe",
    ]
    for rel in files:
        p = root / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(b"ok")
    (root / "filelist.txt").write_text("\n".join(files) + "\n", encoding="utf-8")


def _seed_valid_zero_python_bundle(root: Path) -> None:
    files = [
        "HAA.exe",
        "haa-engine.exe",
        "MaaFramework.dll",
        "MaaAdbControlUnit.dll",
        "webgpu_dawn_maa.dll",
        "assets/interface.json",
        "assets/icon.png",
        "assets/resource/base/model/ocr/det.onnx",
        "assets/model/ocr_tiny/haa_ocr_tiny.dll",
        "assets/model/ocr_tiny/rec_v6_tiny.f16.bin",
        "assets/model/ocr_tiny/keys_v6_tiny.txt",
        "updater/HAA.Updater.exe",
    ]
    for rel in files:
        p = root / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(b"ok")
    (root / "filelist.txt").write_text("\n".join(files) + "\n", encoding="utf-8")


def _write_candidate_fixture(
    dist_dir: Path,
    *,
    sw_ver: str = "2.1.4",
    full_res_ver: str = "v1.0.6",
    res_zip_ver: str = "v1.0.6",
    res_zip_name_ver: str = "v1.0.6",
    full_extra: bytes = b'{"tasks":{"demo":{}}}',
    res_extra: bytes = b'{"tasks":{"demo":{}}}',
    write_sums: bool = True,
    corrupt_sum: bool = False,
) -> tuple[Path, Path, Path]:
    dist_dir.mkdir(parents=True, exist_ok=True)
    full_zip = dist_dir / f"HAA-{sw_ver}-win-x64.zip"
    with zipfile.ZipFile(full_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("HAA/HAA.exe", b"fake-exe")
        zf.writestr(
            "HAA/assets/interface.json",
            json.dumps(
                {"interface_version": 2, "name": "HAA", "version": full_res_ver}
            ),
        )
        zf.writestr("HAA/assets/data/task_capabilities.json", full_extra)

    res_zip = dist_dir / f"HAA-resource-{res_zip_name_ver}.zip"
    with zipfile.ZipFile(res_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr(
            "assets/interface.json",
            json.dumps({"interface_version": 2, "name": "HAA", "version": res_zip_ver}),
        )
        zf.writestr("assets/data/task_capabilities.json", res_extra)

    baseline = dist_dir / "release_baseline.json"
    baseline.write_text(
        json.dumps(
            {
                "schema_version": 1,
                "software_version": "2.1.3",
                "resource_version": "v1.0.5",
                "assets_content_hash": "1f2469eae54abd5497e002434dd298fc52bd2f7a694fd08554a576032f91aff0",
                "file_count": 4554,
                "git_commit": "8f0dfcb",
            }
        ),
        encoding="utf-8",
    )

    if write_sums:
        full_sha = hashlib.sha256(full_zip.read_bytes()).hexdigest()
        res_sha = hashlib.sha256(res_zip.read_bytes()).hexdigest()
        if corrupt_sum:
            res_sha = "0" * 64
        (dist_dir / "SHA256SUMS.txt").write_text(
            f"{full_sha}  {full_zip.name}\n{res_sha}  {res_zip.name}\n",
            encoding="utf-8",
        )

    return full_zip, res_zip, baseline


class VerifyPortableTests(unittest.TestCase):
    def test_valid_minimal_bundle_passes_audit(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_bundle(dist)
            res = verify_portable.audit_bundle_structure(dist)
            self.assertEqual(res["errors"], [])

    def test_forbidden_qt_scripts_and_duplicate_maa_bin_are_rejected(self):
        cases = [
            "runtime/python/Lib/site-packages/PySide6/Qt6Core.dll",
            "launch.bat",
            "install.ps1",
            "Microsoft.Windows.SDK.NET.dll",
            "runtime/python/Lib/site-packages/maa/bin/MaaFramework.dll",
            "runtime/python/Lib/site-packages/pytest/__init__.py",
            "runtime/python/Lib/site-packages/loguru/__init__.py",
            "MAH-GUI-Preview/app/main.py",
        ]
        for bad_rel in cases:
            with self.subTest(bad_rel=bad_rel):
                with tempfile.TemporaryDirectory() as tmp:
                    dist = Path(tmp) / "HAA"
                    _seed_valid_bundle(dist)
                    bad = dist / bad_rel
                    bad.parent.mkdir(parents=True, exist_ok=True)
                    bad.write_bytes(b"bad")
                    res = verify_portable.audit_bundle_structure(dist)
                    self.assertTrue(
                        any("Forbidden assets" in e for e in res["errors"]),
                        f"Expected forbidden asset error for {bad_rel}, got {res['errors']}",
                    )

    def test_multi_file_updater_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_bundle(dist)
            (dist / "updater" / "coreclr.dll").write_bytes(b"extra")
            res = verify_portable.audit_bundle_structure(dist)
            self.assertTrue(any("updater/" in e for e in res["errors"]))

    def test_candidate_verification_passes_and_detects_both_upgrades(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist_dir = Path(tmp) / "dist"
            _full_zip, _res_zip, baseline = _write_candidate_fixture(dist_dir)
            result = verify_portable.verify_release_candidate(
                dist_dir,
                "2.1.4",
                baseline,
                product_version_reader=lambda _p: "2.1.4+abcdef1234",
            )
            self.assertEqual(result["errors"], [])
            self.assertEqual(result["resource_version"], "v1.0.6")
            sim = result["upgrade_simulation"]
            self.assertEqual(sim["from_software"], "2.1.3")
            self.assertEqual(sim["to_software"], "2.1.4")
            self.assertTrue(sim["software_update_detected"])
            self.assertEqual(sim["from_resource"], "v1.0.5")
            self.assertEqual(sim["to_resource"], "v1.0.6")
            self.assertTrue(sim["assets_changed"])
            self.assertTrue(sim["resource_update_detected"])

    def test_candidate_verification_fails_on_version_and_integrity_mismatches(self):
        cases = [
            (
                "non_increasing_sw",
                dict(sw_ver="2.1.3"),
                lambda _p: "2.1.3+abc",
                "strictly greater",
            ),
            (
                "exe_prod_mismatch",
                dict(sw_ver="2.1.4"),
                lambda _p: "2.1.3+abc",
                "ProductVersion mismatch",
            ),
            (
                "exe_prod_prefix_trap",
                dict(sw_ver="2.1.4"),
                lambda _p: "2.1.40+abc",
                "ProductVersion mismatch",
            ),
            (
                "full_vs_res_ver_mismatch",
                dict(
                    full_res_ver="v1.0.6",
                    res_zip_ver="v1.0.5",
                    res_zip_name_ver="v1.0.6",
                ),
                lambda _p: "2.1.4",
                "Resource version mismatch",
            ),
            (
                "res_filename_mismatch",
                dict(
                    full_res_ver="v1.0.6",
                    res_zip_ver="v1.0.7",
                    res_zip_name_ver="v1.0.6",
                ),
                lambda _p: "2.1.4",
                "filename mismatch",
            ),
            (
                "asset_hash_mismatch",
                dict(full_extra=b"a", res_extra=b"b"),
                lambda _p: "2.1.4",
                "content hash mismatch",
            ),
            (
                "missing_sha256sums",
                dict(write_sums=False),
                lambda _p: "2.1.4",
                "Missing SHA256SUMS.txt",
            ),
            (
                "bad_sha256sums",
                dict(corrupt_sum=True),
                lambda _p: "2.1.4",
                "SHA256SUMS.txt mismatch",
            ),
            (
                "changed_assets_unbumped_res",
                dict(
                    full_res_ver="v1.0.5",
                    res_zip_ver="v1.0.5",
                    res_zip_name_ver="v1.0.5",
                ),
                lambda _p: "2.1.4",
                "Assets changed relative to baseline",
            ),
        ]
        for name, kwargs, reader, expected_substr in cases:
            with self.subTest(case=name):
                with tempfile.TemporaryDirectory() as tmp:
                    dist_dir = Path(tmp) / "dist"
                    _full_zip, _res_zip, baseline = _write_candidate_fixture(
                        dist_dir, **kwargs
                    )
                    result = verify_portable.verify_release_candidate(
                        dist_dir,
                        kwargs.get("sw_ver", "2.1.4"),
                        baseline,
                        product_version_reader=reader,
                    )
                    self.assertTrue(
                        any(expected_substr in e for e in result["errors"]),
                        f"Expected error containing {expected_substr!r}, got {result['errors']}",
                    )

    def test_candidate_cli_audits_the_zip_even_when_an_unrelated_directory_is_good(
        self,
    ):
        from unittest.mock import patch

        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "dist"
            _, _, baseline = _write_candidate_fixture(dist)
            _seed_valid_bundle(dist / "HAA")
            args = [
                "--dist",
                str(dist / "HAA"),
                "--dist-dir",
                str(dist),
                "--baseline-manifest",
                str(baseline),
                "--candidate-version",
                "2.1.4",
            ]
            with (
                patch.object(
                    verify_portable, "read_pe_product_version", return_value="2.1.4"
                ),
                patch.object(verify_portable, "run_isolated_smoke") as smoke,
            ):
                for extra in ([], ["--skip-runtime"]):
                    self.assertNotEqual(verify_portable.main(args + extra), 0)
                smoke.assert_not_called()

    def test_candidate_cli_rejects_downgrade_version(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist_dir = Path(tmp) / "dist"
            _full_zip, _res_zip, baseline = _write_candidate_fixture(
                dist_dir, sw_ver="2.1.3"
            )
            rc = verify_portable.main(
                [
                    "--candidate-version",
                    "2.1.3",
                    "--baseline-manifest",
                    str(baseline),
                    "--dist-dir",
                    str(dist_dir),
                    "--skip-runtime",
                ]
            )
            self.assertEqual(rc, 1)

    def test_read_pe_product_version_real_exe_if_present(self):
        exe = REPO_ROOT / "dist" / "HAA" / "HAA.exe"
        if not exe.is_file():
            self.skipTest("dist/HAA/HAA.exe not built in this environment")
        ver = verify_portable.read_pe_product_version(exe)
        self.assertTrue(ver, "Expected non-empty PE ProductVersion")
        self.assertRegex(ver, r"^\d+\.\d+\.\d+")

    def test_zero_python_bundle_passes_audit_and_cli_autodetects(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_zero_python_bundle(dist)
            res = verify_portable.audit_bundle_structure(dist, zero_python=True)
            self.assertEqual(res["errors"], [])

            # CLI auto-detects zero_python when haa-engine.exe is present and runtime/python is absent
            rc = verify_portable.main(["--dist", str(dist), "--skip-runtime"])
            self.assertEqual(rc, 0)

    def test_zero_python_audit_rejects_missing_tiny_ocr_and_python_remnants(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_zero_python_bundle(dist)
            (dist / "assets" / "model" / "ocr_tiny" / "haa_ocr_tiny.dll").unlink()
            res = verify_portable.audit_bundle_structure(dist, zero_python=True)
            self.assertTrue(
                any("ocr_tiny/haa_ocr_tiny.dll" in e for e in res["errors"]),
                res["errors"],
            )

        for remnant in (
            "MaaAgentClient.dll",
            "MaaAgentServer.dll",
            "agent/main.py",
            "runtime/python/python.exe",
        ):
            with self.subTest(remnant=remnant):
                with tempfile.TemporaryDirectory() as tmp:
                    dist = Path(tmp) / "HAA"
                    _seed_valid_zero_python_bundle(dist)
                    p = dist / remnant
                    p.parent.mkdir(parents=True, exist_ok=True)
                    p.write_bytes(b"bad")
                    res = verify_portable.audit_bundle_structure(dist, zero_python=True)
                    self.assertTrue(
                        any(
                            "Zero-Python bundle must not contain" in e
                            for e in res["errors"]
                        ),
                        f"Expected error for {remnant}, got {res['errors']}",
                    )

        # 2-file HAA32-multi bundle passes zero-python audit and partial HAA32-multi rejects missing multi.bin
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_zero_python_bundle(dist)
            for fname in (
                "haa_ocr_tiny.dll",
                "rec_v6_tiny.f16.bin",
                "keys_v6_tiny.txt",
            ):
                (dist / "assets" / "model" / "ocr_tiny" / fname).unlink()
            (dist / "assets" / "model" / "ocr_tiny" / "haa_text.dll").write_bytes(
                b"multi-dll"
            )
            (dist / "assets" / "model" / "ocr_tiny" / "multi.bin").write_bytes(
                b"multi-bin"
            )
            listed = [
                ln
                for ln in (dist / "filelist.txt")
                .read_text(encoding="utf-8")
                .splitlines()
                if "ocr_tiny/" not in ln
            ] + [
                "assets/model/ocr_tiny/haa_text.dll",
                "assets/model/ocr_tiny/multi.bin",
            ]
            (dist / "filelist.txt").write_text(
                "\n".join(listed) + "\n", encoding="utf-8"
            )

            ok_multi = verify_portable.audit_bundle_structure(dist, zero_python=True)
            self.assertEqual(ok_multi["errors"], [])

            (dist / "assets" / "model" / "ocr_tiny" / "multi.bin").unlink()
            bad_multi = verify_portable.audit_bundle_structure(dist, zero_python=True)
            self.assertTrue(
                any("ocr_tiny/multi.bin" in e for e in bad_multi["errors"]),
                bad_multi["errors"],
            )

    def test_zero_python_run_isolated_smoke_runs_doctor_and_validates_checks(self):
        import subprocess
        from unittest.mock import patch

        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_zero_python_bundle(dist)
            (dist / "HAA.exe").unlink()  # skip UI launch in unit test

            good_report = {
                "ok": True,
                "checks": [
                    {"id": "maa.runtime", "status": "ok"},
                    {"id": "native_agent.handlers", "status": "ok"},
                    {"id": "native_agent.tiny_ocr", "status": "ok"},
                ],
            }
            calls: list[list[str]] = []

            def fake_run(cmd, **kwargs):
                calls.append(list(cmd))
                return subprocess.CompletedProcess(
                    cmd, 0, stdout=json.dumps(good_report), stderr=""
                )

            with patch.object(verify_portable.subprocess, "run", side_effect=fake_run):
                metrics = verify_portable.run_isolated_smoke(dist, zero_python=True)

            self.assertEqual(metrics.get("ENGINE_DOCTOR"), "OK")
            self.assertEqual(len(calls), 1)
            self.assertTrue(calls[0][0].endswith("haa-engine.exe"))
            self.assertEqual(calls[0][1], "doctor")
            self.assertIn("--no-agent", calls[0])

            # Failing check status raises RuntimeError
            bad_report = {
                "ok": False,
                "checks": [
                    {"id": "maa.runtime", "status": "ok"},
                    {"id": "native_agent.handlers", "status": "ok"},
                    {"id": "native_agent.tiny_ocr", "status": "error"},
                ],
            }
            with patch.object(
                verify_portable.subprocess,
                "run",
                return_value=subprocess.CompletedProcess(
                    ["haa.exe"], 0, stdout=json.dumps(bad_report), stderr=""
                ),
            ):
                with self.assertRaises(RuntimeError) as ctx:
                    verify_portable.run_isolated_smoke(dist, zero_python=True)
            self.assertIn("native_agent.tiny_ocr", str(ctx.exception))

    def test_nsh_audit_gates_and_isolated_doctor_env_scrubbing(self):
        import os

        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_zero_python_bundle(dist)

            # Missing NSH files fail when include_nsh=True
            missing_nsh = verify_portable.audit_bundle_structure(
                dist, zero_python=True, include_nsh=True
            )
            self.assertTrue(
                any("HAA-nsh.exe" in e for e in missing_nsh["errors"]),
                missing_nsh["errors"],
            )

            # Complete NSH layout with MZ header passes
            (dist / "nsh").mkdir(parents=True)
            (dist / "HAA-nsh.exe").write_bytes(b"MZ-nsh-pe")
            (dist / "nsh" / "bundle.nshc").write_bytes(b"bc")
            (dist / "nsh" / "capabilities.json").write_text("{}", encoding="utf-8")
            (dist / "nsh" / "app.json").write_text("{}", encoding="utf-8")
            (dist / "filelist.txt").write_text(
                (dist / "filelist.txt").read_text(encoding="utf-8")
                + "\n".join(verify_portable.NSH_REQUIRED_FILES)
                + "\n",
                encoding="utf-8",
            )
            ok_nsh = verify_portable.audit_bundle_structure(
                dist, zero_python=True, include_nsh=True
            )
            self.assertEqual(ok_nsh["errors"], [])

            # Forbidden WebView2Loader.dll fails NSH gate
            (dist / "WebView2Loader.dll").write_bytes(b"bloat")
            bloat_nsh = verify_portable.audit_bundle_structure(
                dist, zero_python=True, include_nsh=True
            )
            self.assertTrue(
                any("WebView2Loader.dll" in e for e in bloat_nsh["errors"]),
                bloat_nsh["errors"],
            )
            (dist / "WebView2Loader.dll").unlink()

            # Non-MZ HAA-nsh.exe is rejected
            (dist / "HAA-nsh.exe").write_bytes(b"NOT_PE")
            bad_mz = verify_portable.audit_bundle_structure(
                dist, zero_python=True, include_nsh=True
            )
            self.assertTrue(
                any("MZ header" in e for e in bad_mz["errors"]), bad_mz["errors"]
            )

        with tempfile.TemporaryDirectory() as tmp:
            adb_dir = Path(tmp) / "adb_dir"
            py_dir = Path(tmp) / "py_dir"
            clean_dir = Path(tmp) / "clean_dir"
            for d in (adb_dir, py_dir, clean_dir):
                d.mkdir()
            (adb_dir / "adb.exe").write_bytes(b"adb")
            (py_dir / "python.exe").write_bytes(b"py")

            scrubbed = verify_portable._build_isolated_doctor_env(
                {
                    "PATH": f"{adb_dir}{os.pathsep}{clean_dir}{os.pathsep}{py_dir}",
                    "ANDROID_HOME": str(adb_dir),
                    "PYTHONPATH": str(py_dir),
                    "SYSTEMROOT": "C:\\Windows",
                }
            )
            self.assertNotIn("ANDROID_HOME", scrubbed)
            self.assertNotIn("PYTHONPATH", scrubbed)
            self.assertEqual(scrubbed["PATH"], str(clean_dir))


if __name__ == "__main__":
    unittest.main()
