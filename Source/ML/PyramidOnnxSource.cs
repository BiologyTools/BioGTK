#nullable enable

extern alias BioFormats;

using AForge;
using System.Buffers.Binary;
using ZarrNET.Core.Nodes;
using FormatTools = BioFormats::loci.formats.FormatTools;

namespace BioGTK.ML;

/// <summary>Reads the captured Z/C/T plane at a native pyramid level.</summary>
internal sealed class PyramidOnnxSource
{
    private readonly BioImage image;
    private readonly ZCT coordinate;
    private readonly ViewerSpatialCalibration grid;
    private readonly ResolutionLevelNode? zarr;
    private readonly int[] rgb;
    private readonly bool packedZarr;
    private readonly bool normalize;

    internal PyramidOnnxSource(BioImage image, ZCT coordinate, ViewerSpatialCalibration grid, bool normalize)
    {
        this.image = image;
        this.coordinate = coordinate;
        this.grid = grid;
        this.normalize = normalize;
        rgb = Enumerable.Range(0, 3).Select(i => Math.Clamp(
            i < image.rgbChannels.Length ? image.rgbChannels[i] : i, 0, Math.Max(0, image.SizeC - 1))).ToArray();
        packedZarr = PackedZarrRgb.IsPacked(image);

        if (image.IsZarrSource)
        {
            if (image.levels == null || grid.Level >= image.levels.Count)
                throw new NotSupportedException("Select a stored OME-Zarr pyramid level.");
            zarr = image.levels[grid.Level];
            var axes = zarr.EffectiveAxes;
            for (int i = 0; i < axes.Length; i++)
            {
                long length = zarr.Shape[i];
                bool compatible = axes[i].Name.ToLowerInvariant() switch
                {
                    "x" => length == grid.Width,
                    "y" => length == grid.Height,
                    "z" => length > coordinate.Z,
                    "t" => length > coordinate.T,
                    "c" => length >= (packedZarr ? 3L * image.SizeC : image.SizeC),
                    _ => length == 1
                };
                if (!compatible)
                    throw new NotSupportedException("The stored Zarr axes do not match the selected image plane and pyramid level.");
            }
        }
        else if (image.openSlideImage == null && image.imRead == null)
            throw new NotSupportedException("Open a pyramid backed by OpenSlide, Bio-Formats, or OME-Zarr.");
    }

    internal static InferenceRegion SelectRegion(ViewerSpatialCalibration grid, RectangleD bounds)
    {
        var pixel = grid.ToPixel(bounds);
        if (!double.IsFinite(pixel.X) || !double.IsFinite(pixel.Y) || !double.IsFinite(pixel.W) || !double.IsFinite(pixel.H))
            throw new ArgumentException("The selected rectangle has invalid coordinates.");

        // Include exactly the pixels whose centers are within the rectangle.
        static int Edge(double coordinate, int limit) => (int)Math.Clamp(Math.Ceiling(coordinate - 0.5), 0, limit);
        int left = Edge(Math.Min(pixel.X, pixel.X + pixel.W), grid.Width);
        int right = Edge(Math.Max(pixel.X, pixel.X + pixel.W), grid.Width);
        int top = Edge(Math.Min(pixel.Y, pixel.Y + pixel.H), grid.Height);
        int bottom = Edge(Math.Max(pixel.Y, pixel.Y + pixel.H), grid.Height);
        if (right <= left || bottom <= top)
            throw new ArgumentException("The selected rectangle does not contain pixels at this pyramid level.");
        return new(left, top, right - left, bottom - top);
    }

    internal async Task ReadAsync(InferenceTile tile, int channels, float[] destination, CancellationToken token)
    {
        if (zarr != null)
        {
            if (packedZarr)
            {
                for (int component = 0; component < 3; component++)
                    await ReadZarrPlaneAsync(tile, PackedZarrRgb.GetStoredChannel(coordinate.C, component),
                        channels == 1 ? 0 : component, channels == 1 ? Luminance(component) : 1,
                        destination, token).ConfigureAwait(false);
            }
            else if (channels == 1 || image.SizeC == 1)
            {
                await ReadZarrPlaneAsync(tile, coordinate.C, 0, 1, destination, token).ConfigureAwait(false);
                ReplicateGray(tile, channels, destination);
            }
            else
            {
                for (int channel = 0; channel < channels; channel++)
                    await ReadZarrPlaneAsync(tile, rgb[channel], channel, 1, destination, token).ConfigureAwait(false);
            }
            return;
        }

        token.ThrowIfCancellationRequested();
        if (image.openSlideImage is { } slide)
        {
            var area = tile.Source;
            double downsample = slide.GetLevelDownsample(grid.Level);
            byte[] bgra = slide.ReadRegion(grid.Level, (long)Math.Round(area.X * downsample),
                (long)Math.Round(area.Y * downsample), area.Width, area.Height);
            var raster = new Raster(bgra, area.Width, area.Height, 0, 0, SampleType.UInt8, 4,
                Interleaved: true, LittleEndian: true, Bgr: true);
            WriteRaster(tile, raster, channels, 0, destination, token);
            return;
        }

        var plane = ReadBioFormatsTile(tile.Source, coordinate.C);
        if (plane.Components >= 3 || channels == 1 || image.SizeC == 1)
        {
            WriteRaster(tile, plane, channels, 0, destination, token);
            if (plane.Components == 1)
                ReplicateGray(tile, channels, destination);
            return;
        }

        for (int channel = 0; channel < channels; channel++)
        {
            token.ThrowIfCancellationRequested();
            var raster = rgb[channel] == coordinate.C ? plane : ReadBioFormatsTile(tile.Source, rgb[channel]);
            WriteRaster(tile, raster, 1, channel, destination, token);
        }
    }

    private static void ReplicateGray(InferenceTile tile, int channels, float[] destination)
    {
        for (int channel = 1; channel < channels; channel++)
            Array.Copy(destination, 0, destination, channel * tile.PlaneSize, tile.PlaneSize);
    }

    private Raster ReadBioFormatsTile(InferenceRegion area, int channel)
    {
        var reader = image.imRead ?? throw new IOException("The image reader is no longer available.");
        lock (reader)
        {
            int previousSeries = reader.getSeries();
            int previousResolution = reader.getResolution();
            try
            {
                reader.setSeries(image.series);
                int resolutions = reader.getResolutionCount();
                bool flattened = reader.hasFlattenedResolutions();
                if (grid.Level < resolutions)
                    reader.setResolution(grid.Level);
                else if (resolutions == 1 && image.series + grid.Level < reader.getSeriesCount())
                {
                    reader.setSeries(image.series + grid.Level);
                    reader.setResolution(0);
                }
                else
                    throw new NotSupportedException("This Bio-Formats reader cannot access the selected pyramid level.");

                if (reader.getSizeX() != grid.Width || reader.getSizeY() != grid.Height)
                    throw new InvalidDataException("The reader's pyramid level dimensions differ from the viewer's.");
                int components = reader.getRGBChannelCount();
                if (components is not (1 or 3 or 4))
                    throw new NotSupportedException($"The model runner cannot read tiles with {components} samples per pixel.");
                var type = ParseSampleType(FormatTools.getPixelTypeString(reader.getPixelType()));
                // Some flattened readers require a minimum read extent of two pixels.
                int width = flattened ? Math.Max(area.Width, Math.Min(2, grid.Width)) : area.Width;
                int height = flattened ? Math.Max(area.Height, Math.Min(2, grid.Height)) : area.Height;
                int x = Math.Min(area.X, grid.Width - width);
                int y = Math.Min(area.Y, grid.Height - height);
                int frame = reader.getIndex(coordinate.Z, channel, coordinate.T);
                byte[] bytes = reader.openBytes(frame, x, y, width, height);
                return new(bytes, width, height, area.X - x, area.Y - y, type, components,
                    components == 1 || reader.isInterleaved(), reader.isLittleEndian(), Bgr: false);
            }
            finally
            {
                if (reader.getSeries() != previousSeries) reader.setSeries(previousSeries);
                if (reader.getResolution() != previousResolution) reader.setResolution(previousResolution);
            }
        }
    }

    private async Task ReadZarrPlaneAsync(InferenceTile tile, int storedChannel, int destinationChannel,
        float weight, float[] destination, CancellationToken token)
    {
        var area = tile.Source;
        var plane = await zarr!.ReadTileAsync(area.X, area.Y, area.Width, area.Height,
            t: coordinate.T, c: storedChannel, z: coordinate.Z, ct: token).ConfigureAwait(false)
            ?? throw new IOException("The OME-Zarr reader returned no pixels for a tile.");
        int axisX = Array.FindIndex(plane.Axes, a => a.Name.Equals("x", StringComparison.OrdinalIgnoreCase));
        int axisY = Array.FindIndex(plane.Axes, a => a.Name.Equals("y", StringComparison.OrdinalIgnoreCase));
        if (axisX < 0 || axisY < 0 || plane.Shape[axisX] != area.Width || plane.Shape[axisY] != area.Height ||
            plane.ElementCount != (long)area.Width * area.Height)
            throw new InvalidDataException("The OME-Zarr tile dimensions do not match the requested region.");

        var type = ParseSampleType(plane.DataType);
        int sampleBytes = BytesPerSample(type);
        if (plane.Data.Length != area.Width * area.Height * sampleBytes)
            throw new InvalidDataException("The OME-Zarr tile byte count does not match its dimensions.");
        int planeOffset = destinationChannel * tile.PlaneSize;
        float scale = Scale(type) * weight;
        for (int row = 0; row < area.Height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int col = 0; col < area.Width; col++)
            {
                int index = axisX > axisY ? row * area.Width + col : col * area.Height + row;
                destination[planeOffset + tile.InputOffset(row, col)] +=
                    ReadSample(plane.Data, index * sampleBytes, type, BitConverter.IsLittleEndian) * scale;
            }
        }
    }

    private void WriteRaster(InferenceTile tile, Raster raster, int channels, int destinationChannel,
        float[] destination, CancellationToken token)
    {
        int sampleBytes = BytesPerSample(raster.Type);
        int pixels = raster.Width * raster.Height;
        if (raster.Bytes.Length != (long)pixels * raster.Components * sampleBytes)
            throw new InvalidDataException("The image tile byte count does not match its dimensions.");
        int pixelStride = raster.Interleaved ? raster.Components * sampleBytes : sampleBytes;
        int componentStride = raster.Interleaved ? sampleBytes : pixels * sampleBytes;
        float scale = Scale(raster.Type);
        for (int row = 0; row < tile.Source.Height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int col = 0; col < tile.Source.Width; col++)
            {
                int source = ((row + raster.OffsetY) * raster.Width + col + raster.OffsetX) * pixelStride;
                int output = destinationChannel * tile.PlaneSize + tile.InputOffset(row, col);
                if (raster.Components == 1)
                {
                    destination[output] = ReadSample(raster.Bytes, source, raster.Type, raster.LittleEndian) * scale;
                    continue;
                }
                for (int sample = 0; sample < 3; sample++)
                {
                    int component = raster.Bgr ? 2 - sample : sample;
                    float value = ReadSample(raster.Bytes, source + component * componentStride,
                        raster.Type, raster.LittleEndian) * scale;
                    if (channels == 1)
                        destination[output] += Luminance(sample) * value;
                    else
                        destination[output + sample * tile.PlaneSize] = value;
                }
            }
        }
    }

    private float Scale(SampleType type) => normalize ? type switch
    {
        SampleType.UInt8 => 1f / byte.MaxValue,
        SampleType.UInt16 => 1f / ushort.MaxValue,
        SampleType.UInt32 => 1f / uint.MaxValue,
        _ => 1f
    } : 1f;

    private static float Luminance(int component) => component switch { 0 => 0.2126f, 1 => 0.7152f, _ => 0.0722f };

    private enum SampleType { UInt8, UInt16, UInt32, Int8, Int16, Int32, Float32, Float64 }
    private readonly record struct Raster(byte[] Bytes, int Width, int Height, int OffsetX, int OffsetY,
        SampleType Type, int Components, bool Interleaved, bool LittleEndian, bool Bgr);

    private static SampleType ParseSampleType(string name) => name switch
    {
        "uint8" => SampleType.UInt8,
        "uint16" => SampleType.UInt16,
        "uint32" => SampleType.UInt32,
        "int8" => SampleType.Int8,
        "int16" => SampleType.Int16,
        "int32" => SampleType.Int32,
        "float" or "float32" => SampleType.Float32,
        "double" or "float64" => SampleType.Float64,
        _ => throw new NotSupportedException($"The model runner cannot read {name} samples.")
    };

    private static int BytesPerSample(SampleType type) => type switch
    {
        SampleType.UInt8 or SampleType.Int8 => 1,
        SampleType.UInt16 or SampleType.Int16 => 2,
        SampleType.Float64 => 8,
        _ => 4
    };

    private static float ReadSample(byte[] data, int offset, SampleType type, bool littleEndian)
    {
        var bytes = data.AsSpan(offset);
        float value = type switch
        {
            SampleType.UInt8 => data[offset],
            SampleType.Int8 => (sbyte)data[offset],
            SampleType.UInt16 => littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes),
            SampleType.Int16 => littleEndian ? BinaryPrimitives.ReadInt16LittleEndian(bytes) : BinaryPrimitives.ReadInt16BigEndian(bytes),
            SampleType.UInt32 => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes),
            SampleType.Int32 => littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : BinaryPrimitives.ReadInt32BigEndian(bytes),
            SampleType.Float32 => littleEndian ? BinaryPrimitives.ReadSingleLittleEndian(bytes) : BinaryPrimitives.ReadSingleBigEndian(bytes),
            SampleType.Float64 => (float)(littleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(bytes) : BinaryPrimitives.ReadDoubleBigEndian(bytes)),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        return float.IsFinite(value) ? value : throw new InvalidDataException("The selected image region contains non-finite samples.");
    }
}
