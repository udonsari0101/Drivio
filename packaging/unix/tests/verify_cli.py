"""Exercise the packaged CLI against an isolated profile; no remote account is needed."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid
from concurrent.futures import ThreadPoolExecutor


def verify(executable, root):
    env = dict(os.environ)
    instance = "cli-" + uuid.uuid4().hex[:12]
    host = None
    if os.name == "nt":
        env.update(DRIVIO_PORTABLE="1", DRIVIO_DATA_ROOT=str(root))
        host = subprocess.Popen([str(executable.with_name("Drivio.Host.exe")), "--instance", instance,
                                 "--data-root", str(root), "--no-autoconnect"], env=env)
        prefix, suffix = [str(executable)], ["--instance", instance]
    else:
        prefix, suffix = [str(executable), "--data-root", str(root)], []

    def call(*args, ok=True, secret=None):
        result = subprocess.run([*prefix, *args, *suffix], input=secret or "", env=env,
                                text=True, capture_output=True, timeout=50)
        assert (result.returncode == 0) == ok, (args, result.returncode, result.stdout, result.stderr)
        if secret:
            assert secret.strip() not in result.stdout + result.stderr
        return result.stdout

    def add(name):
        folder = root / name
        folder.mkdir()
        return json.loads(call("add", "webdav", "http://127.0.0.1:49333/", "--label", name,
                               "--mount-path", str(folder), "--field", "anonymous=true",
                               "--mount-now=false", "--json"))["id"]

    try:
        fields = json.loads(call("providers", "sftp", "--json"))
        assert any(f["key"] == "sftpPathFromHome" for f in fields)
        assert json.loads(call("status", "--json"))["driveCount"] == 0
        with ThreadPoolExecutor(max_workers=2) as workers:
            alpha, beta = workers.map(add, ["alpha", "beta"])
        call("set", "--sort", "label", "--desc", "--cache-retention-read", "30")
        assert [r["id"] for r in json.loads(call("list", "--json"))["drives"]] == [beta, alpha]
        assert json.loads(call("list", "--mounted", "--json"))["drives"] == []
        call("edit", alpha, "--read-only", "--bandwidth-download", "8", "--label", "renamed")
        details = json.loads(call("show", "renamed", "--json"))
        assert details["behavior"]["readOnly"] and details["bandwidth"]["downloadMegabytesPerSecond"] == 8
        call("edit", alpha, "--field", "password=invalid", ok=False)
        secret = uuid.uuid4().hex
        call("edit", alpha, "--secret-stdin", "password", secret=secret + "\n")
        assert secret not in call("show", alpha, "--json")
        call("remove", alpha, ok=False)
        call("remove", alpha, "missing", "--yes", ok=False)
        assert len(json.loads(call("list", "--json"))["drives"]) == 2
        call("unmount", "--all", "--json")
        call("remove", alpha, beta, "--yes", "--json")
        assert json.loads(call("list", "--json"))["drives"] == []
    finally:
        if host is not None:
            host.terminate()
            host.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="drivio-cli-") as profile:
        verify(Path(sys.argv[1]).resolve(), Path(profile))
    print("CLI management passed")
