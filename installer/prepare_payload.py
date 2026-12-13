"""Build a complete offline MSI payload and generate WiX file components."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path
from xml.sax.saxutils import escape, quoteattr


ROOT = Path(__file__).resolve().parents[1]
INSTALLER = ROOT / "installer"
PAYLOAD = INSTALLER / "payload"
PUBLISH = INSTALLER / "publish"
GENERATED_WXS = INSTALLER / "Payload.wxs"
LOCAL_RUNTIME = Path(os.environ["LOCALAPPDATA"]) / "Workmate" / "Runtime"
UV_PYTHON = Path(os.environ["APPDATA"]) / "uv" / "python" / "cpython-3.12.13-windows-x86_64-none"


def run(args: list[str], **kwargs) -> subprocess.CompletedProcess[str]:
    print("+", subprocess.list2cmdline(args), flush=True)
    check = kwargs.pop("check", True)
    return subprocess.run(args, check=check, text=True, encoding="utf-8", errors="replace", **kwargs)


def remove_tree(path: Path) -> None:
    resolved = path.resolve()
    if resolved.parent != INSTALLER.resolve():
        raise RuntimeError(f"Refusing to remove unexpected path: {resolved}")
    if path.exists():
        shutil.rmtree(path)


def copy_tree(source: Path, destination: Path) -> None:
    if not source.is_dir():
        raise FileNotFoundError(source)
    shutil.copytree(source, destination, dirs_exist_ok=True, copy_function=shutil.copy2)


def prune_python(path: Path) -> None:
    for directory in list(path.rglob("__pycache__")):
        if directory.is_dir():
            shutil.rmtree(directory, ignore_errors=True)
    for pattern in ("*.pyc", "*.pyo"):
        for file in path.rglob(pattern):
            file.unlink(missing_ok=True)


def prepare_payload() -> None:
    private_python = LOCAL_RUNTIME / "python" / "Scripts" / "python.exe"
    site_packages = LOCAL_RUNTIME / "python" / "Lib" / "site-packages"
    models = LOCAL_RUNTIME / "ocr-models"
    pstfree = ROOT / ".tools" / "pstfree-v0.1.0" / "pstfree.exe"
    required = [UV_PYTHON / "python.exe", private_python, site_packages, models, pstfree]
    for item in required:
        if not item.exists():
            raise FileNotFoundError(item)

    remove_tree(PAYLOAD)
    remove_tree(PUBLISH)
    PAYLOAD.mkdir(parents=True)

    run([
        "powershell.exe", "-NoProfile", "-File", str(ROOT / "scripts" / "Publish-Desktop.ps1"),
        "-OutputDirectory", str(PUBLISH),
    ])
    (PUBLISH / "DotNet8" / "workmate-legacy-cleanup.iss").unlink()
    copy_tree(PUBLISH, PAYLOAD / "App")

    portable_python = PAYLOAD / "Runtime" / "python"
    copy_tree(UV_PYTHON, portable_python)
    copy_tree(site_packages, portable_python / "Lib" / "site-packages")
    prune_python(portable_python)

    copy_tree(models, PAYLOAD / "Runtime" / "ocr-models")
    (PAYLOAD / "Runtime" / "pstfree").mkdir(parents=True)
    shutil.copy2(pstfree, PAYLOAD / "Runtime" / "pstfree" / "pstfree.exe")

    freeze = run([str(private_python), "-m", "pip", "freeze"], capture_output=True).stdout
    (PAYLOAD / "Runtime" / "python-packages.lock.txt").write_text(freeze, encoding="utf-8")


def wix_id(prefix: str, value: str) -> str:
    return prefix + hashlib.sha1(value.encode("utf-8")).hexdigest().upper()[:24]


def generate_wix() -> None:
    files = sorted((p for p in PAYLOAD.rglob("*") if p.is_file()), key=lambda p: p.as_posix().lower())
    if not files:
        raise RuntimeError("Payload is empty")
    tree: dict[str, dict] = {}
    directory_files: dict[str, list[Path]] = {}
    for file in files:
        relative = file.relative_to(PAYLOAD)
        parts = relative.parts[:-1]
        cursor = tree
        current: list[str] = []
        for part in parts:
            current.append(part)
            cursor = cursor.setdefault(part, {})
        directory_files.setdefault("/".join(parts), []).append(file)

    component_ids: list[str] = []
    manifest: list[dict[str, object]] = []

    def emit_directory(name: str, children: dict, relative_parts: tuple[str, ...], indent: str) -> list[str]:
        relative_dir = "/".join(relative_parts)
        directory_id = "APPDIR" if relative_parts == ("App",) else wix_id("DIR_", relative_dir)
        lines = [f"{indent}<Directory Id={quoteattr(directory_id)} Name={quoteattr(name)}>"]
        for file in directory_files.get(relative_dir, []):
            rel = file.relative_to(PAYLOAD).as_posix()
            component_id = wix_id("CMP_", rel)
            file_id = wix_id("FIL_", rel)
            component_ids.append(component_id)
            size = file.stat().st_size
            digest = hashlib.sha256(file.read_bytes()).hexdigest()
            manifest.append({"path": rel, "size": size, "sha256": digest})
            lines.append(f"{indent}  <Component Id={quoteattr(component_id)} Guid=\"*\">")
            lines.append(f"{indent}    <File Id={quoteattr(file_id)} Source={quoteattr('$(var.PayloadRoot)\\' + rel.replace('/', '\\'))} KeyPath=\"yes\">")
            if rel.lower() == "app/workmate.exe":
                lines.append(f"{indent}      <Shortcut Id=\"DesktopShortcut\" Directory=\"DesktopFolder\" Name=\"Workmate\" Description=\"本地邮件和个人知识库\" WorkingDirectory=\"APPDIR\" Advertise=\"no\" Icon=\"AppIcon\" />")
                lines.append(f"{indent}      <Shortcut Id=\"ProgramMenuShortcut\" Directory=\"ProgramMenuFolder\" Name=\"Workmate\" Description=\"本地邮件和个人知识库\" WorkingDirectory=\"APPDIR\" Advertise=\"no\" Icon=\"AppIcon\" />")
            lines.append(f"{indent}    </File>")
            if rel.lower() == "app/workmate.exe":
                lines.append(f"{indent}    <RegistryValue Root=\"HKCU\" Key=\"Software\\Microsoft\\Windows\\CurrentVersion\\Run\" Name=\"Workmate\" Value=\"&quot;[#{file_id}]&quot;\" Type=\"string\" />")
            lines.append(f"{indent}  </Component>")
        for child_name in sorted(children, key=str.lower):
            lines.extend(emit_directory(child_name, children[child_name], relative_parts + (child_name,), indent + "  "))
        lines.append(f"{indent}</Directory>")
        return lines

    lines = ['<?xml version="1.0" encoding="utf-8"?>', '<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">', '  <Fragment>', '    <DirectoryRef Id="INSTALLROOT">']
    for top in sorted(tree, key=str.lower):
        lines.extend(emit_directory(top, tree[top], (top,), "      "))
    lines.extend(['    </DirectoryRef>', '  </Fragment>', '  <Fragment>', '    <ComponentGroup Id="PayloadComponents">'])
    lines.extend(f'      <ComponentRef Id="{component_id}" />' for component_id in component_ids)
    lines.extend(['    </ComponentGroup>', '  </Fragment>', '</Wix>', ''])
    GENERATED_WXS.write_text("\n".join(lines), encoding="utf-8")
    (INSTALLER / "payload-manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"files": len(files), "bytes": sum(item["size"] for item in manifest)}, ensure_ascii=False))


def verify_payload() -> None:
    python = PAYLOAD / "Runtime" / "python" / "python.exe"
    run([str(python), "-c", "import paddle,paddleocr,markitdown,pypdfium2,PIL,lxml,mammoth,olefile,openpyxl,pandas,pdfplumber,pptx; print(paddle.__version__,paddleocr.__version__,markitdown.__version__)"])
    run([str(python), "-m", "markitdown", "--version"])
    run([str(PAYLOAD / "Runtime" / "pstfree" / "pstfree.exe"), "--help"], check=False)
    app = PAYLOAD / "App" / "Workmate.exe"
    if not app.is_file():
        raise FileNotFoundError(app)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--skip-payload", action="store_true")
    args = parser.parse_args()
    if not args.skip_payload:
        prepare_payload()
    verify_payload()
    generate_wix()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
