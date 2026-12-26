using Microsoft.Win32;
using System.Net;
using System.Text;
using System.Windows;

namespace Diskly;

internal static class Reports
{
    // Quote every column and neutralize spreadsheet formulas in names and paths.
    internal static string Csv(string text)
    {
        if(text.TrimStart() is [('=' or '+' or '-' or '@'),..] || text is ['\t' or '\r' or '\n',..])text="'"+text;
        return "\""+text.Replace("\"","\"\"")+"\"";
    }

    internal static long Write(Storage store,Snapshot current,Snapshot? previous,bool folders,Change filter,
        string destination,bool html,IProgress<string> progress,CancellationToken token)
    {
        bool created=false;
        string part=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        string kind=folders?"Папки":"Файлы";
        long count=0;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            token.ThrowIfCancellationRequested();
            using(var output=new StreamWriter(new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None),new UTF8Encoding(true)))
            {
                created=true;
                string H(string? text)=>WebUtility.HtmlEncode(text??"");
                string title=previous==null?"Снимок":"Сравнение";
                string skipped=Display.Count(current.Links+current.Missed+(previous?.Links??0)+(previous?.Missed??0));
                if(html)
                {
                    output.WriteLine("""
                        <!doctype html><html lang="ru"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
                        <title>Diskly · Отчёт</title><style>
                        body{font:15px "Segoe UI",sans-serif;background:#15181c;color:#eee;margin:4%}header{color:#ff985e;font-weight:700;font-size:23px}
                        p{color:#c3cbd3;overflow-wrap:anywhere}table{width:100%;border-collapse:collapse;background:#1e2329}
                        th,td{padding:10px;border-bottom:1px solid #393e44;text-align:left;overflow-wrap:anywhere}
                        th{background:#282f38;color:#ffbe87;position:sticky;top:0}td:nth-last-child(-n+3){text-align:right;white-space:nowrap}
                        @media print{body,th,table,p,header{background:white;color:black}}</style><header>Diskly</header>
                        """);
                    output.WriteLine($"<h1>{title} · {kind}</h1><p>{H(current.Root)} · {H(previous==null?current.Moment:previous.Moment+" → "+current.Moment)}</p>");
                    output.WriteLine($"<p>Пропусков и ссылок: {skipped}. Размеры в байтах. Снимок №{current.Id}.</p>");
                }
                string[] headers=["Статус","Путь","Прежний путь","Было, байт","Стало, байт","Разница, байт"];
                if(html)output.WriteLine("<table><thead><tr>"+string.Concat(headers.Select(x=>"<th>"+H(x)+"</th>"))+"</tr></thead><tbody>");
                else output.WriteLine("Область;Тип;Первый снимок;Текущий снимок;Пропуски и ссылки;"+string.Join(';',headers));
                void Row(Entry e)
                {
                    if(previous!=null && filter!=Change.All && e.Kind!=filter)return;
                    token.ThrowIfCancellationRequested();
                    string status=previous==null?"В снимке":e.Status;
                    string before=e.Before?.ToString()??"",after=e.After?.ToString()??"",delta=previous==null?"":e.Difference.ToString();
                    if(html)
                        output.WriteLine($"<tr><td>{H(status)}</td><td>{H(e.Relative)}</td><td>{H(e.OldPath)}</td><td>{before}</td><td>{after}</td><td>{delta}</td></tr>");
                    else
                        output.WriteLine($"{Csv(current.Root)};{kind};{Csv(previous?.Moment??"")};{Csv(current.Moment)};{skipped};{Csv(status)};{Csv(e.Relative)};{Csv(e.OldPath??"")};{before};{after};{delta}");
                    count++;
                    if(timer.ElapsedMilliseconds>180){progress.Report($"Записано строк: {Display.Count(count)}");timer.Restart();}
                }
                store.ReadRows(current,previous,folders,token,Row);
                if(html)output.WriteLine($"</tbody></table><p>Строк в отчёте: {Display.Count(count)}</p></html>");
            }
            token.ThrowIfCancellationRequested();
            File.Move(part,destination,false);
            return count;
        }
        finally { if(created && File.Exists(part))File.Delete(part); }
    }
}

public partial class MainWindow
{
    bool exporting;
    async void ExportReport(object sender,RoutedEventArgs e)
    {
        if(selected is not {} snap || !ResultsView.IsVisible || !Navigation.IsEnabled)return;
        var earlier=Comparing?baseline:null;
        bool dirs=Folders;
        var mode=Comparing?(Change)Math.Max(0,Filter.SelectedIndex):Change.All;
        var picker=new SaveFileDialog {Title="Сохранить отчёт с путями файлов",Filter="Отчёт HTML|*.html|Таблица CSV|*.csv",
            FileName=$"Diskly-{snap.Id}-{DateTime.Now:yyyyMMdd-HHmmss}",AddExtension=true,OverwritePrompt=false};
        if(picker.ShowDialog(this)!=true)return;
        string ext=Path.GetExtension(picker.FileName).ToLowerInvariant();
        if(ext is not (".html" or ".csv") || File.Exists(picker.FileName))
        {Error(new IOException("Выберите новое имя с расширением .html или .csv. Существующие файлы сохраняются."));return;}
        active?.Cancel();
        using var cts=active=new CancellationTokenSource();
        var progress=new Progress<string>(text=>{if(active==cts)Details.Text=text;});
        exporting=true;
        Lock(true);
        Busy("Сохраняем отчёт…",true);
        try
        {
            long rows=await Task.Run(()=>Reports.Write(store,snap,earlier,dirs,mode,picker.FileName,ext==".html",progress,cts.Token));
            if(!closing)MessageBox.Show(this,$"Отчёт сохранён. Строк: {Display.Count(rows)}\n{picker.FileName}","Diskly");
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closing)Error(ex);}
        finally
        {
            if(active==cts)active=null;
            exporting=false;
            if(closing)Close();
            if(!closing){Lock(false);Working.Visibility=Empty.Visibility=Visibility.Collapsed;ResultsView.Visibility=Visibility.Visible;
                Notice.Visibility=Show(snap.Missed+snap.Links+(earlier?.Missed??0)+(earlier?.Links??0)>0);}
        }
    }
}
