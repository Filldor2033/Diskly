using Microsoft.Win32;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;

namespace Diskly;

internal record ReleaseFile(string Name,string Address,long Size,string Digest);
internal record AvailableVersion(Version Number,List<ReleaseFile> Files);
internal static class Updates
{
    internal static readonly Version Current=new(typeof(Updates).Assembly.GetName().Version!.ToString(3));
    const string Releases="https://github.com/Filldor2033/Diskly/releases";
    static readonly HttpClient Http=new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
        {Timeout=TimeSpan.FromSeconds(20),MaxResponseContentBufferSize=2_000_000};
    static Updates()=>Http.DefaultRequestHeaders.UserAgent.ParseAdd("Diskly/"+Current);
    internal static AvailableVersion Parse(string json)
    {
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        string? tag=root.GetProperty("tag_name").GetString();
        if(tag==null || !tag.StartsWith('v') || !Version.TryParse(tag[1..],out var number)
            || number.Build<0 || number.Revision!=-1 || tag!="v"+number || root.GetProperty("draft").GetBoolean() ||
            root.GetProperty("prerelease").GetBoolean())throw new InvalidDataException("Нет стабильного выпуска.");
        List<ReleaseFile> files=[];
        foreach(var asset in root.GetProperty("assets").EnumerateArray())
        {
            string? name=asset.GetProperty("name").GetString();
            if(name!=$"Diskly-{number}-win-x64.zip" && name!=$"Diskly-{number}-win-x64.exe")continue;
            string address=$"{Releases}/download/{tag}/{name}";
            if(asset.GetProperty("browser_download_url").GetString()!=address)continue;
            long size=asset.GetProperty("size").GetInt64();
            if(size<=0||size>1L<<30||!asset.TryGetProperty("digest",out var hash))continue;
            if(hash.GetString() is not {Length:71} value || !value.StartsWith("sha256:") || !value[7..].All(Uri.IsHexDigit))continue;
            files.Add(new(name,address,size,value[7..]));
        }
        return new(number,files);
    }
    internal static async Task<AvailableVersion> Check(CancellationToken token)
        => Parse(await Http.GetStringAsync("https://api.github.com/repos/Filldor2033/Diskly/releases/latest",token));

    internal static async Task SaveChecked(Stream input,ReleaseFile asset,string path,IProgress<int> progress,CancellationToken token)
    {
        bool created=false;
        string part=path+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using(var output=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            {
                created=true;
                byte[] buffer=new byte[65536];
                long total=0;
                int last=-1,n;
                while((n=await input.ReadAsync(buffer,token))!=0)
                {
                    total+=n;
                    if(total>asset.Size)throw new InvalidDataException();
                    hash.AppendData(buffer,0,n);
                    await output.WriteAsync(buffer.AsMemory(0,n),token);
                    int percent=(int)(100*total/asset.Size);
                    if(percent!=last)progress.Report(last=percent);
                }
                if(total!=asset.Size||!Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Digest,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Файл не прошёл проверку.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(part,path,false);
        }
        finally { if(created && File.Exists(part))File.Delete(part); }
    }

    internal static async Task Download(ReleaseFile asset,string path,IProgress<int> progress,CancellationToken token)
    {
        var url=new Uri(asset.Address);
        for(int i=0;i<4;i++)
        {
            using var response=await Http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode is >=300 and <400 && response.Headers.Location is {} next)
            {
                url=new Uri(url,next);
                if(url.Scheme!="https" || !url.IsDefaultPort || url.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Неизвестный адрес загрузки.");
                continue;
            }
            response.EnsureSuccessStatusCode();
            await using var stream=await response.Content.ReadAsStreamAsync(token);
            await SaveChecked(stream,asset,path,progress,token);
            return;
        }
        throw new IOException("Слишком много перенаправлений.");
    }
}

public partial class MainWindow
{
    readonly CancellationTokenSource updateStop=new();
    CancellationTokenSource? transfer;
    bool checking;
    void CheckNow(object sender,RoutedEventArgs e)=>_=CheckRelease(false);
    async Task CheckRelease(bool background)
    {
        if(checking || transfer!=null || closing)return;
        checking=true;
        VersionDot.Visibility=Visibility.Collapsed;
        PrefsTab.ToolTip="Настройки";
        CheckUpdate.IsEnabled=false;
        GetZip.Visibility=GetExe.Visibility=Visibility.Collapsed;
        UpdateInfo.Text="Проверяем стабильные выпуски на GitHub…";
        try
        {
            var latest=await Updates.Check(updateStop.Token);
            bool newer=latest.Number>Updates.Current;
            UpdateInfo.Text=newer?$"Доступна версия {latest.Number}. Выберите формат для скачивания.":"Установлена актуальная версия.";
            if(!newer)return;
            PrefsTab.ToolTip="Настройки · доступна версия "+latest.Number;
            VersionDot.Visibility=Visibility.Visible;
            foreach(var file in latest.Files)
            {
                var button=file.Name.EndsWith(".zip")?GetZip:GetExe;
                button.Tag=file;button.Visibility=Visibility.Visible;
            }
            if(latest.Files.Count==0)UpdateInfo.Text+=" Проверяемых файлов пока нет.";
        }
        catch(OperationCanceledException) when(closing){}
        catch(Exception){UpdateInfo.Text=background?"Не удалось проверить версию. Повторите вручную.":"Нет ответа от GitHub. Проверьте подключение и повторите позже.";}
        finally {checking=false;CheckUpdate.IsEnabled=true;}
    }
    void StopDownload(object sender,RoutedEventArgs e)=>transfer?.Cancel();
    async void DownloadUpdate(object sender,RoutedEventArgs e)
    {
        if(transfer!=null || checking || sender is not FrameworkElement {Tag:ReleaseFile file})return;
        var dialog=new SaveFileDialog {FileName=file.Name,Filter=file.Name.EndsWith(".zip")?"Архив ZIP|*.zip":"Установщик EXE|*.exe",OverwritePrompt=false};
        if(dialog.ShowDialog(this)!=true)return;
        if(File.Exists(dialog.FileName)||!Path.GetExtension(file.Name).Equals(Path.GetExtension(dialog.FileName),StringComparison.OrdinalIgnoreCase))
        {UpdateInfo.Text="Выберите новое имя с исходным расширением.";return;}
        using var cts=transfer=CancellationTokenSource.CreateLinkedTokenSource(updateStop.Token);
        cts.CancelAfter(TimeSpan.FromMinutes(15));
        CheckUpdate.IsEnabled=GetZip.IsEnabled=GetExe.IsEnabled=false;
        CancelUpdate.Visibility=Visibility.Visible;
        var progress=new Progress<int>(v=>{if(transfer==cts)UpdateInfo.Text=$"Скачиваем {file.Name} · {v} %";});
        UpdateInfo.Text="Начинаем загрузку…";
        try
        {
            await Updates.Download(file,dialog.FileName,progress,cts.Token);
            UpdateInfo.Text=$"Файл проверен и сохранён. Закройте Diskly перед обновлением. {dialog.FileName}";
        }
        catch(OperationCanceledException){UpdateInfo.Text="Загрузка отменена или истекло время ожидания.";}
        catch(Exception){UpdateInfo.Text="Не удалось скачать или проверить файл. Повторите позже.";}
        finally
        {
            transfer=null;
            if(closing)Close();
            CheckUpdate.IsEnabled=GetZip.IsEnabled=GetExe.IsEnabled=true;
            CancelUpdate.Visibility=Visibility.Collapsed;
        }
    }
}
