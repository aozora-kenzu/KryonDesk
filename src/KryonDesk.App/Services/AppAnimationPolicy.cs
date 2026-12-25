using System.Runtime.InteropServices;

namespace KryonDesk.App.Services;

// Kebijakan animasi aplikasi: memadukan ForceSmoothAnimations, ReducedMotion, dan status efek animasi Windows
public static class AppAnimationPolicy
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    public static volatile bool ForceSmoothAnimations = true;

    public static bool ShouldAnimate(bool reducedMotion = false)
    {
        if (reducedMotion)
        {
            return false;
        }

        if (ForceSmoothAnimations)
        {
            return true;
        }

        return IsOsClientAreaAnimationEnabled();
    }

    private static bool IsOsClientAreaAnimationEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            var enabled = true;
            if (SystemParametersInfoW(SpiGetClientAreaAnimation, 0, ref enabled, 0))
            {
                return enabled;
            }
        }
        catch
        {
            // Fallback aman ke true bila P/Invoke gagal di lingkungan terbatas
        }

        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(
        uint uiAction,
        uint uiParam,
        [MarshalAs(UnmanagedType.Bool)] ref bool pvParam,
        uint fWinIni);
}
