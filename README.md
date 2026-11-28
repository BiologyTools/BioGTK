# BioGTK
![BioGTK](https://github.com/BiologyTools/Bio/blob/master/banner.jpg)

BioGTK is a .NET application and library for viewing, editing, and annotating microscopy images on Windows, macOS, and Linux. It reads microscopy formats through [Bio-Formats](https://www.openmicroscopy.org/bio-formats/) and runs ImageJ filters and macros. See the [library examples](#examples) and [project documentation](https://biologytools.github.io/).

[![NuGet version (BioGTK)](https://img.shields.io/nuget/v/BioGTK.svg?style=flat-square)](https://www.nuget.org/packages/BioGTK/)
[![NuGet downloads (BioGTK)](https://img.shields.io/nuget/dt/BioGTK?color=g)](https://www.nuget.org/packages/BioGTK/) [![DOI](https://zenodo.org/badge/DOI/10.5281/zenodo.8122239.svg)](https://doi.org/10.5281/zenodo.8122239)

## Features

- Run C# scripts and ImageJ macro commands from the console on images open in BioGTK. [Sample scripts](https://github.com/BiologyTools/Bio-Scripts)
- View and create multiresolution pyramidal images, including whole-slide images.
- Stitch images at different resolutions into a single pyramidal image.
- Switch between display modes such as **Emission** and **Filtered**. Use **ROI Manager** to choose which regions of interest (ROIs) appear for each channel.
- Draw shapes and colors directly on 16-bit and 48-bit images.
- Browse image stacks with the scroll wheel for Z planes and the mouse side buttons for channels.
- Edit ROIs and save them in OME image stacks, or export ROIs from a folder of OME images to CSV.
- Copy and paste annotations, and right-click to rename them.
- Hold **Ctrl** to select or move multiple points.
- Segment images interactively or automatically with Segment Anything 2 or the microscopy-specific Micro-SAM2 model. [Segmentation model setup](BUILDING.md#setting-up-segmentation-models)

## Dependencies

- [BioLib](https://www.nuget.org/packages/BioLib/) and [BioFormats.NET6](https://www.nuget.org/packages/BioFormats.NET6/)
- [IKVM](https://github.com/ikvmnet/ikvm) ([license](https://github.com/ikvmnet/ikvm/blob/main/LICENSE.md))
- [AForgeBio](https://www.nuget.org/packages/AForgeBio/)
- [LibTiff.NET](https://bitmiracle.com/libtiff/) (BSD)
- [CS-Script](https://github.com/oleg-shilo/cs-script) ([MIT](https://github.com/oleg-shilo/cs-script/blob/master/LICENSE))
- [ImageJ](https://imagej.net/ij/) (bundled in release packages)
- [ScottPlot](https://scottplot.net/) ([MIT](https://github.com/ScottPlot/ScottPlot/blob/main/LICENSE))
- [libvips](https://www.libvips.org/install.html) ([LGPL](https://github.com/libvips/libvips/blob/master/LICENSE))
- [Segment-Anything-CSharp](https://github.com/AIDajiangtang/Segment-Anything-CSharp) ([Apache 2.0](https://github.com/AIDajiangtang/Segment-Anything-CSharp/blob/main/LICENSE))
- [ONNX-SAM2-Segment-Anything](https://github.com/ibaiGorordo/ONNX-SAM2-Segment-Anything) ([MIT](https://github.com/ibaiGorordo/ONNX-SAM2-Segment-Anything/blob/main/LICENSE))
- [OpenSlideGTK](https://github.com/BiologyTools/OpenSlideSharp) ([MIT](https://github.com/BiologyTools/OpenSlideSharp/blob/master/LICENSE))

## Scripting

- Save C# scripts as `.cs` files in `Scripts` next to the BioGTK executable. For the macOS DMG, use `~/Library/Application Support/BioGTK/Scripts`.
- Open **Script Runner** or **Script Recorder** from the **Script** menu. Use the recorder to capture BioGTK actions and the runner to edit and run the resulting C# scripts. [Sample scripts](https://github.com/BiologyTools/Bio-Scripts)

## Plugins

- Save plugin DLLs in `Plugins` next to the BioGTK executable. For the macOS DMG, use `~/Library/Application Support/BioGTK/Plugins`.
- To install plugins from GitHub, open **Update** and add the repository URL to the list of update sites. [BioGTK plugin repository](https://github.com/BiologyTools/BioGTK-Plugins)
- Use the sample plugin as a starting point for your own. [Plugin example](https://github.com/BiologyTools/PluginExample)

## Models

- Save models in `Models` next to the BioGTK executable. For the macOS DMG, use `~/Library/Application Support/BioGTK/Models`.
- BioGTK supports ONNX (`.onnx`) and TorchScript (`.pt`) models. For a `.pt` model, put its BioImage.IO metadata in a `.yaml` file with the same basename, such as `model.pt` and `model.yaml`. [BioImage.IO](https://bioimage.io/)
- SAM2 and Micro-SAM2 use separate model paths. [Segmentation model setup](BUILDING.md#setting-up-segmentation-models)

## .NET Runtime

The Windows installer and portable ZIP, macOS DMGs, and Linux tarballs include the .NET 10 runtime. If your installation uses a system runtime, install the .NET 10 Runtime. To build BioGTK or use it in a project, install the .NET 10 SDK. [.NET 10 downloads](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) · [Build instructions](BUILDING.md)

## macOS Installation

The DMGs include .NET 10 and GTK 3. BioGTK 6.8.2 also bundles OpenSlide on both Mac architectures. [BioGTK 6.8.2 release notes](https://github.com/BiologyTools/BioGTK/releases/tag/Release-6.8.2)

1. Download `BioGTK-macos-arm64.dmg` for Apple Silicon or `BioGTK-macos-x64.dmg` for Intel. [BioGTK releases](https://github.com/BiologyTools/BioGTK/releases)
2. Open the DMG and drag **BioGTK.app** onto the **Applications** shortcut.
3. Eject the DMG and open **BioGTK** from **Applications**.

If macOS blocks the first launch because it cannot verify the developer, go to **System Settings → Privacy & Security**, choose **Open Anyway** for BioGTK, then confirm **Open**. [Apple's first-launch instructions](https://support.apple.com/en-us/102445)

Scripts, functions, tools, plugins, and models are stored under `~/Library/Application Support/BioGTK`. The packaged ONNX Runtime and TorchSharp model execution features are available on Apple Silicon. [Segmentation model setup](BUILDING.md#setting-up-segmentation-models)

You can also download DMGs from **Artifacts** in a successful **Build macOS DMG** run. [DMG workflow](https://github.com/BiologyTools/BioGTK/actions/workflows/build-macos-dmg.yml)

## Windows Installation

1. Download `BioGTK-win-x64-Setup.exe` from the release assets. [BioGTK releases](https://github.com/BiologyTools/BioGTK/releases)
2. Run the installer, then open **BioGTK** from the Start menu. The installer includes GTK 3 and .NET 10.

For a portable copy, download `BioGTK-win-x64.zip` from the same release, select **Extract All**, and open **Start BioGTK.cmd** in the extracted folder. Keep the extracted folders together. The ZIP includes GTK 3 and .NET 10.

To remove BioGTK, open **Settings → Apps → Installed apps**, select **BioGTK**, and choose **Uninstall**.

- Install OpenSlide for optional whole-slide image support. Add the directory containing the OpenSlide DLLs to `PATH`. [OpenSlide for Windows](https://openslide.org/docs/windows/)
- Install CUDA on supported NVIDIA hardware to enable optional GPU-accelerated tile stitching and caching. [CUDA downloads](https://developer.nvidia.com/cuda-downloads)

## Linux Installation

1. Download the tarball ending in `.linux-x64.tar.gz` or `.linux-arm64.tar.gz` for your architecture and extract it into a folder you plan to keep. The tarball includes .NET 10 and IKVM and uses your system's GTK 3. [BioGTK releases](https://github.com/BiologyTools/BioGTK/releases)
2. On Ubuntu 24.04, install the system libraries used by the release's startup check if they are missing.

   ```sh
   sudo apt update
   sudo apt install libgtk-3-0t64 libgl1 libxi6 libxtst6
   ```

3. From the extracted directory, start the application with `./BioGTKApp`.

### Optional desktop integration

To add BioGTK to Ubuntu Files' **Open With** menu, install Python 3 and the desktop registration utilities if needed.

```sh
sudo apt install python3 shared-mime-info desktop-file-utils
```

If your tarball includes `install-linux-desktop.py`, run it from the extracted folder as your regular user.

```sh
python3 install-linux-desktop.py
```

For a tarball without the script, run the installer from a source checkout that includes it. Pass the path to the extracted executable.

```sh
python3 Source/packaging/install-linux-desktop.py /path/to/BioGTKApp
```

Right-click a supported file and choose **Open With… → BioGTK**. Registered formats include TIFF, OME-TIFF, SVS, NDPI, QPTIFF, CZI, ND2, LIF, OIR, and common image formats. Rerun registration if you move the extracted folder. To remove registration, run the same script with `--uninstall`.

### Optional native libraries

- Install libvips for additional whole-slide image processing and faster tile operations. [libvips installation](https://www.libvips.org/install.html)
- Install OpenSlide for additional whole-slide image support. On Ubuntu 24.04, run `sudo apt install openslide-tools` to install OpenSlide and its command-line tools. [Ubuntu OpenSlide package](https://packages.ubuntu.com/noble/openslide-tools)
- Install CUDA on supported NVIDIA hardware to enable optional GPU-accelerated tile stitching and caching. [CUDA downloads](https://developer.nvidia.com/cuda-downloads)

## Optional Fiji or ImageJ Installation

BioGTK uses bundled ImageJ when `ImageJPath` is empty or missing. To run commands on regular images and stacks in a separate Fiji or ImageJ installation, set `ImageJPath` in `Settings.txt` and restart BioGTK.

| Platform | Settings file | Value for `ImageJPath` |
| --- | --- | --- |
| macOS | `~/Library/Application Support/BioGTK/Settings.txt` | `/Applications/Fiji.app` or the full launcher path |
| Windows | `%LOCALAPPDATA%\BioGTK\Settings.txt` | The full path to the native Fiji or ImageJ `.exe` |
| Linux | `~/.local/share/BioGTK/Settings.txt` (or `$XDG_DATA_HOME/BioGTK/Settings.txt`) | The full path to the executable Fiji or ImageJ launcher |

Pyramidal image commands use bundled ImageJ for tile and level processing.

## Examples

Create a GTK project that targets .NET 10 (`net10.0`) and references BioGTK. The repository includes a launcher project and the Glade interface files it uses. [Launcher project](.github/macos/BioGTKApp.csproj)

Open a `NodeView` from the GTK entry point.

```csharp
Gtk.Application.Init();
BioGTK.NodeView node = BioGTK.NodeView.Create(args);
node.Show();
Gtk.Application.Run();
```

To open an image in a separate `ImageView`, use this in an async GTK handler after initialization.

```csharp
BioLib.BioImage image = await BioLib.BioImage.OpenFile("sample.czi", tab: false);
BioGTK.ImageView view = BioGTK.ImageView.Create(image);
view.Show();
```

## Usage

Call `BioGTK.App.Initialize()` if your GTK entry point does not create a `NodeView`. The examples below use the BioLib image API from an async method after initialization.

```csharp
using AForge;
using Bio.Graphics;
using BioGTK;
using BioLib;

// Open a supported image or use the OME reader for a specific series.
BioImage image = await BioImage.OpenFile("sample.czi", tab: false);
BioImage ome = BioImage.OpenOME("sample.ome.tif", serie: 0);

// Open a 600 × 600 region without adding it to the image table.
BioImage region = BioImage.OpenOME("pyramid.ome.tif", serie: 0, tab: false,
    addToImages: false, tile: true, tilex: 0, tiley: 0, tileSizeX: 600, tileSizeY: 600);

// Read a tile from plane 0 at pyramid level 0.
BioImage pyramid = BioImage.OpenOME("pyramid.ome.tif", serie: 0);
using Bitmap tile = await pyramid.GetTile(index: 0, level: 0,
    tilex: 100, tiley: 100, tileSizeX: 600, tileSizeY: 600);

// Create a viewer and work with its Z, C, and T coordinates.
ImageView view = ImageView.Create(image);
ZCT coord = view.GetCoordinate();
view.SetCoordinate(z: 0, c: 0, t: 0);

ROI point = ROI.CreatePoint(coord, 0, 0);
ROI rectangle = ROI.CreateRectangle(coord, 0, 0, 100, 100);

// Draw on the first image buffer and refresh the viewer.
using (Graphics graphics = Graphics.FromImage(image.Buffers[0]))
{
    graphics.pen = new Pen(new ColorS(ushort.MaxValue, 0, 0), 1, image.Buffers[0].BitsPerPixel);
    graphics.DrawLine(0, 0, 100, 100);
}
view.UpdateImage();
view.UpdateView();

// Save the image by ID, or convert its pixel format.
BioImage.SaveFile("output.tif", image.ID);
image.To24Bit();
```

## Sample Plugin

```csharp
using AForge;
using BioGTK;
using Gdk;
using Gtk;
using SkiaSharp.Views.Desktop;
namespace PluginExample
{
    public class PluginExample : BioGTK.Plugin.IPlugin
    {
        public string Name => "PluginExample";
        public string MenuPath => "Tools/" + Name + ".dll";
        public bool ContextMenu => false;
        public void Execute(string[] args)
        {
        }
        public void KeyUpEvent(object o, KeyReleaseEventArgs e)
        {
        }
        public void KeyDownEvent(object o, KeyPressEventArgs e)
        {
        }
        public void ScrollEvent(object o, ScrollEventArgs args)
        {
        }
        public void Render(object sender, SKPaintSurfaceEventArgs e)
		{
		}
        public void MouseMove(object o, PointD e, MotionNotifyEventArgs buts)
        {
        }
        public void MouseUp(object o, PointD e, ButtonReleaseEventArgs buts)
        {
        }
        public void MouseDown(object o, PointD e, ButtonPressEventArgs buts)
        {
        }

    }
}
```

## Sample Tool Script
```csharp
//css_reference BioGTK.dll;
using System;
using BioGTK;
using System.Threading;
using AForge;
using Gdk;
public class Loader {

//Point ROI Tool Example
public string Load()
{
	int ind = 1;
	do
	{
		BioGTK.Scripting.State s = BioGTK.Scripting.GetState();
		if (s != null)
		{
			if (!s.processed)
			{
				if (s.type == BioGTK.Scripting.Event.Down && s.buts == 1)
				{
					ZCT cord = BioGTK.App.viewer.GetCoordinate();
					BioGTK.Scripting.LogLine(cord.ToString() + " Coordinate");
					BioLib.ROI an = BioLib.ROI.CreatePoint(cord, s.p.X, s.p.Y);
					BioGTK.ImageView.SelectedImage.Annotations.Add(an);
					BioGTK.Scripting.LogLine(cord.ToString() + " Coordinate");
					an.Text = "Point" + ind;
					ind++;
					BioGTK.Scripting.LogLine(s.ToString() + " Point");
				}
				else
				if (s.type == BioGTK.Scripting.Event.Up)
				{
					BioGTK.Scripting.LogLine(s.ToString());
				}
				else
				if (s.type == BioGTK.Scripting.Event.Move)
				{
					BioGTK.Scripting.LogLine(s.ToString());
				}
				if(s.key == Key.r)
				{
					BioGTK.Scripting.LogLine("KeyDown");
				}
				s.processed = true;
			}
		}
		if(BioGTK.Scripting.Exit("test.cs"))
		{
			return "OK";
		}
	} while (true);
}
}
```
