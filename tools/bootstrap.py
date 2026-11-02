"""Install the pinned, verified .NET SDK locally; no machine registration."""
import hashlib
from pathlib import Path
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
VERSION = "8.0.427"
URL = f"https://builds.dotnet.microsoft.com/dotnet/Sdk/{VERSION}/dotnet-sdk-{VERSION}-win-x64.zip"
SHA512 = "a4dd6eb2bf2a2f6fb10997d3e044a229b23ad96a5c86d20494687e34ee73b537d7bd14488ce14cded6917f6778da4d66360e2734020b7ef487d0f29ab144489d"


def main():
    cache = ROOT / ".tools"
    cache.mkdir(exist_ok=True)
    archive = cache / f"dotnet-sdk-{VERSION}-win-x64.zip"
    if not archive.exists():
        print(f"Downloading .NET SDK {VERSION}", flush=True)
        urllib.request.urlretrieve(URL, archive)
    with archive.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha512").hexdigest()
    if digest != SHA512:
        raise RuntimeError(f"SDK SHA-512 mismatch: {archive}; do not execute this archive")
    destination = cache / "dotnet"
    with zipfile.ZipFile(archive) as sdk:
        for entry in sdk.infolist():
            if not (destination / entry.filename).resolve().is_relative_to(destination.resolve()):
                raise RuntimeError("Unsafe archive path")
        sdk.extractall(destination)
    print(f"Verified and extracted SDK to {destination}", flush=True)


if __name__ == "__main__":
    main()
