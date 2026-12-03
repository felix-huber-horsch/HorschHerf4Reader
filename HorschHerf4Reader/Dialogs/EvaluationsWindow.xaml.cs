using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HorschHerf4Reader.Settings;
using HorschHerf4Reader.Storage;

namespace HorschHerf4Reader.Dialogs;

/// <summary>Lists the evaluations in the current database; returns the one to open via <see cref="SelectedId"/>.</summary>
public partial class EvaluationsWindow : Window
{
    private List<EvaluationSummary> _all = [];
    private EvaluationStore? _store;

    public long? SelectedId { get; private set; }

    /// <summary>The store in use when the dialog closes (may differ if the database was changed in here).</summary>
    public EvaluationStore? Store => _store;

    public EvaluationsWindow()
    {
        InitializeComponent();
        Reload();
        Loaded += (_, _) => SearchBox.Focus();
    }

    private void Reload()
    {
        DatabaseText.Text = AppSettings.DatabasePath;
        DatabaseText.ToolTip = AppSettings.DatabasePath;
        try
        {
            _store = new EvaluationStore(AppSettings.DatabasePath);
            _all = _store.List();
            EmptyText.Text = "No evaluations saved in this database yet.\nSelect files in the main window and click \"Save evaluation…\".";
        }
        catch (Exception ex)
        {
            _store = null;
            _all = [];
            EmptyText.Text = $"The database cannot be opened:\n{ex.Message}\n\nUse \"Change database…\" to pick another one.";
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var terms = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rows = _all.Where(e => terms.All(t =>
            e.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
            e.Comment.Contains(t, StringComparison.OrdinalIgnoreCase) ||
            e.FileNames.Contains(t, StringComparison.OrdinalIgnoreCase) ||
            e.CreatedBy.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();

        EvalGrid.ItemsSource = rows;
        CountText.Text = terms.Length > 0 ? $"{rows.Count} of {_all.Count}" : $"{_all.Count} evaluation(s)";
        EmptyText.Visibility = _all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count > 0) EvalGrid.SelectedIndex = 0;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool has = EvalGrid.SelectedItem is EvaluationSummary;
        LoadButton.IsEnabled = has;
        DeleteButton.IsEnabled = has;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void EvalGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void EvalGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: EvaluationSummary }) Load_Click(sender, e);
    }

    private void Load_Click(object sender, RoutedEventArgs e)
    {
        if (EvalGrid.SelectedItem is not EvaluationSummary s) return;
        SelectedId = s.Id;
        DialogResult = true;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (EvalGrid.SelectedItem is not EvaluationSummary s || _store == null) return;
        var answer = MessageBox.Show(this,
            $"Delete the evaluation \"{s.Name}\" ({s.FileCount} file(s), saved {s.CreatedAt:dd.MM.yyyy HH:mm} by {s.CreatedBy})?\n\n" +
            "This removes it from the database for everyone using this file and cannot be undone.",
            "Delete evaluation", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        try { _store.Delete(s.Id); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Delete failed", MessageBoxButton.OK, MessageBoxImage.Error); }
        Reload();
    }

    private void ChangeDatabase_Click(object sender, RoutedEventArgs e)
    {
        if (new DatabaseWindow { Owner = this }.ShowDialog() == true) Reload();
    }
}
