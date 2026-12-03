using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AForge;

namespace BioGTK
{
    internal static class AcquisitionMetadataCsv
    {
        private const string Header = "source_dataset,time_point_1based,z_slice_1based,channel_1based,channel_name," +
            "field_row_1based,field_column_1based,acquisition_start_utc,field_start_utc,elapsed_s,exposure_ms,focus_um,stage_x_um,stage_y_um," +
            "requested_exposure_ms,requested_interval_s";


        internal static async Task ExportAsync(BioImage image, string path, CancellationToken token,
            Action<(long Rows, long? Total, bool Publishing)>? reportProgress = null)
        {
            token.ThrowIfCancellationRequested();
            path = Path.GetFullPath(path);
            if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a filename ending in .csv.", nameof(path));
            if (Path.Exists(path))
                throw new IOException("An item already exists at the metadata export path. Choose a new name.");

            string sourcePath = image.SourceFile;
            var reader = image.zarrReader;
            string source = EscapeText(DatasetName(image));
            int timepoints = image.SizeT;
            int slices = image.SizeZ;
            string[] channels = Enumerable.Range(0, image.SizeC).Select(index =>
            {
                string? name = index < image.Channels.Count ? image.Channels[index]?.Name : null;
                return EscapeText(string.IsNullOrWhiteSpace(name) ? $"Channel {index + 1}" : name);
            }).ToArray();
            if (timepoints <= 0 || slices <= 0 || channels.Length == 0)
                throw new InvalidDataException("The selected image has no planes to export.");

            var metadata = await ImagePlaybackTiming.ReadForExportAsync(image, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Open an OME-TIFF or OME-Zarr image with readable acquisition metadata.");
            string start = Timestamp(metadata.AcquisitionStartUtc);
            int? fieldCount = metadata.TiffMosaicFields is { } fields
                ? ReadIndex((string?)fields.Attribute("capturedCount"))
                : metadata.ZarrMosaicFields.ValueKind == JsonValueKind.Object
                    ? ZarrMosaicFieldLog.DeclaredCount(metadata.ZarrMosaicFields) : null;
            long? total = metadata.HasMosaicFieldRecords ? (long?)fieldCount * channels.Length
                : checked((long)timepoints * slices * channels.Length);
            long written = 0;
            reportProgress?.Invoke((0, total, false));

            string staging = Path.Combine(Path.GetDirectoryName(path)!, $".biogtk-metadata-{Guid.NewGuid():N}.tmp");
            bool staged = false;
            try
            {
                await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    staged = true;
                    await using var csv = new StreamWriter(file, new UTF8Encoding(true), 4096, leaveOpen: true) { NewLine = "\r\n" };
                    await csv.WriteLineAsync(Header.AsMemory(), token).ConfigureAwait(false);
                    if (metadata.HasMosaicFieldRecords)
                    {
                        await foreach (var field in ReadFieldsAsync(sourcePath, reader, metadata, channels.Length, fieldCount, token)
                            .ConfigureAwait(false))
                        for (int c = 0; c < channels.Length; c++)
                        {
                            var row = string.Join(',', source, "", "", Index(c), channels[c], Index(field.Row), Index(field.Column),
                                start, Timestamp(field.Start), "", Number(field.Exposures.ElementAtOrDefault(c) * 1000),
                                Number(field.StageZ), Number(field.StageX), Number(field.StageY),
                                Number(field.RequestedExposureMilliseconds is > 0 ? field.RequestedExposureMilliseconds : null), "");
                            await WriteRowAsync(row).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        string requestedExposure = Number(metadata.RequestedExposureMilliseconds);
                        string requestedInterval = Number(metadata.RequestedIntervalSeconds);
                        for (int t = 0; t < timepoints; t++)
                        for (int z = 0; z < slices; z++)
                        for (int c = 0; c < channels.Length; c++)
                        {
                            token.ThrowIfCancellationRequested();
                            var plane = metadata.GetPlaneTiming(new ZCT(z, c, t));
                            var row = string.Join(',', source, Index(t), Index(z), Index(c), channels[c], "", "", start, "",
                                Number(plane.ElapsedSeconds), Number(plane.ExposureSeconds * 1000), Number(plane.StageZMicrometers),
                                Number(plane.StageXMicrometers), Number(plane.StageYMicrometers), requestedExposure, requestedInterval);
                            await WriteRowAsync(row).ConfigureAwait(false);
                        }
                    }

                    async ValueTask WriteRowAsync(string row)
                    {
                        await csv.WriteLineAsync(row.AsMemory(), token).ConfigureAwait(false);
                        written++;
                        if (written > total)
                            total = null;
                        reportProgress?.Invoke((written, total, false));
                    }
                }

                token.ThrowIfCancellationRequested();
                reportProgress?.Invoke((written, written, true));
                token.ThrowIfCancellationRequested();
                File.Move(staging, path);
            }
            finally
            {
                if (staged)
                    File.Delete(staging);
            }
        }

        internal static string DatasetName(BioImage image)
        {
            string path = image.SourceFile ?? image.Filename ?? "";
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile)
                return Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath.TrimEnd('/')));
            return Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        }

        private sealed record CapturedField(int Row, int Column, double? StageX, double? StageY, double? StageZ,
            double?[] Exposures, DateTimeOffset? Start, double? RequestedExposureMilliseconds);

        private static async IAsyncEnumerable<CapturedField> ReadFieldsAsync(string sourcePath, ZarrNET.Core.OmeZarrReader? reader,
            ImagePlaybackTiming metadata, int channels, int? expected, [EnumeratorCancellation] CancellationToken token)
        {
            int read = 0;
            if (metadata.TiffMosaicFields is { } fields)
            {
                XNamespace ns = fields.Name.Namespace;
                foreach (var field in fields.Elements(ns + "Field"))
                {
                    token.ThrowIfCancellationRequested();
                    var exposures = new double?[channels];
                    foreach (var sample in field.Elements(ns + "Exposure"))
                    {
                        if (ReadIndex((string?)sample.Attribute("channel")) is int c && c < exposures.Length)
                            exposures[c] = ReadNumber((string?)sample.Attribute("seconds"));
                    }
                    read++;
                    yield return new CapturedField(
                        RequireIndex(ReadIndex((string?)field.Attribute("row"))), RequireIndex(ReadIndex((string?)field.Attribute("column"))),
                        ReadNumber((string?)field.Attribute("stageXMicrometers")), ReadNumber((string?)field.Attribute("stageYMicrometers")),
                        ReadNumber((string?)field.Attribute("stageZMicrometers")), exposures,
                        ImagePlaybackTiming.ReadAcquisitionTimestamp((string?)field.Attribute("acquisitionStartUtc")),
                        ReadNumber((string?)field.Attribute(ImagePlaybackTiming.RequestedExposureKey)));
                }
            }
            else if (metadata.ZarrMosaicFields is { ValueKind: JsonValueKind.Object } zarr)
            {
                var key = Property(zarr, "path");
                if (key.ValueKind != JsonValueKind.String || key.GetString() != ZarrMosaicFieldLog.PathInStore)
                    throw new InvalidDataException("The OME-Zarr mosaic has an invalid field record path.");

                Uri.TryCreate(sourcePath, UriKind.Absolute, out var uri);
                if (uri != null && !uri.IsFile && !ZarrMosaicFieldLog.IsRemote(uri))
                    throw new IOException("Open a local, HTTP(S), or S3 copy of this OME-Zarr mosaic to export its field records.");

                using var log = ZarrMosaicFieldLog.IsRemote(uri)
                    ? await ZarrMosaicFieldLog.OpenRemoteAsync(reader, uri!, token).ConfigureAwait(false)
                    : new ZarrMosaicFieldLog.OpenedLog(
                        ZarrMosaicFieldLog.OpenLocal(Path.Combine(uri?.LocalPath ?? sourcePath, ZarrMosaicFieldLog.PathInStore)));
                await foreach (var field in ZarrMosaicFieldLog.ReadRecordsAsync(log.Content, token).ConfigureAwait(false))
                {
                    var exposures = Property(field, "exposureSeconds");
                    var start = Property(field, "acquisitionStartUtc");
                    read++;
                    yield return new CapturedField(
                        RequireIndex(ReadIndex(Property(field, "row"))), RequireIndex(ReadIndex(Property(field, "column"))),
                        ReadNumber(Property(field, "stageXMicrometers")), ReadNumber(Property(field, "stageYMicrometers")),
                        ReadNumber(Property(field, "stageZMicrometers")), exposures.ValueKind == JsonValueKind.Array
                            ? exposures.EnumerateArray().Take(channels).Select(ReadNumber).ToArray() : [],
                        start.ValueKind == JsonValueKind.String ? ImagePlaybackTiming.ReadAcquisitionTimestamp(start.GetString()) : null,
                        ReadNumber(Property(field, ImagePlaybackTiming.RequestedExposureKey)));
                }
            }
            else
                throw new InvalidDataException("The mosaic is missing its field records.");

            ZarrMosaicFieldLog.VerifyCount(read, expected);

            static int RequireIndex(int? index) => index ?? throw new InvalidDataException("A mosaic field has an invalid row or column.");
        }
        private static JsonElement Property(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

        private static int? ReadIndex(string? text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index >= 0 ? index : null;

        private static int? ReadIndex(JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int index) && index >= 0 ? index : null;

        private static double? ReadNumber(string? text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) ? value : null;

        private static double? ReadNumber(JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

        private static string Index(int zeroBased) => (zeroBased + 1L).ToString(CultureInfo.InvariantCulture);
        private static string Timestamp(DateTimeOffset? value) => value?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? "";
        private static string Number(double? value) => value is double number && double.IsFinite(number)
            ? number.ToString("R", CultureInfo.InvariantCulture) : "";

        private static string EscapeText(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            var trimmed = value.AsSpan().TrimStart();
            if (!trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@')
                value = "'" + value;
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
    }
}
