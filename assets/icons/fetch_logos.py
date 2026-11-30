"""Download the source logo of every storage service into logos/, and record where each one came from.

Each service lists its sources in order of preference:
  ("iconify", "<set>:<name>")  a brand icon from the Iconify API (Simple Icons first; MDI for protocols without a logo)
  ("site", "<url>")            the service's own site icon: mask-icon SVG, then apple-touch-icon, then the largest icon
  ("url", "<url>")             a logo file at a known address (the service's site, Wikimedia Commons)
  ("appstore", "<term>|<seller>|<country>")  the service's own app icon from the App Store (1024 px), checked
                               against the seller's name; used where the site only offers a tiny favicon
The first source that answers is kept as logos/<key>.<svg|png|ico>, and logos/SOURCES.json records the source URL
and, for Iconify sets, the set's licence. The logos remain the trademarks of their owners; Drivio shows them only to
identify the service a drive connects to.

Run:  python fetch_logos.py [key ...]     (network; only needed when a logo changes, the files are kept in the repo)
"""

import json
import re
import sys
import urllib.parse
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
LOGOS = HERE / "logos"
AGENT = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36"

SOURCES = {
    "akamai-linode": [("iconify", "simple-icons:akamai")],
    "alibaba-oss": [("iconify", "simple-icons:alibabacloud")],
    "amazon-s3": [("iconify", "simple-icons:amazons3")],
    "asustor-webdav": [("url", "https://www.asustor.com/images/ASUSTOR_Logo_SVG_white.svg"), ("site", "https://www.asustor.com/")],
    "azure-storage": [("iconify", "simple-icons:microsoftazure"), ("iconify", "mdi:microsoft-azure")],
    "backblaze-b2": [("iconify", "simple-icons:backblaze")],
    "box": [("iconify", "selfhst:box-dark"), ("iconify", "selfhst:box"), ("site", "https://www.box.com/")],
    "ceph": [("iconify", "simple-icons:ceph")],
    "cloudflare-r2": [("iconify", "simple-icons:cloudflare")],
    "cloudian": [("site", "https://cloudian.com/")],
    "digitalocean-spaces": [("iconify", "simple-icons:digitalocean")],
    "directcloud": [("appstore", "directcloud|DirectCloud, Inc|kr"), ("site", "https://directcloud.jp/")],
    "dreamhost": [("iconify", "logos:dreamhost"), ("site", "https://www.dreamhost.com/")],
    "dropbox": [("iconify", "simple-icons:dropbox")],
    "filebase": [("site", "https://filebase.com/")],
    "filen": [("iconify", "simple-icons:filen")],
    "ftp": [("iconify", "mdi:file-arrow-up-down")],
    "garage": [("iconify", "selfhst:garage"), ("site", "https://garagehq.deuxfleurs.fr/")],
    "google-cloud-storage": [("iconify", "simple-icons:googlecloudstorage")],
    "google-drive": [("iconify", "simple-icons:googledrive")],
    "google-photos": [("iconify", "simple-icons:googlephotos")],
    "google-workspace": [("iconify", "simple-icons:google")],
    "ibm-cloud": [("iconify", "simple-icons:ibmcloud")],
    "idrive-e2": [("appstore", "idrive online backup|IDrive Inc|us"), ("site", "https://www.idrive.com/s3-storage-e2/")],
    "ionos": [("iconify", "simple-icons:ionos")],
    "iptime-webdav": [("url", "https://iptime.com/mobile/iptime-logo-1000.png"), ("url", "https://upload.wikimedia.org/wikipedia/commons/e/ef/IpTime_Logo.jpg")],
    "koofr": [("appstore", "koofr|Koofr d.o.o|kr"), ("site", "https://koofr.eu/")],
    "leviia": [("site", "https://www.leviia.com/")],
    "local-folder": [("iconify", "mdi:folder")],
    "mailru-cloud": [("site", "https://cloud.mail.ru/"), ("iconify", "mdi:mail-ru")],
    "mega": [("iconify", "simple-icons:mega")],
    "mega-s4": [("site", "https://mega.io/objectstorage"), ("iconify", "simple-icons:mega")],
    "minio": [("iconify", "simple-icons:minio")],
    "naver-cloud": [("iconify", "simple-icons:naver"), ("site", "https://www.ncloud.com/")],
    "naver-mybox": [("appstore", "naver mybox|NAVER Corp|kr"), ("site", "https://mybox.naver.com/")],
    "naver-works": [("site", "https://naver.worksmobile.com/")],
    "nextcloud": [("iconify", "simple-icons:nextcloud")],
    "nhn-cloud": [("site", "https://www.nhncloud.com/")],
    "onedrive": [("iconify", "simple-icons:microsoftonedrive"), ("iconify", "mdi:microsoft-onedrive")],
    "opendrive": [("site", "https://www.opendrive.com/")],
    "oracle-cloud": [("iconify", "simple-icons:oracle")],
    "owncloud-webdav": [("iconify", "simple-icons:owncloud")],
    "pcloud": [("iconify", "selfhst:pcloud-dark"), ("iconify", "selfhst:pcloud"), ("site", "https://www.pcloud.com/")],
    "premiumize": [("site", "https://www.premiumize.me/")],
    "qnap-webdav": [("iconify", "simple-icons:qnap")],
    "s3-compatible": [("iconify", "mdi:bucket")],
    "sas-lsaf": [("iconify", "file-icons:sas"), ("site", "https://www.sas.com/")],
    "sftp": [("iconify", "mdi:console-network")],
    "sharepoint": [("iconify", "simple-icons:microsoftsharepoint"), ("iconify", "mdi:microsoft-sharepoint")],
    "storj": [("iconify", "selfhst:storj-dark"), ("iconify", "selfhst:storj"), ("site", "https://www.storj.io/")],
    "sugarsync": [("site", "https://www.sugarsync.com/")],
    "synology-c2": [("site", "https://c2.synology.com/"), ("iconify", "simple-icons:synology")],
    "synology-webdav": [("iconify", "simple-icons:synology")],
    "tencent-cos": [("iconify", "thesvg:tencentcloud"), ("site", "https://www.tencentcloud.com/")],
    "uloz-to": [("site", "https://uloz.to/")],
    "wasabi": [("iconify", "simple-icons:wasabi")],
    "wd-webdav": [("iconify", "simple-icons:westerndigital")],
    "webdav": [("iconify", "mdi:web")],
    "yandex-disk": [("appstore", "yandex disk|DIRECT CURSUS|ru"), ("site", "https://disk.yandex.com/")],
}


def get(url, binary=True, agent=AGENT, referer=None):
    headers = {"User-Agent": agent, "Accept": "*/*"}
    if referer:
        headers["Referer"] = referer
    request = urllib.request.Request(url, headers=headers)
    with urllib.request.urlopen(request, timeout=25) as response:
        data = response.read()
        return (data, response.headers.get_content_type(), response.geturl())


def from_iconify(name):
    prefix, icon = name.split(":", 1)
    data, _, url = get(f"https://api.iconify.design/{prefix}/{icon}.svg")
    if not data.lstrip().startswith(b"<svg"):
        raise ValueError("not an svg")
    return data, "svg", url


ICON_LINK = re.compile(r"<link\b[^>]*>", re.I)
ATTR = re.compile(r'([a-zA-Z-]+)\s*=\s*("[^"]*"|\'[^\']*\'|[^\s>]+)')


def from_site(page):
    html, _, final = get(page)
    text = html.decode("utf-8", "replace")
    candidates = []
    for tag in ICON_LINK.findall(text):
        attrs = {k.lower(): v.strip("'\"") for k, v in ATTR.findall(tag)}
        rel = attrs.get("rel", "").lower()
        href = attrs.get("href")
        if not href or "icon" not in rel:
            continue
        url = urllib.parse.urljoin(final, href)
        sizes = attrs.get("sizes", "")
        size = max((int(n) for n in re.findall(r"(\d+)x\d+", sizes)), default=0)
        kind = "svg" if url.lower().split("?")[0].endswith(".svg") or attrs.get("type", "") == "image/svg+xml" else "raster"
        rank = (2 if "mask-icon" in rel else 1 if kind == "svg" else 0, size if kind != "svg" else 0,
                1 if "apple-touch-icon" in rel else 0)
        candidates.append((rank, url, kind))
    candidates.append(((0, 0, 0), urllib.parse.urljoin(final, "/favicon.ico"), "raster"))
    for _, url, kind in sorted(candidates, key=lambda c: c[0], reverse=True):
        try:
            data, content_type, real = get(url)
        except Exception:
            continue
        if data.lstrip()[:5].lower() in (b"<svg ", b"<?xml") and b"<svg" in data[:400]:
            return data, "svg", real
        if data[:8] == b"\x89PNG\r\n\x1a\n":
            return data, "png", real
        if data[:4] == b"\x00\x00\x01\x00":
            return data, "ico", real
        if data[:3] == b"\xff\xd8\xff":
            return data, "jpg", real
    raise ValueError("no icon found")


def from_url(url):
    parts = urllib.parse.urlsplit(url)
    if parts.netloc.endswith("wikimedia.org"):
        data, _, real = get(url, agent="DrivioIconFetcher/1.0 (build script; python-urllib)")
    else:
        data, _, real = get(url, referer=f"{parts.scheme}://{parts.netloc}/")
    for magic, ext in ((b"\x89PNG", "png"), (b"\xff\xd8\xff", "jpg"), (b"\x00\x00\x01\x00", "ico")):
        if data.startswith(magic):
            return data, ext, real
    if b"<svg" in data[:400]:
        return data, "svg", real
    raise ValueError("not an image")


def from_appstore(query):
    term, seller, country = query.split("|")
    data, _, _ = get("https://itunes.apple.com/search?" + urllib.parse.urlencode(
        {"term": term, "entity": "software", "limit": 8, "country": country}))
    for result in json.loads(data).get("results", []):
        if seller.lower() in result.get("sellerName", "").lower():
            url = result["artworkUrl512"].rsplit("/", 1)[0] + "/1024x1024bb.png"
            image, _, real = get(url)
            if image[:4] == bytes([0x89, 0x50, 0x4E, 0x47]):
                return image, "png", real
    raise ValueError("no app by " + seller)


def licences(prefixes):
    if not prefixes:
        return {}
    data, _, _ = get("https://api.iconify.design/collections?prefixes=" + ",".join(sorted(prefixes)))
    info = json.loads(data)
    return {p: (v.get("license", {}).get("title"), v.get("license", {}).get("url"), v.get("name")) for p, v in info.items()}


def main(keys):
    LOGOS.mkdir(exist_ok=True)
    record_path = LOGOS / "SOURCES.json"
    record = json.loads(record_path.read_text(encoding="utf-8")) if record_path.exists() else {}
    for key in keys:
        for source, target in SOURCES[key]:
            try:
                fetch = {"iconify": from_iconify, "site": from_site, "url": from_url, "appstore": from_appstore}[source]
                data, ext, url = fetch(target)
            except Exception as error:
                print(f"{key}: {source} {target} failed ({error.__class__.__name__}: {error})")
                continue
            for old in LOGOS.glob(f"{key}.*"):
                if old.suffix != ".json":
                    old.unlink()
            (LOGOS / f"{key}.{ext}").write_bytes(data)
            record[key] = {"source": source, "id": target if source == "iconify" else None, "url": url, "file": f"{key}.{ext}"}
            print(f"{key}: {ext} from {url}")
            break
        else:
            print(f"{key}: NO LOGO")
    sets = {v["id"].split(":")[0] for v in record.values() if v.get("id")}
    for prefix, (title, url, name) in licences(sets).items():
        for value in record.values():
            if value.get("id", "") and value["id"].startswith(prefix + ":"):
                value["set"], value["licence"], value["licence_url"] = name, title, url
    record_path.write_text(json.dumps(dict(sorted(record.items())), indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main(sys.argv[1:] or list(SOURCES))
