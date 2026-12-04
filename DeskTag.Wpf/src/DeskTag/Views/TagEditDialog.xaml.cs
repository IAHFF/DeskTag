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

    public TagRule ResultTag { get; private set; } = new();

    public TagEditDialog(TagRule? existing = null)
    {
        InitializeComponent();
        _existing = existing;
        Title = existing is null ? "新建标签" : $"编辑标签 - #{existing.Name}";

        BuildColorPalette();

        if (existing is not null)
        {
            NameTextBox.Text = existing.Name;
            DirTextBox.Text = existing.TargetDir;
            SelectColor(existing.Color);
            MoveModeCombo.SelectedIndex = existing.MoveMode == MoveMode.MoveAndShortcut ? 1 : 0;
            ConflictCombo.SelectedIndex = existing.ConflictPolicy switch
            {
                ConflictPolicy.Skip => 1,
                ConflictPolicy.Overwrite => 2,
                _ => 0,
            };
        }
        else
        {
            SelectColor(PresetColors[0].Hex);
            MoveModeCombo.SelectedIndex = 0;
            ConflictCombo.SelectedIndex = 0;
        }

        Loaded += (_, _) => NameTextBox.Focus();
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
            Name = name,
            TargetDir = Path.GetFullPath(dir),
            Color = _selectedColor,
            MoveMode = mode,
            ConflictPolicy = policy,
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
