using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace PyCalcuraStudio;

/// Windows common file dialogs (IFileOpenDialog / IFileSaveDialog). Unlike the WinRT pickers they start in a
/// given folder, which the app uses for the active folder.
public static partial class FileDialogs
{
    public sealed record Filter(string Name, params string[] Extensions);

    /// Paths of the chosen files, or an empty list when the dialog was cancelled.
    public static List<string> OpenFiles(nint owner, string? folder, IReadOnlyList<Filter> filters,
                                         bool multiple = false, string? title = null)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogCom();
        try
        {
            var options = FOS.FORCEFILESYSTEM | FOS.PATHMUSTEXIST | FOS.FILEMUSTEXIST | FOS.NOCHANGEDIR;
            if (multiple) options |= FOS.ALLOWMULTISELECT;
            dialog.SetOptions(options);
            Prepare(dialog, folder, filters, title);
            if (dialog.Show(owner) != 0) return [];
            dialog.GetResults(out var items);
            items.GetCount(out var count);
            var paths = new List<string>();
            for (uint index = 0; index < count; index++)
            {
                items.GetItemAt(index, out var item);
                if (PathOf(item) is { } path) paths.Add(path);
            }
            return paths;
        }
        finally
        {
            Marshal.FinalReleaseComObject(dialog);
        }
    }

    public static string? OpenFile(nint owner, string? folder, IReadOnlyList<Filter> filters, string? title = null) =>
        OpenFiles(owner, folder, filters, false, title).FirstOrDefault();

    public static string? ChooseFolder(nint owner, string? folder, string? title = null)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogCom();
        try
        {
            dialog.SetOptions(FOS.PICKFOLDERS | FOS.FORCEFILESYSTEM | FOS.PATHMUSTEXIST | FOS.NOCHANGEDIR);
            Prepare(dialog, folder, [], title);
            if (dialog.Show(owner) != 0) return null;
            dialog.GetResult(out var item);
            return PathOf(item);
        }
        finally
        {
            Marshal.FinalReleaseComObject(dialog);
        }
    }

    public static string? SaveFile(nint owner, string? folder, string defaultName, IReadOnlyList<Filter> filters,
                                   string? title = null)
    {
        var dialog = (IFileSaveDialog)new FileSaveDialogCom();
        try
        {
            dialog.SetOptions(FOS.FORCEFILESYSTEM | FOS.PATHMUSTEXIST | FOS.OVERWRITEPROMPT | FOS.NOCHANGEDIR);
            Prepare(dialog, folder, filters, title);
            dialog.SetFileName(defaultName);
            if (filters.Count > 0 && filters[0].Extensions.Length > 0) dialog.SetDefaultExtension(filters[0].Extensions[0]);
            if (dialog.Show(owner) != 0) return null;
            dialog.GetResult(out var item);
            return PathOf(item);
        }
        finally
        {
            Marshal.FinalReleaseComObject(dialog);
        }
    }

    private static void Prepare(IFileDialog dialog, string? folder, IReadOnlyList<Filter> filters, string? title)
    {
        if (title is not null) dialog.SetTitle(title);
        if (filters.Count > 0)
        {
            var specs = filters.Select(filter => new COMDLG_FILTERSPEC
            {
                pszName = filter.Name,
                pszSpec = string.Join(";", filter.Extensions.Select(extension => "*." + extension)),
            }).ToArray();
            dialog.SetFileTypes((uint)specs.Length, specs);
        }
        if (folder is not null && Directory.Exists(folder)
            && SHCreateItemFromParsingName(folder, 0, typeof(IShellItem).GUID, out var item) == 0)
        {
            dialog.SetFolder(item);
        }
    }

    private static string? PathOf(IShellItem item)
    {
        item.GetDisplayName(SIGDN_FILESYSPATH, out var pointer);
        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private const uint SIGDN_FILESYSPATH = 0x80058000;

    [Flags]
    private enum FOS : uint
    {
        OVERWRITEPROMPT = 0x2, NOCHANGEDIR = 0x8, PICKFOLDERS = 0x20, FORCEFILESYSTEM = 0x40,
        ALLOWMULTISELECT = 0x200, PATHMUSTEXIST = 0x800, FILEMUSTEXIST = 0x1000,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialogCom;

    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
    private class FileSaveDialogCom;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
                                                          out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint bindContext, ref Guid handler, ref Guid riid, out nint result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint sigdnName, out nint name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem item, uint hint, out int order);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(nint bindContext, ref Guid handler, ref Guid riid, out nint result);
        void GetPropertyStore(int flags, ref Guid riid, out nint store);
        void GetPropertyDescriptionList(nint keyType, ref Guid riid, out nint list);
        void GetAttributes(int attributeFlags, uint mask, out uint attributes);
        void GetCount(out uint count);
        void GetItemAt(uint index, out IShellItem item);
        void EnumItems(out nint enumerator);
    }

    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(FOS options);
        void GetOptions(out FOS options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, int placement);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(int result);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(nint filter);
    }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog : IFileDialog
    {
        [PreserveSig] new int Show(nint owner);
        new void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] filters);
        new void SetFileTypeIndex(uint index);
        new void GetFileTypeIndex(out uint index);
        new void Advise(nint events, out uint cookie);
        new void Unadvise(uint cookie);
        new void SetOptions(FOS options);
        new void GetOptions(out FOS options);
        new void SetDefaultFolder(IShellItem item);
        new void SetFolder(IShellItem item);
        new void GetFolder(out IShellItem item);
        new void GetCurrentSelection(out IShellItem item);
        new void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        new void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        new void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        new void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        new void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        new void GetResult(out IShellItem item);
        new void AddPlace(IShellItem item, int placement);
        new void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        new void Close(int result);
        new void SetClientGuid(ref Guid guid);
        new void ClearClientData();
        new void SetFilter(nint filter);
        void GetResults(out IShellItemArray items);
        void GetSelectedItems(out IShellItemArray items);
    }

    [ComImport, Guid("84BCCD23-5FDE-4CDB-AEA4-AF64B83D78AB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileSaveDialog : IFileDialog
    {
        [PreserveSig] new int Show(nint owner);
        new void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] filters);
        new void SetFileTypeIndex(uint index);
        new void GetFileTypeIndex(out uint index);
        new void Advise(nint events, out uint cookie);
        new void Unadvise(uint cookie);
        new void SetOptions(FOS options);
        new void GetOptions(out FOS options);
        new void SetDefaultFolder(IShellItem item);
        new void SetFolder(IShellItem item);
        new void GetFolder(out IShellItem item);
        new void GetCurrentSelection(out IShellItem item);
        new void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        new void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        new void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        new void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        new void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        new void GetResult(out IShellItem item);
        new void AddPlace(IShellItem item, int placement);
        new void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        new void Close(int result);
        new void SetClientGuid(ref Guid guid);
        new void ClearClientData();
        new void SetFilter(nint filter);
        void SetSaveAsItem(IShellItem item);
        void SetProperties(nint store);
        void SetCollectedProperties(nint list, int appendDefault);
        void GetProperties(out nint store);
        void ApplyProperties(IShellItem item, nint store, nint window, nint sink);
    }
}
