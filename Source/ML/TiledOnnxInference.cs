#nullable enable

using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BioGTK.ML;

internal readonly record struct InferenceRegion(int X, int Y, int Width, int Height)
{
    internal int Right => X + Width;
    internal int Bottom => Y + Height;
}

internal readonly record struct InferenceTile(InferenceRegion Source, int OffsetX, int OffsetY,
    int Width, int Height)
{
    internal int PlaneSize => Width * Height;
    internal int InputOffset(int row, int column) => (row + OffsetY) * Width + column + OffsetX;
}

internal sealed record TiledOnnxSettings(int DynamicTileSize, int Context, bool NormalizeUnsigned,
    int OutputChannel, float Threshold);

internal sealed record TiledOnnxResult(byte[] Mask, int ForegroundPixels, string OutputName);

internal static class TiledOnnxInference
{
    internal static async Task<TiledOnnxResult> RunAsync(InferenceSession session, InferenceRegion region,
        int imageWidth, int imageHeight, TiledOnnxSettings settings,
        Func<InferenceTile, int, float[], CancellationToken, Task> readTile,
        Action<int, int> reportProgress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0 ||
            region.Width > imageWidth - region.X || region.Height > imageHeight - region.Y)
            throw new ArgumentException("The selected rectangle must contain pixels inside the image.");
        // The displayed mask also needs a four-byte-per-pixel preview buffer.
        if ((long)region.Width * region.Height > 16_777_216 || Math.Max(region.Width, region.Height) > 8192)
            throw new ArgumentException("Select a smaller rectangle or a coarser pyramid level. The preview supports up to 16 megapixels and 8,192 pixels per side.");
        if (!float.IsFinite(settings.Threshold) || settings.OutputChannel < 0 || settings.Context < 0)
            throw new ArgumentException("Enter a finite threshold and valid output channel and context.");

        if (session.InputMetadata.Count != 1)
            throw new NotSupportedException("Choose a model with one image input.");
        var (inputName, input) = session.InputMetadata.Single();
        if (!input.IsTensor || input.ElementType != typeof(float) || input.Dimensions.Length != 4 ||
            input.Dimensions[0] > 1 || input.Dimensions[1] is not (1 or 3))
            throw new NotSupportedException("The model needs a float32 NCHW input with batch size 1 and one or three channels.");

        int channels = input.Dimensions[1];
        int height = input.Dimensions[2] > 0 ? input.Dimensions[2] : settings.DynamicTileSize;
        int width = input.Dimensions[3] > 0 ? input.Dimensions[3] : settings.DynamicTileSize;
        if (width <= 0 || height <= 0 || width > 2048 || height > 2048)
            throw new NotSupportedException("Model input tiles must be between 1 and 2,048 pixels per side.");

        string? outputName = session.OutputNames.FirstOrDefault(name =>
            CanUseOutput(session.OutputMetadata[name], width, height, settings.OutputChannel));
        if (outputName == null)
            throw new NotSupportedException("The model needs a spatial float32 output at the input tile size with the requested channel.");

        // Overlap inputs for context, then copy only the central prediction from each tile.
        int marginX = Math.Min(settings.Context, (width - 1) / 4);
        int marginY = Math.Min(settings.Context, (height - 1) / 4);
        int stepX = width - 2 * marginX;
        int stepY = height - 2 * marginY;
        int total = ((region.Width + stepX - 1) / stepX) * ((region.Height + stepY - 1) / stepY);
        int completed = 0;
        int foreground = 0;
        var mask = new byte[region.Width * region.Height];
        var pixels = new float[channels * width * height];
        var tensor = new DenseTensor<float>(pixels, [1, channels, height, width]);
        NamedOnnxValue[] inputs = [NamedOnnxValue.CreateFromTensor(inputName, tensor)];
        using var runOptions = new RunOptions();
        using var registration = token.Register(() => runOptions.Terminate = true);

        reportProgress(0, total);
        for (int row = 0; row < region.Height; row += stepY)
        for (int col = 0; col < region.Width; col += stepX)
        {
            token.ThrowIfCancellationRequested();
            int originX = region.X + col - marginX;
            int originY = region.Y + row - marginY;
            int left = Math.Max(0, originX);
            int top = Math.Max(0, originY);
            int right = (int)Math.Min(imageWidth, (long)originX + width);
            int bottom = (int)Math.Min(imageHeight, (long)originY + height);
            var tile = new InferenceTile(new(left, top, right - left, bottom - top),
                left - originX, top - originY, width, height);
            Array.Clear(pixels);
            await readTile(tile, channels, pixels, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            try
            {
                using var outputs = session.Run(inputs, [outputName], runOptions);
                var scores = outputs.Single().AsTensor<float>();
                var shape = scores.Dimensions;
                if (!IsSpatial(shape, width, height, settings.OutputChannel, allowDynamic: false))
                    throw new InvalidDataException("The model returned an output that does not match the input tile or selected channel.");

                int planeOffset = settings.OutputChannel * width * height;
                int rows = Math.Min(stepY, region.Height - row);
                int columns = Math.Min(stepX, region.Width - col);
                for (int y = 0; y < rows; y++)
                {
                    token.ThrowIfCancellationRequested();
                    int source = planeOffset + (y + marginY) * width + marginX;
                    int destination = (row + y) * region.Width + col;
                    for (int x = 0; x < columns; x++)
                    {
                        float score = scores.GetValue(source + x);
                        if (!float.IsFinite(score))
                            throw new InvalidDataException("The model returned a non-finite score. Check the model and its input scaling.");
                        if (score >= settings.Threshold)
                        {
                            mask[destination + x] = byte.MaxValue;
                            foreground++;
                        }
                    }
                }
            }
            catch (OnnxRuntimeException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            reportProgress(++completed, total);
        }

        token.ThrowIfCancellationRequested();
        return new(mask, foreground, outputName);
    }

    private static bool CanUseOutput(NodeMetadata output, int width, int height, int channel) =>
        output.IsTensor && output.ElementType == typeof(float) &&
        IsSpatial(output.Dimensions, width, height, channel, allowDynamic: true);

    private static bool IsSpatial(ReadOnlySpan<int> shape, int width, int height, int channel, bool allowDynamic)
    {
        if (shape.Length is < 2 or > 4 || !Matches(shape[^1], width) || !Matches(shape[^2], height))
            return false;
        if (shape.Length == 4 && !Matches(shape[0], 1))
            return false;
        int channels = shape.Length == 4 ? shape[1] : 1;
        // A three-dimensional output is interpreted as [1, height, width].
        return (shape.Length != 3 || Matches(shape[0], 1)) &&
            (channel < channels || (allowDynamic && channels <= 0));

        bool Matches(int actual, int expected) => actual == expected || (allowDynamic && actual <= 0);
    }
}
