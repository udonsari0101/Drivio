"""Add the optional login-shell PATH component to either macOS distribution."""
import sys
from pathlib import Path
from xml.dom import minidom


def add_choice(distribution, version):
    doc = minidom.parse(str(distribution))
    root = doc.documentElement

    def append(parent, kind, **attrs):
        node = doc.createElement(kind)
        for key, value in attrs.items():
            node.setAttribute(key, value)
        parent.appendChild(node)
        return node

    options, = root.getElementsByTagName("options")
    options.setAttribute("customize", "allow")
    scripts = root.getElementsByTagName("script")
    script = scripts[0] if scripts else append(root, "script")
    script.appendChild(doc.createCDATASection("""
        function selectDrivioPath() {
            var prior = my.target && my.target.receiptForIdentifier('app.drivio.desktop');
            return !prior || system.compareVersions(prior.version, '0.1.22') < 0;
        }
    """))
    # Leave a pre-existing paths.d file intact, including one created by an administrator.
    missing = "!system.files.fileExistsAtPath('/etc/paths.d/app.drivio.cli')"
    key = "app.drivio.cli-path"
    outline, = root.getElementsByTagName("choices-outline")
    append(outline, "line", choice=key)
    choice = append(root, "choice", id=key, title="Add drivio to the terminal PATH",
                    start_selected=f"({missing}) && selectDrivioPath()", visible=missing)
    append(choice, "pkg-ref", id=key)
    reference = append(root, "pkg-ref", id=key, version=version, auth="root")
    reference.appendChild(doc.createTextNode("#Drivio.path.pkg" if root.getElementsByTagName("installation-check") else "Drivio.path.pkg"))
    distribution.write_bytes(doc.toxml(encoding="utf-8"))


if __name__ == "__main__":
    add_choice(Path(sys.argv[1]), sys.argv[2])
