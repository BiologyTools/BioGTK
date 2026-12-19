"""Check that a mounted BioGTK bundle opens stack and pyramidal test images."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

import numpy as np
import tifffile


def create_zarr(folder):
    folder.mkdir()
    (folder / ".zgroup").write_text(json.dumps({"zarr_format": 2}), encoding="utf-8")
    (folder / ".zattrs").write_text(json.dumps({"multiscales": [{
        "version": "0.4",
        "axes": [{"name": axis, "type": "space", "unit": "micrometer"} for axis in ("y", "x")],
        "datasets": [{"path": str(level), "coordinateTransformations": [{
            "type": "scale", "scale": [2 ** level, 2 ** level]}]} for level in range(2)],
    }]}), encoding="utf-8")
    for level, size in enumerate((64, 32)):
        array = folder / str(level)
        array.mkdir()
        metadata = {"zarr_format": 2, "shape": [size, size], "chunks": [size, size],
                    "dtype": "|u1", "order": "C", "compressor": None, "filters": None, "fill_value": 0}
        (array / ".zarray").write_text(json.dumps(metadata), encoding="utf-8")
        (array / "0.0").write_bytes(bytes([128]) * size * size)


def create_images(folder):
    stack = np.stack([np.full((96, 128), value, dtype=np.uint16) for value in (1000, 2000)])
    metadata = {"axes": "ZYX", "PhysicalSizeX": 0.5, "PhysicalSizeY": 0.5}
    tifffile.imwrite(folder / "Two planes.ome.tif", stack, ome=True, photometric="minisblack", metadata=metadata)
    tifffile.imwrite(folder / "ImageJ stack.tif", stack, imagej=True, photometric="minisblack", metadata={"axes": "ZYX"})
    tifffile.imwrite(folder / "Plain stack.tif", stack, byteorder=">", photometric="minisblack", metadata=None)
    impulse = np.zeros((32, 32), dtype=np.uint8)
    impulse[4, 4] = 128
    tifffile.imwrite(folder / "Sharpen.tif", impulse, photometric="minisblack")
    tifffile.imwrite(folder / "Sharpen stack.tif", np.stack([impulse, impulse]),
                     imagej=True, photometric="minisblack", metadata={"axes": "ZYX"})
    rgb = np.zeros((512, 512, 3), dtype=np.uint8)
    rgb[:, :, 0] = 90
    rgb[192:320, 192:320, 1] = 180
    aperio = "Aperio Image Library v12.0.0\n"
    layout = "512x512 [0,0 512x512] (128x128) RGB|AppMag = 20|MPP = 0.5"
    with tifffile.TiffWriter(folder / "Åperio slide.svs") as writer:
        writer.write(rgb, tile=(128, 128), photometric="rgb", description=aperio + layout, metadata=None)
        writer.write(rgb[::8, ::8], photometric="rgb", description=aperio + "thumbnail", metadata=None)
        # SVS identifies planes with nonzero subfile types or no description
        # as associated images, so use a described IFD for the reduced level.
        writer.write(rgb[::2, ::2], tile=(128, 128), photometric="rgb", description=aperio + "layer", metadata=None)
    create_zarr(folder / "TwoLevels.zarr")
    return (("Two planes.ome.tif", "1000,2000"), ("ImageJ stack.tif", "1000,2000"),
            ("Plain stack.tif", "1000,2000"), ("Åperio slide.svs", "pyramid"),
            ("Sharpen.tif", "sharpen-single"), ("Sharpen stack.tif", "sharpen-stack"),
            ("TwoLevels.zarr", "zarr"))


def verify(app, slide=None, czi=None):
    executable = app / "Contents/MacOS/BioGTKApp"
    with tempfile.TemporaryDirectory(prefix="biogtk-open-images-") as temp:
        work = Path(temp)
        checks = create_images(work)
        if slide is not None:
            checks += ((slide, "svs"),)
        if czi is not None:
            checks += ((czi, "czi"),)
        probe = work / "probe"
        probe.mkdir()
        shutil.copyfile(Path(__file__).with_name("StartupHook.cs"), probe / "StartupHook.cs")
        project = probe / "OpenProbe.csproj"
        project.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
            '<Nullable>enable</Nullable></PropertyGroup></Project>',
            encoding="utf-8",
        )
        binaries = work / "binaries"
        subprocess.run(["dotnet", "build", project, "-c", "Release", "-o", binaries], check=True)
        failures = []
        for filename, expected in checks:
            print(f"Testing {filename}", flush=True)
            env = {**os.environ, "DOTNET_STARTUP_HOOKS": str(binaries / "OpenProbe.dll"),
                   "BIOGTK_OPEN_PROBE_PATH": str(work / filename), "BIOGTK_OPEN_PROBE_EXPECTED": expected}
            try:
                with subprocess.Popen([executable], env=env) as process:
                    try:
                        code = process.wait(timeout=45 if expected.startswith("sharpen-") else 75)
                        if code:
                            if code < 0 and expected.startswith("sharpen-"):
                                reports = Path.home() / "Library/Logs/DiagnosticReports"
                                for _ in range(10):
                                    report = next((p for p in reports.glob("BioGTKApp*.ips")
                                                   if f'"pid" : {process.pid},' in p.read_text(errors="replace")), None)
                                    if report is not None:
                                        print(report.read_text(errors="replace")[:32000], flush=True)
                                        break
                                    time.sleep(0.5)
                            raise subprocess.CalledProcessError(code, process.args)
                    except subprocess.TimeoutExpired:
                        try:
                            if expected.startswith("sharpen-"):
                                log = Path.home() / "Library/Application Support/BioGTK/biolog.txt"
                                if log.exists():
                                    print(log.read_text(errors="replace")[-4000:], flush=True)
                                report = work / "sharpen-sample.txt"
                                subprocess.run(["/usr/bin/sample", str(process.pid), "2", "1", "-file", report], timeout=15, check=False)
                                if report.exists():
                                    print(report.read_text(errors="replace").split("Binary Images:")[0], flush=True)
                        finally:
                            process.kill()
                            process.wait()
                        raise
            except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
                print(f"Could not open {filename}: {error}", flush=True)
                failures.append(filename)
        if failures:
            raise RuntimeError(f"Failed image-opening checks: {', '.join(map(str, failures))}")


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve(),
           Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else None,
           Path(sys.argv[3]).resolve() if len(sys.argv) > 3 else None)
