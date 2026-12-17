#nullable enable

extern alias BioFormats;

using ImageReader = BioFormats::loci.formats.ImageReader;

namespace BioGTK;

internal static class CziSeries
{
    private sealed record Scene(int SourceIndex, (int Width, int Height)[] Levels);

    internal static bool IsCzi(string file) =>
        string.Equals(Path.GetExtension(file), ".czi", StringComparison.OrdinalIgnoreCase);

    internal static async Task<List<BioImage>> OpenAsync(string file, bool openAllSeries)
    {
        var scenes = ReadScenes(file);
        if (!openAllSeries && scenes.Count > 1 && scenes.All(scene => scene.Levels.Length == 1))
            scenes = [scenes[0]];

        var images = new List<BioImage>();
        try
        {
            foreach (var scene in scenes)
                images.Add(await OpenImageAsync(file, scene.SourceIndex, scene.Levels, 0, 0).ConfigureAwait(false));
            return images;
        }
        catch
        {
            foreach (var image in images)
                image.Dispose();
            throw;
        }
    }

    internal static Task<BioImage> OpenImageAsync(string file, int series)
    {
        var scene = ReadScenes(file).FirstOrDefault(candidate => candidate.SourceIndex == series);
        return OpenImageAsync(file, series, scene?.Levels, 800, 600);
    }

    private static async Task<BioImage> OpenImageAsync(string file, int series,
        (int Width, int Height)[]? levels, int tileWidth, int tileHeight)
    {
        var image = await BioImage.OpenFile(file, series, false, false, false, 0, 0, tileWidth, tileHeight)
            .ConfigureAwait(false) ?? throw new IOException($"Could not open CZI series {series}.");
        try
        {
            if (levels is { Length: > 1 })
                ApplyNativePyramid(image, levels);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static List<Scene> ReadScenes(string file)
    {
        var reader = new ImageReader();
        try
        {
            reader.setFlattenedResolutions(false);
            reader.setId(file.Replace('\\', '/'));
            var scenes = new List<Scene>();
            int count = reader.getSeriesCount();
            for (int series = 0; series < count; series++)
            {
                reader.setSeries(series);
                if (reader.isThumbnailSeries())
                    continue;

                // BioLib opens CZI with flattened resolutions. The core index is
                // the corresponding base image index in that reader.
                int sourceIndex = reader.getCoreIndex();
                var levels = new (int Width, int Height)[reader.getResolutionCount()];
                for (int level = 0; level < levels.Length; level++)
                {
                    reader.setResolution(level);
                    levels[level] = (reader.getSizeX(), reader.getSizeY());
                }
                scenes.Add(new Scene(sourceIndex, levels));
            }
            return scenes;
        }
        finally
        {
            reader.close();
        }
    }

    private static void ApplyNativePyramid(BioImage image, (int Width, int Height)[] levels)
    {
        var root = image.Resolutions[0];
        if (levels[0] != (root.SizeX, root.SizeY))
            throw new InvalidDataException($"The CZI pyramid dimensions differ from image series {image.series}.");
        if (image.PyramidNativeLevelCount == levels.Length &&
            image.Resolutions.Take(levels.Length).Select(level => (level.SizeX, level.SizeY)).SequenceEqual(levels))
            return;

        // Keep the source reader and its series index. BioLib reads each native
        // level as the matching flattened series once its geometry is registered.
        var last = levels[^1];
        var coarserLevels = image.Resolutions.Skip(image.PyramidNativeLevelCount)
            .Where(level => level.SizeX < last.Width && level.SizeY < last.Height).ToArray();
        image.Resolutions.RemoveRange(1, image.Resolutions.Count - 1);
        foreach (var (width, height) in levels.Skip(1))
        {
            image.Resolutions.Add(new Resolution(width, height, root.PixelFormat,
                root.PhysicalSizeX * root.SizeX / width, root.PhysicalSizeY * root.SizeY / height,
                root.PhysicalSizeZ, root.StageSizeX, root.StageSizeY, root.StageSizeZ));
        }
        image.PyramidNativeLevelCount = levels.Length;
        image.Resolutions.AddRange(coarserLevels);
        image.MacroResolution = null;
        image.LabelResolution = null;
        var previous = image.SlideBase;
        image.SlideBase = new SlideBase(image, SlideImage.Open(image));
        previous?.Dispose();
    }
}
