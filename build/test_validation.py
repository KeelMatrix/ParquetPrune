"""Regression checks for release metadata and the two packaged artifacts."""
from copy import deepcopy
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import warnings
import xml.etree.ElementTree as ET
from zipfile import ZipFile

import validate as v


class ReleaseChecks(unittest.TestCase):
    def test_release_notes(self):
        with tempfile.TemporaryDirectory() as scratch:
            path = Path(scratch) / "CHANGELOG.md"
            def notes(body, date="2025-01-01", version="0.1.0"):
                path.write_text(f"## [Unreleased]\n\n## [{version}] - {date}\n\n" + body, encoding="utf-8")
            notes("### Added\n\n- Projects fixed-width columns\n  in source order.")
            v.release_tag("v0.1.0", path, "0.1.0")
            for body in ("", "### Added", "### Added\n- ", "### Added\n- ...", "### Fixed\n- Some text",
                         "### Added\n- Projects columns.\n### Fixed\n- Some text", "### Added\n- TBD"):
                with self.subTest(body=body), self.assertRaises(ValueError):
                    notes(body)
                    v.release_tag("v0.1.0", path, "0.1.0")
            for marker in ("Now supports", "No longer", "Previously", "Formerly", "Used to", "Fixed a failure",
                           "Fixes", "Corrected", "Resolved", "Addressed", "This removes", "This fixes", "Changed from"):
                with self.subTest(marker=marker), self.assertRaises(ValueError):
                    notes("### Added\n- " + marker + " an earlier behavior.")
                    v.release_tag("v0.1.0", path, "0.1.0")
            for emphasis in ("", "*", "**", "_", "__"):
                for prefix in ("", "This release "):
                    for separator in (" ", "\n  "):
                        with self.subTest(emphasis=emphasis, prefix=prefix, separator=separator), self.assertRaises(ValueError):
                            notes(f"### Added\n- {prefix}{emphasis}Fixed{emphasis}{separator}an error in row counts.")
                            v.release_tag("v0.1.0", path, "0.1.0")
            for feature in ("fixed-width columns", "fixed-size buffers", "fixed-length binary", "fixed limits"):
                notes(f"### Added\n- Supports {feature}.")
                v.release_tag("v0.1.0", path, "0.1.0")
            for date, version, tag in (("Planned", "0.1.0", "v0.1.0"), ("2099-01-01", "0.1.0", "v0.1.0"),
                                       ("2025-02-30", "0.1.0", "v0.1.0"), ("2025-01-01", "0.2.0", "v0.1.0"),
                                       ("2025-01-01", "0.1.0", "v0.2.0")):
                with self.subTest(date=date, version=version, tag=tag), self.assertRaises(ValueError):
                    notes("### Added\n- Projects columns.", date, version)
                    v.release_tag(tag, path, "0.1.0")

    def test_catalog(self):
        public, primary = "keelmatrix-public-product", "keelmatrix-primary"
        manifest = v.catalog()
        project = dict(PackageId=v.PRODUCT, PackageTags=f"{public};{primary}",
                       RepositoryUrl=v.REPOSITORY, RepositoryType="git", PackageProjectUrl=v.REPOSITORY)
        v.check_catalog([project], manifest)
        for tags in ([public], [primary], [public, primary, "keelmatrix-component"],
                     [public, primary, "keelmatrix-internal-package"], [public, "keelmatrix-component"],
                     ["keelmatrix-internal-package", primary]):
            with self.subTest(tags=tags), self.assertRaises(ValueError):
                v.check_catalog([{**project, "PackageTags": ";".join(tags)}], manifest)
        for key in ("RepositoryUrl", "RepositoryType", "PackageProjectUrl", "PackageId"):
            with self.subTest(key=key), self.assertRaises(ValueError):
                v.check_catalog([{**project, key: "unrelated"}], manifest)
        for projects in ([], [project, project], [project, {**project, "PackageId": "foreign"}]):
            with self.assertRaises(ValueError):
                v.check_catalog(projects, manifest)
        for remove in (False, True):
            changed = deepcopy(manifest)
            if remove:
                del changed["packages"][v.PRODUCT]
            else:
                changed["packages"]["foreign"] = {"visibility": "public-product", "role": "component"}
            with self.assertRaises(ValueError):
                v.check_catalog([project], changed)


def symbol_controls(directory, iconless):
    # Exercise the same archive inspector used by both workflow entry points.
    # Keep the validated originals intact, using a scratch copy for each negative control.
    from contextlib import redirect_stdout
    import io
    with tempfile.TemporaryDirectory() as scratch:
        feed = Path(scratch)
        shutil.copyfile(directory / v.PACKAGE, feed / v.PACKAGE)
        with ZipFile(directory / v.SYMBOLS) as src:
            original = {name: src.read(name) for name in src.namelist()}
        def rejected(entries, expected):
            with warnings.catch_warnings(), ZipFile(feed / v.SYMBOLS, "w") as archive:
                warnings.simplefilter("ignore", UserWarning)
                for name, value in entries:
                    archive.writestr(name, value)
            try:
                with redirect_stdout(io.StringIO()):
                    v.inspect_packages(feed, iconless)
            except expected:
                return
            raise AssertionError("Invalid symbols passed archive validation.")

        for name in original:
            rejected(((k, b) for k, b in original.items() if k != name), ValueError)
            rejected([*original.items(), (name, original[name])], ValueError)
        rejected([*original.items(), ("extra", b"")], ValueError)
        spec = v.PRODUCT + ".nuspec"
        for key in ("id", "version", "type", "url", "commit"):
            xml = ET.fromstring(original[spec])
            metadata = xml.find("{*}metadata")
            if key in ("id", "version"):
                metadata.find("{*}" + key).text = "other"
            else:
                metadata.find("{*}repository").set(key, "other")
            rejected({**original, spec: ET.tostring(xml)}.items(), ValueError)
        pdb = "lib/net10.0/" + v.PRODUCT + ".pdb"
        rejected({**original, pdb: v.TEST_DLL.with_suffix(".pdb").read_bytes()}.items(), subprocess.CalledProcessError)
        rejected({**original, pdb: original[pdb] + b"trailing content"}.items(), subprocess.CalledProcessError)
    print("Archive completeness, source identity and unrelated portable PDB controls passed.", flush=True)


def release_readme_controls(directory):
    markers = {
        "notice": ("> [!IMPORTANT]\n> This project is currently under active development and has not yet\n"
                   "> been released. The NuGet package is not available at this time.\n"
                   "> Installation instructions are provided in anticipation of the first\n> public release."),
        "badge": "![Status: Unreleased](https://img.shields.io/badge/Status-Unreleased-yellow)",
        "heading": "## Installation (Coming Soon)",
    }
    case = unittest.TestCase()
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        (root / "CHANGELOG.md").write_text(f"## [{v.VERSION}] - 2025-01-01\n\n### Added\n\n- Projects columns.",
                                           encoding="utf-8")
        readme = root / "README.md"
        ready = ("# ParquetPrune\n\n> [!IMPORTANT]\n> Use separate streams.\n\n## Install\n\n"
                 f"```sh\ndotnet add package {v.PRODUCT} --version {v.VERSION}\n```\n")
        staged = root / "artifacts/packages"
        packed_marker = None

        # Reuse the real build output. Exercise validate() from its tag checks to
        # the artifact handoff without rebuilding the library for every variation.
        def use_built_packages(feed, temp, iconless):
            feed.mkdir()
            shutil.copyfile(directory / v.SYMBOLS, feed / v.SYMBOLS)
            if packed_marker is None:
                shutil.copyfile(directory / v.PACKAGE, feed / v.PACKAGE)
                return
            with ZipFile(directory / v.PACKAGE) as src, ZipFile(feed / v.PACKAGE, "w") as dst:
                for entry in src.infolist():
                    data = src.read(entry)
                    if entry.filename == "README.md":
                        data += ("\n" + packed_marker + "\n").encode("utf-8")
                    dst.writestr(entry, data)

        with patch.object(v, "ROOT", root), patch.object(v, "build_packages", use_built_packages):
            tag = "v" + v.VERSION
            for name, marker in markers.items():
                for source in ("Root", "Packed"):
                    packed_marker = marker if source == "Packed" else None
                    readme.write_text(ready + (marker if source == "Root" else ""), encoding="utf-8")
                    with case.assertRaisesRegex(ValueError, f"{source} README contains the unreleased {name}"):
                        v.validate(False, tag)
                    case.assertFalse(staged.exists(), "A rejected release staged artifacts.")
            packed_marker = None
            readme.write_text("# ParquetPrune\n", encoding="utf-8")
            with case.assertRaisesRegex(ValueError, "Root README needs the ## Install heading"):
                v.validate(False, tag)
            readme.write_text(ready, encoding="utf-8")
            v.validate(False, tag)
            for name in (v.PACKAGE, v.SYMBOLS):
                case.assertEqual((staged / name).read_bytes(), (directory / name).read_bytes())
    print("Each marker blocked the release on either README. Finalized inputs staged the original archives.", flush=True)


if __name__ == "__main__":
    if sys.argv[1:2] in (["symbols"], ["packages"]):
        directory = Path(sys.argv[2])
        iconless = "--local-iconless" in sys.argv[3:]
        symbol_controls(directory, iconless)
        if sys.argv[1] == "packages" and not iconless:
            release_readme_controls(directory)
    else:
        unittest.main()
