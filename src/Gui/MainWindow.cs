#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using AstraConverter.Engine;
using Microsoft.Win32;

namespace AstraConverter.Gui;

public sealed class InstalledCarListItem
{
    public InstalledCarRecord Record { get; }
    public string Title => Record.DisplayTitle;
    public string Subtitle => $"{Record.AstraModelName}  •  ID #{Record.VehicleId}  •  {Record.CarSdsBytes / 1048576.0:F1} MB";

    public InstalledCarListItem(InstalledCarRecord record)
    {
        Record = record;
    }

    public override string ToString() => $"{Title} ({Subtitle})";
}

public sealed class MainWindow : Window
{
    // Dark Automotive Palette
    private static readonly Color ColBg = Color.FromRgb(10, 14, 22);
    private static readonly Color ColSurface = Color.FromRgb(17, 23, 35);
    private static readonly Color ColCard = Color.FromRgb(23, 31, 47);
    private static readonly Color ColCardHover = Color.FromRgb(29, 41, 63);
    private static readonly Color ColBorder = Color.FromRgb(42, 56, 82);
    private static readonly Color ColAccent = Color.FromRgb(56, 189, 248);
    private static readonly Color ColAccentBright = Color.FromRgb(14, 165, 233);
    private static readonly Color ColSuccess = Color.FromRgb(16, 185, 129);
    private static readonly Color ColDanger = Color.FromRgb(239, 68, 68);
    private static readonly Color ColWarning = Color.FromRgb(245, 158, 11);
    private static readonly Color ColTextPrimary = Color.FromRgb(241, 245, 249);
    private static readonly Color ColTextSecondary = Color.FromRgb(148, 163, 184);

    private static SolidColorBrush BrushOf(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private string? _gameRoot;
    private bool _isBusy;

    // Header Controls
    private readonly TextBlock _gamePathText;
    private readonly Button _changePathBtn;
    private readonly Button _headerPlayBtn;

    // Drop Zone Controls
    private readonly Border _dropZoneBorder;
    private readonly TextBlock _dropTitleText;
    private readonly TextBlock _dropSubText;
    private readonly Button _browseBtn;
    private readonly Button _pasteBtn;

    // Detected Car & 3D Preview Controls
    private readonly TextBlock _detectedNameText;
    private readonly TextBlock _detectedSpecsText;
    private readonly Viewport3D _viewport3D;
    private readonly PerspectiveCamera _camera3D;
    private readonly Model3DGroup _carModelGroup;
    private readonly AxisAngleRotation3D _yawRotation;
    private readonly AxisAngleRotation3D _pitchRotation;
    private readonly TextBlock _previewOverlayHint;
    private readonly DispatcherTimer _turntableTimer;
    private bool _autoRotate = true;
    private bool _isOrbitDragging;
    private Point _lastMousePt;
    private double _cameraDistance = 6.2;

    // Progress & Banner Controls
    private readonly TextBlock _stageBadgeText;
    private readonly TextBlock _stagePercentText;
    private readonly TextBlock _stageTitleArText;
    private readonly TextBlock _stageDetailText;
    private readonly ProgressBar _progressBar;
    private readonly ListBox _stageLogList;

    private readonly Border _successBanner;
    private readonly TextBlock _successBannerText;
    private readonly Button _successPlayBtn;

    private readonly Border _errorBanner;
    private readonly TextBlock _errorTitleText;
    private readonly TextBlock _errorDetailText;

    // Installed Cars Controls
    private readonly TextBlock _installedCountBadge;
    private readonly ListBox _installedListBox;
    private readonly ObservableCollection<InstalledCarListItem> _installedItems = [];
    private readonly Button _uninstallBtn;
    private readonly Button _restoreBackupBtn;
    private readonly Button _sidebarPlayBtn;

    public int InstalledCarCount => _installedItems.Count;
    public string? CurrentGameRoot => _gameRoot;
    public string DetectedCarTitle => _detectedNameText.Text;

    public MainWindow(string? initialGameRootOverride = null, string? autoStartModPath = null)
    {
        Title = "ASTRA Converter — GTA V to Mafia II Vehicle Engine";
        Width = 1240;
        Height = 820;
        MinWidth = 980;
        MinHeight = 680;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = BrushOf(ColBg);
        Foreground = BrushOf(ColTextPrimary);
        FontFamily = new FontFamily("Segoe UI");
        Icon = CreateAppIcon();
        AllowDrop = true;
        DragOver += OnWindowDragOver;

        // Keyboard Ctrl+V paste support anywhere in the window
        PreviewKeyDown += OnWindowPreviewKeyDown;
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (_, _) => TryStartFromClipboard()));

        // Root Grid (Header + Main Content)
        var rootGrid = new Grid { Margin = new Thickness(20, 16, 20, 18) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ==================== TOP HEADER ====================
        var headerBorder = new Border
        {
            Background = BrushOf(ColSurface),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 12, 18, 12),
            Margin = new Thickness(0, 0, 0, 14),
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var brandStack = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = "ASTRA",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(ColAccent),
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = " CONVERTER",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(ColTextPrimary),
        });
        brandStack.Children.Add(titleRow);
        brandStack.Children.Add(new TextBlock
        {
            Text = "محرك التحويل المباشر والتثبيت التلقائي لمودات سيارات GTA V داخل Mafia II",
            FontSize = 12,
            Foreground = BrushOf(ColTextSecondary),
            FlowDirection = FlowDirection.RightToLeft,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 0),
        });
        Grid.SetColumn(brandStack, 0);
        headerGrid.Children.Add(brandStack);

        // Detected Game Path Pill
        var pathPanel = new Border
        {
            Background = BrushOf(ColCard),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(22, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pathStack = new DockPanel();
        _changePathBtn = CreateStyledButton("تغيير المسار...", ColCardHover, ColTextPrimary, ColBorder, new Thickness(10, 4, 10, 4), 11.5);
        _changePathBtn.Click += OnChangeGamePathClicked;
        DockPanel.SetDock(_changePathBtn, Dock.Right);
        pathStack.Children.Add(_changePathBtn);

        _gamePathText = new TextBlock
        {
            Text = "جاري اكتشاف مسار Mafia II...",
            FontSize = 12,
            Foreground = BrushOf(ColTextSecondary),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 10, 0),
        };
        pathStack.Children.Add(_gamePathText);
        pathPanel.Child = pathStack;
        Grid.SetColumn(pathPanel, 1);
        headerGrid.Children.Add(pathPanel);

        _headerPlayBtn = CreateStyledButton("▶  Play Mafia II", ColSuccess, Colors.White, ColSuccess, new Thickness(16, 9, 16, 9), 13, bold: true);
        _headerPlayBtn.Click += OnPlayMafiaClicked;
        Grid.SetColumn(_headerPlayBtn, 2);
        headerGrid.Children.Add(_headerPlayBtn);

        headerBorder.Child = headerGrid;
        Grid.SetRow(headerBorder, 0);
        rootGrid.Children.Add(headerBorder);

        // ==================== MAIN 2-COLUMN BODY ====================
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.15, GridUnitType.Star) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star), MinWidth = 310 });

        // ---------- LEFT / CENTER COLUMN ----------
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.05, GridUnitType.Star), MinHeight = 165 });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.35, GridUnitType.Star), MinHeight = 205 });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 1) Central Drag & Drop Zone
        _dropZoneBorder = new Border
        {
            Background = BrushOf(ColSurface),
            BorderBrush = BrushOf(ColAccent),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20, 14, 20, 14),
            Margin = new Thickness(0, 0, 0, 12),
            AllowDrop = true,
            Cursor = Cursors.Hand,
        };
        _dropZoneBorder.DragEnter += OnDropZoneDragEnter;
        _dropZoneBorder.DragOver += OnDropZoneDragOver;
        _dropZoneBorder.DragLeave += OnDropZoneDragLeave;
        _dropZoneBorder.Drop += OnFileDropped;
        Drop += OnFileDropped;

        var dropStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        dropStack.Children.Add(new TextBlock
        {
            Text = "⬇",
            FontSize = 28,
            Foreground = BrushOf(ColAccent),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        });
        _dropTitleText = new TextBlock
        {
            Text = "Drag & Drop GTA V Vehicle Mod",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(ColTextPrimary),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        dropStack.Children.Add(_dropTitleText);

        _dropSubText = new TextBlock
        {
            Text = "اسحب وأفلت ملف dlc.rpf (أو مجلد المود / ZIP) هنا، أو انسخه والصقه باستخدام Ctrl+V ليبدأ التحويل والتثبيت تلقائيًا",
            FontSize = 12.5,
            Foreground = BrushOf(ColTextSecondary),
            FlowDirection = FlowDirection.RightToLeft,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 12),
        };
        dropStack.Children.Add(_dropSubText);

        var dropButtonsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _browseBtn = CreateStyledButton("Browse Files", ColAccentBright, Colors.White, ColAccent, new Thickness(18, 8, 18, 8), 13, bold: true);
        _browseBtn.Click += OnBrowseFilesClicked;
        dropButtonsRow.Children.Add(_browseBtn);

        _pasteBtn = CreateStyledButton("Paste (Ctrl+V)", ColCard, ColTextPrimary, ColBorder, new Thickness(14, 8, 14, 8), 12.5);
        _pasteBtn.Margin = new Thickness(10, 0, 0, 0);
        _pasteBtn.Click += (_, _) => TryStartFromClipboard();
        dropButtonsRow.Children.Add(_pasteBtn);

        dropStack.Children.Add(dropButtonsRow);
        _dropZoneBorder.Child = dropStack;
        Grid.SetRow(_dropZoneBorder, 0);
        leftGrid.Children.Add(_dropZoneBorder);

        // 2) Detected Vehicle Info + Interactive 3D Preview Card
        var previewCard = new Border
        {
            Background = BrushOf(ColSurface),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 12),
        };
        var previewGrid = new Grid();
        previewGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        previewGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var detectedHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggleRotBtn = CreateStyledButton("⟳ دوران تلقائي", ColCard, ColTextSecondary, ColBorder, new Thickness(10, 4, 10, 4), 11);
        toggleRotBtn.Click += (_, _) => _autoRotate = !_autoRotate;
        DockPanel.SetDock(toggleRotBtn, Dock.Right);
        detectedHeader.Children.Add(toggleRotBtn);

        var carMetaStack = new StackPanel { Orientation = Orientation.Vertical };
        _detectedNameText = new TextBlock
        {
            Text = "بانتظار اختيار مود سيارة GTA V...",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(ColTextPrimary),
        };
        _detectedSpecsText = new TextBlock
        {
            Text = "سيتم عرض اسم السيارة المكتشفة والأبعاد والمعاينة ثلاثية الأبعاد فور قراءة ملف dlc.rpf",
            FontSize = 12,
            Foreground = BrushOf(ColTextSecondary),
            FlowDirection = FlowDirection.RightToLeft,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 0),
        };
        carMetaStack.Children.Add(_detectedNameText);
        carMetaStack.Children.Add(_detectedSpecsText);
        detectedHeader.Children.Add(carMetaStack);
        Grid.SetRow(detectedHeader, 0);
        previewGrid.Children.Add(detectedHeader);

        // 3D Viewport Container
        var viewportContainer = new Border
        {
            Background = new RadialGradientBrush(Color.FromRgb(24, 34, 54), Color.FromRgb(9, 13, 20))
            {
                RadiusX = 0.7,
                RadiusY = 0.7,
            },
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
        };
        viewportContainer.MouseLeftButtonDown += OnViewportMouseDown;
        viewportContainer.MouseLeftButtonUp += OnViewportMouseUp;
        viewportContainer.MouseMove += OnViewportMouseMove;
        viewportContainer.MouseWheel += OnViewportMouseWheel;

        var vpOverlayGrid = new Grid();
        _viewport3D = new Viewport3D { ClipToBounds = true };
        _camera3D = new PerspectiveCamera
        {
            Position = new Point3D(0, 1.55, _cameraDistance),
            LookDirection = new Vector3D(0, -0.22, -1),
            UpDirection = new Vector3D(0, 1, 0),
            FieldOfView = 42,
            NearPlaneDistance = 0.1,
            FarPlaneDistance = 100.0,
        };
        _viewport3D.Camera = _camera3D;

        // Showroom 3-point lighting
        var lightsGroup = new Model3DGroup();
        lightsGroup.Children.Add(new AmbientLight(Color.FromRgb(76, 84, 98)));
        lightsGroup.Children.Add(new DirectionalLight(Color.FromRgb(235, 240, 250), new Vector3D(-0.55, -0.85, -0.60)));
        lightsGroup.Children.Add(new DirectionalLight(Color.FromRgb(120, 165, 220), new Vector3D(0.75, -0.35, 0.50)));
        lightsGroup.Children.Add(new DirectionalLight(Color.FromRgb(180, 190, 210), new Vector3D(0.10, -0.50, -0.85)));
        _viewport3D.Children.Add(new ModelVisual3D { Content = lightsGroup });

        _carModelGroup = new Model3DGroup();
        _yawRotation = new AxisAngleRotation3D(new Vector3D(0, 1, 0), -32);
        _pitchRotation = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 4);
        var tg = new Transform3DGroup();
        tg.Children.Add(new RotateTransform3D(_yawRotation));
        tg.Children.Add(new RotateTransform3D(_pitchRotation));
        _carModelGroup.Transform = tg;
        _viewport3D.Children.Add(new ModelVisual3D { Content = _carModelGroup });

        vpOverlayGrid.Children.Add(_viewport3D);
        _previewOverlayHint = new TextBlock
        {
            Text = "3D Vehicle Preview  •  اسحب بالماوس للدوران أو استخدم العجلة للتقريب",
            FontSize = 11.5,
            Foreground = BrushOf(ColTextSecondary),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(10, 6, 12, 8),
            IsHitTestVisible = false,
        };
        vpOverlayGrid.Children.Add(_previewOverlayHint);
        viewportContainer.Child = vpOverlayGrid;
        Grid.SetRow(viewportContainer, 1);
        previewGrid.Children.Add(viewportContainer);

        previewCard.Child = previewGrid;
        Grid.SetRow(previewCard, 1);
        leftGrid.Children.Add(previewCard);

        // 3) Real 20-Stage Progress Bar + Status / Success / Error Banners
        var progressCard = new Border
        {
            Background = BrushOf(ColSurface),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 12, 16, 12),
        };
        var progStack = new StackPanel();

        var stageTopRow = new DockPanel();
        _stagePercentText = new TextBlock
        {
            Text = "0%",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(ColAccent),
        };
        DockPanel.SetDock(_stagePercentText, Dock.Right);
        stageTopRow.Children.Add(_stagePercentText);

        _stageBadgeText = new TextBlock
        {
            Text = "جاهز (20 مرحلة تلقائية)",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(ColAccent),
            Margin = new Thickness(0, 0, 10, 0),
        };
        DockPanel.SetDock(_stageBadgeText, Dock.Left);
        stageTopRow.Children.Add(_stageBadgeText);

        _stageTitleArText = new TextBlock
        {
            Text = "اسحب ملف dlc.rpf لبدء التحويل والتثبيت المباشر",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(ColTextPrimary),
            FlowDirection = FlowDirection.RightToLeft,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        stageTopRow.Children.Add(_stageTitleArText);
        progStack.Children.Add(stageTopRow);

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 10,
            Margin = new Thickness(0, 8, 0, 6),
            Background = BrushOf(ColCard),
            Foreground = BrushOf(ColAccent),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
        };
        progStack.Children.Add(_progressBar);

        _stageDetailText = new TextBlock
        {
            Text = "لا يتطلب البرنامج أي أدوات خارجية أو اتصال بالإنترنت أو تدخل يدوي.",
            FontSize = 11.5,
            Foreground = BrushOf(ColTextSecondary),
            FlowDirection = FlowDirection.RightToLeft,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        progStack.Children.Add(_stageDetailText);

        _stageLogList = new ListBox
        {
            Height = 68,
            Margin = new Thickness(0, 8, 0, 0),
            Background = BrushOf(ColBg),
            Foreground = BrushOf(ColTextSecondary),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            FontSize = 11,
            Visibility = Visibility.Collapsed,
        };
        progStack.Children.Add(_stageLogList);

        // Stage 20 Success Banner with Play Mafia II button
        _successBanner = new Border
        {
            Background = BrushOf(Color.FromRgb(12, 45, 36)),
            BorderBrush = BrushOf(ColSuccess),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var successDock = new DockPanel();
        _successPlayBtn = CreateStyledButton("▶  تشغيل اللعبة (Play Mafia II)", ColSuccess, Colors.White, ColSuccess, new Thickness(14, 7, 14, 7), 12.5, bold: true);
        _successPlayBtn.Click += OnPlayMafiaClicked;
        DockPanel.SetDock(_successPlayBtn, Dock.Right);
        successDock.Children.Add(_successPlayBtn);

        _successBannerText = new TextBlock
        {
            Text = "اكتمل تثبيت السيارة بنجاح!",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(Color.FromRgb(167, 243, 208)),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0),
        };
        successDock.Children.Add(_successBannerText);
        _successBanner.Child = successDock;
        progStack.Children.Add(_successBanner);

        // Error / Unsupported Mod Banner
        _errorBanner = new Border
        {
            Background = BrushOf(Color.FromRgb(52, 18, 24)),
            BorderBrush = BrushOf(ColDanger),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var errStack = new StackPanel();
        _errorTitleText = new TextBlock
        {
            Text = "تعذر تحويل المود",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(Color.FromRgb(254, 202, 202)),
            TextWrapping = TextWrapping.Wrap,
        };
        _errorDetailText = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            Foreground = BrushOf(Color.FromRgb(252, 165, 165)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
        };
        errStack.Children.Add(_errorTitleText);
        errStack.Children.Add(_errorDetailText);
        _errorBanner.Child = errStack;
        progStack.Children.Add(_errorBanner);

        progressCard.Child = progStack;
        Grid.SetRow(progressCard, 2);
        leftGrid.Children.Add(progressCard);

        Grid.SetColumn(leftGrid, 0);
        bodyGrid.Children.Add(leftGrid);

        // ---------- RIGHT SIDEBAR: INSTALLED VEHICLES & BACKUP CONTROLS ----------
        var rightCard = new Border
        {
            Background = BrushOf(ColSurface),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 14, 16, 14),
        };
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var rightHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _installedCountBadge = new TextBlock
        {
            Text = "0",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(ColAccent),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var badgeBorder = new Border
        {
            Background = BrushOf(ColCard),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 2, 9, 2),
            Child = _installedCountBadge,
        };
        DockPanel.SetDock(badgeBorder, Dock.Right);
        rightHeader.Children.Add(badgeBorder);

        var rightTitleStack = new StackPanel();
        rightTitleStack.Children.Add(new TextBlock
        {
            Text = "Installed Cars  •  السيارات المثبتة",
            FontSize = 15.5,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf(ColTextPrimary),
        });
        rightTitleStack.Children.Add(new TextBlock
        {
            Text = "متاحة في الكراج وقائمة F5 داخل اللعبة",
            FontSize = 11.5,
            Foreground = BrushOf(ColTextSecondary),
            FlowDirection = FlowDirection.RightToLeft,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        rightHeader.Children.Add(rightTitleStack);
        Grid.SetRow(rightHeader, 0);
        rightGrid.Children.Add(rightHeader);

        // Installed Cars ListBox with custom item template
        _installedListBox = new ListBox
        {
            ItemsSource = _installedItems,
            Background = BrushOf(ColBg),
            Foreground = BrushOf(ColTextPrimary),
            BorderBrush = BrushOf(ColBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        _installedListBox.ItemTemplate = BuildInstalledCarTemplate();
        _installedListBox.SelectionChanged += (_, _) => UpdateActionButtonsState();
        Grid.SetRow(_installedListBox, 1);
        rightGrid.Children.Add(_installedListBox);

        // Sidebar Action Buttons: Uninstall, Restore Backup, Play Mafia II
        var actionsStack = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };

        var twoBtnGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        twoBtnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        twoBtnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        twoBtnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _uninstallBtn = CreateStyledButton("Uninstall", ColCard, Color.FromRgb(252, 165, 165), ColDanger, new Thickness(10, 9, 10, 9), 12.5, bold: true);
        _uninstallBtn.Click += OnUninstallClicked;
        Grid.SetColumn(_uninstallBtn, 0);
        twoBtnGrid.Children.Add(_uninstallBtn);

        _restoreBackupBtn = CreateStyledButton("Restore Backup", ColCard, Color.FromRgb(253, 224, 71), ColWarning, new Thickness(10, 9, 10, 9), 12.5, bold: true);
        _restoreBackupBtn.Click += OnRestoreBackupClicked;
        Grid.SetColumn(_restoreBackupBtn, 2);
        twoBtnGrid.Children.Add(_restoreBackupBtn);

        actionsStack.Children.Add(twoBtnGrid);

        _sidebarPlayBtn = CreateStyledButton("▶  Play Mafia II", ColSuccess, Colors.White, ColSuccess, new Thickness(12, 10, 12, 10), 13.5, bold: true);
        _sidebarPlayBtn.Click += OnPlayMafiaClicked;
        actionsStack.Children.Add(_sidebarPlayBtn);

        Grid.SetRow(actionsStack, 2);
        rightGrid.Children.Add(actionsStack);

        rightCard.Child = rightGrid;
        Grid.SetColumn(rightCard, 2);
        bodyGrid.Children.Add(rightCard);

        Grid.SetRow(bodyGrid, 1);
        rootGrid.Children.Add(bodyGrid);
        Content = rootGrid;

        // Smooth 30 FPS showroom turntable timer
        _turntableTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _turntableTimer.Tick += (_, _) =>
        {
            if (_autoRotate && !_isOrbitDragging && _carModelGroup.Children.Count > 0)
            {
                _yawRotation.Angle = (_yawRotation.Angle + 0.45) % 360.0;
            }
        };
        _turntableTimer.Start();
        Closed += (_, _) => _turntableTimer.Stop();

        InitializeGameState(initialGameRootOverride);

        if (!string.IsNullOrWhiteSpace(autoStartModPath))
        {
            Loaded += (_, _) => StartConversionAsync(autoStartModPath);
        }
    }

    private static DataTemplate BuildInstalledCarTemplate()
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, BrushOf(ColCard));
        borderFactory.SetValue(Border.BorderBrushProperty, BrushOf(ColBorder));
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(10, 8, 10, 8));
        borderFactory.SetValue(Border.MarginProperty, new Thickness(0, 3, 0, 3));

        var stackFactory = new FrameworkElementFactory(typeof(StackPanel));

        var titleFactory = new FrameworkElementFactory(typeof(TextBlock));
        titleFactory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(InstalledCarListItem.Title)));
        titleFactory.SetValue(TextBlock.FontSizeProperty, 13.5);
        titleFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        titleFactory.SetValue(TextBlock.ForegroundProperty, BrushOf(ColTextPrimary));
        stackFactory.AppendChild(titleFactory);

        var subFactory = new FrameworkElementFactory(typeof(TextBlock));
        subFactory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(InstalledCarListItem.Subtitle)));
        subFactory.SetValue(TextBlock.FontSizeProperty, 11.0);
        subFactory.SetValue(TextBlock.ForegroundProperty, BrushOf(ColTextSecondary));
        subFactory.SetValue(TextBlock.MarginProperty, new Thickness(0, 2, 0, 0));
        stackFactory.AppendChild(subFactory);

        borderFactory.AppendChild(stackFactory);
        return new DataTemplate(typeof(InstalledCarListItem)) { VisualTree = borderFactory };
    }

    private static Button CreateStyledButton(
        string text,
        Color bg,
        Color fg,
        Color border,
        Thickness padding,
        double fontSize,
        bool bold = false)
    {
        var btn = new Button
        {
            Content = text,
            Background = BrushOf(bg),
            Foreground = BrushOf(fg),
            BorderBrush = BrushOf(border),
            BorderThickness = new Thickness(1),
            Padding = padding,
            FontSize = fontSize,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            Cursor = Cursors.Hand,
        };

        // Custom round-corner ControlTemplate so dark colors don't flash light-grey on Windows hover
        var template = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "BtnBorder";
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        template.VisualTree = bd;

        var disabledTrigger = new Trigger { Property = IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(OpacityProperty, 0.45));
        template.Triggers.Add(disabledTrigger);

        var hoverTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(OpacityProperty, 0.90));
        template.Triggers.Add(hoverTrigger);

        btn.Template = template;
        return btn;
    }

    // ==================== GAME DETECTION & INSTALLED LIST REFRESH ====================

    private void InitializeGameState(string? overrideRoot)
    {
        _gameRoot = MafiaGameLocator.TryDetectGameRoot(overrideRoot);
        RefreshInstalledCarsUi();
    }

    public void RefreshInstalledCarsUi()
    {
        _installedItems.Clear();

        if (!string.IsNullOrWhiteSpace(_gameRoot) &&
            MafiaGameLocator.TryNormalizeAndValidateGameRoot(_gameRoot, out string validRoot, out _))
        {
            _gameRoot = validRoot;
            _gamePathText.Text = $"Mafia II:  {validRoot}";
            _gamePathText.Foreground = BrushOf(ColTextPrimary);

            try
            {
                var cars = BackupAndTransactionManager.LoadInstalledCars(validRoot);
                foreach (var c in cars)
                    _installedItems.Add(new InstalledCarListItem(c));
                if (_installedItems.Count > 0)
                    _installedListBox.SelectedIndex = _installedItems.Count - 1;
            }
            catch (Exception ex)
            {
                ShowErrorBanner("تعذر قراءة قائمة السيارات المثبتة", ex.Message);
            }
        }
        else
        {
            _gamePathText.Text = "لم يتم اكتشاف مسار Mafia II تلقائيًا — اضغط 'تغيير المسار...' لتحديد المجلد";
            _gamePathText.Foreground = BrushOf(ColWarning);
        }

        _installedCountBadge.Text = _installedItems.Count.ToString();
        UpdateActionButtonsState();
    }

    private void UpdateActionButtonsState()
    {
        bool hasGame = !string.IsNullOrWhiteSpace(_gameRoot);
        _browseBtn.IsEnabled = !_isBusy;
        _pasteBtn.IsEnabled = !_isBusy;
        _changePathBtn.IsEnabled = !_isBusy;
        _uninstallBtn.IsEnabled = !_isBusy && hasGame && _installedListBox.SelectedItem is InstalledCarListItem;
        _restoreBackupBtn.IsEnabled = !_isBusy && hasGame;
        _headerPlayBtn.IsEnabled = !_isBusy && hasGame;
        _sidebarPlayBtn.IsEnabled = !_isBusy && hasGame;
        _successPlayBtn.IsEnabled = !_isBusy && hasGame;
    }

    // ==================== DRAG & DROP, CTRL+V, BROWSE ====================

    private void OnDropZoneDragEnter(object sender, DragEventArgs e)
    {
        if (_isBusy) { e.Effects = DragDropEffects.None; return; }
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            e.Effects = DragDropEffects.Copy;
            _dropZoneBorder.Background = BrushOf(Color.FromRgb(20, 38, 62));
            _dropZoneBorder.BorderBrush = BrushOf(Colors.White);
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnDropZoneDragOver(object sender, DragEventArgs e)
    {
        e.Effects = (!_isBusy && (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText)))
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Handled) return;
        e.Effects = (!_isBusy && (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText)))
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDropZoneDragLeave(object sender, DragEventArgs e)
    {
        _dropZoneBorder.Background = BrushOf(ColSurface);
        _dropZoneBorder.BorderBrush = BrushOf(ColAccent);
    }

    private void OnFileDropped(object sender, DragEventArgs e)
    {
        _dropZoneBorder.Background = BrushOf(ColSurface);
        _dropZoneBorder.BorderBrush = BrushOf(ColAccent);
        if (_isBusy) return;

        string? path = null;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            path = files[0];
        }
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText) && e.Data.GetData(DataFormats.UnicodeText) is string txt)
        {
            path = txt.Trim().Trim('"');
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            e.Handled = true;
            StartConversionAsync(path);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            TryStartFromClipboard();
        }
    }

    private void TryStartFromClipboard()
    {
        if (_isBusy) return;
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var list = Clipboard.GetFileDropList();
                if (list.Count > 0 && !string.IsNullOrWhiteSpace(list[0]))
                {
                    StartConversionAsync(list[0]!);
                    return;
                }
            }
            if (Clipboard.ContainsText())
            {
                string raw = Clipboard.GetText().Trim().Trim('"');
                string firstLine = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim().Trim('"') ?? "";
                if (!string.IsNullOrWhiteSpace(firstLine))
                {
                    StartConversionAsync(firstLine);
                    return;
                }
            }
            ShowErrorBanner("الحافظة فارغة", "انسخ ملف dlc.rpf (أو مساره) في Windows Explorer ثم اضغط Ctrl+V داخل النافذة.");
        }
        catch (Exception ex)
        {
            ShowErrorBanner("تعذر قراءة الحافظة (Clipboard)", ex.Message);
        }
    }

    private void OnBrowseFilesClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFileDialog
        {
            Title = "اختر ملف مود سيارة GTA V (dlc.rpf أو ZIP أو OIV)",
            Filter = "GTA V Vehicle Mods (dlc.rpf;*.rpf;*.zip;*.oiv)|*.rpf;*.zip;*.oiv|All Files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            StartConversionAsync(dlg.FileName);
        }
    }

    private void OnChangeGamePathClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFolderDialog
        {
            Title = "اختر مجلد تثبيت لعبة Mafia II Classic",
        };
        if (!string.IsNullOrWhiteSpace(_gameRoot) && Directory.Exists(_gameRoot))
            dlg.InitialDirectory = _gameRoot;

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            if (MafiaGameLocator.TryNormalizeAndValidateGameRoot(dlg.FolderName, out string validRoot, out string err))
            {
                MafiaGameLocator.SaveCustomGameRoot(validRoot);
                _gameRoot = validRoot;
                HideBanners();
                RefreshInstalledCarsUi();
            }
            else
            {
                ShowErrorBanner("مسار Mafia II غير صالح", err);
            }
        }
    }

    // ==================== AUTOMATIC 20-STAGE CONVERSION WORKFLOW ====================

    public void StartConversionAsync(string inputPath)
    {
        if (_isBusy) return;
        _isBusy = true;
        HideBanners();
        _stageLogList.Items.Clear();
        _stageLogList.Visibility = Visibility.Visible;
        _progressBar.Value = 0;
        _stagePercentText.Text = "0%";
        _stageBadgeText.Text = "المرحلة 1 / 20";
        _stageTitleArText.Text = "بدء التحليل والتحويل التلقائي...";
        _stageDetailText.Text = inputPath;
        UpdateActionButtonsState();

        string? targetGame = _gameRoot;

        _ = Task.Run(() =>
        {
            try
            {
                var result = ConversionPipeline.ConvertAndInstall(
                    inputPath,
                    gameRootOverride: targetGame,
                    allowUacElevation: true,
                    onProgress: sp => Dispatcher.InvokeAsync(() => ApplyStageProgressUi(sp)),
                    onModDetected: mod => Dispatcher.InvokeAsync(() => ApplyDetectedModAndPreviewUi(mod)));

                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    _gameRoot = result.GameRoot;
                    _detectedSpecsText.Text =
                        $"{result.Car.VehicleClass}  •  {result.Car.Drivetrain}  •  {result.Car.PowerKw:F0} kW / {result.Car.MassKg:F0} kg  •  {result.Car.BodyTriangles:N0} مثلث  •  {result.Car.TextureCount} خامة DDS";
                    RefreshInstalledCarsUi();
                    ShowSuccessBanner(
                        $"تم تحويل وتثبيت {result.Car.DisplayTitle} بنجاح! (المعرف المستقل #{result.Car.VehicleId} — مضافة للكراج وقائمة F5)");
                });
            }
            catch (UnsupportedModException uex)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    _progressBar.Value = 0;
                    _stagePercentText.Text = "0%";
                    _stageBadgeText.Text = "مود غير مدعوم";
                    _stageTitleArText.Text = uex.UserReason;
                    ShowErrorBanner(uex.UserReason, uex.TechnicalDetail);
                    UpdateActionButtonsState();
                });
            }
            catch (OperationCanceledException oce)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    _progressBar.Value = 0;
                    _stagePercentText.Text = "0%";
                    _stageBadgeText.Text = "تم الإلغاء";
                    _stageTitleArText.Text = "تم إلغاء عملية التثبيت من قبل المستخدم";
                    ShowErrorBanner(oce.Message, "");
                    RefreshInstalledCarsUi();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    _progressBar.Value = 0;
                    _stagePercentText.Text = "0%";
                    _stageBadgeText.Text = "توقف التنفيذ";
                    _stageTitleArText.Text = "تعذر إكمال التحويل أو التثبيت";
                    ShowErrorBanner(ex.Message, "");
                    RefreshInstalledCarsUi();
                });
            }
        });
    }

    private void ApplyStageProgressUi(StageProgress sp)
    {
        _stageBadgeText.Text = $"المرحلة {sp.StageNumber} / {sp.TotalStages}";
        _stagePercentText.Text = $"{sp.OverallPercent:F0}%";
        _stageTitleArText.Text = $"{sp.StageTitleAr}  —  {sp.StageTitleEn}";
        _stageDetailText.Text = sp.Detail;
        _progressBar.Value = sp.OverallPercent;

        string logLine = $"[{sp.StageNumber:D2}/{sp.TotalStages}] {sp.StageTitleAr}: {sp.Detail}";
        if (_stageLogList.Items.Count == 0 || !Equals(_stageLogList.Items[^1], logLine))
        {
            _stageLogList.Items.Add(logLine);
            _stageLogList.ScrollIntoView(logLine);
        }
    }

    public void ApplyDetectedModAndPreviewUi(ExtractedModData mod)
    {
        _detectedNameText.Text = mod.DisplayTitle;
        _detectedSpecsText.Text =
            $"المعرف: {mod.ModelKey}  •  الفئة: {mod.VehicleClass}  •  الأبعاد: {mod.Preview3D.LengthMeters:F2}m × {mod.Preview3D.WidthMeters:F2}m × {mod.Preview3D.HeightMeters:F2}m  •  {mod.BodyTriangles:N0} مثلث";
        LoadPreview3DModel(mod.Preview3D);
    }

    // ==================== 3D VEHICLE VIEWPORT RENDERER ====================

    public void LoadPreview3DModel(Preview3DModel preview)
    {
        _carModelGroup.Children.Clear();
        if (preview.Submeshes.Count == 0) return;

        // Compute bounds in WPF Y-up right-handed coords: (X_wpf, Y_wpf, Z_wpf) = (-x_gta, z_gta, y_gta) [det = +1]
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

        foreach (var sm in preview.Submeshes)
        {
            for (int i = 0; i + 2 < sm.Positions.Length; i += 3)
            {
                double wx = -sm.Positions[i];
                double wy = sm.Positions[i + 2];
                double wz = sm.Positions[i + 1];
                if (wx < minX) minX = wx; if (wx > maxX) maxX = wx;
                if (wy < minY) minY = wy; if (wy > maxY) maxY = wy;
                if (wz < minZ) minZ = wz; if (wz > maxZ) maxZ = wz;
            }
        }

        if (!double.IsFinite(minX) || !double.IsFinite(maxX)) return;
        double cx = 0.5 * (minX + maxX);
        double cy = 0.5 * (minY + maxY);
        double cz = 0.5 * (minZ + maxZ);
        double maxSpan = Math.Max(1.5, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));

        Color paintColor = preview.PaintRgb.Length >= 3
            ? Color.FromRgb(preview.PaintRgb[0], preview.PaintRgb[1], preview.PaintRgb[2])
            : Color.FromRgb(56, 130, 210);
        // Slightly enrich neutral pure-white studio tint so body curves shade vividly under 3-point lighting
        if (paintColor.R > 205 && paintColor.G > 205 && paintColor.B > 205)
            paintColor = Color.FromRgb(205, 214, 228);

        foreach (var sm in preview.Submeshes)
        {
            int vCount = sm.Positions.Length / 3;
            if (vCount == 0 || sm.Indices.Length < 3) continue;

            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection(vCount),
                Normals = new Vector3DCollection(vCount),
                TriangleIndices = new Int32Collection(sm.Indices.Length),
            };

            for (int i = 0; i < vCount; i++)
            {
                int o = i * 3;
                mesh.Positions.Add(new Point3D(
                    -sm.Positions[o] - cx,
                    sm.Positions[o + 2] - cy,
                    sm.Positions[o + 1] - cz));
                mesh.Normals.Add(new Vector3D(
                    -sm.Normals[o],
                    sm.Normals[o + 2],
                    sm.Normals[o + 1]));
            }

            foreach (int idx in sm.Indices)
                mesh.TriangleIndices.Add(idx);

            mesh.Freeze();

            Material mat = CreatePreviewSurfaceMaterial(sm.Kind, paintColor);
            var gm = new GeometryModel3D(mesh, mat) { BackMaterial = mat };
            gm.Freeze();
            _carModelGroup.Children.Add(gm);
        }

        _cameraDistance = Math.Clamp(maxSpan * 1.56, 3.8, 16.0);
        UpdateCameraPosition();
    }

    private static Material CreatePreviewSurfaceMaterial(PreviewSurfaceKind kind, Color paintColor)
    {
        var grp = new MaterialGroup();
        switch (kind)
        {
            case PreviewSurfaceKind.Paint:
                grp.Children.Add(new DiffuseMaterial(BrushOf(paintColor)));
                grp.Children.Add(new SpecularMaterial(BrushOf(Color.FromRgb(220, 235, 255)), 68));
                break;
            case PreviewSurfaceKind.Chrome:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromRgb(185, 195, 210))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Colors.White), 96));
                break;
            case PreviewSurfaceKind.Glass:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromArgb(115, 28, 44, 64))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Color.FromArgb(210, 220, 240, 255)), 90));
                break;
            case PreviewSurfaceKind.LightEmissive:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromRgb(235, 220, 195))));
                grp.Children.Add(new EmissiveMaterial(BrushOf(Color.FromRgb(65, 55, 45))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Colors.White), 80));
                break;
            case PreviewSurfaceKind.WheelRim:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromRgb(168, 176, 188))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Color.FromRgb(245, 248, 255)), 82));
                break;
            case PreviewSurfaceKind.WheelTire:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromRgb(34, 37, 42))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Color.FromRgb(75, 80, 88)), 18));
                break;
            case PreviewSurfaceKind.Interior:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromRgb(48, 52, 60))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Color.FromRgb(90, 95, 105)), 24));
                break;
            default:
                grp.Children.Add(new DiffuseMaterial(BrushOf(Color.FromRgb(42, 47, 56))));
                grp.Children.Add(new SpecularMaterial(BrushOf(Color.FromRgb(120, 130, 145)), 38));
                break;
        }
        grp.Freeze();
        return grp;
    }

    private void UpdateCameraPosition()
    {
        _camera3D.Position = new Point3D(0, _cameraDistance * 0.25, _cameraDistance);
        _camera3D.LookDirection = new Vector3D(0, -0.23, -1);
    }

    private void OnViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isOrbitDragging = true;
        _lastMousePt = e.GetPosition((IInputElement)sender);
        ((UIElement)sender).CaptureMouse();
    }

    private void OnViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isOrbitDragging = false;
        ((UIElement)sender).ReleaseMouseCapture();
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isOrbitDragging) return;
        Point cur = e.GetPosition((IInputElement)sender);
        Vector delta = cur - _lastMousePt;
        _lastMousePt = cur;
        _yawRotation.Angle = (_yawRotation.Angle + delta.X * 0.55) % 360.0;
        _pitchRotation.Angle = Math.Clamp(_pitchRotation.Angle + delta.Y * 0.35, -28.0, 42.0);
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 0.90 : 1.11;
        _cameraDistance = Math.Clamp(_cameraDistance * factor, 2.2, 18.0);
        UpdateCameraPosition();
    }

    // ==================== UNINSTALL, RESTORE BACKUP & PLAY MAFIA II ====================

    private void OnUninstallClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(_gameRoot)) return;
        if (_installedListBox.SelectedItem is not InstalledCarListItem selected) return;

        var confirm = MessageBox.Show(
            this,
            $"هل تريد إلغاء تثبيت السيارة \"{selected.Record.DisplayTitle}\" ({selected.Record.AstraModelName}) من Mafia II؟\n\nسيتم الحفاظ على جميع السيارات الأصلية والسيارات المضافة الأخرى.",
            "تأكيد إلغاء التثبيت — ASTRA Converter",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _isBusy = true;
        HideBanners();
        _stageBadgeText.Text = "إلغاء التثبيت";
        _stageTitleArText.Text = $"جاري إزالة {selected.Record.DisplayTitle} وتحديث جداول اللعبة...";
        UpdateActionButtonsState();

        string root = _gameRoot;
        string model = selected.Record.AstraModelName;
        string title = selected.Record.DisplayTitle;

        _ = Task.Run(() =>
        {
            try
            {
                ConversionPipeline.UninstallCar(root, model, allowUacElevation: true);
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    _progressBar.Value = 0;
                    _stagePercentText.Text = "0%";
                    _stageBadgeText.Text = "جاهز";
                    _stageTitleArText.Text = $"تم إلغاء تثبيت {title} بنجاح.";
                    _stageDetailText.Text = "تم تنظيف جداول اللعبة مع الحفاظ على باقي السيارات.";
                    RefreshInstalledCarsUi();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    ShowErrorBanner("تعذر إلغاء تثبيت السيارة", ex.Message);
                    RefreshInstalledCarsUi();
                });
            }
        });
    }

    private void OnRestoreBackupClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(_gameRoot)) return;

        var confirm = MessageBox.Show(
            this,
            "هل تريد استعادة النسخة الاحتياطية الأصلية للعبة Mafia II بالكامل؟\n\nسيتم إزالة جميع سيارات ASTRA المضافة وإعادة ملفات اللعبة الأصلية 100% دون المساس بملفات الحفظ (Saves).",
            "استعادة النسخة الاحتياطية — ASTRA Converter",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        _isBusy = true;
        HideBanners();
        _stageBadgeText.Text = "استعادة النسخة الاحتياطية";
        _stageTitleArText.Text = "جاري استعادة ملفات Mafia II الأصلية والتحقق من بصمات SHA-256...";
        UpdateActionButtonsState();

        string root = _gameRoot;
        _ = Task.Run(() =>
        {
            try
            {
                ConversionPipeline.RestoreVanillaBackup(root, allowUacElevation: true);
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    _progressBar.Value = 0;
                    _stagePercentText.Text = "0%";
                    _stageBadgeText.Text = "تمت الاستعادة";
                    _stageTitleArText.Text = "تمت استعادة النسخة الأصلية للعبة Mafia II بنجاح 100%.";
                    _stageDetailText.Text = "جميع الملفات الأصلية مطابقة لبصمات SHA-256 وملفات الحفظ سليمة.";
                    RefreshInstalledCarsUi();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _isBusy = false;
                    ShowErrorBanner("تعذرت استعادة النسخة الاحتياطية", ex.Message);
                    RefreshInstalledCarsUi();
                });
            }
        });
    }

    private void OnPlayMafiaClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_gameRoot))
        {
            ShowErrorBanner("مسار اللعبة غير محدد", "يرجى تحديد مجلد Mafia II أولًا.");
            return;
        }

        try
        {
            MafiaGameLocator.LaunchMafia2(_gameRoot);
        }
        catch (Exception ex)
        {
            ShowErrorBanner("تعذر تشغيل Mafia II", ex.Message);
        }
    }

    // ==================== BANNERS & SNAPSHOT HELPER ====================

    private void HideBanners()
    {
        _successBanner.Visibility = Visibility.Collapsed;
        _errorBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowSuccessBanner(string message)
    {
        _errorBanner.Visibility = Visibility.Collapsed;
        _successBannerText.Text = message;
        _successBanner.Visibility = Visibility.Visible;
    }

    private void ShowErrorBanner(string title, string detail)
    {
        _successBanner.Visibility = Visibility.Collapsed;
        _errorTitleText.Text = title;
        _errorDetailText.Text = detail;
        _errorDetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        _errorBanner.Visibility = Visibility.Visible;
    }

    private static ImageSource CreateAppIcon()
    {
        var vis = new DrawingVisual();
        using (var dc = vis.RenderOpen())
        {
            dc.DrawRoundedRectangle(BrushOf(ColSurface), new Pen(BrushOf(ColAccent), 3.0), new Rect(3, 3, 58, 58), 14, 14);
            var ft = new FormattedText(
                "A",
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal),
                38,
                BrushOf(ColAccent),
                1.0);
            dc.DrawText(ft, new Point((64 - ft.Width) * 0.5, (64 - ft.Height) * 0.5 - 1));
        }
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(vis);
        rtb.Freeze();
        return rtb;
    }

    public void RenderSnapshotToPng(string pngPath)
    {
        UpdateLayout();
        int w = Math.Max(800, (int)ActualWidth);
        int h = Math.Max(600, (int)ActualHeight);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pngPath))!);
        using var fs = File.Create(pngPath);
        encoder.Save(fs);
    }
}
