using System.Windows;
using System.Windows.Controls;

namespace HorschHerf4Reader.Dialogs;

/// <summary>Asks for name and comment of an evaluation that is about to be saved.</summary>
public partial class SaveEvaluationWindow : Window
{
    public string EvaluationName => NameBox.Text.Trim();
    public string Comment => CommentBox.Text.Trim();

    public SaveEvaluationWindow(string suggestedName, IReadOnlyList<string> fileNames, string databasePath)
    {
        InitializeComponent();
        NameBox.Text = suggestedName;
        InfoText.Text = $"Saves {fileNames.Count} file(s) including all measurement data, so it can be opened " +
                        $"without the original .herf4 files:\n  {string.Join("\n  ", fileNames)}\n\nDatabase: {databasePath}";
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) =>
        SaveButton.IsEnabled = NameBox.Text.Trim().Length > 0;

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
