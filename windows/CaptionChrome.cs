using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Wpf = System.Windows;
using Media = System.Windows.Media;

namespace LiveCaptions;

sealed partial class CaptionsWindow
{
    private const double CaptionCornerRadius = 12;
    private readonly Border hoverOutline = new()
    {
        CornerRadius = new CornerRadius(CaptionCornerRadius),
        BorderThickness = new Thickness(1),
        BorderBrush = Brush(11, 22, 32),
        Child = new Border
        {
            CornerRadius = new CornerRadius(CaptionCornerRadius - 1),
            BorderThickness = new Thickness(2),
            BorderBrush = Brush(81, 218, 246),
        },
        IsHitTestVisible = false,
        Opacity = 0,
    };
    private readonly Popup sourceBadge = new()
    {
        AllowsTransparency = true,
        StaysOpen = true,
        IsHitTestVisible = false,
        Focusable = false,
        Placement = PlacementMode.Custom,
        PopupAnimation = PopupAnimation.Fade,
    };
    private readonly TextBlock sourceBadgeText = new()
    {
        Foreground = Media.Brushes.White,
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = 400,
    };

    private void ConfigureCaptionChrome(Grid frame)
    {
        // A layered window forwards mouse input through pixels with zero alpha.
        frame.Background = new Media.SolidColorBrush(Media.Color.FromArgb(1, 12, 14, 18));
        var clip = new Media.RectangleGeometry { RadiusX = CaptionCornerRadius, RadiusY = CaptionCornerRadius };
        frame.Clip = clip;
        frame.SizeChanged += (_, change) => clip.Rect = new Wpf.Rect(change.NewSize);
        frame.Children.Add(hoverOutline);
        frame.MouseEnter += (_, _) => SetCaptionHover(true);
        frame.MouseLeave += (_, _) => SetCaptionHover(false);

        sourceBadge.Child = new Border
        {
            Child = sourceBadgeText,
            CornerRadius = new CornerRadius(8),
            Background = Brush(14, 25, 38),
            BorderBrush = Brush(81, 218, 246),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
        };
        sourceBadge.PlacementTarget = frame;
        sourceBadge.CustomPopupPlacementCallback = (popup, _, offset) =>
        [
            new(new Wpf.Point(10 + offset.X, -popup.Height - 6 + offset.Y), PopupPrimaryAxis.Horizontal),
            new(new Wpf.Point(10 + offset.X, 5 + offset.Y), PopupPrimaryAxis.Horizontal)
        ];
        UpdateSourceBadge();

        contextMenu.PlacementTarget = frame;
        contextMenu.Placement = PlacementMode.Custom;
        ContextMenuService.SetPlacement(frame, PlacementMode.Custom);
        contextMenu.CustomPopupPlacementCallback = (size, target, offset) => PlaceMenuAtSide(frame, size, target, offset);
        frame.ContextMenuOpening += (_, _) => BuildMenu();
        frame.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.ChangedButton != MouseButton.Right) return;
            e.Handled = true;
            BuildMenu();
            contextMenu.IsOpen = true;
        }), handledEventsToo: true);
    }

    private void SetCaptionHover(bool inside)
    {
        double opacity = inside ? 1 : 0;
        hoverOutline.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(110)));
        if (inside) UpdateSourceBadge();
        sourceBadge.IsOpen = inside && IsVisible;
    }

    private void UpdateSourceBadge()
    {
        string label = L(Modes.First(option => option.Mode == Mode).Label);
        if (!string.IsNullOrWhiteSpace(selectionLabel)) label += " · " + selectionLabel;
        sourceBadgeText.Text = string.Format(L("Audio source · {0}"), label);
    }

    private static CustomPopupPlacement[] PlaceMenuAtSide(
        FrameworkElement anchor, Wpf.Size popup, Wpf.Size target, Wpf.Point offset)
    {
        Wpf.Point origin = anchor.PointToScreen(new Wpf.Point());
        var center = new System.Drawing.Point((int)(origin.X + target.Width / 2), (int)(origin.Y + target.Height / 2));
        var screen = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;
        double x = MenuOffset(popup.Width, target.Width, screen.Left - origin.X, screen.Right - origin.X, offset.X);
        return [new(new Wpf.Point(x, offset.Y), PopupPrimaryAxis.Vertical)];
    }

    private static double MenuOffset(double popupWidth, double targetWidth, double leftLimit, double rightLimit, double offset)
    {
        double maxLeft = rightLimit - popupWidth;
        double right = targetWidth + offset;
        double left = -popupWidth + offset;
        if (right <= maxLeft) return right;
        if (left >= leftLimit) return left;
        return Math.Max(leftLimit, maxLeft);
    }

    private static void AddApplicationIcon(MenuItem item, Choice choice)
    {
        var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        header.Children.Add(new Image
        {
            Source = ApplicationIcon(choice.ProcessId),
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(new TextBlock { Text = choice.Label, VerticalAlignment = VerticalAlignment.Center });
        item.Header = header;
        AutomationProperties.SetName(item, choice.Label);
    }

    private static BitmapSource ApplicationIcon(uint? processId)
    {
        if (processId is uint pid)
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                if (process.MainModule?.FileName is string path)
                {
                    using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                    if (icon is not null) return IconImage(icon);
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception
                or IOException or NotSupportedException or UnauthorizedAccessException) { }
        }
        return IconImage(System.Drawing.SystemIcons.Application);
    }

    private static BitmapSource IconImage(System.Drawing.Icon icon)
    {
        var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
        image.Freeze();
        return image;
    }

    private void CheckCaptionChrome()
    {
        if (surface.CornerRadius.TopLeft != CaptionCornerRadius ||
            Content is not Grid { Clip: Media.RectangleGeometry clip, Background: Media.SolidColorBrush hitBrush } ||
            clip.RadiusX != CaptionCornerRadius || hitBrush.Color.A != 1 ||
            hoverOutline.IsHitTestVisible || hoverOutline.Opacity != 0 || sourceBadge.IsOpen)
            throw new InvalidOperationException("The rounded caption strip or the hover controls did not initialize.");

        var menu = contextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Audio source"));
        if (menu.Items[0] is not MenuItem { Header: "All local apps and browser audio", IsChecked: true } ||
            menu.Items[^1] is not MenuItem { Header: "All microphones and playback", IsChecked: false } ||
            sourceBadgeText.Text != "Audio source · All local apps and browser audio")
            throw new InvalidOperationException("Playback must be the default source and appear first.");

        var app = new MenuItem { IsCheckable = true, IsChecked = true };
        AddApplicationIcon(app, new Choice("sample", "sample.exe", (uint)Environment.ProcessId));
        if (app.Header is not StackPanel header || header.Children[0] is not Image { Source: not null } ||
            header.Children[1] is not TextBlock { Text: "sample.exe" } || !app.IsChecked)
            throw new InvalidOperationException("The selected app's icon and checkmark must both be visible.");

        SwitchSourceAsync(CaptureMode.OneApplication, "sample", "sample.exe").GetAwaiter().GetResult();
        if (sourceBadgeText.Text != "Audio source · One local app · sample.exe")
            throw new InvalidOperationException("The hover label did not follow the selected app.");
        SwitchSourceAsync(CaptureMode.AllPlayback, null).GetAwaiter().GetResult();
    }
}
