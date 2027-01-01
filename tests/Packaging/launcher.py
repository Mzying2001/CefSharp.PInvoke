"""Independent PE checks for Windows sandbox launchers."""

import hashlib
import json
import struct
import sys
import zlib
from pathlib import Path


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def pe(path):
    data = Path(path).read_bytes()
    u16 = lambda p: struct.unpack_from("<H", data, p)[0]
    u32 = lambda p: struct.unpack_from("<I", data, p)[0]
    header = u32(60)
    optional = header + 24
    sections = optional + u16(header + 20)
    directory = optional + (112 if u16(optional) == 523 else 96)
    # A resource resize changes SizeOfInitializedData, SizeOfImage, the resource
    # size and the relocation RVA. All other header bytes must stay identical.
    headers = bytearray(data[:sections])
    for offset in (optional + 8, optional + 56, directory + 20, directory + 40):
        struct.pack_into("<I", headers, offset, 0)
    resources = {}
    content = {}

    def name(offset):
        if offset < 2**31:
            return offset
        pos = root + (offset & 0x7fffffff)
        return data[pos + 2:pos + 2 + 2 * u16(pos)].decode("utf-16le")

    def walk(pos, keys):
        require(len(keys) < 3, "Malformed resource tree")
        for i in range(u16(pos + 12) + u16(pos + 14)):
            key, offset = struct.unpack_from("<II", data, pos + 16 + i * 8)
            entry = keys + (name(key),)
            if offset >= 2**31:
                walk(root + (offset & 0x7fffffff), entry)
            else:
                rva, size = struct.unpack_from("<II", data, root + offset)
                start = root + rva - u32(directory + 16)
                require(len(entry) == 3 and entry not in resources, "Invalid resource")
                resources[entry] = data[start:start + size]

    for i in range(u16(header + 6)):
        pos = sections + i * 40
        key = data[pos:pos + 8].rstrip(b"\0")
        require(key not in content, "Duplicate PE section")
        size, rva, raw, start = struct.unpack_from("<IIII", data, pos + 8)
        if key == b".rsrc":
            content[key] = (rva, u32(pos + 36))
            root = start + u32(directory + 16) - rva
            walk(root, ())
        else:
            # UpdateResource moves the trailing relocation section when .rsrc changes size.
            if key == b".reloc":
                require((rva, size) == struct.unpack_from("<II", data, directory + 40), "Wrong relocation directory")
                rva = 0
            content[key] = (rva, size, u32(pos + 36), data[start:start + raw])
    return (headers, content), resources


def version(data, start=0):
    size, length, kind = struct.unpack_from("<HHH", data, start)
    pos = start + 6
    while data[pos:pos + 2] != b"\0\0":
        require(pos < start + size, "Bad version key")
        pos += 2
    key = data[start + 6:pos].decode("utf-16le")
    pos = (pos + 5) & ~3
    end = pos + length * (2 if kind else 1)
    value = data[pos:end]
    if kind:
        value = value.decode("utf-16le").rstrip("\0")
    children = {}
    pos = (end + 3) & ~3
    while pos < start + size:
        name, node = version(data, pos)
        require(name not in children, "Duplicate version node")
        children[name] = node
        pos = (pos + struct.unpack_from("<H", data, pos)[0] + 3) & ~3
    return key, (value, children)


def icons(resources):
    images = {}
    for key, group in resources.items():
        if key[0] != 14:
            continue
        count = struct.unpack_from("<H", group, 4)[0]
        require(len(group) == 6 + 14 * count, "Bad icon group length")
        images[key] = []
        for i in range(count):
            pos = 6 + i * 14
            size, index = struct.unpack_from("<IH", group, pos + 8)
            image = resources[3, index, key[2]]
            require(len(image) == size, "Bad icon length")
            images[key].append((group[pos:pos + 12], image))
    return images


def verify_launcher(template, executable, assembly, icon=None):
    lock = Path(__file__).resolve().parents[2] / "eng/pinvoke/versions.lock.json"
    data = template.read_bytes()
    machine = struct.unpack_from("<H", data, struct.unpack_from("<I", data, 60)[0] + 4)[0]
    rid = {0x14c: "win-x86", 0x8664: "win-x64", 0xaa64: "win-arm64"}[machine]
    require(template.parent.parent.name == rid, f"Launcher machine {rid} does not match {template}")
    pinned = json.loads(lock.read_text())["cef"]["distributions"][rid]["bootstrapSha256"]
    digest = hashlib.sha256(template.read_bytes()).hexdigest()
    require(digest == pinned[template.name], "Unexpected launcher template")
    original, before = pe(template)
    actual, after = pe(executable)
    require(original == actual, "Launcher code, imports, subsystem or entry point changed")
    allowed = {3, 14, 16} if icon else {16}
    unchanged = lambda r: {k: v for k, v in r.items() if k[0] not in allowed}
    require(unchanged(before) == unchanged(after), "Unexpected launcher resource change")
    versions = {k for k in before if k[0] == 16}
    require(versions and versions == {k for k in after if k[0] == 16}, "Wrong version resources")
    managed = pe(assembly)[1]
    fixed, source = version(next(v for k, v in managed.items() if k[0] == 16))[1]
    fields = next(iter(source["StringFileInfo"][1].values()))[1]
    expected = {k: fields.get(k, ("",))[0] for k in ("FileDescription", "ProductName", "FileVersion",
                "ProductVersion", "CompanyName", "LegalTrademarks", "Comments", "LegalCopyright")}
    expected = {k: v if v.strip() else "" for k, v in expected.items()}
    expected.update(OriginalFilename=executable.name, InternalName=executable.stem)
    for key in versions:
        old, info = version(before[key])[1]
        new, result = version(after[key])[1]
        require(new == old[:8] + fixed[8:24] + old[24:], "Wrong fixed version")
        require(info["VarFileInfo"] == result["VarFileInfo"], "Wrong version translations")
        tables = result["StringFileInfo"][1]
        require(tables.keys() == info["StringFileInfo"][1].keys(), "Missing language")
        for _, values in tables.values():
            require({k: v[0] for k, v in values.items()} == expected, f"Wrong launcher identity: {values}")
    if icon:
        data = Path(icon).read_bytes()
        images = []
        for i in range(struct.unpack_from("<H", data, 4)[0]):
            pos = 6 + i * 16
            size, offset = struct.unpack_from("<II", data, pos + 8)
            images.append((data[pos:pos + 12], data[offset:offset + size]))
        groups = icons(after)
        require(groups.keys() == icons(before).keys() and all(g == images for g in groups.values())
                and sum(k[0] == 3 for k in after) == len(images), "Wrong ApplicationIcon")
    return digest


def fixture(path):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    directory = struct.pack("<HHH", 0, 1, 2)
    images = b""
    for size in (16, 256):
        image = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
        image += chunk(b"IDAT", zlib.compress((b"\0" + b"\x10\xc0\xff\x80" * size) * size)) + chunk(b"IEND", b"")
        directory += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(image), 38 + len(images))
        images += image
    path.write_bytes(directory + images)


if __name__ == "__main__":
    if sys.argv[1] == "--fixture":
        fixture(Path(sys.argv[2]))
    else:
        print(verify_launcher(*map(Path, sys.argv[1:])))
