# Building BioGTK

- Clone the BioGTK repository then create a new .NET10 project named "BioGTKApp"
	- Add the following code to Program.cs
 - Then install NuGet package https://github.com/egramtel/dotnet-bundle ```<PackageReference Include="Dotnet.Bundle" Version="*" /> ``` and
```<PackageReference Include="Packaging.Targets" Version="*" />```
 - Then add this to the project file.
```
<PropertyGroup>
 <ErrorOnDuplicatePublishOutputFiles>false</ErrorOnDuplicatePublishOutputFiles>
</PropertyGroup>
```

```
using Gtk;
using BioGTK;
using Application = Gtk.Application;

namespace BioGTKApp
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            Console.WriteLine("Initializing GTK.");
            Application.Init();
            Console.WriteLine("Creating NodeView.");
            BioGTK.NodeView node = BioGTK.NodeView.Create(args);
            Console.WriteLine("Show NodeView.");
            node.Show();
            Console.WriteLine("Application.Run()");
            Application.Run();
            Console.WriteLine("Application Started.");
        }
    }
}
```
-   Then run the following dotnet build script based on your platform and CPU.
	- dotnet msbuild -t:BundleApp -p:RuntimeIdentifier=osx-x64 -p:Configuration=Release
	- dotnet msbuild -t:BundleApp -p:RuntimeIdentifier=osx-arm64 -p:Configuration=Release
	- dotnet msbuild BioGTKApp.csproj /t:CreateTarball /p:RuntimeIdentifier=linux-arm64 /p:Configuration=Release
	- dotnet msbuild BioGTKApp.csproj /t:CreateTarball /p:RuntimeIdentifier=linux-x64 /p:Configuration=Release
	- dotnet publish -c Release -r win-x64 --self-contained false /p:Platform="Any CPU" -o ./publish 	

## Automation.NET package

The repository's `NuGet.Config` restores Automation.NET from `Source/nuget`. The package includes its .NET 10 assembly and corresponding source. Consumers of the BioGTK NuGet package need this feed in their NuGet configuration while Automation.NET is distributed through this checkout.

## Linux release runtime

Linux release builds need an IKVM11 package with matching `IKVM.CoreLib.dll`, `IKVM.Java.dll`, and `IKVM.Runtime.dll` files under `runtimes/linux/lib/net8.0`. The BioGTK 6.9.0 Linux archives use the complete `8.15.6-local.1` build and share the Bio-Formats reader bundled in Fiji with BioLib.

For GitHub Actions, set `BIOGTK_LINUX_IKVM_VERSION` to the exact package version and `BIOGTK_LINUX_IKVM_FEED` to a NuGet source the runner can reach. For local builds, set `BioGTKLinuxIkvmVersion` and use `RestoreAdditionalProjectSources` for the feed or local package directory.

The ARM64 release workflow builds and bundles GLFW 3.4 on a native runner so OpenTK can open image views.

## Setting up segmentation models

### Segment Anything 2

Download the `encoder-quant.onnx` and `decoder-quant.onnx` pair from the [SAM2 ONNX release](https://github.com/ibaiGorordo/ONNX-SAM2-Segment-Anything/releases/tag/0.2.0) and place the files alongside `BioGTK.dll`. Open an image and choose **Run SAM**.

### Micro-SAM2

See [Advanced setup](AdvancedSetup.md#micro-sam2) for the exporter and platform-specific model directories.
