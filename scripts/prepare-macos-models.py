"""Download the model files shared with Windows for an arm64 development bundle."""

from concurrent.futures import ThreadPoolExecutor
from hashlib import file_digest
import json
from pathlib import Path
from shutil import copyfileobj
import sys
import tarfile
from tempfile import TemporaryDirectory
from urllib.request import Request, urlopen


manifest_path, output_path = map(Path, sys.argv[1:])
output = output_path.resolve()
manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
models = [
    entry for entry in manifest["assets"]
    if entry["target"].startswith(("engine/model-cache/", "engine/speaker-models", "engine/streaming-model/"))
]


def download(entry):
    destination = output / entry["target"]
    if not destination.resolve().is_relative_to(output):
        raise ValueError(entry["target"])
    archive = entry.get("archive")
    algorithm, expected = entry["checksum"].split(":", 1)
    if not archive and destination.is_file():
        with destination.open("rb") as existing:
            if file_digest(existing, algorithm).hexdigest() == expected:
                return
    source = Request(entry["url"], headers={"User-Agent": "VoiceBridge-Mac-Development"})
    with TemporaryDirectory(dir=output) as temporary:
        payload = Path(temporary) / "download"
        with urlopen(source, timeout=120) as response, payload.open("wb") as local:
            if not response.geturl().startswith("https://"):
                raise ValueError("Model downloads require HTTPS.")
            copyfileobj(response, local)
        with payload.open("rb") as stream:
            if file_digest(stream, algorithm).hexdigest() != expected:
                raise ValueError(f"Checksum mismatch: {entry['id']}")
        if archive == "tar.bz2":
            destination.mkdir(parents=True, exist_ok=True)
            with tarfile.open(payload) as bundle:
                for item in entry.get("include", entry["rename"]):
                    name = entry.get("rename", {}).get(item, item)
                    target = destination / name
                    if not target.resolve().is_relative_to(output):
                        raise ValueError(name)
                    member = bundle.getmember(entry["prefix"] + item)
                    if not member.isfile():
                        raise ValueError(item)
                    staged = Path(temporary) / "entry"
                    with bundle.extractfile(member) as bundled, staged.open("wb") as local:
                        copyfileobj(bundled, local)
                    staged.replace(target)
        elif archive:
            raise ValueError(f"Unexpected model archive: {archive}")
        else:
            destination.parent.mkdir(parents=True, exist_ok=True)
            payload.replace(destination)


output.mkdir(parents=True, exist_ok=True)
with ThreadPoolExecutor(max_workers=4) as pool:
    for _ in pool.map(download, models):
        pass
