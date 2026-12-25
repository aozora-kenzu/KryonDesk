using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using KryonDesk.Core.Models;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App.Services;

// Mengirim notifikasi desktop portable via custom borderless floating toast Avalonia (Antigravity Dark OLED),
// klik-untuk-fokus jendela, taskbar flash, dan pemutaran custom WAV dari memori via PlaySoundW.
// 100% Zero Registry & Zero %AppData% (tanpa CommunityToolkit.WinUI.Notifications / ToastNotificationManagerCompat).
public sealed class WindowsNotificationService : IDisposable
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;

    private const uint FlashwAll = 3;
    private const uint FlashwTimerNoFg = 12;
    private const int SwRestore = 9;
    private const int MaxVisibleToasts = 3;
    private const double ToastStackSpacingDip = 6.0;

    private readonly Lock _soundLock = new();
    private readonly List<DesktopToastWindow> _activeToasts = [];
    private readonly string _dataDirectory;

    private Action? _onActivated;
    private Bitmap? _logoBitmap;
    private bool _logoLoadAttempted;
    private volatile bool _hasUiResources;
    private GCHandle _wavHandle;
    private IntPtr _wavPointer;
    private readonly Dictionary<string, byte[]> _presetWavCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _toastRegistered;
    private bool _toastAvailable;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [DllImport("winmm.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    public WindowsNotificationService(string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _dataDirectory = dataDirectory;
    }

    public bool IsToastAvailable => _toastAvailable;

    public void Register(Action onActivated)
    {
        if (_disposed || _toastRegistered)
        {
            return;
        }

        _onActivated = onActivated;
        _toastRegistered = true;
        _toastAvailable = true;
    }

    public void Notify(
        Window owner,
        AppSettings settings,
        string title,
        string message,
        DesktopNotificationKind kind,
        bool forceTest = false)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var isForeground = IsWindowForeground(owner);

            if (NotificationPolicyEvaluator.ShouldPlaySound(settings, isForeground, forceTest))
            {
                PlayConfiguredSound(settings);
            }

            if (!isForeground)
            {
                FlashTaskbar(owner);
            }

            if (NotificationPolicyEvaluator.ShouldShowToast(settings, isForeground, forceTest))
            {
                ShowCustomToast(owner, title, message, kind, forceTest);
            }
        });
    }

    public static void ForceBringToForeground(Window owner)
    {
        try
        {
            var hwnd = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd))
                {
                    ShowWindow(hwnd, SwRestore);
                }

                SetForegroundWindow(hwnd);
            }

            if (owner.WindowState == Avalonia.Controls.WindowState.Minimized)
            {
                owner.WindowState = Avalonia.Controls.WindowState.Normal;
            }

            owner.Activate();

            if (hwnd != IntPtr.Zero && GetForegroundWindow() != hwnd)
            {
                var prevTopmost = owner.Topmost;
                owner.Topmost = true;
                owner.Activate();
                owner.Topmost = prevTopmost;
                SetForegroundWindow(hwnd);
            }

            owner.Focus();
        }
        catch
        {
            // Abaikan error Win32 non-kritis saat memfokuskan jendela
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _toastAvailable = false;
        _toastRegistered = false;
        _onActivated = null;

        // Hentikan audio async yang mungkin masih membaca buffer WAV sebelum membebaskan GCHandle
        lock (_soundLock)
        {
            try
            {
                PlaySoundW(IntPtr.Zero, IntPtr.Zero, 0);
            }
            catch { }

            if (_wavHandle.IsAllocated)
            {
                _wavHandle.Free();
            }
            _wavPointer = IntPtr.Zero;
        }

        void CleanupUiResources()
        {
            var snapshot = _activeToasts.ToArray();
            _activeToasts.Clear();
            foreach (var toast in snapshot)
            {
                try
                {
                    toast.Dismiss();
                }
                catch { }
            }

            try
            {
                _logoBitmap?.Dispose();
            }
            catch { }
            _logoBitmap = null;
        }

        if (_hasUiResources)
        {
            try
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    CleanupUiResources();
                }
                else
                {
                    Dispatcher.UIThread.Post(CleanupUiResources);
                }
            }
            catch { }
        }
    }

    private void ShowCustomToast(
        Window owner,
        string title,
        string message,
        DesktopNotificationKind kind,
        bool forceTest)
    {
        if (!_toastAvailable || _disposed)
        {
            return;
        }

        try
        {
            var safeTitle = NotificationPolicyEvaluator.NormalizeToastText(title, "KryonDesk", 120);
            var safeBody = NotificationPolicyEvaluator.NormalizeToastText(message, "Click to open KryonDesk.", 320);
            var tag = forceTest ? "kryondesk-test" : $"kryondesk-{kind}";

            // Gantikan toast aktif dengan tag yang sama agar tidak menumpuk duplikat
            for (var i = _activeToasts.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_activeToasts[i].ToastTag, tag, StringComparison.Ordinal))
                {
                    var existing = _activeToasts[i];
                    _activeToasts.RemoveAt(i);
                    existing.Dismiss();
                }
            }

            // Batasi jumlah toast mengambang agar pojok kanan bawah tetap rapi
            while (_activeToasts.Count >= MaxVisibleToasts)
            {
                var oldest = _activeToasts[0];
                _activeToasts.RemoveAt(0);
                oldest.Dismiss();
            }

            var toast = new DesktopToastWindow(
                tag,
                safeTitle,
                safeBody,
                kind,
                GetOrLoadLogoBitmap(),
                onActivated: () => HandleToastActivated(owner),
                onLayoutChanged: () => RepositionActiveToasts(owner));

            toast.Closed += (_, _) =>
            {
                if (_activeToasts.Remove(toast) && !_disposed)
                {
                    RepositionActiveToasts(owner);
                }
            };

            _hasUiResources = true;
            _activeToasts.Add(toast);
            RepositionActiveToasts(owner);
            // Tampilkan tanpa owner Win32 agar toast tetap terlihat meski jendela utama sedang minimize
            toast.Show();
            RepositionActiveToasts(owner);
        }
        catch
        {
            // Fallback aman: suara & taskbar flash tetap berjalan jika window toast gagal dibuat
        }
    }

    private void HandleToastActivated(Window owner)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            ForceBringToForeground(owner);
            _onActivated?.Invoke();
        }
        catch { }
    }

    private void RepositionActiveToasts(Window owner)
    {
        double offsetDip = 0;
        for (var i = _activeToasts.Count - 1; i >= 0; i--)
        {
            var toast = _activeToasts[i];
            toast.UpdatePosition(owner, offsetDip);
            offsetDip += Math.Max(0, toast.EffectiveHeightDip - 16.0) + ToastStackSpacingDip;
        }
    }

    private Bitmap? GetOrLoadLogoBitmap()
    {
        if (_logoLoadAttempted)
        {
            return _logoBitmap;
        }

        _logoLoadAttempted = true;
        try
        {
            var uri = new Uri("avares://KryonDesk/Assets/appicon.png");
            if (!AssetLoader.Exists(uri))
            {
                return null;
            }

            // Muat logo langsung dari Avalonia resource di memori (zero disk I/O)
            using var stream = AssetLoader.Open(uri);
            _logoBitmap = new Bitmap(stream);
            _hasUiResources = true;
            return _logoBitmap;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsWindowForeground(Window owner)
    {
        if (owner.WindowState == Avalonia.Controls.WindowState.Minimized || !owner.IsVisible)
        {
            return false;
        }

        var hwnd = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd != IntPtr.Zero)
        {
            return GetForegroundWindow() == hwnd;
        }

        return owner.IsActive;
    }

    private static void FlashTaskbar(Window owner)
    {
        try
        {
            var hwnd = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = FlashwAll | FlashwTimerNoFg,
                uCount = 4,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }
        catch { }
    }

    // Putar suara notifikasi untuk tombol Preview di Settings (mengabaikan toggle mute, tetap menghormati slider volume)
    public void PreviewSound(AppSettings settings)
    {
        if (_disposed || settings is null)
        {
            return;
        }

        PlayConfiguredSound(settings);
    }

    private void PlayConfiguredSound(AppSettings settings)
    {
        try
        {
            var volume = Math.Clamp(settings.NotificationVolume, 0, 100);
            if (volume <= 0)
            {
                return;
            }

            var rawBytes = LoadConfiguredSoundBytes(settings);
            if (rawBytes is null || rawBytes.Length < 44)
            {
                return;
            }

            var scaled = WavAudioProcessor.ApplyVolumeToPcmWav(rawBytes, volume);
            if (scaled is null || scaled.Length < 44)
            {
                return;
            }

            lock (_soundLock)
            {
                if (_disposed)
                {
                    return;
                }

                PlaySoundW(IntPtr.Zero, IntPtr.Zero, 0);
                if (_wavHandle.IsAllocated)
                {
                    _wavHandle.Free();
                }

                // Simpan GCHandle baru agar tetap pinned selama PlaySoundW async dan bebas saat Dispose()
                _wavHandle = GCHandle.Alloc(scaled, GCHandleType.Pinned);
                _wavPointer = _wavHandle.AddrOfPinnedObject();
                PlaySoundW(_wavPointer, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
            }
        }
        catch { }
    }

    private byte[]? LoadConfiguredSoundBytes(AppSettings settings)
    {
        var def = NotificationSoundCatalog.Resolve(settings.NotificationSoundId);

        if (def.IsSystemDefault)
        {
            try
            {
                var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var sysWav = Path.Combine(winDir, "Media", "Windows Notify System Generic.wav");
                if (File.Exists(sysWav))
                {
                    return File.ReadAllBytes(sysWav);
                }
            }
            catch { }
            return LoadPresetWavBytes("notification.wav");
        }

        if (def.IsCustom)
        {
            var customName = Path.GetFileName(settings.CustomNotificationSoundFileName ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(customName))
            {
                try
                {
                    var soundsDir = Path.GetFullPath(Path.Combine(_dataDirectory, "sounds"));
                    var candidate = Path.GetFullPath(Path.Combine(soundsDir, customName));
                    var prefix = soundsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                    {
                        var info = new FileInfo(candidate);
                        if (info.Length is >= 44 and <= WavAudioProcessor.MaxCustomWavBytes)
                        {
                            var bytes = File.ReadAllBytes(candidate);
                            if (WavAudioProcessor.IsValidWavHeader(bytes))
                            {
                                return bytes;
                            }
                        }
                    }
                }
                catch { }
            }
            return LoadPresetWavBytes("notification.wav");
        }

        return LoadPresetWavBytes(def.AssetFileName ?? "notification.wav");
    }

    private byte[]? LoadPresetWavBytes(string assetFileName)
    {
        lock (_soundLock)
        {
            if (_presetWavCache.TryGetValue(assetFileName, out var cached))
            {
                return cached;
            }
        }

        try
        {
            var uri = new Uri($"avares://KryonDesk/Assets/Sounds/{assetFileName}");
            if (!AssetLoader.Exists(uri))
            {
                if (!assetFileName.Equals("notification.wav", StringComparison.OrdinalIgnoreCase))
                {
                    return LoadPresetWavBytes("notification.wav");
                }
                return null;
            }

            using var stream = AssetLoader.Open(uri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            if (!WavAudioProcessor.IsValidWavHeader(bytes))
            {
                return null;
            }

            lock (_soundLock)
            {
                _presetWavCache[assetFileName] = bytes;
            }
            return bytes;
        }
        catch
        {
            return null;
        }
    }
}
