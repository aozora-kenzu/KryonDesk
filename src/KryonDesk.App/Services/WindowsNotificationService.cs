using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.WinUI.Notifications;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Services;

// Mengirim Windows Toast Notification resmi (Notification Center) lengkap dengan logo "K" KryonDesk,
// klik-untuk-fokus jendela, taskbar flash, dan pemutaran custom WAV dari memori via PlaySoundW.
public sealed class WindowsNotificationService : IDisposable
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;

    private const uint FlashwAll = 3;
    private const uint FlashwTimerNoFg = 12;
    private const int SwRestore = 9;

    private static readonly Lazy<IntPtr> CustomWavPointer = new(LoadEmbeddedNotificationWav);

    private readonly string _dataDirectory;
    private Action? _onActivated;
    private string? _logoFilePath;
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
        _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
    }

    public bool IsToastAvailable => _toastAvailable;

    public void Register(Action onActivated)
    {
        if (_disposed || _toastRegistered)
        {
            return;
        }

        _onActivated = onActivated;
        _logoFilePath = ExtractToastLogoFile();

        try
        {
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
            _toastRegistered = true;
            _toastAvailable = true;
        }
        catch
        {
            // Fallback senyap ke suara & taskbar flash bila WinRT Toast tidak tersedia
            _toastAvailable = false;
        }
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
                PlayCustomSound();
            }

            if (!isForeground)
            {
                FlashTaskbar(owner);
            }

            if (NotificationPolicyEvaluator.ShouldShowToast(settings, isForeground, forceTest))
            {
                ShowWindowsToast(title, message, kind, forceTest);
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
        _onActivated = null;

        if (_toastRegistered)
        {
            try
            {
                ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
            }
            catch { }
            _toastRegistered = false;
        }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        if (_disposed)
        {
            return;
        }

        _onActivated?.Invoke();
    }

    private void ShowWindowsToast(string title, string message, DesktopNotificationKind kind, bool forceTest)
    {
        if (!_toastAvailable)
        {
            return;
        }

        try
        {
            var safeTitle = NotificationPolicyEvaluator.NormalizeToastText(title, "KryonDesk", 120);
            var safeBody = NotificationPolicyEvaluator.NormalizeToastText(message, "Click to open KryonDesk.", 320);

            var builder = new ToastContentBuilder()
                .AddArgument("action", "focus")
                .AddArgument("kind", kind.ToString())
                .AddText(safeTitle)
                .AddText(safeBody)
                // Matikan suara default Windows agar tidak berbunyi ganda dengan custom WAV chime
                .AddAudio(new Uri("ms-winsoundevent:Notification.Default"), silent: true);

            if (string.IsNullOrWhiteSpace(_logoFilePath) || !File.Exists(_logoFilePath))
            {
                _logoFilePath = ExtractToastLogoFile();
            }

            if (!string.IsNullOrWhiteSpace(_logoFilePath) && File.Exists(_logoFilePath))
            {
                builder.AddAppLogoOverride(new Uri(_logoFilePath), ToastGenericAppLogoCrop.Default);
            }

            builder.Show(toast =>
            {
                toast.Tag = forceTest ? "kryondesk-test" : $"kryondesk-{kind}";
                toast.Group = "KryonDesk";
            });
        }
        catch
        {
            _toastAvailable = false;
        }
    }

    private string? ExtractToastLogoFile()
    {
        try
        {
            var uri = new Uri("avares://KryonDesk/Assets/appicon.png");
            if (!AssetLoader.Exists(uri))
            {
                return null;
            }

            Directory.CreateDirectory(_dataDirectory);
            var logoPath = Path.Combine(_dataDirectory, "appicon.png");
            using var src = AssetLoader.Open(uri);
            using var dst = File.Create(logoPath);
            src.CopyTo(dst);
            return logoPath;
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

    private static void PlayCustomSound()
    {
        try
        {
            var ptr = CustomWavPointer.Value;
            if (ptr != IntPtr.Zero)
            {
                PlaySoundW(ptr, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
            }
        }
        catch { }
    }

    private static IntPtr LoadEmbeddedNotificationWav()
    {
        try
        {
            var uri = new Uri("avares://KryonDesk/Assets/Sounds/notification.wav");
            if (!AssetLoader.Exists(uri))
            {
                return IntPtr.Zero;
            }

            using var stream = AssetLoader.Open(uri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            if (bytes.Length < 44)
            {
                return IntPtr.Zero;
            }

            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            return handle.AddrOfPinnedObject();
        }
        catch
        {
            return IntPtr.Zero;
        }
    }
}
