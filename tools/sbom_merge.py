#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Merge vendored web assets into a CycloneDX BOM, and make it reproducible.

The CycloneDX dotnet tool sees the NuGet graph and nothing else. The dashboard
ships Bootstrap as files inside the package, so no package manager knows about
it — and that is exactly the component an SBOM consumer most needs to see: a
vendored copy cannot be patched by a distro update and has to be tracked by
hand.

Each wwwroot/vendor/<name>/VENDOR.json declares its component. This script
adds one BOM component per declaration, hashes the files actually on disk, and
fails when a declaration names a file that is missing — so a vendored asset
cannot be added, replaced or removed without the SBOM noticing.

The output is also made byte-stable: the serial number and timestamp the tool
generates fresh on every run would otherwise make every regeneration a diff,
which defeats `sbom.sh --check`.
"""

import argparse
import base64
import hashlib
import json
import pathlib
import sys


def file_hashes(path):
    """CycloneDX hash entries for one file."""
    data = path.read_bytes()
    return [
        {"alg": "SHA-256", "content": hashlib.sha256(data).hexdigest()},
        {"alg": "SHA-512", "content": hashlib.sha512(data).hexdigest()},
    ]


def vendor_components(project_dir):
    """One component per VENDOR.json found under wwwroot/vendor/."""
    out = []
    vendor_root = project_dir / "wwwroot" / "vendor"
    if not vendor_root.is_dir():
        return out

    for manifest_path in sorted(vendor_root.glob("*/VENDOR.json")):
        manifest = json.loads(manifest_path.read_text())
        base = manifest_path.parent

        for decl in manifest.get("components", []):
            files = []
            for rel in decl.get("files", []):
                target = base / rel
                if not target.is_file():
                    sys.exit(
                        f"sbom: {manifest_path} declares {rel}, which is not on disk. "
                        "Update the manifest in the same commit that changes the files."
                    )
                files.append((rel, target))

            if not files:
                sys.exit(f"sbom: {manifest_path} declares no files for {decl.get('name')}")

            # The component hash covers every shipped file at once, so a change
            # to any of them changes it. Per-file hashes go on subcomponents.
            rolling = hashlib.sha256()
            for rel, target in files:
                rolling.update(rel.encode())
                rolling.update(target.read_bytes())

            component = {
                "type": decl.get("type", "library"),
                "bom-ref": decl.get("purl") or f"vendor:{decl['name']}@{decl['version']}",
                "name": decl["name"],
                "version": decl["version"],
                "scope": "required",
                "hashes": [{"alg": "SHA-256", "content": rolling.hexdigest()}],
                "description": decl.get("notes", ""),
                # Vendored, not resolved: say so in the BOM itself rather than
                # leaving a reader to infer it from the absence of a repository.
                "properties": [
                    {"name": "confluente:vendored", "value": "true"},
                    {"name": "confluente:retrieved", "value": decl.get("retrieved", "")},
                    {"name": "confluente:served_from",
                     "value": str(base.relative_to(project_dir))},
                ],
            }
            if decl.get("purl"):
                component["purl"] = decl["purl"]
            if decl.get("license"):
                component["licenses"] = [{"license": {"id": decl["license"]}}]
            if decl.get("supplier"):
                component["supplier"] = {"name": decl["supplier"]}
            if decl.get("website"):
                component.setdefault("externalReferences", []).append(
                    {"type": "website", "url": decl["website"]})
            if decl.get("source"):
                ref = {"type": "distribution", "url": decl["source"]}
                if decl.get("archive_sha256"):
                    ref["hashes"] = [{"alg": "SHA-256", "content": decl["archive_sha256"]}]
                component.setdefault("externalReferences", []).append(ref)

            # One subcomponent per shipped file, each with its own hash: that is
            # what lets a consumer verify an installed tree file by file.
            component["components"] = [
                {
                    "type": "file",
                    "bom-ref": f"{component['bom-ref']}#{rel}",
                    "name": rel,
                    "version": decl["version"],
                    "hashes": file_hashes(target),
                }
                for rel, target in files
            ]
            out.append(component)

    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--bom", required=True, help="CycloneDX JSON from the dotnet tool")
    ap.add_argument("--project-dir", required=True, help="Project directory to scan for vendored assets")
    ap.add_argument("--name", required=True)
    ap.add_argument("--version", required=True)
    ap.add_argument("--out", required=True)
    args = ap.parse_args()

    bom = json.loads(pathlib.Path(args.bom).read_text())
    project_dir = pathlib.Path(args.project_dir)

    components = bom.get("components", [])
    added = vendor_components(project_dir)
    components.extend(added)

    # Stable order, so a reordering by the tool is not a diff.
    components.sort(key=lambda c: (c.get("name", ""), c.get("version", "")))
    bom["components"] = components

    # Reproducible output. A fresh serial number and timestamp on every run
    # would make every regeneration a diff and defeat `sbom.sh --check`; the
    # serial is derived from the content instead, so it still changes whenever
    # the contents genuinely do.
    meta = bom.setdefault("metadata", {})
    meta.pop("timestamp", None)
    tools = meta.get("tools")
    # Record this script alongside whatever produced the NuGet half.
    entry = {"vendor": "Confluente", "name": "sbom_merge.py", "version": "1.0.0"}
    if isinstance(tools, dict):
        tools.setdefault("components", []).append(
            {"type": "application", "name": "sbom_merge.py", "version": "1.0.0"})
    elif isinstance(tools, list):
        tools.append(entry)
    else:
        meta["tools"] = [entry]

    bom.pop("serialNumber", None)
    body = json.dumps(bom, indent=2, sort_keys=True, ensure_ascii=False)
    digest = hashlib.sha256(body.encode()).hexdigest()
    # A UUID shaped from the content digest: deterministic, and still unique
    # per distinct BOM.
    bom["serialNumber"] = (
        f"urn:uuid:{digest[0:8]}-{digest[8:12]}-{digest[12:16]}-{digest[16:20]}-{digest[20:32]}")

    pathlib.Path(args.out).write_text(
        json.dumps(bom, indent=2, sort_keys=True, ensure_ascii=False) + "\n")

    print(f"sbom: {args.name} {args.version} — "
          f"{len(components)} components ({len(added)} vendored)")


if __name__ == "__main__":
    main()
