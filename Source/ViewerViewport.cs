using System.Globalization;
using AForge;

namespace BioGTK
{
    // Position and visible size as fractions of the image bounds.
    internal readonly record struct ViewerViewport(double CenterX, double CenterY, double Width, double Height)
    {
        internal bool IsValid =>
            double.IsFinite(CenterX) && double.IsFinite(CenterY) &&
            double.IsFinite(Width) && Width > 0 && double.IsFinite(Height) && Height > 0;

        internal static ViewerViewport FromRegion(RectangleD imageBounds, RectangleD region) => new ViewerViewport(
            (region.X - imageBounds.X + region.W / 2) / imageBounds.W,
            (region.Y - imageBounds.Y + region.H / 2) / imageBounds.H,
            region.W / imageBounds.W, region.H / imageBounds.H);

        internal PointD GetCenter(RectangleD imageBounds) =>
            new PointD(imageBounds.X + CenterX * imageBounds.W, imageBounds.Y + CenterY * imageBounds.H);

        internal string Serialize() => FormattableString.Invariant($"{CenterX:R},{CenterY:R},{Width:R},{Height:R}");

        internal static ViewerViewport Parse(string value)
        {
            var parts = value.Split(',');
            if (parts.Length == 4 &&
                ParseNumber(parts[0], out double x) && ParseNumber(parts[1], out double y) &&
                ParseNumber(parts[2], out double width) && ParseNumber(parts[3], out double height))
            {
                var viewport = new ViewerViewport(x, y, width, height);
                if (viewport.IsValid)
                    return viewport;
            }

            throw new ArgumentException("Use finite center X, center Y, width and height fractions with positive sizes.", nameof(value));

            static bool ParseNumber(string part, out double number) =>
                double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }
    }
}
