using AForge;
using BioGTK;
using BioLib;

var tests = new (string Name, Action Run)[]
{
    ("draw, undo and repeatable redo", Checks.Drawing),
    ("bulk deletion keeps identity and order", Checks.Deletion),
    ("drag grouping and independent point snapshots", Checks.Drag),
    ("selection preserves redo", Checks.Selection),
    ("new branch discards redo", Checks.Branch),
    ("independent image histories", Checks.Isolation),
    ("mask position and retained pixels", Checks.Masks),
    ("segmentation replacement", Checks.Segmentation),
    ("pixel and channel snapshots", Checks.Pixels),
    ("failed command rollback", Checks.Failure),
    ("mixed annotation and command history", Checks.Mixed),
    ("result image history and resource release", Checks.Result),
    ("external changes are not overwritten", Checks.External),
    ("history capacity and snapshot cleanup", Checks.Capacity),
    ("geometry and pixel format restoration", Checks.Geometry),
    ("keyboard shortcuts", Checks.Shortcuts),
    ("saved points and branching", Checks.SavedPoints),
    ("annotation-only saves preserve dirty pixels", Checks.PartialSave),
    ("saving an older revision preserves newer edits", Checks.ConcurrentSave),
    ("lossless annotation archive round trip", Checks.Archive),
    ("invalid archives do not replace annotations", Checks.InvalidArchive),
    ("workspace manifest, lease and path isolation", Checks.WorkspaceFiles),
    ("atomic failure keeps the last checkpoint", Checks.AtomicWrites),
    ("multi-document cancel and save failure", Checks.CloseCancel),
    ("image close discards without asking when confirmation is disabled", Checks.CloseWithoutConfirmation),
    ("temporary dataset copies and checkpoint pruning", Checks.DatasetCopy),
    ("postponed recovery remains available", Checks.PendingSession),
    ("source file and Zarr metadata changes are detected", Checks.SourceChanges),
    ("channel mapping and frame restoration", Checks.ViewSettings),
    ("floating masks retain padding and confidence values", Checks.FloatArchive),
};
foreach (var test in tests) { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
Console.WriteLine($"{tests.Length} checks passed.");

static class Checks
{
    static void Check(bool value) { if (!value) throw new Exception("Assertion failed"); }
    static BioImage Image()
    {
        var image = new BioImage($"history-{Guid.NewGuid():N}.tif"); image.UpdateCoords(1, 1, 1); return image;
    }
    static ROI Point(double x = 1) => new() { type = ROI.Type.Point, Points = [new PointD(x, 2)] };
    static void Add(BioImage image, ROI roi)
    {
        using var edit = AnnotationHistory.Begin(image, "draw"); image.Annotations.Add(roi);
    }
    static BioImage PixelImage()
    {
        var image = Image(); image.UpdateCoords(2, 1, 1);
        image.Channels.Add(new Channel(0, 8, 1));
        image.Resolutions.Add(new Resolution(2, 2, PixelFormat.Format8bppIndexed, 1, 1, 1, 0, 0, 0));
        for (int z = 0; z < 2; z++) image.Buffers.Add(new AForge.Bitmap(2, 2, PixelFormat.Format8bppIndexed,
            new byte[] { (byte)(z + 1), 2, 3, 4 }, new ZCT(z, 0, 0), "test"));
        return image;
    }
    public static void Drawing()
    {
        var image = Image(); var roi = Point(); Add(image, roi); var history = AnnotationHistory.For(image);
        for (int i = 0; i < 3; i++)
        {
            Check(history.Undo() && image.Annotations.Count == 0);
            Check(history.Redo() && ReferenceEquals(image.Annotations.Single(), roi));
        }
    }
    public static void Deletion()
    {
        var image = Image(); var rois = new[] { Point(1), Point(2), Point(3) }; image.Annotations.AddRange(rois);
        using (AnnotationHistory.Begin(image, "delete")) image.Annotations.RemoveAll(r => r != rois[1]);
        var history = AnnotationHistory.For(image);
        Check(history.Undo() && image.Annotations.SequenceEqual(rois));
        Check(history.Redo() && image.Annotations.SequenceEqual([rois[1]]));
    }
    public static void Drag()
    {
        var image = Image(); var roi = Point(); image.Annotations.Add(roi);
        using (AnnotationHistory.Begin(image, "drag"))
        {
            for (int i = 2; i < 30; i++) using (AnnotationHistory.Begin(image, "nested")) roi.Points[0] = new PointD(i, 3);
            roi.Text = "changed"; roi.properties = "class=cell"; roi.coord = new ZCT(4, 5, 6);
        }
        var history = AnnotationHistory.For(image);
        Check(history.Undo() && roi.Points[0].X == 1 && roi.Text == "" && roi.coord.Z == 0 && !history.CanUndo);
        Check(history.Redo() && roi.Points[0].X == 29 && roi.properties == "class=cell" && roi.coord.C == 5);
    }
    public static void Selection()
    {
        var image = Image(); var roi = Point(); image.Annotations.Add(roi); Add(image, Point(5));
        var history = AnnotationHistory.For(image); history.Undo();
        using (AnnotationHistory.Begin(image, "select")) { roi.Selected = true; roi.selectedPoints.Add(0); }
        Check(!history.CanUndo && history.CanRedo && history.Redo());
    }
    public static void Branch()
    {
        var image = Image(); Add(image, Point()); var history = AnnotationHistory.For(image);
        history.Undo(); Add(image, Point(8)); Check(!history.CanRedo && image.Annotations.Single().Points[0].X == 8);
    }
    public static void Isolation()
    {
        var a = Image(); var b = Image(); Add(a, Point()); Add(b, Point());
        Check(AnnotationHistory.For(a).Undo() && b.Annotations.Count == 1);
        Check(!ReferenceEquals(AnnotationHistory.For(a), AnnotationHistory.For(b)));
    }
    public static void Masks()
    {
        var image = Image();
        var roi = ROI.CreateMask(new ZCT(), new byte[] { 255, 0, 0, 255 }, 2, 2, new PointD(0, 0), 1, 1);
        image.Annotations.Add(roi); var bytes = roi.roiMask.GetBytes(); var x = roi.roiMask.X;
        using (AnnotationHistory.Begin(image, "move mask")) roi.roiMask.X += 17;
        var history = AnnotationHistory.For(image);
        Check(history.Undo() && roi.roiMask.X == x && roi.roiMask.GetBytes().SequenceEqual(bytes));
        Check(history.Redo() && roi.roiMask.X == x + 17);
        using (AnnotationHistory.Begin(image, "clear mask")) image.Annotations.Clear();
        Check(history.Undo() && image.Annotations.Single().roiMask.GetBytes().SequenceEqual(bytes));
        var copy = AnnotationHistory.CopyAnnotation(roi); copy.roiMask.X++; Check(copy.roiMask.X != roi.roiMask.X);
    }
    public static void Segmentation()
    {
        var image = Image(); var prompt = Point(); var mask = Point(9); image.Annotations.Add(prompt);
        using (AnnotationHistory.Begin(image, "segment")) image.Annotations[0] = mask;
        var history = AnnotationHistory.For(image);
        Check(history.Undo() && image.Annotations.Single() == prompt);
        Check(history.Redo() && image.Annotations.Single() == mask);
    }
    public static void Pixels()
    {
        var image = PixelImage();
        using (var command = new ImageCommandHistory(image, "process"))
        {
            image.Buffers[0].Bytes[0] = 100; image.Buffers[1].Bytes[0] = 200;
            image.Channels[0].Name = "processed"; image.Channels[0].range[0] = new IntRange(50, 150); command.Complete();
        }
        var history = AnnotationHistory.For(image);
        Check(history.Undo() && image.Buffers[0].Bytes[0] == 1 && image.Buffers[1].Bytes[0] == 2);
        Check(image.Channels[0].Name != "processed" && image.Channels[0].range[0].Min == 0);
        Check(history.Redo() && image.Buffers[1].Bytes[0] == 200 && image.Channels[0].Name == "processed");
        image.Buffers[0].Bytes[0] = 33;
        Check(history.Undo() && image.Buffers[0].Bytes[0] == 1 && history.Redo() && image.Buffers[0].Bytes[0] == 100);
        history.Clear();
    }
    public static void Failure()
    {
        var image = PixelImage(); using (var command = new ImageCommandHistory(image, "failed")) image.Buffers[0].Bytes[0] = 99;
        Check(image.Buffers[0].Bytes[0] == 1 && !AnnotationHistory.For(image).CanUndo && !DocumentChanges.IsDirty(image));
    }
    public static void Mixed()
    {
        var image = PixelImage(); Add(image, Point());
        using (var command = new ImageCommandHistory(image, "invert")) { image.Buffers[0].Bytes[0] = 254; command.Complete(); }
        Add(image, Point(7)); var history = AnnotationHistory.For(image);
        Check(history.Undo() && image.Annotations.Count == 1 && image.Buffers[0].Bytes[0] == 254);
        Check(history.Undo() && image.Buffers[0].Bytes[0] == 1);
        Check(history.Undo() && image.Annotations.Count == 0 && !DocumentChanges.IsDirty(image));
        Check(history.Redo() && history.Redo() && history.Redo());
        Check(image.Annotations.Count == 2 && image.Buffers[0].Bytes[0] == 254); history.Clear();
    }
    public static void Result()
    {
        var source = Image(); var result = Image(); Add(source, Point()); var edit = new ResultEdit(result);
        AnnotationHistory.RecordCommand(source, result, edit);
        Check(ReferenceEquals(AnnotationHistory.For(source), AnnotationHistory.For(result)) && DocumentChanges.PixelsDirty(result));
        Add(result, Point(8)); var history = AnnotationHistory.For(result);
        Check(history.Undo() && result.Annotations.Count == 0);
        Check(history.Undo() && !edit.Attached && !DocumentChanges.IsDirty(result));
        Check(history.Undo() && source.Annotations.Count == 0);
        Check(history.Redo() && history.Redo() && edit.Attached && history.Redo());
        Check(history.Undo() && history.Undo()); Add(source, Point(12)); Check(edit.Disposed && !history.CanRedo);
    }
    public static void External()
    {
        var image = Image(); Add(image, Point()); image.Annotations.Add(Point(9));
        Check(!AnnotationHistory.For(image).Undo() && image.Annotations.Count == 2);
    }
    public static void Capacity()
    {
        var image = Image(); for (int i = 0; i < 55; i++) Add(image, Point(i));
        var history = AnnotationHistory.For(image); int count = 0; while (history.Undo()) count++;
        Check(count == 50 && image.Annotations.Count == 5);
        var existing = Directory.GetFiles(Path.GetTempPath(), "BioGTK-undo-*.bin").ToHashSet(); var pixels = PixelImage();
        using (var command = new ImageCommandHistory(pixels, "cleanup")) { pixels.Buffers[0].Bytes[0]++; command.Complete(); }
        AnnotationHistory.For(pixels).Clear(); Check(Directory.GetFiles(Path.GetTempPath(), "BioGTK-undo-*.bin").All(existing.Contains));
    }
    public static void Geometry()
    {
        var image = PixelImage();
        using (var command = new ImageCommandHistory(image, "convert and resize"))
        {
            image.Buffers = [new AForge.Bitmap(4, 3, PixelFormat.Format16bppGrayScale, new byte[24], new ZCT(), "converted")];
            image.UpdateCoords(1, 1, 1); image.Channels[0].BitsPerPixel = 16;
            image.Resolutions[0] = new Resolution(4, 3, PixelFormat.Format16bppGrayScale, 0.5, 0.5, 1, 0, 0, 0); command.Complete();
        }
        var history = AnnotationHistory.For(image);
        Check(history.Undo() && image.SizeX == 2 && image.SizeY == 2 && image.SizeZ == 2 && image.Channels[0].BitsPerPixel == 8);
        Check(history.Redo() && image.SizeX == 4 && image.SizeY == 3 && image.SizeZ == 1 && image.PhysicalSizeX == 0.5); history.Clear();
    }
    public static void Shortcuts()
    {
        Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.z, Gdk.ModifierType.ControlMask, false, out bool redo) && !redo);
        Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.Z, Gdk.ModifierType.ControlMask | Gdk.ModifierType.ShiftMask, false, out redo) && redo);
        Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.y, Gdk.ModifierType.ControlMask, false, out redo) && redo);
        Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.z, Gdk.ModifierType.MetaMask, true, out redo) && !redo);
        Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.Z, Gdk.ModifierType.SuperMask | Gdk.ModifierType.ShiftMask, true, out redo) && redo);
        Check(!AnnotationHistoryUi.TryGetAction(Gdk.Key.z, 0, false, out _));
        Check(!AnnotationHistoryUi.TryGetAction(Gdk.Key.z, Gdk.ModifierType.ControlMask | Gdk.ModifierType.Mod1Mask, false, out _));
    }
    public static void SavedPoints()
    {
        var image = Image(); var history = AnnotationHistory.For(image); Add(image, Point());
        DocumentChanges.MarkSaved(image, DocumentChanges.Current(image)); Check(!DocumentChanges.IsDirty(image));
        Add(image, Point(5)); Check(DocumentChanges.IsDirty(image)); Check(history.Undo() && !DocumentChanges.IsDirty(image));
        Check(history.Redo() && DocumentChanges.IsDirty(image)); history.Undo(); history.Undo(); Check(DocumentChanges.IsDirty(image));
        Add(image, Point(9)); Check(DocumentChanges.IsDirty(image)); history.Clear(); Check(DocumentChanges.IsDirty(image));
    }
    public static void PartialSave()
    {
        var image = PixelImage();
        using (var command = new ImageCommandHistory(image, "pixels")) { image.Buffers[0].Bytes[0]++; command.Complete(); }
        Add(image, Point()); DocumentChanges.MarkSaved(image, DocumentChanges.Current(image), DocumentChange.Annotations);
        Check(DocumentChanges.PixelsDirty(image) && !DocumentChanges.AnnotationsDirty(image)); AnnotationHistory.For(image).Clear();
    }
    public static void ConcurrentSave()
    {
        var image = Image(); Add(image, Point()); var written = DocumentChanges.Current(image);
        Add(image, Point(3)); DocumentChanges.MarkSaved(image, written); Check(DocumentChanges.IsDirty(image));
        Check(AnnotationHistory.For(image).Undo() && !DocumentChanges.IsDirty(image));
        using (DocumentChanges.LockSaving([image])) Check(!AnnotationHistory.For(image).CanUndo);
        Check(AnnotationHistory.For(image).CanUndo);
    }
    public static void Archive()
    {
        var image = PixelImage();
        var roi = new ROI { type = ROI.Type.Polygon, Points = [new PointD(0.25, 2), new PointD(3, 5), new PointD(8, 2)],
            closed = true, Text = "cell α", id = "id", properties = "class=cell", Selected = true, fontSize = 17,
            strokeWidth = 2.5, strokeColor = new AForge.Color { A = 99, R = 10, G = 20, B = 30 } };
        var mask = ROI.CreateMask(new ZCT(1, 0, 0), new byte[] { 0, 255, 0, 0 }, 2, 2, new PointD(0, 0), 0.5, 0.25, preserveDimensions: true);
        mask.roiMask.min = 0.2f; mask.roiMask.X = 11; mask.roiMask.Y = 13; image.Annotations.AddRange([roi, mask]);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bgannotations");
        try
        {
            AnnotationArchive.Write(path, AnnotationArchive.Capture(image, image.SourceFile));
            var restored = PixelImage(); AnnotationArchive.Read(path).Apply(restored);
            var copy = restored.Annotations[0]; var copiedMask = restored.Annotations[1].roiMask;
            Check(copy.Text == roi.Text && copy.Points.SequenceEqual(roi.Points) && copy.strokeColor.A == 99 && copy.strokeWidth == 2.5);
            Check(copiedMask.Width == 2 && copiedMask.Height == 2 && copiedMask.X == 11 && copiedMask.Y == 13 && copiedMask.min == 0.2f);
            Check(copiedMask.GetValue(0, 0) == 0 && copiedMask.GetValue(1, 0) == 255 && copiedMask.GetValue(1, 1) == 0);
            Check(copiedMask.PhysicalSizeX == 0.5 && copiedMask.PhysicalSizeY == 0.25);
        }
        finally { File.Delete(path); }
    }
    public static void InvalidArchive()
    {
        var image = PixelImage(); var original = Point(); image.Annotations.Add(original);
        var archive = AnnotationArchive.Capture(image, image.SourceFile);
        try { (archive with { Source = archive.Source with { Width = 99 } }).Apply(image); throw new Exception("Expected failure"); } catch (InvalidDataException) { }
        Check(image.Annotations.Single() == original);
        try { (archive with { Version = 99 }).Apply(image); throw new Exception("Expected failure"); } catch (InvalidDataException) { }
        Check(image.Annotations.Single() == original);
    }
    public static void WorkspaceFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "BioGTK-workspace-test-" + Guid.NewGuid()); string manifest;
        try
        {
            using (var store = new WorkspaceStore(root))
            {
                var image = PixelImage();
                var view = new WorkspaceView(1, 2, 3, 4, 5, 2, 2, 6, 7, 0.5, 1, true, true, false, true,
                    [2, 1, 0], [new WorkspaceChannel([12], [200])]);
                var record = new WorkspaceImage("id", AnnotationArchive.Source.Capture(image, image.SourceFile), null, null, true, false, view);
                store.Write(new WorkspaceSession(1, DateTime.UtcNow, false, [record], "id"));
                manifest = Path.Combine(store.DirectoryPath, "session.json"); Check(!WorkspaceStore.Candidates(root).Any());
                var read = WorkspaceStore.Read(manifest);
                Check(read.Images.Single().View.Channels[0].Min[0] == 12 && read.ActiveImage == "id" && !read.CleanExit);
                try { store.Resolve("../outside"); throw new Exception("Expected failure"); } catch (InvalidDataException) { }
            }
            Check(WorkspaceStore.Candidates(root).Single() == manifest);
        }
        finally { Directory.Delete(root, true); }
    }
    public static void AtomicWrites()
    {
        string root = Path.Combine(Path.GetTempPath(), "BioGTK-atomic-test-" + Guid.NewGuid()); string path = Path.Combine(root, "session.json");
        try
        {
            AtomicFile.Write(path, stream => stream.Write(new byte[] { 1, 2, 3 }));
            try { AtomicFile.Write(path, stream => { stream.WriteByte(9); throw new IOException("simulated full disk"); }); } catch (IOException) { }
            Check(File.ReadAllBytes(path).SequenceEqual(new byte[] { 1, 2, 3 }) && Directory.GetFiles(root).Length == 1);
        }
        finally { Directory.Delete(root, true); }
    }
    public static void CloseCancel()
    {
        var a = Image(); var b = Image(); Add(a, Point()); Add(b, Point()); int discarded = 0;
        bool result = DocumentClosePolicy.PrepareAsync([a, b], image => Task.FromResult(image == a ? CloseChoice.Discard : CloseChoice.Cancel),
            _ => Task.FromResult(false), _ => discarded++).GetAwaiter().GetResult();
        Check(!result && discarded == 0 && DocumentChanges.IsDirty(a));
        result = DocumentClosePolicy.PrepareAsync([a, b], image => Task.FromResult(image == a ? CloseChoice.Discard : CloseChoice.Save),
            _ => Task.FromResult(false), _ => discarded++).GetAwaiter().GetResult(); Check(!result && discarded == 0);
        result = DocumentClosePolicy.PrepareAsync([a, b], image => Task.FromResult(image == a ? CloseChoice.Discard : CloseChoice.Save),
            image => { DocumentChanges.MarkSaved(image, DocumentChanges.Current(image)); return Task.FromResult(true); }, _ => discarded++).GetAwaiter().GetResult();
        Check(result && discarded == 1 && !DocumentChanges.IsDirty(b));
    }
    public static void CloseWithoutConfirmation()
    {
        var annotated = Image();
        var modifiedPixels = PixelImage();
        var clean = Image();
        Add(annotated, Point());
        DocumentChanges.Change(modifiedPixels, DocumentChange.Pixels);
        var discarded = new List<BioImage>();
        bool result = DocumentClosePolicy.PrepareAsync([annotated, modifiedPixels, clean, annotated],
            _ => throw new InvalidOperationException("Confirmation was disabled."),
            _ => throw new InvalidOperationException("Closing without confirmation must not save."),
            discarded.Add, confirmUnsavedChanges: false).GetAwaiter().GetResult();
        Check(result && discarded.SequenceEqual([annotated, modifiedPixels]));
    }
    static WorkspaceView SavedView() => new(99, 99, 99, 1, 2, 1.5, 1.5, 3, 4, 0.25, 1,
        true, true, true, false, [2, 1, 0], [new WorkspaceChannel([10], [200])]);
    public static void DatasetCopy()
    {
        string root = Path.Combine(Path.GetTempPath(), "BioGTK-dataset-test-" + Guid.NewGuid());
        string source = Path.Combine(root, "source.zarr");
        try
        {
            Directory.CreateDirectory(Path.Combine(source, "0")); File.WriteAllText(Path.Combine(source, "zarr.json"), "{}");
            File.WriteAllBytes(Path.Combine(source, "0", "data.bin"), [1, 2, 3]);
            using var store = new WorkspaceStore(Path.Combine(root, "recovery"));
            string destination = store.Resolve("pixels-copy.zarr"); WorkspaceStore.CopyDataset(source, destination);
            Check(File.ReadAllBytes(Path.Combine(destination, "0", "data.bin")).SequenceEqual(new byte[] { 1, 2, 3 }));
            var image = PixelImage();
            var record = new WorkspaceImage("id", AnnotationArchive.Source.Capture(image, image.SourceFile), null,
                "pixels-copy.zarr", false, true, SavedView());
            store.Prune(new WorkspaceSession(1, DateTime.UtcNow, false, [record], "id")); Check(Directory.Exists(destination));
            store.Prune(new WorkspaceSession(1, DateTime.UtcNow, true, [], null), [Path.Combine(destination, "0")]);
            Check(Directory.Exists(destination));
            store.Prune(new WorkspaceSession(1, DateTime.UtcNow, true, [], null));
            Check(!Directory.Exists(destination) && File.Exists(Path.Combine(source, "0", "data.bin")));
        }
        finally { Directory.Delete(root, true); }
    }
    public static void PendingSession()
    {
        string root = Path.Combine(Path.GetTempPath(), "BioGTK-pending-test-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            string oldPath = Path.Combine(root, "old.json"), emptyPath = Path.Combine(root, "empty.json"), crashPath = Path.Combine(root, "crash.json");
            var image = PixelImage();
            var record = new WorkspaceImage("id", AnnotationArchive.Source.Capture(image, image.SourceFile), null, null, false, false, SavedView());
            var old = new WorkspaceSession(1, DateTime.UtcNow.AddDays(-1), true, [record], "id");
            var empty = new WorkspaceSession(1, DateTime.UtcNow, true, [], null);
            Check(WorkspaceStore.SelectCandidate([(oldPath, old), (emptyPath, empty)]).Path == emptyPath);
            AtomicFile.Write(oldPath + ".pending", _ => { });
            Check(WorkspaceStore.SelectCandidate([(oldPath, old), (emptyPath, empty)]).Path == oldPath);
            var crash = new WorkspaceSession(1, DateTime.UtcNow, false, [record with { DirtyAnnotations = true }], "id");
            Check(WorkspaceStore.SelectCandidate([(oldPath, old), (crashPath, crash)]).Path == crashPath);
        }
        finally { Directory.Delete(root, true); }
    }
    public static void SourceChanges()
    {
        string root = Path.Combine(Path.GetTempPath(), "BioGTK-source-test-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, "image.tif"); File.WriteAllBytes(file, [1]);
            var image = PixelImage(); var stamp = AnnotationArchive.Source.Capture(image, file); stamp.ValidateFile();
            File.WriteAllBytes(file, [1, 2, 3]);
            try { stamp.ValidateFile(); throw new Exception("Expected changed source failure"); } catch (InvalidDataException) { }
            string zarr = Path.Combine(root, "image.zarr"); Directory.CreateDirectory(zarr);
            string metadata = Path.Combine(zarr, "zarr.json"); File.WriteAllText(metadata, "{\"shape\":[2,2]}");
            stamp = AnnotationArchive.Source.Capture(image, zarr); stamp.ValidateFile();
            File.WriteAllText(metadata, "{\"shape\":[4,4]}");
            try { stamp.ValidateFile(); throw new Exception("Expected changed metadata failure"); } catch (InvalidDataException) { }
        }
        finally { Directory.Delete(root, true); }
    }
    public static void ViewSettings()
    {
        var image = PixelImage(); WorkspaceViewSettings.Apply(image, SavedView());
        Check(image.Coordinate.Z == 1 && image.Coordinate.C == 0 && image.Coordinate.T == 0);
        Check(image.Channels[0].range[0].Min == 10 && image.Channels[0].range[0].Max == 200);
        image.Buffers = [new AForge.Bitmap(2, 2, PixelFormat.Format24bppRgb, new byte[12], new ZCT(), "rgb")];
        image.UpdateCoords(1, 1, 1); WorkspaceViewSettings.Apply(image, SavedView());
        Check(image.rgbChannels.SequenceEqual(new int[] { 2, 1, 0 }));
        image.Channels[0].Name = "red"; image.Channels[0].Emission = 650; image.Channels[0].Excitation = 580;
        image.Channels[0].Color = new AForge.Color { A = 99, R = 250, G = 20, B = 10 };
        var channel = WorkspaceViewSettings.CaptureChannel(image.Channels[0]);
        var restored = PixelImage(); WorkspaceViewSettings.Apply(restored, SavedView() with { Channels = [channel] });
        Check(restored.Channels[0].Name == "red" && restored.Channels[0].Emission == 650 &&
            restored.Channels[0].Excitation == 580 && restored.Channels[0].Color!.Value.A == 99);
    }
    public static void FloatArchive()
    {
        var image = PixelImage();
        var roi = ROI.CreateMask(new ZCT(), Enumerable.Repeat(1f, 9).ToArray(), 3, 3, new PointD(0, 0), 1, 1, useFloatStorage: true);
        roi.roiMask.SetValue(0, 0, 0); roi.roiMask.SetValue(2, 2, 0); roi.roiMask.SetValue(1, 1, -0.75f);
        image.Annotations.Add(roi);
        var copy = PixelImage(); AnnotationArchive.Capture(image, image.SourceFile).Apply(copy);
        var mask = copy.Annotations.Single().roiMask;
        Check(mask.Width == 3 && mask.Height == 3 && mask.GetValue(0, 0) == 0 && mask.GetValue(2, 2) == 0 && mask.GetValue(1, 1) == -0.75f);
    }
}
sealed class ResultEdit(BioImage image) : AnnotationHistory.IEdit
{
    public bool Attached = true, Disposed;
    public string Description => "command result";
    public IReadOnlyList<BioImage> Images => [image];
    public DocumentChange ChangeKind => DocumentChange.All;
    public bool Undo() { Attached = false; return true; }
    public bool Redo() { Attached = true; return true; }
    public void Dispose() { Disposed = true; }
}
namespace BioGTK
{
    internal static class App
    {
        internal static TestTools? tools => null;
        internal static Gtk.Window? tabsView => null;
        internal static TestManager? roiManager => null;
    }
    internal sealed class TestTools
    {
        internal void FinishAnnotationGesture() { }
        internal void ResetAnnotationGesture() { }
    }
    internal sealed class TestManager { internal void RefreshAfterHistory() { } }
    internal static class ImageView
    {
        internal static BioImage? SelectedImage => null;
        internal static void RefreshAnnotationHistory(BioImage image, bool pixelsChanged = false) { }
    }
}
