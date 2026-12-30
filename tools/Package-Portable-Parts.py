"""Build a single ZIP64 portable and split its bytes for GitHub Releases."""
import argparse
import hashlib
import json
from pathlib import Path
import zipfile
import re

PART_LIMIT = 1_950_000_000
BUFFER_SIZE = 8 * 1024 * 1024


def extended(path):
    return Path('\\\\?\\' + str(path)) if path.drive else path


def package(portable, staging, publish):
    portable = portable.resolve()
    staging = staging.resolve()
    publish = publish.resolve()
    deps = json.loads((portable / 'Prometheus.Client.deps.json').read_text(encoding='utf-8'))
    version = next(key.split('/', 1)[1] for key in deps['libraries'] if key.startswith('Prometheus.Client/'))
    if not re.fullmatch(r'\d+\.\d+\.\d+', version) or portable.name != f'Prometheus-{version}':
        raise ValueError('Nombre de carpeta incompatible con el ejecutable')
    if (portable / 'Perfil').exists():
        raise ValueError('Empaqueta una distribución limpia, sin Perfil')
    archive = staging / f'Prometheus-{version}-Portable.zip'
    if archive.exists():
        raise FileExistsError(archive)
    staging.mkdir(parents=True, exist_ok=True)
    publish.mkdir(parents=True, exist_ok=True)
    root = extended(portable)
    files = []
    for file in sorted(root.rglob('*')):
        if file.is_symlink():
            raise ValueError(f'Enlace inesperado en el portable: {file.name}')
        if not file.is_file() or file == root / 'FILES-SHA256.json':
            continue
        relative = file.relative_to(root)
        if file.suffix == '.pyc' or '__pycache__' in relative.parts:
            continue
        with file.open('rb') as stream:
            digest = hashlib.file_digest(stream, 'sha256').hexdigest()
        files.append({'path': relative.as_posix(), 'bytes': file.stat().st_size, 'sha256': digest})
    manifest = {'version': version, 'files': files}
    (root / 'FILES-SHA256.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8')
    names = [entry['path'] for entry in files] + ['FILES-SHA256.json']
    print(f'Comprimiendo {len(names)} archivos', flush=True)
    with zipfile.ZipFile(archive, 'x', compression=zipfile.ZIP_DEFLATED, compresslevel=3, allowZip64=True) as output:
        for index, name in enumerate(names, 1):
            output.write(root / name, f'{portable.name}/{name}')
            if index % 10000 == 0:
                print(f'{index}/{len(names)} archivos', flush=True)
    print(f'ZIP único: {archive.stat().st_size} bytes', flush=True)
    archive_hash = hashlib.sha256()
    parts = []
    with archive.open('rb') as source:
        while source.tell() < archive.stat().st_size:
            name = f'{archive.name}.{len(parts)+1:03d}'
            path = publish / name
            digest = hashlib.sha256()
            remaining = PART_LIMIT
            with path.open('xb') as dest:
                while remaining:
                    data = source.read(min(BUFFER_SIZE, remaining))
                    if not data:
                        break
                    dest.write(data)
                    digest.update(data)
                    archive_hash.update(data)
                    remaining -= len(data)
            parts.append({'name': name, 'bytes': path.stat().st_size, 'sha256': digest.hexdigest()})
            print(f'{name}: {path.stat().st_size} bytes', flush=True)
    result = {'version': version, 'archive': archive.name, 'archive_bytes': archive.stat().st_size,
              'archive_sha256': archive_hash.hexdigest(), 'part_limit_bytes': PART_LIMIT,
              'portable_directory': portable.name, 'parts': parts}
    (publish / 'MANIFIESTO-PARTES.json').write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8')
    print('PARTES COMPLETAS', len(parts), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('portable', type=Path)
    parser.add_argument('staging', type=Path)
    parser.add_argument('publish', type=Path)
    args = parser.parse_args()
    package(args.portable, args.staging, args.publish)
