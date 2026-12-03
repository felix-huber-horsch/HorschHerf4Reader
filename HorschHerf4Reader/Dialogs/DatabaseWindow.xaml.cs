using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HorschHerf4Reader.Settings;
using HorschHerf4Reader.Storage;
using Microsoft.Win32;

namespace HorschHerf4Reader.Dialogs;

/// <summary>Chooses the SQLite file used for evaluations; the choice overrides appsettings.json for this user.</summary>
public partial class DatabaseWindow : Window
{
    public DatabaseWindow()
    {
        InitializeComponent();
        DefaultPathRun.Text = AppSettings.DefaultDatabasePath;
        PathBox.Text = AppSettings.DatabasePath;
    }

    private string? CurrentPath
    {
        get
        {
            try { return string.IsNullOrWhiteSpace(PathBox.Text) ? null : AppSettings.ExpandPath(PathBox.Text); }
            catch { return null; }
        }
    }

    private void PathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var path = CurrentPath;
        OkButton.IsEnabled = path != null;
        StateText.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        StateText.Text = path == null ? "Invalid path."
            : File.Exists(path) ? "Existing file – its evaluations will be shown."
            : "File does not exist yet – a new, empty database will be created.";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var current = CurrentPath;
        // SaveFileDialog without overwrite prompt: allows picking an existing file or typing a new name
        var dlg = new SaveFileDialog
        {
            Title = "Choose or create evaluation database",
            Filter = "SQLite database (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|All files (*.*)|*.*",
            OverwritePrompt = false,
            CreatePrompt = false,
            FileName = current != null ? Path.GetFileName(current) : "evaluations.db",
            InitialDirectory = current != null && Directory.Exists(Path.GetDirectoryName(current)) ? Path.GetDirectoryName(current) : null,
        };
        if (dlg.ShowDialog(this) == true) PathBox.Text = dlg.FileName;
    }

    private void UseDefault_Click(object sender, RoutedEventArgs e) => PathBox.Text = AppSettings.DefaultDatabasePath;

    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        var path = CurrentPath;
        if (path == null) return;
        if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(Path.GetDirectoryName(path))) Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"");
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var path = CurrentPath;
        if (path == null) return;
        try
        {
            _ = new EvaluationStore(path);   // creates / validates the database before switching to it
        }
        catch (Exception ex)
        {
            StateText.Foreground = (System.Windows.Media.Brush)FindResource("Error");
            StateText.Text = $"Cannot use this file: {ex.Message}";
            return;
        }

        bool isDefault = string.Equals(path, AppSettings.DefaultDatabasePath, StringComparison.OrdinalIgnoreCase);
        AppSettings.UserDatabasePath = isDefault ? null : path;   // default → no per-user override
        DialogResult = true;
    }
}
