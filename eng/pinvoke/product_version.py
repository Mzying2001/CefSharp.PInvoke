"""Resolve PInvoke product and validation package versions from the upstream lock."""
import json
from pathlib import Path
import re


def product_version(lock):
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", lock["officialVersion"]):
        raise ValueError("Expected a three-part officialVersion")
    revision = lock["pinvokeRevision"]
    label = lock["pinvokePrerelease"]
    if type(revision) is not int or not 0 <= revision <= 65535:
        raise ValueError("pinvokeRevision must be an integer from 0 to 65535")
    if not isinstance(label, str) or not re.fullmatch(r"((preview|rc)\.[1-9][0-9]*)?", label):
        raise ValueError("Expected an empty pinvokePrerelease, preview.N or rc.N")
    base = lock["officialVersion"] + (f".{revision}" if revision else "")
    return base + ("-" + label if label else "")


def version_base(lock):
    return product_version(lock).split("-", 1)[0]


if __name__ == "__main__":
    print(product_version(json.loads(Path(__file__).with_name("versions.lock.json").read_bytes())))
