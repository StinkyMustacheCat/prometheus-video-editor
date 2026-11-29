"""Prepare the installer from a previously verified Windows release tree."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tarfile


VERSION = "3.24.0"
GITHUB = "https://github.com/StinkyMustacheCat/prometheus-video-editor"
UPSTREAM = "https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe"
YTDLP_SHA = "622ed48023cac1daa52a3bf3a6ac38f03514de214b5f0fa069389fd0f6d17e5c"
RUNTIME_URL = f"{GITHUB}/releases/download/runtime-v{VERSION}/"
LIMIT = 2**31
HERE = Path(__file__).resolve().parent


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def row(path, expanded, url=None, directory=None):
    size = path.stat().st_size
    if size >= LIMIT:
        raise ValueError(f"{path.name} supera el límite de GitHub")
    return dict(Name=path.name, Bytes=size, Sha256=digest(path), ExpandedBytes=expanded,
                Url=url, Directory=directory)


class VerifiedInput:
    def __init__(self, stream):
        self.stream = stream
        self.hash = hashlib.sha256()

    def read(self, length):
        data = self.stream.read(length)
        self.hash.update(data)
        return data


def archive(path, entries, url=None, directory=None):
    with path.open("xb") as raw, gzip.GzipFile(filename="", fileobj=raw, mode="wb",
                                               compresslevel=3, mtime=0) as compressed:
        with tarfile.open(fileobj=compressed, mode="w|", format=tarfile.PAX_FORMAT) as tar:
            for name, source, length, expected in entries:
                if not source.is_file() or source.stat().st_size != length:
                    raise ValueError(f"Tamaño inesperado en {source}")
                info = tarfile.TarInfo(name)
                info.size = length
                info.mode = 0o644
                with source.open("rb") as stream:
                    checked = VerifiedInput(stream)
                    tar.addfile(info, checked)
                if checked.hash.hexdigest() != expected:
                    raise ValueError(f"SHA-256 inesperado en {source}")
    result = row(path, sum(item[2] for item in entries), url, directory)
    print(f"{path.name}: {result['Bytes']:,} bytes, {len(entries):,} archivos", flush=True)
    return result


def file_entry(name, path):
    return name, path, path.stat().st_size, digest(path)


def group(name):
    if name.startswith("Runtime/whisper/python/"):
        return "Whisper-Python"
    if name.startswith("Runtime/whisper/model/"):
        return "Whisper-Modelo"
    if name.startswith("Runtime/sam2/track-cpu/"):
        return "SAM-CPU"
    if name.startswith("Runtime/sam2/"):
        return "SAM-ONNX-Modelo"
    return "base"


def parts(entries):
    segment = []
    total = 0
    for entry in sorted(entries, key=lambda item: (-item[2], item[0])):
        if segment and total + entry[2] > 1_700_000_000:
            yield segment
            segment, total = [], 0
        segment.append(entry)
        total += entry[2]
    if segment:
        yield segment


def refresh_base(portable, generated):
    repo = HERE.parents[1]
    manifest_path = portable / "FILES-SHA256.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    entries = []
    for item in manifest["files"]:
        name = item["path"]
        if name == "yt-dlp.exe" or group(name) != "base":
            continue
        if name in ("README.md", "docs/INSTALACION.md", "docs/COMPILACION.md",
                    "docs/PUBLICACION.md", "docs/FUENTES_TERCEROS.md", "docs/release-readiness.json"):
            entry = file_entry(name, repo / name)
            item.update(bytes=entry[2], sha256=entry[3])
        else:
            entry = name, portable / name, item["bytes"], item["sha256"]
        entries.append(entry)
    updated = generated / manifest_path.name
    write_json(updated, manifest)
    entries.append(file_entry(updated.name, updated))
    entries.extend(file_entry((Path("Licencias-Instalador") / path.relative_to(HERE / "Licenses")).as_posix(), path)
                   for path in sorted((HERE / "Licenses").rglob("*")) if path.is_file())
    entries.append(file_entry("Licencias-Instalador/LICENSE", HERE / "LICENSE"))
    temp = generated / "Editor-actualizado.tar.gz"
    result = archive(temp, entries)
    result["Name"] = "Editor.tar.gz"
    temp.replace(generated / result["Name"])
    write_json(generated / "Editor.json", result)


def prepare(portable, output, generated):
    runtime = output / "Dependencias-GitHub"
    offline = output / "Solo-instalacion-local"
    for folder in (runtime, offline, generated):
        folder.mkdir(parents=True, exist_ok=True)
    file_manifest = portable / "FILES-SHA256.json"
    manifest = json.loads(file_manifest.read_text(encoding="utf-8-sig"))
    if manifest["version"] != VERSION:
        raise ValueError("La compilación de origen es de otra versión")
    groups = {"base": [file_entry("FILES-SHA256.json", file_manifest)]}
    direct = portable / "yt-dlp.exe"
    for item in manifest["files"]:
        name = item["path"]
        if name != direct.name:
            groups.setdefault(group(name), []).append(
                (name, portable / name, item["bytes"], item["sha256"]))
            continue
        if item["sha256"] != YTDLP_SHA or digest(direct) != YTDLP_SHA:
            raise ValueError("yt-dlp no coincide con el binario oficial")
    for path in sorted((HERE / "Licenses").rglob("*")):
        if path.is_file():
            name = (Path("Licencias-Instalador") / path.relative_to(HERE / "Licenses")).as_posix()
            groups["base"].append(file_entry(name, path))
    groups["base"].append(file_entry("Licencias-Instalador/LICENSE", HERE / "LICENSE"))

    tasks = [(generated / "Editor.tar.gz", groups.pop("base"), None, None)]
    for name, items in sorted(groups.items()):
        for index, entries in enumerate(parts(items), start=1):
            file = f"Prometheus-{VERSION}-{name}-{index:02}.tar.gz"
            tasks.append((runtime / file, entries, RUNTIME_URL + file, runtime.name))
    with ThreadPoolExecutor(max_workers=3) as pool:
        rows = list(pool.map(lambda args: archive(*args), tasks))

    shutil.copyfile(direct, offline / direct.name)
    rows.append(row(offline / direct.name, direct.stat().st_size, UPSTREAM, offline.name))
    write_json(HERE / "RuntimeLock.json", rows[1:])
    write_json(generated / "Editor.json", rows[0])


def embed_source(generated, commit):
    repo = HERE.parents[1]
    git = ["git", "-C", str(repo)]
    source_path = generated / f"Prometheus-{VERSION}-Codigo.tar.gz"
    tar_path = generated / "source.tar"
    subprocess.run([*git, "archive", "--format=tar", "-o", str(tar_path), commit], check=True)
    tree = subprocess.check_output([*git, "ls-tree", "-r", "-z", "--name-only", commit])
    expected = set(tree.decode("utf-8").rstrip("\0").split("\0"))
    with tarfile.open(tar_path, "r:") as archive:
        actual = {entry.name for entry in archive if entry.isfile() or entry.issym()}
    if actual != expected or not {"Prometheus.V2.sln", "tools/Installer/Prometheus.Setup.csproj"} <= actual:
        raise ValueError("El archivo de fuentes no contiene el árbol completo del editor y el instalador")
    with tar_path.open("rb") as source, source_path.open("xb") as raw:
        with gzip.GzipFile(filename="", fileobj=raw, mode="wb", mtime=0) as compressed:
            shutil.copyfileobj(source, compressed, 1024 * 1024)
    tar_path.unlink()
    base = json.loads((generated / "Editor.json").read_text(encoding="utf-8"))
    runtime = json.loads((HERE / "RuntimeLock.json").read_text(encoding="utf-8"))
    write_json(generated / "Package.json", dict(Version=VERSION, SourceCommit=commit,
               Editor=base, Source=row(source_path, source_path.stat().st_size), Files=runtime))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("generated", type=lambda path: Path(path).resolve())
    commands = parser.add_subparsers(dest="action", required=True)
    payload = commands.add_parser("payload")
    payload.add_argument("portable", type=Path)
    payload.add_argument("delivery", type=Path)
    source = commands.add_parser("source")
    source.add_argument("commit")
    refresh = commands.add_parser("base")
    refresh.add_argument("portable", type=Path)
    args = parser.parse_args()
    if args.action == "payload":
        prepare(args.portable.resolve(), args.delivery.resolve(), args.generated)
    elif args.action == "base":
        refresh_base(args.portable.resolve(), args.generated)
    else:
        embed_source(args.generated, args.commit)
