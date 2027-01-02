namespace KryonDesk.Core.SystemServices;

// Helper responsif untuk menjaga kanvas tengah tetap lega saat sidebar & panel kanan terbuka pada lebar jendela sempit
public static class WorkspaceLayoutClamper
{
    public const double MinSidebarWidth = 200.0;
    public const double MaxSidebarWidth = 480.0;
    public const double MinRightPanelWidth = 260.0;
    public const double MaxRightPanelWidth = 1100.0;
    public const double MinCenterWorkspaceWidth = 420.0;
    public const double ResizeHandleWidth = 4.0;

    public static (double SidebarWidth, double RightPanelWidth) ClampPanelWidths(
        double windowWidth,
        bool sidebarVisible,
        double sidebarWidth,
        bool rightPanelVisible,
        double rightPanelWidth)
    {
        if (double.IsNaN(windowWidth) || double.IsInfinity(windowWidth) || windowWidth <= 0)
        {
            return (sidebarWidth, rightPanelWidth);
        }

        var side = sidebarWidth;
        var right = rightPanelWidth;
        var handleOverhead = (sidebarVisible ? ResizeHandleWidth : 0.0) + (rightPanelVisible ? ResizeHandleWidth : 0.0);
        var available = Math.Max(0.0, windowWidth - MinCenterWorkspaceWidth - handleOverhead);

        if (sidebarVisible && rightPanelVisible)
        {
            if (side + right > available)
            {
                var overflow = (side + right) - available;
                var reducibleRight = Math.Max(0.0, right - MinRightPanelWidth);
                var cutRight = Math.Min(overflow, reducibleRight);
                right -= cutRight;
                overflow -= cutRight;

                if (overflow > 0)
                {
                    var reducibleSide = Math.Max(0.0, side - MinSidebarWidth);
                    var cutSide = Math.Min(overflow, reducibleSide);
                    side -= cutSide;
                }
            }
        }
        else if (sidebarVisible)
        {
            var maxSide = Math.Max(MinSidebarWidth, available);
            side = Math.Clamp(side, MinSidebarWidth, maxSide);
        }
        else if (rightPanelVisible)
        {
            var maxRight = Math.Max(MinRightPanelWidth, available);
            right = Math.Clamp(right, MinRightPanelWidth, maxRight);
        }

        return (Math.Round(side), Math.Round(right));
    }
}
