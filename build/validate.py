"""Run local Release validation and install the resulting archive into an isolated consumer."""
import argparse
from datetime import date
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from zipfile import ZipFile

import pyarrow.parquet as pq

ROOT = Path(__file__).resolve().parents[1]
PRODUCT = "KeelMatrix.ParquetPrune"
REPOSITORY = "https://github.com/KeelMatrix/ParquetPrune"
PROJECT = ROOT / "src" / PRODUCT / (PRODUCT + ".csproj")
TEST = ROOT / "tests/Projection.Tests"
TEST_DLL = TEST / "bin/Release/net10.0/Projection.Tests.dll"
VERSION = ET.parse(PROJECT).findtext(".//Version")
STEM = f"{PRODUCT}.{VERSION}"
PACKAGE = STEM + ".nupkg"
SYMBOLS = STEM + ".snupkg"


def call(*args, cwd=ROOT, env=None, capture=False, timeout=600):
    started = time.monotonic()
    result = subprocess.run(list(map(str, args)), check=True, text=True, cwd=cwd, env=env,
                            stdout=subprocess.PIPE if capture else None, timeout=timeout)
    print(f"{args[0]} {str(args[1]) if len(args) > 1 else ''} [{time.monotonic() - started:.2f}s]", flush=True)
    return (result.stdout or "").strip()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def finalized_readme(text, source, *, root=False):
    # Markdown block quotes can wrap the same notice across multiple lines.
    plain = " ".join(re.sub(r"(?m)^[ \t]*>[ \t]?", "", text).split()).casefold()
    for marker, wording in (
        ("notice", "this project is currently under active development and has not yet been released"),
        ("notice", "the nuget package is not available at this time"),
        ("notice", "installation instructions are provided in anticipation of the first public release"),
        ("badge", "status-unreleased-yellow"),
        ("badge", "status: unreleased"),
        ("heading", "installation (coming soon)"),
    ):
        require(wording not in plain, f"{source} contains the unreleased {marker}.")
    if root:
        require("## Install" in (line.rstrip() for line in text.splitlines()), f"{source} needs the ## Install heading.")


def release_tag(tag, changelog=ROOT / "CHANGELOG.md", version=VERSION):
    require(re.fullmatch(r"v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)", tag) and tag == "v" + version,
            "Tag and project version must match.")
    visible = re.sub(r"<!--.*?-->", "", changelog.read_text(encoding="utf-8"), flags=re.S)
    headings = [line.rstrip() for line in visible.splitlines()]
    target = "## [" + version + "]"
    entries = [i for i, heading in enumerate(headings) if heading == target or heading.startswith(target + " ")]
    require(len(entries) == 1, "The changelog must have one entry for the tag.")
    start = entries[0]
    match = re.fullmatch(re.escape(target) + r" - (\d{4}-\d{2}-\d{2})", headings[start])
    require(match and date.fromisoformat(match[1]) <= date.today(), "Finalize the changelog date before tagging.")
    lines = []
    for line in headings[start + 1:]:
        if re.match(r"^## \[(?:Unreleased|\d+\.\d+\.\d+[^\]]*)\]", line):
            break
        if line:
            lines.append(line.strip())
    require(lines, "Finalize the release notes before tagging.")
    first = version == "0.1.0"
    if first:
        require(lines[0] == "### Added" and len(lines) > 1,
                "The first release needs one Added section containing capability bullets.")
        lines = lines[1:]

    status = (r"\b(planned|unreleased|tbd|todo|unpublished|pending publication|"
              r"not (?:yet )?(?:been )?(?:published|released))\b")
    # Exempt only the technical use, so "fixed-width counts were fixed" still fails.
    history = (r"\b(now|no longer|previously|formerly|used to|fixes|corrected|resolved|addressed|"
               r"this removes|changed from|fixed(?![- ](?:width|size|length|limits?)\b))\b")
    for item in release_items(lines, first):
        require(not re.search(status, item), "Finalize the release notes before tagging.")
        if first:
            require(not re.search(history, item), "Describe first-release capabilities without remediation history.")


def release_items(lines, first):
    # Identify list markers before removing emphasis. A phrase can wrap inside
    # an item but must never continue across a bullet or heading.
    items = []
    for line in lines:
        bullet = re.match(r"^[-*+](?:\s+|$)", line)
        if bullet:
            content = line[bullet.end():]
            if first:
                require(re.search(r"[^\W_]", content), "Each capability bullet needs text.")
            items.append([content])
        elif not items or line.startswith("#"):
            require(not first, "Only capability bullets are allowed under Added.")
            items.append([line])
        else:
            items[-1].append(line)

    for item in items:
        # Match paired delimiters outside words, keeping identifiers such as fixed_width intact.
        text = re.sub(r"(?<!\w)(\*\*|__|\*|_)(?=\S)(.+?)(?<=\S)\1(?!\w)", r"\2", " ".join(item))
        yield " ".join(text.casefold().split())


def ignore_rules(rules):
    required = {".vs/", ".idea/", "*.user", "*.suo", "*.userprefs", "TestResults/", "*.log", "*.cache",
                "**/Properties/launchSettings.json"}
    require(required <= set(rules), "A required IDE ignore rule is missing.")


def verify_tree():
    rules = (ROOT / ".gitignore").read_text().splitlines()
    ignore_rules(rules)
    try:
        ignore_rules([line for line in rules if line != "*.suo"])
    except ValueError:
        pass
    else:
        raise AssertionError("Missing ignore rule passed validation.")
    ignored = [".vs/test", "src/app/Properties/launchSettings.json", "a.suo", "tests/TestResults/log.txt",
               *(prefix + name for prefix in ("", "local/feed/") for name in
                 ("a.nupkg", "a.snupkg", ".env", ".env.local", "cert.pfx", "cert.p12", "local.pem", "local.key", "sign.snk"))]
    matched = call("git", "check-ignore", "--no-index", "--", *ignored, capture=True).splitlines()
    require(set(ignored) == set(matched), "Local IDE, package or credential paths would be staged.")
    paths = call("git", "ls-files", "-z", capture=True).split("\0")
    secret = re.compile(rb"-----BEGIN (?:OPENSSH|RSA|EC|DSA) PRIVATE KEY-----|(?:gh[pousr]_|github_pat_)[a-zA-Z0-9_]{25,}")
    for name in filter(None, paths):
        path = ROOT / name
        require(path.name not in {".env", ".env.local"} and path.suffix not in {".pfx", ".key", ".snk"}, "Unexpected credential file.")
        if path.suffix not in {".png", ".parquet"} and path.is_file():
            require(not secret.search(path.read_bytes()), "Credential pattern in a tracked file.")
    projects = call("git", "ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", "*.csproj", capture=True)
    fields = "IsPackable,PackageId,PackageTags,RepositoryType,RepositoryUrl,PackageProjectUrl"
    evaluated = [json.loads(call("dotnet", "msbuild", path, "-getProperty:" + fields, capture=True))["Properties"]
                 for path in filter(None, projects.split("\0"))]
    check_catalog([p for p in evaluated if p["IsPackable"].lower() == "true"], catalog())


def catalog():
    return json.loads((ROOT / "keelmatrix.website.json").read_text(encoding="utf-8"))


def check_tags(tags, entry):
    expected = {"keelmatrix-" + entry["visibility"], "keelmatrix-" + entry["role"]}
    sentinels = {"keelmatrix-public-product", "keelmatrix-internal-package", "keelmatrix-primary", "keelmatrix-component"}
    require(set(tags) & sentinels == expected, "Package tags disagree with the catalog entry.")


def check_catalog(projects, manifest):
    entries = {PRODUCT: {"visibility": "public-product", "role": "primary"}}
    require(manifest == {"schemaVersion": 1, "packages": entries}, "Website package classification differs.")
    require(sorted(p["PackageId"] for p in projects) == sorted(entries), "Packable projects and catalog IDs differ.")
    for project in projects:
        check_tags(project["PackageTags"].split(";"), entries[project["PackageId"]])
        require(project["PackageProjectUrl"] == project["RepositoryUrl"] == REPOSITORY and project["RepositoryType"] == "git",
                "Package source differs from the canonical repository.")


def package_identity(metadata, commit):
    require(metadata.findtext("{*}id") == PRODUCT and metadata.findtext("{*}version") == VERSION, "Package identity differs.")
    repo = metadata.findall("{*}repository")
    require(len(repo) == 1 and repo[0].get("type") == "git" and repo[0].get("url") == REPOSITORY
            and repo[0].get("commit") == commit, "Package source identity differs.")


def inspect_packages(directory, iconless):
    require({f.name for f in directory.iterdir()} == {PACKAGE, SYMBOLS}, "Unexpected artifact set.")
    icon = "icon.png"
    prefix = "lib/net10.0/" + PRODUCT
    commit = call("git", "rev-parse", "HEAD", capture=True)
    with ZipFile(directory / PACKAGE) as package:
        names = package.namelist()
        data = ET.fromstring(package.read(PRODUCT + ".nuspec")).find("{*}metadata")
        metadata = {e.tag.split("}")[-1]: e for e in data}
        expected = {"id": PRODUCT, "version": VERSION, "authors": "KeelMatrix", "readme": "README.md",
                    "license": "MIT AND Apache-2.0", "projectUrl": "https://github.com/KeelMatrix/ParquetPrune"}
        for key, value in expected.items():
            require(metadata[key].text == value, f"Unexpected {key}.")
        project = ET.parse(PROJECT)
        require(metadata["description"].text == project.findtext(".//Description"), "Description differs.")
        require(set(metadata["tags"].text.split()) == set(project.findtext(".//PackageTags").split(";")), "Package tags differ.")
        check_tags(metadata["tags"].text.split(), catalog()["packages"][PRODUCT])
        package_identity(data, commit)
        group = data.findall("{*}dependencies/{*}group")
        require(len(group) == 1 and group[0].get("targetFramework") == "net10.0" and
                [(p.get("id"), p.get("version")) for p in group[0]] == [("Apache.Arrow", "[23.0.0]")],
                "Runtime dependency group differs.")
        files = {"README.md": PROJECT.parent / "README.md", "LICENSE": ROOT / "LICENSE",
                 "THIRD-PARTY-NOTICES.md": ROOT / "THIRD-PARTY-NOTICES.md",
                 "licenses/EngineeredWood/LICENSE": ROOT / "licenses/EngineeredWood/LICENSE"}
        payload = set(files) | {PRODUCT + ".nuspec", prefix + ".dll", prefix + ".xml", "_rels/.rels", "[Content_Types].xml"}
        if iconless:
            require("icon" not in metadata and icon not in names, "Iconless archive differs.")
        else:
            files[icon] = ROOT / icon
            payload.add(icon)
            require(metadata["icon"].text == icon, "Package icon name differs.")
            png = package.read(icon)
            require(png[:8] == b"\x89PNG\r\n\x1a\n" and png[12:16] == b"IHDR" and
                    struct.unpack(">II", png[16:24]) == (512, 512) and len(png) <= 200000, "Icon dimensions or size differ.")
        for name, source in files.items():
            require(package.read(name) == source.read_bytes(), f"Packed file differs: {name}")
        extra = [n for n in names if n not in payload]
        require(len(names) == len(set(names)) and payload <= set(names) and len(extra) == 1 and
                re.fullmatch(r"package/services/metadata/core-properties/nuget\.psmdcp", extra[0]), "Unexpected package content.")
    with ZipFile(directory / SYMBOLS) as symbols:
        names = symbols.namelist()
        required = {prefix + ".pdb", PRODUCT + ".nuspec", "_rels/.rels", "[Content_Types].xml",
                    "package/services/metadata/core-properties/nuget.psmdcp"}
        require(len(names) == len(required) and set(names) == required, "Incomplete or duplicate symbol package content.")
        package_identity(ET.fromstring(symbols.read(PRODUCT + ".nuspec")).find("{*}metadata"), commit)
    call("dotnet", TEST_DLL, "symbols", directory / PACKAGE, directory / SYMBOLS)


def smoke(directory, temp):
    consumer = temp / "consumer"
    consumer.mkdir()
    for name in ["Consumer.csproj", "Program.cs"]:
        shutil.copyfile(ROOT / "tests/Consumer" / name, consumer / name)
    shutil.copyfile(ROOT / "global.json", consumer / "global.json")
    config = ET.parse(ROOT / "NuGet.config")
    sources = config.find("packageSources")
    ET.SubElement(sources, "add", key="local", value=str(directory))
    mapping = ET.SubElement(config.getroot(), "packageSourceMapping")
    for key, pattern in [("local", PRODUCT), ("nuget.org", "Apache.Arrow*")]:
        ET.SubElement(ET.SubElement(mapping, "packageSource", key=key), "package", pattern=pattern)
    config.write(consumer / "NuGet.config", encoding="utf-8")
    env = {**os.environ, "NUGET_PACKAGES": str(temp / "packages")}
    call("dotnet", "restore", "--configfile", "NuGet.config", "--no-http-cache", cwd=consumer, env=env)
    restored = temp / "packages" / PRODUCT.lower() / VERSION / PACKAGE.lower()
    require(restored.read_bytes() == (directory / PACKAGE).read_bytes(), "Consumer restored a different archive.")
    graph = json.loads((consumer / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    require(set(graph["libraries"]) == {f"{PRODUCT}/{VERSION}", "Apache.Arrow/23.0.0", "Apache.Arrow.Scalars/23.0.0"},
            "Unexpected consumer runtime graph.")
    fixture = ROOT / "tests/Fixtures/removed-temporal-decimal-arrow.parquet"
    output = consumer / "selected.parquet"
    call("dotnet", "run", "-c", "Release", "--no-restore", "--", fixture, output,
         call("git", "rev-parse", "HEAD", capture=True), cwd=consumer, env=env)
    table = pq.read_table(output)
    reference = pq.read_table(fixture, columns=["id", "name"])
    require(table.schema.names == ["id", "name"] and table.equals(reference), "Clean consumer result differs.")
    print("Packed consumer rows:", table.to_pylist(), flush=True)
    call("dotnet", TEST_DLL, "compare", fixture, output, "id", "name")


def build_packages(packages, temp, iconless):
    verify_tree()
    call(sys.executable, ROOT / "build/test_validation.py")
    call("dotnet", "restore", "ParquetPrune.slnx", "--locked-mode", "--configfile", "NuGet.config")
    call("dotnet", "format", "ParquetPrune.slnx", "--verify-no-changes", "--no-restore", "--severity", "warn")
    call("dotnet", "build", "ParquetPrune.slnx", "-c", "Release", "--no-restore", "-p:ContinuousIntegrationBuild=true")
    env = {**os.environ, "DOTNET_GCHeapHardLimit": "20000000"}
    call("dotnet", TEST_DLL, env=env, timeout=90)
    call(sys.executable, ROOT / "tests/interop.py", "all")
    audit = json.loads(call("dotnet", "list", "ParquetPrune.slnx", "package", "--vulnerable", "--include-transitive",
                            "--no-restore", "--format", "json", capture=True))
    require(bool(audit.get("projects")) and not audit.get("problems") and not any(pkg.get("vulnerabilities") for p in audit["projects"]
            for framework in p.get("frameworks", []) for key in ["topLevelPackages", "transitivePackages"]
            for pkg in framework.get(key, [])), "Dependency audit reported a problem.")
    call("dotnet", "pack", PROJECT, "-c", "Release", "--no-build", "--no-restore", "-o", packages,
         "-p:ContinuousIntegrationBuild=true", "-p:LocalIconlessPack=" + str(iconless).lower())
    inspect_packages(packages, iconless)
    call(sys.executable, ROOT / "build/test_validation.py", "packages", packages, *(["--local-iconless"] if iconless else []))
    smoke(packages, temp)


def validate(iconless, tag):
    os.environ.update(KEELMATRIX_NO_TELEMETRY="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if tag is not None:
        require(not iconless, "Release requires the standard archive.")
        release_tag(tag, ROOT / "CHANGELOG.md")
        finalized_readme((ROOT / "README.md").read_text(encoding="utf-8-sig"), "Root README", root=True)
    with tempfile.TemporaryDirectory() as scratch:
        temp = Path(scratch)
        packages = temp / "feed"
        build_packages(packages, temp, iconless)
        if tag is not None:
            # inspect_packages requires the nuspec readme to be this exact entry.
            with ZipFile(packages / PACKAGE) as archive:
                finalized_readme(archive.read("README.md").decode("utf-8-sig"), "Packed README")
        dest = ROOT / "artifacts" / ("local-iconless" if iconless else "packages")
        dest.mkdir(parents=True, exist_ok=True)
        for filename in [PACKAGE, SYMBOLS]:
            shutil.copyfile(packages / filename, dest / filename)
            print(filename, hashlib.sha256((dest / filename).read_bytes()).hexdigest(), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--local-iconless", action="store_true")
    parser.add_argument("--release-tag")
    args = parser.parse_args()
    validate(args.local_iconless, args.release_tag)
