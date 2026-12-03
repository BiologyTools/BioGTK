# Build the macOS BioGTK DMGs

On macOS, install the .NET 10 SDK, Xcode Command Line Tools, Python 3.9 or newer, and GTK 3 and OpenSlide for your target architecture. Use the `BioGTKApp.csproj` executable project from the separate BioGTKApp checkout. That project's references should point to the BioGTK and BioLib source checkouts you want to publish.

For a native build with Homebrew GTK 3, run these commands from the BioGTK repository root.

```sh
brew install gtk+3 openslide
python3 Source/packaging/build-macos-dmg.py \
  --app-project /path/to/BioGTKApp.csproj
```

If the checkouts follow the layout referenced by `BioGTK.sln`, the script finds `BioGTKApp.csproj` automatically. It defaults to the host architecture and writes `BioGTK-macos-arm64.dmg` or `BioGTK-macos-x64.dmg` in the current directory. Use `--output` to choose another location. To build the Intel DMG on Apple Silicon, install Rosetta and pass `--arch x64 --gtk-prefix /path/to/intel-gtk-prefix`.

Each DMG contains `BioGTK.app` and an Applications shortcut. The app includes GTK 3, the .NET runtime, and Fiji.NET with IKVM. BioGTK runs its ImageJ commands and macros through the bundled runtime, so macOS users can install BioGTK without installing Fiji. Scripts, functions, tools, plugins, and models for these builds are stored under `~/Library/Application Support/BioGTK`. The current ONNX Runtime and TorchSharp packages supply macOS native libraries for Apple Silicon, so their model execution features are unavailable in the Intel build.

The packager checks that the publish output contains the IKVM11 assemblies used by Bio-Formats and the native libraries for the target architecture. If your BioGTK or BioLib checkout uses packages from a development feed, set `RestoreAdditionalProjectSources` to that feed or local package directory before running the packager.

For a build with interactive ImageJ dialogs, use BioLib with macOS dialog support and rebuild IKVM's `libawt_lwawt` target with OpenJDK's `awt.m` included. Match the bundled IKVM version and the target architecture. Pass `--biolib-project` with the path to `BioLib.csproj` and `--ikvm-awt-library` with the path to the rebuilt `libawt_lwawt.dylib`. The packager enables the shared ImageJ dialog path when that library exports `JNI_OnLoad`. Apple Silicon uses the bundled Swing look and feel because that IKVM image omits Aqua.

## Build in GitHub Actions

[Build macOS DMG](../../.github/workflows/build-macos-dmg.yml) runs on pushes to `main` and can be started manually from the Actions tab. The Apple Silicon job installs GTK and OpenSlide from Homebrew, and the Intel job installs both from conda-forge. Each job checks app startup and opens TIFF stacks and Aperio slides before uploading an ad hoc-signed DMG. When macOS grants Accessibility access to the runner, the package check also starts and stops the input hook and checks that it captures a Quartz pointer event if event posting is available.

## Sign a download for distribution

The basic command ad hoc signs the app for local testing. For a public download, pass an Apple Developer ID Application signing identity and a keychain profile configured with `xcrun notarytool store-credentials`.

```sh
python3 Source/packaging/build-macos-dmg.py \
  --app-project /path/to/BioGTKApp.csproj \
  --sign-identity 'Developer ID Application: Your Name (TEAMID)' \
  --notary-profile biogtk-notary
```

The script signs the app and DMG, waits for notarization, and staples the ticket before placing the image at the output path. Test each downloaded DMG on a Mac of the matching architecture without Homebrew or .NET. Drag the app into Applications, launch it from Finder, and open an image.

## Verify GUI recording on an installed Mac build

Use a regular desktop session with the installed `BioGTK.app`. Test with a disposable TextEdit document long enough to scroll.

If the top row controls media or volume, press **Fn–F12** or **Globe–F12** to send **F12**. [Apple’s function key guide](https://support.apple.com/en-ie/102439)

1. In BioGTK, open **Run → GUI Recordings → Open GUI Recorder…** and choose **Record GUI**. If macOS asks for Accessibility access, allow BioGTK in **System Settings → Privacy & Security → Accessibility**, then retry.
2. Move the pointer to TextEdit, click in the document, type a short line, drag to select it, and scroll. Press **F12** or click **Stop GUI recording**. Save the recording in the offered recordings folder.
3. Restore the original document contents and scroll position, then move the TextEdit window without changing its title. Select the saved recording under **Run → GUI Recordings**. Check that the pointer targets the moved document and that the click, text, drag selection, and scroll are replayed.
4. Repeat playback and press **F12** before the recorded sequence finishes. Check that replay stops and you can type and click normally afterward.
5. In a separate recording, click once inside the TextEdit document and end with **Stop GUI recording**. Save and check that the JSON has one mouse-down event (`"Kind": 2`) and one mouse-up event (`"Kind": 3`). The mouse-down event should have a `Target` with `"Backend": 1` and an `AccessibilityPath` starting with `AXWindow`. Repeat on a second display arranged above or to the left of the primary display if available.
6. With one short trackpad scroll or one mouse-wheel step, check that playback moves in the same direction by a similar distance. Repeat with the other input device if available.

For a repeatable moved-control check, open [the GUI recording fixture](gui-recording-smoke.html) as a local file in Safari. Follow the fixture’s recording and replay steps and check for **Replay passed**. The fixture moves the controls after recording, flags input sent to decoys at the original locations, and compares the settled scroll distances.
