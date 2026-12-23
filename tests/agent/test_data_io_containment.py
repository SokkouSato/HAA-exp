import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch


REPO_ROOT = Path(__file__).resolve().parents[2]
DATA_IO_PATH = REPO_ROOT / "src" / "agent" / "utils" / "data_io.py"


def _load_data_io_module():
    stub_proj_path = SimpleNamespace(
        CONFIG_FILE="",
        STATE_FILE="",
        CHAR_FILE="",
        CHAR_LOWSTAR_FILE="",
        AR_FILE="",
        UI_FILE="",
        DATA_DIR=Path(tempfile.gettempdir()) / "haa_nonexistent_data_dir",
        PROJECT_ROOT=Path(tempfile.gettempdir()) / "haa_nonexistent_project_root",
    )
    stub_logger = Mock()
    stub_utils = SimpleNamespace(proj_path=stub_proj_path, logger=stub_logger)

    spec = importlib.util.spec_from_file_location("test_isolated_data_io", DATA_IO_PATH)
    module = importlib.util.module_from_spec(spec)
    previous_utils = sys.modules.get("utils")
    sys.modules["utils"] = stub_utils
    try:
        spec.loader.exec_module(module)
    finally:
        if previous_utils is None:
            sys.modules.pop("utils", None)
        else:
            sys.modules["utils"] = previous_utils
    return module


class FindTargetFilesContainmentTests(unittest.TestCase):
    def setUp(self):
        self.data_io = _load_data_io_module()
        self.data_io._JSON_CACHE.clear()
        self._tmp = tempfile.TemporaryDirectory()
        self.base = Path(self._tmp.name)
        self.allowed_dir = self.base / "allowed"
        self.nested_dir = self.allowed_dir / "nested"
        self.nested_dir.mkdir(parents=True)

        self.outside_combat = self.base / "outside_combat.json"
        self.outside_combat.write_text(
            json.dumps({"canary": "CANARY_OUTSIDE_DATAIO_READ"}), encoding="utf-8"
        )

        self.outside_dir = self.base / "outside_dir"
        self.outside_dir.mkdir()
        (self.outside_dir / "secret.json").write_text(
            json.dumps({"canary": "CANARY_OUTSIDE_DIR_READ"}), encoding="utf-8"
        )

        (self.allowed_dir / "flat.json").write_text(
            json.dumps({"preset": "flat"}), encoding="utf-8"
        )
        (self.nested_dir / "deep.json").write_text(
            json.dumps({"preset": "deep"}), encoding="utf-8"
        )

        # Isolate global fallback roots so tests only inspect self.allowed_dir
        self._proj_patcher = patch.object(
            self.data_io,
            "proj_path",
            SimpleNamespace(DATA_DIR=None, PROJECT_ROOT=None),
        )
        self._proj_patcher.start()

    def tearDown(self):
        self._proj_patcher.stop()
        self.data_io._JSON_CACHE.clear()
        self._tmp.cleanup()

    def test_valid_relative_and_nested_paths_succeed(self):
        io_utils = self.data_io.IOUtils
        self.assertEqual(
            {"preset": "flat"},
            io_utils.find_target_files(self.allowed_dir, "flat.json"),
        )
        self.assertEqual(
            {"preset": "deep"},
            io_utils.find_target_files(self.allowed_dir, "nested/deep.json"),
        )
        # rglob fallback by filename inside allowed_dir
        self.assertEqual(
            {"preset": "deep"},
            io_utils.find_target_files(self.allowed_dir, "deep.json"),
        )

    def test_rejects_relative_traversal_paths(self):
        io_utils = self.data_io.IOUtils
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, "../outside_combat.json")
        )
        self.assertIsNone(
            io_utils.find_target_files(
                self.allowed_dir, "nested/../../outside_combat.json"
            )
        )
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, r"..\outside_combat.json")
        )

    def test_rejects_absolute_and_rooted_paths(self):
        io_utils = self.data_io.IOUtils
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, str(self.outside_combat))
        )
        self.assertIsNone(
            io_utils.find_target_files(
                self.allowed_dir, "/abs/path/outside_combat.json"
            )
        )
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, r"C:\outside_combat.json")
        )
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, "C:outside_combat.json")
        )

    def test_rejects_symlink_escapes_and_allows_internal_symlinks(self):
        io_utils = self.data_io.IOUtils
        direct_escape_link = self.allowed_dir / "escape_link.json"
        nested_escape_link = self.nested_dir / "rglob_escape.json"
        dir_escape_link = self.allowed_dir / "link_outside_dir"
        internal_link = self.allowed_dir / "internal_link.json"
        broken_link = self.allowed_dir / "broken_link.json"

        try:
            os.symlink(self.outside_combat, direct_escape_link)
            os.symlink(self.outside_combat, nested_escape_link)
            os.symlink(self.outside_dir, dir_escape_link, target_is_directory=True)
            os.symlink(self.allowed_dir / "flat.json", internal_link)
            os.symlink(self.allowed_dir / "does_not_exist.json", broken_link)
        except (OSError, NotImplementedError) as exc:
            self.skipTest(f"Symlinks not supported in this environment: {exc}")

        # Direct symlink to file outside allowed_dir must be rejected
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, "escape_link.json")
        )
        # Symlink found via rglob pointing outside allowed_dir must be rejected
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, "rglob_escape.json")
        )
        # File accessed through symlinked directory pointing outside allowed_dir must be rejected
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, "link_outside_dir/secret.json")
        )
        # Broken symlink must return None without raising
        self.assertIsNone(
            io_utils.find_target_files(self.allowed_dir, "broken_link.json")
        )
        # Symlink pointing inside allowed_dir remains valid
        self.assertEqual(
            {"preset": "flat"},
            io_utils.find_target_files(self.allowed_dir, "internal_link.json"),
        )


if __name__ == "__main__":
    unittest.main()
