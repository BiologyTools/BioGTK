using AForge;
using BioLib;
using BruTile;

namespace BioGTK
{
    internal readonly record struct ViewerSpatialCalibration(int Level, int Width, int Height,
        PointD Origin, double GridX, double GridY, double ExtentWidth, double ExtentHeight,
        double? MicronsX, double? MicronsY)
    {
        internal static ViewerSpatialCalibration? ForDisplay(BioImage image, ITileSchema? schema,
            double viewResolution, ImagePlaybackTiming? metadata)
        {
            if (!image.isPyramidal)
                return ForLevel(image, schema, 0, metadata);
            if (schema?.Resolutions == null || schema.Resolutions.Count == 0 ||
                !double.IsFinite(viewResolution) || viewResolution <= 0)
                return null;

            int level = OpenSlideGTK.TileUtil.GetLevel(schema.Resolutions, viewResolution);
            return ForLevel(image, schema, level, metadata);
        }

        internal static ViewerSpatialCalibration? ForLevel(BioImage image, ITileSchema? schema,
            int level, ImagePlaybackTiming? metadata)
        {
            if ((uint)level >= (uint)image.Resolutions.Count || image.Type == BioImage.ImageType.well)
                return null;

            var origin = new PointD(image.Volume.Location.X, image.Volume.Location.Y);
            double gridX = Positive(image.Resolutions[0].PhysicalSizeX) ?? 1;
            double gridY = Positive(image.Resolutions[0].PhysicalSizeY) ?? 1;
            double extentWidth = image.Resolutions[0].SizeX * gridX;
            double extentHeight = image.Resolutions[0].SizeY * gridY;
            if (image.isPyramidal)
            {
                if (schema?.Resolutions == null || !schema.Resolutions.TryGetValue(level, out var tileLevel) ||
                    Positive(tileLevel.UnitsPerPixel) is not double grid)
                    return null;

                // Tile positions use the schema's scalar grid. Measuring an axis uses its
                // physical spacing only after the position has been mapped to a raster pixel.
                origin = new PointD(schema.Extent.MinX, -schema.Extent.MaxY);
                gridX = gridY = grid;
                extentWidth = schema.Extent.Width;
                extentHeight = schema.Extent.Height;
            }

            var resolution = image.Resolutions[level];
            bool measuredX, measuredY;
            if (image.IsZarrSource && image.levels?.Count > 0)
            {
                var native = image.levels[Math.Min(level, image.levels.Count - 1)];
                measuredX = HasMetricAxis("x");
                measuredY = HasMetricAxis("y");

                bool HasMetricAxis(string name) =>
                    ImagePlaybackTiming.ReadZarrAxis(native, name) is { } axis &&
                    ImagePlaybackTiming.MicrometersPerLengthUnit(axis.Unit).HasValue;
            }
            else
            {
                measuredX = metadata?.TiffCalibration?.PixelSizeX.HasValue == true;
                measuredY = metadata?.TiffCalibration?.PixelSizeY.HasValue == true;
            }

            return new ViewerSpatialCalibration(level, resolution.SizeX, resolution.SizeY, origin, gridX, gridY,
                extentWidth, extentHeight,
                measuredX ? Positive(resolution.PhysicalSizeX) : null,
                measuredY ? Positive(resolution.PhysicalSizeY) : null);
        }

        internal static ViewerSpatialCalibration? ForAnnotationBase(BioImage image)
        {
            ITileSchema? schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
            return ForLevel(image, schema, 0, null);
        }

        internal PointD ToPixel(PointD world) => new((world.X - Origin.X) / GridX, (world.Y - Origin.Y) / GridY);
        internal PointD ToWorld(PointD pixel) => new(Origin.X + pixel.X * GridX, Origin.Y + pixel.Y * GridY);

        internal RectangleD ToPixel(RectangleD world) =>
            new((world.X - Origin.X) / GridX, (world.Y - Origin.Y) / GridY, world.W / GridX, world.H / GridY);

        internal RectangleD ToWorld(RectangleD pixel) =>
            new(Origin.X + pixel.X * GridX, Origin.Y + pixel.Y * GridY, pixel.W * GridX, pixel.H * GridY);

        internal static RectangleD MaskDisplayBounds(BioImage? image, ROI mask)
        {
            var bounds = new RectangleD(mask.X, mask.Y, mask.W, mask.H);
            if (image?.isPyramidal != true || ForAnnotationBase(image) is not { } display)
                return bounds;

            var root = image.Resolutions[0];
            double spacingX = Positive(root.PhysicalSizeX) ?? 1;
            double spacingY = Positive(root.PhysicalSizeY) ?? 1;
            var origin = image.Volume.Location;
            var pixels = new RectangleD((bounds.X - origin.X) / spacingX, (bounds.Y - origin.Y) / spacingY,
                bounds.W / spacingX, bounds.H / spacingY);
            return display.ToWorld(pixels);
        }

        internal PointD? CursorPixel(PointD world)
        {
            if (!(world.X >= Origin.X && world.X < Origin.X + ExtentWidth &&
                world.Y >= Origin.Y && world.Y < Origin.Y + ExtentHeight))
                return null;

            var pixel = ToPixel(world);
            return pixel.X < Width && pixel.Y < Height ? pixel : null;
        }

        internal string DescribePosition(PointD pixel) =>
            $"Image X {FormatAxis(pixel.X, MicronsX)}, Y {FormatAxis(pixel.Y, MicronsY)}";

        internal string DescribePixelSize() => (MicronsX, MicronsY) switch
        {
            (double x, double y) => FormattableString.Invariant($"Pixel size X {x:G6}, Y {y:G6} µm/px"),
            (double x, null) => FormattableString.Invariant($"Pixel size X {x:G6} µm/px"),
            (null, double y) => FormattableString.Invariant($"Pixel size Y {y:G6} µm/px"),
            _ => string.Empty
        };

        internal string DescribeLineLength(PointD start, PointD end)
        {
            double x = Math.Abs(end.X - start.X) / GridX;
            double y = Math.Abs(end.Y - start.Y) / GridY;
            if (!double.IsFinite(x) || !double.IsFinite(y))
                return string.Empty;

            bool calibrated = (MicronsX.HasValue || MicronsY.HasValue) &&
                (x == 0 || MicronsX.HasValue) && (y == 0 || MicronsY.HasValue);
            if (!calibrated && x > 0 && y > 0 && MicronsX.HasValue != MicronsY.HasValue)
                return $"Line ΔX {FormatAxis(x, MicronsX)}, ΔY {FormatAxis(y, MicronsY)}";

            double length = calibrated
                ? double.Hypot(x * (MicronsX ?? 0), y * (MicronsY ?? 0))
                : double.Hypot(x, y);
            string unit = calibrated ? "µm" : "px";
            return double.IsFinite(length) ? FormattableString.Invariant($"Line length {length:G6} {unit}") : string.Empty;
        }

        private static string FormatAxis(double pixel, double? micronsPerPixel) =>
            micronsPerPixel is double spacing
                ? FormattableString.Invariant($"{pixel * spacing:G6} µm")
                : FormattableString.Invariant($"{pixel:G6} px");

        private static double? Positive(double value) => value is > 0 and < double.PositiveInfinity ? value : null;
    }
}

