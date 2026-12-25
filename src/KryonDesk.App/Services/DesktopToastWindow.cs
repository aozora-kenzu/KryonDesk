using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KryonDesk.App.Controls;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Services;

// Jendela notifikasi desktop mengambang (borderless, Antigravity Dark OLED)
// 100% portable: tanpa Windows Registry, tanpa %AppData%, dan tanpa mencuri fokus jendela aktif.
internal sealed class DesktopToastWindow : Window
{
    private const double ToastWindowWidth = 384.0;
    private static readonly TimeSpan DefaultAutoDismissDelay = TimeSpan.FromSeconds(5.5);
    private static readonly TimeSpan HoverExitDismissDelay = TimeSpan.FromSeconds(2.5);

    private static readonly IBrush CardBgBrush = new ImmutableSolidColorBrush(Color.Parse("#16161a"));
    private static readonly IBrush CardBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#2f2f38"));
    private static readonly IBrush CardHoverBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#4b5563"));
    private static readonly IBrush LogoBgBrush = new ImmutableSolidColorBrush(Color.Parse("#141417"));
    private static readonly IBrush LogoBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#24242a"));
    private static readonly IBrush HoverSurfaceBrush = new ImmutableSolidColorBrush(Color.Parse("#1e1e24"));
    private static readonly IBrush PrimaryTextBrush = new ImmutableSolidColorBrush(Color.Parse("#f3f4f6"));
    private static readonly IBrush SecondaryTextBrush = new ImmutableSolidColorBrush(Color.Parse("#9a9aa6"));
    private static readonly IBrush MutedTextBrush = new ImmutableSolidColorBrush(Color.Parse("#666672"));

    private readonly Border _cardBorder;
    private readonly Button _closeButton;
    private readonly DispatcherTimer _dismissTimer;
    private readonly Action _onActivated;
    private readonly Action _onLayoutChanged;
    private bool _isClosing;

    public string ToastTag { get; }

    public DesktopToastWindow(
        string tag,
        string title,
        string message,
        DesktopNotificationKind kind,
        Bitmap? logoBitmap,
        Action onActivated,
        Action onLayoutChanged)
    {
        ToastTag = tag;
        _onActivated = onActivated;
        _onLayoutChanged = onLayoutChanged;

        var font = AppFontManager.CurrentFontFamily;
        var accentBrush = GetAccentBrush(kind);

        Title = "KryonDesk Notification";
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = ToastWindowWidth;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 220.0;
        FontFamily = font;

        // Kontainer logo in-memory (tanpa ekstrak file ke disk)
        Control logoVisual = logoBitmap is not null
            ? new Image
            {
                Source = logoBitmap,
                Width = 22,
                Height = 22,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
            : new SvgIcon
            {
                IconName = "bot",
                Width = 18,
                Height = 18,
                Foreground = accentBrush,
                PreserveExplicitColor = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

        var logoBox = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = LogoBgBrush,
            BorderBrush = LogoBorderBrush,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 10, 0),
            Child = logoVisual
        };

        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = accentBrush,
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = GetKindLabel(kind),
                    FontFamily = font,
                    FontSize = 10.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = accentBrush,
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = "KryonDesk",
                    FontFamily = font,
                    FontSize = 10.5,
                    Foreground = MutedTextBrush,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };

        var titleText = new TextBlock
        {
            Text = title,
            FontFamily = font,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryTextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var bodyText = new TextBlock
        {
            Text = message,
            FontFamily = font,
            FontSize = 11.5,
            Foreground = SecondaryTextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var hintText = new TextBlock
        {
            Text = "Click to open KryonDesk",
            FontFamily = font,
            FontSize = 10.0,
            Foreground = MutedTextBrush,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var textStack = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Children = { headerRow, titleText, bodyText, hintText }
        };

        _closeButton = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Focusable = false,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new SvgIcon
            {
                IconName = "close",
                Width = 12,
                Height = 12,
                Foreground = SecondaryTextBrush
            }
        };
        ToolTip.SetTip(_closeButton, "Dismiss");
        _closeButton.PointerEntered += (_, _) => _closeButton.Background = HoverSurfaceBrush;
        _closeButton.PointerExited += (_, _) => _closeButton.Background = Brushes.Transparent;
        _closeButton.Click += OnCloseButtonClick;

        var contentGrid = new Grid
        {
            Margin = new Thickness(12, 10, 10, 10),
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto")
        };
        Grid.SetColumn(logoBox, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(_closeButton, 2);
        contentGrid.Children.Add(logoBox);
        contentGrid.Children.Add(textStack);
        contentGrid.Children.Add(_closeButton);

        var accentBar = new Border
        {
            Width = 3,
            Background = accentBrush,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var rootGrid = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("3,*")
        };
        Grid.SetColumn(accentBar, 0);
        Grid.SetColumn(contentGrid, 1);
        rootGrid.Children.Add(accentBar);
        rootGrid.Children.Add(contentGrid);

        _cardBorder = new Border
        {
            Background = CardBgBrush,
            BorderBrush = CardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Margin = new Thickness(12, 8, 12, 12),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 8,
                Blur = 20,
                Spread = 0,
                Color = Color.FromArgb(180, 0, 0, 0)
            }),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = rootGrid
        };

        _cardBorder.PointerPressed += OnCardPointerPressed;
        _cardBorder.PointerEntered += OnCardPointerEntered;
        _cardBorder.PointerExited += OnCardPointerExited;

        Content = _cardBorder;

        _dismissTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = DefaultAutoDismissDelay
        };
        _dismissTimer.Tick += (_, _) => Dismiss();

        Opened += (_, _) =>
        {
            _onLayoutChanged();
            if (!_isClosing)
            {
                _dismissTimer.Start();
            }
        };

        SizeChanged += (_, _) =>
        {
            if (!_isClosing)
            {
                _onLayoutChanged();
            }
        };
    }

    public double EffectiveHeightDip
        => Bounds.Height > 1 ? Bounds.Height : (DesiredSize.Height > 1 ? DesiredSize.Height : 108.0);

    public void UpdatePosition(Window owner, double bottomOffsetDip)
    {
        if (_isClosing)
        {
            return;
        }

        try
        {
            Avalonia.Platform.Screen? screen = null;
            try
            {
                screen = owner.Screens.ScreenFromWindow(owner);
            }
            catch { }

            screen ??= Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen is null)
            {
                return;
            }

            var workArea = screen.WorkingArea;
            var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;

            var widthDip = Bounds.Width > 1 ? Bounds.Width : Width;
            var heightDip = EffectiveHeightDip;

            var widthPx = (int)Math.Round(widthDip * scaling);
            var heightPx = (int)Math.Round(heightDip * scaling);
            var edgeMarginPx = (int)Math.Round(6.0 * scaling);
            var offsetPx = (int)Math.Round(bottomOffsetDip * scaling);

            var right = workArea.X + workArea.Width;
            var bottom = workArea.Y + workArea.Height;

            var x = Math.Max(workArea.X, right - widthPx - edgeMarginPx);
            var y = Math.Max(workArea.Y, bottom - heightPx - edgeMarginPx - offsetPx);
            Position = new PixelPoint(x, y);
        }
        catch
        {
            // Abaikan error query monitor saat transisi layar / RDP
        }
    }

    public void Dismiss()
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        _dismissTimer.Stop();

        try
        {
            Close();
        }
        catch
        {
            // Abaikan jika jendela sudah tertutup
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        _dismissTimer.Stop();
        base.OnClosed(e);
    }

    private void OnCloseButtonClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Dismiss();
    }

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Jangan aktifkan jendela utama saat klik berasal dari tombol close
        if (e.Source is Visual visual &&
            (ReferenceEquals(visual, _closeButton) || ReferenceEquals(visual.FindAncestorOfType<Button>(), _closeButton)))
        {
            return;
        }

        e.Handled = true;
        Dismiss();
        _onActivated();
    }

    private void OnCardPointerEntered(object? sender, PointerEventArgs e)
    {
        if (_isClosing) return;
        _dismissTimer.Stop();
        _cardBorder.BorderBrush = CardHoverBorderBrush;
    }

    private void OnCardPointerExited(object? sender, PointerEventArgs e)
    {
        if (_isClosing) return;
        _cardBorder.BorderBrush = CardBorderBrush;
        _dismissTimer.Interval = HoverExitDismissDelay;
        _dismissTimer.Start();
    }

    private static IBrush GetAccentBrush(DesktopNotificationKind kind) => kind switch
    {
        DesktopNotificationKind.AgentCompleted => new ImmutableSolidColorBrush(Color.Parse("#34d399")),
        DesktopNotificationKind.ApprovalRequired => new ImmutableSolidColorBrush(Color.Parse("#fbbf24")),
        DesktopNotificationKind.AutomationCompleted => new ImmutableSolidColorBrush(Color.Parse("#a78bfa")),
        _ => new ImmutableSolidColorBrush(Color.Parse("#60a5fa"))
    };

    private static string GetKindLabel(DesktopNotificationKind kind) => kind switch
    {
        DesktopNotificationKind.AgentCompleted => "Completed",
        DesktopNotificationKind.ApprovalRequired => "Approval Required",
        DesktopNotificationKind.AutomationCompleted => "Automation",
        _ => "Notification"
    };
}
