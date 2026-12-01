"""Add Drivio's component to the verified macFUSE 5.5.0 Installer distribution."""

import sys
from pathlib import Path
from xml.dom import minidom


def add_component(distribution, architecture, version):
    if architecture not in {"arm64", "x86_64"}:
        raise ValueError(f"Unsupported macOS architecture: {architecture}")
    document = minidom.parse(str(distribution))
    root = document.documentElement
    options, = root.getElementsByTagName("options")
    outline, = root.getElementsByTagName("choices-outline")
    script, = root.getElementsByTagName("script")
    check, = root.getElementsByTagName("installation-check")
    welcome, = root.getElementsByTagName("welcome")
    title, = root.getElementsByTagName("title")
    upstream_choices = root.getElementsByTagName("choice")
    if {node.getAttribute("id") for node in upstream_choices} != {
        "io.macfuse.installer.components.core", "io.macfuse.installer.components.preferencepane"
    } or check.getAttribute("script") != "installationCheck()":
        raise ValueError("Unexpected macFUSE installer structure")
    # Retain the upstream license, localized resources, checks, choice rules and installer plug-in.
    options.setAttribute("hostArchitectures", architecture)
    title.firstChild.data = "Drivio"
    welcome.setAttribute("file", "DrivioWelcome.html")
    welcome.setAttribute("mime-type", "text/html")
    script.appendChild(document.createCDATASection("""
        function keepInstalledMacFuse() {
            var receipt = my.target && my.target.receiptForIdentifier('io.macfuse.installer.components.core');
            if (receipt && receipt.version && system.compareVersions(receipt.version, '5.5.0') > 0) return true;
            return system.files.fileExistsAtPath('/Library/Filesystems/macfuse.fs/Contents/Info.plist') &&
                   system.files.fileExistsAtPath('/usr/local/lib/libfuse.2.dylib');
        }
    """))
    check.setAttribute("script", "keepInstalledMacFuse() || installationCheck()")
    for choice in upstream_choices:
        for attribute in ("start_selected", "start_enabled"):
            choice.setAttribute(attribute, "!keepInstalledMacFuse() && (" + choice.getAttribute(attribute) + ")")

    def element(name, **attributes):
        node = document.createElement(name)
        for key, value in attributes.items():
            node.setAttribute(key, value)
        return node

    identifier = "app.drivio.desktop"
    choice = element("choice", id=identifier, title="Drivio", start_selected="true", enabled="false")
    choice.appendChild(element("pkg-ref", id=identifier))
    root.appendChild(choice)
    outline.appendChild(element("line", choice=identifier))
    reference = element("pkg-ref", id=identifier, version=version, auth="root")
    reference.appendChild(document.createTextNode("#Drivio.component.pkg"))
    root.appendChild(reference)
    distribution.write_bytes(document.toxml(encoding="utf-8"))


if __name__ == "__main__":
    add_component(Path(sys.argv[1]), sys.argv[2], sys.argv[3])
