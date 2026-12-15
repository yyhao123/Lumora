#!/usr/bin/env python3
"""Generate Shiguang.Core/About/licenses.json for the About page's
"开源许可与致谢" list.

Provenance rules (About plan, section 3 item 7 — hard requirement):
the component list, versions, license types and copyright lines are read
from the ACTUAL NuGet packages in the local package cache (each package's
.nuspec: <license type="expression"> and <copyright>), never written from
memory. Full texts:
  * CommunityToolkit.Mvvm ships its own License.md inside the package —
    that file is used verbatim.
  * .NET's text is the LICENSE.txt of the installed .NET SDK (MIT).
  * The remaining packages declare only an SPDX license expression in
    their nuspec (standard NuGet practice — no license file inside), so
    the full text is the canonical SPDX text of that declared expression,
    with the package's own <copyright> line heading the MIT text.
  * The canonical Apache-2.0 text was extracted verbatim from a
    THIRD-PARTY-NOTICES file shipped inside a restored NuGet package
    (SkiaSharp.NativeAssets.Linux) — the only local source carrying the
    complete text.

Re-run after any dependency version bump:
    python3 tools/generate-licenses.py
It fails loudly if a package is missing from the cache or its declared
license expression changes.
"""

import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

HOME = Path.home()
NUGET = HOME / ".nuget" / "packages"
REPO = Path(__file__).resolve().parent.parent
OUTPUT = REPO / "Shiguang.Core" / "About" / "licenses.json"

# (display name, nuget id, version, note)
PACKAGES = [
    ("Avalonia", "avalonia", "12.2.1", None),
    ("CommunityToolkit.Mvvm", "communitytoolkit.mvvm", "8.4.2", None),
    ("Microsoft.Data.Sqlite", "microsoft.data.sqlite", "10.0.15",
     "其底层 SQLite 本体为公共领域（public domain）。"),
    ("SQLitePCLRaw", "sqlitepclraw.bundle_green", "2.1.11", None),
    ("TopSecret.Cryptography.Argon2",
     "topsecret.cryptography.argon2", "2.2.0", None),
    ("SSH.NET", "ssh.net", "2026.0.1", None),
    ("Terminal.Avalonia", "terminal.avalonia", "0.4.7", None),
    ("Terminal.Pty", "terminal.pty", "0.4.7", None),
    ("WebDAVClient", "webdavclient", "3.3.0",
     "WebDAV 同步传输层。"),
    ("System.Security.Cryptography.ProtectedData",
     "system.security.cryptography.protecteddata", "10.0.0",
     "Windows 桌面记住解锁的 DPAPI 保管（当前用户作用域）。"),
]

MIT_TEMPLATE = """MIT License

{copyright}

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE."""


def read_nuspec(package_dir: Path) -> ET.Element:
    nuspecs = list(package_dir.glob("*.nuspec"))
    if not nuspecs:
        sys.exit(f"no nuspec found in {package_dir}")
    return ET.parse(nuspecs[0]).getroot()


def strip_ns(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def metadata(root: ET.Element) -> dict[str, str]:
    result = {}
    for element in root.iter():
        name = strip_ns(element.tag)
        if name in ("license", "copyright") and element.text:
            result[name] = element.text.strip()
            if name == "license":
                result["license_type_attr"] = element.get("type", "")
    return result


def apache_2_0_text() -> str:
    notices = (NUGET / "skiasharp.nativeassets.linux" / "3.119.4"
               / "THIRD-PARTY-NOTICES.txt")
    lines = notices.read_text(encoding="utf-8", errors="replace").splitlines()
    start = None
    for i, line in enumerate(lines):
        if line.strip() == "Apache License" and i + 1 < len(lines) \
                and "Version 2.0, January 2004" in lines[i + 1]:
            start = i
            break
    if start is None:
        sys.exit("canonical Apache-2.0 text not found in SkiaSharp notices")
    end = None
    for i in range(start, len(lines)):
        if "END OF TERMS AND CONDITIONS" in lines[i]:
            end = i
            break
    if end is None:
        sys.exit("Apache-2.0 text is truncated in SkiaSharp notices")
    block = [line.rstrip() for line in lines[start:end + 1]]
    # The notices file indents body lines by three spaces; the canonical
    # text keeps its own indentation relative to the heading, so dedent
    # only the uniform three-space notices indent.
    dedented = []
    for line in block:
        if line.startswith("   ") and not line.startswith("    "):
            dedented.append(line[3:])
        elif line.startswith("    "):
            dedented.append(line[3:])
        else:
            dedented.append(line)
    text = "\n".join(dedented).strip()
    if "TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION" not in text:
        sys.exit("extracted Apache-2.0 text failed sanity check")
    return text


def main() -> None:
    entries = []

    # .NET itself: not a NuGet package; the SDK's own LICENSE.txt is the
    # authoritative text (MIT, .NET Foundation and Contributors).
    dotnet_license = (HOME / ".dotnet" / "LICENSE.txt").read_text(
        encoding="utf-8").strip()
    entries.append({
        "name": ".NET",
        "version": "10.0",
        "license": "MIT",
        "note": None,
        "fullText": dotnet_license,
    })

    apache_text = None
    for display_name, package_id, version, note in PACKAGES:
        package_dir = NUGET / package_id / version
        if not package_dir.is_dir():
            sys.exit(f"package not in cache: {package_id} {version} "
                     "(restore the solution first)")
        meta = metadata(read_nuspec(package_dir))
        expression = meta.get("license", "")
        if meta.get("license_type_attr") != "expression" or not expression:
            sys.exit(f"{package_id}: expected an SPDX license expression, "
                     f"got {meta!r}")
        copyright_line = meta.get("copyright", "")

        if package_id == "communitytoolkit.mvvm":
            full_text = (package_dir / "License.md").read_text(
                encoding="utf-8").strip()
        elif expression == "MIT":
            full_text = MIT_TEMPLATE.format(
                copyright=copyright_line or display_name)
        elif expression == "Apache-2.0":
            if apache_text is None:
                apache_text = apache_2_0_text()
            header = f"{copyright_line}\n\n" if copyright_line else ""
            full_text = header + apache_text
        else:
            sys.exit(f"{package_id}: unhandled license expression "
                     f"{expression!r} — extend this script deliberately")

        entries.append({
            "name": display_name,
            "version": version,
            "license": expression,
            "note": note,
            "fullText": full_text,
        })
        print(f"{display_name} {version}: {expression} "
              f"(copyright: {copyright_line or '—'})")

    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    OUTPUT.write_text(
        json.dumps(entries, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8")
    print(f"wrote {OUTPUT} with {len(entries)} entries")


if __name__ == "__main__":
    main()
