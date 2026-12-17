#nullable enable

using AForge;
using Gtk;
using Microsoft.ML.OnnxRuntime;

namespace BioGTK.ML;

internal static class TiledOnnxMenu
{
    private static readonly HashSet<ImageView> active = new(ReferenceEqualityComparer.Instance);

    internal static void AddTo(MenuItem run, Window parent)
    {
        var item = new MenuItem("Run ONNX on Selected Region…");
        item.Activated += (_, _) => Start(parent, ImageView.SelectedImage, null);
        ((Menu)run.Submenu).Append(item);
        item.Show();
    }

    internal static void RunInstalled(string path, BioImage image) => Application.Invoke((_, _) =>
        Start(App.tabsView, image, File.Exists(path) ? path : Path.Combine(AppStorage.DirectoryPath, "Models", path)));

    private static void Start(Window parent, BioImage? image, string? path)
    {
        var view = App.viewer;
        if (image?.isPyramidal != true || image.Type == BioImage.ImageType.well || view == null || !view.Images.Contains(image))
        {
            Message(parent, MessageType.Info, "Open a pyramidal image and select a rectangle on the current plane.");
            return;
        }
        if (!active.Add(view))
        {
            Message(view, MessageType.Info, "Finish the current ONNX run or close its preview first.");
            return;
        }

        bool running = false;
        try
        {
            var coordinate = image.Coordinate;
            var rectangles = image.Annotations.Where(roi => roi?.type == ROI.Type.Rectangle && roi.Selected && roi.coord == coordinate).ToArray();
            if (rectangles.Length != 1)
                throw new ArgumentException("Draw a rectangle and select it with the Move tool. Select one rectangle on the current plane.");
            var bounds = rectangles[0].BoundingBox;
            var schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
            int levelCount = image.PyramidNativeLevelCount > 0
                ? Math.Min(image.PyramidNativeLevelCount, image.Resolutions.Count)
                : image.Resolutions.Count;
            if (image.IsZarrSource)
                levelCount = Math.Min(levelCount, image.levels?.Count ?? 0);
            else if (image.openSlideImage is { } slide)
                levelCount = Math.Min(levelCount, slide.LevelCount);
            var levels = new List<ViewerSpatialCalibration>();
            for (int level = 0; level < levelCount; level++)
                if (level != image.MacroResolution && level != image.LabelResolution &&
                    ViewerSpatialCalibration.ForLevel(image, schema, level, null) is { Width: > 0, Height: > 0 } grid)
                    levels.Add(grid);
            if (levels.Count == 0)
                throw new NotSupportedException("This image has no supported pyramid levels.");
            path ??= ChooseModel(view);
            if (path == null)
                return;
            if (!File.Exists(path))
                throw new FileNotFoundException($"The ONNX model could not be found at {path}.");

            var options = Configure(view, path, levels, image.LevelFromResolution(image.Resolution));
            if (options == null || !HasSource(view, image))
                return;
            var (resolution, settings) = options.Value;
            var region = PyramidOnnxSource.SelectRegion(resolution, bounds);
            var source = new PyramidOnnxSource(image, coordinate, resolution, settings.NormalizeUnsigned);
            App.tools?.FinishAnnotationGesture();
            var history = AnnotationHistory.For(image);
            if (history.IsBusy || DocumentChanges.IsSaving(image))
                throw new InvalidOperationException("Wait for the current image operation to finish, then run ONNX again.");

            var commandLock = history.LockCommand();
            try
            {
                RunWithProgress(view, async (progress, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    using var session = new InferenceSession(path);
                    return await TiledOnnxInference.RunAsync(session, region, resolution.Width, resolution.Height,
                        settings, source.ReadAsync, progress, token).ConfigureAwait(false);
                }, (result, error) =>
                {
                    commandLock.Dispose();
                    Finish(view, image, coordinate, resolution, region, path, result, error);
                });
                running = true;
            }
            catch
            {
                commandLock.Dispose();
                throw;
            }
        }
        catch (Exception error)
        {
            if (HasSource(view, image))
                Message(view, MessageType.Error, error.Message);
        }
        finally
        {
            if (!running)
                active.Remove(view);
        }
    }

    private static void Finish(ImageView view, BioImage image, ZCT coordinate, ViewerSpatialCalibration resolution,
        InferenceRegion region, string path, TiledOnnxResult? result, Exception? error)
    {
        bool previewOpen = false;
        try
        {
            if (!HasSource(view, image))
                return;
            if (error != null)
                Message(view, MessageType.Error, error.Message);
            if (result == null)
                return;
            if (result.ForegroundPixels == 0)
            {
                Message(view, MessageType.Info, "No pixels in the selected region met the output threshold.");
                return;
            }
            if (ReferenceEquals(App.viewer, view) && ReferenceEquals(ImageView.SelectedImage, image) &&
                image.Coordinate != coordinate)
                view.SetCoordinateInternal(coordinate.Z, coordinate.C, coordinate.T);
            var mask = MakeMask(image, coordinate, resolution, region, result.Mask, path);
            ShowPreview(view, image, mask, result, region.Width * region.Height);
            previewOpen = true;
        }
        catch (Exception failure)
        {
            if (HasSource(view, image))
                Message(view, MessageType.Error, failure.Message);
        }
        finally
        {
            if (!previewOpen)
                active.Remove(view);
        }
    }

    private static bool HasSource(ImageView view, BioImage image) =>
        ImageView.GetOpenViewers().Contains(view) && view.Images.Contains(image);

    private static string? ChooseModel(Window parent)
    {
        using var chooser = new FileChooserDialog("Choose ONNX Model", parent, FileChooserAction.Open,
            "Cancel", ResponseType.Cancel, "Open", ResponseType.Accept);
        var filter = new FileFilter { Name = "ONNX models" };
        filter.AddPattern("*.onnx");
        filter.AddPattern("*.ONNX");
        chooser.AddFilter(filter);
        try { return chooser.Run() == (int)ResponseType.Accept ? chooser.Filename : null; }
        finally { chooser.Destroy(); }
    }

    private static (ViewerSpatialCalibration, TiledOnnxSettings)? Configure(Window parent, string path,
        List<ViewerSpatialCalibration> levels, int displayedLevel)
    {
        using var dialog = new Dialog("Tiled ONNX Inference", parent, DialogFlags.Modal | DialogFlags.DestroyWithParent,
            "Cancel", ResponseType.Cancel, "Run", ResponseType.Ok);
        try
        {
            dialog.ContentArea.BorderWidth = 12;
            dialog.ContentArea.Spacing = 8;
            dialog.ContentArea.PackStart(new Label(Path.GetFileName(path)) { Xalign = 0 }, false, false, 0);
            var grid = new Grid { RowSpacing = 6, ColumnSpacing = 12 };
            var levelChoice = new ComboBoxText();
            foreach (var level in levels)
                levelChoice.AppendText($"Level {level.Level}  ({level.Width:N0} × {level.Height:N0} px)");
            levelChoice.Active = levels.Select((level, index) => (level, index))
                .MinBy(item => Math.Abs((long)item.level.Level - displayedLevel)).index;
            var tile = new SpinButton(16, 2048, 1) { Value = 256, TooltipText = "Used for dimensions declared dynamic by the model." };
            var context = new SpinButton(0, 512, 1) { Value = 16, TooltipText = "Extra pixels around each tile. Small model inputs automatically use a smaller margin." };
            var channel = new SpinButton(1, 65536, 1) { Value = 1 };
            var threshold = new SpinButton(-1e9, 1e9, 0.01) { Digits = 4, Value = 0.5 };
            var normalize = new CheckButton("Scale unsigned samples to [0, 1]") { Active = true };
            void AddRow(int row, string label, Widget control)
            {
                grid.Attach(new Label(label) { Xalign = 0 }, 0, row, 1, 1);
                grid.Attach(control, 1, row, 1, 1);
            }
            AddRow(0, "Pyramid level", levelChoice);
            AddRow(1, "Dynamic tile size (px)", tile);
            AddRow(2, "Tile context (px)", context);
            AddRow(3, "Output channel", channel);
            AddRow(4, "Output score threshold", threshold);
            grid.Attach(normalize, 0, 5, 2, 1);
            dialog.ContentArea.PackStart(grid, false, false, 0);
            dialog.ShowAll();
            if (dialog.Run() != (int)ResponseType.Ok)
                return null;
            return (levels[levelChoice.Active], new(tile.ValueAsInt, context.ValueAsInt, normalize.Active,
                channel.ValueAsInt - 1, (float)threshold.Value));
        }
        finally { dialog.Destroy(); }
    }

    private static void RunWithProgress(Window parent,
        Func<Action<int, int>, CancellationToken, Task<TiledOnnxResult>> work,
        Action<TiledOnnxResult?, Exception?> completed)
    {
        var cancellation = new CancellationTokenSource();
        var dialog = new Dialog("Running ONNX Inference", parent, DialogFlags.Modal | DialogFlags.DestroyWithParent,
            "Cancel", ResponseType.Cancel);
        dialog.ContentArea.BorderWidth = 12;
        var bar = new ProgressBar { ShowText = true, Text = "Loading model…", WidthRequest = 320 };
        dialog.ContentArea.Add(bar);
        bool destroyed = false;
        void Cancel()
        {
            cancellation.Cancel();
            if (!destroyed)
            {
                dialog.SetResponseSensitive(ResponseType.Cancel, false);
                bar.Text = "Cancelling…";
            }
        }
        dialog.Response += (_, _) => Cancel();
        dialog.DeleteEvent += (_, args) => { args.RetVal = true; Cancel(); };
        dialog.Destroyed += (_, _) => { destroyed = true; Cancel(); };
        dialog.ShowAll();

        _ = Task.Run(async () =>
        {
            Exception? error = null;
            TiledOnnxResult? result = null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long lastUpdate = -100;
            try
            {
                result = await work((done, total) =>
                {
                    long now = clock.ElapsedMilliseconds;
                    if (done != total && now - lastUpdate < 100)
                        return;
                    lastUpdate = now;
                    Application.Invoke((_, _) =>
                    {
                        if (destroyed || cancellation.IsCancellationRequested)
                            return;
                        bar.Fraction = (double)done / total;
                        bar.Text = $"{done:N0} / {total:N0} tiles";
                    });
                }, cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception failure) { error = failure; }
            Application.Invoke((_, _) =>
            {
                bool cancelled = cancellation.IsCancellationRequested;
                if (!destroyed)
                    dialog.Destroy();
                cancellation.Dispose();
                if (cancelled || error is OperationCanceledException)
                    completed(null, null);
                else
                    completed(result, error);
            });
        });
    }

    private static ROI MakeMask(BioImage image, ZCT coordinate, ViewerSpatialCalibration level,
        InferenceRegion region, byte[] values, string path)
    {
        var root = ViewerSpatialCalibration.ForAnnotationBase(image)
            ?? throw new InvalidOperationException("The image has no base-level annotation grid.");
        var pixels = root.ToPixel(level.ToWorld(new RectangleD(region.X, region.Y, region.Width, region.Height)));
        var physical = image.Resolutions[0];
        static double Positive(double value) => double.IsFinite(value) && value > 0 ? value : 1;
        double sx = Positive(physical.PhysicalSizeX);
        double sy = Positive(physical.PhysicalSizeY);
        var origin = image.Volume.Location;
        var mask = ROI.CreateMask(coordinate, values, region.Width, region.Height,
            new PointD(origin.X + pixels.X * sx, origin.Y + pixels.Y * sy),
            pixels.W * sx / region.Width, pixels.H * sy / region.Height);
        mask.BoundingBox = new RectangleD(mask.X, mask.Y, mask.W, mask.H);
        mask.serie = image.series;
        mask.roiName = mask.Text = Path.GetFileNameWithoutExtension(path);
        mask.fillColor = mask.strokeColor = AForge.Color.FromArgb(50, 210, 115);
        return mask;
    }

    private static void ShowPreview(ImageView view, BioImage image, ROI mask, TiledOnnxResult result, int pixelCount)
    {
        var dialog = new Dialog("ONNX Mask Preview", view, DialogFlags.DestroyWithParent,
            "Discard", ResponseType.Cancel, "Keep Mask", ResponseType.Accept);
        bool kept = false;
        dialog.ContentArea.BorderWidth = 12;
        var plane = mask.coord;
        dialog.ContentArea.Add(new Label($"{result.ForegroundPixels:N0} of {pixelCount:N0} pixels met the threshold in {result.OutputName}.\n" +
            $"Plane Z {plane.Z}, C {plane.C}, T {plane.T}"));
        dialog.Destroyed += (_, _) =>
        {
            view.SetOnnxPreview(image);
            if (!kept)
                mask.Dispose();
            active.Remove(view);
        };
        dialog.Response += (_, args) =>
        {
            if (args.ResponseId == ResponseType.Accept && HasSource(view, image))
            {
                App.tools?.FinishAnnotationGesture();
                if (AnnotationHistory.For(image).IsBusy || DocumentChanges.IsSaving(image))
                {
                    Message(dialog, MessageType.Info, "Wait for the current image operation to finish before keeping the mask.");
                    return;
                }
                using (AnnotationHistory.Begin(image, "keep ONNX mask"))
                {
                    image.Annotations.Add(mask);
                    kept = true;
                }
                view.ShowOnnxMaskAnnotations(plane.C);
            }
            dialog.Destroy();
            if (kept)
            {
                ImageView.RefreshAnnotationHistory(image);
                App.roiManager?.UpdateAnnotationList();
            }
        };
        dialog.DeleteEvent += (_, args) => { args.RetVal = true; dialog.Destroy(); };
        try
        {
            view.SetOnnxPreview(image, mask);
            dialog.ShowAll();
            dialog.Present();
        }
        catch
        {
            dialog.Destroy();
            throw;
        }
    }

    private static void Message(Window parent, MessageType type, string text)
    {
        using var dialog = new MessageDialog(parent, DialogFlags.Modal | DialogFlags.DestroyWithParent,
            type, ButtonsType.Ok, "%s", text);
        try { dialog.Run(); }
        finally { dialog.Destroy(); }
    }
}
