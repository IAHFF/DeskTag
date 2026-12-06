using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskTag.Models;
using WinForms = System.Windows.Forms;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

public partial class TagEditDialog : Window
{
    private sealed record ParentOption(string? Id, string Label, string TargetDir, string Color)
    {
        public override string ToString() => Label;
    }

    private static readonly (string Name, string Hex)[] PresetColors =
    {
        ("经典蓝", "#2563EB"),
        ("翡翠绿", "#059669"),
        ("琥珀橙", "#D97706"),
        ("紫罗兰", "#7C3AED"),
        ("珊瑚红", "#DC2626"),
        ("青碧色", "#0891B2"),
        ("玫瑰粉", "#DB2777"),
        ("石墨灰", "#475569"),
    };

    private readonly TagRule? _existing;
    private readonly Dictionary<string, WpfButton> _colorButtons = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedColor = "#2563EB";
    private bool _dirManuallyEdited;
    private bool _initializing = true;

    public TagRule ResultTag { get; private set; } = new();

    /// <summary>
    /// 构造新建/编辑标签对话框。
    /// </summary>
    /// <param name="rootTags">当前所有主标签列表，用于选择所属主标签。</param>
    /// <param name="existing">编辑模式传入现有标签，新建模式传 null。</param>
    /// <param name="defaultParentId">若从主标签“+ 子标签”入口打开，自动预选该主标签。</param>
    /// <param name="hasChildren">编辑中的主标签是否已有子标签（若有则禁止降级为子标签）。</param>
    public TagEditDialog(
        IReadOnlyList<TagRule> rootTags,
        TagRule? existing = null,
        string? defaultParentId = null,
        bool hasChildren = false)
    {
        InitializeComponent();
        _existing = existing;
        Title = existing is null
            ? (string.IsNullOrWhiteSpace(defaultParentId) ? "新建标签" : "新建子标签")
            : $"编辑标签 - {existing.EffectiveDisplayPath}";

        BuildColorPalette();
        BuildParentOptions(rootTags, existing?.Id);

        if (existing is not null)
        {
            _dirManuallyEdited = true;
            NameTextBox.Text = existing.Name;
            DirTextBox.Text = existing.TargetDir;
            SelectParentById(existing.ParentId);
            SelectColor(existing.Color);
            MoveModeCombo.SelectedIndex = existing.MoveMode == MoveMode.MoveAndShortcut ? 1 : 0;
            ConflictCombo.SelectedIndex = existing.ConflictPolicy switch
            {
                ConflictPolicy.Skip => 1,
                ConflictPolicy.Overwrite => 2,
                _ => 0,
            };
            YearMonthChk.IsChecked = existing.AutoCreateYearMonthSubDir;
            DeduplicateChk.IsChecked = existing.DeduplicateByContent;
            RenameTemplateCombo.Text = existing.RenameTemplate;
            AutoRuleChk.IsChecked = existing.AutoRuleEnabled;
            KeywordsTextBox.Text = existing.AutoMatchKeywords;
            ExtensionsTextBox.Text = existing.AutoMatchExtensions;

            if (hasChildren)
            {
                ParentTagCombo.IsEnabled = false;
                ParentTagCombo.ToolTip = "该主标签下已有子标签，无法降级为子标签";
            }
        }
        else
        {
            SelectParentById(defaultParentId);
            // 若新建子标签，默认继承主标签颜色，视觉更统一
            if (ParentTagCombo.SelectedItem is ParentOption opt && opt.Id is not null)
            {
                SelectColor(opt.Color);
            }
            else
            {
                SelectColor(PresetColors[0].Hex);
            }
            MoveModeCombo.SelectedIndex = 0;
            ConflictCombo.SelectedIndex = 0;
            YearMonthChk.IsChecked = false;
            AutoRuleChk.IsChecked = false;
        }

        UpdateAutoRuleFieldsState();
        _initializing = false;
        TryAutoFillChildDir();
        Loaded += (_, _) => NameTextBox.Focus();
    }

    private void AutoRuleChk_Click(object sender, RoutedEventArgs e)
    {
        UpdateAutoRuleFieldsState();
    }

    private void UpdateAutoRuleFieldsState()
    {
        AutoRuleFieldsPanel.IsEnabled = AutoRuleChk.IsChecked == true;
        AutoRuleFieldsPanel.Opacity = AutoRuleChk.IsChecked == true ? 1.0 : 0.55;
    }

    private void BuildParentOptions(IReadOnlyList<TagRule> rootTags, string? excludeTagId)
    {
        var options = new List<ParentOption>
        {
            new(null, "无（作为主标签）", string.Empty, PresetColors[0].Hex),
        };
        foreach (TagRule root in rootTags)
        {
            if (!string.IsNullOrEmpty(excludeTagId) && string.Equals(root.Id, excludeTagId, StringComparison.Ordinal))
            {
                continue;
            }
            options.Add(new ParentOption(root.Id, $"#{root.Name}（主标签）", root.TargetDir, root.Color));
        }
        ParentTagCombo.ItemsSource = options;
        ParentTagCombo.SelectedIndex = 0;
    }

    private void SelectParentById(string? parentId)
    {
        if (ParentTagCombo.ItemsSource is not List<ParentOption> options) return;
        int idx = options.FindIndex(o => string.Equals(o.Id ?? string.Empty, parentId ?? string.Empty, StringComparison.Ordinal));
        ParentTagCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void ParentTagCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (ParentTagCombo.SelectedItem is ParentOption opt && opt.Id is not null && _existing is null)
        {
            SelectColor(opt.Color);
        }
        TryAutoFillChildDir();
    }

    private void NameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        TryAutoFillChildDir();
    }

    /// <summary>新建子标签时，若用户尚未手动浏览路径，自动推荐“主标签路径\子标签名”。</summary>
    private void TryAutoFillChildDir()
    {
        if (_dirManuallyEdited) return;
        if (ParentTagCombo.SelectedItem is not ParentOption opt || opt.Id is null || string.IsNullOrWhiteSpace(opt.TargetDir))
        {
            return;
        }
        string childName = NameTextBox.Text.Trim();
        DirTextBox.Text = string.IsNullOrEmpty(childName)
            ? opt.TargetDir
            : Path.Combine(opt.TargetDir, SanitizeFolderName(childName));
    }

    private static string SanitizeFolderName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private void BuildColorPalette()
    {
        foreach (var (name, hex) in PresetColors)
        {
            var btn = new WpfButton
            {
                Width = 28,
                Height = 28,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = name,
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = hex,
            };
            btn.Click += (_, _) => SelectColor(hex);
            _colorButtons[hex] = btn;
            ColorPalettePanel.Children.Add(btn);
        }
    }

    private void SelectColor(string hex)
    {
        _selectedColor = hex;
        foreach (var (colorHex, btn) in _colorButtons)
        {
            bool selected = string.Equals(colorHex, _selectedColor, StringComparison.OrdinalIgnoreCase);
            var fill = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(colorHex));
            var border = selected
                ? new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#0F172A"))
                : new SolidColorBrush(Colors.White);

            var template = new ControlTemplate(typeof(WpfButton));
            var ellipseFactory = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
            ellipseFactory.SetValue(System.Windows.Shapes.Shape.FillProperty, fill);
            ellipseFactory.SetValue(System.Windows.Shapes.Shape.StrokeProperty, border);
            ellipseFactory.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, selected ? 3.0 : 1.5);
            template.VisualTree = ellipseFactory;
            btn.Template = template;
        }
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "选择该标签绑定的目标文件夹",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (Directory.Exists(DirTextBox.Text.Trim()))
        {
            dlg.InitialDirectory = DirTextBox.Text.Trim();
        }
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            _dirManuallyEdited = true;
            DirTextBox.Text = dlg.SelectedPath;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string name = NameTextBox.Text.Trim();
        string dir = DirTextBox.Text.Trim();

        if (string.IsNullOrEmpty(name))
        {
            WpfMessageBox.Show(this, "请输入标签名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrEmpty(dir))
        {
            WpfMessageBox.Show(this, "请选择或输入目标文件夹路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? parentId = (ParentTagCombo.SelectedItem as ParentOption)?.Id;
        MoveMode mode = MoveModeCombo.SelectedIndex == 1 ? MoveMode.MoveAndShortcut : MoveMode.Move;
        ConflictPolicy policy = ConflictCombo.SelectedIndex switch
        {
            1 => ConflictPolicy.Skip,
            2 => ConflictPolicy.Overwrite,
            _ => ConflictPolicy.Rename,
        };

        ResultTag = new TagRule
        {
            Id = _existing?.Id ?? Guid.NewGuid().ToString("N"),
            ParentId = parentId,
            Name = name,
            TargetDir = Path.GetFullPath(dir),
            Color = _selectedColor,
            MoveMode = mode,
            ConflictPolicy = policy,
            AutoCreateYearMonthSubDir = YearMonthChk.IsChecked == true,
            DeduplicateByContent = DeduplicateChk.IsChecked == true,
            RenameTemplate = RenameTemplateCombo.Text.Trim(),
            AutoRuleEnabled = AutoRuleChk.IsChecked == true,
            AutoMatchKeywords = KeywordsTextBox.Text.Trim(),
            AutoMatchExtensions = ExtensionsTextBox.Text.Trim(),
            SortOrder = _existing?.SortOrder ?? 0,
            CreatedAt = _existing?.CreatedAt ?? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
