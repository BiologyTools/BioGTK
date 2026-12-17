# Advanced setup

See the README for BioGTK installation on [Windows](README.md#windows-installation), [macOS](README.md#macos-installation), and [Linux](README.md#linux-installation).

## Micro-SAM2

BioGTK's **Run Micro-SAM2** command uses two files from the same export, `micro-sam2-encoder.onnx` and `micro-sam2-decoder.onnx`. You can reuse the pair on another computer. If you already have both files, skip to [Install the model files](#install-the-model-files).

### Export the models

Install [Miniforge](https://conda-forge.org/download/) for your platform. On Windows, open **Miniforge Prompt**. On macOS and Linux, open a terminal initialized for Miniforge. Run the following from the BioGTK source checkout, in the directory containing `BioGTK.csproj`. [Micro-SAM installation guide](https://computational-cell-analytics.github.io/micro-sam/micro_sam.html#from-conda)

```sh
mamba create -n biogtk-microsam2 --override-channels -c conda-forge "micro_sam>=2,<3" python=3.12 onnx onnxruntime
conda activate biogtk-microsam2
python Source/ML/export_micro_sam2.py ./microsam2-models
```

The exporter downloads the `hvit_t_cells` microscopy checkpoint by default, exports both ONNX files, and checks their predictions against PyTorch. Use `--model` to select another checkpoint listed by `python Source/ML/export_micro_sam2.py --help`. Python is only needed for export. [BioGTK exporter](Source/ML/export_micro_sam2.py)

For a pip-based setup, follow the upstream platform instructions in an isolated Python 3.12 environment, install `onnx` and `onnxruntime`, and run the same exporter. [Micro-SAM pip instructions](https://computational-cell-analytics.github.io/micro-sam/micro_sam.html#from-pip)

For a Linux ARM64 target, export the pair on Windows x64, macOS Apple Silicon, or Linux x64 and copy both files to the target. Micro-SAM documents a conda-forge installation limitation on Linux ARM64. [Micro-SAM installation FAQ](https://computational-cell-analytics.github.io/micro-sam/micro_sam.html#installation-questions)

### Install the model files

Copy both files from `microsam2-models` directly into the directory for your installation.

| Platform or installation | Micro-SAM2 model directory |
| --- | --- |
| Windows installer | `%LOCALAPPDATA%\Programs\BioGTK\bin` by default, or `bin` inside the installation directory you chose |
| Windows portable ZIP | The `bin` directory inside the extracted ZIP, beside `BioGTK.dll` |
| macOS Apple Silicon DMG | `~/Library/Application Support/BioGTK` |
| Linux x64 or ARM64 tarball | The extracted application directory containing `BioGTK.dll` |
| Build run outside a packaged macOS `.app` | The application output directory containing `BioGTK.dll` |

For the packaged macOS app, create the destination directory if needed. From the directory where you exported the models, run the following.

```sh
model_dir="$HOME/Library/Application Support/BioGTK"
mkdir -p "$model_dir"
cp ./microsam2-models/micro-sam2-encoder.onnx ./microsam2-models/micro-sam2-decoder.onnx "$model_dir/"
```

Use `BioGTK-macos-arm64.dmg` for Micro-SAM2 inference on macOS. The packaged macOS ONNX runtime requires Apple Silicon. [BioGTK macOS installation](README.md#macos-installation)

Open a microscopy image and choose **Run Micro-SAM2**. Use the point or rectangle tool to prompt a mask on the current plane, or use automatic segmentation to sample points across the stack. **Run SAM Encode** refreshes the selected plane after editing it.

If BioGTK reports missing model files, use the directory shown in the error. Both files go directly in that directory. The older `micro-sam-encoder.onnx` and `micro-sam-decoder.onnx` belong to the previous Micro-SAM tool.

## Tiled ONNX inference

Use **Run → Run ONNX on Selected Region…** to apply an exported segmentation model to a rectangle on a pyramidal image. BioGTK reads tiles from a native pyramid level backed by OpenSlide, Bio-Formats, or OME-Zarr. On macOS, use the Apple Silicon package for ONNX inference. [macOS installation](README.md#macos-installation)

### Run a model on a selected region

1. Open a pyramidal image and navigate to the Z, C, and T plane you want to process.
2. Draw a rectangle around the region, then select that single rectangle with the **Move** tool.
3. Choose **Run → Run ONNX on Selected Region…** and browse to your local `.onnx` model.
4. Choose a **Pyramid level**, **Output channel**, and **Output score threshold**. Adjust the dynamic tile size, tile context, and input scaling to match the model.
5. Select **Run**. Use **Cancel** to stop inference, **Discard** to dismiss the preview, or **Keep Mask** to add it as an annotation. Keeping the mask supports Undo and Redo.

**Tile context** adds overlapping pixels around each tile. BioGTK stitches the central predictions into a single mask. The preview supports up to 16,777,216 pixels and 8,192 pixels per side at the selected level. For larger selections, use a coarser pyramid level or a smaller rectangle.

### Supported ONNX models

| Model property | Requirement |
| --- | --- |
| Image input | One `float32` tensor in `[N, C, H, W]` (NCHW) layout. BioGTK runs one tile at a time, so the batch dimension must be `1` or dynamic. The channel dimension must be fixed at `1` or `3`. |
| Tile dimensions | Height and width may be fixed, dynamic, or a mix of the two, with up to 2,048 pixels per side. The **Dynamic tile size** setting supplies each dynamic dimension and defaults to 256 px. |
| Segmentation output | A `float32` tensor shaped `[1, C, H, W]`, `[1, H, W]`, or `[H, W]`. Output height and width must match the input tile. BioGTK uses the first compatible output that contains the requested channel. |
| Output channel and threshold | Channels are numbered from 1. BioGTK marks pixels whose selected output score is greater than or equal to the threshold. Set the threshold in the model's output units, such as probabilities or logits. |
| Input scaling | **Scale unsigned samples to [0, 1]** is enabled by default and divides unsigned samples by the maximum of their storage type. Signed samples and floating-point samples retain their values. Clear the setting when the model expects raw unsigned values. |

For example, a model with input `[1, 3, 512, 512]` and output `[1, 2, 512, 512]` can use output channel 1 or 2. Choose the channel that represents the class you want to keep.

### Try the example on a slide

Use [intensity-mask.onnx](Source/ML/examples/intensity-mask.onnx) to test the tiled workflow. It takes one float32 channel with dynamic height and width. Its two output channels score brightness (`x`) and darkness (`1 - x`) for each pixel, where `x` is the input intensity. This example produces an intensity mask and uses no trained weights.

1. Open a pyramidal brightfield slide such as an H&E slide. If you need a sample, download `svs.tar` (about 63 MB), extract it, and open `svs/239551.svs`. [WSILabs sample slide release](https://github.com/WSILabs/wsi-fixtures/releases/tag/v8)
2. Zoom to a tissue edge where both stained tissue and light background are visible. Draw a small rectangle across the edge and select it with the **Move** tool.
3. Choose **Run → Run ONNX on Selected Region…** and open `intensity-mask.onnx` from the repository's `Source/ML/examples` folder.
4. Choose a native pyramid level close to your current zoom. Set **Dynamic tile size** to `256`, **Tile context** to `16`, **Output channel** to `2`, and **Output score threshold** to `0.25`. Leave **Scale unsigned samples to [0, 1]** enabled.
5. Select **Run**. For an unsigned slide, the overlay covers pixels whose normalized intensity is `0.75` or less. Raise the threshold to keep only darker pixels, or lower it to include lighter pixels. Choose **Keep Mask** to add the result as an undoable annotation.
