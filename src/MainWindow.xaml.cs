using Microsoft.Win32;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Diskly;

public partial class MainWindow : Window
{
    readonly Storage store;
    readonly Func<List<Volume>> getDrives;
    List<Snapshot> history = [];
    List<Volume> volumes = [];
    List<Snapshot> earlierOptions = [], laterOptions = [];
    Snapshot? selected, baseline;
    string root = "";
    bool ready, configuring, closing;
    CancellationTokenSource? active;
    Results? results;
    static readonly string[] Filters = ["Все изменения", "Выросло", "Уменьшилось", "Появилось", "Исчезло", "Перемещения"];
    static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    bool Comparing => Compare.IsChecked == true;
    bool Folders => FolderView.IsChecked == true;

    public MainWindow() : this(new Storage(Path.Combine(AppContext.BaseDirectory, "Data")){Journal=new NtfsChanges()}, Volume.Local) { }
    public MainWindow(Storage storage, Func<List<Volume>> drives)
    {
        store = storage;
        getDrives = drives;
        SourceInitialized += (_,_) => ((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this)).AddHook(WindowMessage);
        InitializeComponent();
        AccentChoice.ItemsSource=accents;
        CountChoice.ItemsSource=new[]{"Одна","Две","Три"};
        InitPreferences();
        InitializeWatch();
        InitMeter();
        SpeedCanvas.SizeChanged+=(_,_)=>PaintRates();
        SetTheme(store.LightTheme());
        PreviewKeyDown += CleanShortcut;
    }

    async void Start(object sender, RoutedEventArgs e)
    {
        if (ready) return;
        try
        {
            Lock(true);
            EmptyState("Подготовка обзора", "Загружаем диски и историю снимков…");
            await Reload();
            ready = true;
            Render();
            if(prefs.CheckAtStart) _=CheckRelease(true);
        }
        catch (Exception ex)
        {
            EmptyState("Не удалось открыть хранилище", "Проверьте права на запись в папку Diskly и перезапустите приложение.\n" + ex.Message);
        }
        finally { Lock(!ready); }
    }

    async Task Reload()
    {
        incoming=null;
        (history, volumes) = await Task.Run(() => (store.History(), getDrives()));
        if (root == "") root = (prefs.StartOnLatest?history.FirstOrDefault()?.Root:null) ?? volumes.FirstOrDefault()?.Root ?? "";
        if (root.Length > 0 && SelectedDisk < 0 && Path.GetPathRoot(root) == root && !history.Any(s => s.SameScope(root)))
            root = volumes.FirstOrDefault()?.Root ?? "";
        startIndex = Math.Max(0, SelectedDisk);
        PopulateDrives();
        HistoryList.ItemsSource = history;
        selected = history.FirstOrDefault(s => s.SameScope(root));
        SyncScope();
    }

    void SyncScope()
    {
        int index = SelectedDisk;
        if (index >= 0 && Wrap(index - startIndex) >= visibleCards)
        {
            startIndex = index;
            PopulateDrives();
        }
        foreach (RadioButton card in Drives.Children)
            card.IsChecked = card.Focusable && StringComparer.OrdinalIgnoreCase.Equals(root, ((Volume)card.DataContext).Root);
        Position.Text = index < 0 ? volumes.Count.ToString() : $"{index + 1} / {volumes.Count}";
        ScopeIcon.Data = (Geometry)FindResource(Path.GetPathRoot(root) == root ? "iDisk" : "iFolder");
        Scope.Text = root.Length > 0 ? Display.ShortPath(root, 52) : "Выберите папку на локальном диске";
        Scope.ToolTip = root;
        ScanButton.IsEnabled = watchScan==null && root.Length > 0 && volumes.Any(v => StringComparer.OrdinalIgnoreCase.Equals(v.Root,Path.GetPathRoot(root)));
        ScanButton.ToolTip = ScanButton.IsEnabled ? null : "Подключите диск или выберите другую папку";
    }

    void Lock(bool busy)
    {
        Pager.IsEnabled = StudySnapshot.IsEnabled = Navigation.IsEnabled = Overview.IsEnabled = Refresh.IsEnabled = Comparison.IsEnabled = !busy;
    }

    void PickDisk(object sender, RoutedEventArgs e) => SetScope(((Volume)((RadioButton)sender).DataContext).Root);
    void SetScope(string path)
    {
        root = path;
        selected = history.FirstOrDefault(s => s.SameScope(root));
        SyncScope();
        Render();
    }

    void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку для сканирования" };
        if (dialog.ShowDialog(this) != true) return;
        try { SetScope(Storage.Normalize(dialog.FolderName)); }
        catch (Exception ex) { Error(ex); }
    }

    void Error(Exception ex) => MessageBox.Show(this, ex.Message, "Diskly", MessageBoxButton.OK, MessageBoxImage.Warning);
    void Navigate(object sender, RoutedEventArgs e)
    {
        if (ready && !configuring) Render();
    }
    void BackHome(object sender, RoutedEventArgs e) => Home.IsChecked = true;

    void OpenSnapshot(object sender, RoutedEventArgs e)
    {
        selected = (Snapshot)((Button)sender).DataContext;
        root = selected.Root;
        SyncScope();
        Home.IsChecked = true;
    }

    void EmptyState(string title, string text)
    {
        PulsePanel.Visibility = CleanupPanel.Visibility = AnalysisPanel.Visibility = Visibility.Collapsed;
        ResultsView.Visibility = HistoryView.Visibility = Working.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
        EmptyTitle.Text = title;
        EmptyText.Text = text;
        GoHome.Visibility = Show(Home.IsChecked != true);
    }

    void Render()
    {
        if (!ready || closing) return;
        pulseLoad?.Cancel();
        StopHealth();
        if(!Cleaning && catalogScope!=null)
        {
            catalogScope=null;catalog=[];buckets=[];copies=null;shown=[];
            CleanGroups.ItemsSource=null;CleanFiles.ItemsSource=null;
        }
        AcceptIncoming();
        active?.Cancel();
        PulsePanel.Visibility = CleanupPanel.Visibility = StudySnapshot.Visibility = AnalysisPanel.Visibility = Notice.Visibility = ResultsView.Visibility = HistoryView.Visibility = Working.Visibility =
            Empty.Visibility = Comparison.Visibility = Totals.Visibility = Visibility.Collapsed;
        Overview.Visibility = Show(Home.IsChecked == true);
        Pager.Visibility = Show(Home.IsChecked == true && volumes.Count > 1);
        baseline = null;
        OptionsPanel.Visibility=Visibility.Collapsed;
        if (PrefsTab.IsChecked==true) OpenOptions();
        else if (Health.IsChecked==true) OpenHealth();
        else if (Pulse.IsChecked==true) OpenPulse();
        else if (Cleaning) OpenCleanup();
        else if (Studying) RenderStudy();
        else if (Log.IsChecked == true)
        {
            Heading.Text = "История снимков";
            HistoryView.Visibility = Visibility.Visible;
            PrepareHistory();
            if (history.Count == 0)
            {
                Chart.Children.Clear();
                ChartNote.Text = "Снимков пока нет. Для создания снимка запустите сканирование в обзоре.";
            }
        }
        else if (Comparing)
        {
            Heading.Text = "Сравнение снимков";
            if (history.Count == 0)
            {
                EmptyState("Нужны два снимка", "Просканируйте один и тот же диск или папку в разное время.");
                return;
            }
            configuring = true;
            var scopes = history.Select(s => s.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Scopes.ItemsSource = scopes.Select(p => Display.ShortPath(p, 32)).ToList();
            Scopes.Tag = scopes;
            Scopes.SelectedIndex = Math.Max(0, scopes.FindIndex(p => StringComparer.OrdinalIgnoreCase.Equals(root, p)));
            Comparison.Visibility = Visibility.Visible;
            configuring = false;
            SetPair();
        }
        else
        {
            Heading.Text = "Локальные диски";
            if (selected == null)
                EmptyState("Создайте первый снимок", "Нажмите «Сканировать», чтобы увидеть самые большие файлы и папки.\nСледующий снимок покажет, что изменилось.");
            else LoadRows();
        }
    }

    void AreaChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !configuring && Scopes.SelectedIndex >= 0)
        {
            root = ((List<string>)Scopes.Tag)[Scopes.SelectedIndex];
            selected = history.First(s => s.SameScope(root));
            SyncScope();
            SetPair();
        }
    }

    void SetPair()
    {
        configuring = true;
        string area = ((List<string>)Scopes.Tag)[Scopes.SelectedIndex];
        var matches = history.Where(s => s.SameScope(area)).ToList();
        if (selected == null || !matches.Contains(selected)) selected = matches[0];
        root = selected.Root;
        SyncScope();
        Scopes.ToolTip = root;
        if (matches.Count == 1)
        {
            active?.Cancel();
            baseline = null;
            Notice.Visibility = Totals.Visibility = Visibility.Collapsed;
            Earlier.ItemsSource = new[] { selected.Caption };
            Earlier.SelectedIndex = 0;
            Later.ItemsSource = new[] { "Нет второго снимка" };
            Later.SelectedIndex = 0;
            EmptyState("Первый снимок сохранён", "Повторите сканирование этой области. Diskly сравнит размеры и покажет, куда ушло место.");
            configuring = false;
            return;
        }
        int index = Math.Max(0, Math.Min(matches.IndexOf(selected), matches.Count - 2));
        earlierOptions = matches.Skip(1).ToList();
        Earlier.ItemsSource = earlierOptions.Select(s => s.Caption).ToList();
        Earlier.SelectedIndex = index;
        configuring = false;
        SetLater(matches[index].Id);
    }

    void EarlierChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!configuring && Earlier.SelectedIndex >= 0) SetLater(selected?.Id);
    }

    void SetLater(long? preferred)
    {
        configuring = true;
        baseline = earlierOptions[Earlier.SelectedIndex];
        laterOptions = history.Where(s => s.SameScope(root) && s.Id > baseline.Id).ToList();
        Later.ItemsSource = laterOptions.Select(s => s.Caption).ToList();
        Later.SelectedIndex = Math.Max(0, laterOptions.FindIndex(s => s.Id == preferred));
        configuring = false;
        ShowPair();
    }

    void LaterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!configuring && Later.SelectedIndex >= 0) ShowPair();
    }

    void ShowPair()
    {
        selected = laterOptions[Later.SelectedIndex];
        var first = baseline!;
        Totals.Visibility = Visibility.Visible;
        Sizes.Text = first.Size + "  →  " + selected.Size;
        long change = selected.Bytes - first.Bytes;
        Difference.Text = Display.Delta(change);
        Difference.SetResourceReference(TextBlock.ForegroundProperty,change > 0 ? "Increase" : change < 0 ? "Decrease" : "Muted");
        Available.Text = first.Free is long a && selected.Free is long b ? $"{Display.Size(a)}  →  {Display.Size(b)}" : "Нет данных";
        FreeTitle.Text = "Свободно на всём диске" + (selected.Free - first.Free is long delta ? "  ·  " + Display.Delta(delta) : "");
        LoadRows();
    }

    void KindChanged(object sender, RoutedEventArgs e)
    {
        if (ready && !configuring && selected != null) LoadRows();
    }
    void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!configuring && results != null) Fill();
    }

    void Fill()
    {
        if (results == null || selected == null) return;
        Change filter = Comparing ? (Change)Math.Max(0, Filter.SelectedIndex) : Change.All;
        var rows = results.Rows(filter);
        int count = results.Count(filter);
        string info = count > Results.Limit ? $"Показано {Results.Limit} из {Display.Count(count)}" : $"Найдено: {Display.Count(count)}";
        Summary.Text = Comparing ? info + (Folders ? "   ·   Папки включают вложенные данные" : "   ·   По величине изменения")
            : $"{selected.Caption}   ·   {info}   ·   {selected.ScanLabel}";
        Summary.ToolTip = Summary.Text;
        SetSelectionScope(selected);
        MarkOverview(rows);
        Rows.ItemsSource = rows;
        if (rows.Count > 0) Rows.ScrollIntoView(rows[0]);
        NoRows.Text = count > 0 ? "" : Comparing ? "Таких изменений нет" : Folders ? "Нет вложенных папок" : "Нет файлов";
    }

    void Busy(string title, bool cancel)
    {
        PulsePanel.Visibility = CleanupPanel.Visibility = AnalysisPanel.Visibility = Visibility.Collapsed;
        Empty.Visibility = ResultsView.Visibility = HistoryView.Visibility = Notice.Visibility = Visibility.Collapsed;
        Working.Visibility = Visibility.Visible;
        Job.Text = title;
        Location.Text = Details.Text = "";
        Cancel.IsEnabled = true;
        Cancel.Visibility = Show(cancel);
    }

    async void LoadRows()
    {
        if (selected == null || closing) return;
        active?.Cancel();
        using var cts = active = new CancellationTokenSource();
        var current = selected;
        var first = baseline;
        bool dirs = Folders;
        Busy(Comparing ? "Сравниваем снимки…" : "Загружаем снимок…", true);
        try
        {
            var loaded = await Task.Run(() => store.Read(current, first, dirs, cts.Token));
            if (cts.IsCancellationRequested) return;
            results = loaded;
            InsightBar.Visibility = Show(first != null && !dirs);
            InsightLine.Text = first != null && !dirs ? loaded.Insight : "";
            Working.Visibility = Visibility.Collapsed;
            ResultsView.Visibility = Visibility.Visible;
            StatusLabel.Visibility = WasLabel.Visibility = NowLabel.Visibility = Filter.Visibility = Show(Comparing);
            SizeLabel.Text = Comparing ? "Разница" : "Размер";
            ResultHeading.Text = Comparing ? "Что изменилось" : dirs ? "Самые большие папки" : "Самые большие файлы";
            configuring = true;
            Filter.ItemsSource = Filters.Select((s,i) => $"{s} · {Display.Count(loaded.Count((Change)i))}").ToList();
            Filter.SelectedIndex = 0;
            configuring = false;
            long skipped = current.Missed + current.Links + (first?.Missed ?? 0) + (first?.Links ?? 0);
            Notice.Visibility = Show(skipped > 0);
            IssueDetails.Visibility = Visibility.Visible;
            Message.Text = Comparing ? $"Пропусков: {Display.Count(skipped)}. Итоги неполные. Пропущенные пути исключены из списка изменений." : current.Skips;
            Fill();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) EmptyState("Не удалось прочитать снимок", ex.Message); }
        finally { if (active == cts) active = null; }
    }

    bool scanning;
    async void ScanClick(object sender, RoutedEventArgs e)
    {
        if (watchScan!=null || scanning || root == "") return;
        active?.Cancel();
        using var cts = active = new CancellationTokenSource();
        scanning = true;
        Lock(true);
        Busy("Сканируем…", true);
        Location.Text = root;
        var progress = new Progress<ScanProgress>(p =>
        {
            if (active != cts || cts.IsCancellationRequested) return;
            Details.Text = $"Файлов: {Display.Count(p.Files)}    ·    Папок: {Display.Count(p.Folders)}    ·    {Display.Size(p.Bytes)}    ·    Пропущено: {Display.Count(p.Missed + p.Links)}";
            Location.Text = p.Path;
        });
        try
        {
            bool full=FullScan.IsChecked==true;
            long id = await Task.Run(() => store.Scan(root, progress, cts.Token,full));
            Cancel.IsEnabled = false;
            await Reload();
            selected = history.Single(s => s.Id == id);
            configuring = true;
            FileView.IsChecked = true;
            if (prefs.CompareOnScan && history.Any(s => s.SameScope(root) && s.Id < id)) Compare.IsChecked = true;
            configuring = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closing) Error(ex); }
        finally
        {
            scanning = false;
            active = null;
            Lock(false);
            if (closing) Close(); else Render();
        }
    }

    async void RefreshClick(object sender, RoutedEventArgs e)
    {
        pulseLoad?.Cancel();
        active?.Cancel();
        Lock(true);
        OptionsPanel.Visibility=Visibility.Collapsed;
        StopHealth();
        Busy("Обновляем данные…", false);
        if (SystemParameters.ClientAreaAnimation)
        {
            var spin = new RotateTransform();
            RefreshIcon.RenderTransform = spin;
            spin.BeginAnimation(RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(0,360,TimeSpan.FromMilliseconds(460)));
        }
        try { await Reload(); }
        catch (Exception ex) { Error(ex); }
        finally { Lock(false); Render(); }
    }

    void CancelClick(object sender, RoutedEventArgs e)
    {
        active?.Cancel();
        Cancel.IsEnabled = false;
        if (scanning) Job.Text = "Отменяем сканирование…";
        else if (exporting) Job.Text = "Отменяем сохранение отчёта…";
        else EmptyState("Загрузка отменена", "Выберите снимок в истории, чтобы открыть его снова.");
    }

    void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (batchRunning) { active?.Cancel(); e.Cancel=true; return; }
        StopHealth();
        updateStop.Cancel();
        closing = true;
        watchTimer.Stop();watchScan?.Cancel();pulseLoad?.Cancel();
        active?.Cancel();
        e.Cancel = exporting || transfer!=null || scanning || maintaining || watchScan!=null;
    }

    void CopyPath(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Path.Combine(root, ((Entry)((Button)sender).DataContext).Relative)); }
        catch (Exception ex) { Error(ex); }
    }

    async void ShowIssues(object sender, RoutedEventArgs e)
    {
        var scans = new[] { baseline, selected }.OfType<Snapshot>().ToArray();
        try
        {
            var text = await Task.Run(() => string.Join("\n\n", scans.Select(s =>
                s.Caption + "   ·   " + s.Skips + "\n\n" + string.Join("\n", store.Issues(s)))));
            if (closing) return;
            new Window
            {
                Title = "Пропущенные пути · первые 100 на снимок", Owner = this, Width = 760, Height = 410,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = (Brush)FindResource("Surface"), Foreground = (Brush)FindResource("Ink"),
                Content = new TextBox { Background = (Brush)FindResource("Surface"), Foreground = (Brush)FindResource("Ink"), Text = text, IsReadOnly = true, Padding = new Thickness(18), FontSize = 14,
                    TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
            }.ShowDialog();
        }
        catch (Exception ex) { Error(ex); }
    }
}
