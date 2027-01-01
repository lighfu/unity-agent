"""Build only declared files in CI. Never rewrite source files in the checkout."""
import argparse
import hashlib
from pathlib import Path, PureWindowsPath
import re
import zipfile

from comments import clean


def checked_file(path):
    # The path must be lexically canonical and must resolve to itself, including
    # the package root and every parent directory of an input.
    if not path.is_file() or path.resolve(strict=True) != path:
        raise ValueError(f"Missing or linked release input: {path}")
    return path


def package(root, manifest, archive):
    checkout = Path.cwd()
    if not re.fullmatch(r"\.github/[-a-z0-9]+\.txt", manifest):
        raise ValueError("Expected a release manifest under .github/")
    if not re.fullmatch(r"[a-z0-9.-]+-\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?\.zip", archive):
        raise ValueError("Invalid release archive name")
    names = checked_file(checkout / manifest).read_text(encoding="utf-8-sig").splitlines()
    if "package.json" not in names or len(set(n.casefold() for n in names)) != len(names):
        raise ValueError("Missing package.json or duplicate release inputs")

    inputs = {}
    for name in names:
        if (re.search(r'[\\:*?"<>|\x00-\x1f]', name)
                or any(not part or part.startswith(".") or part.endswith((" ", "."))
                       or PureWindowsPath(part).is_reserved() for part in name.split("/"))):
            raise ValueError(f"Unsafe release input: {name!r}")
        path = checked_file(checkout / root / name)
        inputs[name] = clean(name, path.read_bytes())

    # Exclusive creation also refuses an existing symlink or a previous release.
    digests = {}
    with zipfile.ZipFile(archive, "x", compression=zipfile.ZIP_DEFLATED) as output:
        for name, data in inputs.items():
            info = zipfile.ZipInfo(name)
            info.create_system = 3
            # Preserve executable mode on Linux and macOS bridge binaries.
            info.external_attr = (0o100755 if name.endswith("/UnityAgentBridge") else 0o100644) << 16
            output.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED)
            digests[name] = hashlib.sha256(data).digest()

    with zipfile.ZipFile(archive) as output:
        if output.namelist() != names:
            raise ValueError("ZIP contents differ from the manifest")
        for name in names:
            data = output.read(name)  # also checks the ZIP CRC
            if hashlib.sha256(data).digest() != digests[name] or clean(name, data) != data:
                raise ValueError(f"ZIP verification failed: {name}")
    print(f"Verified {len(names)} release files in {archive}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("root", choices=[".", "SDK"])
    parser.add_argument("manifest")
    parser.add_argument("archive")
    args = parser.parse_args()
    package(args.root, args.manifest, args.archive)
