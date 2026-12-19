"""Check local photo originals and approved presentations without network access."""
import argparse
import hashlib
import json
import re
from pathlib import Path

from PIL import Image


def verify(directory, digest, size):
    if not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("Invalid photo digest")
    path = directory / (digest + ".jpg")
    if directory.is_symlink() or path.is_symlink() or not 4 <= path.stat().st_size <= 16 * 1024**2:
        raise ValueError("Invalid photo file")
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
            raise ValueError("Different photo content")
        stream.seek(-2, 2)
        if stream.read() != b"\xff\xd9":
            raise ValueError("Incomplete JPEG")
        stream.seek(0)
        with Image.open(stream, formats=["JPEG"]) as image:
            metadata = image.getexif()
            if image.size != size or metadata.get(274, 1) != 1 or 34853 in metadata:
                raise ValueError("Review dimensions, orientation and GPS data")
            image.load()
    print(path, size, digest, "verified")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, default=Path(__file__).with_name("approved-photos.json"))
    parser.add_argument("--directory", type=Path, default=Path(__file__).resolve().parents[2] / "demo" / "originals")
    args = parser.parse_args()
    records = json.loads(args.manifest.read_text(encoding="utf-8"))
    if not records:
        raise ValueError("Empty photo manifest")
    for entry in records:
        width, height = entry["Width"], entry["Height"]
        if any(type(x) is not int or x < 1 for x in (width, height)):
            raise ValueError("Invalid source dimensions")
        verify(args.directory, entry["Sha256"], (width, height))
        if (edit := entry.get("Presentation")) is None:
            continue
        short, long = sorted((width, height))
        if (entry.get("EditAllowed") is not True or edit["OriginalSha256"] != entry["Sha256"]
                or edit["Recipe"] != "soft-luma-v1" or edit["Sha256"] == entry["Sha256"]
                or long > 4096 or (long >= 1920 and short >= 1080)):
            raise ValueError("Invalid presentation approval")
        scale = min(2, 4096 / long, max(1920 / long, 1080 / short))
        verify(args.directory, edit["Sha256"], (round(width * scale), round(height * scale)))


if __name__ == "__main__":
    main()
