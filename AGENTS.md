# HAA-exp Developer & Agent Verification Guide

This file is the single source of truth for local CI parity in `SokkouSato/HAA-exp`. Run these commands on Windows PowerShell (`pwsh`) to match `.github/workflows/ci.yml` and `.github/workflows/exp-release.yml` before pushing changes.

## 1. Environment Setup (`.venv` & `pre-commit`)

Prerequisites:
- **.NET 10 SDK** (`10.0.x`, matching `global.json`)
- **Python 3.12**
- **MinGW-w64 / MSYS2 `g++`** (only required when compiling native Tiny OCR locally)

Create `.venv`, install runtime and CI/dev dependencies, and install local commit hooks:

```powershell
python -m venv .venv
& .\.venv\Scripts\python.exe -m pip install --upgrade pip
& .\.venv\Scripts\python.exe -m pip install -r src/agent/requirements.txt -r requirements-ci.txt

# Verify MaaFramework native binaries are installed
Test-Path .venv\Lib\site-packages\maa\bin\MaaFramework.dll

# Install commit-stage pre-commit hooks (fast, Python-only)
& .\.venv\Scripts\pre-commit.exe install
```

Optional: run all pre-commit hooks across the repository:

```powershell
& .\.venv\Scripts\pre-commit.exe run --all-files
```

If running `tests/Haa.Updater.Tests` or `tools/haa_build.py`, link the installed .NET 10 SDK into `.tools/dotnet`:

```powershell
$dotnetDir = if ($env:DOTNET_ROOT -and (Test-Path (Join-Path $env:DOTNET_ROOT 'dotnet.exe'))) {
  $env:DOTNET_ROOT
} else {
  Split-Path -Parent (Get-Command dotnet -ErrorAction Stop).Source
}
New-Item -ItemType Directory -Path .tools -Force | Out-Null
if (Test-Path .tools\dotnet) { Remove-Item .tools\dotnet -Recurse -Force }
New-Item -ItemType Junction -Path .tools\dotnet -Target $dotnetDir | Out-Null
```

## 2. Static Architecture & Workflow Gates

Run both strict stdlib gates (also enforced automatically on `git commit` via `.pre-commit-config.yaml`):

```powershell
& .\.venv\Scripts\python.exe -X utf8 tools/check_fr_dp_matrix.py `
  docs/architecture/fr_dp_matrix.json `
  --base docs/architecture/fr_dp_baseline.json `
  --baseline-lock docs/architecture/fr_dp_baseline.sha256

& .\.venv\Scripts\python.exe -X utf8 tools/check_workflow_coverage.py
```

## 3. Python Lint & Format Parity (Ruff)

```powershell
& .\.venv\Scripts\python.exe -m ruff check src/agent tools tests src/native
& .\.venv\Scripts\python.exe -m ruff format --check src/agent tools tests src/native
```

## 4. Python Test Suites

### Tools Tests (`tests/tools`)

```powershell
$env:PYTHONPATH = (Resolve-Path tools).Path
& .\.venv\Scripts\python.exe -m pytest -n auto --dist worksteal -v tests/tools
```

> **Note:** Setting `HAA_V6_OCR_DIR` to a populated PP-OCRv6 Small model directory (see Section 5) enables `test_real_repo_assets_end_to_end_and_zero_residue` in `tests/tools/test_exp_lean_pack.py` and real v6 OCR tests in `tests/tools/test_ocr_unify_exp.py`.

### Agent Tests (`tests/agent` — Isolated Per File)

MaaFramework registers process-wide global singletons, so every `test_*.py` file under `tests/agent` MUST be executed in its own Python process (matching `.github/workflows/ci.yml`, using bounded worker parallelism in `pwsh`):

```powershell
$env:PYTHONPATH = (Resolve-Path tests/agent).Path
$testFiles = Get-ChildItem -Path tests/agent -Filter 'test_*.py' -File | Sort-Object Name
$pythonExe = (Resolve-Path -LiteralPath .venv\Scripts\python.exe).Path
$maxWorkers = [Math]::Min(4, [Math]::Max(1, [Environment]::ProcessorCount))
$results = $testFiles | ForEach-Object -ThrottleLimit $maxWorkers -Parallel {
  $file = $_
  $ErrorActionPreference = 'Continue'
  $rawOutput = & $using:pythonExe -m pytest -v $file.FullName 2>&1
  $code = $LASTEXITCODE
  if ($null -eq $code) { $code = 1 }
  [pscustomobject]@{
    Name     = $file.Name
    ExitCode = $code
    Output   = ($rawOutput | Out-String)
  }
} | Sort-Object Name
$failed = [System.Collections.Generic.List[string]]::new()
foreach ($res in $results) {
  if ($res.Output) { Write-Host ($res.Output.TrimEnd()) }
  if ($res.ExitCode -ne 0) {
    $failed.Add("$($res.Name) (exit $($res.ExitCode))")
  }
}
if ($failed.Count -gt 0) {
  throw ("tests/agent failed in {0}/{1} files:`n - {2}" -f $failed.Count, $testFiles.Count, ($failed -join "`n - "))
}
```

### Updater Tests (`tests/Haa.Updater.Tests`)

Requires `Haa.Updater` built in `Release` and `.tools/dotnet` linked:

```powershell
dotnet build src/Haa.Updater/Haa.Updater.csproj -c Release
& .\.venv\Scripts\python.exe -m pytest -v tests/Haa.Updater.Tests
```

### Unified All-in-One Runner (`tools/haa_build.py test-all`)

Runs C# (`Haa.Core.Tests`, `Haa.Wpf.Tests`, `Haa.Updater` build) and all Python suites (`tests/agent` isolated per file, `tests/Haa.Updater.Tests`, `tests/tools`):

```powershell
# Optional: set HAA_V6_OCR_DIR to enable test_real_repo_assets_end_to_end_and_zero_residue
# $env:HAA_V6_OCR_DIR = (Resolve-Path .tools/v6_ocr/small).Path
& .\.venv\Scripts\python.exe -u tools/haa_build.py test-all
```

## 5. Native Tiny OCR Local Build & Model Packing

Compile `src/native/ocr_tiny/rec_tiny.cpp` into `src/native/ocr_tiny/build/haa_ocr_tiny.dll` (must stay within the **80 KiB / 81,920 bytes** size limit):

```powershell
New-Item -ItemType Directory -Path src/native/ocr_tiny/build -Force | Out-Null
g++ -O3 -std=c++17 -mavx2 -mfma -mf16c -Wall -Wextra -shared -static-libgcc -static-libstdc++ -s `
  -o src/native/ocr_tiny/build/haa_ocr_tiny.dll src/native/ocr_tiny/rec_tiny.cpp

$dll = Get-Item -LiteralPath src/native/ocr_tiny/build/haa_ocr_tiny.dll
if ($dll.Length -gt (80 * 1024)) {
  throw "haa_ocr_tiny.dll exceeds 80 KiB limit: $($dll.Length) bytes"
}
```

Fetch pinned PP-OCRv6 models and pack Tiny FP16 weights (`rec_v6_tiny.f16.bin`):

```powershell
New-Item -ItemType Directory -Path .tools/v6_ocr/small -Force | Out-Null
& .\.venv\Scripts\python.exe tools/fetch_v6_ocr_models.py `
  --small-dir .tools/v6_ocr/small `
  --tiny-onnx .tools/v6_ocr/tiny_rec.onnx

& .\.venv\Scripts\python.exe src/native/ocr_tiny/pack_v6_tiny.py `
  --onnx .tools/v6_ocr/tiny_rec.onnx `
  --out-dir src/native/ocr_tiny/build

$env:HAA_V6_OCR_DIR = (Resolve-Path -LiteralPath .tools/v6_ocr/small).Path
```

## 6. C# Build, Test & Format Parity

Build and run the exact C# projects validated in `.github/workflows/ci.yml`:

```powershell
dotnet build HAA.sln -c Release

dotnet build tests/Haa.Core.Tests/Haa.Core.Tests.csproj -c Release
dotnet run --project tests/Haa.Core.Tests/Haa.Core.Tests.csproj -c Release --no-build

dotnet build tests/Haa.Wpf.Tests/Haa.Wpf.Tests.csproj -c Release
dotnet run --project tests/Haa.Wpf.Tests/Haa.Wpf.Tests.csproj -c Release --no-build

dotnet build src/Haa.Updater/Haa.Updater.csproj -c Release
dotnet test HAA.sln -c Release --no-build
```

Check C# whitespace formatting parity:

```powershell
dotnet format whitespace HAA.sln --verify-no-changes
```

## 7. Release, Workflow Sync & Line-Ending Guardrails

- **Authoritative CI & Release:** GitHub Actions (`.github/workflows/ci.yml` and `.github/workflows/exp-release.yml`) is authoritative for release validation, packaging, and publishing. Local `tools/haa_build.py test-all` and smoke builds are optional for developer feedback and must never replace cloud release validation (see `docs/workflow-sync-rule.md` and `docs/releasing.md`).
- **Workflow Sync on Major Updates:** Whenever you change native modules, OCR models, asset layouts, static gates, build flags, core test suites, or perf telemetry gates, update `.github/workflows/ci.yml`, `.github/workflows/exp-release.yml`, and `tools/check_workflow_coverage.py` together (see `docs/workflow-sync-rule.md` and `.agents/rules/workflow-sync-on-major-update.md`).
- **LF Line-Ending Preservation:** Keep LF (`\n`) line endings intact on `assets/data/tools/heartpick_catalog.json` and `assets/index/catalog_icons.json`. Do not run line-ending rewriters across `assets/`.
