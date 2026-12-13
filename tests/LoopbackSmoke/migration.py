"""Read/write synthetic AppState only; never run either client, installer or update job."""

import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile

from run import REPO, ROOT, validate_job

# Pin the exact inputs of both compiled projects, not a moving branch or downloaded binary.
BASELINE = "9a15922f98fb28ef1adcc9f18f0b962d2a9c36eb"
INPUT_SHA = {
    "1.10.1": "20c8368f4dc6bddce4018045cd66fc11e05d2ca2ffb658df143d729aa519d438",
    "1.10.2": "bdeb1f2f9c6aac27c9341030eedcd055ce98ae5fcd52625404d214f0f2b8b3e9",
}


def source(version):
    if version == "1.10.1":
        url = f"https://codeload.github.com/{REPO}/zip/{BASELINE}"
        with urllib.request.urlopen(url, timeout=60) as res:
            if res.geturl() != url or res.status != 200:
                raise RuntimeError("Unexpected source origin")
            return res.read(16 * 1024 * 1024), f"{REPO.split('/')[1]}-{BASELINE}/"
    args = ["git", "-c", "core.autocrlf=false", "archive", "--format=zip", "HEAD", "src", "assets", "VERSION"]
    return subprocess.check_output(args, cwd=ROOT, timeout=45), ""


def prepare(version, folder):
    payload, prefix = source(version)
    with zipfile.ZipFile(io.BytesIO(payload)) as archive:
        files = [x for x in archive.infolist() if not x.is_dir() and
                 x.filename.startswith((prefix + "src/", prefix + "assets/", prefix + "VERSION"))]
        if len(files) != 40 or sum(x.file_size for x in files) > 10 * 1024 * 1024:
            raise RuntimeError("Unexpected source set")
        data = {x.filename.removeprefix(prefix): archive.read(x) for x in files}
    digest = hashlib.sha256()
    for path, content in sorted(data.items()):
        digest.update(path.encode() + b"\x00" + hashlib.sha256(content).digest())
    if digest.hexdigest() != INPUT_SHA[version] or data["VERSION"].decode().strip() != version:
        raise RuntimeError("Unexpected application sources")
    for path, content in data.items():
        dest = folder / path
        if not dest.resolve().is_relative_to(folder.resolve()):
            raise RuntimeError("Unexpected source path")
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(content)
    project = folder / "tests" / "ProfileMigration"
    project.mkdir(parents=True)
    shutil.copyfile(Path(__file__).with_name("ProfileMigration.cs"), project / "Program.cs")
    shutil.copyfile(ROOT / "tests/WebView2Smoke/WebView2Smoke.csproj", project / "ProfileMigration.csproj")
    return project


def exercise(work):
    executables = {}
    for version in INPUT_SHA:
        project = prepare(version, work / version)
        subprocess.run(["dotnet", "build", "ProfileMigration.csproj", "-c", "Release",
                        f"-p:Version={version}", "-warnaserror:MSB3277"], cwd=project, check=True, timeout=180)
        executables[version] = project / "bin/Release/net8.0-windows/win-x64/ProfileMigration.exe"
    system = os.environ["SystemRoot"]
    env = {"SystemRoot": system, "WINDIR": system, "PATH": str(Path(system) / "System32"),
           "TEMP": str(work), "TMP": str(work), "USERPROFILE": str(work), "LOCALAPPDATA": str(work),
           "SC_INSTANCE": "ci-restore", "SC_DATA_ROOT": str(work / "profile")}
    for phase, version in (("seed", "1.10.1"), ("upgrade", "1.10.2"), ("rollback", "1.10.1"),
                           ("recover", "1.10.2"), ("read-back", "1.10.1")):
        subprocess.run([executables[version], phase], cwd=work, env=env, check=True, timeout=30)


if __name__ == "__main__":
    validate_job()
    with tempfile.TemporaryDirectory(prefix="sc-profile-", dir=os.environ["RUNNER_TEMP"]) as folder:
        exercise(Path(folder))
