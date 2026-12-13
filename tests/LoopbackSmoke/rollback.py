"""Draft-only Inno rollback test. Never install or launch Siberia Connect.

Compile the unmodified installer [Code] section around two inert fixture files.
The fixture has no registry, shortcuts, WebView bootstrap, network or uninstaller.
"""
import ctypes
import hashlib
import os
from pathlib import Path
import subprocess
import tempfile
import time

from run import ROOT, validate_job

SOURCE_SHA = "4bb1709fa06ea4289dedcce6d6067890d8a1f8cf9d0870fb4ce7badfea35dc79"
EXE = "SiberiaConnect.exe"
STUB = r"""
using System;
using System.IO;
internal static class Marker {
    static void Main(string[] args) {
#if OLD
        const string version = "old";
#else
        const string version = "new";
#endif
        var here = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory).Name;
        File.AppendAllText(Environment.GetEnvironmentVariable("SC_FIXTURE_TRACE"),
            version + ":" + here + ":" + String.Join(" ", args) + Environment.NewLine);
    }
}
"""


def check(value, label):
    if not value:
        raise RuntimeError(label)
    print("PASS rollback: " + label, flush=True)


def digests(directory):
    return {p.name: hashlib.sha256(p.read_bytes()).digest() for p in directory.iterdir() if p.is_file()}


def build(work, env):
    compiler = Path(env["SystemRoot"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    iscc = Path(os.environ["ProgramFiles(x86)"]) / "Inno Setup 6/ISCC.exe"
    source = (ROOT / "installer/setup.iss").read_text(encoding="utf-8-sig")
    if hashlib.sha256(source.encode()).hexdigest() != SOURCE_SHA:
        raise RuntimeError("Review installer changes before running the rollback fixture")
    (work / "Marker.cs").write_text(STUB, encoding="utf-8")
    for folder, macro in (("app", "OLD"), ("payload", "NEW")):
        path = work / folder
        path.mkdir()
        (path / "sample.dat").write_text(macro)
        subprocess.run([compiler, "/nologo", "/target:winexe", "/define:" + macro,
                        "/out:" + str(path / EXE), "Marker.cs"],
                       cwd=work, env=env, check=True, timeout=30)
    header = r"""[Setup]
AppName=Offline Rollback Fixture
AppVersion=1.0.0
DefaultDirName=__TARGET__
UsePreviousAppDir=no
PrivilegesRequired=lowest
Uninstallable=no
CreateUninstallRegKey=no
CloseApplications=no
RestartApplications=no
OutputDir=out
OutputBaseFilename=fixture
[Files]
Source: "payload\SiberiaConnect.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "payload\sample.dat"; DestDir: "{app}"; Flags: ignoreversion
[Run]
Filename: "{app}\SiberiaConnect.exe"; Parameters: "--fixture-updated"; Flags: waituntilterminated
"""
    script = header.replace("__TARGET__", str(work / "app")) + "[Code]" + source.split("[Code]", 1)[1]
    (work / "fixture.iss").write_text(script, encoding="utf-8-sig")
    subprocess.run([iscc, "/Q", "fixture.iss"], cwd=work, env=env, check=True, timeout=60)


def exercise(work):
    system = os.environ["SystemRoot"]
    log = work / "trace.txt"
    env = {"SystemRoot": system, "WINDIR": system, "PATH": str(Path(system) / "System32"),
           "TEMP": str(work), "TMP": str(work), "USERPROFILE": str(work),
           "LOCALAPPDATA": str(work), "SC_FIXTURE_TRACE": str(log)}
    build(work, env)
    app = work / "app"
    copy = work / "app.rollback"
    old, new = digests(app), digests(work / "payload")
    check(old.keys() == new.keys() == {EXE, "sample.dat"} and old[EXE] != new[EXE],
          "fixture only, original installer code")

    def install(name, expected, forced=False):
        log.write_text("")
        args = [work / "out/fixture.exe", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
                "/SP-", "/DIR=" + str(app), "/LOG=" + str(work / (name + ".log"))]
        child_env = dict(env)
        if forced:
            child_env["SC_E2E_RESTORE_FAIL"] = "1"
        result = subprocess.run(args, cwd=work, env=child_env, timeout=60)
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline and expected not in log.read_text().splitlines():
            time.sleep(0.1)
        if expected not in log.read_text().splitlines():
            raise RuntimeError(f"{name}: result {result.returncode}, expected {expected}, trace: {log.read_text()}")
        return result.returncode

    # Hold only the second fixture file, readable for backup but not replaceable.
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint, ctypes.c_uint, ctypes.c_void_p,
                              ctypes.c_uint, ctypes.c_uint, ctypes.c_void_p]
    k.CreateFileW.restype = ctypes.c_void_p
    k.CloseHandle.argtypes = [ctypes.c_void_p]
    handle = k.CreateFileW(str(app / "sample.dat"), 0x80000000, 1, None, 3, 0x80, None)
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        code = install("blocked", "old:app:--update-failed")
        check(code != 0 and digests(app) == old and not copy.exists(),
              "failed replacement restored the previous files and ran the old marker")
        code = install("fallback", "old:app.rollback:--update-failed", forced=True)
        check(code != 0 and digests(copy) == old,
              "failed restore launched only the intact backup")
    finally:
        k.CloseHandle(handle)

    code = install("retry", "new:app:--fixture-updated")
    check(code == 0 and digests(app) == new and not copy.exists(),
          "next attempt repaired the directory, updated the files and removed the backup")


if __name__ == "__main__":
    validate_job()
    with tempfile.TemporaryDirectory(prefix="sc-installer-", dir=os.environ["RUNNER_TEMP"]) as folder:
        exercise(Path(folder))
