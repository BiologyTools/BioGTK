using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;
using Amazon.S3.Model;
using ZarrNET.Core;
using ZarrNET.Core.Zarr.Store;

namespace BioGTK
{
    internal static class ZarrMosaicFieldLog
    {
        internal const string PathInStore = "bioimager/mosaic-fields.jsonl";

        private static readonly HttpClient client = new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        internal static bool IsRemote(Uri? source) => source?.Scheme is "http" or "https" or "s3";

        // Keep deployments pinned to ZarrNET 0.8.2 working until they can use the shared streaming API.
        private static readonly Func<OmeZarrReader, string, CancellationToken, Task<Stream?>>? openReaderObject =
            typeof(OmeZarrReader).GetMethod("OpenReadAsync", [typeof(string), typeof(CancellationToken)])
                ?.CreateDelegate<Func<OmeZarrReader, string, CancellationToken, Task<Stream?>>>();

        internal static async Task<OpenedLog> OpenRemoteAsync(OmeZarrReader? reader, Uri source, CancellationToken token)
        {
            if (reader != null && openReaderObject != null)
            {
                var stream = await openReaderObject(reader, PathInStore, token).ConfigureAwait(false)
                    ?? throw new IOException("The remote OME-Zarr mosaic is missing its field record.");
                return new OpenedLog(stream);
            }

            return source.Scheme == "s3"
                ? await OpenS3Async(source.OriginalString, token).ConfigureAwait(false)
                : await OpenHttpAsync(source, token).ConfigureAwait(false);
        }

        private static async Task<OpenedLog> OpenS3Async(string source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string bucket = S3ZarrStore.ParseBucketName(source);
            string prefix = source[("s3://".Length + bucket.Length)..];
            if (prefix.StartsWith('/'))
                prefix = prefix[1..].TrimEnd('/');
            string key = prefix.Length == 0 ? PathInStore : $"{prefix}/{PathInStore}";

            // Use the same credentials and bucket routing as ZarrNET 0.8.2, whose store reads return byte arrays.
            var config = new AmazonS3Config { ForcePathStyle = true, Timeout = TimeSpan.FromMinutes(5) };
            if (bucket.ToLowerInvariant() is "idr" or "bia" or "ukbb")
            {
                config.ServiceURL = "https://uk1s3.embassy.ebi.ac.uk";
                config.AuthenticationRegion = "us-east-1";
            }
            else
                config.RegionEndpoint = await ResolveBucketRegionAsync(bucket, token).ConfigureAwait(false);

            var s3 = new AmazonS3Client(ResolveCredentials(), config);
            try
            {
                var response = await s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }, token)
                    .ConfigureAwait(false);
                return new OpenedLog(response.ResponseStream, response, s3);
            }
            catch (AmazonS3Exception ex)
            {
                s3.Dispose();
                if (ex.StatusCode == HttpStatusCode.NotFound || ex.ErrorCode is "NoSuchKey" or "NotFound" or "NoSuchBucket")
                    throw new IOException("The S3 mosaic is missing its field record.", ex);
                throw new IOException("The S3 mosaic field record could not be read.", ex);
            }
            catch
            {
                s3.Dispose();
                throw;
            }
        }

        private static AWSCredentials ResolveCredentials()
        {
            string? access = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
            string? secret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
            if (!string.IsNullOrWhiteSpace(access) && !string.IsNullOrWhiteSpace(secret))
            {
                string? session = Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN");
                return string.IsNullOrWhiteSpace(session)
                    ? new BasicAWSCredentials(access, secret)
                    : new SessionAWSCredentials(access, secret, session);
            }

            try
            {
                if (new CredentialProfileStoreChain().TryGetAWSCredentials("default", out var credentials))
                    return credentials;
            }
            catch (AmazonClientException)
            {
            }
            return new AnonymousAWSCredentials();
        }

        private static async Task<RegionEndpoint> ResolveBucketRegionAsync(string bucket, CancellationToken token)
        {
            string? configured = Environment.GetEnvironmentVariable("AWS_REGION")
                ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION");
            if (!string.IsNullOrWhiteSpace(configured))
                return RegionEndpoint.GetBySystemName(configured);

            try
            {
                if (FallbackRegionFactory.GetRegionEndpoint() is { } region)
                    return region;
            }
            catch (AmazonClientException)
            {
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, $"https://{bucket}.s3.amazonaws.com");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.Headers.TryGetValues("x-amz-bucket-region", out var regions) &&
                    regions.FirstOrDefault() is { Length: > 0 } detected)
                    return RegionEndpoint.GetBySystemName(detected);
            }
            catch (HttpRequestException)
            {
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }

            return RegionEndpoint.USEast1;
        }

        internal sealed class OpenedLog(Stream content, IDisposable? response = null, IDisposable? owner = null) : IDisposable
        {
            internal Stream Content { get; } = content;

            public void Dispose()
            {
                try
                {
                    (response ?? Content).Dispose();
                }
                finally
                {
                    owner?.Dispose();
                }
            }
        }

        private static async Task<OpenedLog> OpenHttpAsync(Uri source, CancellationToken token)
        {
            var url = new UriBuilder(source)
            {
                Path = source.AbsolutePath.TrimEnd('/') + "/" + PathInStore,
                Fragment = ""
            }.Uri;
            try
            {
                return new OpenedLog(await client.GetStreamAsync(url, token).ConfigureAwait(false));
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status)
            {
                throw new IOException(status == HttpStatusCode.NotFound
                    ? "The remote OME-Zarr mosaic is missing its field record."
                    : $"The server could not provide the OME-Zarr mosaic field record (HTTP {(int)status}).", ex);
            }
        }

        internal static FileStream OpenLocal(string filename)
        {
            if (!File.Exists(filename))
                throw new FileNotFoundException("The saved mosaic is missing its field record.", filename);
            if (IsLink(Path.GetDirectoryName(filename)!) || IsLink(filename))
                throw new IOException("The mosaic field record uses a symbolic link.");
            return new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        internal static async IAsyncEnumerable<JsonElement> ReadRecordsAsync(Stream log,
            [EnumeratorCancellation] CancellationToken token)
        {
            using var input = new StreamReader(log, leaveOpen: true);
            while (await input.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("A mosaic field record must be a JSON object.");
                yield return document.RootElement;
            }
        }

        internal static void WriteTiffFields(XElement fields, Dictionary<string, object> camera, int width, int height,
            int channels, string outputRoot, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            XNamespace ns = fields.Name.Namespace;
            int? captured = OptionalCount(fields, "capturedCount");
            int? planned = OptionalCount(fields, "plannedCount");
            string? planText = (string?)fields.Element(ns + "Plan");
            JsonElement plan = default;
            if (!string.IsNullOrWhiteSpace(planText))
            {
                using var document = JsonDocument.Parse(planText);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The OME-TIFF mosaic acquisition plan is invalid.");
                plan = document.RootElement.Clone();
            }

            string path = Path.Combine(outputRoot, PathInStore);
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            if (IsLink(directory) || (File.Exists(path) && IsLink(path)))
                throw new IOException("The mosaic field record uses a symbolic link.");

            string staging = Path.Combine(directory, $".mosaic-fields-{Guid.NewGuid():N}.tmp");
            var seen = new HashSet<(int Row, int Column)>();
            try
            {
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var log = new StreamWriter(file) { NewLine = "\n" })
                {
                    foreach (var field in fields.Elements(ns + "Field"))
                    {
                        token.ThrowIfCancellationRequested();
                        int row = RequiredIndex(field, "row");
                        int column = RequiredIndex(field, "column");
                        int pixelX = RequiredIndex(field, "pixelX");
                        int pixelY = RequiredIndex(field, "pixelY");
                        int pixelWidth = RequiredIndex(field, "pixelWidth");
                        int pixelHeight = RequiredIndex(field, "pixelHeight");
                        if (pixelWidth == 0 || pixelHeight == 0 || pixelX > width - pixelWidth || pixelY > height - pixelHeight)
                            throw new InvalidDataException("An OME-TIFF mosaic field is outside the saved image.");
                        if (!seen.Add((row, column)))
                            throw new InvalidDataException("The OME-TIFF mosaic contains duplicate field coordinates.");

                        var exposureSeconds = new double?[channels];
                        foreach (var sample in field.Elements(ns + "Exposure"))
                        {
                            int channel = RequiredIndex(sample, "channel");
                            if (channel >= channels)
                                throw new InvalidDataException("An OME-TIFF mosaic exposure refers to a missing channel.");
                            exposureSeconds[channel] = ReadNumber(sample, "seconds");
                        }

                        log.WriteLine(JsonSerializer.Serialize(new
                        {
                            row, column, pixelX, pixelY, pixelWidth, pixelHeight,
                            stageXMicrometers = ReadNumber(field, "stageXMicrometers"),
                            stageYMicrometers = ReadNumber(field, "stageYMicrometers"),
                            stageZMicrometers = ReadNumber(field, "stageZMicrometers"),
                            exposureSeconds,
                            pixelSha256 = (string?)field.Attribute("pixelSha256"),
                            acquisitionStartUtc = ImagePlaybackTiming.ReadAcquisitionTimestamp((string?)field.Attribute("acquisitionStartUtc")),
                            requestedExposureMilliseconds = ReadNumber(field, ImagePlaybackTiming.RequestedExposureKey)
                        }));
                    }
                }
                VerifyCount(seen.Count, captured);
                if (planned.HasValue && planned.Value < seen.Count)
                    throw new InvalidDataException("The OME-TIFF mosaic has more fields than the saved scan plan.");
                token.ThrowIfCancellationRequested();
                File.Move(staging, path, overwrite: true);
            }
            finally
            {
                File.Delete(staging);
            }

            camera["mosaicFields"] = new { path = PathInStore, count = seen.Count, plannedCount = planned };
            if (plan.ValueKind == JsonValueKind.Object)
                camera["mosaicPlan"] = plan;

            static int? OptionalCount(XElement item, string key) =>
                item.Attribute(key) != null ? RequiredIndex(item, key) : null;

            static int RequiredIndex(XElement item, string key) =>
                int.TryParse((string?)item.Attribute(key), NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index >= 0
                    ? index : throw new InvalidDataException($"The OME-TIFF mosaic has an invalid {key}.");

            static double? ReadNumber(XElement item, string key) =>
                double.TryParse((string?)item.Attribute(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    && double.IsFinite(value) ? value : null;
        }

        internal static int? DeclaredCount(JsonElement fields) =>
            fields.TryGetProperty("count", out JsonElement count) && count.ValueKind == JsonValueKind.Number &&
            count.TryGetInt32(out int parsed) && parsed >= 0 ? parsed : null;

        internal static void VerifyCount(int actual, int? expected)
        {
            if (actual == 0 || (expected.HasValue && expected.Value != actual))
                throw new InvalidDataException("The mosaic field records do not match the saved field count.");
        }

        internal static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
