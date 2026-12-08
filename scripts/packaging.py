#!/usr/bin/env python3
"""Pinned packaging inputs and a LOCAL, AI-assisted Flatpak development build.

The generated manifest is not a Flathub submission manifest. See doc/packaging.md.
Requires Python 3.12+; networking is confined to source downloads.
"""

import argparse
import hashlib
import json
import platform
import re
import shutil
import subprocess
import tarfile
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
APP_ID = "de.magynhard.DiskView"
PINS = json.loads((ROOT / "packaging/sources.json").read_text())


def project_version(root=ROOT):
    props = ET.parse(root / "Directory.Build.props").getroot()
    version = props.findtext("./PropertyGroup/Version")
    if not version or not re.fullmatch(r"\d+\.\d+\.\d+(?:[-+].+)?", version.strip()):
        raise ValueError("Missing or invalid <Version> in Directory.Build.props")
    return version.strip()


def direct_package_references(root=ROOT):
    refs = {}
    for csproj in sorted(list((root / "src").glob("**/*.csproj")) + list((root / "tests").glob("**/*.csproj"))):
        tree = ET.parse(csproj).getroot()
        for item in tree.findall(".//PackageReference"):
            include = item.get("Include")
            version = item.get("Version")
            if not include or not version:
                continue
            key = include.lower()
            if key in refs and refs[key] != version:
                raise ValueError(f"Conflicting PackageReference versions for {include}: {refs[key]} vs {version}")
            refs[key] = version
    return refs


def verify(root=ROOT):
    version = project_version(root)
    version_cs = root / "src/DiskView.Core/VersionInfo.cs"
    if version_cs.exists():
        match = re.search(r'public const string Version = "([^"]+)";', version_cs.read_text())
        if not match or match.group(1) != version:
            raise ValueError("VersionInfo.Version differs from Directory.Build.props")

    pinned_nuget = {(entry["id"].lower(), entry["version"]): entry for entry in PINS["nuget"]}
    for pkg_id, pkg_version in direct_package_references(root).items():
        if (pkg_id, pkg_version) not in pinned_nuget:
            raise ValueError(
                f"Packaging pin for NuGet package {pkg_id} {pkg_version} is missing from packaging/sources.json"
            )
    for entry in PINS["nuget"]:
        if not re.fullmatch(r"[a-f0-9]{64}", entry["sha256"]) or not entry["url"].startswith("https://"):
            raise ValueError(f"Invalid NuGet pin entry for {entry['id']}")

    metadata = root / f"data/{APP_ID}.metainfo.xml"
    if metadata.exists():
        component = ET.parse(metadata).getroot()
        if component.findtext("id") != APP_ID or component.find("releases/release").get("version") != version:
            raise ValueError("AppStream ID/release version differs from the application")
    return version


def download(source, cache):
    cache.mkdir(parents=True, exist_ok=True)
    path = cache / source["sha256"]
    if not path.exists():
        temporary = path.with_suffix(".part")
        subprocess.run(
            ["curl", "--fail", "--location", "--retry", "3", "--silent", "--show-error", source["url"], "-o", str(temporary)],
            check=True,
        )
        temporary.replace(path)
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if digest != source["sha256"]:
        raise ValueError(f"SHA-256 mismatch: {source['url']}")
    return path


def fetch_tools(destination):
    architecture = platform.machine()
    if architecture != "x86_64":
        raise ValueError("The AppImage builder currently targets native x86_64 only")
    destination.mkdir(parents=True, exist_ok=True)
    cache = destination / ".downloads"
    source = PINS["dotnet"][architecture]
    sdk = destination / "dotnet"
    marker = sdk / ".source-sha256"
    if sdk.exists():
        if not marker.exists() or marker.read_text().strip() != source["sha256"]:
            raise ValueError(f"Remove the outdated generated tool directory: {sdk}")
    else:
        archive = download(source, cache)
        with tempfile.TemporaryDirectory(dir=destination) as temporary:
            temp_sdk = Path(temporary) / "dotnet"
            temp_sdk.mkdir()
            with tarfile.open(archive) as tar:
                tar.extractall(temp_sdk, filter="data")
            if not (temp_sdk / "dotnet").is_file():
                raise ValueError("Unexpected .NET SDK archive layout")
            shutil.move(str(temp_sdk), sdk)
        marker.write_text(source["sha256"] + "\n")
    for key, filename in (("linuxdeploy", "linuxdeploy.AppImage"), ("gtk_plugin", "linuxdeploy-plugin-gtk.sh"), ("appimage_runtime", "runtime-x86_64")):
        target = destination / filename
        shutil.copyfile(download(PINS[key], cache), target)
        target.chmod(0o755)


def fetch_nuget(destination):
    verify()
    architecture = platform.machine()
    destination.mkdir(parents=True, exist_ok=True)
    cache = destination / ".downloads"
    for entry in PINS["nuget"]:
        entry_arch = entry.get("arch")
        if entry_arch and entry_arch != architecture:
            continue
        target = destination / entry["filename"]
        if not target.exists():
            shutil.copyfile(download(entry, cache), target)
    shutil.rmtree(cache, ignore_errors=True)


def flatpak_manifest(destination):
    verify()
    destination.mkdir(parents=True, exist_ok=True)
    snapshot = destination / "source"
    if snapshot.exists():
        shutil.rmtree(snapshot)
    shutil.copytree(
        ROOT,
        snapshot,
        ignore=shutil.ignore_patterns(
            ".git", ".idea", ".vs", "bin", "obj", "build", "dist", ".flatpak-builder",
            "TestResults", ".env", ".env.*", "*.mo", "*.gresource", "__pycache__",
        ),
    )
    sources = [{"type": "dir", "path": str(snapshot)}]
    for architecture in ("x86_64", "aarch64"):
        sources.append({
            "type": "archive",
            **PINS["dotnet"][architecture],
            "dest": "dotnet",
            "strip-components": 0,
            "only-arches": [architecture],
        })
    for entry in PINS["nuget"]:
        item = {
            "type": "file",
            "url": entry["url"],
            "sha256": entry["sha256"],
            "dest": "nuget-feed",
            "dest-filename": entry["filename"],
        }
        if entry.get("arch"):
            item["only-arches"] = [entry["arch"]]
        sources.append(item)
    manifest = {
        "app-id": APP_ID,
        "runtime": "org.gnome.Platform",
        "runtime-version": "51",
        "sdk": "org.gnome.Sdk",
        "separate-locales": False,
        "appstream-compose": False,
        "command": "disk-view",
        "x-local-development-only": "AI-assisted local packaging; NOT a Flathub submission manifest. See doc/packaging.md.",
        "finish-args": [
            "--require-version=1.17.0",
            "--socket=wayland",
            "--socket=fallback-x11",
            "--share=ipc",
            "--device=dri",
            "--filesystem=host-root:ro",
            "--filesystem=/run/udev:ro",
            "--filesystem=~/.local/bin:create",
            "--talk-name=org.freedesktop.Flatpak",
            "--system-talk-name=org.freedesktop.UDisks2",
        ],
        "cleanup": ["/include", "/lib/pkgconfig", "/lib/*.la", "/share/man", "/share/doc"],
        "modules": [
            {
                "name": "disk-view",
                "buildsystem": "simple",
                "build-options": {
                    "prepend-path": "/run/build/disk-view/dotnet",
                    "env": {
                        "DOTNET_ROOT": "/run/build/disk-view/dotnet",
                        "DOTNET_MULTILEVEL_LOOKUP": "0",
                        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                        "DOTNET_NOLOGO": "1",
                    },
                },
                "build-commands": ["bash scripts/offline-build.sh /app"],
                "sources": sources,
            },
        ],
    }
    path = destination / f"{APP_ID}.json"
    path.write_text(json.dumps(manifest, indent=2) + "\n")
    print(path)


def licenses(prefix):
    destination = prefix / "share/licenses" / APP_ID / "nuget"
    feed = ROOT / "nuget-feed"
    if not feed.is_dir():
        return
    for nupkg in sorted(feed.glob("*.nupkg")):
        pkg_name = nupkg.stem
        with zipfile.ZipFile(nupkg) as archive:
            for member in archive.namelist():
                base = Path(member).name
                if base.upper().startswith(("LICENSE", "COPYING", "NOTICE")):
                    target = destination / pkg_name / base
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(archive.read(member))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["verify", "version", "fetch-tools", "fetch-nuget", "flatpak-manifest", "licenses"])
    parser.add_argument("destination", nargs="?", type=Path)
    args = parser.parse_args()
    if args.command in ("verify", "version"):
        print(verify())
    else:
        if args.destination is None:
            parser.error("destination is required")
        {
            "fetch-tools": fetch_tools,
            "fetch-nuget": fetch_nuget,
            "flatpak-manifest": flatpak_manifest,
            "licenses": licenses,
        }[args.command](args.destination.resolve())


if __name__ == "__main__":
    main()
