"""Provision the app-private PaddleOCR Python runtime.

Usage:
  python scripts/provision_ocr_runtime.py --python <compatible-python-3.12.exe>
"""

from __future__ import annotations

import argparse
import os
import subprocess
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
APP_ROOT = Path(os.environ.get("LOCALAPPDATA", Path.home() / "AppData/Local")) / "Workmate"
REQUIREMENTS = ROOT / "Runtime" / "ocr" / "requirements.txt"


def run(args: list[str]) -> None:
    subprocess.run(args, check=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--python", required=True, help="Path to a 64-bit Python 3.12 executable")
    parser.add_argument("--data-root", type=Path, default=APP_ROOT)
    parser.add_argument("--no-install", action="store_true")
    args = parser.parse_args()
    venv = args.data_root.resolve() / "Runtime" / "python"
    source_python = Path(args.python).resolve()
    if not source_python.is_file():
        raise FileNotFoundError(source_python)
    run([str(source_python), "-c", "import sys; assert sys.version_info[:2] == (3, 12), sys.version"])
    if not (venv / "Scripts" / "python.exe").exists():
        run([str(source_python), "-m", "venv", str(venv)])
    private_python = venv / "Scripts" / "python.exe"
    if not args.no_install:
        run([str(private_python), "-m", "pip", "install", "--disable-pip-version-check", "-r", str(REQUIREMENTS)])
    run([str(private_python), "-c", "import paddle,paddleocr,pypdfium2,PIL; print('PaddleOCR runtime ready', paddle.__version__)"])
    print(private_python)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
