"""Regression checks for release metadata and the two packaged artifacts."""
from copy import deepcopy
from datetime import date, timedelta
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


EMPHASIS = ("", "*", "**", "_", "__")


def presentations(phrase):
    """Vary one word boundary at a time, including wraps inside emphasis."""
    for text in (phrase, phrase.title()):
        words = text.split()
        for mark in EMPHASIS:
            yield mark + text + mark
            for i in range(1, len(words)):
                left, right = " ".join(words[:i]), " ".join(words[i:])
                for gap in ("  ", "\t", "\n  ", "\r\n  "):
                    yield mark + left + gap + right + mark
                if mark:
                    yield mark + left + mark + "\n  " + right
                    yield left + " " + mark + right + mark
        if len(words) > 1:
            yield " ".join(f"_{word}_" for word in words)


class ChangelogChecks(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.path = Path(scratch.name) / "CHANGELOG.md"

    def check(self, body, *, tag="v0.1.0", version="0.1.0", heading="## [0.1.0] - 2025-01-01"):
        self.path.write_text(f"## [Unreleased]\n\n{heading}\n\n{body}", encoding="utf-8", newline="")
        v.release_tag(tag, self.path, version)

    def test_publication_status(self):
        for phrase in ("planned", "unreleased", "TBD", "TODO", "not yet published", "unpublished",
                       "not published", "not yet released", "not yet been published", "not yet been released",
                       "pending publication"):
            for notice in presentations(phrase):
                with self.subTest(notice=notice), self.assertRaisesRegex(ValueError, "Finalize the release notes"):
                    self.check("### Added\n- Projects columns.\n- The package is " + notice + ".")

    def test_first_release_history(self):
        for phrase in ("now", "no longer", "previously", "formerly", "used to", "fixed", "fixes", "corrected",
                       "resolved", "addressed", "this removes", "this fixes", "changed from"):
            for marker in presentations(phrase):
                with self.subTest(marker=marker), self.assertRaisesRegex(ValueError, "remediation history"):
                    self.check("### Added\n- " + marker + " an earlier behavior.")

    def test_repairs(self):
        for claim in ("Fixed|an error.", "This release fixed|an error.", "ParquetPrune fixed|an error.",
                      "We fixed|a bug.", "Incorrect row counts were|fixed.", "The error is|fixed.",
                      "Bug fixed|in column projection.", "ParquetPrune fixed|incorrect counts for empty row groups."):
            verb = "Fixed" if claim.startswith("Fixed") else "fixed"
            for mark in EMPHASIS:
                for gap in (" ", "\n  "):
                    text = claim.replace(verb, mark + verb + mark).replace("|", gap)
                    with self.subTest(text=text), self.assertRaisesRegex(ValueError, "remediation history"):
                        self.check("### Added\n- " + text)

    def test_mixed_wording(self):
        for text in ("Fixed-width counts were fixed.", "Supports fixed limits. This fixes a bug.",
                     "Now supports projection.", "Fixed a failure.", "Projects columns. This release fixed an error.",
                     "Supports **fixed**-width columns.\n  Counts: __FIXED__.", "Fixed errors in fixed-size buffers.",
                     "We fixed lengths.", "Fixed-widths.", "This\t**removes** a bug.", "**no**  _longer_ needed."):
            with self.subTest(text=text), self.assertRaisesRegex(ValueError, "remediation history"):
                self.check("### Added\n- Projects columns.\n+ " + text)
        with self.assertRaisesRegex(ValueError, "Finalize the release notes"):
            self.check("### Added\n- The package is **not yet** published.")

    def test_technical_terms(self):
        for noun in ("-width columns", "-size buffers", "-length binary", " limits"):
            for mark in EMPHASIS:
                for gap in (" ", "\n  "):
                    text = f"Supports{gap}{mark}fixed{mark}{noun}."
                    with self.subTest(text=text):
                        self.check("### Added\n- " + text)
        for text in ("Fixed width", "Fixed size", "Fixed length", "Fixed limit", "Fixed\n  limits",
                     "Fixed-width columns", "fixed-limits", "prefixed", "unknown", "fixed_width",
                     "FIXED_LEN_BYTE_ARRAY", "fixed_width_field", "Supports _fixed_ **limits**."):
            with self.subTest(text=text):
                self.check("### Added\n- " + text)

    def test_item_and_section_boundaries(self):
        self.check("### Added\n\n- Projects fixed-width columns\n  in source order.")
        self.check("### Added\n- Projects [columns](README.md).\n  In source order.\n* not yet\n+ published.")
        self.check("### Added\n- No\n- longer\n- not yet\n## [0.0.1] - 2024-01-01\n### Fixed\n- published. Now fixed.")
        self.check("### Added\n- Projects columns.\n## [Unreleased]\n- Planned changes.")
        self.check("### Added\n- Projects columns. <!-- TBD -->", heading=(
            "- Planned changes.\n<!--\n## [0.1.0] - Planned\n-->\n## [0.1.0] - 2025-01-01"))
        with self.assertRaisesRegex(ValueError, "remediation history"):
            self.check("### Added\n- Projects columns.\n<!--\n## [0.0.1]\n-->\n- Counts were fixed.\n## [0.0.1]")
        with self.assertRaisesRegex(ValueError, "Finalize the release notes"):
            self.check("### Added\n- Projects columns.\n- Not yet\n  published.\n## [Unreleased]")

    def test_first_release_structure(self):
        for body in ("", "<!-- text -->", "### Added", "### Added\n- <!-- TBD -->", "### Added\n- ...",
                     "### Added\n- Items.\n-", "### Added\n- Items.\n* !!!", "### Added\n- Items.\n+ __",
                     "### Added\nIntroduction\n- Items.", "- Items.", "### Fixed\n- Items.",
                     "### Added\n- Items.\n### Added\n- More.", "### Added\n- Items.\n### Fixed\n- More.",
                     "### Added\n- Items.\n#### Details\n- More."):
            with self.subTest(body=body), self.assertRaises(ValueError):
                self.check(body)

    def test_later_release(self):
        args = dict(tag="v0.2.0", version="0.2.0", heading="## [0.2.0] - 2025-01-01")
        self.check("### Fixed\n- Incorrect row counts were fixed.", **args)
        for text in ("- Not yet\n  published.", "Pending\t**publication**.", "### __Unreleased__"):
            with self.subTest(text=text), self.assertRaisesRegex(ValueError, "Finalize the release notes"):
                self.check("### Fixed\n" + text, **args)

    def test_identity_and_date(self):
        body = "### Added\n- Projects columns."
        self.check(body, heading=f"## [0.1.0] - {date.today()}")
        for tag in ("0.1.0", "v0.1.0-rc1", "v0.01.0", "v0.2.0"):
            with self.subTest(tag=tag), self.assertRaisesRegex(ValueError, "Tag and project"):
                self.check(body, tag=tag)
        with self.assertRaisesRegex(ValueError, "Tag and project"):
            self.check(body, version="0.2.0")
        with self.assertRaisesRegex(ValueError, "Tag and project"):
            self.check(body, tag="v0.01.0", version="0.01.0", heading="## [0.01.0] - 2025-01-01")
        for heading in ("", "## [0.2.0] - 2025-01-01", "### [0.1.0] - 2025-01-01",
                        "## [0.1.0] - 2025-01-01\n## [0.1.0] - 2025-01-01"):
            with self.subTest(heading=heading), self.assertRaisesRegex(ValueError, "one entry"):
                self.check(body, heading=heading)
        for suffix in ("", " - Planned", " - 2025-1-01", " - 2025-02-30", f" - {date.today() + timedelta(days=1)}"):
            with self.subTest(suffix=suffix), self.assertRaises(ValueError):
                self.check(body, heading="## [0.1.0]" + suffix)


class ReleaseChecks(unittest.TestCase):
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
        changelog = root / "CHANGELOG.md"
        notes = f"## [{v.VERSION}] - 2025-01-01\n\n### Added\n\n- Projects columns."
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

        with patch.object(v, "ROOT", root), patch.object(v, "build_packages", side_effect=use_built_packages) as build:
            tag = "v" + v.VERSION
            readme.write_text(ready, encoding="utf-8")
            invalid = [("The package is not yet\n  published.", "Finalize the release notes")]
            if v.VERSION == "0.1.0":
                invalid.append(("Incorrect row counts were fixed.", "remediation history"))
            for bullet, diagnostic in invalid:
                changelog.write_text(notes + "\n- " + bullet, encoding="utf-8")
                with case.assertRaisesRegex(ValueError, diagnostic):
                    v.validate(False, tag)
            changelog.write_text(notes, encoding="utf-8")
            with case.assertRaisesRegex(ValueError, "standard archive"):
                v.validate(True, tag)
            build.assert_not_called()
            case.assertFalse((root / "artifacts").exists())

            for name, marker in markers.items():
                for source in ("Root", "Packed"):
                    build.reset_mock()
                    packed_marker = marker if source == "Packed" else None
                    readme.write_text(ready + (marker if source == "Root" else ""), encoding="utf-8")
                    with case.assertRaisesRegex(ValueError, f"{source} README contains the unreleased {name}"):
                        v.validate(False, tag)
                    case.assertEqual(build.call_count, 1 if source == "Packed" else 0)
                    case.assertFalse(staged.exists(), "A rejected release staged artifacts.")
            packed_marker = None
            build.reset_mock()
            readme.write_text("# ParquetPrune\n", encoding="utf-8")
            with case.assertRaisesRegex(ValueError, "Root README needs the ## Install heading"):
                v.validate(False, tag)
            build.assert_not_called()
            case.assertFalse(staged.exists())
            readme.write_text(ready, encoding="utf-8")
            v.validate(False, tag)
            for name in (v.PACKAGE, v.SYMBOLS):
                case.assertEqual((staged / name).read_bytes(), (directory / name).read_bytes())

            changelog.write_text(notes.replace("2025-01-01", "Planned"), encoding="utf-8")
            readme.write_text("\n\n".join(markers.values()), encoding="utf-8")
            build.reset_mock()
            v.validate(False, None)
            build.assert_called_once()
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
