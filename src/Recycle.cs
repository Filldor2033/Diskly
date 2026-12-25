using System.Runtime.InteropServices;

namespace Diskly;

// A snapshot describes the past. Check the live file both before confirmation and in the shell callback.
internal sealed record RecycleTarget(string FullPath, long Bytes, long Created, long Written)
{
    internal static RecycleTarget Inspect(Snapshot scan,string relative,long bytes)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.IndexOfAny([':', '*', '?', '"', '/', '\0']) >= 0 ||
            relative.Split('\\').Any(s => s.Length == 0 || s.EndsWith('.') || s.EndsWith(' ')))
            throw new IOException("Недопустимый путь к файлу.");

        string root = Storage.Normalize(scan.Root);
        string full = Path.GetFullPath(relative,root);
        if (!full.StartsWith(root.TrimEnd('\\') + "\\",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Путь находится за пределами снимка.");
        var file = InspectFile(full);
        if (bytes != file.Bytes || file.Created > scan.UtcTicks || file.Written > scan.UtcTicks)
            throw new IOException("Файл изменился после сканирования. Создайте новый снимок и проверьте его ещё раз.");
        return file;
    }

    static RecycleTarget InspectFile(string full)
    {
        if (new DriveInfo(full).DriveType != DriveType.Fixed)
            throw new IOException("Отправка в Корзину доступна только на локальном несъёмном диске.");
        Storage.Normalize(Path.GetDirectoryName(full)!);
        var info = new FileInfo(full);
        if (!info.Exists) throw new IOException("Файл не найден. Возможно, он уже удалён или перемещён.");
        const FileAttributes blocked = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Directory | FileAttributes.ReadOnly;
        if ((info.Attributes & blocked) != 0 || full.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\",StringComparison.OrdinalIgnoreCase) ||
            full.Contains(@"\$Recycle.Bin\",StringComparison.OrdinalIgnoreCase) ||
            full.Contains(@"\System Volume Information\",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Этот объект защищён. Diskly не перемещает системные файлы, ссылки и файлы только для чтения.");
        return new(full,info.Length,info.CreationTimeUtc.Ticks,info.LastWriteTimeUtc.Ticks);
    }

    internal void Recheck()
    {
        if (InspectFile(FullPath) != this)
            throw new IOException("Файл изменился во время подтверждения. Отправка отменена.");
    }
}

internal static class RecycleBin
{
    // IFileOperation is an STA shell API. Never fall back to File.Delete or a recursive operation.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise(IntPtr sink,out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage(IntPtr text);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr props);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item,IntPtr name,IntPtr sink);
        void RenameItems(IntPtr items,IntPtr name);
        void MoveItem(IntPtr item,IntPtr to,IntPtr name,IntPtr sink);
        void MoveItems(IntPtr items,IntPtr to);
        void CopyItem(IntPtr item,IntPtr to,IntPtr name,IntPtr sink);
        void CopyItems(IntPtr items,IntPtr to);
        void DeleteItem(IntPtr item,[MarshalAs(UnmanagedType.Interface)] IProgressSink sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr folder,uint attributes,IntPtr name,IntPtr template,IntPtr sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,PreserveSig=false)]
    static extern void SHCreateItemFromParsingName(string path,IntPtr context,ref Guid iid,out IntPtr item);

    internal static void Send(RecycleTarget target,IntPtr owner)
    {
        target.Recheck();
        var clsid = new Guid("3AD05575-8857-4850-9277-11B85BDB8E09");
        var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid,true)!)!;
        IntPtr item = IntPtr.Zero;
        var guard = new RecycleGuard(target);
        try
        {
            SHCreateItemFromParsingName(target.FullPath,IntPtr.Zero,ref iid,out item);
            if (owner != IntPtr.Zero) op.SetOwnerWindow(owner);
            const uint recycleOnDelete = 0x80000, noConnected = 0x2000, noRecursion = 0x1000,
                silent = 4, noConfirmation = 0x10, noErrorUi = 0x400, earlyFailure = 0x100000, warnPermanent = 0x4000;
            op.SetOperationFlags(recycleOnDelete | noConnected | noRecursion | silent | noConfirmation |
                noErrorUi | earlyFailure | warnPermanent);
            op.DeleteItem(item,guard);
            op.PerformOperations();
            op.GetAnyOperationsAborted(out bool aborted);
            if (aborted || !guard.Recycled)
                throw new IOException(guard.Error ?? "Корзина не подтвердила перемещение. Проверьте файл в Проводнике.");
        }
        catch (COMException ex)
        {
            throw new IOException(guard.Error ?? "Windows не смогла отправить файл в Корзину. Возможно, он открыт или недоступен.",ex);
        }
        finally
        {
            if (item != IntPtr.Zero) Marshal.Release(item);
            Marshal.FinalReleaseComObject(op);
            GC.KeepAlive(guard);
        }
    }
}

[ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int hr);
    [PreserveSig] int PreRenameItem(uint flags,IntPtr item,IntPtr name);
    [PreserveSig] int PostRenameItem(uint flags,IntPtr item,IntPtr name,int hr,IntPtr result);
    [PreserveSig] int PreMoveItem(uint flags,IntPtr item,IntPtr to,IntPtr name);
    [PreserveSig] int PostMoveItem(uint flags,IntPtr item,IntPtr to,IntPtr name,int hr,IntPtr result);
    [PreserveSig] int PreCopyItem(uint flags,IntPtr item,IntPtr to,IntPtr name);
    [PreserveSig] int PostCopyItem(uint flags,IntPtr item,IntPtr to,IntPtr name,int hr,IntPtr result);
    [PreserveSig] int PreDeleteItem(uint flags,IntPtr item);
    [PreserveSig] int PostDeleteItem(uint flags,IntPtr item,int hr,IntPtr result);
    [PreserveSig] int PreNewItem(uint flags,IntPtr to,IntPtr name);
    [PreserveSig] int PostNewItem(uint flags,IntPtr to,IntPtr name,IntPtr template,uint attributes,int hr,IntPtr result);
    [PreserveSig] int UpdateProgress(uint total,uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

[ComVisible(true),ClassInterface(ClassInterfaceType.None)]
public sealed class RecycleGuard : IProgressSink
{
    const int Abort = unchecked((int)0x80004004);
    readonly RecycleTarget target;
    internal RecycleGuard(RecycleTarget target) => this.target = target;
    internal bool Recycled { get; private set; }
    internal string? Error { get; private set; }

    public int PreDeleteItem(uint flags,IntPtr item)
    {
        const uint recycleIfPossible = 0x80;
        if ((flags & recycleIfPossible) == 0)
        {
            Error = "Windows не может использовать Корзину. Безвозвратное удаление отменено.";
            return Abort;
        }
        try { target.Recheck(); return 0; }
        catch (Exception ex) { Error = ex.Message; return Abort; }
    }
    public int PostDeleteItem(uint flags,IntPtr item,int hr,IntPtr result)
    {
        Recycled = hr >= 0 && result != IntPtr.Zero;
        if (hr < 0) Error = "Не удалось переместить файл. Закройте использующие его программы и проверьте доступ.";
        return 0;
    }
    public int StartOperations() => 0;
    public int FinishOperations(int hr) => 0;
    public int PreRenameItem(uint f,IntPtr i,IntPtr n) => Abort;
    public int PostRenameItem(uint f,IntPtr i,IntPtr n,int hr,IntPtr r) => 0;
    public int PreMoveItem(uint f,IntPtr i,IntPtr d,IntPtr n) => Abort;
    public int PostMoveItem(uint f,IntPtr i,IntPtr d,IntPtr n,int hr,IntPtr r) => 0;
    public int PreCopyItem(uint f,IntPtr i,IntPtr d,IntPtr n) => Abort;
    public int PostCopyItem(uint f,IntPtr i,IntPtr d,IntPtr n,int hr,IntPtr r) => 0;
    public int PreNewItem(uint f,IntPtr d,IntPtr n) => Abort;
    public int PostNewItem(uint f,IntPtr d,IntPtr n,IntPtr t,uint a,int hr,IntPtr r) => 0;
    public int UpdateProgress(uint total,uint done) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}
