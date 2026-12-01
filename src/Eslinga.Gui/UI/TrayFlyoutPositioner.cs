using Avalonia;

namespace Eslinga.Gui.UI;

/// <summary>
/// Computes DPI-aware flyout placement anchored above the Windows notification area without clipping.
/// </summary>
public static class TrayFlyoutPositioner
{
    public static PixelPoint ComputePosition(
        PixelRect workingArea,
        double scaling,
        double logicalWidth,
        double logicalHeight,
        double marginDip = 10)
    {
        double safeScale = scaling > 0 ? scaling : 1.0;
        int physicalWidth = (int)Math.Ceiling(Math.Max(1, logicalWidth) * safeScale);
        int physicalHeight = (int)Math.Ceiling(Math.Max(1, logicalHeight) * safeScale);
        int physicalMargin = (int)Math.Round(Math.Max(0, marginDip) * safeScale);

        int x = workingArea.Right - physicalWidth - physicalMargin;
        int y = workingArea.Bottom - physicalHeight - physicalMargin;

        int minX = workingArea.X + physicalMargin;
        int minY = workingArea.Y + physicalMargin;
        int maxX = Math.Max(minX, workingArea.Right - physicalWidth - physicalMargin);
        int maxY = Math.Max(minY, workingArea.Bottom - physicalHeight - physicalMargin);

        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);

        return new PixelPoint(x, y);
    }
}
