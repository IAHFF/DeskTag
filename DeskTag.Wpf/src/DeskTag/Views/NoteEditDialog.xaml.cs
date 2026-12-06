using System.IO;
using System.Windows;
using DeskTag.Services;

namespace DeskTag.Views;

public partial class NoteEditDialog : Window
{
    public string ResultNote { get; private set; } = string.Empty;

    public NoteEditDialog(string filePath, string currentNote)
    {
        InitializeComponent();
        ThemeService.ApplyWindowTitleBarTheme(this);
        TargetNameText.Text = $"📝 {Path.GetFileName(filePath)}";
        NoteBox.Text = currentNote;
        Loaded += (_, _) =>
        {
            NoteBox.Focus();
            NoteBox.SelectAll();
        };
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ResultNote = string.Empty;
        DialogResult = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ResultNote = NoteBox.Text.Trim();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
