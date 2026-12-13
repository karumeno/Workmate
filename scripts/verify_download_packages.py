import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PACKAGES = ROOT / 'outputs/download-packages'
OCR_ONLY = '--ocr-only' in sys.argv
TARGET = ROOT / ('outputs/runtime-ocr-only-verification' if OCR_ONLY else 'outputs/runtime-package-verification')
TARGET.mkdir(parents=True, exist_ok=True)
env = os.environ.copy()
env.pop('PYTHONPATH', None)
env.pop('PYTHONHOME', None)
env['PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK'] = 'True'
env['OMP_NUM_THREADS'] = '1'
env['MKL_NUM_THREADS'] = '1'
seen = set()

def run(args):
    result = subprocess.run([str(x) for x in args], env=env, cwd=TARGET, capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=120)
    if result.returncode:
        raise RuntimeError(result.stdout[-2000:] + result.stderr[-3000:])
    print(result.stdout[-1500:], flush=True)

for package in json.loads((PACKAGES / 'packages.json').read_text()):
    if OCR_ONLY and package['package'] == 'markitdown-libreoffice': continue
    path = PACKAGES / package['file']
    with path.open('rb') as stream: assert hashlib.file_digest(stream, 'sha256').hexdigest() == package['sha256']
    with zipfile.ZipFile(path) as archive:
        for name in archive.namelist():
            target = (TARGET / name).resolve()
            assert target.is_relative_to(TARGET.resolve()), name
            assert name not in seen, 'Duplicate package file: ' + name
            seen.add(name)
        archive.extractall(TARGET)
    python = TARGET / 'Runtime/python/python.exe'
    if package['package'] == 'python-base':
        run([python, '-I', '-c', 'import sys,ssl,sqlite3; assert sys.version_info[:2] == (3,12); print("BASE_OK",sys.executable)'])
    elif package['package'] == 'markitdown-libreoffice':
        run([python, '-I', '-c', 'import markitdown,openpyxl,mammoth,pdfminer,pptx; print("MARKITDOWN_IMPORT_OK")'])
        # Convert a synthetic RTF through the bundled LibreOffice and then MarkItDown.
        source = TARGET / 'verification.rtf'
        source.write_text(r'{\rtf1\ansi Runtime package verification text 12345.}', encoding='ascii')
        office = TARGET / 'Runtime/LibreOffice/program/soffice.com'
        run([office, '-env:UserInstallation=' + (TARGET / 'office-profile').as_uri(), '--headless', '--convert-to', 'docx', '--outdir', TARGET, source])
        run([python, '-I', '-m', 'markitdown', '-x', '.docx', TARGET / 'verification.docx'])
    elif package['package'] == 'ocr':
        run([python, '-I', '-c', 'import paddle,paddleocr,pypdfium2,PIL; print("OCR_IMPORT_OK",paddle.__version__)'])
        models = TARGET / 'Runtime/ocr-models/official_models'
        assert (models / 'PP-OCRv5_server_det/inference.pdiparams').is_file()
        assert (models / 'PP-OCRv5_server_rec/inference.pdiparams').is_file()
    print(package['package'] + ' VERIFIED', flush=True)
print('ALL_PACKAGES_VERIFIED', flush=True)
