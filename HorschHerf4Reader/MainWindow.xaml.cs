using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HorschHerf4Reader.Dialogs;
using HorschHerf4Reader.Herf4;
using HorschHerf4Reader.Settings;
using HorschHerf4Reader.Storage;
using Microsoft.Win32;
using ScottPlot;
using Color = ScottPlot.Color;

namespace HorschHerf4Reader;

public partial class MainWindow : Window
{
    // 16 well-distinguishable colours per theme, so 12-channel files get no duplicates
    private static Color[] Palette => Theme.Palette;
    private static readonly LinePattern[] FilePatterns = [LinePattern.Solid, LinePattern.Dashed, LinePattern.Dotted, LinePattern.DenselyDashed];

    private readonly ObservableCollection<FileEntry> _files = [];
    private readonly ObservableCollection<ChannelToggle> _channelToggles = [];
    private readonly HashSet<string> _hiddenChannels = [];
    private List<Herf4File> _selected = [];

    // chart interaction
    private readonly List<Series> _series = [];
    private ScottPlot.Plottables.Marker? _hoverMarker;
    private ScottPlot.Plottables.VerticalLine? _pinLine;
    private double? _pinnedTime;
    private Point _leftDownPos;
    private Series? _hovered;
    private int _hoveredIndex;

    /// <summary>One plotted line: which file/channel it is and which y-axis it uses.</summary>
    private sealed record Series(Herf4File File, Herf4Channel Channel, IYAxis YAxis, Color Color)
    {
        public double Period => File.RateMs / 1000.0;
    }

    public MainWindow()
    {
        InitializeComponent();
        FileList.ItemsSource = _files;
        ChannelList.ItemsSource = _channelToggles;
        StyleChart(TimePlot.Plot);
        StyleChart(BarPlot.Plot);
        UpdateThemeButton();
        UpdateDatabaseButton();
        Theme.Changed += OnThemeChanged;
        Closed += (_, _) => Theme.Changed -= OnThemeChanged;

        // allow "HorschHerf4Reader.exe file1.herf4 file2.herf4" / "Open with…"
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (args.Length > 0) Loaded += (_, _) => LoadPaths(args);
    }

    // ---------------------------------------------------------------- loading

    private void LoadPaths(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
                files.AddRange(Directory.EnumerateFiles(p, "*.herf4", SearchOption.AllDirectories).Order());
            else if (File.Exists(p))
                files.Add(p);
        }

        if (files.Count == 0)
        {
            StatusText.Text = "No .herf4 files found in the dropped items.";
            return;
        }

        Mouse.OverrideCursor = Cursors.Wait;
        var added = new List<FileEntry>();
        int failed = 0;
        try
        {
            foreach (var path in files)
            {
                var existing = _files.FirstOrDefault(f => string.Equals(f.Key, path, StringComparison.OrdinalIgnoreCase));
                if (existing != null) _files.Remove(existing);   // re-dropping reloads the file

                FileEntry entry;
                try { entry = new FileEntry(path, path, Herf4File.Load(path), null); }
                catch (Exception ex) { entry = new FileEntry(path, path, null, ex.Message); failed++; }
                _files.Add(entry);
                added.Add(entry);
            }
        }
        finally { Mouse.OverrideCursor = null; }

        StatusText.Text = $"Loaded {added.Count - failed} file(s)" + (failed > 0 ? $", {failed} failed – see file list" : "");

        // select the newly loaded files
        FileList.SelectedItems.Clear();
        foreach (var e in added.Where(a => a.File != null)) FileList.SelectedItems.Add(e);
        if (FileList.SelectedItems.Count == 0 && added.Count > 0) FileList.SelectedItem = added[^1];
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) LoadPaths(paths);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "HMG 4000 measurement (*.herf4)|*.herf4|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) == true) LoadPaths(dlg.FileNames);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in FileList.SelectedItems.Cast<FileEntry>().ToList()) _files.Remove(item);
        if (_files.Count > 0) FileList.SelectedIndex = 0;
    }

    private void FileList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) Remove_Click(sender, e);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _files.Clear();

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_selected.Count == 0) return;
        if (_selected.Count == 1)
        {
            var f = _selected[0];
            var dlg = new SaveFileDialog
            {
                Filter = "CSV (*.csv)|*.csv",
                FileName = Path.ChangeExtension(f.FileName, ".csv"),
                InitialDirectory = Path.GetDirectoryName(f.FilePath),
            };
            if (dlg.ShowDialog(this) != true) return;
            f.ExportCsv(dlg.FileName);
            StatusText.Text = $"Exported {dlg.FileName}";
        }
        else
        {
            var dlg = new OpenFolderDialog { Title = "Export CSV files to folder" };
            if (dlg.ShowDialog(this) != true) return;
            foreach (var f in _selected)
                f.ExportCsv(Path.Combine(dlg.FolderName, Path.ChangeExtension(f.FileName, ".csv")));
            StatusText.Text = $"Exported {_selected.Count} CSV files to {dlg.FolderName}";
        }
    }

    // ---------------------------------------------------------------- saved evaluations (SQLite)

    private EvaluationStore? _store;

    /// <summary>The store for the configured database; opened (and created) on first use.</summary>
    private EvaluationStore GetStore()
    {
        if (_store == null || !string.Equals(_store.DatabasePath, AppSettings.DatabasePath, StringComparison.OrdinalIgnoreCase))
            _store = new EvaluationStore(AppSettings.DatabasePath);
        return _store;
    }

    private void UpdateDatabaseButton()
    {
        string path = AppSettings.DatabasePath;
        // TextBlock, not a plain string: in button content '_' would be taken as an access key and disappear
        DatabaseButton.Content = new TextBlock { Text = $"🗄  {Path.GetFileName(path)}" };
        DatabaseButton.ToolTip = $"Evaluation database:\n{path}\n" +
            (AppSettings.UserDatabasePath != null ? "(your own choice)" : "(default from appsettings.json)") +
            "\n\nClick to choose another database, e.g. one a colleague gave you.";
    }

    private void Database_Click(object sender, RoutedEventArgs e)
    {
        if (new DatabaseWindow { Owner = this }.ShowDialog() != true) return;
        _store = null;
        UpdateDatabaseButton();
        StatusText.Text = $"Using database {AppSettings.DatabasePath}";
    }

    private void SaveEvaluation_Click(object sender, RoutedEventArgs e)
    {
        if (_selected.Count == 0) return;
        EvaluationStore store;
        try { store = GetStore(); }
        catch (Exception ex)
        {
            ShowError("The evaluation database cannot be opened", ex, "Choose another one with the database button in the header.");
            return;
        }

        string suggested = _selected.Count == 1
            ? Path.GetFileNameWithoutExtension(_selected[0].FileName)
            : $"Comparison of {_selected.Count} files";
        var dlg = new SaveEvaluationWindow(suggested, _selected.Select(f => f.FileName).ToList(), store.DatabasePath) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var view = new ViewState(ChannelNames().Where(_hiddenChannels.Contains).ToList(), _pinnedTime);
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            store.Save(dlg.EvaluationName, dlg.Comment, _selected, view);
            StatusText.Text = $"Saved evaluation \"{dlg.EvaluationName}\" ({_selected.Count} file(s)) to {store.DatabasePath}";
        }
        catch (Exception ex) { ShowError("Saving the evaluation failed", ex); }
        finally { Mouse.OverrideCursor = null; }
    }

    private void Evaluations_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new EvaluationsWindow { Owner = this };
        bool ok = dlg.ShowDialog() == true;
        UpdateDatabaseButton();   // the database may have been changed in the dialog
        if (!ok || dlg.SelectedId is not long id || dlg.Store is not { } store) return;

        Mouse.OverrideCursor = Cursors.Wait;
        try { OpenEvaluation(store.Load(id), store.DatabasePath); }
        catch (Exception ex) { ShowError("Opening the evaluation failed", ex); }
        finally { Mouse.OverrideCursor = null; }
    }

    private void OpenEvaluation(LoadedEvaluation ev, string databasePath)
    {
        var added = new List<FileEntry>();
        for (int i = 0; i < ev.Files.Count; i++)
        {
            string key = $"db|{databasePath}|{ev.Summary.Id}|{i}";
            var existing = _files.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
            if (existing != null) _files.Remove(existing);   // opening again replaces it
            var entry = new FileEntry(key, ev.Files[i].FilePath, ev.Files[i], null, ev.Summary, databasePath);
            _files.Add(entry);
            added.Add(entry);
        }

        // restore the saved view: hidden channels, then (after the selection rebuilt the chart) the pinned time
        foreach (var name in ev.Files.SelectMany(f => f.Channels).Select(c => c.Name).Distinct())
        {
            if (ev.View.HiddenChannels.Contains(name)) _hiddenChannels.Add(name); else _hiddenChannels.Remove(name);
        }
        FileList.SelectedItems.Clear();
        foreach (var a in added) FileList.SelectedItems.Add(a);
        if (ev.View.PinnedTime is double t) SetPin(t);

        StatusText.Text = $"Opened evaluation \"{ev.Summary.Name}\" ({ev.Files.Count} file(s), saved " +
                          $"{ev.Summary.CreatedAt:dd.MM.yyyy HH:mm} by {ev.Summary.CreatedBy})";
    }

    /// <summary>Shows name and comment when all selected files come from the same saved evaluation.</summary>
    private void UpdateEvaluationBanner(List<FileEntry> entries)
    {
        var evals = entries.Select(e => e.Evaluation).Distinct().ToList();
        if (evals is [{ } ev])
        {
            EvaluationTitle.Text = $"🗄  {ev.Name}   ·   saved {ev.CreatedAt:dd.MM.yyyy HH:mm} by {ev.CreatedBy}";
            EvaluationComment.Text = ev.Comment;
            EvaluationComment.Visibility = string.IsNullOrWhiteSpace(ev.Comment) ? Visibility.Collapsed : Visibility.Visible;
            EvaluationBanner.Visibility = Visibility.Visible;
        }
        else
        {
            EvaluationBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowError(string title, Exception ex, string? hint = null) =>
        MessageBox.Show(this, ex.Message + (hint != null ? "\n\n" + hint : ""), title, MessageBoxButton.OK, MessageBoxImage.Error);

    // ---------------------------------------------------------------- selection → views

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var entries = FileList.SelectedItems.Cast<FileEntry>().ToList();
        _selected = entries.Where(x => x.File != null).Select(x => x.File!).ToList();

        RemoveButton.IsEnabled = entries.Count > 0;
        ExportButton.IsEnabled = _selected.Count > 0;
        SaveEvaluationButton.IsEnabled = _selected.Count > 0;
        UpdateEvaluationBanner(entries);

        bool show = _selected.Count > 0;
        DetailView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = show || entries.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!show)
        {
            if (entries.Count > 0) StatusText.Text = entries[0].Error ?? "";
            return;
        }

        _pinnedTime = null;
        UpdateHeader();
        UpdateChannelToggles();
        UpdatePinnedValues();
        UpdateTimePlot();
        UpdateStatistics();
        UpdateDataTable();
        InfoTextBox.Text = string.Join(Environment.NewLine + Environment.NewLine,
            _selected.Select(f => $"##### {f.FilePath}{Environment.NewLine}{f.InfoText}"));
    }

    private void UpdateHeader()
    {
        if (_selected.Count == 1)
        {
            var f = _selected[0];
            DetailTitle.Text = f.FileName;
            FactsPanel.ItemsSource = new[]
            {
                new Fact("Started", f.Start?.ToString("dd.MM.yyyy  HH:mm:ss") ?? "–"),
                new Fact("Duration", $"{f.DurationSeconds:0.##} s"),
                new Fact("Sample rate", $"{f.RateMs} ms  ({1000.0 / f.RateMs:0.#} Hz)"),
                new Fact("Samples", f.SampleCount.ToString("N0")),
                new Fact("Channels", f.Channels.Count.ToString()),
                new Fact("Device", string.IsNullOrEmpty(f.Device) ? "–" : f.Device),
            };
        }
        else
        {
            DetailTitle.Text = $"Comparing {_selected.Count} files";
            var starts = _selected.Where(f => f.Start.HasValue).Select(f => f.Start!.Value).ToList();
            FactsPanel.ItemsSource = new[]
            {
                new Fact("Period", starts.Count > 0 ? $"{starts.Min():dd.MM.yyyy HH:mm} – {starts.Max():dd.MM.yyyy HH:mm}" : "–"),
                new Fact("Durations", string.Join(" / ", _selected.Select(f => $"{f.DurationSeconds:0.##}").Distinct()) + " s"),
                new Fact("Sample rates", string.Join(" / ", _selected.Select(f => f.RateMs).Distinct()) + " ms"),
                new Fact("Channels", string.Join(" / ", _selected.Select(f => f.Channels.Count).Distinct())),
            };
        }
    }

    // ---------------------------------------------------------------- time series chart

    /// <summary>Applies the current theme's colours; call after all axes have been added.</summary>
    private static void StyleChart(Plot plot)
    {
        plot.FigureBackground.Color = Theme.PlotBg;
        plot.DataBackground.Color = Theme.PlotBg;
        plot.Grid.MajorLineColor = Theme.PlotGrid;
        plot.Axes.Color(Theme.PlotAxis);
        plot.Axes.Top.FrameLineStyle.Width = 0;
        plot.Legend.BackgroundColor = Theme.PlotBg;
        plot.Legend.FontColor = Theme.PlotAxis;
        plot.Legend.OutlineColor = Theme.PlotGrid;
    }

    // ---------------------------------------------------------------- light / dark mode

    private void ThemeToggle_Click(object sender, RoutedEventArgs e) => Theme.Toggle();

    private void UpdateThemeButton() => ThemeToggleButton.Content = Theme.IsDark ? "☀  Light mode" : "☾  Dark mode";

    private void OnThemeChanged()
    {
        UpdateThemeButton();
        StyleChart(TimePlot.Plot);
        StyleChart(BarPlot.Plot);
        if (_selected.Count > 0)
        {
            // series colours come from the theme palette → rebuild the colour-dependent parts
            UpdateChannelToggles();
            UpdatePinnedValues();
            UpdateTimePlot();
            UpdateBarPlot();
        }
        TimePlot.Refresh();
        BarPlot.Refresh();
    }

    /// <summary>Distinct channel names over all selected files, in first-seen order.</summary>
    private List<string> ChannelNames() =>
        _selected.SelectMany(f => f.Channels.Select(c => c.Name)).Distinct().ToList();

    private void UpdateChannelToggles()
    {
        foreach (var t in _channelToggles) t.PropertyChanged -= ChannelToggle_Changed;
        _channelToggles.Clear();

        var names = ChannelNames();
        for (int i = 0; i < names.Count; i++)
        {
            var ch = _selected.SelectMany(f => f.Channels).First(c => c.Name == names[i]);
            var color = Palette[i % Palette.Length];
            var t = new ChannelToggle(names[i], $"{ch.Letter}  {ch.DisplayName}",
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(color.R, color.G, color.B)),
                !_hiddenChannels.Contains(names[i]));
            t.PropertyChanged += ChannelToggle_Changed;
            _channelToggles.Add(t);
        }

        LineStyleHint.Text = _selected.Count > 1
            ? "Line style per file:\n" + string.Join("\n", _selected.Select((f, i) => $"{PatternName(i)}  {f.FileName}"))
            : "";
    }

    private static string PatternName(int i) => (i % FilePatterns.Length) switch
    {
        0 => "───", 1 => "– – –", 2 => "·····", _ => "-- --",
    };

    private void ChannelToggle_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ChannelToggle t) return;
        if (t.IsVisible) _hiddenChannels.Remove(t.Name); else _hiddenChannels.Add(t.Name);
        UpdateTimePlot();
    }

    private void AllChannels_Click(object sender, RoutedEventArgs e) => SetAllChannels(true);
    private void NoChannels_Click(object sender, RoutedEventArgs e) => SetAllChannels(false);

    private void SetAllChannels(bool visible)
    {
        foreach (var t in _channelToggles) t.PropertyChanged -= ChannelToggle_Changed;
        foreach (var t in _channelToggles)
        {
            t.IsVisible = visible;
            if (visible) _hiddenChannels.Remove(t.Name); else _hiddenChannels.Add(t.Name);
        }
        foreach (var t in _channelToggles) t.PropertyChanged += ChannelToggle_Changed;
        UpdateTimePlot();
    }

    private void UpdateTimePlot()
    {
        _series.Clear();
        _hovered = null;
        HoverBox.Visibility = Visibility.Collapsed;
        TimePlot.Reset();
        var plot = TimePlot.Plot;

        var names = ChannelNames();
        var axes = new Dictionary<string, ScottPlot.IYAxis>();
        int rightAxes = 0;

        IYAxis AxisFor(string unit)
        {
            if (axes.TryGetValue(unit, out var a)) return a;
            a = axes.Count == 0 ? plot.Axes.Left
                : rightAxes++ == 0 ? plot.Axes.Right
                : plot.Axes.AddRightAxis();
            a.Label.Text = string.IsNullOrEmpty(unit) ? "(no unit)" : unit;
            a.Label.FontSize = 13;
            axes[unit] = a;
            return a;
        }

        for (int fi = 0; fi < _selected.Count; fi++)
        {
            var f = _selected[fi];
            foreach (var ch in f.Channels)
            {
                if (_hiddenChannels.Contains(ch.Name)) continue;
                int ci = names.IndexOf(ch.Name);
                var sig = plot.Add.Signal(ch.Values, f.RateMs / 1000.0, Palette[ci % Palette.Length]);
                sig.LineWidth = 1.5f;
                sig.LinePattern = FilePatterns[fi % FilePatterns.Length];
                sig.LegendText = _selected.Count > 1 ? $"{ch.Name} · {Path.GetFileNameWithoutExtension(f.FileName)}" : ch.Name;
                sig.Axes.YAxis = AxisFor(ch.Unit);
                _series.Add(new Series(f, ch, sig.Axes.YAxis, Palette[ci % Palette.Length]));
            }
        }

        // hover marker (moved around on mouse move) and the pinned time line
        _hoverMarker = plot.Add.Marker(0, 0, MarkerShape.FilledCircle, 14, Theme.PlotAxis);
        _hoverMarker.MarkerLineWidth = 2.5f;
        _hoverMarker.MarkerLineColor = Theme.PlotBg;   // background-coloured ring keeps the dot visible among dense lines
        _hoverMarker.IsVisible = false;
        _hoverMarker.LegendText = "";
        _pinLine = plot.Add.VerticalLine(_pinnedTime ?? 0, 1.5f, Theme.PinLine, LinePattern.Dashed);
        _pinLine.IsVisible = _pinnedTime.HasValue;
        _pinLine.LegendText = "";

        plot.Axes.Bottom.Label.Text = "Time [s]";
        plot.Axes.Bottom.Label.FontSize = 13;
        // single file: the channel list on the left is the legend
        if (_selected.Count > 1 && _series.Count <= 24)
            plot.ShowLegend(Edge.Bottom);
        else
            plot.HideLegend();
        StyleChart(plot);   // after the extra y-axes exist, so they get the theme colours too
        plot.Axes.AutoScale();
        TimePlot.Refresh();
    }

    // ---------------------------------------------------------------- chart interaction: hover + click-to-pin

    private const float HoverRadiusPx = 20;

    private void TimePlot_MouseMove(object sender, MouseEventArgs e)
    {
        var nearest = FindNearest(e.GetPosition(TimePlot));
        if (nearest is null)
        {
            HideHover();
            return;
        }

        var (s, i) = nearest.Value;
        double t = i * s.Period, v = s.Channel.Values[i];
        if (_hovered != s || _hoveredIndex != i)
        {
            _hovered = s;
            _hoveredIndex = i;
            _hoverMarker!.Location = new Coordinates(t, v);
            _hoverMarker.Axes.YAxis = s.YAxis;
            _hoverMarker.MarkerFillColor = s.Color;
            _hoverMarker.IsVisible = true;
            TimePlot.Refresh();

            HoverSwatch.Fill = ToBrush(s.Color);
            HoverTitle.Text = $"{s.Channel.Letter}  {s.Channel.Name}";
            HoverFile.Text = s.File.FileName;
            HoverFile.Visibility = _selected.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            HoverValue.Text = $"{v:0.000} {s.Channel.Unit}".Trim();
            HoverTime.Text = $"t = {t:0.00#} s   ·   sample #{i:N0}";
        }

        // place the box next to the point, flipped so it stays inside the plot
        var pt = DataToDip(s, t, v);
        HoverBox.Visibility = Visibility.Visible;
        HoverBox.UpdateLayout();
        double x = pt.X + 14, y = pt.Y - HoverBox.ActualHeight - 10;
        if (x + HoverBox.ActualWidth > TimePlot.ActualWidth) x = pt.X - HoverBox.ActualWidth - 14;
        if (y < 0) y = pt.Y + 14;
        Canvas.SetLeft(HoverBox, x);
        Canvas.SetTop(HoverBox, y);
    }

    private void TimePlot_MouseLeave(object sender, MouseEventArgs e) => HideHover();

    private void HideHover()
    {
        HoverBox.Visibility = Visibility.Collapsed;
        if (_hovered is null) return;
        _hovered = null;
        if (_hoverMarker != null) _hoverMarker.IsVisible = false;
        TimePlot.Refresh();
    }

    // a click (press + release without dragging) pins the time; dragging still pans
    private void TimePlot_LeftDown(object sender, MouseButtonEventArgs e) => _leftDownPos = e.GetPosition(TimePlot);

    private void TimePlot_LeftUp(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(TimePlot);
        if ((pos - _leftDownPos).Length > 4 || _series.Count == 0) return;

        double t;
        if (_hovered != null)
        {
            t = _hoveredIndex * _hovered.Period;     // snap to the hovered sample
        }
        else
        {
            var plot = TimePlot.Plot;
            var rect = plot.RenderManager.LastRender.DataRect;
            float px = (float)(pos.X * TimePlot.DisplayScale), py = (float)(pos.Y * TimePlot.DisplayScale);
            if (!rect.Contains(px, py)) return;
            double p = _series[0].Period;
            t = Math.Round(plot.Axes.Bottom.GetCoordinate(px, rect) / p) * p;
            t = Math.Clamp(t, 0, (_series[0].File.SampleCount - 1) * p);
        }
        SetPin(t);
    }

    private void ClearPin_Click(object sender, RoutedEventArgs e) => SetPin(null);

    private void SetPin(double? t)
    {
        _pinnedTime = t;
        if (_pinLine != null)
        {
            _pinLine.IsVisible = t.HasValue;
            if (t.HasValue) _pinLine.X = t.Value;
            TimePlot.Refresh();
        }
        UpdatePinnedValues();
    }

    /// <summary>Shows each channel's value at the pinned time in the channel list ("a / b" when comparing files).</summary>
    private void UpdatePinnedValues()
    {
        PinPanel.Visibility = _pinnedTime.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (_pinnedTime is not double t)
        {
            foreach (var tg in _channelToggles) tg.ValueText = "";
            return;
        }

        PinTimeText.Text = $"t = {t:0.00#} s";
        foreach (var tg in _channelToggles)
        {
            var parts = new List<string>();
            string unit = "";
            foreach (var f in _selected)
            {
                var ch = f.Channels.FirstOrDefault(c => c.Name == tg.Name);
                if (ch == null) { parts.Add("–"); continue; }
                int i = (int)Math.Round(t * 1000.0 / f.RateMs);
                parts.Add(i >= 0 && i < ch.Values.Length ? ch.Values[i].ToString("0.000") : "–");
                unit = ch.Unit;
            }
            tg.ValueText = $"{string.Join(" / ", parts)} {unit}".Trim();
        }
    }

    /// <summary>Nearest plotted sample to the mouse (screen distance), or null if none is within the hover radius.</summary>
    private (Series, int)? FindNearest(Point mouseDip)
    {
        if (_series.Count == 0) return null;
        var plot = TimePlot.Plot;
        var rect = plot.RenderManager.LastRender.DataRect;
        float scale = TimePlot.DisplayScale;
        float mx = (float)(mouseDip.X * scale), my = (float)(mouseDip.Y * scale);
        if (rect.Width <= 0 || !rect.Contains(mx, my)) return null;

        var xAxis = plot.Axes.Bottom;
        double tMouse = xAxis.GetCoordinate(mx, rect);
        (Series, int)? best = null;
        double bestDist = HoverRadiusPx * scale;

        foreach (var s in _series)
        {
            var values = s.Channel.Values;
            double pxPerSample = Math.Abs(xAxis.GetPixel(s.Period, rect) - xAxis.GetPixel(0, rect));
            int window = (int)Math.Min(500, Math.Ceiling(bestDist / Math.Max(pxPerSample, 1e-6)) + 1);
            int center = (int)Math.Round(tMouse / s.Period);
            for (int i = Math.Max(0, center - window); i <= Math.Min(values.Length - 1, center + window); i++)
            {
                float px = xAxis.GetPixel(i * s.Period, rect);
                float py = s.YAxis.GetPixel(values[i], rect);
                double d = Math.Sqrt((px - mx) * (px - mx) + (py - my) * (py - my));
                if (d < bestDist) { bestDist = d; best = (s, i); }
            }
        }
        return best;
    }

    private Point DataToDip(Series s, double t, double v)
    {
        var plot = TimePlot.Plot;
        var rect = plot.RenderManager.LastRender.DataRect;
        float scale = TimePlot.DisplayScale;
        return new Point(plot.Axes.Bottom.GetPixel(t, rect) / scale, s.YAxis.GetPixel(v, rect) / scale);
    }

    private static SolidColorBrush ToBrush(Color c) => new(System.Windows.Media.Color.FromRgb(c.R, c.G, c.B));

    // ---------------------------------------------------------------- statistics

    private void UpdateStatistics()
    {
        var rows = new List<StatRow>();
        foreach (var f in _selected)
        {
            // mean over channels of the same unit → how far each channel deviates (relevant for cross distribution)
            var groupMeans = f.Channels.GroupBy(c => c.Unit)
                .Where(g => g.Count() > 1)
                .ToDictionary(g => g.Key, g => g.Average(c => c.Mean));

            foreach (var c in f.Channels)
            {
                string dev = groupMeans.TryGetValue(c.Unit, out var gm) && gm != 0
                    ? ((c.Mean - gm) / gm * 100).ToString("+0.0;-0.0;0.0", CultureInfo.CurrentCulture) + " %"
                    : "";
                rows.Add(new StatRow(f.FileName, c.Letter, c.Name, c.Unit,
                    $"{c.RangeMin:0.##} … {c.RangeMax:0.##}", c.Min, c.Mean, c.Max, c.StdDev, dev));
            }
        }
        StatsGrid.ItemsSource = rows;
        StatsFileColumn.Visibility = _selected.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        // units that have more than one channel are worth comparing in a bar chart
        var units = _selected.SelectMany(f => f.Channels).GroupBy(c => c.Unit)
            .OrderByDescending(g => g.Select(c => c.Name).Distinct().Count())
            .Select(g => g.Key).ToList();
        var previous = UnitCombo.SelectedItem as string;
        UnitCombo.ItemsSource = units.Select(u => string.IsNullOrEmpty(u) ? "(none)" : u).ToList();
        UnitCombo.SelectionChanged -= UnitCombo_SelectionChanged;
        UnitCombo.SelectedIndex = previous != null && UnitCombo.Items.Contains(previous) ? UnitCombo.Items.IndexOf(previous) : 0;
        UnitCombo.SelectionChanged += UnitCombo_SelectionChanged;
        UpdateBarPlot();   // always redraw: the combo keeps its selection when only the files change
    }

    private void UnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateBarPlot();

    private void UpdateBarPlot()
    {
        BarPlot.Reset();
        var plot = BarPlot.Plot;
        StyleChart(plot);
        SpreadText.Text = "";
        if (UnitCombo.SelectedItem is not string label || _selected.Count == 0) { BarPlot.Refresh(); return; }
        string unit = label == "(none)" ? "" : label;

        var names = _selected.SelectMany(f => f.Channels).Where(c => c.Unit == unit).Select(c => c.Name).Distinct().ToList();
        int nf = _selected.Count;
        var bars = new List<Bar>();
        var spreads = new List<string>();
        double lo = double.MaxValue, hi = double.MinValue;

        for (int fi = 0; fi < nf; fi++)
        {
            var f = _selected[fi];
            var means = new List<double>();
            for (int ci = 0; ci < names.Count; ci++)
            {
                var ch = f.Channels.FirstOrDefault(c => c.Name == names[ci]);
                if (ch == null) continue;
                means.Add(ch.Mean);
                lo = Math.Min(lo, ch.Mean);
                hi = Math.Max(hi, ch.Mean);
                bars.Add(new Bar
                {
                    Position = ci * (nf + 1) + fi,
                    Value = ch.Mean,
                    FillColor = nf > 1 ? Palette[fi % Palette.Length] : Palette[names.IndexOf(ch.Name) % Palette.Length],
                    LineWidth = 0,
                });
            }

            if (means.Count > 1)
            {
                double avg = means.Average();
                double sd = Math.Sqrt(means.Sum(m => (m - avg) * (m - avg)) / (means.Count - 1));
                string cv = avg != 0 ? $", CV {sd / avg * 100:0.0} %" : "";
                if (nf == 1)
                {
                    plot.Add.HorizontalLine(avg, 1.5f, Theme.PlotRefLine, LinePattern.Dashed);
                }
                spreads.Add((nf > 1 ? $"{Path.GetFileNameWithoutExtension(f.FileName)}: " : "") +
                            (nf == 1 ? $"dashed line = average {avg:0.###} · " : "") + $"means {means.Min():0.###} … {means.Max():0.###} {unit} (Δ {means.Max() - means.Min():0.###}{cv})");
            }
        }

        plot.Add.Bars(bars);

        // label each channel group in the middle of its bars
        var ticks = names.Select((n, ci) => new Tick(ci * (nf + 1) + (nf - 1) / 2.0, n, true)).ToArray();
        plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(ticks);
        plot.Axes.Bottom.TickLabelStyle.Rotation = names.Count > 6 ? -30 : 0;
        plot.Axes.Bottom.TickLabelStyle.Alignment = names.Count > 6 ? Alignment.MiddleRight : Alignment.UpperCenter;
        plot.Axes.Bottom.MinimumSize = names.Count > 6 ? 90 : 30;
        plot.Axes.Left.Label.Text = unit == "" ? "Mean" : $"Mean [{unit}]";
        plot.Axes.Left.Label.FontSize = 13;

        if (nf > 1)
        {
            for (int fi = 0; fi < nf; fi++)
                plot.Legend.ManualItems.Add(new LegendItem
                {
                    LabelText = Path.GetFileNameWithoutExtension(_selected[fi].FileName),
                    FillColor = Palette[fi % Palette.Length],
                });
            plot.ShowLegend(Edge.Right);
        }

        plot.Axes.AutoScale();
        // zoom onto the means (± std. dev.) instead of starting at 0 – the differences are what matters
        if (bars.Count > 0)
        {
            double pad = Math.Max((hi - lo) * 0.25, Math.Abs(hi) * 0.01 + 1e-9);
            plot.Axes.SetLimitsY(lo - pad, hi + pad);
        }
        BarPlot.Refresh();
        SpreadText.Text = string.Join("   ·   ", spreads);
    }

    // ---------------------------------------------------------------- raw data

    private void UpdateDataTable()
    {
        var f = _selected[0];
        DataHint.Text = _selected.Count > 1
            ? $"Showing raw samples of {f.FileName} (first selected file)."
            : $"{f.SampleCount:N0} samples × {f.Channels.Count} channels";

        var table = new DataTable();
        table.Columns.Add(new DataColumn("t", typeof(double)) { Caption = "Time [s]" });
        for (int i = 0; i < f.Channels.Count; i++)
            table.Columns.Add(new DataColumn($"c{i}", typeof(double)) { Caption = f.Channels[i].DisplayName });

        table.BeginLoadData();
        for (int r = 0; r < f.SampleCount; r++)
        {
            var row = new object[f.Channels.Count + 1];
            row[0] = Math.Round(r * f.RateMs / 1000.0, 6);
            for (int i = 0; i < f.Channels.Count; i++) row[i + 1] = f.Channels[i].Values[r];
            table.Rows.Add(row);
        }
        table.EndLoadData();
        DataGrid.ItemsSource = table.DefaultView;
    }

    private void DataGrid_AutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (DataGrid.ItemsSource is DataView view && view.Table!.Columns[e.PropertyName] is { } col)
            e.Column.Header = new TextBlock { Text = col.Caption };   // TextBlock: '_' is not an access key
        if (e.Column is DataGridTextColumn tc)
        {
            tc.ElementStyle = (Style)FindResource("Num");
            ((System.Windows.Data.Binding)tc.Binding).StringFormat = e.PropertyName == "t" ? "0.00#" : "0.000";
        }
    }

    // ---------------------------------------------------------------- small view models

    private sealed record Fact(string Label, string Value);

    private sealed record StatRow(string File, string Letter, string Name, string Unit, string Range,
        double Min, double Mean, double Max, double StdDev, string Deviation);

    /// <summary>An entry in the file list: a .herf4 file from disk or a measurement from a saved evaluation.</summary>
    private sealed class FileEntry(string key, string filePath, Herf4File? file, string? error,
        EvaluationSummary? evaluation = null, string? databasePath = null)
    {
        /// <summary>Identity in the list: the file path, or database + evaluation + position.</summary>
        public string Key { get; } = key;
        public string FilePath { get; } = filePath;
        public string FileName => Path.GetFileName(FilePath);
        public Herf4File? File { get; } = file;
        public string? Error { get; } = error;
        public EvaluationSummary? Evaluation { get; } = evaluation;

        public string Summary => File is { } f
            ? (Evaluation is { } ev ? $"🗄 {ev.Name} · " : "") +
              $"{f.Start:dd.MM.yyyy HH:mm:ss} · {f.DurationSeconds:0.##} s · {f.Channels.Count} ch."
            : $"⚠ {Error}";

        public string ToolTipText => Evaluation is { } e
            ? $"From saved evaluation \"{e.Name}\" ({e.CreatedAt:dd.MM.yyyy HH:mm}, {e.CreatedBy})\nDatabase: {databasePath}\nOriginal file: {FilePath}"
            : FilePath;

        public bool HasError => File == null;
    }

    private sealed class ChannelToggle(string name, string label, Brush brush, bool visible) : INotifyPropertyChanged
    {
        public string Name { get; } = name;
        public string Label { get; } = label;
        public Brush Brush { get; } = brush;

        public bool IsVisible
        {
            get => visible;
            set { if (visible == value) return; visible = value; PropertyChanged?.Invoke(this, new(nameof(IsVisible))); }
        }

        private string _valueText = "";
        public string ValueText
        {
            get => _valueText;
            set { if (_valueText == value) return; _valueText = value; PropertyChanged?.Invoke(this, new(nameof(ValueText))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
