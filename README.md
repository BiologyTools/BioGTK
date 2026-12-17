# BioGTK
![BioGTK](https://github.com/BiologyTools/Bio/blob/master/banner.jpg)

A .NET application & library for editing & annotating various microscopy image formats. Supports all bioformats supported images. Integrates with ImageJ, running ImageJ filters & macro functions. Check out the wiki for [library usage.](https://github.com/BiologyTools/BioGTK/#Usage) or check out the [documentation.](https://biologytools.github.io/) Supports Windows, Linux and Mac. For Windows & Mac see installation instructions.

[![NuGet version (BioGTK)](https://img.shields.io/nuget/v/BioGTK.svg?style=flat-square)](https://www.nuget.org/packages/BioGTK/6.5.0)
[![NuGet version (BioGTK)](https://img.shields.io/nuget/dt/BioGTK?color=g)](https://www.nuget.org/packages/BioGTK/6.5.0) [![DOI](https://zenodo.org/badge/DOI/10.5281/zenodo.8122239.svg)](https://doi.org/10.5281/zenodo.8122239)
## Features

- C# scripting with sample tool-script and other sample scripts in "/Scripts/" folder. [See samples.](https://github.com/BiologyTools/Bio-Scripts)

- Supports running ImageJ macro commands on images open in Bio. Console to run ImageJ macro commands and Bio C# scripts.

- Supports viewing & creating pyramidal images with multiple resolutions. Like whole slide images.

- Stitch images at varying resolutions into single pyramidal image with multiple resolutions.

- Multiple view modes like Emission, and Filtered. ROI's shown for each channel can be configured in ROI Manager.

- Supports drawing shapes & colors onto 16 bit & 48 bit images, unlike System.Drawing.Graphics.

- Convenient viewing of image stacks with scroll wheel moving Z-plane and mouse side buttons scrolling C-planes.

- Editing & saving ROI's in images to OME format image stacks.

- Copy & Paste to quickly annotate images and name them easily by right click.

- Select multiple points by holding down control key, and move them by holding down control key. 

- Exporting ROI's from each OME image in a folder of images to CSV.

- Interactive and automatic segmentation with [Segment Anything 2](https://github.com/facebookresearch/sam2) or [Micro-SAM2](https://github.com/computational-cell-analytics/micro-sam/releases/tag/v2.0.1) for microscopy. [SAM2 setup](BUILDING.md#segment-anything-2) · [Micro-SAM2 setup](AdvancedSetup.md#micro-sam2)

## Dependencies
- [BioFormats.NET8](https://github.com/BiologyTools/BioFormatsNET8) [GPL3](https://www.gnu.org/licenses/gpl-3.0.en.html)
- [IKVM](http://www.ikvm.net/) [License](https://github.com/gluck/ikvm/blob/master/LICENSE)
- [AForge](http://www.aforgenet.com/) [LGPL](http://www.aforgenet.com/framework/license.html)
- [LibTiff.Net](https://bitmiracle.com/libtiff/) [BSD](https://bitmiracle.com/libtiff/)
- [Cs-script](https://github.com/oleg-shilo/cs-script/blob/master/LICENSE) [MIT](https://github.com/oleg-shilo/cs-script/blob/master/LICENSE)
- [ImageJ](https://imagej.nih.gov/ij/) (Only needed when running ImageJ macro commands)
- [ScottPlot](https://oxyplot.github.io/) [MIT](https://github.com/ScottPlot/ScottPlot/blob/main/LICENSE)
- [LibVips](https://www.libvips.org/install.html) (Optional) [LGPL]([https://www.libvips.org/install.html](https://github.com/libvips/libvips/blob/master/LICENSE))
- [Segment-Anything-CSharp](https://github.com/AIDajiangtang/Segment-Anything-CSharp) (Optional) [Apache License 2.0](https://github.com/AIDajiangtang/Segment-Anything-CSharp/blob/main/LICENSE)
- [ONNX-SAM2-Segment-Anything](https://github.com/ibaiGorordo/ONNX-SAM2-Segment-Anything) (Optional) [MIT](https://github.com/ibaiGorordo/ONNX-SAM2-Segment-Anything/blob/main/LICENSE)
- [OpenSlideGTK](https://github.com/BiologyTools/OpenSlideSharp) (Optional) [MIT](https://github.com/BiologyTools/OpenSlideSharp/blob/master/LICENSE)

## Undo and redo

Use **Edit → Undo / Redo**, or the image and ROI Manager context menus. Undo is **Ctrl+Z** and Redo is **Ctrl+Shift+Z** or **Ctrl+Y**; on macOS use **Command+Z** and **Command+Shift+Z**. Text fields keep their own editing shortcuts.

History covers annotation drawing, moving, resizing, properties, deletion, paste, imports, segmentation, pixel painting, ImageJ command results, filters, rotation, and bit-depth conversions. Each drag or bulk edit is one step. Command results share their source image's history: Undo removes the result from the workspace, and Redo restores the saved result without executing the command again.

History lasts for the current session, with up to 50 steps. Pixel snapshots use temporary files, with older steps removed above a 1 GiB history budget (the newest step is retained). Closing an image clears its associated history. Saving/exporting files, arbitrary C# scripts, and external applications' side effects are not undone.

## Saving and session recovery

An asterisk beside an image name marks unsaved annotations or pixels. Undoing back to the saved state removes the marker; Redo restores it. Closing an edited image, a tab window, or the application offers **Save / Discard / Cancel**. A cancelled or failed save keeps the documents open.

Use **File → Save changes…** to save annotations, or an OME-TIFF when pixels have changed. **Save annotations…** writes a lossless `.bgannotations` file, including masks, styles, and labels; **Open annotations…** restores one and supports Undo. Standard TIFF saves also write an annotation sidecar (`.bgannotations`, numbered per series for multi-image exports), so keep these files together. OME-TIFF and Zarr saves update the saved-state marker after successful completion.

BioGTK checkpoints the workspace every 30 seconds in the **Workspace** folder under its user-data directory (Windows: `%LOCALAPPDATA%\BioGTK`; macOS: `~/Library/Application Support/BioGTK`; Linux: `~/.local/share/BioGTK`). Annotation recovery files are separate from source images. Modified in-memory stacks get pixel checkpoints; temporary file-backed image results are copied into recovery storage. These checkpoints can require significant disk space for large processed images.

At startup, choose **Restore** to reopen the previous session or recover interrupted work. **Not now** keeps it available through **File → Restore previous session…**. Restoration includes image groups, names, the active image, Z/C/T position, pan and zoom, display modes, channel mappings, ranges, names, wavelengths, colors, and mask visibility. Missing or changed source files are reported and their recovery data is retained. Another running BioGTK instance's checkpoint is left alone.

Autosave does not make an image explicitly saved, and Undo history itself remains session-only. Save processed pyramidal images explicitly; annotation checkpoints do not replace the underlying full-resolution pyramid with edited preview pixels. Changes since the last completed checkpoint can be lost after a crash.

## Scripting
-  Save scripts into "StartupPath/Scripts" with ".cs" ending.
-  Open script editor and recorder from menu.
-  Scripts saved in Scripts folder will be loaded into script runner.
-  Use Script recorder to record program function calls and script runner to turn recorder text into working scripts. (See sample [scripts](https://github.com/BioMicroscopy/BioImage-Scripts)

## Desktop GUI recordings

1. Open **Run → GUI Recordings → Open GUI Recorder…** and choose **Record GUI**.
2. Perform the mouse and keyboard actions you want to repeat. Choose **Stop GUI recording** or press **F12**, then choose **Save…** and name the recording.
3. Choose **Edit…** after recording or opening a file. Change the delay before an action, reorder actions, or select several actions to remove. Choose **Apply** and then **Save…** to write the changes to disk.
4. Select the recording under **Run → GUI Recordings** to play it. For a recording saved in a different folder, use **Open…** and **Play** in the recorder. Press **F12** to stop playback.

New recordings group dense pointer movements and keep more samples during drags. Select **Keep all pointer movements** before recording when the exact path matters. To reduce movements in a saved file, open it and choose **Edit… → Reduce pointer movements**.

On macOS, allow BioGTK under **System Settings → Privacy & Security → Accessibility** if prompted. [Apple’s Accessibility permissions guide](https://support.apple.com/en-ie/guide/mac-help/mh43185/27/mac/27)

On Linux Wayland, place the pointer at the recording’s starting point during the countdown. Recording needs read access to the relevant devices in `/dev/input`, and replay needs write access to `/dev/uinput`. Pointer acceleration can change how far the pointer moves.

## Plugins
- Save plugin DLL's into "StartupPath/Plugins"
- Add plugins from Github repositories by clicking Update and add the url of the repository which you want to add.
- See [example plugin](https://github.com/BiologyTools/PluginExample) to create your own plugins.
- Add the BioGTK plugin repository "https://github.com/BiologyTools/BioGTK-Plugins" to your updater list.

## Models
- Save models into "StartupPath/Models" supports [BioImage.IO](https://bioimage.io/) models.
- Supports ONNX (".onnx") and PyTorch models (".pt"). For PyTorch models include the ".yaml" metadata file with the same name as the model file in the models folder.
- Follow the [advanced setup guide](AdvancedSetup.md#micro-sam2) to export and install the Micro-SAM2 model pair.

## macOS Installation

The DMG includes .NET 10, GTK 3, and the application's packaged runtime dependencies.
1. Download the DMG for your Mac from the release assets. Choose `BioGTK-macos-arm64.dmg` for Apple Silicon (M-series) or `BioGTK-macos-x64.dmg` for Intel. [BioGTK releases](https://github.com/BiologyTools/BioGTK/releases)
2. Open the DMG and drag **BioGTK.app** onto the **Applications** shortcut.
3. Eject the DMG, then open **BioGTK** from your Applications folder.
4. If MacOS blocks the first launch because the developer cannot be verified, open **System Settings > Privacy & Security**, select **Open Anyway** for BioGTK, and confirm **Open**. [Apple's first-launch instructions](https://support.apple.com/en-us/102445)
5. If MacOS still won't let the BioGTK to launch, then run this in terminal: '''xattr -dr com.apple.quarantine /Applications/BioGTK.app'''

Scripts, functions, tools, plugins, and models are stored under `~/Library/Application Support/BioGTK`. The packaged ONNX and TorchSharp runtimes for macOS require Apple Silicon. [SAM2 setup](BUILDING.md#segment-anything-2) · [Micro-SAM2 setup](AdvancedSetup.md#micro-sam2)
DMGs built by GitHub Actions are also available in the **Artifacts** section of a successful **Build macOS DMG** run. [DMG workflow](https://github.com/BiologyTools/BioGTK/actions/workflows/build-macos-dmg.yml)

## Windows Installation

1. Download **BioGTK-win-x64-Setup.exe** from the release assets. [BioGTK releases](https://github.com/BiologyTools/BioGTK/releases)
2. Run the installer, then open **BioGTK** from the Start menu. Setup installs GTK 3 and the .NET runtime for your Windows account.

For a portable copy, download **BioGTK-win-x64.zip** from the same release, select **Extract All**, and open **Start BioGTK.cmd** in the extracted folder. Keep the folders together. The ZIP includes the same .NET and GTK runtimes as the installer.
- Optionally install [OpenSlide](https://openslide.org/docs/windows/) for better navigation of whole-slide-images. Be sure to set the PATH variable correctly.
- Optionally install [CUDA](https://developer.nvidia.com/cuda-downloads) for hardware accelerated stitching as well as tile cache in graphics card memory instead of RAM.
- Optionally install [PyTorch](https://learn.microsoft.com/en-us/windows/ai/windows-ml/tutorials/pytorch-installation) for running BioImage.io models.

## Linux Installation 
- Download the latest tarball(tar.gz) from Releases as linux already includes GTK3 package.
- Optionally install [LibVips](https://www.libvips.org/install.html) for increased performance and functions with whole-slide-images.
- Optionally install [OpenSlide](http://openslide.org/) for better navigation of whole-slide-images. By running each line below as sudo.
	 ```sudo apt install software-properties-common```
	 ```sudo add-apt-repository ppa:openslide/openslide```
	 ```sudo apt install openslide-tools```
- Optionally install [CUDA](https://developer.nvidia.com/cuda-downloads) for hardware accelerated stitching as well as tile cache in graphics card memory instead of RAM.
- Optionally install [PyTorch](https://pytorch.org/) for running BioImage.io models.

## Optional Fiji or ImageJ installation

BioGTK uses bundled ImageJ when `ImageJPath` is empty or missing. To run commands
on regular images and stacks in a separate Fiji or ImageJ installation, set
`ImageJPath` in `Settings.txt` and restart BioGTK.

| Platform | Settings file | Value for `ImageJPath` |
| --- | --- | --- |
| macOS | `~/Library/Application Support/BioGTK/Settings.txt` | `/Applications/Fiji.app` or the full launcher path |
| Windows | `%LOCALAPPDATA%\BioGTK\Settings.txt` | The full path to the native Fiji or ImageJ `.exe` |
| Linux | `~/.local/share/BioGTK/Settings.txt` (or `$XDG_DATA_HOME/BioGTK/Settings.txt`) | The full path to the executable Fiji or ImageJ launcher |

Pyramidal image commands use bundled ImageJ for tile and level processing.

## Open an image in QuPath

On Windows x64, build the `QuPathLauncher` project from the QuPath.NET repository. Set `QuPathLauncherPath` in `%LOCALAPPDATA%\BioGTK\Settings.txt` to the full path of `QuPathLauncher.exe` and restart BioGTK. Select an image opened from a local file and choose **File → Open in QuPath**. QuPath opens the source file in a separate window.

## Examples
First you need to setup your project as a GTK project with .NET 8.0 as the target. 
Then in between Gtk.Application.Init() and Gtk.Application.Run() use the library as you please.
Here is an example for opening a new NodeView from BioGTKApp program.cs.
```
Console.WriteLine("Initializing GTK.");
Gtk.Application.Init();
Console.WriteLine("Creating NodeView.");
BioGTK.NodeView node = BioGTK.NodeView.Create(args);
node.Show();
Gtk.Application.Run();
```
Another example on how to open an image with a new ImageView
```
Gtk.Application.Init();
//Since we will be using the GUI we call App.Initialize();
App.Initialize();
BioImage bm = BioImage.OpenFile("F:\\TESTIMAGES\\CZI\\16Bit-ZStack.czi");
ImageView v = ImageView.Create(bm);
v.Show();
Gtk.Application.Run();
```
## Usage
```
//If you want to initialize the application call app initialize. 
//This will initialize Bioformats library as well as the rest of the application.
App.Initialize();

//Or you can create a new NodeView which will initialize the application
//as well as parse any command line arguments.
NodeView nodes = NodeView.Create(new string[]{"file"});

//You can also call BioImage.Initialize to 
//initialize just the Bioformats library.
BioImage.Initialize();

//Once initialized you can open OME, ImageJ tiff files, and Bio Tiff files with:
BioImage b = BioImage.OpenFile("file");

//Or if you want to use specifically the OME image reader you can use BioImage.OpenOME
BioImage b = BioImage.OpenOME("file");

//If you are working with a pyramidal image you can open a portion of a tiled image with OpenOME.
//BioImage.OpenOME(string file, int serie, bool tab, bool addToImages, bool tile, int tilex, int tiley, int tileSizeX, int tileSizeY)

//You can specify whether to open in a newtab as well as whether to add the image to 
//the Images.images table. As well as specify whether to open as a tile with the specified 
//tile X,Y position & tile width & height.    
BioImage.OpenOME("file",0,false,false,true,0,0,600,600);
//This will open a portion of the image as a tile and won't add it to the Images table.

//Once you have opened a tiled image with BioImage.OpenOME you can call the 
//GetTile(BioImage b, ZCT coord, int serie, int tilex, int tiley, int tileSizeX, int tileSizeY) method
// to quickly get another tile from different portion of the image. For BioGTK & BioLib
Bitmap bm = GetTile(b, new ZCT(0,0,0), 0, 100, 100, 600, 600);

//You can display an image with the ImageView control which can display
// Pyramidal, Whole-Slide, and Series of images.
ImageView v = ImageView.Create(b);

//To get the current coordinate of the ImageView you can call GetCoordinate.
ZCT cord = v.GetCoordinate();
//or to set the current coordinate
v.SetCoordinate(new ZCT(1,1,1));

//To create a point as well as any other ROI type you can call the ROI create methods.
ROI p = ROI.CreatePoint(cord, 0, 0);
ROI rect = ROI.CreateRectangle(cord, 0, 0, 100, 100);

//Usage of Graphics class for 16 & 48 bit images as well as regular bit depth images
//is very similar to System.Graphics.
//We create a new Graphics object by passing the Bitmap for BioGTK & BioLib and BufferInfo for BioCore
Graphics g = Graphics.FromImage(b.Buffers[0]);

//Then we create a pen by passing a ColorS which represent a Color with, 
//a higher bit depth (unsigned short) rather than a byte.
g.pen = new Pen(new ColorS(ushort.MaxValue, ushort.MaxValue, ushort.MaxValue));

//Then we can call the familiar methods DrawLine, DrawPolygon, FillPolygon etc.
g.DrawLine(0,0,100,100);
//Finally we dispose the Graphics object.
g.Dispose();

//Then to update the image in the viewer once we have made changes to the image we call:
v.UpdateImage();
//This will update the images of the viewer in the current coordinate plane.
v.UpdateView();

//We can also save the resulting image given the ID of the image in the Images table.
//All images opened with BioImage.OpenFile or BioImage.OpenOME are added to the 
//Images.images table with the filename as an ID.
BioImage.SaveFile("file","path");

//To convert between different pixel formats we can call for example To24Bit.
b.To24Bit();
```
## Sample Plugin

```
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
        public void KeyUpEvent(object o, KeyPressEventArgs e)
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
```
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
					BioGTK.ROI an = BioGTK.ROI.CreatePoint(cord, s.p.X, s.p.Y);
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
	return "OK";
}
}
```
