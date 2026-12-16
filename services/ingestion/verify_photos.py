"""Validate original catalog photos against the reviewed manifest. No network access."""
import hashlib
import json
from pathlib import Path

from PIL import Image

root = Path(__file__).resolve().parents[2]
records = json.loads(Path(__file__).with_name("approved-photos.json").read_text(encoding="utf-8"))
if not records:
    raise ValueError("Empty photo manifest")
for entry in records:
    name = entry["Variant"]["Id"]
    digest = entry["Sha256"]
    path = root / "demo" / "originals" / (digest + ".jpg")
    if len(digest) != 64 or not all(c in "0123456789abcdef" for c in digest):
        raise ValueError("Invalid digest")
    if path.is_symlink() or not 4 <= path.stat().st_size <= 16 * 1024**2:
        raise ValueError("Invalid original file")
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
            raise ValueError(f"{name}: different original")
        stream.seek(0)
        with Image.open(stream, formats=["JPEG"]) as image:
            if min(image.size) < 1080 or max(image.size) < 1920:
                raise ValueError(f"{name}: original below Full HD")
            if image.size != (entry["Width"], entry["Height"]) or image.getexif().get(34853):
                raise ValueError(f"{name}: review metadata")
            image.load()
            print(name, image.format, image.size, digest, "verified")
