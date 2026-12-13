"""Temporary offline Windows integration test. Draft PR #7 only; never run on main."""

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import zipfile


REPO = "servicebyelmar/siberia-connect-desktop"
ROOT = Path(__file__).resolve().parents[2]
ARCHIVE = f"https://github.com/{REPO}/releases/download/v1.10.0/SiberiaConnect-Portable-1.10.0.zip"
ZIP_SHA = "3b819f4e77e25ff4050c5050ebd2ed979d04ea2a978af6540bc2c88980c80bb7"
BIN_SHA = {
    "core/xray.exe": "1ca7a2cf61ba2c5d20b21a80d405b57933939751081cb289f07bd8ddf7cc3185",
    "core/sing-box.exe": "6fe4af11bf4fd485e0e454d7c060cb5ece29a2839a78ffb53759ce4dd6645161",
}
SOURCE_SHA = "485810f9284572162d7c0eac76bff89384c876dd33ccd9feb3916b484fc7d2c5"


def validate_job():
    expected = {
        "GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted", "RUNNER_OS": "Windows",
        "GITHUB_JOB": "test", "GITHUB_EVENT_NAME": "pull_request", "GITHUB_REF": "refs/pull/7/merge",
        "GITHUB_REPOSITORY": REPO, "GITHUB_HEAD_REF": "stabilization/windows", "GITHUB_BASE_REF": "main",
    }
    if os.name != "nt" or any(os.environ.get(k) != v for k, v in expected.items()):
        raise RuntimeError("Only allowed in the hosted Windows draft PR test lane")
    pr = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))["pull_request"]
    if pr["draft"] is not True or pr["head"]["repo"]["full_name"] != REPO or pr["number"] != 7:
        raise RuntimeError("Wrong pull request")


def prepare(work):
    # Never compile or publish the diagnostic URLs into the product.
    src = work / "src"
    shutil.copytree(ROOT / "src", src, ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copytree(ROOT / "assets", work / "assets")
    script = src / "AutoSelect.cs"
    original = script.read_text(encoding="utf-8-sig")
    if hashlib.sha256(original.encode()).hexdigest() != SOURCE_SHA:
        raise RuntimeError("Review the probe destinations before rerunning this test")
    labels = iter(["probe", "verify", "trace", "bulk", "bulk", "alt", "base"])
    # The sole other URL in this file is the existing local proxy itself.
    pattern = r'"https?://(?!127\.0\.0\.1)[^"]+"'
    text, count = re.subn(pattern, lambda _: f'"http://127.0.0.1:1/{next(labels)}"', original)
    if count != 7 or re.search(pattern, text):
        raise RuntimeError("Unexpected diagnostics in isolated client")
    script.write_text(text, encoding="utf-8")
    project = work / "tests" / "LoopbackSmoke"
    project.mkdir(parents=True)
    shutil.copyfile(Path(__file__).with_name("Program.cs"), project / "Program.cs")
    # Same self-contained Windows test settings and application reference as the WebView2 smoke.
    shutil.copyfile(ROOT / "tests/WebView2Smoke/WebView2Smoke.csproj", project / "LoopbackSmoke.csproj")
    return project


def extract(archive, output, work):
    if hashlib.sha256(archive.read_bytes()).hexdigest() != ZIP_SHA:
        raise RuntimeError("Public release hash mismatch")
    (output / "core").mkdir()
    with zipfile.ZipFile(archive) as z:
        for name, sha in BIN_SHA.items():
            data = z.read(name)
            if hashlib.sha256(data).hexdigest() != sha:
                raise RuntimeError("Unexpected engine hash")
            # Deliberately omit geo data (the app's fallback configuration)
            # and never place the TUN binary where the application can run it.
            target = output / name if name == "core/xray.exe" else work / "sing-box.exe"
            target.write_bytes(data)


def main():
    validate_job()
    with tempfile.TemporaryDirectory(prefix="sc-local-", dir=os.environ["RUNNER_TEMP"]) as folder:
        work = Path(folder)
        project = prepare(work)
        version = (ROOT / "VERSION").read_text().strip()
        subprocess.run(["dotnet", "build", "LoopbackSmoke.csproj", "-c", "Release", f"-p:Version={version}",
                        "-warnaserror:MSB3277"], cwd=project, check=True, timeout=180)
        output = project / "bin/Release/net8.0-windows/win-x64"
        archive = work / "official.zip"
        with urllib.request.urlopen(ARCHIVE, timeout=90) as r, archive.open("wb") as target:
            shutil.copyfileobj(r, target)
        extract(archive, output, work)
        # No repository credentials or proxy settings in child processes. Only
        # validate the generated TUN configuration; never start an adapter.
        system = os.environ["SystemRoot"]
        env = {"SystemRoot": system, "WINDIR": system, "PATH": str(Path(system) / "System32"),
               "TEMP": folder, "TMP": folder, "USERPROFILE": folder, "LOCALAPPDATA": folder}
        subprocess.run([work / "sing-box.exe", "check", "-c", Path(sys.argv[1]).resolve()],
                       cwd=work, env=env, check=True, timeout=30)
        print("PASS loopback: TUN configuration syntax only (no adapter)", flush=True)
        subprocess.run([output / "LoopbackSmoke.exe"], cwd=output, env=env, check=True, timeout=90)


if __name__ == "__main__":
    main()
