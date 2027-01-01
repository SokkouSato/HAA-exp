"""Unit tests for the HAA32-multi OCR cutover and WebP avatar atlas staging.

Covers:
1. ``haa_build.copy_shared_maa_dlls`` skipping ``DirectML.dll``.
2. ``haa_build.stage_assets(ocr_profile="haa32-multi")`` staging det/rec/keys and pruning the
   four per-server OCR model directories.
3. ``haa_build.rewrite_staged_ocr_pipelines_to_haa_text`` rewriting task ``OCR`` nodes while
   preserving ``UtilsOCR`` / ``Utils*`` nodes, plus the no-op path when ``multi.bin`` is absent.
4. ``haa_build.build_webp_avatar_atlas`` emitting a RIFF/WEBP atlas plus manifest, pruning the
   loose ``image/character`` and ``image/ar`` trees, and keeping sibling image trees.
5. ``verify_portable.audit_bundle_structure(..., webp_atlas=True)`` gating atlas/manifest
   presence, residual loose avatar trees, and the always-rejected ``directml.dll``.

All fixtures are built inside ``tmp_path``; nothing is written into the repository.
"""

from __future__ import annotations

import importlib
import json
from pathlib import Path
import sys

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

haa_build = importlib.import_module("haa_build")
verify_portable = importlib.import_module("verify_portable")

PNG_1X1 = (
    b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x01\x00\x00\x00\x01\x08\x06"
    b"\x00\x00\x00\x1f\x15\xc4\x89\x00\x00\x00\nIDATx\x9cc\x00\x01\x00\x00\x05\x00"
    b"\x01\r\n-\xb4\x00\x00\x00\x00IEND\xaeB`\x82"
)


def _write(path: Path, data: bytes = b"ok") -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return path


def _write_json(path: Path, payload: object) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        json.dumps(payload, indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    return path


def _read_json(path: Path) -> object:
    return json.loads(path.read_text(encoding="utf-8"))


def _make_png(
    path: Path, *, size: tuple[int, int] = (16, 16), rgb=(40, 90, 160)
) -> Path:
    from PIL import Image

    path.parent.mkdir(parents=True, exist_ok=True)
    Image.new("RGBA", size, (*rgb, 255)).save(path, format="PNG")
    return path


def _pipeline_ocr_node() -> dict:
    return {
        "recognition": "OCR",
        "action": "Click",
        "next": ["NextTask"],
    }


def _utils_ocr_node() -> dict:
    return {
        "recognition": {
            "type": "OCR",
            "param": {"expected": ["start"], "roi": [0, 0, 10, 10]},
        },
        "action": "DoNothing",
    }


# ---------------------------------------------------------------------------
# 1. copy_shared_maa_dlls
# ---------------------------------------------------------------------------


def test_copy_shared_maa_dlls_excludes_directml(tmp_path: Path) -> None:
    src = tmp_path / "maa" / "bin"
    dist = tmp_path / "dist"
    dist.mkdir()
    _write(src / "DirectML.dll")
    _write(src / "MaaFramework.dll")
    _write(src / "webgpu_dawn_maa.dll")
    _write(src / "README.txt")

    assert "directml.dll" in haa_build.EXCLUDED_MAA_DLLS

    copied = haa_build.copy_shared_maa_dlls(src, dist)

    assert not (dist / "DirectML.dll").exists()
    assert not any(name.lower() == "directml.dll" for name in copied)
    assert (dist / "MaaFramework.dll").is_file()
    assert (dist / "webgpu_dawn_maa.dll").is_file()
    assert sorted(copied) == ["MaaFramework.dll", "webgpu_dawn_maa.dll"]


def test_copy_shared_maa_dlls_zero_python_drops_agent_dlls(tmp_path: Path) -> None:
    src = tmp_path / "maa" / "bin"
    dist = tmp_path / "dist"
    dist.mkdir()
    _write(src / "DirectML.dll")
    _write(src / "MaaFramework.dll")
    _write(src / "MaaAgentClient.dll")
    _write(src / "MaaAgentServer.dll")

    copied = haa_build.copy_shared_maa_dlls(src, dist, zero_python=True)

    assert copied == ["MaaFramework.dll"]
    assert not (dist / "DirectML.dll").exists()
    assert not (dist / "MaaAgentClient.dll").exists()


# ---------------------------------------------------------------------------
# 2. stage_assets(ocr_profile="haa32-multi")
# ---------------------------------------------------------------------------


def _build_haa32_repo_assets(repo_assets: Path) -> dict[str, bytes]:
    """Builds a minimal repo-side assets tree containing one fake det.onnx payload."""
    det_src = repo_assets.joinpath(*haa_build.HAA32_OCR_DET_REL)
    det_payload = b"fake-ppocr-zh_tw-det-onnx"
    _write(det_src, det_payload)

    # Per-server legacy OCR dirs that must be pruned by the haa32-multi profile.
    for rel_dst, _ in haa_build.OCR_MODEL_MAP:
        _write(repo_assets / rel_dst / "det.onnx", b"stale-det")
        _write(repo_assets / rel_dst / "rec.onnx", b"stale-rec")
        _write(repo_assets / rel_dst / "keys.txt", b"stale-keys")

    _write(repo_assets / "interface.json", b"{}")
    _write(repo_assets / "icon.png", PNG_1X1)
    _write_json(repo_assets / "index" / "ar.json", {})
    _write_json(repo_assets / "index" / "characters.json", {})
    (repo_assets / "resource" / "base" / "pipeline").mkdir(parents=True, exist_ok=True)
    return {"det": det_payload}


def test_stage_assets_haa32_multi_stages_three_ocr_files_and_prunes_per_server(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    repo_assets = tmp_path / "assets"
    dist_assets = tmp_path / "dist_assets"
    payloads = _build_haa32_repo_assets(repo_assets)

    tiny_rec = _write(tmp_path / "v6" / "tiny_rec.onnx", b"fake-tiny-rec-onnx")
    tiny_ocr_src = tmp_path / "ocr_tiny_src"
    _write(tiny_ocr_src / "keys_v6_tiny.txt", b"fake-keys-v6-tiny")
    monkeypatch.setattr(haa_build, "TINY_OCR_SRC_DIR", tiny_ocr_src)
    monkeypatch.delenv("HAA_V6_TINY_ONNX", raising=False)
    monkeypatch.delenv("HAA_V6_OCR_DIR", raising=False)
    assert "haa32-multi" in haa_build.OCR_PROFILES

    haa_build.stage_assets(
        repo_assets,
        dist_assets,
        ocr_profile="haa32-multi",
        tiny_rec_onnx=tiny_rec,
    )

    ocr_dst = dist_assets / "resource" / "base" / "model" / "ocr"
    assert (ocr_dst / "det.onnx").read_bytes() == payloads["det"]
    assert (ocr_dst / "rec.onnx").read_bytes() == b"fake-tiny-rec-onnx"
    assert (ocr_dst / "keys.txt").read_bytes() == b"fake-keys-v6-tiny"
    assert sorted(p.name for p in ocr_dst.iterdir()) == [
        "det.onnx",
        "keys.txt",
        "rec.onnx",
    ]

    for rel_dst, _ in haa_build.OCR_MODEL_MAP:
        if rel_dst == "resource/base/model/ocr":
            continue
        assert not (dist_assets / rel_dst).exists(), rel_dst


def test_stage_assets_haa32_multi_keeps_tiny_rec_from_v6_ocr_dir(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    repo_assets = tmp_path / "assets"
    dist_assets = tmp_path / "dist_assets"
    _build_haa32_repo_assets(repo_assets)

    v6_ocr_dir = tmp_path / "v6" / "small"
    _write(v6_ocr_dir / haa_build.HAA32_OCR_TINY_REC_FILENAME, b"v6-dir-tiny-rec")
    tiny_ocr_src = tmp_path / "ocr_tiny_src"
    _write(tiny_ocr_src / "keys_v6_tiny.txt", b"keys-in-v6-dir")
    monkeypatch.setattr(haa_build, "TINY_OCR_SRC_DIR", tiny_ocr_src)
    monkeypatch.delenv("HAA_V6_TINY_ONNX", raising=False)
    monkeypatch.delenv("HAA_V6_OCR_DIR", raising=False)

    haa_build.stage_assets(
        repo_assets,
        dist_assets,
        ocr_profile="haa32-multi",
        v6_ocr_dir=v6_ocr_dir,
    )

    ocr_dst = dist_assets / "resource" / "base" / "model" / "ocr"
    assert (ocr_dst / "rec.onnx").read_bytes() == b"v6-dir-tiny-rec"
    assert (ocr_dst / "keys.txt").read_bytes() == b"keys-in-v6-dir"


def test_stage_assets_haa32_multi_requires_detector_and_keys(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    repo_assets = tmp_path / "assets"
    dist_assets = tmp_path / "dist_assets"
    _build_haa32_repo_assets(repo_assets)
    tiny_rec = _write(tmp_path / "v6" / "tiny_rec.onnx", b"fake-tiny-rec-onnx")
    tiny_ocr_src = tmp_path / "ocr_tiny_src"
    _write(tiny_ocr_src / "keys_v6_tiny.txt", b"fake-keys")
    monkeypatch.setattr(haa_build, "TINY_OCR_SRC_DIR", tiny_ocr_src)
    monkeypatch.delenv("HAA_V6_TINY_ONNX", raising=False)
    monkeypatch.delenv("HAA_V6_OCR_DIR", raising=False)

    repo_assets.joinpath(*haa_build.HAA32_OCR_DET_REL).unlink()
    with pytest.raises(FileNotFoundError, match="det.onnx"):
        haa_build.stage_assets(
            repo_assets, dist_assets, ocr_profile="haa32-multi", tiny_rec_onnx=tiny_rec
        )

    _write(repo_assets.joinpath(*haa_build.HAA32_OCR_DET_REL), b"det-again")
    (tiny_ocr_src / "keys_v6_tiny.txt").unlink()
    with pytest.raises(FileNotFoundError, match="keys_v6_tiny.txt"):
        haa_build.stage_assets(
            repo_assets, dist_assets, ocr_profile="haa32-multi", tiny_rec_onnx=tiny_rec
        )


# ---------------------------------------------------------------------------
# 3. rewrite_staged_ocr_pipelines_to_haa_text
# ---------------------------------------------------------------------------


def _build_pipeline_fixture(dist_assets: Path, *, with_multi_bin: bool = True) -> dict:
    ocr_tiny = dist_assets / Path(*haa_build.TINY_OCR_REL_DST.split("/"))
    _write(ocr_tiny / "haa_text.dll", b"MZ-haa-text")
    if with_multi_bin:
        _write(ocr_tiny / "multi.bin", b"haa32-multi-weights")

    pipeline_dir = dist_assets / "resource" / "base" / "pipeline"
    task_payload = {
        "GoHome": _pipeline_ocr_node(),
        "UtilsOCR": _utils_ocr_node(),
        "WaitFight": {"recognition": "TemplateMatch", "action": "Click"},
    }
    _write_json(pipeline_dir / "x.json", task_payload)
    utils_payload = {
        "UtilsOCR": _utils_ocr_node(),
        "UtilsClick": {"action": "Click"},
    }
    _write_json(pipeline_dir / "Utils.json", utils_payload)

    # Not a pipeline directory: must never be touched by the rewrite pass.
    other_payload = {"SomeTask": _pipeline_ocr_node()}
    _write_json(dist_assets / "resource" / "base" / "tasks" / "y.json", other_payload)
    return {
        "x": task_payload,
        "utils": utils_payload,
        "other": other_payload,
    }


def test_rewrite_staged_ocr_pipelines_rewrites_tasks_and_keeps_utils_ocr(
    tmp_path: Path,
) -> None:
    dist_assets = tmp_path / "dist_assets"
    originals = _build_pipeline_fixture(dist_assets)

    stats = haa_build.rewrite_staged_ocr_pipelines_to_haa_text(dist_assets)

    pipeline_dir = dist_assets / "resource" / "base" / "pipeline"
    rewritten = _read_json(pipeline_dir / "x.json")
    assert rewritten["GoHome"]["recognition"] == {
        "type": "Custom",
        "param": {
            "custom_recognition": "HaaTextOcr",
            "custom_recognition_param": {"detect": True, "fallback": True},
        },
    }
    # Task-node helpers must survive untouched, including their own OCR recognition.
    assert rewritten["UtilsOCR"] == originals["x"]["UtilsOCR"]
    assert rewritten["WaitFight"] == originals["x"]["WaitFight"]

    utils_after = _read_json(pipeline_dir / "Utils.json")
    assert utils_after == originals["utils"]
    assert utils_after["UtilsOCR"]["recognition"] == {
        "type": "OCR",
        "param": {"expected": ["start"], "roi": [0, 0, 10, 10]},
    }

    # Only x.json carries a rewritable task node; Utils.json has none.
    assert stats == {"files": 1, "nodes": 1}

    untouched = _read_json(dist_assets / "resource" / "base" / "tasks" / "y.json")
    assert untouched == originals["other"]


def test_rewrite_staged_ocr_pipelines_preserves_ocr_param_fields(
    tmp_path: Path,
) -> None:
    dist_assets = tmp_path / "dist_assets"
    _build_pipeline_fixture(dist_assets)
    pipeline_dir = dist_assets / "resource" / "base" / "pipeline"
    payload = {
        "TypedOcr": {
            "recognition": {
                "type": "OCR",
                "param": {"expected": ["rank"], "threshold": 0.8, "roi": [1, 2, 3, 4]},
            }
        },
        "BareOcr": {"recognition": "OCR"},
        "UtilsOCR": _utils_ocr_node(),
        "Plain": {"recognition": "TemplateMatch"},
    }
    _write_json(pipeline_dir / "typed.json", payload)

    stats = haa_build.rewrite_staged_ocr_pipelines_to_haa_text(dist_assets)

    rewritten = _read_json(pipeline_dir / "typed.json")
    assert rewritten["TypedOcr"]["recognition"] == {
        "type": "Custom",
        "param": {
            "custom_recognition": "HaaTextOcr",
            "custom_recognition_param": {
                "detect": True,
                "fallback": True,
                "expected": ["rank"],
                "threshold": 0.8,
            },
            "roi": [1, 2, 3, 4],
        },
    }
    assert rewritten["BareOcr"]["recognition"]["param"]["custom_recognition_param"] == {
        "detect": True,
        "fallback": True,
    }
    assert rewritten["UtilsOCR"] == payload["UtilsOCR"]
    assert rewritten["Plain"] == payload["Plain"]
    assert stats == {"files": 2, "nodes": 3}


def test_rewrite_staged_ocr_pipelines_is_noop_without_multi_bin(tmp_path: Path) -> None:
    dist_assets = tmp_path / "dist_assets"
    originals = _build_pipeline_fixture(dist_assets, with_multi_bin=False)
    pipeline_dir = dist_assets / "resource" / "base" / "pipeline"
    before_bytes = (pipeline_dir / "x.json").read_bytes()

    stats = haa_build.rewrite_staged_ocr_pipelines_to_haa_text(dist_assets)

    assert stats == {"files": 0, "nodes": 0}
    assert (pipeline_dir / "x.json").read_bytes() == before_bytes
    assert _read_json(pipeline_dir / "x.json") == originals["x"]
    assert _read_json(pipeline_dir / "Utils.json") == originals["utils"]


def test_rewrite_staged_ocr_pipelines_is_noop_without_haa_text_dll(
    tmp_path: Path,
) -> None:
    dist_assets = tmp_path / "dist_assets"
    originals = _build_pipeline_fixture(dist_assets)
    (
        dist_assets / Path(*haa_build.TINY_OCR_REL_DST.split("/")) / "haa_text.dll"
    ).unlink()

    stats = haa_build.rewrite_staged_ocr_pipelines_to_haa_text(dist_assets)

    assert stats == {"files": 0, "nodes": 0}
    pipeline_dir = dist_assets / "resource" / "base" / "pipeline"
    assert _read_json(pipeline_dir / "x.json") == originals["x"]


# ---------------------------------------------------------------------------
# 4. build_webp_avatar_atlas
# ---------------------------------------------------------------------------


def _build_atlas_fixture(dist_assets: Path) -> dict:
    image_root = dist_assets / "resource" / "base" / "image"
    _make_png(image_root / "character" / "aegipan" / "01" / "default" / "icon.png")
    _make_png(
        image_root / "character" / "aegir" / "01" / "default" / "icon.png",
        rgb=(200, 60, 60),
    )
    _make_png(image_root / "ar" / "ar_sample.png", rgb=(60, 200, 90))
    # Sibling trees that must survive the prune.
    _make_png(image_root / "fight" / "element" / "element_god.png")
    _make_png(image_root / "homepage" / "banner.png")
    _make_png(image_root / "map" / "world.png")

    index_dir = dist_assets / "index"
    _write_json(
        index_dir / "characters.json",
        {
            "aegipan": {"01": {"rarity": 3, "path": "character/aegipan/01"}},
            "aegir": {"01": {"rarity": 4, "path": "character/aegir/01"}},
        },
    )
    _write_json(
        index_dir / "ar.json",
        {"ar_sample": {"rarity": 4, "path": "ar/ar_sample.png"}},
    )
    return {"image_root": image_root, "index_dir": index_dir}


def test_build_webp_avatar_atlas_writes_webp_and_prunes_loose_avatars(
    tmp_path: Path,
) -> None:
    dist_assets = tmp_path / "dist_assets"
    fixture = _build_atlas_fixture(dist_assets)
    image_root = fixture["image_root"]
    index_dir = fixture["index_dir"]

    stats = haa_build.build_webp_avatar_atlas(dist_assets)

    atlas = index_dir / haa_build.WEBP_ATLAS_FILENAME
    assert atlas.is_file()
    header = atlas.read_bytes()[:12]
    assert header[:4] == b"RIFF"
    assert header[8:12] == b"WEBP"
    atlas_png = index_dir / haa_build.WEBP_ATLAS_PNG_FILENAME
    assert atlas_png.is_file()
    assert atlas_png.read_bytes()[:8] == b"\x89PNG\r\n\x1a\n"

    manifest = _read_json(index_dir / haa_build.WEBP_ATLAS_MANIFEST_FILENAME)
    assert manifest["schema_version"] == haa_build.WEBP_ATLAS_SCHEMA_VERSION
    assert manifest["tile_count"] == 3
    assert manifest["cols"] == haa_build.WEBP_ATLAS_COLS
    assert manifest["tile_w"] == haa_build.WEBP_ATLAS_TILE_SIZE
    assert manifest["tile_h"] == haa_build.WEBP_ATLAS_TILE_SIZE
    assert manifest["atlas"] == haa_build.WEBP_ATLAS_FILENAME
    assert manifest["atlas_png"] == haa_build.WEBP_ATLAS_PNG_FILENAME
    assert set(manifest["characters"]) == {"aegipan:01", "aegir:01"}
    assert set(manifest["ar"]) == {"ar_sample"}
    assert manifest["characters"]["aegipan:01"] != manifest["characters"]["aegir:01"]
    assert manifest["ar"]["ar_sample"][1] == 0
    assert set(manifest["paths"]) == {
        "character/aegipan/01/default/icon.png",
        "character/aegir/01/default/icon.png",
        "ar/ar_sample.png",
    }

    assert stats["tile_count"] == 3
    assert stats["columns"] == haa_build.WEBP_ATLAS_COLS
    assert stats["rows"] == 1
    assert stats["atlas_bytes"] == atlas.stat().st_size
    assert stats["atlas_png_bytes"] == atlas_png.stat().st_size
    assert stats["removed_files"] == 3

    assert not (image_root / "character").exists()
    assert not (image_root / "ar").exists()
    assert (image_root / "fight" / "element" / "element_god.png").is_file()
    assert (image_root / "homepage" / "banner.png").is_file()
    assert (image_root / "map" / "world.png").is_file()

    # Catalog icons are rebuilt after the prune, so avatar entries resolve to "".
    catalog = _read_json(index_dir / haa_build.CATALOG_ICON_INDEX_FILENAME)
    assert catalog["characters"]["aegipan:01"] == ""
    assert catalog["ar"]["ar_sample"] == ""


def test_build_webp_avatar_atlas_rows_for_many_tiles(tmp_path: Path) -> None:
    dist_assets = tmp_path / "dist_assets"
    index_dir = dist_assets / "index"
    image_root = dist_assets / "resource" / "base" / "image"
    characters: dict[str, dict] = {}
    for idx in range(1, 6):
        key = f"char{idx}"
        _make_png(image_root / "character" / key / "01" / "default" / "icon.png")
        characters[key] = {"01": {"rarity": 3, "path": f"character/{key}/01"}}
    _write_json(index_dir / "characters.json", characters)
    _write_json(index_dir / "ar.json", {"ar_only": {"path": "ar/ar_only.png"}})
    _make_png(image_root / "ar" / "ar_only.png")

    stats = haa_build.build_webp_avatar_atlas(dist_assets, tile_size=8, cols=2)

    manifest = _read_json(index_dir / haa_build.WEBP_ATLAS_MANIFEST_FILENAME)
    assert stats["tile_count"] == 6
    assert stats["columns"] == 2
    assert stats["rows"] == 3
    assert manifest["width"] == 16
    assert manifest["height"] == 24
    assert manifest["tile_count"] == 6
    assert len(manifest["paths"]) == 6


def test_build_webp_avatar_atlas_requires_staged_icons(tmp_path: Path) -> None:
    dist_assets = tmp_path / "dist_assets"
    (dist_assets / "index").mkdir(parents=True)
    (dist_assets / "resource" / "base" / "image").mkdir(parents=True)

    with pytest.raises(FileNotFoundError, match="No staged character/AR icons"):
        haa_build.build_webp_avatar_atlas(dist_assets)


# ---------------------------------------------------------------------------
# 5. verify_portable.audit_bundle_structure(..., webp_atlas=True)
# ---------------------------------------------------------------------------


def _seed_zero_python_bundle(root: Path) -> list[str]:
    files = [
        "HAA.exe",
        "haa-engine.exe",
        "MaaFramework.dll",
        "MaaAdbControlUnit.dll",
        "webgpu_dawn_maa.dll",
        "assets/interface.json",
        "assets/icon.png",
        "assets/resource/base/model/ocr/det.onnx",
        "assets/model/ocr_tiny/haa_text.dll",
        "assets/model/ocr_tiny/multi.bin",
        "updater/HAA.Updater.exe",
        "assets/resource/base/image/fight/element/element_god.png",
    ]
    for rel in files:
        _write(root / rel)
    manifest = {
        "schema_version": 1,
        "atlas_png": "avatars_atlas.png",
        "tile_count": 2,
        "characters": {"aegipan:01": [0, 0]},
        "ar": {"ar_sample": [1, 0]},
    }
    _write_json(root / "assets" / "index" / "avatars_atlas.json", manifest)
    return files


def _write_filelist(root: Path, extra: list[str]) -> None:
    listed = sorted(
        {
            p.relative_to(root).as_posix()
            for p in root.rglob("*")
            if p.is_file() and p.name != "filelist.txt"
        }
        | set(extra)
    )
    (root / "filelist.txt").write_text(
        "\n".join(listed) + "\n", encoding="utf-8", newline="\n"
    )


def test_audit_bundle_structure_webp_atlas_gate(tmp_path: Path) -> None:
    dist = tmp_path / "dist" / "HAA"
    _seed_zero_python_bundle(dist)
    # Real WebP bytes let the RIFF/WEBP header check pass.
    from PIL import Image

    atlas = dist / "assets" / "index" / "avatars_atlas.webp"
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(atlas, format="WEBP")
    atlas_png = dist / "assets" / "index" / "avatars_atlas.png"
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(atlas_png, format="PNG")
    (dist / "filelist.txt").write_text("", encoding="utf-8")

    # Case 1: declared atlas but the .webp file is missing.
    atlas.unlink()
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert audit["errors"], audit
    assert any("Missing or empty WebP sprite atlas" in e for e in audit["errors"])

    # Case 2: atlas present, manifest absent.
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(atlas, format="WEBP")
    (dist / "assets" / "index" / "avatars_atlas.json").unlink()
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert any("Missing WebP atlas manifest" in e for e in audit["errors"]), audit

    # Case 3: manifest present but not a RIFF/WEBP payload.
    _write_json(
        dist / "assets" / "index" / "avatars_atlas.json",
        {
            "schema_version": 1,
            "tile_count": 2,
            "characters": {"aegipan:01": [0, 0]},
            "ar": {"ar_sample": [1, 0]},
        },
    )
    atlas.write_bytes(b"not-a-webp-payload")
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert any("not a valid RIFF/WEBP file" in e for e in audit["errors"]), audit

    # Case 4: residual loose avatar tree.
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(atlas, format="WEBP")
    _write(
        dist / "assets" / "resource" / "base" / "image" / "ar" / "ar_sample.png",
        PNG_1X1,
    )
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert any(
        "Loose avatar tree must be pruned" in e and "image/ar/" in e
        for e in audit["errors"]
    ), audit

    # Case 5: everything pruned and manifest valid -> only the empty filelist is fine.
    (dist / "assets" / "resource" / "base" / "image" / "ar").rename(
        tmp_path / "ar_stash"
    )
    _write_json(
        dist / "assets" / "index" / "avatars_atlas.json",
        {
            "schema_version": 1,
            "atlas_png": haa_build.WEBP_ATLAS_PNG_FILENAME,
            "tile_count": 2,
            "characters": {"aegipan:01": [0, 0]},
            "ar": {"ar_sample": [1, 0]},
        },
    )
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert audit["errors"] == [], audit
    assert audit["file_count"] > 0

    # Case 6: PNG twin missing -> gate error for WPF icon consumers.
    atlas_png.unlink()
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert any("Missing or empty PNG atlas twin" in e for e in audit["errors"]), audit

    # Case 7: manifest atlas_png mismatch -> gate error.
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(atlas_png, format="PNG")
    _write_json(
        dist / "assets" / "index" / "avatars_atlas.json",
        {
            "schema_version": 1,
            "atlas_png": "twin.png",
            "tile_count": 2,
            "characters": {"aegipan:01": [0, 0]},
            "ar": {"ar_sample": [1, 0]},
        },
    )
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert any("atlas_png must name the WPF PNG twin" in e for e in audit["errors"]), (
        audit
    )


def test_audit_bundle_structure_webp_atlas_manifest_validation(tmp_path: Path) -> None:
    dist = tmp_path / "dist" / "HAA"
    _seed_zero_python_bundle(dist)
    from PIL import Image

    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(
        dist / "assets" / "index" / "avatars_atlas.webp", format="WEBP"
    )
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(
        dist / "assets" / "index" / "avatars_atlas.png", format="PNG"
    )
    (dist / "filelist.txt").write_text("", encoding="utf-8")

    manifest_path = dist / "assets" / "index" / "avatars_atlas.json"
    _write_json(
        manifest_path,
        {"schema_version": 2, "tile_count": 0, "characters": {}, "ar": {}},
    )
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    messages = " | ".join(audit["errors"])
    assert "schema_version must be 1" in messages
    assert "tile_count must be a positive integer" in messages
    assert "characters map must not be empty" in messages
    assert "ar map must not be empty" in messages

    manifest_path.write_text("{not json", encoding="utf-8")
    audit = verify_portable.audit_bundle_structure(
        dist, None, zero_python=True, webp_atlas=True
    )
    assert any("Invalid WebP atlas manifest JSON" in e for e in audit["errors"]), audit


def test_audit_bundle_structure_webp_atlas_autodetected_from_staged_atlas(
    tmp_path: Path,
) -> None:
    dist = tmp_path / "dist" / "HAA"
    _seed_zero_python_bundle(dist)
    from PIL import Image

    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(
        dist / "assets" / "index" / "avatars_atlas.webp", format="WEBP"
    )
    Image.new("RGBA", (64, 64), (10, 20, 30, 255)).save(
        dist / "assets" / "index" / "avatars_atlas.png", format="PNG"
    )
    (dist / "filelist.txt").write_text("", encoding="utf-8")

    # webp_atlas=False, but a staged atlas still activates the atlas gate.
    audit = verify_portable.audit_bundle_structure(dist, None, zero_python=True)
    assert audit["errors"] == [], audit

    _write(dist / "assets" / "resource" / "image" / "character" / "x.png", PNG_1X1)
    audit = verify_portable.audit_bundle_structure(dist, None, zero_python=True)
    assert any("assets/resource/image/character/" in e for e in audit["errors"]), audit


def test_audit_bundle_structure_rejects_directml_dll(tmp_path: Path) -> None:
    dist = tmp_path / "dist" / "HAA"
    _seed_zero_python_bundle(dist)
    _write(dist / "directml.dll")
    (dist / "filelist.txt").write_text("", encoding="utf-8")

    for webp_atlas in (False, True):
        audit = verify_portable.audit_bundle_structure(
            dist, None, zero_python=True, webp_atlas=webp_atlas
        )
        assert any(
            "Unused DirectML runtime must not be bundled" in e for e in audit["errors"]
        ), audit

    (dist / "directml.dll").unlink()
    audit = verify_portable.audit_bundle_structure(dist, None, zero_python=True)
    assert not any("DirectML" in e for e in audit["errors"]), audit


def test_stage_tiny_ocr_require_multi_fails_closed_on_legacy_only(
    tmp_path: Path,
) -> None:
    """``--ocr-profile haa32-multi`` must never silently fall back to the legacy 3-file set."""
    build_dir = tmp_path / "build"
    _write(build_dir / "haa_ocr_tiny.dll")
    _write(build_dir / "rec_v6_tiny.f16.bin")
    _write(build_dir / "keys_v6_tiny.txt")
    dist_assets = tmp_path / "assets"

    with pytest.raises(FileNotFoundError) as excinfo:
        haa_build.stage_tiny_ocr(
            dist_assets, tiny_ocr_dir=build_dir, required=True, require_multi=True
        )
    assert "haa32-multi requires the post-trained 2-file HAA32-multi bundle" in str(
        excinfo.value
    )
    assert not (dist_assets / "model" / "ocr_tiny").exists()

    staged = haa_build.stage_tiny_ocr(
        dist_assets, tiny_ocr_dir=build_dir, required=True
    )
    assert staged == [
        "model/ocr_tiny/haa_ocr_tiny.dll",
        "model/ocr_tiny/rec_v6_tiny.f16.bin",
        "model/ocr_tiny/keys_v6_tiny.txt",
    ]


def test_stage_tiny_ocr_require_multi_accepts_haa32_multi(tmp_path: Path) -> None:
    build_dir = tmp_path / "build"
    _write(build_dir / "haa_text.dll")
    _write(build_dir / "multi.bin")
    _write(build_dir / "haa_ocr_tiny.dll")
    _write(build_dir / "rec_v6_tiny.f16.bin")
    _write(build_dir / "keys_v6_tiny.txt")
    dist_assets = tmp_path / "assets"

    staged = haa_build.stage_tiny_ocr(
        dist_assets, tiny_ocr_dir=build_dir, required=True, require_multi=True
    )
    assert staged == ["model/ocr_tiny/haa_text.dll", "model/ocr_tiny/multi.bin"]
