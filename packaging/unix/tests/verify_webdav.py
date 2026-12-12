#!/usr/bin/env python3
"""Verify the portable host, the WebDAV provider and a real FUSE mount on loopback."""

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import errno
import hashlib
import json
import os
import re
import select
import subprocess
import threading
import time
from email.utils import formatdate
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path, PurePosixPath
from tempfile import TemporaryDirectory
from urllib.parse import quote, unquote, urlsplit
from xml.etree import ElementTree as ET


class DavServer(ThreadingHTTPServer):
    request_queue_size = 32


class WebDav(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    files = {"/seed.bin": bytes(range(256)) * 4096}
    lost_replies = set()
    put_attempts = Counter()
    directories = {"/"}
    short_uploads = []
    lock = threading.RLock()
    dav = "{DAV:}"
    document_type = "application/xml; charset=utf-8"

    def log_message(self, *_):
        pass

    def reply(self, status, payload=b"", **headers):
        self.send_response(status)
        self.send_header("Content-Length", str(len(payload)))
        for key, value in headers.items():
            self.send_header(key.replace("_", "-"), value)
        self.end_headers()
        if self.command != "HEAD" and payload:
            self.wfile.write(payload)

    def key(self):
        return unquote(urlsplit(self.path).path).rstrip("/") or "/"

    @staticmethod
    def parent(path):
        return str(PurePosixPath(path).parent)

    def do_OPTIONS(self):
        self.reply(200, DAV="1", Allow="OPTIONS, PROPFIND, GET, HEAD, PUT, MOVE, DELETE, MKCOL")

    def do_PROPFIND(self):
        self.rfile.read(int(self.headers.get("Content-Length", 0)))
        key = self.key()
        with self.lock:
            files = self.files.copy()
            directories = self.directories.copy()
        if key not in directories and key not in files:
            self.reply(404)
            return
        keys = [key]
        if key in directories and self.headers.get("Depth") != "0":
            keys.extend(name for name in sorted(files.keys() | directories) if name != key and self.parent(name) == key)
        document = ET.Element(self.dav + "multistatus")
        for name in keys:
            response = ET.SubElement(document, self.dav + "response")
            ET.SubElement(response, self.dav + "href").text = quote(name + "/" if name != "/" and name in directories else name)
            propstat = ET.SubElement(response, self.dav + "propstat")
            prop = ET.SubElement(propstat, self.dav + "prop")
            resource = ET.SubElement(prop, self.dav + "resourcetype")
            if name in directories:
                ET.SubElement(resource, self.dav + "collection")
            else:
                data = files[name]
                ET.SubElement(prop, self.dav + "getcontentlength").text = str(len(data))
                ET.SubElement(prop, self.dav + "getetag").text = self.etag(data)
            ET.SubElement(prop, self.dav + "getlastmodified").text = formatdate(1735689600, usegmt=True)
            ET.SubElement(propstat, self.dav + "status").text = "HTTP/1.1 200 OK"
        self.reply(207, ET.tostring(document, encoding="utf-8", xml_declaration=True),
                   Content_Type=self.document_type)

    @staticmethod
    def etag(data):
        return '"' + hashlib.sha256(data).hexdigest() + '"'

    def do_GET(self):
        data = self.files.get(self.key())
        if data is None:
            self.reply(404)
            return
        if not self.matches(data):
            self.reply(412)
            return
        headers = {"ETag": self.etag(data), "Accept_Ranges": "bytes"}
        if request_range := re.fullmatch(r"bytes=(\d+)-(\d*)", self.headers.get("Range", "")):
            offset = int(request_range[1])
            last = min(len(data) - 1, int(request_range[2]) if request_range[2] else len(data) - 1)
            if offset > last:
                self.reply(416, Content_Range=f"bytes */{len(data)}")
                return
            self.reply(206, data[offset:last + 1], Content_Range=f"bytes {offset}-{last}/{len(data)}", **headers)
        else:
            self.reply(200, data, **headers)

    do_HEAD = do_GET

    def do_PUT(self):
        key = self.key()
        expected = int(self.headers["Content-Length"])
        data = self.rfile.read(expected)
        with self.lock:
            self.put_attempts[key] += 1
            if len(data) != expected:
                self.short_uploads.append((key, len(data), expected))
                self.close_connection = True
                return
            old = self.files.get(key)
            if key in self.directories or self.parent(key) not in self.directories:
                self.reply(409)
                return
            if not self.matches(old):
                self.reply(412)
                return
            self.files[key] = data
            if key in ("/lost.txt", "/changed.txt") and key not in self.lost_replies:
                # Commit the entire PUT and drop only the reply. A second writer races
                # one of the saves with different bytes of exactly the same length.
                self.lost_replies.add(key)
                if key == "/changed.txt":
                    self.files[key] = b"their edit"
                self.close_connection = True
                return
        self.reply(204 if old is not None else 201, ETag=self.etag(data))

    def matches(self, data):
        condition = self.headers.get("If-Match")
        if condition is not None and (data is None or self.etag(data) not in condition):
            return False
        return self.headers.get("If-None-Match") != "*" or data is None

    def do_MKCOL(self):
        key = self.key()
        with self.lock:
            if key in self.directories or key in self.files:
                self.reply(405)
                return
            if self.parent(key) not in self.directories:
                self.reply(409)
                return
            self.directories.add(key)
        self.reply(201)

    def do_MOVE(self):
        key = self.key()
        destination = unquote(urlsplit(self.headers["Destination"]).path).rstrip("/")
        with self.lock:
            if key not in self.files and key not in self.directories:
                self.reply(404)
                return
            if self.parent(destination) not in self.directories:
                self.reply(409)
                return
            if (not self.matches(self.files.get(key)) or
                    self.headers.get("Overwrite") == "F" and (destination in self.files or destination in self.directories)):
                self.reply(412)
                return
            for name in list(self.files):
                if name == key or name.startswith(key + "/"):
                    self.files[destination + name[len(key):]] = self.files.pop(name)
            for name in list(self.directories):
                if name == key or name.startswith(key + "/"):
                    self.directories.remove(name)
                    self.directories.add(destination + name[len(key):])
        self.reply(201)

    def do_DELETE(self):
        key = self.key()
        with self.lock:
            if key in self.directories:
                self.directories.remove(key)
            elif self.files.pop(key, None) is None:
                self.reply(404)
                return
        self.reply(204)


def verify_concurrent_worktree(mount):
    worktree = mount / "worktree"
    worktree.mkdir()
    fixture = [f"source {index:02}.txt" for index in range(24)]

    def write_copy_and_move(name):
        data = (name + "\n").encode()
        source = worktree / name
        with source.open("wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
            assert WebDav.files.get(f"/worktree/{name}") == data
        duplicate = worktree / (name + ".copy")
        duplicate.write_bytes(source.read_bytes())
        duplicate.rename(duplicate.with_suffix(".saved"))

    with ThreadPoolExecutor(max_workers=8) as files:
        list(files.map(write_copy_and_move, fixture))

    for name in fixture:
        assert (worktree / (name + ".saved")).read_bytes() == (name + "\n").encode()
        assert not (worktree / (name + ".copy")).exists()

    records = [f"{index:04}\n".encode() for index in range(32)]

    def append(record):
        with append_log.open("ab", buffering=0) as stream:
            assert stream.write(record) == len(record)

    with ThreadPoolExecutor(max_workers=8) as files:
        for name, prefix in (("append.log", b""), ("existing.log", b"x" * 131072)):
            append_log = worktree / name
            append_log.write_bytes(prefix)
            list(files.map(append, records))
            result = append_log.read_bytes()
            assert result.startswith(prefix)
            assert sorted(result[len(prefix):].splitlines(keepends=True)) == records
            assert WebDav.files[f"/worktree/{name}"] == result
    assert not WebDav.short_uploads, WebDav.short_uploads
    assert not any(" (conflict " in key for key in WebDav.files)

    def git(*args):
        env = {**os.environ, "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": os.devnull}
        return subprocess.check_output(["git", "-C", str(worktree), *args], text=True, timeout=60, env=env)

    git("init", "--quiet", "--template=")
    git("add", "--all")
    git("-c", "user.name=Drivio Test", "-c", "user.email=drivio@example.invalid", "commit", "--quiet", "-m", "Initial sources")
    source = worktree / fixture[0]
    temporary = source.with_suffix(".tmp")
    temporary.write_text("updated source\n")
    os.replace(temporary, source)
    assert git("diff", "--name-only").strip().strip('"') == fixture[0]
    git("add", "--all")
    git("-c", "user.name=Drivio Test", "-c", "user.email=drivio@example.invalid", "commit", "--quiet", "-m", "Save from editor")
    assert not git("status", "--porcelain")
    assert git("show", f"HEAD:{fixture[0]}") == "updated source\n"
    for _ in range(10):
        git("maintenance", "run", "--auto")
        assert not (worktree / ".git/objects/maintenance.lock").exists()
    print("Concurrent write, fsync, append, copy, rename and Git worktree passed.")


def verify_descriptor_release(mount):
    held = mount / "held.txt"
    replacement = mount / "replacement.txt"
    replacement.write_bytes(b"replacement")
    with held.open("wb") as writer:
        writer.write(b"live")
        writer.flush()
        os.fsync(writer.fileno())
        # Closing a duplicate flushes the file but does not release the last descriptor.
        os.close(os.dup(writer.fileno()))
        for action in (held.unlink, lambda: os.replace(replacement, held)):
            try:
                action()
            except OSError as error:
                assert error.errno == errno.EBUSY, error
            else:
                raise AssertionError("An open file was removed or replaced")
        writer.write(b" file")
    assert held.read_bytes() == b"live file"
    os.replace(replacement, held)
    assert held.read_bytes() == b"replacement"
    # A flush at the staging name must not satisfy a save to the old target's identity.
    updated = b"replacement with more data"
    with replacement.open("wb") as writer:
        writer.write(updated)
        writer.flush()
        os.close(os.dup(writer.fileno()))
        os.replace(replacement, held)
    assert held.read_bytes() == updated
    assert WebDav.files.get("/held.txt") == updated
    held.unlink()
    print("Open handles protected and closed handles released.")


def verify_lost_replies(mount):
    for name in ("lost.txt", "changed.txt"):
        (mount / name).write_bytes(b"local edit")
    with WebDav.lock:
        assert WebDav.lost_replies == {"/lost.txt", "/changed.txt"}
        assert WebDav.files["/lost.txt"] == b"local edit"
        assert WebDav.files["/changed.txt"] == b"their edit"
        copies = [(k, v) for k, v in WebDav.files.items() if " (conflict " in k]
        assert len(copies) == 1 and copies[0][0].startswith("/changed ") and copies[0][1] == b"local edit", copies
        for path in ("/lost.txt", "/changed.txt", copies[0][0]):
            assert WebDav.put_attempts[path] == 1, (path, WebDav.put_attempts[path])
    print("Lost PUT responses and simultaneous edits passed.")


def stop_session(session, mount):
    start = time.monotonic()
    session.terminate()
    for limit in (5, 20):
        try:
            session.wait(timeout=max(0, start + limit - time.monotonic()))
            print(f"Foreground disconnect took {time.monotonic() - start:.3f}s", flush=True)
            return
        except subprocess.TimeoutExpired:
            # Avoid issuing a stat through FUSE while diagnosing a stalled detach.
            info = Path("/proc/self/mountinfo")
            mounted = "unknown"
            if info.exists():
                mounted = any(row.split()[4].replace(r"\040", " ") == str(mount)
                              for row in info.read_text().splitlines())
            print(f"Disconnect still pending at {limit}s, mounted={mounted}", flush=True)
            if limit == 20:
                session.kill()
                raise


def verify(host, base, profile, mount):
    command = [str(host), "--data-root", str(profile)]
    defined = subprocess.check_output(command + ["add-webdav", base, str(mount), "WebDAV smoke"],
                                      text=True, timeout=50)
    drive_id = json.loads(defined)["Id"]
    subprocess.run(command + ["set", "--file-mode", "0640", "--directory-mode", "0750"], check=True)
    with subprocess.Popen(command + ["connect", drive_id], stdout=subprocess.PIPE, text=True) as session:
        try:
            if not select.select([session.stdout], [], [], 45)[0]:
                raise TimeoutError("mount readiness was not reported")
            line = session.stdout.readline()
            if not line:
                raise RuntimeError(f"mount failed with exit code {session.wait(timeout=10)}")
            ready = json.loads(line)
            assert Path(ready["Folder"]) == mount
            assert os.path.ismount(mount)

            mounted = json.loads(subprocess.check_output(command + ["list", "--mounted", "--json"], text=True))
            assert [d["id"] for d in mounted["drives"]] == [drive_id]
            seed = mount / "seed.bin"
            assert seed.stat().st_mode & 0o777 == 0o640 and mount.stat().st_mode & 0o777 == 0o750
            started = time.perf_counter_ns()
            assert seed.read_bytes() == WebDav.files["/seed.bin"]
            first_read = time.perf_counter_ns() - started
            started = time.perf_counter_ns()
            assert seed.read_bytes() == WebDav.files["/seed.bin"]
            repeat_read = time.perf_counter_ns() - started
            assert "seed.bin" in os.listdir(mount)

            original = mount / "upload.bin"
            renamed = mount / "renamed.bin"
            payload = b"drivio-loopback\x00" * 8192
            original.write_bytes(payload)
            deadline = time.monotonic() + 15
            while WebDav.files.get("/upload.bin") != payload:
                if time.monotonic() >= deadline:
                    raise TimeoutError("the provider did not commit the write")
                time.sleep(0.1)
            original.rename(renamed)
            assert WebDav.files.get("/renamed.bin") == payload
            renamed.unlink()
            assert "/renamed.bin" not in WebDav.files
            verify_descriptor_release(mount)
            verify_concurrent_worktree(mount)
            verify_lost_replies(mount)
            seed.chmod(0o740)
            moved_seed = seed.with_name("seed moved.bin")
            seed.rename(moved_seed)
            assert moved_seed.stat().st_mode & 0o777 == 0o740
            moved_seed.rename(seed)
            assert seed.stat().st_mode & 0o777 == 0o740
        finally:
            if session.poll() is None:
                stop_session(session, mount)
        assert session.returncode == 0
    assert not os.path.ismount(mount)
    subprocess.run(command + ["mount", drive_id], check=True, timeout=45)
    try:
        assert os.path.ismount(mount)
        assert (mount / "seed.bin").stat().st_mode & 0o777 == 0o740
    finally:
        subprocess.run(command + ["unmount", "--all", "--yes"], check=True, timeout=45)
    assert not os.path.ismount(mount)
    print(json.dumps({"connect_ms": round(ready["ConnectMilliseconds"], 2),
                      "first_read_ms": round(first_read / 1e6, 2),
                      "repeat_read_ms": round(repeat_read / 1e6, 2),
                      "read_bytes": len(WebDav.files["/seed.bin"]), "write_bytes": len(payload)}))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path, help="path to a native Drivio.Portable.Host apphost")
    args = parser.parse_args()
    with TemporaryDirectory(prefix="drivio-webdav-") as temporary, DavServer(("127.0.0.1", 0), WebDav) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        root = Path(temporary)
        mount = root / "mount"
        mount.mkdir(mode=0o700)
        try:
            verify(args.host.resolve(strict=True), f"http://127.0.0.1:{server.server_port}/", root / "profile", mount)
        finally:
            server.shutdown()
            worker.join()


if __name__ == "__main__":
    main()
