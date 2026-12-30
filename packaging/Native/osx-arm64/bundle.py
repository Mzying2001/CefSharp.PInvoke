"""Create a signed app from a published .NET host and the matching macOS CEF payload."""

import hashlib
import json
from pathlib import Path
import plistlib
import shutil
import struct
import subprocess
import sys
import tarfile
import tempfile
import uuid

FRAMEWORK = "Chromium Embedded Framework.framework"
HELPER_ROLES = {"": "", " (Alerts)": ".alerts", " (GPU)": ".gpu", " (Plugin)": ".plugin", " (Renderer)": ".renderer"}


def write_plist(contents, name, identifier, helper=False):
    values = dict(CFBundleExecutable=name, CFBundleName=name, CFBundleDisplayName=name,
                  CFBundleIdentifier=identifier, CFBundlePackageType="APPL", CFBundleVersion="1",
                  CFBundleShortVersionString="1.0", NSHighResolutionCapable=True)
    if helper:
        values["LSBackgroundOnly"] = True
    else:
        values["NSPrincipalClass"] = "CefSharpApplication"
    with (contents / "Info.plist").open("wb") as stream:
        plistlib.dump(values, stream)


def sign_bundle(bundle):
    for library in (bundle / "Contents" / "MacOS").glob("*.dylib"):
        subprocess.run(["codesign", "--force", "--sign", "-", library], check=True)
    subprocess.run(["codesign", "--force", "--sign", "-", bundle], check=True)


def set_apphost_uuid(executable, identifier):
    # Single-file publishes start from the same SDK Mach-O. Give each bundle a distinct build UUID.
    with executable.open("r+b") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
        stream.seek(0)
        header = stream.read(32)
        magic, cpu_type = struct.unpack_from("<II", header)
        if (magic, cpu_type) != (0xFEEDFACF, 0x0100000C):
            raise ValueError(f"Expected a thin arm64 Mach-O: {executable}")
        count, commands_size = struct.unpack_from("<II", header, 16)
        commands = stream.read(commands_size)
        identity = uuid.uuid5(uuid.NAMESPACE_OID, f"{identifier}:{digest}")
        offset = 0
        for _ in range(count):
            command, length = struct.unpack_from("<II", commands, offset)
            if length < 8 or offset + length > len(commands):
                raise ValueError(f"Invalid Mach-O load command: {executable}")
            if command == 0x1B and length == 24:
                stream.seek(32 + offset + 8)
                stream.write(identity.bytes)
                return str(identity)
            offset += length
    raise ValueError(f"Missing Mach-O LC_UUID: {executable}")


def stage_sidecars(contents, name):
    resources = contents / "Resources"
    resources.mkdir()
    # codesign treats regular files in MacOS as nested code. Keep .NET sidecars
    # in Resources and preserve their apphost-relative names with internal links.
    for item in (contents / "MacOS").iterdir():
        if item.name == name or item.suffix == ".dylib" or item.is_symlink():
            continue
        item.rename(resources / item.name)
        item.symlink_to(Path("../Resources") / item.name)
    return resources


def assemble_bundle(run, native, main_publish, helper_publish, name, portable, bridge):
    app = run / f"{name}.app"
    contents = app / "Contents"
    main = contents / "MacOS"
    contents.mkdir(parents=True)
    shutil.copytree(main_publish, main, symlinks=True, ignore=shutil.ignore_patterns(app.name))
    resources = stage_sidecars(contents, name)
    identifier = "org.cefsharp.pinvoke." + name.lower()
    write_plist(contents, name, identifier)
    identities = {identifier: set_apphost_uuid(main / name, identifier)} if portable else {}
    framework_root = contents / "Frameworks"
    framework_root.mkdir()
    source = native / "Release" / FRAMEWORK
    framework = framework_root / FRAMEWORK
    if (source / "Versions").exists():
        shutil.copytree(source, framework, symlinks=True)
    else:
        version = framework / "Versions" / "A"
        shutil.copytree(source, version, symlinks=True)
        (framework / "Versions" / "Current").symlink_to("A")
        for child in version.iterdir():
            (framework / child.name).symlink_to(Path("Versions/Current") / child.name)

    for suffix, plist_suffix in HELPER_ROLES.items():
        helper_name = f"{name} Helper{suffix}"
        helper = framework_root / f"{helper_name}.app"
        helper_contents = helper / "Contents"
        helper_executables = helper_contents / "MacOS"
        helper_contents.mkdir(parents=True)
        shutil.copytree(helper_publish, helper_executables, symlinks=True)
        if helper_publish == main_publish:
            # The managed test apphost also handles subprocess roles. Common needs
            # an on-disk assembly location during its module initializer.
            (helper_executables / name).rename(helper_executables / helper_name)
            stage_sidecars(helper_contents, helper_name)
        else:
            (helper_executables / "Backend.Subprocess").rename(helper_executables / helper_name)
        helper_id = identifier + ".helper" + plist_suffix
        write_plist(helper_contents, helper_name, helper_id, helper=True)
        if portable:
            identities[helper_id] = set_apphost_uuid(helper_executables / helper_name, helper_id)
        sign_bundle(helper)
        subprocess.run(["codesign", "--verify", "--strict", helper], check=True)
    if (native / "licenses").exists():
        shutil.copytree(native / "licenses", contents / "Resources/licenses")
    shutil.copy2(bridge, main)
    # .NET resolves the entry DLL symlink and probes for native imports beside it.
    if (resources / f"{name}.dll").is_file():
        for library in main.glob("*.dylib"):
            (resources / library.name).symlink_to(Path("../MacOS") / library.name)
    sign_bundle(app)
    subprocess.run(["codesign", "--verify", "--strict", app], check=True)
    link = framework / "Versions" / "Current"
    if not link.is_symlink() or not (link / FRAMEWORK.removesuffix(".framework")).is_file():
        raise ValueError(f"Invalid framework version symlink in {app}.")
    if identities:
        (run / "bundle-identities.json").write_text(json.dumps(identities, indent=2) + "\n")
    return main / name


def deploy(publish, name):
    # Extract outside the publish tree so repeated publishes cannot nest old bundles.
    payload = Path(__file__).resolve().parent / "bundle.tar"
    destination = publish / f"{name}.app"
    with tempfile.TemporaryDirectory(dir=publish.parent) as directory:
        staging = Path(directory)
        with tarfile.open(payload) as contents:
            contents.extractall(staging, filter="data")
        assemble_bundle(staging, staging, publish, staging / "helper", name, True,
                        staging / "libBackend.AppKit.dylib")
        if destination.exists():
            with (destination / "Contents/Info.plist").open("rb") as stream:
                if plistlib.load(stream)["CFBundleIdentifier"] != "org.cefsharp.pinvoke." + name.lower():
                    raise ValueError(f"Refusing to replace an unrelated bundle at {destination}")
            destination.rename(staging / "previous.app")
        try:
            (staging / destination.name).rename(destination)
        except OSError:
            if (staging / "previous.app").exists():
                (staging / "previous.app").rename(destination)
            raise


if __name__ == "__main__":
    deploy(Path(sys.argv[1]).resolve(), sys.argv[2])
