"""Synthetic tests only. No real game or iOS binaries are read."""
import configparser
import io
from pathlib import Path
import plistlib
import struct
import unittest
import xml.etree.ElementTree as ET
import zipfile

from probe_package import APP, BUNDLE, inspect_ipa


def settings(name):
    config = configparser.ConfigParser(interpolation=None)
    # project.godot has a top-level config_version before the first section.
    text = (Path(__file__).resolve().parent / "probe" / name).read_text(encoding="utf-8")
    config.read_string("[root]\n" + text)
    return config


class ExportSettingsTests(unittest.TestCase):
    def test_base_icon(self):
        icon = '"res://TouchProbe.svg"'
        self.assertEqual(settings("project.godot")["application"].get("config/icon"), icon)
        preset = settings("export_presets.cfg")["preset.0.options"]
        self.assertEqual(preset.get("icons/icon_1024x1024"), icon)
        root = ET.parse(Path(__file__).resolve().parent / "probe" / "TouchProbe.svg").getroot()
        self.assertEqual(root.tag, "{http://www.w3.org/2000/svg}svg")
        self.assertEqual((root.get("width"), root.get("height")), ("1024", "1024"))
        self.assertEqual(root.get("viewBox"), "0 0 1024 1024")

    def test_preset_fields(self):
        preset = settings("export_presets.cfg")["preset.0"]
        expected = {"name": '"iPad"', "platform": '"iOS"', "export_filter": '"all_resources"',
                    "include_filter": '""', "exclude_filter": '"*.md"'}
        for key, value in expected.items():
            with self.subTest(key=key):
                self.assertEqual(preset.get(key), value, f"Check preset.0/{key}")

    def test_mobile_texture_import(self):
        rendering = settings("project.godot")["rendering"]
        self.assertEqual(rendering.get("textures/vram_compression/import_etc2_astc"), "true",
                         "Enable ETC2/ASTC before exporting for iOS")

    def test_project_only_export(self):
        options = settings("export_presets.cfg")["preset.0.options"]
        self.assertEqual(options["application/export_project_only"], "true")
        self.assertEqual(options["application/app_store_team_id"], '"0000000000"')
        self.assertEqual(options["application/bundle_identifier"], f'"{BUNDLE}"')
        self.assertEqual(options["application/targeted_device_family"], "1")
        self.assertEqual(options["application/min_ios_version"], '"16.0"')
        self.assertEqual(options["architectures/arm64"], "true")


def example(platform=2, engine=1, family=2, extra=None, short=False):
    data = io.BytesIO()
    binary = struct.pack("<14I", 0xfeedfacf, 0x0100000c, 0, 2, 1, 24, 0, 0,
                         50, 24, platform, 16 << 16, 0, 0)
    info = dict(CFBundleIdentifier=BUNDLE, CFBundleExecutable="TouchProbe",
                CFBundlePackageType="APPL", UIDeviceFamily=[family], MinimumOSVersion="16.0")
    with zipfile.ZipFile(data, "w") as z:
        z.writestr(APP + "Info.plist", plistlib.dumps(info))
        z.writestr(APP + "TouchProbe", binary[:-1] if short else binary)
        z.writestr(APP + "TouchProbe.pck", struct.pack("<4s4I", b"GDPC", 3, 4, 5, engine))
        if extra:
            z.writestr(APP + extra, b"fixture")
    return data


class PackageTests(unittest.TestCase):
    def test_ipad(self):
        self.assertEqual(inspect_ipa(example())["CFBundleIdentifier"], "app.airspire.touchprobe")

    def test_reject_invalid(self):
        for changes in [dict(platform=7), dict(engine=2), dict(family=1), dict(short=True),
                        dict(extra="other.dll"), dict(extra="embedded.mobileprovision"),
                        dict(extra="../outside"), dict(extra="info.PLIST")]:
            with self.subTest(**changes), self.assertRaises(ValueError):
                inspect_ipa(example(**changes))
