"""Build three relocatable runtime ZIPs; all archive paths are relative to the mail data root."""
import argparse
import hashlib
import importlib.metadata as md
import json
import os
from pathlib import Path
import zipfile
from packaging.requirements import Requirement
from packaging.utils import canonicalize_name

ROOT = Path(__file__).resolve().parents[1]

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--extra-site', default=str(ROOT / 'outputs' / 'runtime-extra-site'))
    parser.add_argument('--output', default=str(ROOT / 'outputs' / 'download-packages'))
    parser.add_argument('--download-base', help='HTTPS directory that will host the generated ZIP files')
    args = parser.parse_args()
    runtime = ROOT / 'installer' / 'payload' / 'Runtime'
    python = runtime / 'python'
    site = python / 'Lib' / 'site-packages'
    extra = Path(args.extra_site)
    distributions = {canonicalize_name(d.metadata['Name']): d for d in md.distributions(path=[str(site), str(extra)])}
    def closure(root_requirements):
        seen = set()
        names = set()
        pending = [Requirement(x) for x in root_requirements]
        while pending:
            req = pending.pop()
            name = canonicalize_name(req.name)
            if name not in distributions:
                raise RuntimeError('Missing dependency: ' + name)
            dist = distributions[name]
            if req.specifier and not req.specifier.contains(dist.version, prereleases=True):
                raise RuntimeError(f'Incompatible dependency: {req}, installed {dist.version}')
            names.add(name)
            for extra_name in {''} | set(req.extras):
                key = (name, extra_name)
                if key in seen: continue
                seen.add(key)
                for value in dist.requires or []:
                    dep = Requirement(value)
                    if dep.marker is None or dep.marker.evaluate({'extra': extra_name}): pending.append(dep)
        return names
    # Legacy XLS is normalized by the bundled LibreOffice; it does not need xlrd.
    mark = closure(['markitdown[docx,xlsx,pdf,pptx,outlook]==0.1.7'])
    ocr = closure(['paddleocr==3.7.0', 'paddlepaddle==3.3.1', 'pypdfium2', 'Pillow'])
    shared = (mark & ocr) | closure(['pip', 'packaging'])
    groups = {'python-base': shared, 'markitdown-libreoffice': mark - shared, 'ocr': ocr - shared}
    versions = {
        'python-base': '3.12.13',
        'markitdown-libreoffice': '0.1.7+LibreOffice-26.2.5.2',
        'ocr': 'PaddleOCR-3.7.0+PaddlePaddle-3.3.1',
    }
    urls = {name: args.download_base.rstrip('/') + f'/{name}-win-x64.zip' if args.download_base else '' for name in groups}
    output = Path(args.output)
    output.mkdir(parents=True, exist_ok=True)
    summary = []
    for name, packages in groups.items():
        entries = {}
        def add(path, archive):
            archive = str(archive).replace('\\', '/')
            if path.suffix == '.pyc' or '__pycache__' in path.parts: return
            previous = entries.get(archive)
            if previous is not None and previous != path:
                if previous.read_bytes() != path.read_bytes(): raise RuntimeError('Conflicting payload: ' + archive)
            entries[archive] = path
        for package in packages:
            dist = distributions[package]
            for relative in dist.files or []:
                path = Path(dist.locate_file(relative))
                if not path.is_file(): continue
                # Windows entry point launchers contain absolute paths; use python -m instead.
                for source_site in (site, extra):
                    try: rel = path.resolve().relative_to(source_site.resolve())
                    except ValueError: continue
                    add(path, Path('Runtime/python/Lib/site-packages') / rel)
                    break
        if name == 'python-base':
            for path in python.rglob('*'):
                if not path.is_file(): continue
                rel = path.relative_to(python)
                if rel.parts[0] in ('Scripts', 'Tools', 'include', 'libs'): continue
                if 'site-packages' in rel.parts or path.name == 'pyvenv.cfg': continue
                add(path, Path('Runtime/python') / rel)
        if name == 'markitdown-libreoffice':
            office = Path(r'C:\Program Files\LibreOffice')
            if not (office / 'program/soffice.com').is_file(): raise FileNotFoundError('LibreOffice missing')
            for path in office.rglob('*'):
                if path.is_file(): add(path, Path('Runtime/LibreOffice') / path.relative_to(office))
        if name == 'ocr':
            models = runtime / 'ocr-models' / 'official_models'
            for path in models.rglob('*'):
                if path.is_file(): add(path, Path('Runtime/ocr-models/official_models') / path.relative_to(models))
            add(ROOT / 'Runtime/ocr/paddle_ocr_worker.py', Path('Runtime/ocr/paddle_ocr_worker.py'))
        destination = output / (name + '-win-x64.zip')
        if destination.exists(): raise FileExistsError(destination)
        manifest = {'package': name, 'version': versions[name], 'platform': 'win-x64', 'python': '3.12',
            'requires': [] if name == 'python-base' else ['python-base'],
            'packages': {n: distributions[n].version for n in sorted(packages)}, 'files': []}
        print('Building ' + name, flush=True)
        with zipfile.ZipFile(destination, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
            for archive_path, source in sorted(entries.items()):
                with source.open('rb') as stream: sha = hashlib.file_digest(stream, 'sha256').hexdigest()
                manifest['files'].append({'path': archive_path, 'bytes': source.stat().st_size, 'sha256': sha})
                archive.write(source, archive_path)
            archive.writestr('Runtime/package-manifests/' + name + '.json', json.dumps(manifest, indent=2))
        with destination.open('rb') as stream: sha = hashlib.file_digest(stream, 'sha256').hexdigest()
        with zipfile.ZipFile(destination) as archive:
            unpacked_bytes = sum(entry.file_size for entry in archive.infolist())
        summary.append({'package': name, 'version': versions[name], 'file': destination.name, 'url': urls[name],
            'bytes': destination.stat().st_size, 'unpacked_bytes': unpacked_bytes,
            'sha256': sha, 'requires': manifest['requires']})
        print(json.dumps(summary[-1]), flush=True)
    (output / 'packages.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
    (output / 'README.txt').write_text(
        'The current application downloads, resumes, verifies and installs selected packages automatically.\n'
        'For manual installation, extract python-base into the mail data directory first.\n'
        'Extract markitdown-libreoffice and/or ocr into that SAME directory.\n'
        'All packages contain Runtime/... and share Runtime/python. No system Python required.\n'
        'Stop the application before extracting. Do not overwrite a different Python version.\n'
        'Licenses and notices are retained in the distributions and LibreOffice directory.\n'
        'packages.json lists ZIP SHA256 checksums; each ZIP contains a file manifest.\n', encoding='utf-8')

if __name__ == '__main__': main()
