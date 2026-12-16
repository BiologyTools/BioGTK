using AForge;
using BioGTK;
using BioLib;

var tests = new (string Name, Action Run)[]
{
    ("drawing, identity and repeatable redo", Drawing),
    ("bulk deletion and original ordering", Deletion),
    ("drag grouping, properties and point isolation", Drag),
    ("selection does not consume history or redo", Selection),
    ("new branch discards redo", Branch),
    ("independent image histories", Isolation),
    ("mask position and retained pixel data", Masks),
    ("segmentation replaces prompts reversibly", Segmentation),
    ("pixel command restores every plane and metadata", Pixels),
    ("failed pixel command rolls back", Failure),
    ("commands and annotations follow one timeline", Mixed),
    ("result image shares command history", Result),
    ("external changes are not overwritten", External),
    ("history capacity and snapshot cleanup", Capacity),
    ("image geometry and pixel-format changes", Geometry),
    ("Undo and Redo shortcuts on each platform", Shortcuts),
};
foreach (var test in tests)
{
    test.Run();
    Console.WriteLine($"PASS {test.Name}");
}
Console.WriteLine($"{tests.Length} history checks passed.");

static void Check(bool condition, string message = "Assertion failed")
{
    if (!condition) throw new Exception(message);
}
static BioImage Image()
{
    var image = new BioImage($"history-{Guid.NewGuid():N}.tif");
    image.UpdateCoords(1, 1, 1);
    return image;
}
static ROI Point(double x = 1) => new() { type = ROI.Type.Point, Points = [new PointD(x, 2)] };
static void Add(BioImage image, ROI roi)
{
    using var edit = AnnotationHistory.Begin(image, "draw");
    image.Annotations.Add(roi);
}
static void Drawing()
{
    var image = Image(); var roi = Point(); var history = AnnotationHistory.For(image);
    Add(image, roi);
    for (int i = 0; i < 3; i++)
    {
        Check(history.Undo() && image.Annotations.Count == 0);
        Check(history.Redo() && ReferenceEquals(image.Annotations.Single(), roi));
    }
    history.Clear();
}
static void Deletion()
{
    var image = Image(); var rois = new[] { Point(1), Point(2), Point(3) };
    image.Annotations.AddRange(rois);
    using (AnnotationHistory.Begin(image, "delete")) image.Annotations.RemoveAll(r => r != rois[1]);
    var history = AnnotationHistory.For(image);
    Check(history.Undo() && image.Annotations.SequenceEqual(rois));
    Check(history.Redo() && image.Annotations.SequenceEqual([rois[1]]));
}
static void Drag()
{
    var image = Image(); var roi = Point(); image.Annotations.Add(roi);
    using (AnnotationHistory.Begin(image, "drag"))
    {
        for (int i = 2; i < 30; i++)
            using (AnnotationHistory.Begin(image, "nested")) roi.Points[0] = new PointD(i, 3);
        roi.Text = "changed"; roi.properties = "class=cell"; roi.coord = new ZCT(4, 5, 6);
    }
    var history = AnnotationHistory.For(image);
    Check(history.Undo() && roi.Points[0].X == 1 && roi.Text == "" && roi.coord.Z == 0);
    Check(!history.CanUndo);
    Check(history.Redo() && roi.Points[0].X == 29 && roi.properties == "class=cell" && roi.coord.C == 5);
}
static void Selection()
{
    var image = Image(); var original = Point(); image.Annotations.Add(original);
    Add(image, Point(5)); var history = AnnotationHistory.For(image); history.Undo();
    using (AnnotationHistory.Begin(image, "select")) { original.Selected = true; original.selectedPoints.Add(0); }
    Check(!history.CanUndo && history.CanRedo);
    Check(history.Redo() && image.Annotations.Count == 2);
}
static void Branch()
{
    var image = Image(); Add(image, Point()); var history = AnnotationHistory.For(image);
    history.Undo(); Add(image, Point(8));
    Check(!history.CanRedo && image.Annotations.Single().Points[0].X == 8);
}
static void Isolation()
{
    var a = Image(); var b = Image(); Add(a, Point()); Add(b, Point());
    Check(AnnotationHistory.For(a).Undo() && b.Annotations.Count == 1);
    Check(!ReferenceEquals(AnnotationHistory.For(a), AnnotationHistory.For(b)));
}
static void Masks()
{
    var image = Image();
    var mask = ROI.CreateMask(new ZCT(), new byte[] { 255, 0, 0, 255 }, 2, 2, new PointD(0, 0), 1, 1);
    image.Annotations.Add(mask); var bytes = mask.roiMask.GetBytes(); var x = mask.roiMask.X;
    using (AnnotationHistory.Begin(image, "move mask")) mask.roiMask.X += 17;
    var history = AnnotationHistory.For(image);
    Check(history.Undo() && mask.roiMask.X == x && mask.roiMask.GetBytes().SequenceEqual(bytes));
    Check(history.Redo() && mask.roiMask.X == x + 17);
    using (AnnotationHistory.Begin(image, "clear mask")) image.Annotations.Clear();
    Check(history.Undo() && image.Annotations.Single().roiMask.GetBytes().SequenceEqual(bytes));
    var copy = AnnotationHistory.CopyAnnotation(mask);
    copy.roiMask.X++;
    Check(copy.roiMask.X != mask.roiMask.X);
}
static void Segmentation()
{
    var image = Image(); var prompt = Point(); var result = Point(9); image.Annotations.Add(prompt);
    using (AnnotationHistory.Begin(image, "segment")) image.Annotations[0] = result;
    var history = AnnotationHistory.For(image);
    Check(history.Undo() && image.Annotations.Single() == prompt);
    Check(history.Redo() && image.Annotations.Single() == result);
}
static BioImage PixelImage()
{
    var image = Image();
    image.UpdateCoords(2, 1, 1);
    image.Channels.Add(new Channel(0, 8, 1));
    image.Resolutions.Add(new Resolution(2, 2, PixelFormat.Format8bppIndexed, 1, 1, 1, 0, 0, 0));
    for (int z = 0; z < 2; z++)
        image.Buffers.Add(new AForge.Bitmap(2, 2, PixelFormat.Format8bppIndexed,
            new byte[] { (byte)(z + 1), 2, 3, 4 }, new ZCT(z, 0, 0), "test"));
    return image;
}
static void Pixels()
{
    var image = PixelImage();
    using (var command = new ImageCommandHistory(image, "process"))
    {
        image.Buffers[0].Bytes[0] = 100;
        image.Buffers[1].Bytes[0] = 200;
        image.Channels[0].Name = "processed";
        image.Channels[0].range[0] = new IntRange(50, 150);
        command.Complete();
    }
    var history = AnnotationHistory.For(image);
    Check(history.Undo() && image.Buffers[0].Bytes[0] == 1 && image.Buffers[1].Bytes[0] == 2);
    Check(image.Channels[0].Name != "processed" && image.SizeZ == 2);
    Check(image.Channels[0].range[0].Min == 0);
    Check(history.Redo() && image.Buffers[1].Bytes[0] == 200 && image.Channels[0].Name == "processed");
    image.Buffers[0].Bytes[0] = 33;
    Check(history.Undo() && image.Buffers[0].Bytes[0] == 1);
    Check(history.Redo() && image.Buffers[0].Bytes[0] == 100);
    history.Clear();
}
static void Failure()
{
    var image = PixelImage();
    using (var command = new ImageCommandHistory(image, "failed")) image.Buffers[0].Bytes[0] = 99;
    Check(image.Buffers[0].Bytes[0] == 1 && !AnnotationHistory.For(image).CanUndo);
}
static void Mixed()
{
    var image = PixelImage(); Add(image, Point());
    using (var command = new ImageCommandHistory(image, "invert")) { image.Buffers[0].Bytes[0] = 254; command.Complete(); }
    Add(image, Point(7)); var history = AnnotationHistory.For(image);
    Check(history.Undo() && image.Annotations.Count == 1 && image.Buffers[0].Bytes[0] == 254);
    Check(history.Undo() && image.Buffers[0].Bytes[0] == 1);
    Check(history.Undo() && image.Annotations.Count == 0);
    Check(history.Redo() && history.Redo() && history.Redo());
    Check(image.Annotations.Count == 2 && image.Buffers[0].Bytes[0] == 254);
    history.Clear();
}
static void Result()
{
    var source = Image(); var result = Image(); Add(source, Point()); var edit = new ResultEdit();
    AnnotationHistory.RecordCommand(source, result, edit);
    Check(ReferenceEquals(AnnotationHistory.For(source), AnnotationHistory.For(result)));
    Add(result, Point(8)); var history = AnnotationHistory.For(result);
    Check(history.Undo() && result.Annotations.Count == 0);
    Check(history.Undo() && !edit.Attached);
    Check(history.Undo() && source.Annotations.Count == 0);
    Check(history.Redo() && history.Redo() && edit.Attached);
    Check(history.Redo() && result.Annotations.Count == 1);
    Check(history.Undo() && history.Undo());
    Add(source, Point(12));
    Check(edit.Disposed && !history.CanRedo);
}
static void External()
{
    var image = Image(); Add(image, Point()); image.Annotations.Add(Point(9));
    Check(!AnnotationHistory.For(image).Undo() && image.Annotations.Count == 2);
}
static void Capacity()
{
    var image = Image(); for (int i = 0; i < 55; i++) Add(image, Point(i));
    var history = AnnotationHistory.For(image); int count = 0;
    while (history.Undo()) count++;
    Check(count == 50 && image.Annotations.Count == 5);
    var existing = Directory.GetFiles(Path.GetTempPath(), "BioGTK-undo-*.bin").ToHashSet();
    var pixels = PixelImage();
    using (var command = new ImageCommandHistory(pixels, "test cleanup")) { pixels.Buffers[0].Bytes[0]++; command.Complete(); }
    AnnotationHistory.For(pixels).Clear();
    Check(Directory.GetFiles(Path.GetTempPath(), "BioGTK-undo-*.bin").All(existing.Contains));
}

static void Geometry()
{
    var image = PixelImage();
    using (var command = new ImageCommandHistory(image, "convert and resize"))
    {
        image.Buffers = [new AForge.Bitmap(4, 3, PixelFormat.Format16bppGrayScale, new byte[24], new ZCT(), "converted")];
        image.UpdateCoords(1, 1, 1);
        image.Channels[0].BitsPerPixel = 16;
        image.Resolutions[0] = new Resolution(4, 3, PixelFormat.Format16bppGrayScale, 0.5, 0.5, 1, 0, 0, 0);
        command.Complete();
    }
    var history = AnnotationHistory.For(image);
    Check(history.Undo() && image.SizeX == 2 && image.SizeY == 2 && image.SizeZ == 2);
    Check(image.Buffers[0].PixelFormat == PixelFormat.Format8bppIndexed && image.Channels[0].BitsPerPixel == 8);
    Check(history.Redo() && image.SizeX == 4 && image.SizeY == 3 && image.SizeZ == 1);
    Check(image.Buffers[0].PixelFormat == PixelFormat.Format16bppGrayScale && image.PhysicalSizeX == 0.5);
    history.Clear();
}
static void Shortcuts()
{
    Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.z, Gdk.ModifierType.ControlMask, false, out bool redo) && !redo);
    Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.Z, Gdk.ModifierType.ControlMask | Gdk.ModifierType.ShiftMask, false, out redo) && redo);
    Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.y, Gdk.ModifierType.ControlMask, false, out redo) && redo);
    Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.z, Gdk.ModifierType.MetaMask, true, out redo) && !redo);
    Check(AnnotationHistoryUi.TryGetAction(Gdk.Key.Z, Gdk.ModifierType.SuperMask | Gdk.ModifierType.ShiftMask, true, out redo) && redo);
    Check(!AnnotationHistoryUi.TryGetAction(Gdk.Key.z, 0, false, out _));
    Check(!AnnotationHistoryUi.TryGetAction(Gdk.Key.z, Gdk.ModifierType.ControlMask | Gdk.ModifierType.Mod1Mask, false, out _));
}

sealed class ResultEdit : AnnotationHistory.IEdit
{
    public bool Attached = true;
    public bool Disposed;
    public string Description => "command result";
    public bool Undo() { Attached = false; return true; }
    public bool Redo() { Attached = true; return true; }
    public void Dispose() { Disposed = true; }
}

// Keep the history checks independent of a running GTK application.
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
