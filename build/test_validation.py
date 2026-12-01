"""Regression checks for release metadata and the two packaged artifacts."""
from copy import deepcopy
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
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


if __name__ == "__main__":
    if sys.argv[1:2] == ["symbols"]:
        symbol_controls(Path(sys.argv[2]), "--local-iconless" in sys.argv[3:])
    else:
        unittest.main()
