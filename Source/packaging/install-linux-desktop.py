#!/usr/bin/env python3
"""Register an extracted BioGTK Linux release with the desktop."""

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET


DESKTOP_ID = "org.biologytools.BioGTK"
SYSTEM_MIME_TYPES = (
    "image/tiff", "image/png", "image/jpeg", "image/bmp", "image/gif",
    "image/jp2", "application/dicom", "application/fits",
)
# Use specific suffixes so generic types such as XML and ZIP keep their associations.
MICROSCOPY_TYPES = (
    ("image/x-ome-tiff", "OME-TIFF image", "image/tiff",
     ("ome.tif", "ome.tiff", "ome.btf", "ome.tf2", "ome.tf8")),
    ("image/x-aperio-svs", "Aperio whole-slide image", "image/tiff", ("svs",)),
    ("image/x-hamamatsu-ndpi", "Hamamatsu whole-slide image", "image/tiff", ("ndpi",)),
    ("image/x-perkinelmer-qptiff", "PerkinElmer whole-slide image", "image/tiff", ("qptiff",)),
    ("image/x-zeiss-czi", "Zeiss microscopy image", None, ("czi",)),
    ("image/x-nikon-nd2", "Nikon microscopy image", None, ("nd2",)),
    ("image/x-leica-lif", "Leica microscopy image", None, ("lif",)),
    ("image/x-olympus-oir", "Olympus microscopy image", None, ("oir",)),
)


def mime_package():
    root = ET.Element("mime-info", xmlns="http://www.freedesktop.org/standards/shared-mime-info")
    for mime_type, description, parent, suffixes in MICROSCOPY_TYPES:
        entry = ET.SubElement(root, "mime-type", type=mime_type)
        ET.SubElement(entry, "comment").text = description
        if parent:
            ET.SubElement(entry, "sub-class-of", type=parent)
        for suffix in suffixes:
            ET.SubElement(entry, "glob", pattern=f"*.{suffix}")
    ET.indent(root)
    return ET.tostring(root, encoding="UTF-8", xml_declaration=True) + b"\n"


def desktop_string(value):
    return value.translate(str.maketrans({"\\": r"\\", "\n": r"\n", "\r": r"\r", "\t": r"\t"}))


def desktop_entry(executable):
    # Exec quoting is applied before the desktop file's string escaping.
    command = str(executable).replace("%", "%%")
    for char in '\\"`$':
        command = command.replace(char, "\\" + char)
    mime_types = SYSTEM_MIME_TYPES + tuple(mime_type for mime_type, *_ in MICROSCOPY_TYPES)
    icon = executable.with_name("bio.png")
    icon_value = desktop_string(str(icon)) if icon.is_file() else "applications-graphics"
    working_directory = desktop_string(str(executable.parent)).replace(" ", r"\s")
    return (
        "[Desktop Entry]\n"
        "Type=Application\n"
        "Name=BioGTK\n"
        "Comment=View and annotate microscopy images\n"
        f'Exec=/usr/bin/env "{desktop_string(command)}" %F\n'
        f"TryExec={desktop_string(str(executable))}\n"
        f"Path={working_directory}\n"
        f"Icon={icon_value}\n"
        "Terminal=false\n"
        "Categories=Graphics;Science;Biology;\n"
        f"MimeType={';'.join(mime_types)};\n"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", nargs="?", type=Path,
                        help="path to BioGTKApp (defaults to the executable next to this script)")
    parser.add_argument("--uninstall", action="store_true", help="remove the desktop registration")
    args = parser.parse_args()
    if args.uninstall and args.executable:
        parser.error("--uninstall does not take an executable path")

    data_dir = Path(os.environ.get("XDG_DATA_HOME", ""))
    if not data_dir.is_absolute():
        data_dir = Path.home() / ".local" / "share"
    desktop_file = data_dir / "applications" / f"{DESKTOP_ID}.desktop"
    mime_dir = data_dir / "mime"
    mime_file = mime_dir / "packages" / f"{DESKTOP_ID}.xml"

    tools = ("update-mime-database", "update-desktop-database")
    missing = [tool for tool in tools if shutil.which(tool) is None]
    if missing:
        parser.error(f"missing {', '.join(missing)}. On Ubuntu, install shared-mime-info and desktop-file-utils.")

    try:
        if args.uninstall:
            if desktop_file.parent.is_dir():
                desktop_file.unlink(missing_ok=True)
                subprocess.run(["update-desktop-database", str(desktop_file.parent)], check=True)
            if mime_file.parent.is_dir():
                mime_file.unlink(missing_ok=True)
                subprocess.run(["update-mime-database", str(mime_dir)], check=True)
            print("Removed the BioGTK desktop registration.")
            return

        executable = (args.executable or Path(__file__).with_name("BioGTKApp")).expanduser().resolve()
        if not executable.is_file() or not os.access(executable, os.X_OK):
            parser.error(f"BioGTKApp is missing or is not executable: {executable}")

        mime_file.parent.mkdir(parents=True, exist_ok=True)
        mime_file.write_bytes(mime_package())
        subprocess.run(["update-mime-database", str(mime_dir)], check=True)

        desktop_file.parent.mkdir(parents=True, exist_ok=True)
        desktop_file.write_text(desktop_entry(executable), encoding="utf-8")
        subprocess.run(["update-desktop-database", str(desktop_file.parent)], check=True)
    except (OSError, subprocess.CalledProcessError) as exc:
        parser.exit(1, f"Could not update the BioGTK desktop registration: {exc}\n")

    print("Registered BioGTK for Open With.")


if __name__ == "__main__":
    main()
