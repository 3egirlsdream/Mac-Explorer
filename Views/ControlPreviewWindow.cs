using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using MacExplorer.Assets;
using MacExplorer.Controls;

namespace MacExplorer.Views;

/// <summary>
/// Standalone interactive showcase window grouping all updated core controls
/// with one-click Light/Dark theme switching for side-by-side visual verification.
/// </summary>
public sealed class ControlPreviewWindow : DialogWindow
{
    public ControlPreviewWindow()
    {
        Title = "控件样式与交互状态验证";
        Width = 860;
        Height = 760;
        MinWidth = 640;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Views/Dialogs/SettingsStyles.axaml")));

        var lightBtn = new AppButton { Content = "浅色 Light", Classes = { "segment-btn" } };
        var darkBtn = new AppButton { Content = "深色 Dark", Classes = { "segment-btn" } };
        void ApplyTheme(ThemeVariant variant)
        {
            RequestedThemeVariant = variant;
            if (Application.Current != null)
                Application.Current.RequestedThemeVariant = variant;
            lightBtn.Classes.Set("active", variant == ThemeVariant.Light);
            darkBtn.Classes.Set("active", variant == ThemeVariant.Dark);
        }
        lightBtn.Click += (_, _) => ApplyTheme(ThemeVariant.Light);
        darkBtn.Click += (_, _) => ApplyTheme(ThemeVariant.Dark);

        var themeGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        themeGrid.Children.Add(lightBtn);
        Grid.SetColumn(darkBtn, 1);
        themeGrid.Children.Add(darkBtn);
        var themeSwitch = new Border
        {
            Classes = { "segmented-control" },
            Width = 196,
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = themeGrid
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 12, 16, 8)
        };
        var subtitle = new TextBlock
        {
            Text = "逐个悬停、按住、点击切换，再切浅色／深色核对色系与对比度。",
            Classes = { "settings-description" },
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(subtitle);
        Grid.SetColumn(themeSwitch, 1);
        header.Children.Add(themeSwitch);

        // 1. ToggleSwitch section
        var compactOff = new ToggleSwitch { Classes = { "settings-toggle", "compact" }, IsChecked = false };
        var compactOn = new ToggleSwitch { Classes = { "settings-toggle", "compact" }, IsChecked = true };
        var compactDisabledOff = new ToggleSwitch { Classes = { "settings-toggle", "compact" }, IsChecked = false, IsEnabled = false };
        var compactDisabledOn = new ToggleSwitch { Classes = { "settings-toggle", "compact" }, IsChecked = true, IsEnabled = false };
        var plainOff = new ToggleSwitch { IsChecked = false, OnContent = "开", OffContent = "关", VerticalAlignment = VerticalAlignment.Center };
        var plainOn = new ToggleSwitch { IsChecked = true, OnContent = "开", OffContent = "关", VerticalAlignment = VerticalAlignment.Center };

        var switchGroup = CreateGroup(
            CreateRow("紧凑开关（ToggleSwitch.compact）", "关闭 / 开启 / 禁用态，悬停和按下均保持柔和色阶",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { compactOff, compactOn, compactDisabledOff, compactDisabledOn }
                }, divider: true),
            CreateRow("普通开关（ToggleSwitch）", "未加 .compact 时同步使用主题色与白色圆点",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 16,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { plainOff, plainOn }
                }, divider: false));

        // 2. CheckBox & RadioButton section
        var checkOff = new CheckBox { Content = "未选中", IsChecked = false };
        var checkOn = new CheckBox { Content = "已选中", IsChecked = true };
        var checkTri = new CheckBox { Content = "三态半选", IsThreeState = true, IsChecked = null };
        var checkDisabled = new CheckBox { Content = "禁用已选", IsChecked = true, IsEnabled = false };

        var radioA = new RadioButton { Content = "密码验证", IsChecked = true, GroupName = "PreviewAuth" };
        var radioB = new RadioButton { Content = "SSH 密钥", IsChecked = false, GroupName = "PreviewAuth" };
        var radioDisabled = new RadioButton { Content = "禁用选项", IsChecked = false, IsEnabled = false, GroupName = "PreviewAuth" };

        var choiceGroup = CreateGroup(
            CreateRow("复选框（CheckBox）", "16px 无边框圆角，悬停/按下微反馈，文字不跳纯黑/纯白",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 16,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { checkOff, checkOn, checkTri, checkDisabled }
                }, divider: true),
            CreateRow("单选框（RadioButton）", "与复选框统一的圆环底色、主题蓝和白色圆点",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 16,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { radioA, radioB, radioDisabled }
                }, divider: false));

        // 3. Slider section
        var plainSliderValue = new TextBlock
        {
            Text = "60%",
            Classes = { "settings-description" },
            Width = 36,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var plainSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = 60,
            Width = 180,
            VerticalAlignment = VerticalAlignment.Center
        };
        plainSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                plainSliderValue.Text = $"{Math.Round(plainSlider.Value):0}%";
        };
        var disabledSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = 40,
            Width = 110,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        var compactSlider = new Slider
        {
            Classes = { "compact-slider" },
            Minimum = 0,
            Maximum = 3,
            Value = 1,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Width = 180,
            VerticalAlignment = VerticalAlignment.Center
        };

        var sliderGroup = CreateGroup(
            CreateRow("默认滑块（Slider，背景透明度同款）", "4px 圆角胶囊轨道 + 16px 白色圆点，与开关同尺寸语言",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { plainSlider, plainSliderValue, disabledSlider }
                }, divider: true),
            CreateRow("紧凑滑块（Slider.compact-slider）", "胶囊轨道 + 白色滑块，用于缩放档位对照",
                compactSlider, divider: false));

        // 4. NumericUpDown, TextBox & ComboBox section
        var numericCompact = new NumericUpDown
        {
            Classes = { "compact" },
            Minimum = 1,
            Maximum = 32,
            Value = 4,
            Width = 112,
            FormatString = "0"
        };
        var numericPlain = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 8192,
            Value = 1920,
            Width = 128,
            FormatString = "0"
        };
        var numericDisabled = new NumericUpDown
        {
            Classes = { "compact" },
            Minimum = 1,
            Maximum = 32,
            Value = 2,
            Width = 96,
            IsEnabled = false,
            FormatString = "0"
        };
        var textInput = new TextBox
        {
            Width = 170,
            Text = "示例文件名.png",
            PlaceholderText = "输入文本"
        };
        var combo = new AppComboBox
        {
            Classes = { "compact" },
            Width = 150,
            ItemsSource = new[] { "跟随系统", "浅色主题", "深色主题" },
            SelectedIndex = 0
        };

        var inputGroup = CreateGroup(
            CreateRow("数字步进（NumericUpDown）", "紧凑版带悬停边框高亮；普通版上下按钮柔和反馈",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { numericCompact, numericPlain, numericDisabled }
                }, divider: true),
            CreateRow("输入框与下拉（TextBox / ComboBox）", "保持无刺眼变色、文字前景色稳定",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { textInput, combo }
                }, divider: false));

        // 5. Buttons section
        var btnPrimary = new AppButton { Content = "主要操作", Classes = { "primary", "compact" } };
        var btnSecondary = new AppButton { Content = "次要操作", Classes = { "secondary", "compact" } };
        var btnGhost = new AppButton { Content = "幽灵按钮", Classes = { "ghost", "compact" } };
        var btnDanger = new AppButton { Content = "危险操作", Classes = { "danger", "compact" } };
        var btnDisabled = new AppButton { Content = "已禁用", Classes = { "secondary", "compact" }, IsEnabled = false };
        var btnIcon = new AppButton
        {
            Classes = { "icon-action" },
            Content = new PathIcon { Data = Geometry.Parse(Icons.Settings), Width = 16, Height = 16 }
        };
        var toggleGhost = new AppToggleButton { Content = "可切换 Ghost", Classes = { "ghost", "compact" }, IsChecked = true };
        var toggleSecondary = new AppToggleButton { Content = "可切换 Secondary", Classes = { "secondary", "compact" } };

        var buttonGroup = CreateGroup(
            CreateRow("按钮（AppButton）", "ghost 悬停/按下文字不再跳纯黑或纯白",
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    ItemSpacing = 8,
                    LineSpacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { btnPrimary, btnSecondary, btnGhost, btnDanger, btnDisabled, btnIcon }
                }, divider: true),
            CreateRow("切换按钮（AppToggleButton）", "点击查看选中态与选中悬停态色阶",
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { toggleGhost, toggleSecondary }
                }, divider: false));

        // 6. ListBoxItem & TabItem section
        var listBox = new ListBox
        {
            Width = 280,
            Background = Brushes.Transparent,
            ItemsSource = new[]
            {
                "列表项一（悬停查看 InteractionHover）",
                "列表项二（点击不闪默认蓝）",
                "列表项三（选中态主题色）"
            },
            SelectedIndex = 2
        };

        var tabControl = new TabControl { Width = 320 };
        tabControl.Items.Add(new TabItem
        {
            Header = "通用",
            IsSelected = true,
            Content = new TextBlock
            {
                Text = "底部选中指示条已对齐主题色（AccentBrush）。",
                Classes = { "settings-description" },
                Margin = new Thickness(4, 8, 0, 0)
            }
        });
        tabControl.Items.Add(new TabItem
        {
            Header = "外观",
            Content = new TextBlock
            {
                Text = "悬停页签有统一浅灰/深灰底色反馈。",
                Classes = { "settings-description" },
                Margin = new Thickness(4, 8, 0, 0)
            }
        });
        tabControl.Items.Add(new TabItem
        {
            Header = "高级",
            Content = new TextBlock
            {
                Text = "切换浅色/深色主题时指示条和文字同步更新。",
                Classes = { "settings-description" },
                Margin = new Thickness(4, 8, 0, 0)
            }
        });

        var listAndTabGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12
        };
        var listCard = new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "列表项（ListBoxItem）", Classes = { "settings-label" } },
                    listBox
                }
            }
        };
        var tabCard = new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "页签（TabItem）", Classes = { "settings-label" } },
                    tabControl
                }
            }
        };
        listAndTabGrid.Children.Add(listCard);
        Grid.SetColumn(tabCard, 1);
        listAndTabGrid.Children.Add(tabCard);

        var body = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(16, 4, 16, 16),
            Children =
            {
                switchGroup,
                choiceGroup,
                sliderGroup,
                inputGroup,
                buttonGroup,
                listAndTabGrid
            }
        };

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(new ScrollViewer { Content = body });
        Content = root;

        var initialTheme = Application.Current?.ActualThemeVariant == ThemeVariant.Dark
            ? ThemeVariant.Dark
            : ThemeVariant.Light;
        ApplyTheme(initialTheme);
    }

    private static Border CreateGroup(params Control[] rows)
    {
        var stack = new StackPanel();
        foreach (var row in rows)
            stack.Children.Add(row);
        return new Border
        {
            Classes = { "settings-group" },
            Child = stack
        };
    }

    private static Border CreateRow(string title, string description, Control control, bool divider)
    {
        var left = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = title, Classes = { "settings-label" } },
                new TextBlock { Text = description, Classes = { "settings-description" }, TextWrapping = TextWrapping.Wrap }
            }
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 16
        };
        grid.Children.Add(left);
        Grid.SetColumn(control, 1);
        control.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(control);

        var border = new Border { Child = grid };
        border.Classes.Add("settings-row");
        if (divider)
            border.Classes.Add("settings-divider");
        return border;
    }
}
