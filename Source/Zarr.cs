using AForge;
using BioLib;
using ZarrNET.Core;
using ZarrNET.Core.Nodes;
using ZarrNET.Core.Helpers;
using ZarrNET.Core.OmeZarr.Metadata;
using BioGTK;
using AxisCalibration = BioGTK.ImagePlaybackTiming.AxisCalibration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using ZarrNET;
using ZarrNET.Core;
using ZarrNET.Core.OmeZarr.Nodes;

namespace BioLib
{
    /// <summary>
    /// Bridges BioLib's BioImage to the OmeZarrWriter, exporting a full 5D
    /// image as an OME-Zarr v3 dataset on local disk.
    ///
    /// XY planes are written in tile-sized chunks so that even whole-slide
    /// images never require a full plane to be resident in memory at once.
    /// Peak allocation is bounded to a single tile (tileW × tileH × bytesPerSample).
    ///
    /// RGB-interleaved buffers are deinterleaved into separate C planes so
    /// the output array shape is always (T, C, Z, Y, X) with scalar pixels.
    ///
    /// All resolution levels present in b.Resolutions are written, producing
    /// a proper OME-NGFF multiscale pyramid.
    /// </summary>
    public static class Zarr
    {
        private const int CompatibilityTileSize = 512;

        private static readonly object s_labelColorLock = new();
        private static readonly object s_labelPublishLock = new();
        private static readonly Random s_labelColorRandom = new(unchecked((int)(DateTime.UtcNow.Ticks ^ Environment.TickCount)));
        private static readonly Dictionary<int, Color> s_generatedLabelColors = new();

        private sealed record ExportLevelInfo(
            int SourceIndex,
            int SizeX,
            int SizeY,
            ResolutionLevelDescriptor Descriptor,
            double Downsample,
            double ScaleX,
            double ScaleY,
            double PhysicalSizeX,
            double PhysicalSizeY,
            double PhysicalSizeZ)
        {
            public double AverageScale => (ScaleX + ScaleY) / 2.0;
        }

        private readonly record struct ExportLevelCalibration(AxisCalibration? Time, AxisCalibration? Z,
            AxisCalibration? Y, AxisCalibration? X);

        private sealed record CameraExportMetadata(Dictionary<string, object> Attributes,
            ImagePlaybackTiming.TiffSpatialCalibration? TiffCalibration = null, double? TiffNominalIntervalSeconds = null);

        private sealed record AssociatedLevelInfo(
            string Name,
            int SourceIndex,
            int SizeX,
            int SizeY);

        private static double NormalizePhysicalSize(double value)
        {
            return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value)
                ? value
                : 1.0;
        }

        private static double GetRootPhysicalSizeX(BioImage image)
        {
            if (image?.Resolutions != null &&
                image.Resolutions.Count > 0 &&
                image.Resolutions[0].PhysicalSizeX > 0)
                return NormalizePhysicalSize(image.Resolutions[0].PhysicalSizeX);

            return NormalizePhysicalSize(image?.PhysicalSizeX ?? 0);
        }

        private static double GetRootPhysicalSizeY(BioImage image)
        {
            if (image?.Resolutions != null &&
                image.Resolutions.Count > 0 &&
                image.Resolutions[0].PhysicalSizeY > 0)
                return NormalizePhysicalSize(image.Resolutions[0].PhysicalSizeY);

            return NormalizePhysicalSize(image?.PhysicalSizeY ?? 0);
        }

        private static double GetRootPhysicalSizeZ(BioImage image)
        {
            if (image?.Resolutions != null &&
                image.Resolutions.Count > 0 &&
                image.Resolutions[0].PhysicalSizeZ > 0)
                return NormalizePhysicalSize(image.Resolutions[0].PhysicalSizeZ);

            return NormalizePhysicalSize(image?.PhysicalSizeZ ?? 0);
        }

        // =====================================================================
        // Public entry point
        // =====================================================================

        /// <summary>
        /// Saves the full 5D content of a <see cref="BioImage"/> as an
        /// OME-Zarr v3 dataset at <paramref name="outputDir"/>.
        /// All pyramid resolution levels in <c>b.Resolutions</c> are written.
        /// </summary>
        public static void SaveZarr(BioImage b, string outputDir) => SaveZarr(b, outputDir, includeV2: false);

        /// <summary>Publishes the Zarr export after writing all requested representations.</summary>
        public static void SaveZarr(BioImage b, string outputDir, bool includeV2) =>
            SaveZarr(b, outputDir, includeV2, CancellationToken.None);

        /// <summary>Saves a Zarr export and discards staged data if cancellation is requested before publication.</summary>
        public static void SaveZarr(BioImage b, string outputDir, bool includeV2, CancellationToken cancellationToken) =>
            SaveZarr(b, outputDir, includeV2, null, null, cancellationToken);

        internal static void SaveZarr(BioImage b, string outputDir, bool includeV2,
            Action<double>? reportProgress, Action<string>? writeAnnotations, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(b);
            string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDir));
            if (Path.Exists(destination))
                throw new IOException("An item already exists at the Zarr export path. Choose a new name.");

            string parent = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(parent);
            string staging = Path.Combine(parent, $".biogtk-zarr-{Guid.NewGuid():N}.ome.zarr");
            Directory.CreateDirectory(staging);
            try
            {
                Action<double>? v3Progress = includeV2 && reportProgress != null
                    ? percent => reportProgress(percent / 2)
                    : reportProgress;
                var camera = WriteZarrV3(b, staging, v3Progress, cancellationToken);
                if (includeV2)
                {
                    Action<double>? v2Progress = reportProgress == null ? null : percent => reportProgress(50 + percent / 2);
                    WriteV2Compatibility(b, staging, v2Progress, cancellationToken, camera);
                }
                cancellationToken.ThrowIfCancellationRequested();
                writeAnnotations?.Invoke(staging);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, destination);
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }

            string imageRef = $"BioLib.Images.GetImage({JsonSerializer.Serialize(b.ID)})";
            string pathLiteral = JsonSerializer.Serialize(destination);
            Recorder.Record($"BioLib.Zarr.SaveZarr({imageRef}, {pathLiteral}, {includeV2.ToString().ToLowerInvariant()});");
        }

        private static CameraExportMetadata WriteZarrV3(BioImage b, string outputDir, Action<double>? reportProgress,
            CancellationToken cancellationToken)
        {
            // ------------------------------------------------------------------
            // 1. Resolve dimensions and data type from the BioImage
            // ------------------------------------------------------------------

            // Guard against zero-size dimensions which cause ZarrNET to throw
            // "regionStart[0] = 0 is out of bounds [0, 0)".
            if (b.SizeX <= 0 || b.SizeY <= 0 || b.SizeZ <= 0 || b.SizeC <= 0 || b.SizeT <= 0)
                throw new InvalidOperationException(
                    $"BioImage has invalid dimensions: X={b.SizeX} Y={b.SizeY} Z={b.SizeZ} C={b.SizeC} T={b.SizeT}. " +
                    "Ensure the image is fully loaded before saving as Zarr.");

            int bitsPerSample = DetermineSourceBitsPerSample(b);
            var sourcePixelFormat = DetermineSourcePixelFormat(b);
            bool sourceIsInterleavedRgb = IsInterleavedRgbFormat(sourcePixelFormat);
            int sourceChannelCount = sourceIsInterleavedRgb ? BioImage.GetBands(sourcePixelFormat) : 1;
            bool sourceIsBGRA = IsBGRAFormat(sourcePixelFormat);
            int exportChannelCount = GetExportChannelCount(b, sourceIsInterleavedRgb, sourceChannelCount);

            var bytesPerSample = bitsPerSample / 8;
            var zarrDataType   = MapDataType(bitsPerSample);
            var totalChannels  = exportChannelCount;
            int tileW = 512;
            int tileH = 512;

            // ------------------------------------------------------------------
            // 2. Build a real multiscale pyramid from b.Resolutions.
            //    BioImage may append macro/label images to the end of
            //    Resolutions, but those are exported separately as
            //    associated images. The multiscale pyramid should only
            //    contain the actual pyramid levels, in source order.
            // ------------------------------------------------------------------

            var exportLevels = BuildExportLevels(b);
            var levelDescriptors = exportLevels.Select(l => l.Descriptor).ToList();
            if (levelDescriptors.Count == 0)
            {
                levelDescriptors.Add(new ResolutionLevelDescriptor(b.SizeX, b.SizeY, 1.0));
                exportLevels.Add(new ExportLevelInfo(
                    0,
                    b.SizeX,
                    b.SizeY,
                    levelDescriptors[0],
                    1.0,
                    1.0,
                    1.0,
                    GetRootPhysicalSizeX(b),
                    GetRootPhysicalSizeY(b),
                    GetRootPhysicalSizeZ(b)));
            }

            var camera = BuildCameraExportMetadata(b, outputDir, exportLevels, cancellationToken);
            var onTileWritten = TileProgress(b, exportLevels, exportChannelCount, tileW, tileH, reportProgress);

            // ------------------------------------------------------------------
            // 3. Build the base descriptor (T/C/Z/dtype — shared by all levels)
            // ------------------------------------------------------------------

            var coord = new ZarrNET.Core.ZCT(b.SizeZ, totalChannels, b.SizeT);

            var baseDescriptor = new BioImageDescriptor(b.SizeX, b.SizeY, coord)
            {
                Name          = Path.GetFileNameWithoutExtension(b.Filename),
                DataType      = zarrDataType,
                PhysicalSizeX = exportLevels.Count > 0 ? exportLevels[0].PhysicalSizeX : GetRootPhysicalSizeX(b),
                PhysicalSizeY = exportLevels.Count > 0 ? exportLevels[0].PhysicalSizeY : GetRootPhysicalSizeY(b),
                PhysicalSizeZ = GetRootPhysicalSizeZ(b),
                ChunkY        = tileH,
                ChunkX        = tileW,
            };

            // ------------------------------------------------------------------
            // 4. Create the writer (bootstraps zarr.json metadata on disk for
            //    all levels at once)
            // ------------------------------------------------------------------

            var writer = OmeZarrWriter.CreateAsync(outputDir, baseDescriptor, levelDescriptors, cancellationToken).GetAwaiter().GetResult();

            try
            {
                // ------------------------------------------------------------------
                // 5. Stream tiles into each resolution level
                // ------------------------------------------------------------------
                for (int exportLevelIndex = 0; exportLevelIndex < exportLevels.Count; exportLevelIndex++)
                {
                    var exportLevel = exportLevels[exportLevelIndex];
                    var lvlDesc = exportLevel.Descriptor;
                    for (int t = 0; t < b.SizeT; t++)
                    {
                        for (int z = 0; z < b.SizeZ; z++)
                        {
                            for (int c = 0; c < exportChannelCount; c++)
                            {
                                if (sourceIsInterleavedRgb)
                                {
                                    WritePlaneInTiles(
                                        writer, b, lvlDesc,
                                        t, c, z,
                                        bytesPerSample, tileW, tileH,
                                        sourceLevelIndex: exportLevel.SourceIndex,
                                        scaleX: exportLevel.ScaleX,
                                        scaleY: exportLevel.ScaleY,
                                        levelIndex: exportLevelIndex,
                                        rgbChannelIndex: c % PackedZarrRgb.SamplesPerChannel,
                                        srcChannelCount: sourceChannelCount,
                                        isBGRA: sourceIsBGRA,
                                        logicalC: c / PackedZarrRgb.SamplesPerChannel,
                                        onTileWritten: onTileWritten, cancellationToken: cancellationToken).GetAwaiter().GetResult();
                                }
                                else
                                {
                                    WritePlaneInTiles(
                                        writer, b, lvlDesc,
                                        t, c, z,
                                        bytesPerSample, tileW, tileH,
                                        sourceLevelIndex: exportLevel.SourceIndex,
                                        scaleX: exportLevel.ScaleX,
                                        scaleY: exportLevel.ScaleY,
                                        levelIndex: exportLevelIndex,
                                        onTileWritten: onTileWritten, cancellationToken: cancellationToken).GetAwaiter().GetResult();
                                }
                            }
                        }
                    }
                }

                // ------------------------------------------------------------------
                // 6. Export macro/label levels as associated images, if present.
                // ------------------------------------------------------------------
                SaveAssociatedResolutionImages(
                    b,
                    outputDir,
                    zarrDataType,
                    baseDescriptor,
                    bytesPerSample,
                    tileW,
                    tileH,
                    sourcePixelFormat,
                    sourceIsInterleavedRgb,
                    sourceChannelCount,
                    exportChannelCount,
                    sourceIsBGRA, cancellationToken);
            }
            finally
            {
                writer.DisposeAsync().GetAwaiter().GetResult();
            }

            cancellationToken.ThrowIfCancellationRequested();
            WriteRootMetadata(outputDir, b, exportLevels, camera);
            return camera;
        }

        internal static decimal EstimateV2ImageBytes(BioImage image)
        {
            var format = DetermineSourcePixelFormat(image);
            bool interleaved = IsInterleavedRgbFormat(format);
            int channels = GetExportChannelCount(image, interleaved, interleaved ? BioImage.GetBands(format) : 1);
            long tilesPerPlane = CountTilesPerPlane(BuildExportLevels(image), CompatibilityTileSize, CompatibilityTileSize);
            int bytesPerSample = Math.Max(1, DetermineSourceBitsPerSample(image) / 8);
            return (decimal)tilesPerPlane * image.SizeT * image.SizeZ * channels * bytesPerSample
                * CompatibilityTileSize * CompatibilityTileSize;
        }

        private static long CountTilesPerPlane(List<ExportLevelInfo> levels, int tileWidth, int tileHeight) =>
            levels.Sum(level => ((level.SizeX + tileWidth - 1L) / tileWidth) * ((level.SizeY + tileHeight - 1L) / tileHeight));

        private static Action? TileProgress(BioImage image, List<ExportLevelInfo> levels,
            int channels, int tileWidth, int tileHeight, Action<double>? reportProgress)
        {
            if (reportProgress == null)
                return null;

            long total = CountTilesPerPlane(levels, tileWidth, tileHeight) * image.SizeT * image.SizeZ * channels;
            long written = 0;
            return () => reportProgress(++written * 100.0 / total);
        }

        // =====================================================================
        // Tiled plane writer
        // =====================================================================

        /// <summary>
        /// Walks the XY extent of a single (t, c, z) plane in tile-sized
        /// chunks at the given resolution level, fetching each tile via
        /// BioImage.GetTile and writing it as a sub-region into the Zarr array.
        /// </summary>
        private static async Task WritePlaneInTiles(
            OmeZarrWriter              writer,
            BioImage                   b,
            ResolutionLevelDescriptor  lvlDesc,
            int t, int c, int z,
            int bytesPerSample,
            int tileW, int tileH,
            int sourceLevelIndex   = 0,
            double scaleX          = 1.0,
            double scaleY          = 1.0,
            int levelIndex      = 0,
            int rgbChannelIndex = -1,
            int srcChannelCount = 1,
            bool isBGRA         = false,
            int logicalC        = -1,
            Action? onTileWritten = null, CancellationToken cancellationToken = default)
        {
            bool needsDeinterleave = rgbChannelIndex >= 0;
            int  srcC              = needsDeinterleave ? logicalC : c;
            int sourceLevel = Math.Max(0, sourceLevelIndex);
            ResolutionLevelNode? storedLevel = GetStoredZarrLevel(b, sourceLevel);
            bool packedZarr = PackedZarrRgb.IsPacked(b);

            for (int tileY = 0; tileY < lvlDesc.SizeY; tileY += tileH)
            {
                for (int tileX = 0; tileX < lvlDesc.SizeX; tileX += tileW)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Clamp to image bounds — edge tiles may be smaller.
                    int actualW = Math.Min(tileW, lvlDesc.SizeX - tileX);
                    int actualH = Math.Min(tileH, lvlDesc.SizeY - tileY);
                    int pixelCount         = actualW * actualH;
                    int interleavedBytes   = pixelCount * srcChannelCount * bytesPerSample;
                    int singleChannelBytes = pixelCount * bytesPerSample;

                    if (storedLevel != null || packedZarr)
                    {
                        byte[] sample = await ReadZarrExportSampleAsync(b, sourceLevel, storedLevel,
                            t, z, c, tileX, tileY, actualW, actualH, bytesPerSample, cancellationToken).ConfigureAwait(false);
                        await writer.WriteRegionAsync(t, c, z, tileY, tileX, actualH, actualW, sample,
                            levelIndex: levelIndex, ct: cancellationToken).ConfigureAwait(false);
                        onTileWritten?.Invoke();
                        continue;
                    }

                    int frameIndex = b.GetFrameIndex(z, srcC, t);

                    byte[]? pixelBytes = null;
                    AForge.PixelFormat tilePixelFormat = DetermineSourcePixelFormat(b);
                    bool useDirectSourceRead = sourceLevelIndex <= 0 || sourceLevelIndex < b.PyramidNativeLevelCount ||
                        (Math.Abs(scaleX - 1.0) < 0.0001 && Math.Abs(scaleY - 1.0) < 0.0001);

                    if (needsDeinterleave)
                    {
                        if (useDirectSourceRead)
                        {
                            using Bitmap tileBitmap = await b.GetTile(
                                frameIndex, Math.Max(0, sourceLevelIndex), tileX, tileY, actualW, actualH,
                                new AForge.ZCT(z, srcC, t), true).ConfigureAwait(false);

                            tilePixelFormat = tileBitmap.PixelFormat;
                            pixelBytes = tileBitmap.Bytes;
                        }
                        else
                        {
                            int srcX = Math.Max(0, (int)Math.Round(tileX * scaleX));
                            int srcY = Math.Max(0, (int)Math.Round(tileY * scaleY));
                            int srcW = Math.Max(1, (int)Math.Round(actualW * scaleX));
                            int srcH = Math.Max(1, (int)Math.Round(actualH * scaleY));

                            using Bitmap tileBitmap = await b.GetTile(
                                frameIndex, 0, srcX, srcY, srcW, srcH,
                                new AForge.ZCT(z, srcC, t), true).ConfigureAwait(false);

                            tilePixelFormat = tileBitmap.PixelFormat;
                            pixelBytes = DownsampleBgraNearest(tileBitmap.Bytes, srcW, srcH, actualW, actualH);
                        }
                    }
                    else
                    {
                        if (useDirectSourceRead)
                        {
                            pixelBytes = await b.GetTileBytesRaw(
                                frameIndex, Math.Max(0, sourceLevelIndex), tileX, tileY, actualW, actualH,
                                new AForge.ZCT(z, srcC, t)).ConfigureAwait(false);
                        }
                        else
                        {
                            int srcX = Math.Max(0, (int)Math.Round(tileX * scaleX));
                            int srcY = Math.Max(0, (int)Math.Round(tileY * scaleY));
                            int srcW = Math.Max(1, (int)Math.Round(actualW * scaleX));
                            int srcH = Math.Max(1, (int)Math.Round(actualH * scaleY));

                            var srcBytes = await b.GetTileBytesRaw(
                                frameIndex, 0, srcX, srcY, srcW, srcH,
                                new AForge.ZCT(z, srcC, t)).ConfigureAwait(false);
                            pixelBytes = DownsampleRawNearest(srcBytes, srcW, srcH, actualW, actualH, bytesPerSample);
                        }
                    }

                    if (pixelBytes == null || pixelBytes.Length == 0)
                    {
                        pixelBytes = new byte[needsDeinterleave ? interleavedBytes : singleChannelBytes];
                    }

                    if (needsDeinterleave)
                    {
                        int inferredChannelCount = srcChannelCount;
                        if (pixelCount > 0 && pixelBytes.Length > 0)
                        {
                            int inferred = pixelBytes.Length / (pixelCount * bytesPerSample);
                            if (inferred >= 1 && inferred <= 4)
                                inferredChannelCount = inferred;
                        }

                        // Ensure the buffer is the full interleaved size before
                        // extracting a single channel from it.
                        int expectedInterleavedBytes = pixelCount * inferredChannelCount * bytesPerSample;
                        if (pixelBytes.Length != expectedInterleavedBytes)
                        {
                            var trimmed = new byte[expectedInterleavedBytes];
                            Buffer.BlockCopy(pixelBytes, 0, trimmed, 0,
                                Math.Min(pixelBytes.Length, expectedInterleavedBytes));
                            pixelBytes = trimmed;
                        }

                        // For BGRA buffers the byte order is [B, G, R, A].
                        // OpenSlide SVS tiles commonly arrive as BGRA even when the
                        // nominal source pixel format is reported as 24bpp RGB.
                        bool actualIsBGRA = !UsesOmeTiffRgbSampleOrder(b) &&
                            (isBGRA || inferredChannelCount == 4 || IsBGRAFormat(tilePixelFormat));
                        int srcByteIndex = actualIsBGRA ? (2 - rgbChannelIndex) : rgbChannelIndex;

                        pixelBytes = DeinterleaveChannel(
                            pixelBytes, srcByteIndex, inferredChannelCount,
                            bytesPerSample, pixelCount);
                    }
                    else
                    {
                        // Single-channel path: trim/pad to the exact scalar size.
                        if (pixelBytes.Length != singleChannelBytes)
                        {
                            var trimmed = new byte[singleChannelBytes];
                            Buffer.BlockCopy(pixelBytes, 0, trimmed, 0,
                                Math.Min(pixelBytes.Length, singleChannelBytes));
                            pixelBytes = trimmed;
                        }
                    }

                    await writer.WriteRegionAsync(
                        t, c, z,
                        tileY, tileX,
                        actualH, actualW,
                        pixelBytes,
                        levelIndex: levelIndex, ct: cancellationToken).ConfigureAwait(false);
                    onTileWritten?.Invoke();
                }
            }
        }

        /// <summary>
        /// Copies exactly width × height × bytesPerSample from the bitmap's
        /// buffer, stripping any stride padding the bitmap format may include.
        /// </summary>
        private static byte[] ExtractRawPixels(
            Bitmap tileBitmap, int width, int height, int bytesPerSample)
        {
            int rowBytes = width * bytesPerSample;
            int totalBytes = rowBytes * height;
            var sourceBytes = tileBitmap.Bytes;

            if (sourceBytes.Length == totalBytes)
                return sourceBytes;

            var output = new byte[totalBytes];
            int sourceStride = tileBitmap.Stride;

            for (int row = 0; row < height; row++)
            {
                Buffer.BlockCopy(sourceBytes, row * sourceStride, output, row * rowBytes, rowBytes);
            }

            return output;
        }

        // =====================================================================
        // Shared helpers
        // =====================================================================

        /// <summary>
        /// Maps BioLib's per-sample bit depth to a Zarr v3 data_type string.
        /// </summary>
        private static string MapDataType(int bitsPerSample)
        {
            return bitsPerSample switch
            {
                8  => "uint8",
                16 => "uint16",
                32 => "float32",
                _  => "uint16"
            };
        }

        private static int DetermineSourceBitsPerSample(BioImage b)
        {
            if (b.Resolutions.Count > 0)
            {
                return b.Resolutions[0].PixelFormat switch
                {
                    AForge.PixelFormat.Format8bppIndexed => 8,
                    AForge.PixelFormat.Format24bppRgb => 8,
                    AForge.PixelFormat.Format32bppArgb => 8,
                    AForge.PixelFormat.Format32bppRgb => 8,
                    AForge.PixelFormat.Format16bppGrayScale => 16,
                    AForge.PixelFormat.Format48bppRgb => 16,
                    AForge.PixelFormat.Format64bppArgb => 16,
                    AForge.PixelFormat.Format64bppPArgb => 16,
                    _ => Math.Max(8, b.bitsPerPixel)
                };
            }

            return Math.Max(8, b.bitsPerPixel);
        }

        private static AForge.PixelFormat DetermineSourcePixelFormat(BioImage image)
        {
            if (image.Resolutions.Count > 0)
                return image.Resolutions[0].PixelFormat;

            if (image.Buffers.Count > 0)
                return image.Buffers[0].PixelFormat;

            return AForge.PixelFormat.Format16bppGrayScale;
        }

        private static bool IsInterleavedRgbFormat(AForge.PixelFormat format)
        {
            return format == AForge.PixelFormat.Format24bppRgb ||
                   format == AForge.PixelFormat.Format32bppArgb ||
                   format == AForge.PixelFormat.Format32bppPArgb ||
                   format == AForge.PixelFormat.Format32bppRgb ||
                   format == AForge.PixelFormat.Format48bppRgb ||
                   format == AForge.PixelFormat.Format64bppArgb ||
                   format == AForge.PixelFormat.Format64bppPArgb;
        }

        // Bio-Formats supplies OME-TIFF color samples in RGB order. OpenSlide returns BGRA.
        private static bool UsesOmeTiffRgbSampleOrder(BioImage image) =>
            image.openSlideImage == null && image.OpenSlideBase == null &&
            image.imRead?.getReader()?.GetType().FullName == "loci.formats.in.OMETiffReader";

        private static bool IsBGRAFormat(AForge.PixelFormat format)
        {
            return format == AForge.PixelFormat.Format24bppRgb ||
                   format == AForge.PixelFormat.Format32bppArgb ||
                   format == AForge.PixelFormat.Format32bppPArgb ||
                   format == AForge.PixelFormat.Format32bppRgb ||
                   format == AForge.PixelFormat.Format64bppArgb ||
                   format == AForge.PixelFormat.Format64bppPArgb;
        }

        /// <summary>
        // =====================================================================
        // ROI persistence — JSON sidecar at <outputDir>/rois.json
        // =====================================================================

        /// <summary>
        /// The file name used for the ROI sidecar that sits beside the Zarr dataset.
        /// </summary>
        public const string RoiFileName = "rois.json";

        /// <summary>
        /// Plain-old-data transfer object written to / read from <c>rois.json</c>.
        /// Every field maps 1-to-1 with the columns in BioImage's CSV format so
        /// that the two representations stay in sync.
        /// </summary>
        private sealed class RoiDto
        {
            public string RoiId        { get; set; } = "";
            public string RoiName      { get; set; } = "";
            public string Type         { get; set; } = "";
            public string Id           { get; set; } = "";
            public int    ShapeIndex   { get; set; }
            public string Text         { get; set; } = "";
            public int    Serie        { get; set; }
            public int    Z            { get; set; }
            public int    C            { get; set; }
            public int    T            { get; set; }
            public double X            { get; set; }
            public double Y            { get; set; }
            public double W            { get; set; }
            public double H            { get; set; }
            /// <summary>Points encoded as "x0,y0 x1,y1 …" (invariant culture).</summary>
            public string Points       { get; set; } = "";
            /// <summary>Stroke colour as "A,R,G,B".</summary>
            public string StrokeColor  { get; set; } = "";
            public double StrokeWidth  { get; set; }
            /// <summary>Fill colour as "A,R,G,B".</summary>
            public string FillColor    { get; set; } = "";
            public float  FontSize     { get; set; }
        }

        /// <summary>
        /// Writes all annotations on <paramref name="b"/> as a JSON sidecar
        /// file at <c>&lt;outputDir&gt;/rois.json</c>.
        ///
        /// Call this after <see cref="SaveZarr"/> so that both image data and
        /// ROIs live in the same directory and can be round-tripped together.
        /// </summary>
        public static void SaveROIs(BioImage b, string outputDir)
        {
            WriteROIs(b, outputDir);
            Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, b, outputDir);
        }

        internal static void WriteROIs(BioImage b, string outputDir, CancellationToken cancellationToken = default)
        {
            var dtos = new List<RoiDto>(b.Annotations.Count);

            foreach (ROI an in b.Annotations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (an == null)
                    continue;

                if (!string.IsNullOrWhiteSpace(an.roiID) &&
                    an.roiID.StartsWith("zarr-label:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Encode points as "x,y x,y …" (invariant culture) — same
                // format used by BioImage.ROIToString / stringToPoints.
                PointD[] pts  = an.GetPoints();
                var      ptSb = new System.Text.StringBuilder();
                for (int i = 0; i < pts.Length; i++)
                {
                    if (i > 0) ptSb.Append(' ');
                    ptSb.Append(pts[i].X.ToString(CultureInfo.InvariantCulture));
                    ptSb.Append(',');
                    ptSb.Append(pts[i].Y.ToString(CultureInfo.InvariantCulture));
                }

                dtos.Add(new RoiDto
                {
                    RoiId       = an.roiID,
                    RoiName     = an.roiName,
                    Type        = an.type.ToString(),
                    Id          = an.id,
                    ShapeIndex  = an.shapeIndex,
                    Text        = an.Text,
                    Serie       = an.serie,
                    Z           = an.coord.Z,
                    C           = an.coord.C,
                    T           = an.coord.T,
                    X           = an.X,
                    Y           = an.Y,
                    W           = an.W,
                    H           = an.H,
                    Points      = ptSb.ToString(),
                    StrokeColor = $"{an.strokeColor.A},{an.strokeColor.R},{an.strokeColor.G},{an.strokeColor.B}",
                    StrokeWidth = an.strokeWidth,
                    FillColor   = $"{an.fillColor.A},{an.fillColor.R},{an.fillColor.G},{an.fillColor.B}",
                    FontSize    = an.fontSize,
                });
            }

            var opts = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(dtos, opts);
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(outputDir, RoiFileName), json);
        }

        /// <summary>
        /// Writes v2-compatible OME-Zarr sidecar metadata alongside the v3
        /// files produced by the main exporter.
        /// This improves compatibility with readers that still expect .zgroup
        /// / .zattrs / .zarray metadata.
        /// </summary>
        public static void SaveV2Compatibility(BioImage image, string outputDir) =>
            WriteV2Compatibility(image, outputDir, null, CancellationToken.None);

        private static void WriteV2Compatibility(BioImage image, string outputDir, Action<double>? reportProgress,
            CancellationToken cancellationToken, CameraExportMetadata? camera = null)
        {
            if (image == null)
                return;

            if (string.IsNullOrWhiteSpace(outputDir))
                return;

            if (!Directory.Exists(outputDir) && !outputDir.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                return;

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var sourcePixelFormat = DetermineSourcePixelFormat(image);
                bool sourceIsInterleavedRgb = IsInterleavedRgbFormat(sourcePixelFormat);
                int sourceChannelCount = sourceIsInterleavedRgb ? BioImage.GetBands(sourcePixelFormat) : 1;
                int exportChannelCount = GetExportChannelCount(image, sourceIsInterleavedRgb, sourceChannelCount);

                WriteText(Path.Combine(outputDir, ".zgroup"), JsonSerializer.Serialize(new { zarr_format = 2 }, new JsonSerializerOptions { WriteIndented = true }));

                var exportLevels = BuildExportLevels(image);
                camera ??= BuildCameraExportMetadata(image, outputDir, exportLevels, cancellationToken);
                var multiscales = BuildExportMultiscales(image, exportLevels, "0.4", camera);
                var omeroNode = ZarrMetadataFixup.CreateRgbDisplayMetadata(image, camera.Attributes);
                var attributes = new Dictionary<string, object> { ["multiscales"] = multiscales, ["omero"] = omeroNode };
                if (camera.Attributes.Count != 0)
                    attributes["bioimager"] = camera.Attributes;
                WriteText(Path.Combine(outputDir, ".zattrs"), JsonSerializer.Serialize(attributes, new JsonSerializerOptions { WriteIndented = true }));

                for (int i = 0; i < exportLevels.Count; i++)
                {
                    var exportLevel = exportLevels[i];
                    var dtype = MapV2Dtype(sourcePixelFormat);
                    // WriteV2Chunks writes one Z plane per chunk and pads Y/X to the tile size.
                    var chunks = new[] { 1, 1, 1, CompatibilityTileSize, CompatibilityTileSize };

                    var arrayDoc = new
                    {
                        zarr_format = 2,
                        shape = new long[] { image.SizeT, exportChannelCount, image.SizeZ, exportLevel.SizeY, exportLevel.SizeX },
                        chunks,
                        dtype,
                        compressor = (object?)null,
                        fill_value = 0,
                        order = "C",
                        filters = (object?)null,
                        dimension_separator = "/"
                    };

                    var levelDir = Path.Combine(outputDir, i.ToString());
                    WriteText(Path.Combine(levelDir, ".zarray"), JsonSerializer.Serialize(arrayDoc, new JsonSerializerOptions { WriteIndented = true }));
                    WriteText(Path.Combine(levelDir, ".zattrs"), JsonSerializer.Serialize(new { omero = omeroNode }, new JsonSerializerOptions { WriteIndented = true }));
                }

                var onTileWritten = TileProgress(image, exportLevels, exportChannelCount, CompatibilityTileSize, CompatibilityTileSize, reportProgress);
                WriteV2Chunks(outputDir, image, exportLevels, sourcePixelFormat, sourceIsInterleavedRgb, sourceChannelCount,
                    exportChannelCount, onTileWritten, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ZarrMetadataFixup.AddRgbDisplayMetadata(outputDir, omeroNode);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException($"Could not write Zarr v2 compatibility data. {ex.Message}", ex);
            }
        }

        private static void SaveAssociatedResolutionImages(
            BioImage image,
            string outputDir,
            string dataType,
            BioImageDescriptor baseDescriptor,
            int bytesPerSample,
            int tileW,
            int tileH,
            AForge.PixelFormat sourcePixelFormat,
            bool sourceIsInterleavedRgb,
            int sourceChannelCount,
            int exportChannelCount,
            bool sourceIsBGRA,
            CancellationToken cancellationToken)
        {
            var associatedLevels = BuildAssociatedLevelInfos(image);
            if (associatedLevels.Count == 0)
                return;

            var manifest = new List<object>();
            foreach (var associated in associatedLevels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    string associatedDir = Path.Combine(outputDir, associated.Name);
                    var associatedDescriptor = new BioImageDescriptor(associated.SizeX, associated.SizeY, new ZarrNET.Core.ZCT(image.SizeZ, exportChannelCount, image.SizeT))
                    {
                        Name          = $"{Path.GetFileNameWithoutExtension(image.Filename)}_{associated.Name}",
                        DataType      = dataType,
                        PhysicalSizeX = baseDescriptor.PhysicalSizeX,
                        PhysicalSizeY = baseDescriptor.PhysicalSizeY,
                        PhysicalSizeZ = baseDescriptor.PhysicalSizeZ,
                        ChunkY        = tileH,
                        ChunkX        = tileW,
                    };

                    var associatedWriter = OmeZarrWriter.CreateAsync(
                        associatedDir,
                        associatedDescriptor,
                        new[]
                        {
                            new ResolutionLevelDescriptor(associated.SizeX, associated.SizeY, 1.0)
                        }, cancellationToken).GetAwaiter().GetResult();

                    try
                    {
                        for (int t = 0; t < image.SizeT; t++)
                        {
                            for (int z = 0; z < image.SizeZ; z++)
                            {
                                for (int c = 0; c < exportChannelCount; c++)
                                {
                                    if (sourceIsInterleavedRgb)
                                    {
                                        WritePlaneInTiles(
                                            associatedWriter, image, new ResolutionLevelDescriptor(associated.SizeX, associated.SizeY, 1.0),
                                            t, c, z,
                                        bytesPerSample, tileW, tileH,
                                        sourceLevelIndex: associated.SourceIndex,
                                        scaleX: 1.0,
                                        scaleY: 1.0,
                                        levelIndex: 0,
                                            rgbChannelIndex: c % PackedZarrRgb.SamplesPerChannel,
                                            srcChannelCount: sourceChannelCount,
                                            isBGRA: sourceIsBGRA,
                                            logicalC: c / PackedZarrRgb.SamplesPerChannel, cancellationToken: cancellationToken).GetAwaiter().GetResult();
                                    }
                                    else
                                    {
                                        WritePlaneInTiles(
                                            associatedWriter, image, new ResolutionLevelDescriptor(associated.SizeX, associated.SizeY, 1.0),
                                            t, c, z,
                                        bytesPerSample, tileW, tileH,
                                        sourceLevelIndex: associated.SourceIndex,
                                        scaleX: 1.0,
                                        scaleY: 1.0,
                                        levelIndex: 0, cancellationToken: cancellationToken).GetAwaiter().GetResult();
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        associatedWriter.DisposeAsync().GetAwaiter().GetResult();
                    }

                    ZarrMetadataFixup.AddRgbDisplayMetadata(associatedDir, image);
                    manifest.Add(new
                    {
                        name = associated.Name,
                        path = associated.Name,
                        sourceIndex = associated.SourceIndex,
                        sizeX = associated.SizeX,
                        sizeY = associated.SizeY
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new IOException($"Could not export associated Zarr image '{associated.Name}'. {ex.Message}", ex);
                }
            }

            if (manifest.Count > 0)
            {
                WriteText(
                    Path.Combine(outputDir, "associated-images.json"),
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        private static List<AssociatedLevelInfo> BuildAssociatedLevelInfos(BioImage image)
        {
            var levels = new List<AssociatedLevelInfo>();
            if (image == null || image.Resolutions == null || image.Resolutions.Count == 0)
                return levels;

            void AddLevel(string name, int? index)
            {
                if (!index.HasValue)
                    return;

                int sourceIndex = index.Value;
                if (sourceIndex < 0 || sourceIndex >= image.Resolutions.Count)
                    return;

                if (levels.Any(l => l.SourceIndex == sourceIndex))
                    return;

                var res = image.Resolutions[sourceIndex];
                if (res.SizeX <= 0 || res.SizeY <= 0)
                    return;

                levels.Add(new AssociatedLevelInfo(name, sourceIndex, res.SizeX, res.SizeY));
            }

            AddLevel("macro", image.MacroResolution);
            AddLevel("label", image.LabelResolution);
            return levels;
        }

        private static void WriteV2Chunks(
            string outputDir,
            BioImage image,
            List<ExportLevelInfo> exportLevels,
            AForge.PixelFormat sourcePixelFormat,
            bool sourceIsInterleavedRgb,
            int sourceChannelCount,
            int exportChannelCount,
            Action? onTileWritten,
            CancellationToken cancellationToken)
        {
            for (int exportLevelIndex = 0; exportLevelIndex < exportLevels.Count; exportLevelIndex++)
            {
                var exportLevel = exportLevels[exportLevelIndex];
                int bytesPerSample = Math.Max(1, DetermineSourceBitsPerSample(image) / 8);

                for (int t = 0; t < image.SizeT; t++)
                {
                    for (int z = 0; z < image.SizeZ; z++)
                    {
                        for (int tileY = 0; tileY < exportLevel.SizeY; tileY += CompatibilityTileSize)
                        {
                            for (int tileX = 0; tileX < exportLevel.SizeX; tileX += CompatibilityTileSize)
                            {
                                int actualW = Math.Min(CompatibilityTileSize, exportLevel.SizeX - tileX);
                                int actualH = Math.Min(CompatibilityTileSize, exportLevel.SizeY - tileY);
                                if (actualW <= 0 || actualH <= 0)
                                    continue;

                                for (int c = 0; c < exportChannelCount; c++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    byte[] planeBytes = GetV2PlaneBytes(
                                        image, exportLevel.SourceIndex, t, z, c,
                                        tileX, tileY, actualW, actualH,
                                        exportLevel.ScaleX, exportLevel.ScaleY,
                                        sourceIsInterleavedRgb, sourceChannelCount, bytesPerSample, sourcePixelFormat, cancellationToken).GetAwaiter().GetResult();

                                    byte[] chunkBytes = BuildV2ChunkBytes(
                                        planeBytes,
                                        actualW,
                                        actualH,
                                        bytesPerSample,
                                        CompatibilityTileSize,
                                        CompatibilityTileSize);

                                    string chunkPath = Path.Combine(
                                        outputDir,
                                        exportLevelIndex.ToString(),
                                        t.ToString(),
                                        c.ToString(),
                                        z.ToString(),
                                        (tileY / CompatibilityTileSize).ToString(),
                                        (tileX / CompatibilityTileSize).ToString());
                                    string? chunkDir = Path.GetDirectoryName(chunkPath);
                                    if (!string.IsNullOrWhiteSpace(chunkDir))
                                        Directory.CreateDirectory(chunkDir);

                                    cancellationToken.ThrowIfCancellationRequested();
                                    File.WriteAllBytes(chunkPath, chunkBytes);
                                    onTileWritten?.Invoke();
                                }
                            }
                        }
                    }
                }
            }
        }

        private static async Task<byte[]> GetV2PlaneBytes(
            BioImage image,
            int levelIndex,
            int t,
            int z,
            int c,
            int tileX,
            int tileY,
            int actualW,
            int actualH,
            double scaleX,
            double scaleY,
            bool sourceIsInterleavedRgb,
            int sourceChannelCount,
            int bytesPerSample,
            AForge.PixelFormat sourcePixelFormat,
            CancellationToken cancellationToken)
        {
            ResolutionLevelNode? storedLevel = GetStoredZarrLevel(image, levelIndex);
            if (storedLevel != null || PackedZarrRgb.IsPacked(image))
            {
                return await ReadZarrExportSampleAsync(image, levelIndex, storedLevel, t, z, c,
                    tileX, tileY, actualW, actualH, bytesPerSample, cancellationToken).ConfigureAwait(false);
            }

            if (!sourceIsInterleavedRgb)
            {
                bool useDirectLevel = levelIndex <= 0 || levelIndex < image.PyramidNativeLevelCount ||
                    (Math.Abs(scaleX - 1.0) < 0.0001 && Math.Abs(scaleY - 1.0) < 0.0001);
                if (useDirectLevel)
                {
                    return await image.GetTileBytesRaw(
                        image.GetFrameIndex(z, c, t),
                        levelIndex,
                        tileX,
                        tileY,
                        actualW,
                        actualH,
                        new AForge.ZCT(z, c, t)).ConfigureAwait(false);
                }

                int srcX = Math.Max(0, (int)Math.Round(tileX * scaleX));
                int srcY = Math.Max(0, (int)Math.Round(tileY * scaleY));
                int srcW = Math.Max(1, (int)Math.Round(actualW * scaleX));
                int srcH = Math.Max(1, (int)Math.Round(actualH * scaleY));
                var source = await image.GetTileBytesRaw(
                    image.GetFrameIndex(z, c, t),
                    0,
                    srcX,
                    srcY,
                    srcW,
                    srcH,
                    new AForge.ZCT(z, c, t)).ConfigureAwait(false);
                return DownsampleRawNearest(source, srcW, srcH, actualW, actualH, bytesPerSample);
            }

            int logicalChannel = c / PackedZarrRgb.SamplesPerChannel;
            int colorSample = c % PackedZarrRgb.SamplesPerChannel;
            int frameIndex = image.GetFrameIndex(z, logicalChannel, t);
            byte[]? pixelBytes = null;
            AForge.PixelFormat tilePixelFormat = sourcePixelFormat;
            bool useNativeRgbLevel = levelIndex <= 0 || levelIndex < image.PyramidNativeLevelCount ||
                (Math.Abs(scaleX - 1.0) < 0.0001 && Math.Abs(scaleY - 1.0) < 0.0001);
            if (useNativeRgbLevel)
            {
                using Bitmap tileBitmap = await image.GetTile(
                    frameIndex,
                    levelIndex,
                    tileX,
                    tileY,
                    actualW,
                    actualH,
                    new AForge.ZCT(z, logicalChannel, t),
                    true).ConfigureAwait(false);
                tilePixelFormat = tileBitmap.PixelFormat;
                pixelBytes = tileBitmap.Bytes;
            }
            else
            {
                int srcX = Math.Max(0, (int)Math.Round(tileX * scaleX));
                int srcY = Math.Max(0, (int)Math.Round(tileY * scaleY));
                int srcW = Math.Max(1, (int)Math.Round(actualW * scaleX));
                int srcH = Math.Max(1, (int)Math.Round(actualH * scaleY));
                using Bitmap tileBitmap = await image.GetTile(
                    frameIndex,
                    0,
                    srcX,
                    srcY,
                    srcW,
                    srcH,
                    new AForge.ZCT(z, logicalChannel, t),
                    true).ConfigureAwait(false);
                tilePixelFormat = tileBitmap.PixelFormat;
                pixelBytes = DownsampleBgraNearest(tileBitmap.Bytes, srcW, srcH, actualW, actualH);
            }

            pixelBytes ??= Array.Empty<byte>();

            int pixelCount = actualW * actualH;
            if (pixelBytes == null || pixelBytes.Length == 0)
                return new byte[pixelCount * bytesPerSample];

            int singleChannelBytes = pixelCount * bytesPerSample;
            if (pixelBytes.Length == singleChannelBytes)
                return pixelBytes;

            int inferredChannelCount = sourceChannelCount;
            if (pixelCount > 0 && pixelBytes.Length > 0)
            {
                int inferred = pixelBytes.Length / (pixelCount * bytesPerSample);
                if (inferred >= 1 && inferred <= 4)
                    inferredChannelCount = inferred;
            }

            int expectedInterleavedBytes = pixelCount * inferredChannelCount * bytesPerSample;
            if (pixelBytes.Length != expectedInterleavedBytes)
            {
                var trimmed = new byte[expectedInterleavedBytes];
                Buffer.BlockCopy(pixelBytes, 0, trimmed, 0, Math.Min(pixelBytes.Length, expectedInterleavedBytes));
                pixelBytes = trimmed;
            }

            bool actualIsBGRA = !UsesOmeTiffRgbSampleOrder(image) &&
                (IsBGRAFormat(sourcePixelFormat) || inferredChannelCount == 4 || IsBGRAFormat(tilePixelFormat));
            int srcByteIndex = actualIsBGRA ? 2 - colorSample : colorSample;
            return DeinterleaveChannel(pixelBytes, srcByteIndex, inferredChannelCount, bytesPerSample, pixelCount);
        }

        private static int GetExportChannelCount(BioImage image, bool interleaved, int bands)
        {
            if (TryGetCameraLayout(image, out _, out int samples, out string[] names))
                return checked(names.Length * samples);
            if (PackedZarrRgb.IsPacked(image))
                return checked(image.SizeC * PackedZarrRgb.SamplesPerChannel);
            return interleaved ? checked(image.SizeC * Math.Min(PackedZarrRgb.SamplesPerChannel, bands)) : image.SizeC;
        }

        private static ResolutionLevelNode? GetStoredZarrLevel(BioImage image, int level)
        {
            return image.IsZarrSource && image.Type != BioImage.ImageType.well &&
                level >= 0 && image.levels?.Count > level ? image.levels[level] : null;
        }

        private static async Task<byte[]> ReadZarrExportSampleAsync(BioImage image, int level, ResolutionLevelNode? storedLevel,
            int t, int z, int storedChannel, int x, int y, int width, int height, int sampleBytes, CancellationToken cancellationToken)
        {
            if (storedLevel != null)
            {
                var region = await storedLevel.ReadTileAsync(x, y, width, height,
                    z: z, c: storedChannel, t: t, ct: cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (region?.Data?.Length != checked(width * height * sampleBytes))
                    throw new InvalidDataException($"Could not read the full stored tile at Z={z}, C={storedChannel}, T={t}, level {level}.");
                return region.Data;
            }

            int logicalChannel = storedChannel / PackedZarrRgb.SamplesPerChannel;
            int sample = storedChannel % PackedZarrRgb.SamplesPerChannel;
            var coordinate = new AForge.ZCT(z, logicalChannel, t);
            using var tile = await image.GetTile(image.GetFrameIndex(z, logicalChannel, t), level,
                x, y, width, height, coordinate, true).ConfigureAwait(false);
            if (tile == null || tile.RGBChannelsCount < PackedZarrRgb.SamplesPerChannel ||
                tile.Width != width || tile.Height != height || tile.BitsPerPixel != sampleBytes * 8)
                throw new InvalidDataException($"Could not read the packed RGB tile at Z={z}, C={logicalChannel}, T={t}, level {level}.");

            return DeinterleaveChannel(tile.Bytes, 2 - sample, tile.RGBChannelsCount, sampleBytes, width * height);
        }

        private static byte[] DownsampleBgraNearest(byte[] source, int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
        {
            if (targetWidth <= 0 || targetHeight <= 0)
                return Array.Empty<byte>();

            int targetBytes = targetWidth * targetHeight * 4;
            if (source == null || source.Length == 0 || sourceWidth <= 0 || sourceHeight <= 0)
                return new byte[targetBytes];

            if (sourceWidth == targetWidth && sourceHeight == targetHeight)
            {
                if (source.Length == targetBytes)
                    return source;

                var exact = new byte[targetBytes];
                Buffer.BlockCopy(source, 0, exact, 0, Math.Min(source.Length, targetBytes));
                return exact;
            }

            var dst = new byte[targetBytes];
            double scaleX = (double)sourceWidth / targetWidth;
            double scaleY = (double)sourceHeight / targetHeight;

            for (int y = 0; y < targetHeight; y++)
            {
                int srcY = Math.Min(sourceHeight - 1, (int)Math.Floor(y * scaleY));
                int srcRow = srcY * sourceWidth * 4;
                int dstRow = y * targetWidth * 4;
                for (int x = 0; x < targetWidth; x++)
                {
                    int srcX = Math.Min(sourceWidth - 1, (int)Math.Floor(x * scaleX));
                    int srcOff = srcRow + srcX * 4;
                    int dstOff = dstRow + x * 4;
                    if (srcOff + 3 < source.Length)
                    {
                        dst[dstOff + 0] = source[srcOff + 0];
                        dst[dstOff + 1] = source[srcOff + 1];
                        dst[dstOff + 2] = source[srcOff + 2];
                        dst[dstOff + 3] = source[srcOff + 3];
                    }
                }
            }

            return dst;
        }

        private static byte[] DownsampleRawNearest(byte[] source, int sourceWidth, int sourceHeight, int targetWidth, int targetHeight, int bytesPerSample)
        {
            if (targetWidth <= 0 || targetHeight <= 0 || bytesPerSample <= 0)
                return Array.Empty<byte>();

            int targetBytes = targetWidth * targetHeight * bytesPerSample;
            if (source == null || source.Length == 0 || sourceWidth <= 0 || sourceHeight <= 0)
                return new byte[targetBytes];

            if (sourceWidth == targetWidth && sourceHeight == targetHeight)
            {
                if (source.Length == targetBytes)
                    return source;

                var exact = new byte[targetBytes];
                Buffer.BlockCopy(source, 0, exact, 0, Math.Min(source.Length, targetBytes));
                return exact;
            }

            var dst = new byte[targetBytes];
            double scaleX = (double)sourceWidth / targetWidth;
            double scaleY = (double)sourceHeight / targetHeight;

            for (int y = 0; y < targetHeight; y++)
            {
                int srcY = Math.Min(sourceHeight - 1, (int)Math.Floor(y * scaleY));
                int srcRow = srcY * sourceWidth * bytesPerSample;
                int dstRow = y * targetWidth * bytesPerSample;
                for (int x = 0; x < targetWidth; x++)
                {
                    int srcX = Math.Min(sourceWidth - 1, (int)Math.Floor(x * scaleX));
                    int srcOff = srcRow + srcX * bytesPerSample;
                    int dstOff = dstRow + x * bytesPerSample;
                    if (srcOff + bytesPerSample <= source.Length)
                        Buffer.BlockCopy(source, srcOff, dst, dstOff, bytesPerSample);
                }
            }

            return dst;
        }

        private static Task<byte[]?> TryGetRawTileFromBufferAsync(
            BioImage image,
            int index,
            int tileX,
            int tileY,
            int actualW,
            int actualH)
        {
            try
            {
                var method = typeof(BioImage).GetMethod(
                    "TryGetRawTileFromBuffer",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic);

                if (method == null)
                    return Task.FromResult<byte[]?>(null);

                var result = method.Invoke(image, new object[] { index, tileX, tileY, actualW, actualH });
                return Task.FromResult(result as byte[]);
            }
            catch
            {
                return Task.FromResult<byte[]?>(null);
            }
        }

        private static byte[] BuildV2ChunkBytes(
            byte[] planeBytes,
            int actualW,
            int actualH,
            int bytesPerSample,
            int chunkW,
            int chunkH)
        {
            if (planeBytes == null)
                return Array.Empty<byte>();

            int chunkPixels = Math.Max(0, chunkW) * Math.Max(0, chunkH);
            var output = new byte[chunkPixels * bytesPerSample];

            int actualRowBytes = Math.Max(0, actualW) * bytesPerSample;
            int paddedRowBytes = Math.Max(0, chunkW) * bytesPerSample;
            int copyHeight = Math.Min(actualH, chunkH);
            int copyWidth = Math.Min(actualW, chunkW);

            for (int row = 0; row < copyHeight; row++)
            {
                int srcOffset = row * actualRowBytes;
                int dstOffset = row * paddedRowBytes;
                int copyBytes = Math.Min(copyWidth * bytesPerSample, Math.Max(0, planeBytes.Length - srcOffset));
                if (copyBytes > 0)
                    Buffer.BlockCopy(planeBytes, srcOffset, output, dstOffset, copyBytes);
            }

            return output;
        }

        /// <summary>
        /// Reads <c>&lt;zarrDir&gt;/rois.json</c> and returns the deserialized
        /// list of <see cref="ROI"/> objects.  Returns an empty list when no
        /// sidecar file exists.
        /// </summary>
        public static List<ROI> LoadROIs(string zarrDir)
        {
            var result = new List<ROI>();
            string path = Path.Combine(zarrDir, RoiFileName);

            if (!File.Exists(path))
                return result;

            string json = File.ReadAllText(path);
            var dtos = JsonSerializer.Deserialize<List<RoiDto>>(json);
            if (dtos == null)
                return result;

            foreach (var dto in dtos)
            {
                if (!string.IsNullOrWhiteSpace(dto.RoiId) &&
                    dto.RoiId.StartsWith("zarr-label:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var an = new ROI
                {
                    roiID      = dto.RoiId,
                    roiName    = dto.RoiName,
                    type       = (ROI.Type)Enum.Parse(typeof(ROI.Type), dto.Type),
                    id         = dto.Id,
                    shapeIndex = dto.ShapeIndex,
                    Text       = dto.Text,
                    serie      = dto.Serie,
                    coord      = new AForge.ZCT(dto.Z, dto.C, dto.T),
                    strokeWidth= dto.StrokeWidth,
                    fontSize   = dto.FontSize,
                };

                // Closed shapes
                if (an.type == ROI.Type.Freeform || an.type == ROI.Type.Polygon)
                    an.closed = true;

                // Restore colours
                if (!string.IsNullOrEmpty(dto.StrokeColor))
                {
                    var sc = dto.StrokeColor.Split(',');
                    an.strokeColor = AForge.Color.FromArgb(
                        int.Parse(sc[0]), int.Parse(sc[1]),
                        int.Parse(sc[2]), int.Parse(sc[3]));
                }
                if (!string.IsNullOrEmpty(dto.FillColor))
                {
                    var fc = dto.FillColor.Split(',');
                    an.fillColor = AForge.Color.FromArgb(
                        int.Parse(fc[0]), int.Parse(fc[1]),
                        int.Parse(fc[2]), int.Parse(fc[3]));
                }

                // Restore points then bounding box
                if (!string.IsNullOrEmpty(dto.Points))
                    an.AddPoints(an.stringToPoints(dto.Points));

                an.BoundingBox = new AForge.RectangleD(dto.X, dto.Y, dto.W, dto.H);

                result.Add(an);
            }

            Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, zarrDir);
            return result;
        }

        /// <summary>
        /// Saves the current Zarr label overlays as an OME-Zarr labels image.
        /// </summary>
        public static void SaveLabelOverlays(BioImage image, IReadOnlyList<ROI> overlays, string outputDir)
        {
            SaveLabelOverlaysAsync(image, overlays, outputDir).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Async implementation for writing Zarr label overlays.
        /// </summary>
        public static async System.Threading.Tasks.Task SaveLabelOverlaysAsync(
            BioImage image,
            IReadOnlyList<ROI> overlays,
            string outputDir,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (image == null || overlays == null || overlays.Count == 0)
                return;

            if (string.IsNullOrWhiteSpace(outputDir))
                return;

            if (!Directory.Exists(outputDir) && !outputDir.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                return;

            var labelRois = overlays
                .Where(IsSupportedLabelRoi)
                .ToList();

            if (labelRois.Count == 0)
                return;

            int baseWidth = image.Resolutions.Count > 0 ? image.Resolutions[0].SizeX : image.SizeX;
            int baseHeight = image.Resolutions.Count > 0 ? image.Resolutions[0].SizeY : image.SizeY;
            if (baseWidth <= 0 || baseHeight <= 0)
                return;

            int sizeT = Math.Max(1, image.SizeT);
            int sizeC = Math.Max(1, image.SizeC);
            int sizeZ = Math.Max(1, image.SizeZ);
            var labelColors = new Dictionary<int, AForge.Color>();
            var roiEntries = new List<(ROI Roi, int LabelId)>();

            foreach (var roi in labelRois)
            {
                ct.ThrowIfCancellationRequested();
                int labelId = ParseLabelId(roi.Text, roiEntries.Count + 1);
                if (labelId <= 0)
                    continue;

                roiEntries.Add((roi, labelId));

                if (!labelColors.ContainsKey(labelId))
                {
                    var col = roi.fillColor;
                    if (col.A == 0)
                        col = roi.strokeColor;
                    if (col.A == 0)
                        col = GetFallbackLabelColor(labelId);
                    labelColors[labelId] = col;
                }
            }

            if (labelColors.Count == 0)
                return;

            var exportLevels = BuildExportLevels(image);
            using var store = new ZarrNET.Core.Zarr.Store.LocalFileSystemStore(outputDir);
            await ZarrNET.Core.Zarr.ZarrGroup.OpenRootAsync(store, ct).ConfigureAwait(false);
            string labelsPath = Path.GetFullPath(Path.Combine(outputDir, "labels"));
            string staging = Path.Combine(labelsPath, $".biogtk-labels-{Guid.NewGuid():N}");
            bool includeV2 = File.Exists(Path.Combine(outputDir, ".zgroup"));
            Directory.CreateDirectory(staging);
            try
            {
                await WriteLabelPyramidAsync(staging, outputDir, image, baseWidth, baseHeight, sizeT, sizeC, sizeZ,
                    exportLevels, roiEntries, labelColors, includeV2, ct).ConfigureAwait(false);
                PublishLabelPyramid(staging, labelsPath, includeV2, ct);
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }

            Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, image, outputDir, labelRois.Count);
        }

        private static async System.Threading.Tasks.Task WriteLabelPyramidAsync(
            string staging, string imageRoot, BioImage image, int baseWidth, int baseHeight, int sizeT, int sizeC, int sizeZ,
            List<ExportLevelInfo> exportLevels, List<(ROI Roi, int LabelId)> roiEntries,
            Dictionary<int, AForge.Color> labelColors, bool includeV2, CancellationToken ct)
        {
            using var store = new ZarrNET.Core.Zarr.Store.LocalFileSystemStore(staging);
            var colors = labelColors
                .OrderBy(kv => kv.Key)
                .Select(kv => new Dictionary<string, object?>
                {
                    ["label-value"] = kv.Key,
                    ["rgba"] = new int[] { kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A }
                })
                .ToArray();

            var labelAxes = new object[]
            {
                new { name = "t", type = "time" },
                new { name = "c", type = "channel" },
                new { name = "z", type = "space", unit = "micrometer" },
                new { name = "y", type = "space", unit = "micrometer" },
                new { name = "x", type = "space", unit = "micrometer" }
            };

            var parent = ReadLabelParentMultiscale(imageRoot, exportLevels.Count);
            var labelImageGroupDoc = new Dictionary<string, object?>
            {
                ["version"] = "0.5",
                ["multiscales"] = LabelMultiscales("0.5"),
                ["image-label"] = new Dictionary<string, object?>
                {
                    ["version"] = "0.5",
                    ["source"] = new Dictionary<string, object?>
                    {
                        ["image"] = "../../"
                    },
                    ["colors"] = colors,
                    ["properties"] = Array.Empty<object>()
                }
            };

            await WriteJsonAsync(store, "zarr.json", new
            {
                zarr_format = 3,
                node_type   = "group",
                attributes  = new
                {
                    ome = labelImageGroupDoc
                }
            }, ct).ConfigureAwait(false);

            var labelImageGroup = await ZarrNET.Core.Zarr.ZarrGroup.OpenRootAsync(store, ct).ConfigureAwait(false);
            var planes = roiEntries.ToLookup(entry => (
                T: Math.Clamp(entry.Roi.coord.T, 0, sizeT - 1),
                C: Math.Clamp(entry.Roi.coord.C, 0, sizeC - 1),
                Z: Math.Clamp(entry.Roi.coord.Z, 0, sizeZ - 1)));

            for (int levelIndex = 0; levelIndex < exportLevels.Count; levelIndex++)
            {
                var exportLevel = exportLevels[levelIndex];
                int levelWidth = exportLevel.SizeX;
                int levelHeight = exportLevel.SizeY;
                ct.ThrowIfCancellationRequested();
                var rasterScale = new LabelRasterScale(
                    levelWidth / (double)baseWidth, levelHeight / (double)baseHeight,
                    image.Volume.Location.X, image.Volume.Location.Y,
                    exportLevel.PhysicalSizeX, exportLevel.PhysicalSizeY);
                long[] shape = { sizeT, sizeC, sizeZ, levelHeight, levelWidth };
                int[] chunkShape = { 1, 1, 1, Math.Min(512, levelHeight), Math.Min(512, levelWidth) };
                var levelArrayDoc = new
                {
                    zarr_format = 3,
                    node_type = "array",
                    shape,
                    data_type = "int16",
                    chunk_grid = new
                    {
                        name = "regular",
                        configuration = new
                        {
                            chunk_shape = chunkShape
                        }
                    },
                    chunk_key_encoding = new
                    {
                        name = "default",
                        configuration = new { separator = "/" }
                    },
                    fill_value = 0,
                    dimension_names = new[] { "t", "c", "z", "y", "x" },
                    codecs = new object[]
                    {
                        new
                        {
                            name = "blosc",
                            configuration = new
                            {
                                cname = "lz4",
                                clevel = 5,
                                shuffle = "byteshuffle",
                                typesize = 2,
                                blocksize = 0
                            }
                        }
                    }
                };

                string levelName = levelIndex.ToString(CultureInfo.InvariantCulture);
                await WriteJsonAsync(store, $"{levelName}/zarr.json", levelArrayDoc, ct).ConfigureAwait(false);
                var labelArray = await labelImageGroup.OpenArrayAsync(levelName, ct).ConfigureAwait(false);
                await WriteLabelTilesAsync(labelArray, planes, levelWidth, levelHeight, chunkShape[4], chunkShape[3],
                    rasterScale, ct).ConfigureAwait(false);
                if (includeV2)
                {
                    string levelPath = Path.Combine(staging, levelName);
                    CopyV2LabelChunks(levelPath, ct);
                    var labelV2Array = new
                    {
                        zarr_format = 2,
                        shape,
                        chunks = chunkShape,
                        dtype = "<i2",
                        compressor = new { id = "blosc", cname = "lz4", clevel = 5, shuffle = 1, blocksize = 0 },
                        fill_value = 0,
                        order = "C",
                        filters = (object?)null,
                        dimension_separator = "/"
                    };
                    WriteText(Path.Combine(levelPath, ".zarray"), JsonSerializer.Serialize(labelV2Array, new JsonSerializerOptions { WriteIndented = true }));
                }
            }

            if (includeV2)
            {
                WriteText(Path.Combine(staging, ".zgroup"), JsonSerializer.Serialize(new { zarr_format = 2 }, new JsonSerializerOptions { WriteIndented = true }));

                var labelAttrs = new Dictionary<string, object?>
                {
                    ["multiscales"] = LabelMultiscales("0.4"),
                    ["image-label"] = new Dictionary<string, object?>
                    {
                        ["version"] = "0.4",
                        ["source"] = new Dictionary<string, object?>
                        {
                            ["image"] = "../../"
                        },
                        ["colors"] = colors,
                        ["properties"] = Array.Empty<object>()
                    }
                };

                WriteText(
                    Path.Combine(staging, ".zattrs"),
                    JsonSerializer.Serialize(labelAttrs, new JsonSerializerOptions { WriteIndented = true }));
            }

            object[] LabelMultiscales(string version)
            {
                if (parent is { } source)
                {
                    var multiscale = new Dictionary<string, object>
                    {
                        ["version"] = version,
                        ["name"] = "0",
                        ["axes"] = source.GetProperty("axes"),
                        ["datasets"] = source.GetProperty("datasets")
                    };
                    if (source.TryGetProperty("coordinateTransformations", out var groupTransforms))
                        multiscale["coordinateTransformations"] = groupTransforms;
                    return [multiscale];
                }
                return [new { version, name = "0", axes = labelAxes, datasets = BuildExportDatasets(exportLevels) }];
            }
        }

        private static JsonElement? ReadLabelParentMultiscale(string imageRoot, int levelCount)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(imageRoot, "zarr.json")));
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("attributes", out var attributes) ||
                    GetCanonicalMultiscale(attributes) is not { } multiscale ||
                    !multiscale.TryGetProperty("datasets", out var datasets) || datasets.ValueKind != JsonValueKind.Array ||
                    datasets.GetArrayLength() != levelCount)
                    return null;
                for (int i = 0; i < levelCount; i++)
                {
                    if (datasets[i].ValueKind != JsonValueKind.Object ||
                        !datasets[i].TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                        path.GetString() != i.ToString(CultureInfo.InvariantCulture))
                        return null;
                }
                return multiscale.Clone();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        private static void PublishLabelPyramid(string staging, string labelsPath, bool includeV2, CancellationToken ct)
        {
            string destination = Path.Combine(labelsPath, "0");
            string backup = staging + "-previous";
            string groupDocument = JsonSerializer.Serialize(new
            {
                zarr_format = 3,
                node_type = "group",
                attributes = new { ome = new { version = "0.5", labels = new[] { "0" } } }
            });

            lock (s_labelPublishLock)
            {
                ct.ThrowIfCancellationRequested();
                bool replaceExisting = Directory.Exists(destination);
                if (replaceExisting)
                    Directory.Move(destination, backup);
                bool published = false;
                try
                {
                    Directory.Move(staging, destination);
                    published = true;
                    if (includeV2)
                    {
                        WriteText(Path.Combine(labelsPath, ".zgroup"), JsonSerializer.Serialize(new { zarr_format = 2 }));
                        WriteText(Path.Combine(labelsPath, ".zattrs"), JsonSerializer.Serialize(new { labels = new[] { "0" } }));
                    }
                    WriteText(Path.Combine(labelsPath, "zarr.json"), groupDocument);
                }
                catch
                {
                    if (published)
                        Directory.Move(destination, staging);
                    if (replaceExisting)
                        Directory.Move(backup, destination);
                    throw;
                }
            }

            if (Directory.Exists(backup))
                Directory.Delete(backup, recursive: true);
        }

        private static void CopyV2LabelChunks(string levelPath, CancellationToken cancellationToken)
        {
            // The v2 label array uses the same chunk shape and Blosc codec as v3.
            string chunks = Path.Combine(levelPath, "c");
            if (!Directory.Exists(chunks))
                return;

            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string source in Directory.EnumerateFiles(chunks, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = Path.Combine(levelPath, Path.GetRelativePath(chunks, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);
            }
        }

        /// <summary>
        /// Loads OME-Zarr label arrays as temporary mask overlays for display.
        /// These overlays are not part of the saved ROI sidecar.
        /// </summary>
        public static async System.Threading.Tasks.Task<List<ROI>> LoadLabelOverlaysAsync(BioImage image, string? sourceOverride = null)
        {
            var overlays = new List<ROI>();

            if (image == null)
                return overlays;

            string source = sourceOverride ?? image.file;
            if (string.IsNullOrWhiteSpace(source))
                source = image.Filename;

            if (string.IsNullOrWhiteSpace(source) ||
                (!source.Contains(".zarr", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(source)))
                return overlays;

            try
            {
                var reader = await OmeZarrReader.OpenAsync(source).ConfigureAwait(false);
                var imageNode = await reader.AsMultiscaleImageAsync().ConfigureAwait(false);

                if (!await imageNode.HasLabelsAsync().ConfigureAwait(false))
                    return overlays;

                var labelGroup = await imageNode.OpenLabelsAsync().ConfigureAwait(false);
                foreach (var labelName in labelGroup.LabelNames)
                {
                    try
                    {
                        var labelNode = await labelGroup.OpenLabelAsync(labelName).ConfigureAwait(false);
                        var multiscale = labelNode.Multiscales.FirstOrDefault();
                        if (multiscale == null || multiscale.Datasets.Length == 0)
                            continue;

                        var level = await labelNode.OpenResolutionLevelAsync(datasetIndex: 0).ConfigureAwait(false);
                        var axes = level.EffectiveAxes;
                        var rawShape = level.Shape;
                        var shape = rawShape;
                        bool hasLeadingSingletonT = shape.Length == axes.Length + 1 && shape[0] == 1;
                        if (hasLeadingSingletonT)
                        {
                            // Local Zarr label exports currently include an
                            // extra leading singleton t dimension even though
                            // the label metadata only exposes c/z/y/x axes.
                            // Normalize that here so existing saved datasets
                            // can be read without misaligning axes and shape.
                            shape = shape.Skip(1).ToArray();
                        }

                        int sizeX = GetAxisSizeStatic(axes, shape, "x");
                        int sizeY = GetAxisSizeStatic(axes, shape, "y");
                        int sizeZ = Math.Max(1, GetAxisSizeStatic(axes, shape, "z", 1));
                        int sizeC = Math.Max(1, GetAxisSizeStatic(axes, shape, "c", 1));
                        int sizeT = Math.Max(1, GetAxisSizeStatic(axes, shape, "t", 1));

                        if (sizeX <= 0 || sizeY <= 0)
                            continue;

                        double physX = GetRootPhysicalSizeX(image);
                        double physY = GetRootPhysicalSizeY(image);
                        double stageX = image.Volume.Location.X;
                        double stageY = image.Volume.Location.Y;
                        if (ReadLabelSpatialAxis(level, "x") is { } x)
                            (physX, stageX) = x;
                        if (ReadLabelSpatialAxis(level, "y") is { } y)
                            (physY, stageY) = y;

                        try
                        {
                            int shapeIdx = 0;
                            for (int t = 0; t < sizeT; t++)
                            {
                                for (int z = 0; z < sizeZ; z++)
                                {
                                    for (int c = 0; c < sizeC; c++)
                                    {
                                        int sourceC = c;
                                        int viewerC = c;
                                        if (sizeZ == 1 && sizeC == 1 && sizeT == 1 && image.SizeC > 1)
                                            viewerC = image.SizeC - 1;

                                        var regionData = await level.ReadTileAsync(
                                            0,
                                            0,
                                            sizeX,
                                            sizeY,
                                            z: z,
                                            c: sourceC,
                                            t: t).ConfigureAwait(false);
                                        if (regionData == null || regionData.Data == null || regionData.Data.Length == 0)
                                            continue;

                                        GetRegionDimensions(regionData, sizeX, sizeY, out int planeW, out int planeH);
                                        if (planeW <= 0 || planeH <= 0)
                                            continue;

                                        int totalPixels = planeW * planeH;
                                        if (totalPixels <= 0)
                                            continue;

                                        int bytesPerPixel = Math.Max(1, regionData.Data.Length / totalPixels);
                                        var knownLabelValues = GetKnownLabelValues(labelNode.ImageLabelMetadata);
                                        var labelMasks = SplitLabelPlane(regionData.Data, planeW, planeH, bytesPerPixel, knownLabelValues);
                                        if (labelMasks.Count == 0)
                                            continue;

                                        var zct = new AForge.ZCT(z, viewerC, t);
                                        foreach (var kv in labelMasks)
                                        {
                                            int labelId = kv.Key;
                                            byte[] maskData = kv.Value;
                                            var color = PickLabelColor(labelNode.ImageLabelMetadata, labelId);

                                            var mask = new ROI.Mask(
                                            maskData,
                                            planeW,
                                            planeH,
                                            physX,
                                            physY,
                                            stageX,
                                            stageY,
                                            preserveDimensions: false);
                                            var roi = new ROI
                                            {
                                                type = ROI.Type.Mask,
                                                roiID = $"zarr-label:{labelName}_{labelId}",
                                                roiName = labelName,
                                                Text = labelId.ToString(),
                                                coord = zct,
                                                shapeIndex = shapeIdx++,
                                                strokeColor = color,
                                                fillColor = color,
                                                strokeWidth = 1,
                                                roiMask = mask,
                                            };
                                            roi.UpdateBoundingBox();
                                            overlays.Add(roi);
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Zarr label '{labelName}' plane t={image.Coordinate.T} c={image.Coordinate.C} z={image.Coordinate.Z} failed: {ex.Message}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Load Zarr labels failed for '{labelName}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Load Zarr labels failed: {ex.Message}");
            }

            return overlays;
        }

        private static async System.Threading.Tasks.Task WriteJsonAsync(
            ZarrNET.Core.Zarr.Store.IZarrStore store,
            string key,
            object document,
            CancellationToken ct = default)
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.SerializeToUtf8Bytes(document, options);
            await store.WriteAsync(key, json, ct).ConfigureAwait(false);
        }

        private static int ParseLabelId(string? text, int fallback)
        {
            if (!string.IsNullOrWhiteSpace(text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }

            return fallback;
        }

        private static bool IsSupportedLabelRoi(ROI roi)
        {
            if (roi == null)
                return false;

            return roi.type == ROI.Type.Mask ||
                   roi.type == ROI.Type.Point ||
                   roi.type == ROI.Type.Line ||
                   roi.type == ROI.Type.Rectangle ||
                   roi.type == ROI.Type.Ellipse ||
                   roi.type == ROI.Type.Polygon ||
                   roi.type == ROI.Type.Polyline ||
                   roi.type == ROI.Type.Freeform ||
                   roi.type == ROI.Type.Label;
        }

        private readonly record struct LabelRasterScale(
            double X, double Y, double StageX, double StageY, double PhysicalX, double PhysicalY);

        private readonly record struct LabelBounds(int Left, int Top, int Right, int Bottom)
        {
            public bool IsEmpty => Right < Left || Bottom < Top;

            public LabelBounds Intersect(LabelBounds other) => new(
                Math.Max(Left, other.Left), Math.Max(Top, other.Top),
                Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
        }

        private readonly record struct LabelTile(short[] Pixels, LabelBounds Bounds)
        {
            private int Width => Bounds.Right - Bounds.Left + 1;
            public int Length => Width * (Bounds.Bottom - Bounds.Top + 1);

            public void Fill(int y, int left, int right, short label)
            {
                Pixels.AsSpan((y - Bounds.Top) * Width + left - Bounds.Left, right - left + 1).Fill(label);
            }

            public void Plot(int x, int y, short label)
            {
                Pixels[(y - Bounds.Top) * Width + x - Bounds.Left] = label;
            }
        }

        private sealed record LabelShape(
            ROI.Type Type, short Value, LabelBounds Bounds, PointD[] Points,
            int Radius = 0, bool Filled = false, MaskProjection? Mask = null);

        private sealed record MaskProjection(ROI.Mask Mask, double PixelSizeX, double PixelSizeY, LabelRasterScale Scale)
        {
            public int X(int x) => (int)Math.Round(((Mask.X + x) * PixelSizeX - Scale.StageX) / Scale.PhysicalX);
            public int Y(int y) => (int)Math.Round(((Mask.Y + y) * PixelSizeY - Scale.StageY) / Scale.PhysicalY);
        }

        private static async System.Threading.Tasks.Task WriteLabelTilesAsync(
            ZarrNET.Core.Zarr.ZarrArray array, ILookup<(int T, int C, int Z), (ROI Roi, int LabelId)> planes,
            int width, int height, int chunkWidth, int chunkHeight, LabelRasterScale scale, CancellationToken ct)
        {
            var imageBounds = new LabelBounds(0, 0, width - 1, height - 1);
            // Reuse a single pair of tile buffers, regardless of the image dimensions or number of planes.
            var pixels = new short[chunkWidth * chunkHeight];
            var bytes = new byte[pixels.Length * sizeof(short)];
            foreach (var plane in planes)
            {
                var shapes = new List<LabelShape>();
                foreach (var entry in plane)
                {
                    ct.ThrowIfCancellationRequested();
                    var shape = PrepareLabelShape(entry.Roi, entry.LabelId, scale, imageBounds);
                    if (shape != null)
                        shapes.Add(shape);
                }

                if (shapes.Count == 0)
                    continue;

                int firstTileY = shapes.Min(shape => shape.Bounds.Top) / chunkHeight;
                int lastTileY = shapes.Max(shape => shape.Bounds.Bottom) / chunkHeight;
                for (int tileY = firstTileY; tileY <= lastTileY; tileY++)
                {
                    ct.ThrowIfCancellationRequested();
                    int top = tileY * chunkHeight;
                    int bottom = top + Math.Min(chunkHeight, height - top) - 1;
                    var row = shapes.Where(shape => shape.Bounds.Top <= bottom && shape.Bounds.Bottom >= top).ToArray();
                    int nextTileX = 0;
                    // Visit only columns touched by a shape, while painting overlapping shapes in annotation order.
                    foreach (var range in row.OrderBy(shape => shape.Bounds.Left))
                    {
                        int lastTileX = range.Bounds.Right / chunkWidth;
                        for (int tileX = Math.Max(nextTileX, range.Bounds.Left / chunkWidth); tileX <= lastTileX; tileX++)
                        {
                            ct.ThrowIfCancellationRequested();
                            int left = tileX * chunkWidth;
                            int right = left + Math.Min(chunkWidth, width - left) - 1;
                            var tile = new LabelTile(pixels, new LabelBounds(left, top, right, bottom));
                            Array.Clear(pixels, 0, tile.Length);
                            foreach (var shape in row)
                            {
                                if (shape.Bounds.Left <= right && shape.Bounds.Right >= left)
                                    RasterizeLabelTile(tile, shape, ct);
                            }

                            // Missing chunks have the zero fill value. Sparse annotations need no background tile files.
                            if (!ContainsLabel(pixels, tile.Length))
                                continue;

                            int byteCount = tile.Length * sizeof(short);
                            Buffer.BlockCopy(pixels, 0, bytes, 0, byteCount);
                            var (t, c, z) = plane.Key;
                            await array.WriteRegionAsync(
                                new long[] { t, c, z, top, left },
                                new long[] { (long)t + 1, (long)c + 1, (long)z + 1, (long)bottom + 1, (long)right + 1 },
                                bytes.AsMemory(0, byteCount), ct).ConfigureAwait(false);
                        }
                        nextTileX = Math.Max(nextTileX, lastTileX + 1);
                    }
                }
            }
        }

        private static bool ContainsLabel(short[] pixels, int count) =>
            pixels.AsSpan(0, count).ContainsAnyExcept((short)0);

        private static LabelShape? PrepareLabelShape(ROI roi, int labelId, LabelRasterScale scale, LabelBounds imageBounds)
        {
            short label = (short)Math.Clamp(labelId, 1, short.MaxValue);
            if (roi.type == ROI.Type.Mask)
            {
                var mask = roi.roiMask;
                if (mask == null || mask.Width <= 0 || mask.Height <= 0)
                    return null;
                var projection = new MaskProjection(mask,
                    mask.PhysicalSizeX > 0 ? mask.PhysicalSizeX : scale.PhysicalX,
                    mask.PhysicalSizeY > 0 ? mask.PhysicalSizeY : scale.PhysicalY, scale);
                var bounds = imageBounds.Intersect(new LabelBounds(
                    projection.X(0), projection.Y(0), projection.X(mask.Width - 1), projection.Y(mask.Height - 1)));
                return bounds.IsEmpty ? null : new LabelShape(roi.type, label, bounds, Array.Empty<PointD>(), Mask: projection);
            }

            PointD[] points;
            if (roi.type is ROI.Type.Rectangle or ROI.Type.Ellipse)
            {
                var rect = roi.BoundingBox;
                points = new[] { new PointD(rect.X, rect.Y), new PointD(rect.X + rect.W, rect.Y + rect.H) };
            }
            else if (roi.type is ROI.Type.Point or ROI.Type.Label)
            {
                points = new[] { roi.Point };
            }
            else
            {
                points = roi.GetPoints();
                if (points == null || points.Length < 2)
                    return null;
            }

            points = points.Select(point => new PointD(point.X * scale.X, point.Y * scale.Y)).ToArray();
            if (points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                return null;

            bool filled = roi.type is ROI.Type.Rectangle or ROI.Type.Ellipse ||
                (points.Length >= 3 && (roi.type == ROI.Type.Freeform || (roi.type == ROI.Type.Polygon && roi.closed)));
            int radius = filled ? 0 : (Math.Max(1, (int)Math.Round(Math.Max(1.0, roi.strokeWidth))) - 1) / 2;
            double left = Math.Floor(points.Min(point => point.X)) - radius;
            double top = Math.Floor(points.Min(point => point.Y)) - radius;
            double right = Math.Ceiling(points.Max(point => point.X)) + radius;
            double bottom = Math.Ceiling(points.Max(point => point.Y)) + radius;
            if (right < imageBounds.Left || bottom < imageBounds.Top || left > imageBounds.Right || top > imageBounds.Bottom)
                return null;
            var clipped = new LabelBounds(
                (int)Math.Max(left, imageBounds.Left), (int)Math.Max(top, imageBounds.Top),
                (int)Math.Min(right, imageBounds.Right), (int)Math.Min(bottom, imageBounds.Bottom));
            return new LabelShape(roi.type, label, clipped, points, radius, filled);
        }

        private static void RasterizeLabelTile(LabelTile tile, LabelShape shape, CancellationToken ct)
        {
            var clipped = tile.Bounds.Intersect(shape.Bounds);
            if (shape.Mask is { } projection)
            {
                RasterizeMask(tile, clipped, projection, shape.Value, ct);
                return;
            }

            switch (shape.Type)
            {
                case ROI.Type.Point:
                case ROI.Type.Label:
                    PlotThickPoint(tile, (int)Math.Round(shape.Points[0].X), (int)Math.Round(shape.Points[0].Y),
                        shape.Value, shape.Radius);
                    break;
                case ROI.Type.Rectangle:
                    for (int y = clipped.Top; y <= clipped.Bottom; y++)
                        tile.Fill(y, clipped.Left, clipped.Right, shape.Value);
                    break;
                case ROI.Type.Ellipse:
                    FillEllipse(tile, clipped, shape.Points[0], shape.Points[1], shape.Value);
                    break;
                case ROI.Type.Polygon or ROI.Type.Freeform when shape.Filled:
                    for (int y = clipped.Top; y <= clipped.Bottom; y++)
                        for (int x = clipped.Left; x <= clipped.Right; x++)
                            if (PointInPolygon(x + 0.5, y + 0.5, shape.Points))
                                tile.Plot(x, y, shape.Value);
                    break;
                default:
                    int pointCount = shape.Type == ROI.Type.Line ? 2 : shape.Points.Length;
                    for (int index = 1; index < pointCount; index++)
                        DrawLabelLine(tile, shape.Points[index - 1], shape.Points[index], shape.Value, shape.Radius);
                    break;
            }
        }

        private static void FillEllipse(LabelTile tile, LabelBounds bounds, PointD start, PointD end, short label)
        {
            double left = Math.Min(start.X, end.X);
            double top = Math.Min(start.Y, end.Y);
            double rx = (Math.Max(start.X, end.X) - left) / 2.0;
            double ry = (Math.Max(start.Y, end.Y) - top) / 2.0;
            if (rx <= 0 || ry <= 0)
            {
                for (int y = bounds.Top; y <= bounds.Bottom; y++)
                    tile.Fill(y, bounds.Left, bounds.Right, label);
                return;
            }

            double cx = left + rx;
            double cy = top + ry;
            for (int y = bounds.Top; y <= bounds.Bottom; y++)
            {
                double ny = ((y + 0.5) - cy) / ry;
                for (int x = bounds.Left; x <= bounds.Right; x++)
                {
                    double nx = ((x + 0.5) - cx) / rx;
                    if ((nx * nx) + (ny * ny) <= 1.0)
                        tile.Plot(x, y, label);
                }
            }
        }

        private static bool PointInPolygon(double x, double y, PointD[] points)
        {
            bool inside = false;
            int j = points.Length - 1;

            for (int i = 0; i < points.Length; i++)
            {
                double xi = points[i].X;
                double yi = points[i].Y;
                double xj = points[j].X;
                double yj = points[j].Y;

                bool intersect = ((yi > y) != (yj > y)) &&
                                 (x < (xj - xi) * (y - yi) / Math.Max(1e-12, yj - yi) + xi);
                if (intersect)
                    inside = !inside;

                j = i;
            }

            return inside;
        }

        private static void DrawLabelLine(LabelTile tile, PointD start, PointD end, short label, int radius)
        {
            long x0 = (int)Math.Round(start.X);
            long y0 = (int)Math.Round(start.Y);
            long x1 = (int)Math.Round(end.X);
            long y1 = (int)Math.Round(end.Y);
            long dx = Math.Abs(x1 - x0);
            long dy = Math.Abs(y1 - y0);
            long sx = x0 < x1 ? 1 : -1;
            long sy = y0 < y1 ? 1 : -1;
            bool horizontal = dx >= dy;
            long major = Math.Max(dx, dy);
            long minor = Math.Min(dx, dy);
            long min = horizontal ? tile.Bounds.Left : tile.Bounds.Top;
            long max = horizontal ? tile.Bounds.Right : tile.Bounds.Bottom;
            long origin = horizontal ? x0 : y0;
            long direction = horizontal ? sx : sy;
            long first = Math.Max(0, (direction > 0 ? min - origin : origin - max) - radius);
            long last = Math.Min(major, (direction > 0 ? max - origin : origin - min) + radius);
            for (long step = first; step <= last; step++)
            {
                // Start at the original Bresenham offset so ties resolve the same way on either side of a tile boundary.
                long offset = major == 0 ? 0 : (long)(((ulong)step * (ulong)minor + (ulong)(major / 2)) / (ulong)major);
                PlotThickPoint(tile, x0 + sx * (horizontal ? step : offset), y0 + sy * (horizontal ? offset : step),
                    label, radius);
            }
        }

        private static void PlotThickPoint(LabelTile tile, long x, long y, short label, int radius)
        {
            long left = Math.Max(tile.Bounds.Left, x - radius);
            long right = Math.Min(tile.Bounds.Right, x + radius);
            if (left > right)
                return;

            long bottom = Math.Min(tile.Bounds.Bottom, y + radius);
            for (long yy = Math.Max(tile.Bounds.Top, y - radius); yy <= bottom; yy++)
                tile.Fill((int)yy, (int)left, (int)right, label);
        }

        private static void RasterizeMask(LabelTile tile, LabelBounds bounds, MaskProjection projection, short label, CancellationToken ct)
        {
            var mask = projection.Mask;
            int firstX = FindMaskStart(mask.Width, index => projection.X(index) >= bounds.Left);
            int lastX = FindMaskStart(mask.Width, index => projection.X(index) > bounds.Right);
            int firstY = FindMaskStart(mask.Height, index => projection.Y(index) >= bounds.Top);
            int lastY = FindMaskStart(mask.Height, index => projection.Y(index) > bounds.Bottom);
            for (int y = firstY; y < lastY; y++)
            {
                ct.ThrowIfCancellationRequested();
                int targetY = projection.Y(y);
                for (int x = firstX; x < lastX; x++)
                {
                    if (mask.GetValue(x, y) <= 0)
                        continue;
                    tile.Plot(projection.X(x), targetY, label);
                }
            }
        }

        private static int FindMaskStart(int length, Func<int, bool> reachesBound)
        {
            int start = 0;
            while (start < length)
            {
                int midpoint = start + (length - start) / 2;
                if (reachesBound(midpoint))
                    length = midpoint;
                else
                    start = midpoint + 1;
            }
            return start;
        }
        private static int GetAxisLength(AxisMetadata[] axes, long[] shape, string axisName)
        {
            for (int i = 0; i < axes.Length && i < shape.Length; i++)
            {
                if (string.Equals(axes[i].Name, axisName, StringComparison.OrdinalIgnoreCase))
                    return (int)shape[i];
            }
            return 0;
        }

        private static void GetRegionDimensions(RegionResult region, int fallbackWidth, int fallbackHeight, out int width, out int height)
        {
            width = Math.Max(1, fallbackWidth);
            height = Math.Max(1, fallbackHeight);

            if (region?.Shape == null || region.Shape.Length == 0)
                return;

            if (region.Axes != null && region.Axes.Length == region.Shape.Length)
            {
                for (int i = 0; i < region.Axes.Length; i++)
                {
                    string axisName = region.Axes[i].Name?.ToLowerInvariant() ?? string.Empty;
                    if (axisName == "x")
                        width = (int)Math.Max(1, region.Shape[i]);
                    else if (axisName == "y")
                        height = (int)Math.Max(1, region.Shape[i]);
                }
                return;
            }

            if (region.Shape.Length >= 2)
            {
                width = (int)Math.Max(1, region.Shape[^1]);
                height = (int)Math.Max(1, region.Shape[^2]);
            }
        }

        private static HashSet<int>? GetKnownLabelValues(ImageLabelMetadata metadata)
        {
            if (metadata?.Colors == null)
                return null;

            HashSet<int> values = new();
            foreach (var entry in metadata.Colors)
            {
                if (entry.LabelValue > 0)
                    values.Add(entry.LabelValue);
            }

            return values.Count > 0 ? values : null;
        }

        private static Dictionary<int, byte[]> SplitLabelPlane(byte[] raw, int w, int h, int bytesPerPixel, ISet<int>? knownLabelValues = null)
        {
            int total = w * h;
            var result = new Dictionary<int, byte[]>();

            for (int i = 0; i < total; i++)
            {
                int labelId = ReadLabelId(raw, i, bytesPerPixel);
                if (labelId == 0)
                    continue;
                if (knownLabelValues != null && !knownLabelValues.Contains(labelId))
                    continue;

                if (!result.TryGetValue(labelId, out byte[]? mask))
                {
                    mask = new byte[total];
                    result[labelId] = mask;
                }

                mask[i] = 255;
            }

            return result;
        }

        private static int ReadLabelId(byte[] raw, int pixelIndex, int bytesPerPixel)
        {
            int byteOffset = pixelIndex * bytesPerPixel;
            if (byteOffset < 0 || byteOffset >= raw.Length)
                return 0;

            return bytesPerPixel switch
            {
                1 => raw[byteOffset],
                2 => BitConverter.ToUInt16(raw, byteOffset),
                4 => BitConverter.ToInt32(raw, byteOffset),
                _ => raw[byteOffset],
            };
        }

        private static long[] BuildStart(AxisMetadata[] axes, long[] shape, int t, int c, int z)
        {
            long[] start = new long[axes.Length];
            for (int i = 0; i < axes.Length; i++)
            {
                start[i] = axes[i].Name.ToLowerInvariant() switch
                {
                    "t" => t,
                    "c" => c,
                    "z" => z,
                    _ => 0,
                };
            }
            return start;
        }

        private static long[] BuildEnd(AxisMetadata[] axes, long[] shape, int t, int c, int z, int sizeX, int sizeY)
        {
            long[] end = new long[axes.Length];
            for (int i = 0; i < axes.Length; i++)
            {
                end[i] = axes[i].Name.ToLowerInvariant() switch
                {
                    "t" => t + 1,
                    "c" => c + 1,
                    "z" => z + 1,
                    "x" => sizeX,
                    "y" => sizeY,
                    _ => shape[i],
                };
            }
            return end;
        }

        private static int GetAxisSizeStatic(AxisMetadata[] axes, long[] shape, string name, int fallback = 0)
        {
            for (int i = 0; i < axes.Length; i++)
            {
                if (axes[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return (int)shape[i];
            }
            return fallback;
        }

        private static byte[] ToBinaryMask(byte[] data, string dataType, int pixelCount)
        {
            int bytesPerPixel = dataType switch
            {
                "int8" => 1,
                "uint8" => 1,
                "int16" => 2,
                "uint16" => 2,
                "int32" => 4,
                "uint32" => 4,
                "float32" => 4,
                "int64" => 8,
                "uint64" => 8,
                "float64" => 8,
                _ => pixelCount > 0 ? Math.Max(1, data.Length / pixelCount) : 1
            };

            if (pixelCount <= 0 || data.Length == 0)
                return Array.Empty<byte>();

            var mask = new byte[pixelCount];
            for (int i = 0; i < pixelCount; i++)
            {
                int offset = i * bytesPerPixel;
                if (offset >= data.Length)
                    break;

                bool nonZero = false;
                for (int b = 0; b < bytesPerPixel && (offset + b) < data.Length; b++)
                {
                    if (data[offset + b] != 0)
                    {
                        nonZero = true;
                        break;
                    }
                }

                if (nonZero)
                    mask[i] = 255;
            }

            return mask;
        }

        private static object[] BuildExportMultiscales(BioImage image, List<ExportLevelInfo> exportLevels, string version,
            CameraExportMetadata camera)
        {
            if (PreservesCameraPyramid(image, exportLevels) && GetCameraMultiscale(image) is { } original)
            {
                var multiscale = JsonNode.Parse(original.GetRawText())!.AsObject();
                multiscale["version"] = version;
                NormalizeMultiscaleSpatialUnits(multiscale);
                var datasets = multiscale["datasets"]!.AsArray();
                for (int i = 0; i < datasets.Count; i++)
                    datasets[i]!["path"] = i.ToString(CultureInfo.InvariantCulture);
                return new object[] { multiscale };
            }

            var calibration = ReadExportCalibration(image, exportLevels, camera);
            var baseline = calibration.FirstOrDefault();
            return new object[]
            {
                new
                {
                    version,
                    name = Path.GetFileNameWithoutExtension(image.Filename),
                    axes = new object[]
                    {
                        Axis("t", "time", baseline.Time?.Unit),
                        new { name = "c", type = "channel" },
                        SpatialAxis("z", baseline.Z), SpatialAxis("y", baseline.Y), SpatialAxis("x", baseline.X)
                    },
                    datasets = BuildExportDatasets(exportLevels, calibration)
                }
            };

            static object Axis(string name, string type, string? unit) => string.IsNullOrEmpty(unit)
                ? (object)new { name, type } : new { name, type, unit };

            static object SpatialAxis(string name, AxisCalibration? axis) =>
                Axis(name, "space", axis is { } known ? known.Unit : "micrometer");
        }

        private static ExportLevelCalibration[] ReadExportCalibration(BioImage image,
            List<ExportLevelInfo> exportLevels, CameraExportMetadata camera)
        {
            if (camera.TiffCalibration is { } tiff)
            {
                AxisCalibration? time = camera.TiffNominalIntervalSeconds is double seconds
                    ? new AxisCalibration("second", seconds) : null;
                return exportLevels.Select(level => new ExportLevelCalibration(time,
                    TiffAxis(tiff.PixelSizeZ, tiff.StageZ, image.SizeZ, 1),
                    TiffAxis(tiff.PixelSizeY, tiff.StageY, image.SizeY, (double)exportLevels[0].SizeY / level.SizeY),
                    TiffAxis(tiff.PixelSizeX, tiff.StageX, image.SizeX, (double)exportLevels[0].SizeX / level.SizeX))).ToArray();
            }

            var root = GetStoredZarrLevel(image, 0);
            var baseTime = ImagePlaybackTiming.ReadZarrAxis(root, "t");
            var baseZ = ReadSpatialAxisInMicrometers(root, "z");
            var baseY = ReadSpatialAxisInMicrometers(root, "y");
            var baseX = ReadSpatialAxisInMicrometers(root, "x");
            return exportLevels.Select(level =>
            {
                var source = GetStoredZarrLevel(image, level.SourceIndex);
                return new ExportLevelCalibration(
                    ImagePlaybackTiming.ReadZarrAxis(source, "t") ?? baseTime,
                    ReadSpatialAxisInMicrometers(source, "z") ?? baseZ,
                    ReadSpatialAxisInMicrometers(source, "y") ?? ResampledAxis(baseY, level.ScaleY),
                    ReadSpatialAxisInMicrometers(source, "x") ?? ResampledAxis(baseX, level.ScaleX));
            }).ToArray();

            // A measured coordinate on a singleton axis can be located without knowing the spacing.
            static AxisCalibration TiffAxis(double? pixelSize, double? origin, int extent, double downsample)
            {
                bool metric = pixelSize.HasValue || (extent == 1 && origin.HasValue);
                return new AxisCalibration(metric ? "micrometer" : null, (pixelSize ?? 1) * downsample, metric ? origin : null);
            }

            static AxisCalibration? ResampledAxis(AxisCalibration? axis, double factor) =>
                axis is { } reference ? reference with { Scale = reference.Scale * factor } : null;
        }

        private static void NormalizeMultiscaleSpatialUnits(JsonObject multiscale)
        {
            var axes = multiscale["axes"]!.AsArray();
            double[] factors = [1, 1, 1, 1, 1];
            for (int i = 2; i < axes.Count; i++)
            {
                var axis = axes[i]!.AsObject();
                if (ImagePlaybackTiming.MicrometersPerLengthUnit(axis["unit"]?.GetValue<string>()) is not double factor)
                    continue;
                factors[i] = factor;
                axis["unit"] = "micrometer";
            }
            if (factors.All(factor => factor == 1))
                return;

            foreach (var dataset in multiscale["datasets"]!.AsArray().OfType<JsonObject>())
            {
                var transforms = dataset["coordinateTransformations"] as JsonArray;
                if (transforms == null)
                {
                    transforms = new JsonArray();
                    dataset["coordinateTransformations"] = transforms;
                }
                var scale = transforms.OfType<JsonObject>().FirstOrDefault(transform =>
                    transform["type"]?.GetValue<string>() == "scale")?["scale"] as JsonArray;
                if (scale == null)
                    transforms.Insert(0, new JsonObject { ["type"] = "scale", ["scale"] = JsonSerializer.SerializeToNode(factors) });
                else
                    ConvertComponents(scale);
                ConvertTranslations(transforms);
            }
            // Group scale is relative to the dataset scale. Only the group offsets carry units.
            if (multiscale["coordinateTransformations"] is JsonArray groupTransforms)
                ConvertTranslations(groupTransforms);

            void ConvertTranslations(JsonArray transforms)
            {
                foreach (var transform in transforms.OfType<JsonObject>())
                    if (transform["type"]?.GetValue<string>() == "translation" && transform["translation"] is JsonArray offset)
                        ConvertComponents(offset);
            }

            void ConvertComponents(JsonArray vector)
            {
                for (int i = 2; i < vector.Count && i < factors.Length; i++)
                    if (factors[i] != 1 && vector[i] is JsonValue entry && entry.TryGetValue<double>(out double value))
                        vector[i] = value * factors[i];
            }
        }

        private static void WriteRootMetadata(string outputDir, BioImage image, List<ExportLevelInfo> exportLevels,
            CameraExportMetadata camera)
        {
            var omeroNode = ZarrMetadataFixup.CreateRgbDisplayMetadata(image, camera.Attributes);
            var multiscales = BuildExportMultiscales(image, exportLevels, "0.5", camera);
            var attributes = new Dictionary<string, object>
            {
                ["ome"] = new { version = "0.5", multiscales, omero = omeroNode }
            };
            if (camera.Attributes.Count != 0)
                attributes["bioimager"] = camera.Attributes;
            var rootDoc = new { zarr_format = 3, node_type = "group", attributes };

            WriteText(
                Path.Combine(outputDir, "zarr.json"),
                JsonSerializer.Serialize(rootDoc, new JsonSerializerOptions { WriteIndented = true }));
        }

        internal static bool TryGetCameraLayout(BioImage image, out JsonElement camera, out int samples, out string[] names)
        {
            camera = default;
            samples = 1;
            names = Array.Empty<string>();
            if (GetStoredZarrLevel(image, 0) is not { } level || level.Shape.Length != 5 ||
                image.zarrReader?.RawAttributes is not { ValueKind: JsonValueKind.Object } source ||
                !source.TryGetProperty("bioimager", out camera) || camera.ValueKind != JsonValueKind.Object ||
                !camera.TryGetProperty("samplesPerChannel", out JsonElement count) ||
                count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out samples) || samples is not (1 or 3) ||
                !camera.TryGetProperty("cameraChannelNames", out JsonElement channels) ||
                channels.ValueKind != JsonValueKind.Array ||
                channels.GetArrayLength() <= 0 || (long)channels.GetArrayLength() * samples != level.Shape[1])
                return false;

            var sourceNames = channels.EnumerateArray().Select((channel, i) =>
                channel.ValueKind == JsonValueKind.String ? channel.GetString() ?? $"Channel {i + 1}" : $"Channel {i + 1}").ToArray();
            names = image.SizeC == sourceNames.Length && image.Channels.Count >= sourceNames.Length
                ? image.Channels.Take(sourceNames.Length).Select((channel, i) =>
                    string.IsNullOrWhiteSpace(channel.Name) ? sourceNames[i] : channel.Name).ToArray()
                : sourceNames;
            return true;
        }

        private static bool PreservesCameraPyramid(BioImage image, List<ExportLevelInfo> exportLevels)
        {
            if (!TryGetCameraLayout(image, out _, out int samples, out string[] names) ||
                GetCameraMultiscale(image) is not { } multiscale ||
                !multiscale.TryGetProperty("datasets", out JsonElement datasets) ||
                datasets.ValueKind != JsonValueKind.Array ||
                datasets.GetArrayLength() != exportLevels.Count || image.levels.Count != exportLevels.Count)
                return false;

            for (int i = 0; i < exportLevels.Count; i++)
            {
                var export = exportLevels[i];
                var shape = image.levels[i].Shape;
                if (export.SourceIndex != i || datasets[i].ValueKind != JsonValueKind.Object || shape.Length != 5 ||
                    shape[0] != image.SizeT || shape[1] != names.Length * samples || shape[2] != image.SizeZ ||
                    shape[3] != export.SizeY || shape[4] != export.SizeX)
                    return false;
            }
            return true;
        }

        private static JsonElement? GetCameraMultiscale(BioImage image) =>
            image.zarrReader?.RawAttributes is { } attributes ? GetCanonicalMultiscale(attributes) : null;

        private static JsonElement? GetCanonicalMultiscale(JsonElement source)
        {
            if (source.ValueKind != JsonValueKind.Object)
                return null;
            if (source.TryGetProperty("ome", out JsonElement ome) && ome.ValueKind == JsonValueKind.Object)
                source = ome;
            if (!source.TryGetProperty("multiscales", out JsonElement list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() != 1 || list[0].ValueKind != JsonValueKind.Object ||
                !list[0].TryGetProperty("axes", out JsonElement axes) || axes.ValueKind != JsonValueKind.Array ||
                axes.GetArrayLength() != 5)
                return null;

            string[] writtenAxes = { "t", "c", "z", "y", "x" };
            for (int i = 0; i < writtenAxes.Length; i++)
            {
                if (axes[i].ValueKind != JsonValueKind.Object || !axes[i].TryGetProperty("name", out JsonElement name) ||
                    name.ValueKind != JsonValueKind.String || name.GetString() != writtenAxes[i])
                    return null;
            }
            return list[0];
        }

        private static CameraExportMetadata BuildCameraExportMetadata(BioImage image, string outputDir,
            List<ExportLevelInfo> exportLevels, CancellationToken cancellationToken)
        {
            bool hasCameraLayout = TryGetCameraLayout(image, out JsonElement original, out int samples, out string[] names);
            var tiffTiming = hasCameraLayout ? null : ImagePlaybackTiming.ReadTiffAcquisitionTiming(image, cancellationToken);
            var sourceField = tiffTiming?.SourceField ?? ImagePlaybackTiming.ReadZarrFieldSource(original, image.levels?.FirstOrDefault());
            if (!hasCameraLayout)
            {
                if (tiffTiming == null && sourceField == null && !PackedZarrRgb.IsPacked(image))
                    return new CameraExportMetadata(new Dictionary<string, object>());

                samples = IsInterleavedRgbFormat(DetermineSourcePixelFormat(image)) ? PackedZarrRgb.SamplesPerChannel : 1;
                names = Enumerable.Range(0, image.SizeC).Select(c =>
                    c < image.Channels.Count && !string.IsNullOrWhiteSpace(image.Channels[c]?.Name)
                        ? image.Channels[c].Name : $"Channel {c + 1}").ToArray();
            }

            var camera = new Dictionary<string, object>
            {
                ["cameraChannelNames"] = names,
                ["samplesPerChannel"] = samples
            };
            if (sourceField is { } field)
            {
                camera[ImagePlaybackTiming.SourceFieldKey] = field.ToZarrMetadata();
                camera[ImagePlaybackTiming.FieldProvenanceKey] = field.DescribeLegacy();
            }
            if (tiffTiming != null)
            {
                if (tiffTiming.AcquisitionStartUtc is { } start)
                    camera["acquisitionStartUtc"] = start;
                if (tiffTiming.RequestedExposureMilliseconds is double exposure)
                    camera[ImagePlaybackTiming.RequestedExposureKey] = exposure;
                if (tiffTiming.RequestedIntervalSeconds is double interval)
                    camera[ImagePlaybackTiming.RequestedIntervalKey] = interval;

                CopyTiffPlaneMeasurement(camera, ImagePlaybackTiming.PlaneElapsedKey, image, tiffTiming,
                    plane => plane.ElapsedSeconds, cancellationToken);
                CopyTiffPlaneMeasurement(camera, ImagePlaybackTiming.PlaneExposureKey, image, tiffTiming,
                    plane => plane.ExposureSeconds, cancellationToken);
                CopyTiffPlaneMeasurement(camera, ImagePlaybackTiming.PlaneStageXKey, image, tiffTiming,
                    plane => plane.StageXMicrometers, cancellationToken);
                CopyTiffPlaneMeasurement(camera, ImagePlaybackTiming.PlaneStageYKey, image, tiffTiming,
                    plane => plane.StageYMicrometers, cancellationToken);
                CopyTiffPlaneMeasurement(camera, ImagePlaybackTiming.PlaneFocusKey, image, tiffTiming,
                    plane => plane.StageZMicrometers, cancellationToken);
                if (tiffTiming.HasMosaicFieldRecords)
                {
                    if (tiffTiming.TiffMosaicFields is not { } fields)
                        throw new InvalidDataException("The OME-TIFF mosaic is missing its field records.");
                    ZarrMosaicFieldLog.WriteTiffFields(fields, camera, image.SizeX, image.SizeY, image.SizeC,
                        outputDir, cancellationToken);
                    CopyTiffMosaicPyramidChecksums(tiffTiming.TiffMosaicPyramidChecksums, camera, image, exportLevels);
                }
                if (camera.Count == 2)
                    camera.Clear();
            }
            if (hasCameraLayout)
            {
                foreach (string key in new[] { "acquisitionStartUtc", "requestedExposureMilliseconds", "requestedIntervalSeconds",
                    ImagePlaybackTiming.PlaneElapsedKey, ImagePlaybackTiming.PlaneExposureKey,
                    ImagePlaybackTiming.PlaneElapsedKey + ImagePlaybackTiming.PlaneChannelSuffix,
                    ImagePlaybackTiming.PlaneExposureKey + ImagePlaybackTiming.PlaneChannelSuffix,
                    ImagePlaybackTiming.PlaneFocusKey, ImagePlaybackTiming.PlaneStageXKey, ImagePlaybackTiming.PlaneStageYKey,
                    ImagePlaybackTiming.PlaneFocusKey + ImagePlaybackTiming.PlaneChannelSuffix,
                    ImagePlaybackTiming.PlaneStageXKey + ImagePlaybackTiming.PlaneChannelSuffix,
                    ImagePlaybackTiming.PlaneStageYKey + ImagePlaybackTiming.PlaneChannelSuffix })
                {
                    if (original.TryGetProperty(key, out JsonElement value))
                        camera[key] = value;
                }
                if (PreservesCameraPyramid(image, exportLevels))
                {
                    CopyMosaicFields(original, camera, image, outputDir, cancellationToken);
                    foreach (string key in new[] { "planeChecksums", "pyramidChecksums" })
                    {
                        if (original.TryGetProperty(key, out JsonElement value))
                            camera[key] = value;
                    }
                }
            }

            return new CameraExportMetadata(camera, tiffTiming?.TiffCalibration, tiffTiming?.NominalIntervalSeconds);
        }

        private static void CopyTiffMosaicPyramidChecksums(string? xmlValue, Dictionary<string, object> camera,
            BioImage image, List<ExportLevelInfo> exportLevels)
        {
            // TIFF native levels are read directly only when their original geometry and ordering are retained.
            if (string.IsNullOrWhiteSpace(xmlValue) || exportLevels.Count <= 1 ||
                exportLevels.Count != image.PyramidNativeLevelCount ||
                exportLevels.Where((level, index) => level.SourceIndex != index).Any())
                return;

            using var document = JsonDocument.Parse(xmlValue);
            JsonElement metadata = document.RootElement;
            if (metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array &&
                levels.GetArrayLength() == exportLevels.Count - 1)
                camera["pyramidChecksums"] = metadata.Clone();
        }

        private static void CopyTiffPlaneMeasurement(Dictionary<string, object> camera, string key, BioImage image,
            ImagePlaybackTiming timing, Func<ImagePlaybackTiming.PlaneTiming, double?> select, CancellationToken cancellationToken)
        {
            var shared = new double?[image.SizeT][];
            double?[][][]? byChannel = null;
            bool hasSharedValues = false;
            var channelValues = new double?[image.SizeC];
            for (int t = 0; t < image.SizeT; t++)
            {
                shared[t] = new double?[image.SizeZ];
                for (int z = 0; z < image.SizeZ; z++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int c = 0; c < channelValues.Length; c++)
                        channelValues[c] = select(timing.GetPlaneTiming(new AForge.ZCT(z, c, t)));

                    double? first = channelValues[0];
                    if (channelValues.All(value => value == first))
                    {
                        shared[t][z] = first;
                        hasSharedValues |= first.HasValue;
                    }
                    else
                    {
                        byChannel ??= new double?[image.SizeT][][];
                        byChannel[t] ??= new double?[image.SizeZ][];
                        byChannel[t][z] = (double?[])channelValues.Clone();
                    }
                }
            }

            // Keep the original T/Z table for shared values so existing readers can still use them.
            if (hasSharedValues)
                camera[key] = shared;
            if (byChannel != null)
                camera[key + ImagePlaybackTiming.PlaneChannelSuffix] = byChannel;
        }

        private static void CopyMosaicFields(JsonElement sourceMetadata, Dictionary<string, object> camera,
            BioImage image, string outputRoot, CancellationToken cancellationToken)
        {
            if (!sourceMetadata.TryGetProperty("mosaicFields", out JsonElement fields) || fields.ValueKind != JsonValueKind.Object
                || !fields.TryGetProperty("path", out JsonElement key) || key.ValueKind != JsonValueKind.String
                || key.GetString() != ZarrMosaicFieldLog.PathInStore)
                return;

            string sourceRoot = image.SourceFile;
            Uri.TryCreate(sourceRoot, UriKind.Absolute, out var sourceUri);
            bool remote = ZarrMosaicFieldLog.IsRemote(sourceUri);
            string? source = null;
            if (!remote)
            {
                if (sourceUri?.IsFile == true)
                    sourceRoot = sourceUri.LocalPath;
                if (!Directory.Exists(sourceRoot))
                    return;
                source = Path.GetFullPath(Path.Combine(sourceRoot, ZarrMosaicFieldLog.PathInStore));
                if (!File.Exists(source))
                    throw new FileNotFoundException("The saved mosaic is missing its field record.", source);
            }

            string destination = Path.GetFullPath(Path.Combine(outputRoot, ZarrMosaicFieldLog.PathInStore));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!destination.Equals(source, comparison))
            {
                string directory = Path.GetDirectoryName(destination)!;
                Directory.CreateDirectory(directory);
                if (ZarrMosaicFieldLog.IsLink(directory) || (File.Exists(destination) && ZarrMosaicFieldLog.IsLink(destination)))
                    throw new IOException("The mosaic field record uses a symbolic link.");

                string staging = Path.Combine(directory, $".mosaic-fields-{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var input = remote
                        ? ZarrMosaicFieldLog.OpenRemoteAsync(image.zarrReader, sourceUri!, cancellationToken).GetAwaiter().GetResult()
                        : new ZarrMosaicFieldLog.OpenedLog(ZarrMosaicFieldLog.OpenLocal(source!)))
                    using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                        FileOptions.Asynchronous))
                    {
                        input.Content.CopyToAsync(output, cancellationToken).GetAwaiter().GetResult();
                    }
                    if (remote)
                        CheckRemoteMosaicFieldsAsync(staging, fields, cancellationToken).GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(staging, destination, overwrite: true);
                }
                finally
                {
                    File.Delete(staging);
                }
            }

            camera["mosaicFields"] = fields;
            if (sourceMetadata.TryGetProperty("mosaicPlan", out JsonElement plan) && plan.ValueKind == JsonValueKind.Object)
                camera["mosaicPlan"] = plan;

        }

        private static async Task CheckRemoteMosaicFieldsAsync(string filename, JsonElement fields, CancellationToken cancellationToken)
        {
            await using var log = ZarrMosaicFieldLog.OpenLocal(filename);
            int count = 0;
            await foreach (var _ in ZarrMosaicFieldLog.ReadRecordsAsync(log, cancellationToken).ConfigureAwait(false))
                count++;
            ZarrMosaicFieldLog.VerifyCount(count, ZarrMosaicFieldLog.DeclaredCount(fields));
        }

        private static object[] BuildExportDatasets(List<ExportLevelInfo> exportLevels,
            ExportLevelCalibration[]? calibration = null)
        {
            var datasets = new List<object>();
            for (int i = 0; i < exportLevels.Count; i++)
            {
                var level = exportLevels[i];
                var axes = calibration?[i] ?? default;
                double[] scale = [axes.Time?.Scale ?? 1, 1,
                    axes.Z?.Scale ?? NormalizePhysicalSize(level.PhysicalSizeZ),
                    axes.Y?.Scale ?? NormalizePhysicalSize(level.PhysicalSizeY),
                    axes.X?.Scale ?? NormalizePhysicalSize(level.PhysicalSizeX)];
                var scaling = new { type = "scale", scale };
                double? t = axes.Time?.Origin, z = axes.Z?.Origin, y = axes.Y?.Origin, x = axes.X?.Origin;
                double[]? translation = t.HasValue || z.HasValue || y.HasValue || x.HasValue
                    ? [t ?? 0, 0, z ?? 0, y ?? 0, x ?? 0] : null;
                object[] transforms = translation == null ? [scaling] : [scaling, new { type = "translation", translation }];
                datasets.Add(new { path = i.ToString(CultureInfo.InvariantCulture), coordinateTransformations = transforms });
            }

            return datasets.ToArray();
        }

        private static List<ExportLevelInfo> BuildExportLevels(BioImage b)
        {
            var exportLevels = new List<ExportLevelInfo>();
            if (b == null)
                return exportLevels;

            if (b.Resolutions.Count == 0)
            {
                exportLevels.Add(new ExportLevelInfo(
                    0,
                    b.SizeX,
                    b.SizeY,
                    new ResolutionLevelDescriptor(b.SizeX, b.SizeY, 1.0),
                    1.0,
                    1.0,
                    1.0,
                    GetRootPhysicalSizeX(b),
                    GetRootPhysicalSizeY(b),
                    GetRootPhysicalSizeZ(b)));
                return exportLevels;
            }

            int lastSizeX = int.MaxValue;
            int lastSizeY = int.MaxValue;
            bool haveLast = false;
            int resolutionCount = TryGetCameraLayout(b, out _, out _, out _)
                ? Math.Min(b.Resolutions.Count, b.levels.Count) : b.Resolutions.Count;

            for (int sourceIndex = 0; sourceIndex < resolutionCount; sourceIndex++)
            {
                var res = b.Resolutions[sourceIndex];
                if (res.SizeX <= 0 || res.SizeY <= 0)
                    continue;

                if (haveLast && (res.SizeX > lastSizeX || res.SizeY > lastSizeY))
                    break;

                if (haveLast && res.SizeX == lastSizeX && res.SizeY == lastSizeY)
                    continue;

                double downsample = b.GetLevelDownsample(sourceIndex);
                if (!double.IsFinite(downsample) || downsample <= 0)
                    downsample = 1.0;

                double basePhysicalSizeX = exportLevels.Count > 0
                    ? exportLevels[0].PhysicalSizeX
                    : GetRootPhysicalSizeX(b);
                double basePhysicalSizeY = exportLevels.Count > 0
                    ? exportLevels[0].PhysicalSizeY
                    : GetRootPhysicalSizeY(b);
                double physicalSizeX = NormalizePhysicalSize(basePhysicalSizeX * downsample);
                double physicalSizeY = NormalizePhysicalSize(basePhysicalSizeY * downsample);

                exportLevels.Add(new ExportLevelInfo(
                    sourceIndex,
                    res.SizeX,
                    res.SizeY,
                    new ResolutionLevelDescriptor(res.SizeX, res.SizeY, downsample),
                    downsample,
                    downsample,
                    downsample,
                    physicalSizeX,
                    physicalSizeY,
                    NormalizePhysicalSize(res.PhysicalSizeZ)));

                lastSizeX = res.SizeX;
                lastSizeY = res.SizeY;
                haveLast = true;
            }

            if (exportLevels.Count == 0 && b.SizeX > 0 && b.SizeY > 0)
            {
                exportLevels.Add(new ExportLevelInfo(
                    0,
                    b.SizeX,
                    b.SizeY,
                    new ResolutionLevelDescriptor(b.SizeX, b.SizeY, 1.0),
                    1.0,
                    1.0,
                    1.0,
                    GetRootPhysicalSizeX(b),
                    GetRootPhysicalSizeY(b),
                    GetRootPhysicalSizeZ(b)));
            }

            return exportLevels;
        }

        private static bool IsAssociatedResolution(BioImage image, int sourceIndex)
        {
            if (image == null)
                return false;

            return (image.MacroResolution.HasValue && image.MacroResolution.Value == sourceIndex) ||
                   (image.LabelResolution.HasValue && image.LabelResolution.Value == sourceIndex);
        }

        private static string MapV2Dtype(AForge.PixelFormat pixelFormat)
        {
            return pixelFormat switch
            {
                AForge.PixelFormat.Format8bppIndexed => "|u1",
                AForge.PixelFormat.Format24bppRgb    => "|u1",
                AForge.PixelFormat.Format32bppArgb   => "|u1",
                AForge.PixelFormat.Format32bppRgb    => "|u1",
                AForge.PixelFormat.Format16bppGrayScale => "<u2",
                AForge.PixelFormat.Format48bppRgb    => "<u2",
                _ => "<u2"
            };
        }

        private static object BuildV2BloscCompressor(AForge.PixelFormat pixelFormat)
        {
            return new
            {
                id = "blosc",
                cname = "lz4",
                clevel = 5,
                shuffle = 1,
                blocksize = 0
            };
        }

        private static void WriteText(string path, string content)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(path, content);
        }

        private static bool IsSupportedLabelDataType(string dataType)
        {
            return string.Equals(dataType, "bool", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "int8", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "uint8", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "int16", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "uint16", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "int32", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "uint32", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "int64", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "uint64", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "float32", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(dataType, "float64", StringComparison.OrdinalIgnoreCase);
        }

        private static Color PickLabelColor(ImageLabelMetadata metadata, int labelValue)
        {
            if (metadata?.Colors != null)
            {
                foreach (var entry in metadata.Colors)
                {
                    if (entry.LabelValue != labelValue)
                        continue;

                    var rgba = entry.Rgba;
                    if (rgba != null && rgba.Length >= 4 &&
                        (rgba[0] != 0 || rgba[1] != 0 || rgba[2] != 0 || rgba[3] != 0))
                    {
                        return Color.FromArgb(rgba[3], rgba[0], rgba[1], rgba[2]);
                    }
                }
            }

            return GetFallbackLabelColor(labelValue);
        }

        private static (double Scale, double Origin)? ReadLabelSpatialAxis(ResolutionLevelNode level, string name)
        {
            if (level.Dataset.CoordinateTransformations?.Length is not > 0 &&
                level.Multiscale.CoordinateTransformations?.Length is not > 0)
                return null;

            return ReadSpatialAxisInMicrometers(level, name) is { } axis ? (axis.Scale, axis.Origin ?? 0) : null;
        }

        private static AxisCalibration? ReadSpatialAxisInMicrometers(ResolutionLevelNode? level, string name)
        {
            if (ImagePlaybackTiming.ReadZarrAxis(level, name) is not { } axis)
                return null;
            if (ImagePlaybackTiming.MicrometersPerLengthUnit(axis.Unit) is not double factor)
                return axis;

            double scale = axis.Scale * factor;
            double? origin = axis.Origin * factor;
            return double.IsFinite(scale) && scale > 0 && !(origin is double offset && !double.IsFinite(offset))
                ? new AxisCalibration("micrometer", scale, origin) : null;
        }

        private static Color GetFallbackLabelColor(int labelValue)
        {
            lock (s_labelColorLock)
            {
                if (s_generatedLabelColors.TryGetValue(labelValue, out var cached))
                    return cached;

                var color = ColorFromHsv((s_labelColorRandom.NextDouble() + (labelValue * 0.6180339887498949)) % 1.0);
                s_generatedLabelColors[labelValue] = color;
                return color;
            }
        }

        private static Color ColorFromHsv(double hue)
        {
            double saturation = 0.65 + (s_labelColorRandom.NextDouble() * 0.2);
            double value = 0.80 + (s_labelColorRandom.NextDouble() * 0.15);
            hue = (hue % 1.0 + 1.0) % 1.0;
            double h = hue * 6.0;
            int sector = (int)Math.Floor(h);
            double fraction = h - sector;
            double p = value * (1.0 - saturation);
            double q = value * (1.0 - saturation * fraction);
            double t = value * (1.0 - saturation * (1.0 - fraction));

            double r, g, b;
            switch (sector % 6)
            {
                case 0: r = value; g = t; b = p; break;
                case 1: r = q; g = value; b = p; break;
                case 2: r = p; g = value; b = t; break;
                case 3: r = p; g = q; b = value; break;
                case 4: r = t; g = p; b = value; break;
                default: r = value; g = p; b = q; break;
            }

            return Color.FromArgb(
                96,
                (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255),
                (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255),
                (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255));
        }

        // =====================================================================
        // Channel-extraction helper
        // =====================================================================

        /// Extracts one colour channel from an interleaved buffer.
        ///
        /// Given pixels stored as [C0 C1 C2 C0 C1 C2 ...] with
        /// <paramref name="bytesPerSample"/> bytes per component, returns
        /// a contiguous single-channel plane for <paramref name="channelIndex"/>.
        /// For BGRA sources pass the remapped byte index so that byte-order
        /// correction happens here.
        /// </summary>
        private static byte[] DeinterleaveChannel(
            byte[] interleaved,
            int    channelIndex,
            int    totalChannels,
            int    bytesPerSample,
            int    pixelCount)
        {
            var output       = new byte[pixelCount * bytesPerSample];
            var stride       = totalChannels * bytesPerSample;
            var channelStart = channelIndex  * bytesPerSample;

            for (int px = 0; px < pixelCount; px++)
            {
                var srcOffset = px * stride + channelStart;
                var dstOffset = px * bytesPerSample;

                for (int byteIdx = 0; byteIdx < bytesPerSample; byteIdx++)
                    output[dstOffset + byteIdx] = interleaved[srcOffset + byteIdx];
            }

            return output;
        }
    }
}
