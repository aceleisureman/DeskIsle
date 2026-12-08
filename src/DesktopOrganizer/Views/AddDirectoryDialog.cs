using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Automation;
using DesktopOrganizer.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Cursors = System.Windows.Input.Cursors;
using Color = System.Windows.Media.Color;
using TextBox = System.Windows.Controls.TextBox;

namespace DesktopOrganizer.Views;

/// <summary>与面板主题一致的工作目录添加对话框。</summary>
public partial class AddDirectoryDialog : Window
{
    public string DirectoryName { get; private set; } = string.Empty;
    public string DirectoryPath { get; private set; } = string.Empty;

    private readonly TextBox _pathBox;
    private readonly TextBlock _namePreview;
    private readonly TextBlock _errorText;
    private readonly Brush PrimaryText;
    private readonly Brush SecondaryText;
    private readonly Brush Accent;

    public AddDirectoryDialog() : this(null)
    {
    }

    public AddDirectoryDialog(PanelPalette? palette)
    {
        var colors = palette ?? PanelPalette.CreateGlass(Color.FromRgb(0x24, 0x76, 0xE8));
        ThemeApplier.Apply(this, colors);
        PrimaryText = (Brush)Resources["BrushTextPrimary"];
        SecondaryText = (Brush)Resources["BrushTextSecondary"];
        Accent = (Brush)Resources["BrushAccent"];
        Title = "添加工作目录";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brushes.Transparent;
        AllowsTransparency = true;
        Topmost = false;
        ShowActivated = true;
        Focusable = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

        SetResourceReference(FontFamilyProperty, "UIFont");

        var border = new Border
        {
            CornerRadius = new CornerRadius(22),
            Background = ThemeApplier.CreatePanelSurface(colors, 1.0),
            BorderBrush = (Brush)Resources["BrushSurfaceStroke"],
            BorderThickness = new Thickness(1),
            Margin = new Thickness(16),
            Padding = new Thickness(24)
        };
        var surface = new Grid { RenderTransform = new TranslateTransform() };
        // 阴影只绘制底板，避免把编辑框和文字一同送入离屏效果层。
        surface.Children.Add(new Border
        {
            CornerRadius = border.CornerRadius,
            Background = border.Background,
            Margin = border.Margin,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black, BlurRadius = 26, ShadowDepth = 6, Opacity = 0.2
            }
        });
        surface.Children.Add(border);

        var stack = new StackPanel();

        // 标题区与主面板共用文件夹图形，关闭操作保留独立的键盘焦点。
        var heading = new Grid { Margin = new Thickness(0, 0, 0, 24) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.Children.Add(new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(13),
            Background = (Brush)Resources["BrushAccentSofter"], Child = FolderIcon(23)
        });
        var title = new StackPanel { Margin = new Thickness(13, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock
        {
            Text = "添加工作目录",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText
        });
        title.Children.Add(new TextBlock
        {
            Text = "将常用文件夹放到左侧，随时切换", FontSize = 11,
            Foreground = SecondaryText, Margin = new Thickness(0, 6, 0, 0)
        });
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        var close = new Button
        {
            Content = "×", Width = 36, Height = 36, FontSize = 20,
            Foreground = SecondaryText, Background = Brushes.Transparent,
            Style = GlassButtonStyle((Brush)Resources["BrushHover"]), ToolTip = "关闭",
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(close, "关闭添加工作目录");
        close.Click += (_, _) => DialogResult = false;
        Grid.SetColumn(close, 2);
        heading.Children.Add(close);
        stack.Children.Add(heading);

        // 目录路径（先选路径）
        stack.Children.Add(new TextBlock
        {
            Text = "目录路径",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var pathPanel = new Grid { Margin = new Thickness(0, 0, 0, 20) };
        pathPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _pathBox = new TextBox
        {
            MinHeight = 40,
            Style = (Style)FindResource("AppSearchTextBox"),
            FontSize = 13,
            Foreground = PrimaryText,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CaretBrush = PrimaryText,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 4, 12, 4)
        };
        AutomationProperties.SetName(_pathBox, "目录路径");
        _pathBox.ToolTip = "粘贴文件夹路径，或点击右侧浏览按钮";
        var pathShell = new Border
        {
            MinHeight = 42,
            CornerRadius = new CornerRadius(11),
            Background = (Brush)Resources["BrushInput"],
            BorderBrush = (Brush)Resources["BrushDivider"],
            BorderThickness = new Thickness(1),
            Child = _pathBox
        };
        _pathBox.GotKeyboardFocus += (_, _) => pathShell.BorderBrush = PrimaryText;
        _pathBox.LostKeyboardFocus += (_, _) => pathShell.BorderBrush = (Brush)Resources["BrushDivider"];
        Grid.SetColumn(pathShell, 0);
        pathPanel.Children.Add(pathShell);

        var browseBtn = new Button
        {
            Content = "浏览…",
            Width = 88, MinHeight = 42,
            FontSize = 13,
            Background = (Brush)Resources["BrushAccentSofter"],
            Foreground = PrimaryText,
            Style = GlassButtonStyle((Brush)Resources["BrushAccentSoft"]),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Margin = new Thickness(0)
        };
        browseBtn.Click += (_, _) =>
        {
            // 不设置 Owner，避免主窗口被隐藏
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择要添加的目录",
                ShowNewFolderButton = true
            };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                _pathBox.Text = dlg.SelectedPath;
            }
        };
        var browseShell = new Border
        {
            Width = 88,
            MinHeight = 42,
            Margin = new Thickness(10, 0, 0, 0),
            CornerRadius = new CornerRadius(11),
            Child = browseBtn
        };
        Grid.SetColumn(browseShell, 1);
        pathPanel.Children.Add(browseShell);
        stack.Children.Add(pathPanel);

        // 显示名称（自动从路径提取）
        stack.Children.Add(new TextBlock
        {
            Text = "目录预览",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText,
            Margin = new Thickness(0, 0, 0, 8)
        });

        _namePreview = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = SecondaryText,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "选择文件夹后显示名称"
        };
        var preview = new Grid();
        preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        preview.ColumnDefinitions.Add(new ColumnDefinition());
        preview.Children.Add(FolderIcon(22));
        var previewDetails = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        previewDetails.Children.Add(_namePreview);
        previewDetails.Children.Add(new TextBlock
        {
            Text = "自动使用文件夹名称", FontSize = 10, Foreground = SecondaryText,
            Margin = new Thickness(0, 5, 0, 0)
        });
        Grid.SetColumn(previewDetails, 1);
        preview.Children.Add(previewDetails);
        var previewShell = new Border
        {
            MinHeight = 72,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(13),
            Background = (Brush)Resources["BrushRaised"],
            BorderBrush = (Brush)Resources["BrushDivider"],
            BorderThickness = new Thickness(1),
            Child = preview
        };
        stack.Children.Add(previewShell);
        _errorText = new TextBlock
        {
            Foreground = (Brush)Resources["BrushDanger"], FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(_errorText, AutomationLiveSetting.Polite);
        stack.Children.Add(_errorText);
        _pathBox.TextChanged += (_, _) =>
        {
            _errorText.Visibility = Visibility.Collapsed;
            UpdateNamePreview();
        };

        // 按钮区域
        var actions = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0)
        };
        
        var cancelBtn = new Button
        {
            Content = "取消",
            Width = 84, Height = 40,
            Background = (Brush)Resources["BrushInput"],
            Foreground = PrimaryText,
            Style = GlassButtonStyle((Brush)Resources["BrushHover"]),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontSize = 13,
            IsCancel = true
        };
        cancelBtn.Click += (_, _) => DialogResult = false;
        var cancelShell = new Border
        {
            Width = 84,
            Height = 40,
            CornerRadius = new CornerRadius(11),
            Child = cancelBtn
        };
        actions.Children.Add(cancelShell);

        var okBtn = new Button
        {
            Content = "添加目录",
            Width = 108, Height = 40,
            Background = Accent,
            Foreground = (Brush)Resources["BrushOnAccent"],
            Style = GlassButtonStyle(Accent),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontSize = 13,
            Margin = new Thickness(0),
            IsDefault = true
        };
        okBtn.Click += (_, _) =>
        {
            var path = _pathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(path))
            {
                _errorText.Text = "请先选择文件夹，或输入目录路径。";
                _errorText.Visibility = Visibility.Visible;
                _pathBox.Focus();
                return;
            }
            DirectoryPath = path;
            // 显示名称自动使用目录名
            DirectoryName = System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(DirectoryName))
                DirectoryName = path;
            DialogResult = true;
        };
        var okShell = new Border
        {
            Width = 108,
            Height = 40,
            Margin = new Thickness(10, 0, 0, 0),
            CornerRadius = new CornerRadius(11),
            Child = okBtn
        };
        actions.Children.Add(okShell);

        stack.Children.Add(actions);
        border.Child = stack;
        Content = surface;

        // 快捷键
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
        };
        
        // 窗口真正显示后再聚焦，避免构造阶段焦点请求失效
        Loaded += (_, _) =>
        {
            _pathBox.Focus();
            if (!SystemParameters.ClientAreaAnimation) return;
            surface.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            surface.RenderTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        };
    }

    private Viewbox FolderIcon(double size) => new()
    {
        Width = size, Height = size,
        HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Child = new System.Windows.Shapes.Path
        {
            Data = IconLibrary.FolderOpen, Stroke = PrimaryText, StrokeThickness = 1.6, Fill = Brushes.Transparent,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        }
    };

    private static Style GlassButtonStyle(Brush hover)
    {
        var surface = new FrameworkElementFactory(typeof(Border), "Surface");
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        surface.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
        surface.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(Button.ContentProperty));
        content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        content.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };
        var hovered = new Trigger { Property = IsMouseOverProperty, Value = true };
        hovered.Setters.Add(new Setter(Border.BackgroundProperty, hover, "Surface"));
        hovered.Setters.Add(new Setter(OpacityProperty, 0.9, "Surface"));
        template.Triggers.Add(hovered);
        var focused = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("BrushTextPrimary"), "Surface"));
        template.Triggers.Add(focused);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(OpacityProperty, 0.75, "Surface"));
        template.Triggers.Add(pressed);
        var disabled = new Trigger { Property = IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(OpacityProperty, 0.4, "Surface"));
        disabled.Setters.Add(new Setter(CursorProperty, Cursors.Arrow));
        template.Triggers.Add(disabled);
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Button.TemplateProperty, template));
        style.Setters.Add(new Setter(Button.BorderBrushProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Button.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(Button.FocusVisualStyleProperty, null));
        return style;
    }

    /// <summary>路径变化时自动更新名称预览。</summary>
    private void UpdateNamePreview()
    {
        var path = _pathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            _namePreview.Text = "选择文件夹后显示名称";
            _namePreview.ToolTip = null;
            _namePreview.Foreground = SecondaryText;
            return;
        }

        var name = System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name))
            name = path;

        _namePreview.Text = name;
        _namePreview.ToolTip = path;
        _namePreview.Foreground = PrimaryText;
    }
}
