using System.Globalization;
using AForge;

namespace BioGTK
{
    internal static class GtkAutomation
    {
        internal const string ViewMode = "viewer.mode";
        internal const string Coordinate = "viewer.coordinate";
        internal const string Image = "viewer.image";
        internal const string Viewport = "viewer.viewport";

        internal static Automation Create()
        {
            int gtkThreadId = Environment.CurrentManagedThreadId;
            var properties = new Dictionary<string, Automation.Property>(StringComparer.Ordinal)
            {
                [ViewMode] = new Automation.Property(() => ActiveViewer().Mode.ToString(), SetViewMode),
                [Coordinate] = new Automation.Property(() =>
                {
                    ActiveViewer();
                    return FormatCoordinate(ImageView.SelectedImage.Coordinate);
                }, SetCoordinate),
                [Image] = new Automation.Property(() =>
                {
                    ActiveViewer();
                    return ImageView.SelectedImage.Filename;
                }, SelectImage, name =>
                {
                    var target = FindOpenImage(name);
                    target.Viewer.CheckAutomationImageSelection(target.Index);
                }),
                [Viewport] = new Automation.Property(() => ActiveViewer().GetAutomationViewport().Serialize(),
                    value => ActiveViewer().ApplyAutomationViewport(ViewerViewport.Parse(value)),
                    value => ViewerViewport.Parse(value))
            };

            return new Automation(properties, operation =>
            {
                if (Environment.CurrentManagedThreadId == gtkThreadId)
                    operation();
                else
                    Gtk.Application.Invoke((_, _) => operation());
            }, Path.Combine(AppStorage.UserDataDirectory, "Recordings"));
        }

        internal static string FormatCoordinate(ZCT coordinate) =>
            FormattableString.Invariant($"{coordinate.Z},{coordinate.C},{coordinate.T}");

        internal static void CaptureViewerAction(BioImage image, string property, string value, bool replacePrevious = false)
        {
            var automation = App.Automation;
            if (automation?.IsRecording != true)
                return;

            var target = new Automation.Target(image, new Automation.Action(Image, image.Filename));
            automation.Capture(property, value, target, replacePrevious);
        }

        private static ImageView ActiveViewer() =>
            ImageView.SelectedImage != null
                ? App.viewer
                : throw new InvalidOperationException("Open an image before running viewer automation.");

        private static (ImageView Viewer, int Index) FindOpenImage(string name)
        {
            var matches = ImageView.GetOpenViewers()
                .SelectMany(viewer => viewer.Images.Select((image, index) => (Viewer: viewer, Index: index, Image: image)))
                .Where(candidate => string.Equals(candidate.Image?.Filename, name, StringComparison.Ordinal))
                .Take(2)
                .ToArray();

            if (matches.Length == 0)
                throw new InvalidOperationException($"Open “{name}” before running this recording.");
            if (matches.Length > 1)
                throw new InvalidOperationException($"More than one open image is named “{name}”. Close or rename a duplicate.");

            return (matches[0].Viewer, matches[0].Index);
        }

        private static void SelectImage(string name)
        {
            var target = FindOpenImage(name);
            target.Viewer.CheckAutomationImageSelection(target.Index);
            App.viewer = target.Viewer;
            if (target.Viewer.SelectedIndex != target.Index)
                target.Viewer.GoToImage(target.Index);
            if (target.Viewer.SelectedIndex != target.Index)
                throw new InvalidOperationException($"Could not select “{name}” in its viewer.");

            if (target.Viewer.OwnerTabs is { } tabs)
                tabs.SelectAutomationViewer(target.Viewer);
            else
                target.Viewer.Present();
        }

        private static void SetViewMode(string value)
        {
            if (!Enum.TryParse<ImageView.ViewMode>(value, out var mode) || Enum.GetName(mode) != value)
                throw new ArgumentException($"Unknown display mode '{value}'.", nameof(value));

            var viewer = ActiveViewer();
            if (viewer.OwnerTabs is { } tabs)
                tabs.SetViewMode(mode);
            else
                viewer.Mode = mode;
        }

        private static void SetCoordinate(string value)
        {
            var parts = value.Split(',');
            if (parts.Length != 3 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int z) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) ||
                !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t))
            {
                throw new ArgumentException("Use three zero-based integers in Z,C,T order.", nameof(value));
            }

            var viewer = ActiveViewer();
            var image = ImageView.SelectedImage;
            if (z < 0 || z >= image.SizeZ || c < 0 || c >= image.SizeC || t < 0 || t >= image.SizeT ||
                (image.Type == BioImage.ImageType.well && z != 0))
            {
                throw new ArgumentOutOfRangeException(nameof(value), $"Coordinate {value} is outside the active image.");
            }

            viewer.SetCoordinate(z, c, t);
        }
    }
}
