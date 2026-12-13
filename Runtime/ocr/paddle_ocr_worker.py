#!/usr/bin/env python3
"""Persistent local PaddleOCR worker for Workmate.App.

Protocol: read one JSON request per stdin line and emit one JSON response prefixed
with ``WORKMATE_OCR_RESULT ``. Paddle/PaddleX log output is deliberately ignored by
the C# caller unless it carries this prefix.
"""

from __future__ import annotations

import argparse
import ctypes
import gc
import json
import os
import sys
import tempfile
import traceback
from pathlib import Path


_MAX_WORKING_SET_BYTES = int(3.5 * 1024**3)
_MAX_IMAGE_SIDE = 3000
_HIGH_THROUGHPUT = os.environ.get("WORKMATE_OCR_HIGH_THROUGHPUT") == "1"


def _set_low_priority() -> None:
    if os.name != "nt" or _HIGH_THROUGHPUT:
        return
    try:
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.GetCurrentProcess.restype = ctypes.c_void_p
        kernel32.SetPriorityClass.argtypes = [ctypes.c_void_p, ctypes.c_uint]
        kernel32.SetPriorityClass.restype = ctypes.c_int
        kernel32.SetPriorityClass(
            kernel32.GetCurrentProcess(), 0x00004000
        )
    except Exception:
        pass


def _working_set_bytes() -> int:
    if os.name != "nt":
        return 0

    class ProcessMemoryCounters(ctypes.Structure):
        _fields_ = [
            ("cb", ctypes.c_ulong),
            ("PageFaultCount", ctypes.c_ulong),
            ("PeakWorkingSetSize", ctypes.c_size_t),
            ("WorkingSetSize", ctypes.c_size_t),
            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
            ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
            ("PagefileUsage", ctypes.c_size_t),
            ("PeakPagefileUsage", ctypes.c_size_t),
        ]

    counters = ProcessMemoryCounters()
    counters.cb = ctypes.sizeof(counters)
    try:
        ok = ctypes.windll.psapi.GetProcessMemoryInfo(
            ctypes.windll.kernel32.GetCurrentProcess(),
            ctypes.byref(counters),
            counters.cb,
        )
        return int(counters.WorkingSetSize) if ok else 0
    except Exception:
        return 0


def _enforce_memory_limit() -> None:
    if _HIGH_THROUGHPUT:
        return
    working_set = _working_set_bytes()
    if working_set > _MAX_WORKING_SET_BYTES:
        raise MemoryError(
            f"OCR working set exceeded {_MAX_WORKING_SET_BYTES // 1024**2} MB "
            f"(current {working_set // 1024**2} MB)"
        )


def _payload(result):
    value = getattr(result, "json", result)
    if callable(value):
        value = value()
    if isinstance(value, str):
        value = json.loads(value)
    if isinstance(value, dict) and isinstance(value.get("res"), dict):
        return value["res"]
    return value if isinstance(value, dict) else {}


def _recognize_image(ocr, image) -> tuple[list[str], list[float]]:
    texts: list[str] = []
    scores: list[float] = []
    import numpy as np

    working_image = image
    if max(image.size) > _MAX_IMAGE_SIDE:
        working_image = image.copy()
        working_image.thumbnail((_MAX_IMAGE_SIDE, _MAX_IMAGE_SIDE))

    array = np.asarray(working_image)
    try:
        results = ocr.predict(input=array)
        try:
            for result in results:
                data = _payload(result)
                page_texts = data.get("rec_texts") or data.get("texts") or []
                page_scores = data.get("rec_scores") or data.get("scores") or []
                for index, text in enumerate(page_texts):
                    text = str(text).strip()
                    if not text:
                        continue
                    texts.append(text)
                    if index < len(page_scores):
                        try:
                            scores.append(float(page_scores[index]))
                        except (TypeError, ValueError):
                            pass
        finally:
            close = getattr(results, "close", None)
            if callable(close):
                close()
    finally:
        del array
        if working_image is not image:
            working_image.close()
        gc.collect()
    _enforce_memory_limit()
    return texts, scores


def _process(ocr, request: dict) -> dict:
    source = Path(request["path"])
    kind = request.get("kind", "image")
    max_pages = min(max(int(request.get("max_pages", 20)), 1), 1000)
    if not source.is_file():
        raise FileNotFoundError(source)

    pages: list[tuple[int, list[str], list[float]]] = []
    if kind == "pdf":
        import pypdfium2 as pdfium

        pdf = pdfium.PdfDocument(str(source))
        try:
            requested_page = request.get("page_number")
            if requested_page is not None:
                requested_page = int(requested_page)
                if not 1 <= requested_page <= len(pdf):
                    raise ValueError("PDF page number out of range")
                page_indexes = (requested_page - 1,)
            else:
                page_indexes = range(min(len(pdf), max_pages))
            for page_index in page_indexes:
                page = pdf[page_index]
                bitmap = None
                image = None
                try:
                    bitmap = page.render(scale=150 / 72)
                    image = bitmap.to_pil()
                    texts, scores = _recognize_image(ocr, image)
                    pages.append((page_index + 1, texts, scores))
                finally:
                    if image is not None:
                        image.close()
                    close_bitmap = getattr(bitmap, "close", None)
                    if callable(close_bitmap):
                        close_bitmap()
                    page.close()
                    gc.collect()
                _enforce_memory_limit()
        finally:
            pdf.close()
    else:
        from PIL import Image

        with Image.open(source) as source_image:
            with source_image.convert("RGB") as image:
                texts, scores = _recognize_image(ocr, image)
        pages.append((1, texts, scores))
        gc.collect()
        _enforce_memory_limit()

    markdown_parts: list[str] = []
    all_scores: list[float] = []
    line_count = 0
    for page_number, texts, scores in pages:
        if not texts:
            continue
        if kind == "pdf" and request.get("page_number") is None:
            markdown_parts.append(f"## 第 {page_number} 页")
        markdown_parts.append("\n\n".join(texts))
        all_scores.extend(scores)
        line_count += len(texts)
    confidence = sum(all_scores) / len(all_scores) if all_scores else None
    return {
        "ok": True,
        "markdown": "\n\n".join(markdown_parts).strip(),
        "pageCount": len(pages),
        "lineCount": line_count,
        "meanConfidence": confidence,
        "error": None,
    }


def _run_worker() -> int:
    _set_low_priority()
    os.environ.setdefault("PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK", "True")
    try:
        cpu_threads = max(1, min(int(os.environ.get("WORKMATE_OCR_CPU_THREADS", "2")), 64))
    except ValueError:
        cpu_threads = 2
    from paddleocr import PaddleOCR

    model_dir = os.environ.get("WORKMATE_OCR_RECOGNITION_MODEL")
    official_models = os.environ.get("WORKMATE_OCR_OFFICIAL_MODELS")
    models = {}
    if model_dir:
        models.update(text_recognition_model_dir=model_dir, text_recognition_model_name="en_PP-OCRv5_mobile_rec")
    if official_models:
        detection = "PP-OCRv5_server_det"
        models.update(text_detection_model_name=detection, text_detection_model_dir=str(Path(official_models) / detection))
        if not model_dir:
            recognition = "PP-OCRv5_server_rec"
            models.update(text_recognition_model_name=recognition, text_recognition_model_dir=str(Path(official_models) / recognition))
    ocr = PaddleOCR(
        lang=None if models else "ch",
        ocr_version=None if official_models else "PP-OCRv5",
        use_doc_orientation_classify=False,
        use_doc_unwarping=False,
        use_textline_orientation=False,
        text_rec_score_thresh=0.45,
        # PaddlePaddle 3.3.x on Windows can fail in the oneDNN/PIR executor.
        enable_mkldnn=False,
        cpu_threads=cpu_threads,
        **models,
    )
    print("WORKMATE_OCR_READY", flush=True)
    for line in sys.stdin:
        try:
            request = json.loads(line.lstrip("\uFEFF"))
            response = _process(ocr, request)
        except Exception as exc:  # keep the worker alive for the next attachment
            response = {
                "ok": False,
                "markdown": "",
                "pageCount": 0,
                "lineCount": 0,
                "meanConfidence": None,
                "error": f"{type(exc).__name__}: {exc}",
            }
        print("WORKMATE_OCR_RESULT " + json.dumps(response, ensure_ascii=False), flush=True)
    return 0


def main() -> int:
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8")
        sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("--worker", action="store_true")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        print(json.dumps({"ok": True, "python": sys.version, "script": str(Path(__file__).resolve())}))
        return 0
    if args.worker:
        return _run_worker()
    parser.error("use --worker or --self-test")
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
