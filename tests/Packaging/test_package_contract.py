import io
import sys
import tarfile
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
import package_contract as contract


class PackageTests(unittest.TestCase):
    def test_package_icon(self):
        icon = contract.PACKAGE_ICON
        metadata = ET.fromstring(f"<metadata><icon>{icon.name}</icon></metadata>")
        with tempfile.TemporaryDirectory() as tmp, ZipFile(Path(tmp) / "test.nupkg", "w") as archive:
            with self.assertRaisesRegex(ValueError, "icon"):
                contract.check_icon(archive, metadata)
            archive.writestr(icon.name, icon.read_bytes())
            contract.check_icon(archive, metadata)
            with self.assertRaisesRegex(ValueError, "icon"):
                contract.check_icon(archive, ET.fromstring("<metadata/>"))

    def test_missing_member(self):
        with self.assertRaisesRegex(ValueError, "Initialize"):
            contract.check_surface(["Cef::Initialize()"], ["Cef::Initialize(Int32)"], "Runtime")

    def test_wrong_protocol(self):
        with self.assertRaisesRegex(ValueError, "protocol 3"):
            contract.check_surface(["protocol 3"], ["protocol 2"], "Backend.Ipc")

    def test_macos_bundle_notices(self):
        component = "Native.osx-arm64"
        package_id = contract.PREFIX + component
        icon = contract.PACKAGE_ICON
        for complete in (True, False):
            with self.subTest(complete=complete), tempfile.TemporaryDirectory() as tmp:
                package = Path(tmp) / "native.nupkg"
                data = io.BytesIO()
                with tarfile.open(fileobj=data, mode="w") as bundle:
                    for name in ("CEF-CREDITS.html", "CEF-LICENSE.txt", "CefSharp-LICENSE.txt"):
                        if complete or name != "CEF-LICENSE.txt":
                            bundle.addfile(tarfile.TarInfo("licenses/" + name))
                with ZipFile(package, "w") as archive:
                    archive.writestr(package_id + ".nuspec", f"""<package><metadata>
                        <id>{package_id}</id><version>1</version>
                        <license>LICENSE</license><icon>{icon.name}</icon></metadata></package>""")
                    archive.writestr("LICENSE", "license")
                    archive.writestr(icon.name, icon.read_bytes())
                    archive.writestr(f"buildTransitive/net8.0/{package_id}.targets", "<Project/>")
                    archive.writestr("tools/osx-arm64/bundle.tar", data.getvalue())
                if complete:
                    contract.check_archive(package, component, "1")
                else:
                    with self.assertRaisesRegex(ValueError, "CEF-LICENSE"):
                        contract.check_archive(package, component, "1")

    def test_archive(self):
        for version, dependency, failure in [("2", "1", "identity"), ("1", "2", "dependencies"),
                                             ("1", "1", "SHA256")]:
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as tmp:
                package = Path(tmp) / "test.nupkg"
                with ZipFile(package, "w") as archive:
                    archive.writestr("CefSharp.PInvoke.Wpf.nuspec", f"""<package><metadata>
                        <id>CefSharp.PInvoke.Wpf</id><version>{version}</version>
                        <license>LICENSE</license><icon>{contract.PACKAGE_ICON.name}</icon>
                        <dependencies><group targetFramework="net8.0-windows7.0">
                        <dependency id="CefSharp.PInvoke.Common" version="[{dependency}]" />
                        </group></dependencies>
                        <frameworkReferences><group targetFramework="net8.0-windows7.0">
                        <frameworkReference name="Microsoft.WindowsDesktop.App.WPF" />
                        </group></frameworkReferences></metadata></package>""")
                    archive.writestr("LICENSE", "license")
                    archive.writestr(contract.PACKAGE_ICON.name, contract.PACKAGE_ICON.read_bytes())
                    for group in ("lib", "ref"):
                        archive.writestr(f"{group}/net8.0-windows7.0/CefSharp.Wpf.dll", b"replaced")
                with self.assertRaisesRegex(ValueError, failure):
                    contract.check_archive(package, "Wpf", "1")


if __name__ == "__main__":
    unittest.main()
