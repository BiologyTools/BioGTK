extern alias BioFormats;

using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AForge;
using RandomAccessInputStream = BioFormats::loci.common.RandomAccessInputStream;
using TiffParser = BioFormats::loci.formats.tiff.TiffParser;
using ZarrNET.Core.Nodes;
using ZarrNET.Core.OmeZarr.Metadata;

namespace BioGTK
{
    internal sealed class ImagePlaybackTiming
    {
        private const string CaptureTimingNamespace = "urn:bioimager:capture-timing:1";
        internal const string RequestedIntervalKey = "requestedIntervalSeconds";
        private const string CaptureExposureNamespace = "urn:bioimager:capture-exposure:1";
        internal const string RequestedExposureKey = "requestedExposureMilliseconds";
        private const string RecoveryNamespace = "urn:bioimager:time-lapse-recovery:1";
        internal const string RecoveryKey = "timeLapseRecovery";
        private const string PlannedTimePointsKey = "plannedTimePoints";
        private const string RecoveredTimePointsKey = "recoveredTimePoints";
        internal const string PlaneElapsedKey = "planeElapsedSeconds";
        internal const string PlaneExposureKey = "planeExposureSeconds";
        internal const string PlaneStageXKey = "planeStageXMicrometers";
        internal const string PlaneStageYKey = "planeStageYMicrometers";
        internal const string PlaneFocusKey = "planeFocusMicrometers";
        internal const string PlaneChannelSuffix = "ByChannel";
        private static readonly XNamespace MosaicFieldNamespace = "urn:bioimager:mosaic-fields:1";
        private static readonly XNamespace PlaneChecksumNamespace = "urn:bioimager:plane-checksums:1";
        private static readonly XNamespace PyramidChecksumNamespace = "urn:bioimager:pyramid-checksums:1";
        private static readonly XNamespace SourceFieldNamespace = "urn:bioimager:source-field:1";
        internal const string SourceFieldKey = "sourceField";
        internal const string FieldProvenanceKey = "fieldProvenance";
        private static readonly Regex LegacyFieldDescription = new(
            @"\AField row ([0-9]+), column ([0-9]+) from (.+)\. Source pixel origin \(([0-9]+), ([0-9]+)\)\.\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private enum TiffMetadataUsage { Playback, AcquisitionCsv, ZarrConversion }

        private readonly int timepoints;
        private readonly Func<ZCT, PlaneTiming> planeTimingAt;

        internal readonly record struct RecoveryCounts(int Planned, int Recovered);

        internal readonly record struct AxisCalibration(string? Unit, double Scale, double? Origin = null);

        internal readonly record struct TiffSpatialCalibration(double? PixelSizeX, double? PixelSizeY, double? PixelSizeZ,
            double? StageX, double? StageY, double? StageZ);

        internal readonly record struct PlaneTiming(double? ElapsedSeconds, double? ExposureSeconds,
            double? StageXMicrometers = null, double? StageYMicrometers = null, double? StageZMicrometers = null);

        internal sealed record MosaicFieldSource(string Dataset, int Row, int Column, int PixelX, int PixelY,
            double? OriginXMicrometers = null, double? OriginYMicrometers = null)
        {
            internal string Describe()
            {
                string origin = (OriginXMicrometers, OriginYMicrometers) switch
                {
                    (double x, double y) => FormattableString.Invariant($"({x:G6}, {y:G6}) µm"),
                    (double x, null) => FormattableString.Invariant($"(X {x:G6} µm, Y {PixelY} px)"),
                    (null, double y) => FormattableString.Invariant($"(X {PixelX} px, Y {y:G6} µm)"),
                    _ => FormattableString.Invariant($"({PixelX}, {PixelY}) px")
                };
                return FormattableString.Invariant($"Mosaic {Dataset} · field {Row + 1}, {Column + 1} · mosaic origin {origin}");
            }

            internal MosaicFieldSource WithCalibration(double? x, double? y) => this with
            {
                OriginXMicrometers = OriginXMicrometers ?? NonNegativeFinite(PixelX * x),
                OriginYMicrometers = OriginYMicrometers ?? NonNegativeFinite(PixelY * y)
            };

            internal string DescribeLegacy() => FormattableString.Invariant(
                $"Field row {Row + 1}, column {Column + 1} from {Dataset}. Source pixel origin ({PixelX}, {PixelY}).");

            internal object ToZarrMetadata() => new
            {
                dataset = Dataset, row = Row, column = Column, pixelX = PixelX, pixelY = PixelY,
                originXMicrometers = OriginXMicrometers, originYMicrometers = OriginYMicrometers
            };
        }

        internal RecoveryCounts? Recovery { get; private init; }
        internal MosaicFieldSource? SourceField { get; private init; }
        internal TiffSpatialCalibration? TiffCalibration { get; private init; }
        internal DateTimeOffset? AcquisitionStartUtc { get; private init; }
        internal double? RequestedExposureMilliseconds { get; private init; }
        internal double? RequestedIntervalSeconds { get; private init; }
        internal double? NominalIntervalSeconds { get; }
        internal JsonElement ZarrMosaicFields { get; private init; }
        internal XElement? TiffMosaicFields { get; private init; }
        internal string? TiffPlaneChecksums { get; private init; }
        internal string? TiffPyramidChecksums { get; private init; }
        internal bool HasMosaicFieldRecords { get; private init; }

        private ImagePlaybackTiming(int timepoints, Func<ZCT, PlaneTiming> planeTimingAt, double? nominalSeconds)
        {
            this.timepoints = timepoints;
            this.planeTimingAt = planeTimingAt;
            NominalIntervalSeconds = nominalSeconds;
        }

        internal static Task<ImagePlaybackTiming?> ReadAsync(BioImage image) => ReadCoreAsync(image, forExport: false, default);

        internal static Task<ImagePlaybackTiming?> ReadForExportAsync(BioImage image, CancellationToken token) =>
            ReadCoreAsync(image, forExport: true, token);

        internal PlaneTiming GetPlaneTiming(ZCT coordinate) => planeTimingAt(coordinate);

        private static async Task<ImagePlaybackTiming?> ReadCoreAsync(BioImage image, bool forExport, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (image.IsZarrSource)
                return ReadZarr(image, forExport);

            string path = image.SourceFile;
            if (!IsTiffPath(path))
                return null;

            int series = image.series;
            int timepoints = image.SizeT;
            var usage = forExport ? TiffMetadataUsage.AcquisitionCsv : TiffMetadataUsage.Playback;
            var timing = await Task.Run(() => ReadTiff(path, series, timepoints, usage, token), token).ConfigureAwait(false);
            if (timing == null && !forExport && timepoints > 1 && PositiveNumber(image.frameInterval) is double interval)
                return new ImagePlaybackTiming(timepoints, _ => default, interval);

            return timing;
        }

        internal static ImagePlaybackTiming? ReadTiffAcquisitionTiming(BioImage image, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string path = image.SourceFile;
            return !image.IsZarrSource && IsTiffPath(path)
                ? ReadTiff(path, image.series, image.SizeT, TiffMetadataUsage.ZarrConversion, token) : null;
        }

        private static bool IsTiffPath(string path)
        {
            return Path.GetExtension(path).ToLowerInvariant() is ".tif" or ".tiff" or ".tf2" or ".tf8" or ".btf";
        }

        internal double? GetIntervalSeconds(ZCT coordinate)
        {
            if (coordinate.T < 0 || coordinate.T >= timepoints - 1)
                return null;

            double? start = planeTimingAt(coordinate).ElapsedSeconds;
            double? end = planeTimingAt(new ZCT(coordinate.Z, coordinate.C, coordinate.T + 1)).ElapsedSeconds;
            double? measured = start >= 0 ? PositiveNumber(end - start) : null;
            return measured ?? NominalIntervalSeconds;
        }

        internal string DescribePlaneTiming(ZCT coordinate)
        {
            if ((uint)coordinate.T >= (uint)timepoints)
                return string.Empty;

            PlaneTiming plane = planeTimingAt(coordinate);
            var values = new List<string>(5);
            if (SourceField is { } source)
                values.Add(source.Describe());
            if (Recovery is { } recovery)
                values.Add($"Recovered {recovery.Recovered:N0} of {recovery.Planned:N0} planned time points");
            if (plane.ElapsedSeconds is double seconds)
                values.Add($"Elapsed {seconds:G6} s");
            double? milliseconds = plane.ExposureSeconds * 1000;
            if (milliseconds is > 0 and < double.PositiveInfinity)
                values.Add($"Exposure {milliseconds:G6} ms");
            if (RequestedExposureMilliseconds is double requestedExposure)
                values.Add($"Requested exposure {requestedExposure:G6} ms");
            if (RequestedIntervalSeconds is double requestedInterval)
                values.Add($"Requested interval {requestedInterval:G6} s");
            return string.Join(" · ", values);
        }

        private static ImagePlaybackTiming? ReadZarr(BioImage image, bool forExport)
        {
            var level = image.levels?.FirstOrDefault();
            if (level == null)
                return null;

            var time = ReadZarrAxis(level, "t");
            double? nominalSeconds = time is { } axis ? PositiveNumber(axis.Scale * SecondsPerUnit(axis.Unit)) : null;

            JsonElement camera = default;
            if (image.zarrReader?.RawAttributes is { ValueKind: JsonValueKind.Object } root &&
                root.TryGetProperty("bioimager", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
                camera = attributes;

            var elapsed = ReadZarrTable(camera, PlaneElapsedKey);
            var exposure = ReadZarrTable(camera, PlaneExposureKey);
            var channelElapsed = ReadZarrTable(camera, PlaneElapsedKey + PlaneChannelSuffix);
            var channelExposure = ReadZarrTable(camera, PlaneExposureKey + PlaneChannelSuffix);
            double? requestedExposure = ReadPositiveZarrNumber(camera, RequestedExposureKey);
            double? requestedInterval = ReadPositiveZarrNumber(camera, RequestedIntervalKey);
            nominalSeconds ??= requestedInterval;
            var sourceField = ReadZarrFieldSource(camera, level);
            var recovery = ReadZarrRecovery(camera, image.SizeT);
            if (!forExport && elapsed.ValueKind != JsonValueKind.Array &&
                exposure.ValueKind != JsonValueKind.Array && channelElapsed.ValueKind != JsonValueKind.Array &&
                channelExposure.ValueKind != JsonValueKind.Array && !nominalSeconds.HasValue &&
                !requestedExposure.HasValue && !requestedInterval.HasValue && sourceField == null && recovery == null)
                return null;

            var stageX = ReadExportTable(PlaneStageXKey);
            var stageY = ReadExportTable(PlaneStageYKey);
            var stageZ = ReadExportTable(PlaneFocusKey);
            var channelStageX = ReadExportTable(PlaneStageXKey + PlaneChannelSuffix);
            var channelStageY = ReadExportTable(PlaneStageYKey + PlaneChannelSuffix);
            var channelStageZ = ReadExportTable(PlaneFocusKey + PlaneChannelSuffix);
            JsonElement fields = forExport && camera.ValueKind == JsonValueKind.Object &&
                camera.TryGetProperty("mosaicFields", out var mosaic) && mosaic.ValueKind == JsonValueKind.Object
                ? mosaic.Clone() : default;
            return new ImagePlaybackTiming(image.SizeT, coordinate => new PlaneTiming(
                ReadZarrValue(channelElapsed, coordinate, perChannel: true) ?? ReadZarrValue(elapsed, coordinate),
                ReadZarrValue(channelExposure, coordinate, perChannel: true) ?? ReadZarrValue(exposure, coordinate),
                ReadZarrValue(channelStageX, coordinate, perChannel: true) ?? ReadZarrValue(stageX, coordinate),
                ReadZarrValue(channelStageY, coordinate, perChannel: true) ?? ReadZarrValue(stageY, coordinate),
                ReadZarrValue(channelStageZ, coordinate, perChannel: true) ?? ReadZarrValue(stageZ, coordinate)), nominalSeconds)
            {
                AcquisitionStartUtc = forExport && camera.ValueKind == JsonValueKind.Object &&
                    camera.TryGetProperty("acquisitionStartUtc", out var start) && start.ValueKind == JsonValueKind.String
                    ? ReadAcquisitionTimestamp(start.GetString()) : null,
                RequestedExposureMilliseconds = requestedExposure,
                RequestedIntervalSeconds = requestedInterval,
                SourceField = sourceField,
                Recovery = recovery,
                HasMosaicFieldRecords = fields.ValueKind == JsonValueKind.Object,
                ZarrMosaicFields = fields
            };

            JsonElement ReadExportTable(string key) => forExport ? ReadZarrTable(camera, key) : default;
        }

        internal static RecoveryCounts? ReadZarrRecovery(JsonElement camera, int timepoints)
        {
            if (camera.ValueKind != JsonValueKind.Object || !camera.TryGetProperty(RecoveryKey, out var counts) ||
                counts.ValueKind != JsonValueKind.Object)
                return null;
            return ValidateRecovery(ReadCount(PlannedTimePointsKey), ReadCount(RecoveredTimePointsKey), timepoints);

            int? ReadCount(string key) => counts.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int count) ? count : null;
        }

        private static RecoveryCounts? ReadTiffRecovery(XElement root, XElement image, int timepoints)
        {
            XNamespace ome = image.Name.Namespace;
            var entries = FindImageAnnotation(root, image, "MapAnnotation", RecoveryNamespace)?.Element(ome + "Value")?.Elements(ome + "M");
            return ValidateRecovery(ReadCount(PlannedTimePointsKey), ReadCount(RecoveredTimePointsKey), timepoints);

            int? ReadCount(string key) => int.TryParse(entries?.FirstOrDefault(item => (string?)item.Attribute("K") == key)?.Value,
                NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) ? count : null;
        }

        private static RecoveryCounts? ValidateRecovery(int? planned, int? recovered, int timepoints) =>
            planned is int target && target >= 2 && recovered is int saved && saved > 0 && saved == timepoints && saved <= target
                ? new RecoveryCounts(target, saved) : null;

        internal static MosaicFieldSource? ReadZarrFieldSource(JsonElement camera, ResolutionLevelNode? level)
        {
            if (camera.ValueKind != JsonValueKind.Object)
                return null;
            MosaicFieldSource? source = null;
            if (camera.TryGetProperty(SourceFieldKey, out var fields) && fields.ValueKind == JsonValueKind.Object)
                source = CreateFieldSource(Text(fields, "dataset"), Index("row"), Index("column"), Index("pixelX"), Index("pixelY"),
                    Offset("originXMicrometers"), Offset("originYMicrometers"));
            source ??= ReadLegacyFieldSource(Text(camera, FieldProvenanceKey));
            return source?.WithCalibration(PixelSize("x"), PixelSize("y"));

            double? PixelSize(string name) => ReadZarrAxis(level, name) is { } axis
                ? PositiveNumber(axis.Scale * MicrometersPerLengthUnit(axis.Unit)) : null;
            int? Index(string key) => fields.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int index) ? index : null;
            double? Offset(string key) => fields.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out double offset) ? offset : null;

            static string? Text(JsonElement parent, string key) => parent.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        private static MosaicFieldSource? ReadTiffFieldSource(XElement root, XElement image)
        {
            XNamespace ome = image.Name.Namespace;
            var entries = FindImageAnnotation(root, image, "MapAnnotation", SourceFieldNamespace)
                ?.Element(ome + "Value")?.Elements(ome + "M");
            return CreateFieldSource(Value("dataset"), ReadSourceIndex(Value("row")), ReadSourceIndex(Value("column")),
                ReadSourceIndex(Value("pixelX")), ReadSourceIndex(Value("pixelY")),
                ReadNumber(Value("originXMicrometers")), ReadNumber(Value("originYMicrometers")))
                ?? ReadLegacyFieldSource((string?)image.Element(ome + "Description"));

            string? Value(string key) => entries?.FirstOrDefault(entry => (string?)entry.Attribute("K") == key)?.Value;
        }

        private static MosaicFieldSource? ReadLegacyFieldSource(string? description)
        {
            if (string.IsNullOrEmpty(description))
                return null;
            var match = LegacyFieldDescription.Match(description);
            return match.Success ? CreateFieldSource(match.Groups[3].Value,
                ReadSourceIndex(match.Groups[1].Value) - 1, ReadSourceIndex(match.Groups[2].Value) - 1,
                ReadSourceIndex(match.Groups[4].Value), ReadSourceIndex(match.Groups[5].Value)) : null;
        }

        private static int? ReadSourceIndex(string? text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ? index : null;

        private static MosaicFieldSource? CreateFieldSource(string? dataset, int? row, int? column, int? pixelX, int? pixelY,
            double? originX = null, double? originY = null)
        {
            if (string.IsNullOrWhiteSpace(dataset) || dataset.IndexOfAny(['/', '\\']) >= 0 || dataset.Any(char.IsControl) ||
                row is not (>= 0 and < int.MaxValue) || column is not (>= 0 and < int.MaxValue) ||
                pixelX is not >= 0 || pixelY is not >= 0)
                return null;
            return new MosaicFieldSource(dataset, row.Value, column.Value, pixelX.Value, pixelY.Value,
                NonNegativeFinite(originX), NonNegativeFinite(originY));
        }

        private static double? NonNegativeFinite(double? value) =>
            value is >= 0 and < double.PositiveInfinity ? value : null;

        private static JsonElement ReadZarrTable(JsonElement camera, string name) =>
            camera.ValueKind == JsonValueKind.Object && camera.TryGetProperty(name, out JsonElement table) &&
            table.ValueKind == JsonValueKind.Array ? table.Clone() : default;

        private static double? ReadPositiveZarrNumber(JsonElement camera, string name) =>
            camera.ValueKind == JsonValueKind.Object && camera.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) ? PositiveNumber(number) : null;

        internal static AxisCalibration? ReadZarrAxis(ResolutionLevelNode? level, string axisName) =>
            level == null ? null : ReadZarrAxis(level.EffectiveAxes, level.Dataset.CoordinateTransformations,
                level.Multiscale.CoordinateTransformations, axisName);

        internal static AxisCalibration? ReadZarrAxis(AxisMetadata[] axes, CoordinateTransformation[]? dataset,
            CoordinateTransformation[]? group, string axisName)
        {
            int axis = Array.FindIndex(axes, entry => entry.Name == axisName);
            if (axis < 0)
                return null;
            double groupScale = ScaleAt(group, axis);
            double scale = ScaleAt(dataset, axis) * groupScale;
            if (PositiveNumber(scale) == null)
                return null;

            double? datasetOffset = TranslationAt(dataset, axis);
            double? groupOffset = TranslationAt(group, axis);
            double? origin = datasetOffset.HasValue || groupOffset.HasValue
                ? (datasetOffset ?? 0) * groupScale + (groupOffset ?? 0) : null;
            return new AxisCalibration(axes[axis].Unit, scale,
                origin is double offset && double.IsFinite(offset) ? offset : null);
        }

        private static double? TranslationAt(CoordinateTransformation[]? transforms, int axis)
        {
            var translation = transforms?.FirstOrDefault(transform => transform.Type == "translation")?.Translation;
            return translation != null && axis < translation.Length && double.IsFinite(translation[axis])
                ? translation[axis] : null;
        }

        private static double ScaleAt(CoordinateTransformation[]? transforms, int axis)
        {
            var transform = transforms?.FirstOrDefault(transform => transform.Type == "scale");
            if (transform == null)
                return 1;
            return transform.Scale is { } scale && axis < scale.Length ? scale[axis] : double.NaN;
        }

        private static double? ReadZarrValue(JsonElement table, ZCT coordinate, bool perChannel = false)
        {
            if (table.ValueKind != JsonValueKind.Array || (uint)coordinate.T >= (uint)table.GetArrayLength())
                return null;

            JsonElement row = table[coordinate.T];
            if (row.ValueKind != JsonValueKind.Array || (uint)coordinate.Z >= (uint)row.GetArrayLength())
                return null;

            JsonElement entry = row[coordinate.Z];
            if (perChannel)
            {
                if (entry.ValueKind != JsonValueKind.Array || (uint)coordinate.C >= (uint)entry.GetArrayLength())
                    return null;
                entry = entry[coordinate.C];
            }
            return entry.ValueKind == JsonValueKind.Number && entry.TryGetDouble(out double seconds) && double.IsFinite(seconds)
                ? seconds : null;
        }

        private static ImagePlaybackTiming? ReadTiff(string path, int series, int timepoints, TiffMetadataUsage usage,
            CancellationToken token)
        {
            try
            {
                var image = ReadTiffImage(path, series, timepoints);
                if (image == null)
                    return null;

                XNamespace ome = image.Name.Namespace;
                var pixels = image.Element(ome + "Pixels")!;
                var (requestedExposure, requestedInterval) = ReadRequestedSettings(image);
                double? nominalSeconds = PositiveNumber(ReadSeconds(pixels, "TimeIncrement")) ?? requestedInterval;
                bool readStage = usage != TiffMetadataUsage.Playback;
                TiffSpatialCalibration? calibration = usage == TiffMetadataUsage.AcquisitionCsv
                    ? null : ReadTiffSpatialCalibration(image, pixels);
                DateTimeOffset? acquisitionStart = readStage
                    ? ReadAcquisitionTimestamp((string?)image.Element(ome + "AcquisitionDate")) : null;
                var planeTimings = new Dictionary<ZCT, PlaneTiming>();
                foreach (var plane in pixels.Elements(ome + "Plane"))
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryReadIndex(plane, "TheZ", out int z) || !TryReadIndex(plane, "TheC", out int c) ||
                        !TryReadIndex(plane, "TheT", out int t) || (uint)t >= (uint)timepoints)
                        continue;

                    double? elapsed = ReadSeconds(plane, "DeltaT");
                    double? exposure = PositiveNumber(ReadSeconds(plane, "ExposureTime"));
                    double? stageX = readStage ? ReadPosition(plane, "PositionX") : null;
                    double? stageY = readStage ? ReadPosition(plane, "PositionY") : null;
                    double? stageZ = readStage ? ReadPosition(plane, "PositionZ") : null;
                    if (elapsed.HasValue || exposure.HasValue || stageX.HasValue || stageY.HasValue || stageZ.HasValue)
                        planeTimings[new ZCT(z, c, t)] = new PlaneTiming(elapsed, exposure, stageX, stageY, stageZ);
                }

                var root = image.Document!.Root!;
                var sourceField = ReadTiffFieldSource(root, image);
                var recovery = ReadTiffRecovery(root, image, timepoints);
                if (sourceField != null)
                {
                    var spatial = calibration ?? ReadTiffSpatialCalibration(image, pixels);
                    sourceField = sourceField.WithCalibration(spatial.PixelSizeX, spatial.PixelSizeY);
                }
                var mosaic = readStage ? FindImageAnnotation(root, image, "XMLAnnotation", MosaicFieldNamespace) : null;
                if (usage != TiffMetadataUsage.AcquisitionCsv && planeTimings.Count == 0 &&
                    !nominalSeconds.HasValue && !requestedExposure.HasValue && !acquisitionStart.HasValue &&
                    mosaic == null && !calibration.HasValue && sourceField == null && recovery == null)
                    return null;

                string? ReadChecksums(XNamespace annotationNamespace, string name) =>
                    usage == TiffMetadataUsage.ZarrConversion
                        ? FindImageAnnotation(root, image, "XMLAnnotation", annotationNamespace)?
                            .Element(ome + "Value")?.Element(annotationNamespace + name)?.Value
                        : null;
                return new ImagePlaybackTiming(timepoints, coordinate => planeTimings.GetValueOrDefault(coordinate), nominalSeconds)
                {
                    TiffCalibration = calibration,
                    AcquisitionStartUtc = acquisitionStart,
                    RequestedExposureMilliseconds = requestedExposure,
                    RequestedIntervalSeconds = requestedInterval,
                    SourceField = sourceField,
                    Recovery = recovery,
                    HasMosaicFieldRecords = mosaic != null,
                    TiffMosaicFields = mosaic?.Element(ome + "Value")?.Element(MosaicFieldNamespace + "MosaicFields"),
                    TiffPlaneChecksums = ReadChecksums(PlaneChecksumNamespace, "PlaneChecksums"),
                    TiffPyramidChecksums = ReadChecksums(PyramidChecksumNamespace, "PyramidChecksums")
                };
            }
            catch (Exception ex) when (usage != TiffMetadataUsage.AcquisitionCsv &&
                (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or java.io.IOException))
            {
                System.Diagnostics.Trace.WriteLine($"Unable to read acquisition metadata for {path}: {ex.Message}");
                return null;
            }
        }

        private static XElement? ReadTiffImage(string path, int series, int timepoints)
        {
            string? description;
            var input = new RandomAccessInputStream(path);
            try { description = new TiffParser(input).getComment(); }
            finally { input.close(); }

            if (string.IsNullOrEmpty(description))
                return null;
            string xml = description.TrimEnd('\0');
            if (!xml.TrimStart().StartsWith("<", StringComparison.Ordinal))
                return null;

            var root = XDocument.Parse(xml).Root;
            if (root?.Name.LocalName != "OME")
                return null;

            XNamespace ome = root.Name.Namespace;
            var image = root.Elements(ome + "Image").ElementAtOrDefault(series);
            var pixels = image?.Element(ome + "Pixels");
            return pixels != null && TryReadIndex(pixels, "SizeT", out int sizeT) && sizeT == timepoints ? image : null;
        }

        private static (double? ExposureMilliseconds, double? IntervalSeconds) ReadRequestedSettings(XElement image)
        {
            var root = image.Document!.Root!;
            return (ReadImageMeasurement(root, image, CaptureExposureNamespace, RequestedExposureKey),
                ReadImageMeasurement(root, image, CaptureTimingNamespace, RequestedIntervalKey));
        }

        private static double? ReadImageMeasurement(XElement root, XElement image, XNamespace annotationNamespace, string key)
        {
            XNamespace ome = root.Name.Namespace;
            var annotation = FindImageAnnotation(root, image, "MapAnnotation", annotationNamespace);
            var value = annotation?.Element(ome + "Value")?.Elements(ome + "M")
                .FirstOrDefault(entry => (string?)entry.Attribute("K") == key);
            return PositiveNumber(ReadNumber(value?.Value));
        }

        private static XElement? FindImageAnnotation(XElement root, XElement image, string type, XNamespace annotationNamespace)
        {
            XNamespace ome = root.Name.Namespace;
            var linked = image.Elements(ome + "AnnotationRef").Select(reference => (string?)reference.Attribute("ID")).ToHashSet();
            return root.Element(ome + "StructuredAnnotations")?.Elements(ome + type)
                .FirstOrDefault(annotation => (string?)annotation.Attribute("Namespace") == annotationNamespace.NamespaceName &&
                    (string?)annotation.Attribute("ID") is { } id && linked.Contains(id));
        }

        internal static DateTimeOffset? ReadAcquisitionTimestamp(string? text)
        {
            string? value = text?.Trim();
            if (string.IsNullOrEmpty(value) || !value.Contains('T'))
                return null;
            bool explicitZone = value.EndsWith('Z') || (value.Length > 6 && value[^6] is '+' or '-' && value[^3] == ':');
            return explicitZone && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal,
                out var timestamp) ? timestamp : null;
        }

        private static TiffSpatialCalibration ReadTiffSpatialCalibration(XElement image, XElement pixels)
        {
            var stage = image.Element(image.Name.Namespace + "StageLabel");
            return new TiffSpatialCalibration(PixelSize("PhysicalSizeX"), PixelSize("PhysicalSizeY"), PixelSize("PhysicalSizeZ"),
                ReadLength(stage, "X"), ReadLength(stage, "Y"), ReadLength(stage, "Z"));

            double? PixelSize(string key) => PositiveNumber(ReadLength(pixels, key, defaultUnit: "µm"));
        }

        private static double? ReadPosition(XElement plane, string field) => ReadLength(plane, field);

        private static double? ReadLength(XElement? element, string field, string? defaultUnit = null)
        {
            double? scale = MicrometersPerLengthUnit((string?)element?.Attribute(field + "Unit") ?? defaultUnit);
            double? position = ReadNumber((string?)element?.Attribute(field)) * scale;
            return position is double value && double.IsFinite(value) ? value : null;
        }

        // OME-XML uses symbols and OME-Zarr uses names. SI symbols are case-sensitive.
        internal static double? MicrometersPerLengthUnit(string? unit) => unit?.Trim() switch
        {
            "yoctometer" or "ym" => 1e-18,
            "zeptometer" or "zm" => 1e-15,
            "attometer" or "am" => 1e-12,
            "femtometer" or "fm" => 1e-9,
            "picometer" or "pm" => 1e-6,
            "angstrom" or "Å" => 1e-4,
            "nanometer" or "nm" => 1e-3,
            "micrometer" or "µm" or "μm" or "um" => 1,
            "millimeter" or "mm" => 1e3,
            "centimeter" or "cm" => 1e4,
            "decimeter" or "dm" => 1e5,
            "meter" or "m" => 1e6,
            "decameter" or "dam" => 1e7,
            "hectometer" or "hm" => 1e8,
            "kilometer" or "km" => 1e9,
            "megameter" or "Mm" => 1e12,
            "gigameter" or "Gm" => 1e15,
            "terameter" or "Tm" => 1e18,
            "petameter" or "Pm" => 1e21,
            "exameter" or "Em" => 1e24,
            "zettameter" or "Zm" => 1e27,
            "yottameter" or "Ym" => 1e30,
            "inch" or "in" => 25_400,
            "line" or "li" => 25_400d / 12,
            "thou" => 25.4,
            "foot" or "ft" => 304_800,
            "yard" or "yd" => 914_400,
            "mile" or "mi" => 1_609_344_000,
            "point" or "pt" => 25_400d / 72,
            "astronomical unit" or "ua" => 1.495978707e17,
            "light year" or "ly" => 9.4607304725808e21,
            "parsec" or "pc" => 3.0856775814913673e22,
            _ => null
        };

        private static bool TryReadIndex(XElement element, string name, out int index) =>
            int.TryParse((string?)element.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out index);

        private static double? ReadSeconds(XElement element, string name)
        {
            double? seconds = ReadNumber((string?)element.Attribute(name)) *
                SecondsPerUnit((string?)element.Attribute(name + "Unit") ?? "s");
            return seconds is double value && double.IsFinite(value) ? value : null;
        }

        private static double? ReadNumber(string? text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) && double.IsFinite(result)
                ? result : null;

        private static double? PositiveNumber(double? value) => value is > 0 and < double.PositiveInfinity ? value : null;

        private static double SecondsPerUnit(string? unit) => unit switch
        {
            "s" or "second" => 1,
            "ms" or "millisecond" => 0.001,
            "µs" or "μs" or "microsecond" => 0.000001,
            "ns" or "nanosecond" => 0.000000001,
            "min" or "minute" => 60,
            "h" or "hour" => 3600,
            "d" or "day" => 86_400,
            _ => double.NaN
        };
    }
}
