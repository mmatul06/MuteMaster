using MuteMaster.Core;
using MuteMaster.Models;
using Xunit;

namespace MuteMaster.Tests
{
    public class OverlayPlacementTests
    {
        // A 1920x1080 work area with no taskbar offset, and an 80x52 overlay.
        private const int WorkLeft = 0, WorkTop = 0, WorkRight = 1920, WorkBottom = 1080;
        private const int W = 80, H = 52;

        private static OverlayPlacement Drop(int left, int top, double dpi = 1.0)
            => OverlayPlacer.SnapToNearestCorner(
                left, top, left + W, top + H,
                WorkLeft, WorkTop, WorkRight, WorkBottom, dpi);

        [Fact]
        public void TopLeftDropKeepsItsGaps()
        {
            var p = Drop(20, 30);
            Assert.Equal(OverlayCorner.TopLeft, p.Corner);
            Assert.Equal(20, p.OffsetX);
            Assert.Equal(30, p.OffsetY);
        }

        [Fact]
        public void TopRightMeasuresFromTheRightEdge()
        {
            // Right edge sits 25px from the work area's right side.
            var p = Drop(WorkRight - W - 25, 30);
            Assert.Equal(OverlayCorner.TopRight, p.Corner);
            Assert.Equal(25, p.OffsetX);
            Assert.Equal(30, p.OffsetY);
        }

        [Fact]
        public void BottomLeftMeasuresFromTheBottomEdge()
        {
            var p = Drop(15, WorkBottom - H - 40);
            Assert.Equal(OverlayCorner.BottomLeft, p.Corner);
            Assert.Equal(15, p.OffsetX);
            Assert.Equal(40, p.OffsetY);
        }

        [Fact]
        public void BottomRightMeasuresFromBothFarEdges()
        {
            var p = Drop(WorkRight - W - 11, WorkBottom - H - 12);
            Assert.Equal(OverlayCorner.BottomRight, p.Corner);
            Assert.Equal(11, p.OffsetX);
            Assert.Equal(12, p.OffsetY);
        }

        [Fact]
        public void WorkAreaOriginIsHonoured()
        {
            // A secondary monitor to the left of primary, with a top taskbar.
            var p = OverlayPlacer.SnapToNearestCorner(
                -1900, 60, -1900 + W, 60 + H,
                -1920, 40, 0, 1080, 1.0);

            Assert.Equal(OverlayCorner.TopLeft, p.Corner);
            Assert.Equal(20, p.OffsetX);
            Assert.Equal(20, p.OffsetY);
        }

        [Fact]
        public void OffsetsAreConvertedOutOfDevicePixels()
        {
            // 30 device px at 150% scaling is 20 device-independent units.
            var p = Drop(30, 45, dpi: 1.5);
            Assert.Equal(OverlayCorner.TopLeft, p.Corner);
            Assert.Equal(20, p.OffsetX);
            Assert.Equal(30, p.OffsetY);
        }

        [Fact]
        public void PartlyOffScreenNeverStoresANegativeOffset()
        {
            var p = Drop(-40, -25);
            Assert.Equal(OverlayCorner.TopLeft, p.Corner);
            Assert.Equal(0, p.OffsetX);
            Assert.Equal(0, p.OffsetY);
        }

        [Fact]
        public void ATieResolvesToTheTopLeft()
        {
            // Exactly centred on both axes.
            var p = Drop((WorkRight - W) / 2, (WorkBottom - H) / 2);
            Assert.Equal(OverlayCorner.TopLeft, p.Corner);
        }

        [Fact]
        public void JustPastTheMidpointPicksTheFarCorner()
        {
            var p = Drop((WorkRight - W) / 2 + 1, (WorkBottom - H) / 2 + 1);
            Assert.Equal(OverlayCorner.BottomRight, p.Corner);
        }

        [Fact]
        public void ZeroDpiScaleIsTreatedAsUnscaled()
        {
            var p = Drop(20, 30, dpi: 0);
            Assert.Equal(20, p.OffsetX);
            Assert.Equal(30, p.OffsetY);
        }
    }
}
