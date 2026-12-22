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

    // Menjaga status auto-scroll sticky: tetap di bawah saat streaming/reflow tumbuh, lepas hanya saat user scroll manual ke atas
    public static (bool IsPinned, bool IsManualUserScroll) UpdateAutoScrollPin(
        bool currentlyPinned,
        double offsetY,
        double extentHeight,
        double viewportHeight,
        double offsetDeltaY,
        double extentDeltaY,
        double viewportDeltaY,
        double rePinTolerance = 36.0,
        double unPinTolerance = 40.0,
        bool? hasUserScrollInput = null)
    {
        var maxOffset = Math.Max(0.0, extentHeight - viewportHeight);
        var distanceFromBottom = maxOffset - offsetY;
        var isLayoutChange = Math.Abs(extentDeltaY) > 0.5 || Math.Abs(viewportDeltaY) > 0.5;

        // Jika caller secara eksplisit memastikan tidak ada input scroll dari user (wheel/drag scrollbar/tombol navigasi),
        // maka pergeseran offset apa pun (mis. reflow MarkdownView / FinishStreaming) bukan scroll manual user dan tidak boleh melepas pin.
        if (hasUserScrollInput == false)
        {
            return (currentlyPinned, false);
        }

        if (hasUserScrollInput == true)
        {
            var hasOffsetChange = Math.Abs(offsetDeltaY) > 0.5;
            if (!hasOffsetChange)
            {
                return (currentlyPinned, false);
            }

            if (offsetDeltaY < -0.5 && distanceFromBottom > unPinTolerance)
            {
                return (false, true);
            }

            if (distanceFromBottom <= rePinTolerance)
            {
                return (true, true);
            }

            return (currentlyPinned, true);
        }

        if (isLayoutChange)
        {
            // Bila konten bertambah atau viewport menyusut/melebar, batas maksimal clamp naik otomatis adalah min(0, extentDeltaY - viewportDeltaY).
            // Pergeseran offset ke atas melebihi batas clamp itu berarti user benar-benar scroll manual ke atas di frame yang sama saat streaming.
            var maxAutoUpwardClamp = Math.Min(0.0, extentDeltaY - viewportDeltaY);
            if (offsetDeltaY < maxAutoUpwardClamp - 0.5)
            {
                if (distanceFromBottom > unPinTolerance)
                {
                    return (false, true);
                }
                return (currentlyPinned, true);
            }

            // Pertumbuhan tinggi konten/viewport akibat streaming bukan scroll manual user
            return (currentlyPinned, false);
        }

        var isManualUserScroll = Math.Abs(offsetDeltaY) > 0.5;
        if (!isManualUserScroll)
        {
            return (currentlyPinned, false);
        }

        if (offsetDeltaY < -0.5 && distanceFromBottom > unPinTolerance)
        {
            return (false, true);
        }

        if (distanceFromBottom <= rePinTolerance)
        {
            return (true, true);
        }

        return (currentlyPinned, true);
    }
}
