using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace Diskly;

// Constrain the recycled row to the current viewport, even after a maximize/restore.
public sealed class RowWidth : IValueConverter
{
    public object Convert(object value,Type type,object parameter,CultureInfo culture) =>
        Math.Max(0,(double)value - 36 - 12 - 4);
    public object ConvertBack(object value,Type type,object parameter,CultureInfo culture) => Binding.DoNothing;
}

public partial class MainWindow
{
    Snapshot? analyzed;
    Insights? insights;
    Bucket? map;
    string folder = "";
    bool maintaining;
    bool Studying => Study.IsChecked == true;

    void RenderStudy()
    {
        Heading.Text = "Анализ снимка";
        if (history.Count == 0)
        {
            EmptyState("Сначала создайте снимок","Выберите диск или папку в обзоре. Здесь появятся карта, категории и разбор файлов.");
            return;
        }
        configuring = true;
        selected ??= history[0];
        StudySnapshot.ItemsSource = history.Select(s => $"{Display.ShortPath(s.Root,25)}   ·   {s.Caption}").ToList();
        StudySnapshot.SelectedIndex = history.IndexOf(selected);
        StudySnapshot.Visibility = Visibility.Visible;
        configuring = false;
        SelectStudy();
    }

    void StudyChanged(object sender,SelectionChangedEventArgs e)
    {
        if (ready && Pulse.IsChecked==true && !configuring && StudySnapshot.SelectedIndex>=0) PickPulse();
        else if (ready && Cleaning && !configuring && StudySnapshot.SelectedIndex >= 0) ChangeCleanSnapshot();
        else if (ready && Studying && !configuring && StudySnapshot.SelectedIndex >= 0) SelectStudy();
    }

    void SelectStudy()
    {
        selected = history[StudySnapshot.SelectedIndex];
        root = selected.Root;
        StudySnapshot.ToolTip = root;
        SyncScope();
        folder = "";
        LoadStudy();
    }

    void ModeChanged(object sender,RoutedEventArgs e)
    {
        if (ready && Studying && !configuring) LoadStudy();
    }

    async void LoadStudy()
    {
        if (selected == null || closing) return;
        active?.Cancel();
        using var cts = active = new CancellationTokenSource();
        var snap = selected;
        bool tree = MapMode.IsChecked == true, review = ReviewMode.IsChecked == true;
        string target = folder;
        Busy(tree ? "Строим карту…" : "Разбираем файлы…",true);
        try
        {
            if (tree)
            {
                var loaded = await Task.Run(() => store.Children(snap,target,cts.Token));
                if (cts.IsCancellationRequested) return;
                map = loaded;
            }
            else if (analyzed != snap)
            {
                var loaded = await Task.Run(() => store.Analyze(snap,cts.Token));
                if (cts.IsCancellationRequested) return;
                insights = loaded;
                analyzed = snap;
            }
            Working.Visibility = Visibility.Collapsed;
            AnalysisPanel.Visibility = Visibility.Visible;
            MapPanel.Visibility = Show(tree);
            Groups.Visibility = Show(!tree);
            LeftWidth.Width = tree ? new GridLength(1.25,GridUnitType.Star) : new GridLength(320);
            Notice.Visibility = Show(snap.Links + snap.Missed > 0);
            Message.Text = snap.Skips;
            StudyTitle.Text = tree ? "Карта пространства" : review ? "Кандидаты на проверку" : "Размер по категориям";
            StudyNote.Text = tree ? "Нажмите на папку, чтобы заглянуть внутрь. Размер блока отражает долю в папке."
                : review ? "Оценка по пути, типу и возрасту. Проверьте файл перед удалением."
                : "Категория определяется по расположению и расширению. Каждый файл учтён один раз.";
            if (tree)
            {
                MapLocation.Text = Display.ShortPath(Path.Combine(snap.Root,target),42) + "   ·   " + map!.Size;
                MapLocation.ToolTip = Path.Combine(snap.Root,target);
                MapUp.IsEnabled = target != "";
                ShowBucket(map);
                PaintMap();
            }
            else
            {
                var report = insights!;
                var list = review ? new List<Bucket> {report.Rebuilt,report.Review} : report.Categories;
                if (review)
                    foreach (var b in list) b.Percent = 100d * b.Bytes / Math.Max(1L,report.Rebuilt.Bytes + report.Review.Bytes);
                Groups.ItemsSource = list;
                Groups.SelectedIndex = list.Count == 0 ? -1 : review && report.Rebuilt.Count == 0 && report.Review.Count > 0 ? 1 : 0;
                ShowBucket(Groups.SelectedItem as Bucket);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) EmptyState("Анализ недоступен",ex.Message); }
        finally { if (active == cts) active = null; }
    }

    void GroupChanged(object sender,SelectionChangedEventArgs e) => ShowBucket(Groups.SelectedItem as Bucket);
    void ShowBucket(Bucket? group)
    {
        var items = group?.Rows ?? [];
        Findings.ItemsSource = items;
        if (items.Count > 0) Findings.ScrollIntoView(items[0]);
        SelectionInfo.Text = group == null || group.Count == 0 ?
            ReviewMode.IsChecked == true ? "Подходящих файлов нет. Для оценки возраста нужен снимок версии 0.3.0 или новее." : "В этой группе нет объектов."
            : $"{(MapMode.IsChecked == true ? "Содержимое" : group.Label)}   ·   {group.Size}   ·   Показано {items.Count} из {Display.Count(group.Count)}";
    }

    void ParentMap(object sender,RoutedEventArgs e)
    {
        folder = Path.GetDirectoryName(folder) ?? "";
        LoadStudy();
    }
    void EnterFinding(object sender,RoutedEventArgs e) => Activate((Finding)((Button)sender).DataContext);
    void Activate(Finding item)
    {
        if (item.Folder) { folder = item.Relative; LoadStudy(); }
        else ShowInExplorer(item.Relative);
    }
    void Reveal(object sender,RoutedEventArgs e)
    {
        if (sender is Button button)
            ShowInExplorer(button.DataContext is Finding f ? f.Relative : ((Entry)button.DataContext).Relative);
    }
    void ShowInExplorer(string relative)
    {
        try
        {
            string full = Path.GetFullPath(relative,root);
            if (!full.StartsWith(Path.TrimEndingDirectorySeparator(root).TrimEnd('\\') + "\\",StringComparison.OrdinalIgnoreCase)
                || full.Contains('"') || full.StartsWith(@"\\") || (!File.Exists(full) && !Directory.Exists(full)))
                throw new IOException("Сейчас объект недоступен. Возможно, его переместили после сканирования.");
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),
                $"/select,\"{full}\"") { UseShellExecute = false });
        }
        catch (Exception ex) { Error(ex); }
    }

    void DrawRing(List<Finding> tiles, Finding? tail, string[] colors, long bytes)
    {
        var c=new Point(Mosaic.ActualWidth/2,Mosaic.ActualHeight/2);
        double radius=Math.Min(c.X,c.Y)-3;
        if(radius<15)return;
        var center=new StackPanel{Width=radius,IsHitTestVisible=false};
        var name=new TextBlock{TextAlignment=TextAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
        var size=new TextBlock{TextAlignment=TextAlignment.Center,FontWeight=FontWeights.SemiBold,FontSize=17};
        center.Children.Add(name);center.Children.Add(size);
        void Label(Finding? t)
        {
            name.Text=t?.Name??"Всего";
            size.Text=Display.Size(t?.Bytes??bytes);
        }
        Label(null);
        Canvas.SetLeft(center,c.X-radius/2);Canvas.SetTop(center,c.Y-21);
        Mosaic.Children.Add(center);
        double start=-Math.PI/2;
        for(int i=0;i<tiles.Count;i++)
        {
            var tile=tiles[i];
            double sweep=Math.Tau*tile.Bytes/bytes;
            double end=start+Math.Min(sweep,Math.Tau-0.00001);
            double inner=radius*.57;
            Point At(double angle,double r)=>new(c.X+Math.Cos(angle)*r,c.Y+Math.Sin(angle)*r);
            var shape=new StreamGeometry();
            using(var g=shape.Open())
            {
                g.BeginFigure(At(start,radius),true,true);
                g.ArcTo(At(end,radius),new Size(radius,radius),0,sweep>Math.PI,SweepDirection.Clockwise,true,false);
                g.LineTo(At(end,inner),true,false);
                g.ArcTo(At(start,inner),new Size(inner,inner),0,sweep>Math.PI,SweepDirection.Counterclockwise,true,false);
            }
            shape.Freeze();
            var slice=new System.Windows.Shapes.Path{Data=shape,StrokeThickness=2,Opacity=.9,
                Fill=(Brush)new BrushConverter().ConvertFromString(colors[i%colors.Length])!,
                ToolTip=$"{tile.Name}   ·   {tile.Size}   ·   {tile.Bytes*100d/bytes:0.##}%"};
            slice.SetResourceReference(Shape.StrokeProperty,"Surface");
            if(i==0)slice.SetResourceReference(Shape.FillProperty,"Blue");
            slice.MouseEnter+=(_,_)=>{Label(tile);slice.Opacity=1;};
            slice.MouseLeave+=(_,_)=>{Label(null);slice.Opacity=.9;};
            if(!ReferenceEquals(tile,tail))
            {
                slice.Cursor=System.Windows.Input.Cursors.Hand;
                slice.MouseLeftButtonUp+=(_,_)=>Activate(tile);
            }
            Mosaic.Children.Add(slice);
            start+=sweep;
        }
    }

    void MapResized(object sender,SizeChangedEventArgs e) => PaintMap();
    void PaintMap()
    {
        ChangeMap.Content=prefs.Circular?"Блоки":"По кругу";
        Mosaic.Children.Clear();
        if (map == null || Mosaic.ActualWidth < 5 || Mosaic.ActualHeight < 5 || !MapPanel.IsVisible) return;
        if (map.Bytes == 0) { Mosaic.Children.Add(new TextBlock {Text = "Нет данных ненулевого размера",Margin = new Thickness(12)}); return; }
        var tiles = map.Rows.Where(x => x.Bytes > 0).Take(55).ToList();
        long rest = map.Bytes - tiles.Sum(x => x.Bytes);
        Finding? tail = null;
        if (rest > 0)
        {
            tail = new Finding("Остальные",rest);
            tiles.Add(tail);
            tiles.Sort((a,b) => b.Bytes.CompareTo(a.Bytes));
        }
        string[] colors = ["#A84421","#26656F","#356098","#905334","#267261","#45576B","#91445A","#3C6B85"];
        if(prefs.Circular)
        {
            DrawRing(tiles,tail,colors,map.Bytes);
            return;
        }
        Split(0,tiles.Count,map.Bytes,new Rect(Mosaic.RenderSize));

        void Split(int start,int count,long total,Rect rect)
        {
            if (rect.Width < 1 || rect.Height < 1) return;
            if (count > 1)
            {
                int n = 1;
                long sum = tiles[start].Bytes;
                while (n < count - 1 && sum + tiles[start+n].Bytes / 2 < total / 2) sum += tiles[start+n++].Bytes;
                double fraction = (double)sum/total;
                Rect a = rect,b = rect;
                if (rect.Width > rect.Height)
                {
                    a.Width *= fraction;
                    b.X += a.Width;
                    b.Width = Math.Max(0,rect.Width-a.Width);
                }
                else
                {
                    a.Height *= fraction;
                    b.Y += a.Height;
                    b.Height = Math.Max(0,rect.Height-a.Height);
                }
                Split(start,n,sum,a);
                Split(start+n,count-n,total-sum,b);
                return;
            }
            var tile = tiles[start];
            var content = new StackPanel();
            if (rect.Width > 48 && rect.Height > 28)
            {
                content.Children.Add(new TextBlock { Text=tile.Name,FontSize=rect.Width > 130 ? 15 : 12,TextTrimming=TextTrimming.CharacterEllipsis });
                if (rect.Height >= 55)
                    content.Children.Add(new TextBlock {Text=tile.Size,FontSize=13,Opacity=.85,Margin=new Thickness(0,3,0,0)});
            }
            var button = new Button
            {
                Width=Math.Max(0,rect.Width-3), Height=Math.Max(0,rect.Height-3),
                Padding=new Thickness(rect.Width > 60 && rect.Height > 35 ? 8 : 0), BorderThickness=new Thickness(0),
                Foreground=Brushes.White, Background=(Brush)new BrushConverter().ConvertFromString(colors[start % colors.Length])!,
                Content=content, HorizontalContentAlignment=HorizontalAlignment.Stretch, ClipToBounds=true,
                ToolTip=$"{tile.Relative}\n{tile.Size}   ·   {100d * tile.Bytes / map.Bytes:0.##}%"
            };
            if (ReferenceEquals(tile,tail))
            {
                button.Focusable = false;
                button.Cursor = System.Windows.Input.Cursors.Arrow;
                button.ToolTip += "\nСумма объектов за пределами первых 55.";
            }
            else button.Click += (_,_) => Activate(tile);
            Canvas.SetLeft(button,rect.X); Canvas.SetTop(button,rect.Y);
            Mosaic.Children.Add(button);
        }
    }

    void PrepareHistory()
    {
        PrepareTravel();
        DatabaseSize.Text = "База   " + Display.Size(store.DatabaseBytes);
        var drives = history.Select(s => Path.GetPathRoot(s.Root)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ChartDrive.ItemsSource = drives;
        ChartDrive.SelectedItem = drives.FirstOrDefault(x => StringComparer.OrdinalIgnoreCase.Equals(Path.GetPathRoot(root),x)) ?? drives.FirstOrDefault();
        PaintChart();
    }
    void ChartSelected(object sender,SelectionChangedEventArgs e) => PaintChart();
    void ChartResized(object sender,SizeChangedEventArgs e) => PaintChart();

    void PaintChart()
    {
        Chart.Children.Clear();
        if (ChartDrive.SelectedItem is not string drive || Chart.ActualWidth < 220) return;
        var points = history.Where(s => s.Free.HasValue && string.Equals(Path.GetPathRoot(s.Root),drive,StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.UtcTicks).ToList();
        DrawTrend(Chart,ChartNote,points);
    }

    void DrawTrend(Canvas Chart, TextBlock ChartNote, List<Snapshot> points)
    {
        Chart.Children.Clear();
        if(Chart.ActualWidth<220)return;
        if (points.Count == 0) { ChartNote.Text = "Нет измерений."; return; }
        long low = points.Min(s => s.Free!.Value), high = points.Max(s => s.Free!.Value);
        long first = points[0].UtcTicks,last = points[^1].UtcTicks;
        const double left = 95, top = 14;
        double height=Chart==PulseChart?Math.Max(42,Chart.ActualHeight-54):81;
        double width = Chart.ActualWidth - left - 12;
        void Label(string text,double x,double y)
        {
            var label = new TextBlock { Text=text,Style=(Style)FindResource("Hint") };
            Canvas.SetLeft(label,x); Canvas.SetTop(label,y);
            Chart.Children.Add(label);
        }
        void AddShape(Shape shape, string brush)
        {
            shape.SetResourceReference(Shape.StrokeProperty,brush);
            Chart.Children.Add(shape);
        }
        for (int n=0;n<3;n++)
        {
            double y = top + height*n/2;
            if (high != low || n == 1) Label(Display.Size(high - (high-low)*n/2),0,y-9);
            AddShape(new Line {X1=left-8,X2=left+width,Y1=y,Y2=y,StrokeThickness=1},"Edge");
        }
        var poly = new Polyline { StrokeThickness=2.4,StrokeLineJoin=PenLineJoin.Round };
        AddShape(poly,"Blue");
        for (int i=0;i<points.Count;i++)
        {
            var point = points[i];
            double x = left + width * (last == first ? i / (double)Math.Max(1,points.Count-1) : (double)(point.UtcTicks-first)/(last-first));
            double y = top + height*(high == low ? .5 : (double)(high-point.Free!.Value)/(high-low));
            poly.Points.Add(new Point(x,y));
            var dot = new Ellipse { Width=11,Height=11,StrokeThickness=2.5,Cursor=System.Windows.Input.Cursors.Hand,
                ToolTip=$"{point.Moment}\nСвободно {Display.Size(point.Free!.Value)}\n{point.Root}" };
            dot.SetResourceReference(Shape.FillProperty,"Surface");
            dot.MouseLeftButtonUp += (_,_) => { if(Chart==PulseChart) Log.IsChecked=true; HistoryList.SelectedItem = point; HistoryList.ScrollIntoView(point); };
            Canvas.SetLeft(dot,x-5.5); Canvas.SetTop(dot,y-5.5);
            AddShape(dot,"Blue");
        }
        Label(points[0].Moment,left-9,height+27);
        if (points.Count > 1) Label(points[^1].Moment,Chart.ActualWidth-145,height+27);
        ChartNote.Text = points.Count == 1 ? "Первое измерение. Следующий снимок на этом диске покажет динамику."
            : $"Измерений: {points.Count}    ·    Изменение свободного места: {Display.Delta(points[^1].Free!.Value-points[0].Free!.Value)}    ·    Нажмите точку, чтобы найти снимок.";
        if(Chart==PulseChart&&points.Count>1)
            ChartNote.Text=$"Измерений: {points.Count}    ·    Свободное место за период   {Display.Delta(points[^1].Free!.Value-points[0].Free!.Value)}";
    }

    async void RemoveSnapshot(object sender,RoutedEventArgs e)
    {
        var entry = (Snapshot)((Button)sender).DataContext;
        if (MessageBox.Show(this,$"Удалить снимок №{entry.Id} от {entry.Moment}?\n{entry.Root}\n\nФайлы на диске останутся на месте. Вернуть снимок нельзя.",
            "Удаление снимка",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Maintain(entry);
    }

    async void CompactHistory(object sender,RoutedEventArgs e) => await Maintain(null);
    async Task Maintain(Snapshot? remove)
    {
        if(watchScan!=null){MessageBox.Show(this,"Дождитесь окончания мониторинга или остановите его.","Diskly");return;}
        active?.Cancel();
        using var cts = active = new CancellationTokenSource();
        maintaining = true;
        Lock(true);
        Busy(remove == null ? "Оптимизируем хранилище…" : "Удаляем снимок…",false);
        long before = store.DatabaseBytes;
        var progress = new Progress<string>(s => { if (active == cts) Details.Text = s; });
        try
        {
            await Task.Run(() =>
            {
                if (remove != null) store.DeleteSnapshot(remove);
                else store.Optimize(progress,cts.Token);
            });
            analyzed = null; insights = null;
            await Reload();
            if (!closing) MessageBox.Show(this,remove == null ?
                $"Размер базы до сжатия — {Display.Size(before)}\nПосле сжатия — {Display.Size(store.DatabaseBytes)}" :
                "Снимок удалён. Место в базе доступно для новых снимков. Нажмите «Сжать базу», чтобы вернуть его на диск.","История");
        }
        catch (Exception ex) { if (!closing) Error(ex); }
        finally
        {
            active = null;
            maintaining = false;
            Lock(false);
            if (closing) Close(); else Render();
        }
    }
}
