using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Diskly;

public partial class ConfirmRecycle : Window
{
    internal ConfirmRecycle(RecycleTarget target)
    {
        InitializeComponent();
        FileTitle.Text = Path.GetFileName(target.FullPath);
        FullNameLabel.Text = target.FullPath;
        var stamp = new DateTime(target.Written,DateTimeKind.Utc).ToLocalTime();
        Metadata.Text = $"{Display.Size(target.Bytes)}     ·     Изменён {stamp:dd.MM.yyyy HH:mm:ss}";
        Loaded += (_,_) => CancelDelete.Focus();
    }
    void Accept(object sender,RoutedEventArgs e) => DialogResult = true;
}

public partial class MainWindow
{
    void RecycleFile(object sender,RoutedEventArgs e)
    {
        if (selected == null || closing || scanning || maintaining || sender is not Button button) return;
        string path;
        long bytes;
        switch (button.DataContext)
        {
            case Finding {Folder:false} f when Studying:
                (path,bytes) = (f.Relative,f.Bytes);
                break;
            case Entry {After:long size} entry when !Folders && !Studying:
                (path,bytes) = (entry.Relative,size);
                break;
            default: return;
        }
        try
        {
            var target = RecycleTarget.Inspect(selected,path,bytes);
            store.EnsureUnprotected(target.FullPath);
            var prompt = new ConfirmRecycle(target) {Owner=this};
            if (prompt.ShowDialog() != true || closing) return;
            store.EnsureUnprotected(target.FullPath);
            RecycleBin.Send(target,new WindowInteropHelper(this).Handle);
            if (button.DataContext is SnapshotRow row) row.MarkRecycled();
            store.LogCleanup(selected.Root,false,1,bytes,0);
            ForgetPath(path);
            MessageBox.Show(this,$"Файл «{Path.GetFileName(path)}» отправлен в Корзину.\nДля обновления списка повторите сканирование.",
                "Diskly",MessageBoxButton.OK,MessageBoxImage.Information);
        }
        catch (Exception ex) { Error(ex); }
    }
}
