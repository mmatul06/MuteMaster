using MuteMaster.Models;
using System;

namespace MuteMaster.Core
{
    public readonly record struct OverlayPlacement(OverlayCorner Corner, double OffsetX, double OffsetY);

    /// <summary>
    /// Converts a dropped window rectangle back into the corner-plus-offset the
    /// settings store. Kept separate from the window so the arithmetic — which
    /// is easy to get wrong for the right and bottom edges — can be tested.
    /// All inputs are raw device pixels; the returned offsets are scaled back
    /// to device-independent units.
    /// </summary>
    public static class OverlayPlacer
    {
        public static OverlayPlacement SnapToNearestCorner(
            int left, int top, int right, int bottom,
            int workLeft, int workTop, int workRight, int workBottom,
            double dpiScale)
        {
            int leftGap   = left - workLeft;
            int rightGap  = workRight - right;
            int topGap    = top - workTop;
            int bottomGap = workBottom - bottom;

            // Ties favour the top-left, so a window centred on an axis lands
            // somewhere predictable rather than flipping between runs.
            bool nearLeft = leftGap <= rightGap;
            bool nearTop  = topGap <= bottomGap;

            var corner = nearTop
                ? (nearLeft ? OverlayCorner.TopLeft : OverlayCorner.TopRight)
                : (nearLeft ? OverlayCorner.BottomLeft : OverlayCorner.BottomRight);

            double scale = dpiScale > 0 ? dpiScale : 1.0;

            // A window dragged partly off-screen would otherwise store a
            // negative offset and reappear in a different place.
            double offsetX = Math.Max(0, (nearLeft ? leftGap : rightGap) / scale);
            double offsetY = Math.Max(0, (nearTop ? topGap : bottomGap) / scale);

            return new OverlayPlacement(corner, Math.Round(offsetX), Math.Round(offsetY));
        }
    }
}
