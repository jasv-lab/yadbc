using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yadbc.Host.Hosting;

/// <summary>
/// The Windows Save dialog (IFileSaveDialog) called directly. Photino's own one can't pre-fill a file
/// name, and shows nothing at all when its start path doesn't exist yet. This one opens in the folder
/// Windows remembers for the app (Documents the first time) with the suggested name filled in, adds the
/// extension when it's left off, and asks before overwriting. Runs on its own STA thread, owned by the
/// yadbc window so it stays on top of it.
/// </summary>
[SupportedOSPlatform("windows")]
static class WindowsSaveDialog
{
    const uint FosOverwritePrompt = 0x2, FosNoChangeDir = 0x8, FosForceFileSystem = 0x40, FosPathMustExist = 0x800;
    const uint SigdnFileSysPath = 0x80058000;
    const int Cancelled = unchecked((int)0x800704C7); // HRESULT_FROM_WIN32(ERROR_CANCELLED)

    public static Task<string?> ShowAsync(IntPtr owner, string title, string fileName, string filterName, string extension)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(Show(owner, title, fileName, filterName, extension));
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        thread.SetApartmentState(ApartmentState.STA); // the shell dialogs are apartment-threaded COM
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    static string? Show(IntPtr owner, string title, string fileName, string filterName, string extension)
    {
        var dialog = (IFileSaveDialog)new FileSaveDialogCoClass();
        try
        {
            dialog.SetTitle(title);
            dialog.SetFileTypes(1, [new FilterSpec { Name = filterName, Spec = "*" + extension }]);
            dialog.SetDefaultExtension(extension.TrimStart('.'));
            dialog.SetFileName(fileName);
            // Only where nothing is remembered yet; afterwards Windows reopens the last folder used.
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var iid = typeof(IShellItem).GUID;
            if (SHCreateItemFromParsingName(documents, IntPtr.Zero, ref iid, out var folder) == 0)
            {
                dialog.SetDefaultFolder(folder);
                Marshal.ReleaseComObject(folder);
            }
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FosOverwritePrompt | FosNoChangeDir | FosForceFileSystem | FosPathMustExist);

            var hr = dialog.Show(owner);
            if (hr == Cancelled) return null;
            Marshal.ThrowExceptionForHR(hr);
            dialog.GetResult(out var item);
            try
            {
                item.GetDisplayName(SigdnFileSysPath, out var name);
                try
                {
                    return Marshal.PtrToStringUni(name);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(name);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IShellItem item);

    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B"), ClassInterface(ClassInterfaceType.None)]
    class FileSaveDialogCoClass;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
    }

    // IFileSaveDialog's vtable up to what's used: IModalWindow, then IFileDialog in declaration order.
    [ComImport, Guid("84BCCD23-5FDE-4CDB-AEA4-AF64B83D78AB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileSaveDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] specs);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        void SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, int place);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint form, out IntPtr name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }
}
