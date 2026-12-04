#!/usr/bin/env python3
"""Verify the portable host, the WebDAV provider and a real FUSE mount on loopback."""

import argparse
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
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.parse import quote, unquote, urlsplit
from xml.etree import ElementTree as ET


class WebDav(BaseHTTPRequestHandler):
    files = {"/seed.bin": bytes(range(256)) * 4096}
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
        return unquote(urlsplit(self.path).path)

    def do_OPTIONS(self):
        self.reply(200, DAV="1", Allow="OPTIONS, PROPFIND, GET, HEAD, PUT, MOVE, DELETE")

    def do_PROPFIND(self):
        self.rfile.read(int(self.headers.get("Content-Length", 0)))
        key = self.key()
        files = self.files.copy()
        if key != "/" and key not in files:
            self.reply(404)
            return
        keys = [key]
        if key == "/" and self.headers.get("Depth") != "0":
            keys.extend(sorted(files))
        document = ET.Element(self.dav + "multistatus")
        for name in keys:
            response = ET.SubElement(document, self.dav + "response")
            ET.SubElement(response, self.dav + "href").text = quote(name)
            propstat = ET.SubElement(response, self.dav + "propstat")
            prop = ET.SubElement(propstat, self.dav + "prop")
            resource = ET.SubElement(prop, self.dav + "resourcetype")
            if name == "/":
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
        existed = key in self.files
        data = self.rfile.read(int(self.headers["Content-Length"]))
        self.files[key] = data
        self.reply(204 if existed else 201, ETag=self.etag(data))

    def do_MOVE(self):
        key = self.key()
        if key not in self.files:
            self.reply(404)
            return
        destination = unquote(urlsplit(self.headers["Destination"]).path)
        self.files[destination] = self.files.pop(key)
        self.reply(201)

    def do_DELETE(self):
        self.reply(204 if self.files.pop(self.key(), None) is not None else 404)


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
        finally:
            if session.poll() is None:
                session.terminate()
                try:
                    session.wait(timeout=20)
                except subprocess.TimeoutExpired:
                    session.kill()
                    raise
        assert session.returncode == 0
    assert not os.path.ismount(mount)
    subprocess.run(command + ["mount", drive_id], check=True, timeout=45)
    assert os.path.ismount(mount)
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
    with TemporaryDirectory(prefix="drivio-webdav-") as temporary, ThreadingHTTPServer(("127.0.0.1", 0), WebDav) as server:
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
