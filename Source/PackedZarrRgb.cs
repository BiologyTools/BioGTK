using System.Buffers.Binary;
using AForge;
using BioLib;
using BruTile;
using ZarrNET.Core.Nodes;

namespace BioGTK;

internal static class PackedZarrRgb
{
    internal const int SamplesPerChannel = 3;

    internal static bool IsPacked(BioImage image) =>
        image?.IsZarrSource == true && image.Type != BioImage.ImageType.well &&
        image.Resolutions.Count > 0 &&
        image.Resolutions[0].PixelFormat is PixelFormat.Format24bppRgb or PixelFormat.Format48bppRgb;

    internal static int GetStoredChannel(int logicalChannel, int sample) =>
        checked(logicalChannel * SamplesPerChannel + sample);

    internal static (int R, int G, int B) GetDisplaySamples(BioImage image) =>
        (Math.Clamp(image.rgbChannels[0], 0, SamplesPerChannel - 1),
         Math.Clamp(image.rgbChannels[1], 0, SamplesPerChannel - 1),
         Math.Clamp(image.rgbChannels[2], 0, SamplesPerChannel - 1));

    internal static async Task<byte[]> ReadSlideTileAsync(
        SlideBase slide, TileInfo tile, ZCT coordinate, (int R, int G, int B)? displaySamples,
        CancellationToken ct)
    {
        BioImage image = slide.Image.BioImage;
        int level = tile.Index.Level;
        var tileResolution = slide.Schema.Resolutions[level];
        int tileWidth = tileResolution.TileWidth;
        int tileHeight = tileResolution.TileHeight;
        int x = checked(tile.Index.Col * tileWidth);
        int y = checked(tile.Index.Row * tileHeight);
        var dimensions = image.Resolutions[level];
        int width = Math.Min(tileWidth, dimensions.SizeX - x);
        int height = Math.Min(tileHeight, dimensions.SizeY - y);
        if (x < 0 || y < 0 || width <= 0 || height <= 0)
            return new byte[checked(tileWidth * tileHeight * 4)];

        return await ReadRegionAsync(image, level, coordinate, displaySamples,
            x, y, width, height, tileWidth, tileHeight, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadRegionAsync(
        BioImage image, int level, ZCT coordinate, (int R, int G, int B)? displaySamples,
        int x, int y, int width, int height, int outputWidth, int outputHeight, CancellationToken ct)
    {
        var samples = displaySamples ?? (0, 1, 2);
        int bytesPerSample = image.Resolutions[level].PixelFormat == PixelFormat.Format48bppRgb ? 2 : 1;
        int min = bytesPerSample == 2 ? image.ZarrDisplayMin : 0;
        int max = bytesPerSample == 2 ? image.ZarrDisplayMax : byte.MaxValue;
        if (max <= min)
        {
            min = 0;
            max = ushort.MaxValue;
        }

        if (image.levels?.Count > level)
        {
            var node = image.levels[level];
            // Each logical camera channel owns a consecutive R, G, B triplet on the stored C axis.
            Task<byte[]> red = ReadStoredSampleAsync(node, coordinate, samples.R, x, y, width, height, ct);
            Task<byte[]> green = ReadStoredSampleAsync(node, coordinate, samples.G, x, y, width, height, ct);
            Task<byte[]> blue = ReadStoredSampleAsync(node, coordinate, samples.B, x, y, width, height, ct);
            byte[][] planes = await Task.WhenAll(red, green, blue).ConfigureAwait(false);
            int expected = checked(width * height * bytesPerSample);
            if (planes.Any(plane => plane?.Length != expected))
                return null;

            byte[] pixels = new byte[checked(outputWidth * outputHeight * 4)];
            for (int row = 0; row < height; row++)
            for (int col = 0; col < width; col++)
            {
                int source = (row * width + col) * bytesPerSample;
                int destination = (row * outputWidth + col) * 4;
                pixels[destination] = MapSample(planes[2], source, bytesPerSample, min, max);
                pixels[destination + 1] = MapSample(planes[1], source, bytesPerSample, min, max);
                pixels[destination + 2] = MapSample(planes[0], source, bytesPerSample, min, max);
                pixels[destination + 3] = byte.MaxValue;
            }
            return pixels;
        }

        // Synthetic levels have no stored sample arrays. BioLib produces packed BGR(A) pixels from the native pyramid.
        using var tile = await image.GetTile(image.GetFrameIndex(coordinate.Z, coordinate.C, coordinate.T),
            level, x, y, width, height, coordinate, true).WaitAsync(ct).ConfigureAwait(false);
        if (tile == null || tile.RGBChannelsCount < SamplesPerChannel || tile.BitsPerPixel != bytesPerSample * 8)
            return null;

        var buffer = new byte[checked(outputWidth * outputHeight * 4)];
        byte[] sourcePixels = tile.Bytes;
        int sourceBytesPerPixel = tile.PixelFormatSize;
        int sourceStride = tile.Width * sourceBytesPerPixel;
        for (int row = 0; row < Math.Min(height, tile.Height); row++)
        for (int col = 0; col < Math.Min(width, tile.Width); col++)
        {
            int source = row * sourceStride + col * sourceBytesPerPixel;
            int destination = (row * outputWidth + col) * 4;
            buffer[destination] = MapSample(sourcePixels, source + (2 - samples.B) * bytesPerSample, bytesPerSample, min, max);
            buffer[destination + 1] = MapSample(sourcePixels, source + (2 - samples.G) * bytesPerSample, bytesPerSample, min, max);
            buffer[destination + 2] = MapSample(sourcePixels, source + (2 - samples.R) * bytesPerSample, bytesPerSample, min, max);
            buffer[destination + 3] = byte.MaxValue;
        }
        return buffer;
    }

    internal static async Task<byte[]> ReadStoredSampleAsync(
        ResolutionLevelNode level, ZCT coordinate, int sample, int x, int y, int width, int height,
        CancellationToken ct = default)
    {
        var result = await level.ReadTileAsync(x, y, width, height,
            z: coordinate.Z, c: GetStoredChannel(coordinate.C, sample), t: coordinate.T, ct: ct).ConfigureAwait(false);
        return result?.Data;
    }

    private static byte MapSample(byte[] data, int offset, int bytesPerSample, int min, int max)
    {
        if (bytesPerSample == 1)
            return data[offset];
        int value = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
        return (byte)(Math.Clamp(value - min, 0, max - min) * byte.MaxValue / (max - min));
    }
}


