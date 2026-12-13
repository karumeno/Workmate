"""Run one synthetic OCR request using only the extracted runtime packages."""
import json
import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1] / 'outputs/runtime-package-verification'
if '--ocr-only' in sys.argv: ROOT = ROOT.parent / 'runtime-ocr-only-verification'
python = ROOT / 'Runtime/python/python.exe'
env = os.environ.copy()
env.pop('PYTHONHOME', None)
env.pop('PYTHONPATH', None)
env.update(PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK='True', PADDLE_PDX_CACHE_HOME=str(ROOT / 'Runtime/ocr-models'),
           WORKMATE_OCR_CPU_THREADS='1', WORKMATE_OCR_HIGH_THROUGHPUT='0', OMP_NUM_THREADS='1', MKL_NUM_THREADS='1',
           FLAGS_enable_pir_api='0', FLAGS_enable_pir_in_executor='0', PYTHONIOENCODING='utf-8')
image = ROOT / 'ocr-probe.png'
subprocess.run([str(python), '-I', '-c',
    'from PIL import Image,ImageDraw,ImageFont; import sys; im=Image.new("RGB",(800,180),"white"); '
    'ImageDraw.Draw(im).text((30,50),"PACKAGE TEST 12345",fill="black",font=ImageFont.truetype("C:/Windows/Fonts/arial.ttf",40)); im.save(sys.argv[1])', str(image)], check=True, env=env)
result = subprocess.run([str(python), '-I', str(ROOT / 'Runtime/ocr/paddle_ocr_worker.py'), '--worker'],
    input=json.dumps({'path': str(image), 'kind': 'image', 'max_pages': 1}) + '\n',
    env=env, cwd=ROOT, capture_output=True, encoding='utf-8', errors='replace', timeout=150)
lines = [x for x in result.stdout.splitlines() if x.startswith('WORKMATE_OCR_RESULT ')]
if not lines:
    raise RuntimeError(result.stdout[-2000:] + result.stderr[-3000:])
response = json.loads(lines[-1][len('WORKMATE_OCR_RESULT '):])
print(json.dumps(response, ensure_ascii=False), flush=True)
assert response.get('ok') and '12345' in response.get('markdown', ''), response
print('PACKAGED_OCR_RECOGNITION_OK', flush=True)
