namespace KryonDesk.Core.Agent;

// Menentukan visibilitas tombol floating Scroll Up / Scroll Down agar hanya muncul saat chat bisa di-scroll dan sedang di-scroll
public static class ChatScrollVisibilityHelper
{
    public static (bool ShowUp, bool ShowDown) Compute(
        double offsetY,
        double extentHeight,
        double viewportHeight,
        bool isScrollingOrHovered,
        double scrollableThreshold = 48.0,
        double edgeTolerance = 32.0)
    {
        var maxOffset = extentHeight - viewportHeight;
        if (maxOffset <= scrollableThreshold || !isScrollingOrHovered)
        {
            return (false, false);
        }

        var showUp = offsetY > edgeTolerance;
        var showDown = offsetY < maxOffset - edgeTolerance;
        return (showUp, showDown);
    }
}
