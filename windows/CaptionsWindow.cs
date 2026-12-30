using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;

namespace LiveCaptions;

sealed partial class CaptionsWindow : Window
{
    private static readonly (CaptureMode Mode, string Label)[] Modes =
    [
        (CaptureMode.AllPlayback, "All local apps and browser audio"),
        (CaptureMode.OneMicrophone, "One microphone"),
        (CaptureMode.AllMicrophones, "All microphones"),
        (CaptureMode.OneApplication, "One local app"),
        (CaptureMode.AllApplications, "All local apps"),
        (CaptureMode.OneTab, "One browser tab"),
        (CaptureMode.AllBrowsers, "All browser audio"),
        (CaptureMode.Everything, "All microphones and playback"),
    ];
    private static readonly (string Label, Media.Color Color)[] Backgrounds =
    [
        ("Black", Media.Color.FromRgb(12, 14, 18)),
        ("Gray", Media.Color.FromRgb(77, 80, 88)),
        ("White", Media.Colors.White),
    ];
    private static readonly (CaptionWidth Preset, double Width)[] Widths =
    [
        (CaptionWidth.Narrow, 640),
        (CaptionWidth.Standard, 1060),
        (CaptionWidth.Wide, 1500),
    ];
    private readonly Border surface = new() { Padding = new Thickness(10, 3, 10, 3), CornerRadius = new CornerRadius(CaptionCornerRadius) };
    private readonly Media.SolidColorBrush backgroundBrush = new();
    private readonly StackPanel lyrics = new();
    private readonly ScrollViewer viewport = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        CanContentScroll = false,
        Focusable = false,
    };
    private readonly ContextMenu contextMenu = new();
    private readonly List<CaptionEntry> history = [];
    private readonly Dictionary<long, CaptionEntry> linesById = [];
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(90),
    };
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim speakerModeUpdates = new(1);
    private readonly Wpf.Rect workArea;
    private readonly string settingsPath;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CaptureSession? session;
    private Process? modelProcess;
    private Process? speakerProcess;
    private Uri? baseUri;
    private CaptureMode Mode { get; set; } = CaptureMode.AllPlayback;
    private string? selection;
    private string? selectionLabel;
    private bool modelReady;
    private bool showTranslation = true;
    private bool distinguishSpeakers = true;
    private bool expanded;
    private bool opened;
    private bool scrollPending;
    private int backgroundIndex;
    private double backgroundTransparency;
    private int sourceSwitch;
    private double fontPoints = 24;
    private int? fullRows;
    private int? compactRows;
    private int? compactTranslationRows;
    private CaptionWidth? widthPreset;
    private double RowHeight => Math.Ceiling(fontPoints * 96 / 72 * 1.22);
    private double CaptionPadding => surface.Padding.Top + surface.Padding.Bottom;
    private int MinimumRows => showTranslation ? 2 : 1;
    private int VisibleLines => Math.Clamp(
        expanded ? fullRows ?? 10 : showTranslation ? compactTranslationRows ?? 6 : compactRows ?? 3,
        MinimumRows, 100);
    private string captureStatus = "Loading local models…";
    private Media.Brush originalColor = Media.Brushes.WhiteSmoke;
    private Media.Brush translationColor = Media.Brushes.Aquamarine;
    private static readonly Media.Brush[] DarkSpeakerColors =
    [
        Brush(159, 223, 255), Brush(255, 201, 139), Brush(188, 244, 164), Brush(232, 193, 255),
        Brush(255, 178, 201), Brush(249, 234, 145), Brush(160, 234, 216), Brush(191, 198, 255)
    ];
    private static readonly Media.Brush[] LightSpeakerColors =
    [
        Brush(0, 91, 135), Brush(139, 67, 0), Brush(49, 105, 24), Brush(103, 55, 151),
        Brush(149, 38, 81), Brush(119, 92, 0), Brush(0, 100, 85), Brush(63, 72, 153)
    ];

    private sealed class CaptionEntry(string original, int? speaker)
    {
        public string Original { get; set; } = original;
        public int? Speaker { get; set; } = speaker;
        public string Translation { get; set; } = "";
        public TextBlock? OriginalLine { get; set; }
        public TextBlock? TranslationLine { get; set; }
    }

    private sealed class CaptureSession
    {
        public required CaptureMode Mode { get; init; }
        public string? Selection { get; init; }
        public AudioCapture Audio { get; } = new();
        public CancellationTokenSource StopCapture { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<CapturedAudio> Queue { get; }
        public Channel<CaptionPreview> PreviewQueue { get; }
        public int Skipped;
        public string? Error;

        public CaptureSession()
        {
            Queue = Channel.CreateBounded<CapturedAudio>(new BoundedChannelOptions(3)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            }, _ => Interlocked.Increment(ref Skipped));
            PreviewQueue = Channel.CreateBounded<CaptionPreview>(new BoundedChannelOptions(5)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            });
        }
    }

    public CaptionsWindow(bool testMode = false, string? settingsFile = null)
    {
        workArea = SystemParameters.WorkArea;
        settingsPath = settingsFile ?? Path.Combine(AppContext.BaseDirectory, "settings.json");
        var saved = testMode && settingsFile is null ? new CaptionSettings() : CaptionSettings.Load(settingsPath);
        Title = "VoiceBridge";
        language = saved.Language == "zh-CN" ? "zh-CN" : "en";
        captureStatus = L("Loading local models…");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Media.Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = saved.Topmost;
        expanded = saved.FullText;
        showTranslation = saved.ShowTranslation;
        distinguishSpeakers = saved.DistinguishSpeakers;
        fontPoints = double.IsFinite(saved.FontPoints) ? Math.Clamp(saved.FontPoints, 12, 60) : 24;
        backgroundIndex = saved.BackgroundIndex is >= 0 and < 3 ? saved.BackgroundIndex : 0;
        backgroundTransparency = saved.BackgroundTransparency is double transparency && double.IsFinite(transparency)
            ? Math.Clamp(transparency, 0, 100)
            : saved.BackgroundIndex switch { 3 => 100, 4 => 100 * (255 - 162) / 255.0, _ => 0 };
        fullRows = saved.FullRows;
        compactRows = saved.CompactRows;
        compactTranslationRows = saved.CompactTranslationRows;
        viewport.VerticalScrollBarVisibility = expanded ? ScrollBarVisibility.Visible : ScrollBarVisibility.Hidden;
        WindowStartupLocation = WindowStartupLocation.Manual;
        double standardWidth = Math.Min(workArea.Width - 32, 1060);
        Width = saved.Width is double width && double.IsFinite(width) ? Math.Clamp(width, 300, 5000) : standardWidth;
        widthPreset = Widths.Any(option => option.Preset == saved.WidthPreset) ? saved.WidthPreset :
            Width == standardWidth ? CaptionWidth.Standard :
            Widths.Where(option => Math.Abs(option.Width - Width) < 0.5).Select(option => (CaptionWidth?)option.Preset).FirstOrDefault();
        SetDisplayHeight();
        Left = saved.Left is double left && double.IsFinite(left) ? left : workArea.Left + (workArea.Width - Width) / 2;
        Top = saved.Top is double top && double.IsFinite(top) ? top : workArea.Bottom - Height - 36;

        viewport.Content = lyrics;
        viewport.PreviewMouseWheel += (_, e) => { if (!expanded) e.Handled = true; };
        surface.Child = viewport;
        surface.Background = backgroundBrush;
        var frame = new Grid { ContextMenu = contextMenu };
        frame.Children.Add(surface);
        frame.Children.Add(CreateResizeEdge(topEdge: true));
        frame.Children.Add(CreateResizeEdge(topEdge: false));
        ConfigureCaptionChrome(frame);
        surface.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            sourceBadge.IsOpen = false;
            DragMove();
            SetCaptionHover(frame.IsMouseOver);
        };
        Content = frame;
        ApplyBackground();
        BuildMenu();
        saveTimer.Tick += (_, _) =>
        {
            saveTimer.Stop();
            SaveSettings();
        };
        LocationChanged += (_, _) => QueueSettingsSave();
        if (!testMode)
            Loaded += async (_, _) =>
            {
                opened = true;
                FitToScreen();
                await StartModelAsync();
            };
        Closing += OnClosing;
    }

    private long nextRevealTime;

    internal bool Reveal()
    {
        if (shutdown.IsCancellationRequested || !IsLoaded) return false;
        long now = Environment.TickCount64;
        if (now < nextRevealTime && IsVisible && WindowState != WindowState.Minimized) return true;
        nextRevealTime = now + 250;

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        if (Activate()) return true;

        // When Windows does not grant foreground focus, raise just this window in its own Z-order band.
        bool wasTopmost = Topmost;
        Topmost = !wasTopmost;
        Topmost = wasTopmost;
        return true;
    }

    private Thumb CreateResizeEdge(bool topEdge)
    {
        var template = new ControlTemplate(typeof(Thumb));
        var hitArea = new FrameworkElementFactory(typeof(Border));
        hitArea.SetValue(Border.BackgroundProperty, new Media.SolidColorBrush(Media.Color.FromArgb(1, 0, 0, 0)));
        template.VisualTree = hitArea;
        var edge = new Thumb
        {
            Height = 7,
            Cursor = Cursors.SizeNS,
            Focusable = false,
            IsTabStop = false,
            VerticalAlignment = topEdge ? VerticalAlignment.Top : VerticalAlignment.Bottom,
            Template = template,
        };
        double startTop = 0, startHeight = 0, startY = 0, scale = 1;
        bool follow = false;
        Wpf.Rect screen = default;
        edge.DragStarted += (_, _) =>
        {
            sourceBadge.IsOpen = false;
            startTop = Top;
            startHeight = Height;
            startY = PointToScreen(Mouse.GetPosition(this)).Y;
            scale = Media.VisualTreeHelper.GetDpi(this).DpiScaleY;
            screen = GetWorkingArea();
            follow = IsFollowing;
        };
        edge.DragDelta += (_, _) =>
        {
            double delta = (PointToScreen(Mouse.GetPosition(this)).Y - startY) / scale;
            ResizeFromEdge(startTop, startHeight, delta, topEdge, screen);
            if (follow) FollowLatest();
        };
        edge.DragCompleted += (_, _) =>
        {
            SetCaptionHover(IsMouseOver);
            QueueSettingsSave();
        };
        return edge;
    }

    private void ResizeFromEdge(double startTop, double startHeight, double delta, bool topEdge, Wpf.Rect screen)
    {
        double startBottom = startTop + startHeight;
        double available = topEdge ? startBottom - screen.Top - 4 : screen.Bottom - startTop - 4;
        int maximum = Math.Clamp((int)Math.Floor((available - CaptionPadding) / RowHeight), 1, 100);
        int requested = (int)Math.Round((startHeight + (topEdge ? -delta : delta) - CaptionPadding) / RowHeight);
        int rows = Math.Clamp(requested, Math.Min(MinimumRows, maximum), maximum);
        if (Math.Abs(Height - (rows * RowHeight + CaptionPadding)) < 0.5) return;
        if (expanded) fullRows = rows;
        else if (showTranslation) compactTranslationRows = rows;
        else compactRows = rows;
        Height = rows * RowHeight + CaptionPadding;
        if (topEdge) Top = startBottom - Height;
    }

    private static MenuItem ActionItem(string label, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = label, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuItem ToggleItem(string label, bool value, Action action)
    {
        var item = ActionItem(label, action);
        item.IsCheckable = true;
        item.IsChecked = value;
        return item;
    }

    private sealed class SideMenuItem : MenuItem
    {
        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (GetTemplateChild("PART_Popup") is not Popup popup) return;
            popup.PlacementTarget = this;
            popup.Placement = PlacementMode.Custom;
            popup.CustomPopupPlacementCallback = (size, target, offset) => PlaceMenuAtSide(this, size, target, offset);
        }
    }

    private void BuildMenu()
    {
        contextMenu.Items.Clear();
        var status = new MenuItem
        {
            Header = new TextBlock { Text = captureStatus, MaxWidth = 248, TextTrimming = TextTrimming.CharacterEllipsis },
            ToolTip = captureStatus,
            IsEnabled = false,
        };
        ToolTipService.SetShowOnDisabled(status, true);
        contextMenu.Items.Add(status);
        contextMenu.Items.Add(ActionItem(L("Start captions"), () => _ = StartCaptureAsync(), modelReady && session is null));
        contextMenu.Items.Add(ActionItem(L("Stop captions"), () => session?.StopCapture.Cancel(),
            session is not null && !session.StopCapture.IsCancellationRequested));
        var audio = Submenu(L("Audio source"));
        foreach (var (mode, label) in Modes)
        {
            if (mode is CaptureMode.OneMicrophone or CaptureMode.OneApplication)
            {
                var deviceMenu = Submenu(L(label));
                deviceMenu.SubmenuOpened += (_, _) => BuildChoices(deviceMenu, mode);
                deviceMenu.Items.Add(new MenuItem { Header = L("Finding audio sources…"), IsEnabled = false });
                audio.Items.Add(deviceMenu);
            }
            else audio.Items.Add(ToggleItem(L(label), Mode == mode, () => _ = SwitchSourceAsync(mode, null)));
        }
        contextMenu.Items.Add(audio);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(ToggleItem(L("Show translation"), showTranslation, ToggleTranslation));
        contextMenu.Items.Add(ToggleItem(L("Distinguish speakers"), distinguishSpeakers, ToggleSpeakers));
        contextMenu.Items.Add(ToggleItem(L("Always on top"), Topmost, () =>
        {
            Topmost = !Topmost;
            QueueSettingsSave();
        }));
        var displayMode = Submenu(L("Display mode"));
        displayMode.Items.Add(ToggleItem(L("Compact"), !expanded, () => SetExpanded(false)));
        displayMode.Items.Add(ToggleItem(L("Full history"), expanded, () => SetExpanded(true)));
        contextMenu.Items.Add(displayMode);

        var font = Submenu(string.Format(L("Font size ({0:0})"), fontPoints));
        font.Items.Add(ActionItem(L("Increase"), () => ChangeFont(fontPoints + 2), fontPoints < 60));
        font.Items.Add(ActionItem(L("Decrease"), () => ChangeFont(fontPoints - 2), fontPoints > 12));
        font.Items.Add(ActionItem(L("Restore default"), () => ChangeFont(24)));
        contextMenu.Items.Add(font);

        var width = Submenu(L("Caption width"));
        foreach (var option in Widths)
            width.Items.Add(ToggleItem(L(option.Preset.ToString()), widthPreset == option.Preset,
                () => ChangeWidth(option.Preset, option.Width)));
        if (widthPreset is null)
            width.Items.Add(new MenuItem
            {
                Header = string.Format(L("Custom ({0:0})"), Width),
                IsCheckable = true,
                IsChecked = true,
                IsEnabled = false,
            });
        contextMenu.Items.Add(width);

        var background = Submenu(L("Background"));
        for (int index = 0; index < Backgrounds.Length; index++)
        {
            int target = index;
            background.Items.Add(ToggleItem(L(Backgrounds[index].Label), backgroundIndex == index, () =>
            {
                backgroundIndex = target;
                ApplyBackground();
                QueueSettingsSave();
            }));
        }
        contextMenu.Items.Add(background);
        contextMenu.Items.Add(CreateTransparencyItem());
        var languages = Submenu(L("Language"));
        languages.Items.Add(ToggleItem("English", language == "en", () => SetLanguage("en")));
        languages.Items.Add(ToggleItem("简体中文", language == "zh-CN", () => SetLanguage("zh-CN")));
        contextMenu.Items.Add(languages);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(ActionItem(L("Save transcript…"), SaveTranscript, history.Count > 0));
        contextMenu.Items.Add(ActionItem(L("Close"), Close));
    }

    private void SaveTranscript()
    {
        var text = FormatTranscript();
        if (text.Length == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L("Save transcript"),
            FileName = $"VoiceBridge-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = L("Text files (*.txt)|*.txt|All files (*.*)|*.*"),
            DefaultExt = ".txt",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            WriteTranscript(dialog.FileName, text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, L("Could not save the transcript.") + Environment.NewLine + error.Message,
                L("Save transcript"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string FormatTranscript() => string.Join(Environment.NewLine + Environment.NewLine, history.Select(entry =>
        entry.Translation.Length == 0 ? entry.Original : entry.Original + Environment.NewLine + entry.Translation));

    private static void WriteTranscript(string path, string text) => File.WriteAllText(path, text, Encoding.UTF8);

    private MenuItem CreateTransparencyItem()
    {
        var value = new TextBlock
        {
            Text = $"{backgroundTransparency:0}%",
            Width = 42,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
        };
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = backgroundTransparency,
            SmallChange = 1,
            LargeChange = 10,
            IsMoveToPointEnabled = true,
            IsSnapToTickEnabled = false,
            Width = 148,
            Margin = new Thickness(12, 0, 0, 0),
            ToolTip = L("0% opaque · 100% transparent"),
            Style = (Style)contextMenu.FindResource("CaptionTransparencySlider"),
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, L("Background transparency"));
        slider.ValueChanged += (_, change) =>
        {
            backgroundTransparency = change.NewValue;
            value.Text = $"{backgroundTransparency:0}%";
            ApplyBackgroundTransparency();
            QueueSettingsSave();
        };
        var row = new StackPanel { Orientation = Controls.Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = L("Transparency"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(slider);
        row.Children.Add(value);
        return new MenuItem { Name = "BackgroundTransparency", Header = row, StaysOpenOnClick = true };
    }

    private void BuildChoices(MenuItem parent, CaptureMode mode)
    {
        parent.Items.Clear();
        try
        {
            Choice[] choices = AudioCapture.Choices(mode);
            foreach (var choice in choices)
            {
                var item = ToggleItem(choice.Label, Mode == mode && selection == choice.Id,
                    () => _ = SwitchSourceAsync(mode, choice.Id, choice.Label));
                if (mode == CaptureMode.OneApplication) AddApplicationIcon(item, choice);
                parent.Items.Add(item);
            }
            if (choices.Length == 0) parent.Items.Add(new MenuItem
            {
                Header = mode == CaptureMode.OneApplication ? L("Start playing audio in the target app first") : L("No microphone is available"),
                IsEnabled = false,
            });
        }
        catch (Exception error)
        {
            parent.Items.Add(new MenuItem { Header = L("Could not list audio sources: ") + error.Message, IsEnabled = false });
        }
    }

    private async Task SwitchSourceAsync(CaptureMode mode, string? source, string? label = null)
    {
        if (mode == Mode && selection == source && session is not null) return;
        var change = ++sourceSwitch;
        Mode = mode;
        selection = source;
        selectionLabel = label;
        UpdateSourceBadge();
        if (session is CaptureSession current)
        {
            current.StopCapture.Cancel();
            await current.Completion.Task;
        }
        if (change == sourceSwitch && !shutdown.IsCancellationRequested) await StartCaptureAsync();
    }

    private void ToggleTranslation()
    {
        showTranslation = !showTranslation;
        SetDisplayHeight();
        RebuildLyrics();
        QueueSettingsSave();
    }

    private void ToggleSpeakers()
    {
        distinguishSpeakers = !distinguishSpeakers;
        RecolorLyrics();
        QueueSettingsSave();
        if (modelReady) _ = UpdateSpeakerModeAsync();
    }

    private void SetExpanded(bool value)
    {
        if (expanded == value) return;
        expanded = value;
        viewport.VerticalScrollBarVisibility = expanded ? ScrollBarVisibility.Visible : ScrollBarVisibility.Hidden;
        SetDisplayHeight();
        FollowLatest();
        QueueSettingsSave();
    }

    private void ChangeFont(double value)
    {
        fontPoints = Math.Clamp(value, 12, 60);
        SetDisplayHeight();
        RebuildLyrics();
        QueueSettingsSave();
    }

    private void ChangeWidth(CaptionWidth preset, double width)
    {
        double center = Left + Width / 2;
        var screen = GetWorkingArea();
        widthPreset = preset;
        Width = Math.Min(width, screen.Width - 8);
        Left = Math.Clamp(center - Width / 2, screen.Left + 4, screen.Right - Width - 4);
        FollowLatest();
        QueueSettingsSave();
    }

    private Wpf.Rect GetWorkingArea()
    {
        if (!opened) return workArea;
        Wpf.Point point = PointToScreen(new Wpf.Point(ActualWidth / 2, ActualHeight / 2));
        var screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point((int)point.X, (int)point.Y)).WorkingArea;
        var topLeft = PointFromScreen(new Wpf.Point(screen.Left, screen.Top));
        var bottomRight = PointFromScreen(new Wpf.Point(screen.Right, screen.Bottom));
        return new Wpf.Rect(topLeft.X + Left, topLeft.Y + Top,
            bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
    }

    private void SetDisplayHeight()
    {
        double bottom = Top + Height;
        Height = VisibleLines * RowHeight + CaptionPadding;
        if (!opened) return;
        var screen = GetWorkingArea();
        Height = Math.Min(Height, screen.Height - 8);
        Top = Math.Clamp(bottom - Height, screen.Top + 4, screen.Bottom - Height - 4);
    }

    private void FitToScreen()
    {
        var screen = GetWorkingArea();
        double width = widthPreset is CaptionWidth preset ? Widths.First(option => option.Preset == preset).Width : Width;
        Width = Math.Min(width, screen.Width - 8);
        Height = Math.Min(Height, screen.Height - 8);
        Left = Math.Clamp(Left, screen.Left + 4, screen.Right - Width - 4);
        Top = Math.Clamp(Top, screen.Top + 4, screen.Bottom - Height - 4);
    }

    private void QueueSettingsSave()
    {
        if (!opened || shutdown.IsCancellationRequested) return;
        saveTimer.Stop();
        saveTimer.Start();
    }

    private void SaveSettings()
    {
        var settings = new CaptionSettings
        {
            FullText = expanded,
            Topmost = Topmost,
            ShowTranslation = showTranslation,
            DistinguishSpeakers = distinguishSpeakers,
            FontPoints = fontPoints,
            BackgroundIndex = backgroundIndex,
            BackgroundTransparency = backgroundTransparency,
            Language = language,
            Left = Left,
            Top = Top,
            Width = Width,
            WidthPreset = widthPreset,
            FullRows = fullRows,
            CompactRows = compactRows,
            CompactTranslationRows = compactTranslationRows,
        };
        if (!settings.Save(settingsPath)) captureStatus = L("Could not save settings. The application folder must be writable.");
    }

    private void ApplyBackground()
    {
        ApplyBackgroundTransparency();
        originalColor = backgroundIndex == 2 ? Brush(22, 29, 40) : Media.Brushes.WhiteSmoke;
        translationColor = backgroundIndex == 2 ? Brush(0, 93, 76) : Brush(149, 232, 214);
        RecolorLyrics();
    }

    private void ApplyBackgroundTransparency()
    {
        var color = Backgrounds[backgroundIndex].Color;
        byte alpha = (byte)Math.Round(255 * (1 - backgroundTransparency / 100));
        backgroundBrush.Color = Media.Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private void RecolorLyrics()
    {
        foreach (var child in lyrics.Children.OfType<TextBlock>())
            if (child.Tag is ValueTuple<bool, int?> line) child.Foreground = LineColor(line.Item1, line.Item2);
    }

    private static Media.SolidColorBrush Brush(byte red, byte green, byte blue) =>
        new(Media.Color.FromRgb(red, green, blue));

    private Media.Brush LineColor(bool translated, int? speaker)
    {
        if (!distinguishSpeakers || speaker is not int id || id < 1)
            return translated ? translationColor : originalColor;
        var palette = backgroundIndex == 2 ? LightSpeakerColors : DarkSpeakerColors;
        return palette[(id - 1) % palette.Length];
    }

    private TextBlock CreateLine(string text, bool translated, int? speaker) => new()
    {
        Text = text,
        Tag = (translated, speaker),
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        LineHeight = RowHeight,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        FontSize = fontPoints * 96 / 72,
        FontFamily = new Media.FontFamily("Microsoft YaHei UI"),
        Foreground = LineColor(translated, speaker),
    };

    private bool IsFollowing => !expanded || scrollPending || viewport.ScrollableHeight - viewport.VerticalOffset < RowHeight / 2;

    private void AddOriginal(string? text, int? speaker = null, long? lineId = null)
    {
        if (shutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(text)) return;
        bool follow = IsFollowing;
        if (lineId is long id && linesById.TryGetValue(id, out var current))
        {
            current.Original = text.Trim();
            current.Speaker = speaker;
            current.OriginalLine!.Text = current.Original;
            PaintLine(current.OriginalLine, false, speaker);
            if (current.TranslationLine is not null) PaintLine(current.TranslationLine, true, speaker);
        }
        else
        {
            var created = new CaptionEntry(text.Trim(), speaker);
            history.Add(created);
            if (lineId is long newId) linesById.Add(newId, created);
            created.OriginalLine = CreateLine(created.Original, false, speaker);
            lyrics.Children.Add(created.OriginalLine);
        }
        if (follow) FollowLatest();
    }

    private void PaintLine(TextBlock line, bool translated, int? speaker)
    {
        line.Tag = (translated, speaker);
        line.Foreground = LineColor(translated, speaker);
    }

    private void AddTranslation(string? text, long? lineId = null)
    {
        if (shutdown.IsCancellationRequested || history.Count == 0 || string.IsNullOrWhiteSpace(text)) return;
        CaptionEntry? entry = lineId is long id ? linesById.GetValueOrDefault(id) : history[^1];
        if (entry is null) return;
        bool follow = IsFollowing;
        entry.Translation = text.Trim();
        if (!showTranslation) return;
        if (entry.TranslationLine is TextBlock translation) translation.Text = entry.Translation;
        else
        {
            entry.TranslationLine = CreateLine(entry.Translation, true, entry.Speaker);
            lyrics.Children.Insert(lyrics.Children.IndexOf(entry.OriginalLine) + 1, entry.TranslationLine);
        }
        if (follow) FollowLatest();
    }

    private void RemovePreview(long lineId)
    {
        if (!linesById.Remove(lineId, out var entry)) return;
        bool follow = IsFollowing;
        history.Remove(entry);
        if (entry.OriginalLine is not null) lyrics.Children.Remove(entry.OriginalLine);
        if (entry.TranslationLine is not null) lyrics.Children.Remove(entry.TranslationLine);
        if (follow) FollowLatest();
    }

    private void ClearTranslation(long lineId)
    {
        if (!linesById.TryGetValue(lineId, out var entry)) return;
        bool follow = IsFollowing;
        entry.Translation = "";
        if (entry.TranslationLine is not null) lyrics.Children.Remove(entry.TranslationLine);
        entry.TranslationLine = null;
        if (follow) FollowLatest();
    }

    private void RebuildLyrics()
    {
        lyrics.Children.Clear();
        foreach (var entry in history)
        {
            entry.OriginalLine = CreateLine(entry.Original, false, entry.Speaker);
            lyrics.Children.Add(entry.OriginalLine);
            entry.TranslationLine = null;
            if (showTranslation && entry.Translation.Length != 0)
            {
                entry.TranslationLine = CreateLine(entry.Translation, true, entry.Speaker);
                lyrics.Children.Add(entry.TranslationLine);
            }
        }
        FollowLatest();
    }

    private void FollowLatest()
    {
        if (scrollPending) return;
        scrollPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            scrollPending = false;
            viewport.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        sourceBadge.IsOpen = false;
        saveTimer.Stop();
        if (opened) SaveSettings();
        shutdown.Cancel();
        StopEngine(modelProcess);
        StopEngine(speakerProcess);
    }

    private static void StopEngine(Process? process)
    {
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }

    internal bool HasRestoredTestSettings() =>
        !Topmost && expanded && !showTranslation && !distinguishSpeakers && fontPoints == 32 && backgroundIndex == 1 &&
        backgroundTransparency == 37.5 && backgroundBrush.Color.A == 159 && language == "zh-CN" &&
        Width == 830 && CheckedWidthLabel() == "宽" && Left == 90 && Top == 120 && fullRows == 13 && compactRows == 5 &&
        compactTranslationRows == 8 && VisibleLines == 13;

    internal bool HasMigratedBackground(byte expectedAlpha) =>
        backgroundIndex == 0 && backgroundBrush.Color.A == expectedAlpha && CheckedWidthLabel() == "Custom (830)";

    private string? CheckedWidthLabel() => contextMenu.Items.OfType<MenuItem>()
        .Single(item => Equals(item.Header, L("Caption width"))).Items.OfType<MenuItem>()
        .SingleOrDefault(item => item.IsCheckable && item.IsChecked)?.Header as string;

    internal string CheckLyricsLayout(Action<string> report, string transcriptPath)
    {
        report("validating the floating caption window");
        if (WindowStyle != WindowStyle.None || !Topmost || ShowInTaskbar ||
            VisibleLines != 6 || viewport.VerticalScrollBarVisibility != ScrollBarVisibility.Hidden)
            throw new InvalidOperationException("Compact view defaults are incorrect.");
        if (contextMenu.Items[^1] is not MenuItem { Header: "Close" })
            throw new InvalidOperationException("Close is not the last context-menu option.");
        if (contextMenu.Items[^2] is not MenuItem { Header: "Save transcript…", IsEnabled: false })
            throw new InvalidOperationException("Saving must be unavailable before any captions arrive.");
        if (contextMenu.PlacementTarget != Content || contextMenu.Placement != PlacementMode.Custom ||
            ContextMenuService.GetPlacement((Grid)Content) != PlacementMode.Custom ||
            MenuOffset(200, 5, -5, -300, 230) != 5 ||
            MenuOffset(200, 5, -5, -300, 80) != -205 ||
            MenuOffset(200, 5, -5, -160, 160) != -40 ||
            MenuOffset(200, 300, 0, -230, 345) != -200)
            throw new InvalidOperationException("The menu does not prefer the right edge and fall back to the left edge.");
        CheckCaptionChrome();
        if (CheckedWidthLabel() != "Standard")
            throw new InvalidOperationException("The default width preset was not checked.");
        foreach (var option in Widths)
        {
            ChangeWidth(option.Preset, option.Width);
            BuildMenu();
            if (CheckedWidthLabel() != option.Preset.ToString())
                throw new InvalidOperationException("The selected width preset was not checked.");
        }
        SetLanguage("zh-CN");
        BuildMenu();
        if (contextMenu.Items[^1] is not MenuItem { Header: "关闭" })
            throw new InvalidOperationException("The Chinese caption menu did not update.");
        SetLanguage("en");
        BuildMenu();
        AddOriginal("Good", 1, 11);
        AddOriginal("Good morning.", 1, 11);
        AddOriginal("The meeting starts at nine.", 2, 12);
        AddTranslation("早上好。", 11);
        if (lyrics.Children[0] is not TextBlock { Text: "Good morning." } ||
            lyrics.Children[1] is not TextBlock { Text: "早上好。" } ||
            lyrics.Children[2] is not TextBlock { Text: "The meeting starts at nine." })
            throw new InvalidOperationException("Original and translation are not interleaved.");
        if (lyrics.Children[0] is not TextBlock first || lyrics.Children[1] is not TextBlock translated ||
            lyrics.Children[2] is not TextBlock second ||
            Equals(((Media.SolidColorBrush)first.Foreground).Color, ((Media.SolidColorBrush)second.Foreground).Color) ||
            !Equals(((Media.SolidColorBrush)first.Foreground).Color, ((Media.SolidColorBrush)translated.Foreground).Color))
            throw new InvalidOperationException("Speaker colors are incorrect.");
        var colored = first.Foreground;
        ToggleSpeakers();
        BuildMenu();
        var speakerToggle = contextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Distinguish speakers"));
        if (!speakerToggle.IsCheckable || speakerToggle.IsChecked || first.Foreground != originalColor ||
            second.Foreground != originalColor || translated.Foreground != translationColor)
            throw new InvalidOperationException("Default colors did not return when speaker colors were disabled.");
        ToggleSpeakers();
        if (first.Foreground != colored)
            throw new InvalidOperationException("Existing captions did not recover their speaker colors.");
        ToggleTranslation();
        if (lyrics.Children.Count != 2 || VisibleLines != 3) throw new InvalidOperationException("Translation hide failed.");
        ToggleTranslation();
        if (lyrics.Children.Count != 3 || VisibleLines != 6) throw new InvalidOperationException("Translation restore failed.");
        double compactHeight = Height;
        CheckDisplayModeMenu(fullText: false);
        SetExpanded(true);
        if (VisibleLines != 10 || viewport.VerticalScrollBarVisibility != ScrollBarVisibility.Visible || Height <= compactHeight)
            throw new InvalidOperationException("History view did not expand.");
        CheckDisplayModeMenu(fullText: true);
        SetExpanded(false);
        if (Height != compactHeight) throw new InvalidOperationException("Compact height was not restored.");
        CheckDisplayModeMenu(fullText: false);
        var testScreen = new Wpf.Rect(0, 0, 2000, 1400);
        Top = 100;
        ResizeFromEdge(Top, Height, 2 * RowHeight, false, testScreen);
        if (VisibleLines != 8 || Top != 100 || Height != 8 * RowHeight + CaptionPadding)
            throw new InvalidOperationException("Compact mode did not resize from the bottom edge.");
        SetExpanded(true);
        double anchoredBottom = Top + Height;
        ResizeFromEdge(Top, Height, -2 * RowHeight, true, testScreen);
        if (VisibleLines != 12 || Top + Height != anchoredBottom)
            throw new InvalidOperationException("Full mode did not resize while preserving its bottom edge.");
        SetExpanded(false);
        if (VisibleLines != 8) throw new InvalidOperationException("Compact height was not preserved.");
        ToggleTranslation();
        if (VisibleLines != 3) throw new InvalidOperationException("Untranslated compact mode did not retain its height.");
        ToggleTranslation();
        if (VisibleLines != 8) throw new InvalidOperationException("Translated compact mode did not retain its height.");
        ChangeFont(30);
        if (lyrics.Children[0] is not TextBlock { FontSize: 40 })
            throw new InvalidOperationException("Font size did not update.");
        for (backgroundIndex = 0; backgroundIndex < Backgrounds.Length; backgroundIndex++) ApplyBackground();
        backgroundIndex = 2;
        ApplyBackground();
        if (surface.Background is not Media.SolidColorBrush color || color.Color != Media.Colors.White)
            throw new InvalidOperationException("The selected background was not applied.");
        BuildMenu();
        var menuBackground = contextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Background"));
        if (!menuBackground.Items.OfType<MenuItem>().Select(item => item.Header).SequenceEqual(Backgrounds.Select(choice => choice.Label)))
            throw new InvalidOperationException("The background menu did not contain exactly the three colors.");
        var transparency = contextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "BackgroundTransparency");
        var slider = ((StackPanel)transparency.Header).Children.OfType<Slider>().Single();
        if (!transparency.StaysOpenOnClick || slider.IsSnapToTickEnabled)
            throw new InvalidOperationException("The transparency slider cannot be continuously adjusted.");
        slider.Value = 37.5;
        if (backgroundBrush.Color != Media.Color.FromArgb(159, 255, 255, 255))
            throw new InvalidOperationException("Intermediate transparency was not applied.");
        var textColor = ((TextBlock)lyrics.Children[0]).Foreground;
        slider.Value = 100;
        if (backgroundBrush.Color.A != 0 || ((TextBlock)lyrics.Children[0]).Foreground != textColor)
            throw new InvalidOperationException("Fully transparent background did not preserve text color.");
        slider.Value = 0;
        if (backgroundBrush.Color != Media.Colors.White)
            throw new InvalidOperationException("The slider did not restore opacity.");
        AddOriginal("Temporary", lineId: 13);
        RemovePreview(13);
        if (lyrics.Children.Count != 3 || linesById.ContainsKey(13))
            throw new InvalidOperationException("Unconfirmed words were not removed from the display.");
        ClearTranslation(11);
        AddOriginal("Good morning, everyone.", 1, 11);
        if (lyrics.Children.Count != 2 || lyrics.Children[0] is not TextBlock { Text: "Good morning, everyone." })
            throw new InvalidOperationException("The expanded sentence retained an obsolete translation.");
        AddTranslation("大家早上好。", 11);
        if (lyrics.Children.Count != 3 || lyrics.Children[1] is not TextBlock { Text: "大家早上好。" })
            throw new InvalidOperationException("The revised sentence did not receive its corrected translation.");
        BuildMenu();
        if (contextMenu.Items[^2] is not MenuItem { Header: "Save transcript…", IsEnabled: true })
            throw new InvalidOperationException("Saving was not available for existing captions.");
        ToggleTranslation();
        WriteTranscript(transcriptPath, FormatTranscript());
        var expectedText = string.Join(Environment.NewLine,
            "Good morning, everyone.", "大家早上好。", "", "The meeting starts at nine.");
        if (File.ReadAllText(transcriptPath, Encoding.UTF8) != expectedText)
            throw new InvalidOperationException("The saved transcript did not include the current English and hidden Chinese text.");
        Close();
        return "floating lyrics UI: rounded corners, hover controls, source menus, side placement, UTF-8 export and draggable heights passed";
    }

    private void CheckDisplayModeMenu(bool fullText)
    {
        BuildMenu();
        var display = contextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Display mode"));
        if (display.Items.Count != 2 ||
            display.Items[0] is not MenuItem { Header: "Compact", IsCheckable: true } compact ||
            display.Items[1] is not MenuItem { Header: "Full history", IsCheckable: true } historyItem ||
            compact.IsChecked == fullText || historyItem.IsChecked != fullText)
        {
            throw new InvalidOperationException("Display mode selection is incorrect.");
        }
    }
}
