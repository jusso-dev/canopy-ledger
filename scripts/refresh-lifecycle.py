#!/usr/bin/env python3
"""Regenerate the bundled runtime lifecycle snapshot from endoflife.date.

Usage:  python3 -I scripts/refresh-lifecycle.py
Writes: backend/Canopy.Core/ThreatIntel/lifecycle.json

The backend never calls endoflife.date at runtime; refresh this snapshot with each release.
"""
import datetime
import json
import pathlib
import urllib.request

PRODUCTS = {
    "dotnet": (".NET", "dotnet"),
    "dotnetfx": (".NET Framework", "dotnetfx"),
    "nodejs": ("Node.js", "nodejs"),
    "python": ("Python", "python"),
    "php": ("PHP", "php"),
    "java": ("Java (Microsoft Build of OpenJDK)", "microsoft-build-of-openjdk"),
    "powershell": ("PowerShell", "powershell"),
    "kubernetes": ("Kubernetes (AKS)", "azure-kubernetes-service"),
    "ubuntu": ("Ubuntu", "ubuntu"),
    "windows-server": ("Windows Server", "windows-server"),
}

OUT = pathlib.Path(__file__).resolve().parent.parent / "backend/Canopy.Core/ThreatIntel/lifecycle.json"


def fetch(slug: str) -> list:
    req = urllib.request.Request(
        f"https://endoflife.date/api/{slug}.json",
        headers={"User-Agent": "canopy-ledger-lifecycle-refresh"},
    )
    with urllib.request.urlopen(req, timeout=30) as res:
        return json.load(res)


def main() -> None:
    snapshot = {
        "asOf": datetime.date.today().isoformat(),
        "source": "https://endoflife.date",
        "products": {},
    }
    for key, (label, slug) in PRODUCTS.items():
        cycles = []
        for c in fetch(slug):
            cycle = str(c["cycle"])
            # Windows Server semi-annual channel releases are not used by Azure marketplace images.
            if key == "windows-server" and not cycle.isdigit():
                continue
            eol = c.get("eol")
            cycles.append(
                {
                    "cycle": cycle,
                    "eol": eol if isinstance(eol, str) else None,
                    "eolReached": eol is True,
                    "latest": None if key == "windows-server" else c.get("latest"),
                    "lts": bool(c.get("lts")),
                }
            )
        snapshot["products"][key] = {"label": label, "cycles": cycles}
        print(f"{key}: {len(cycles)} cycles")

    OUT.write_text(json.dumps(snapshot, indent=2) + "\n")
    print(f"wrote {OUT}")


if __name__ == "__main__":
    main()
