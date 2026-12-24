"""Verify both launcher packaging jobs against the tag before one complete release."""
from pathlib import Path
import sys

from release_artifacts import committed_inputs, digest, exact_files, verify_pe, verify_receipt, verify_sums

PORTABLE = ("win-x64", "linux-x64", "osx-x64", "osx-arm64")
ARCHIVE_RECEIPT = "release-revisions.json"
INSTALLER_RECEIPT = "release-revisions-windows-installer.json"


def main(artifacts, source):
    inputs = committed_inputs(source)
    version = inputs["version"]
    packages = {f"Lumora-{version}-{rid}.zip" for rid in PORTABLE}
    installer = f"Lumora-Setup-{version}-win-x64.exe"
    expected = packages | {installer, ARCHIVE_RECEIPT, INSTALLER_RECEIPT, "checksums.txt"}
    exact_files(artifacts, expected)
    verify_receipt(artifacts / ARCHIVE_RECEIPT, inputs, "launcher-archives")
    verify_receipt(artifacts / INSTALLER_RECEIPT, inputs, "launcher-windows-installer")
    verify_sums(artifacts, packages)
    verify_pe(artifacts / installer)
    (artifacts / "checksums.txt").write_text(
        "".join(f"{digest(artifacts / name)}  {name}\n" for name in sorted(expected - {"checksums.txt"})),
        encoding="ascii", newline="\n")


if __name__ == "__main__":
    try:
        main(Path(sys.argv[1]), Path(sys.argv[2]))
    except (KeyError, ValueError, OSError) as error:
        sys.exit(f"Release artifacts rejected: {error}")
