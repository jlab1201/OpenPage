using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OpenPage.Dialogs;

/// <summary>
/// "Publish as PDF" save dialog: the Windows common Save dialog with an "Open file after publishing" check box
/// (IFileDialogCustomize, as in Word). Falls back to the plain WPF SaveFileDialog (no check box) if COM fails.
/// </summary>
public static class PdfSaveDialog
{
    /// <summary>Shows the dialog. Returns the chosen path or null; openAfter is the check box state on return.</summary>
    public static string Show(Window owner, string initialDirectory, string fileName, ref bool openAfter)
    {
        try { return ShowNative(owner, initialDirectory, fileName, ref openAfter); }
        catch (Exception ex) when (ex is COMException or InvalidCastException or EntryPointNotFoundException or DllNotFoundException) { }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Publish as PDF",
            Filter = "PDF (*.pdf)|*.pdf",
            DefaultExt = ".pdf",
            AddExtension = true,
            FileName = fileName,
            OverwritePrompt = true,
        };
        if (!string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory)) dlg.InitialDirectory = initialDirectory;
        return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
    }

    private const int OpenAfterId = 1001;

    private static string ShowNative(Window owner, string initialDirectory, string fileName, ref bool openAfter)
    {
        var dialog = (IFileDialog)new FileSaveDialogCoClass();
        try
        {
            dialog.SetTitle("Publish as PDF");
            dialog.SetOkButtonLabel("Publish");
            dialog.SetFileTypes(1, new[] { new FilterSpec { Name = "PDF (*.pdf)", Spec = "*.pdf" } });
            dialog.SetFileTypeIndex(1);
            dialog.SetDefaultExtension("pdf");
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | 0x2 /* OVERWRITEPROMPT */ | 0x4 /* STRICTFILETYPES */ | 0x40 /* FORCEFILESYSTEM */ | 0x800 /* PATHMUSTEXIST */);
            dialog.SetFileName(fileName);
            if (!string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory)
                && SHCreateItemFromParsingName(initialDirectory, IntPtr.Zero, typeof(IShellItem).GUID, out var folder) == 0)
                dialog.SetFolder(folder);
            var custom = (IFileDialogCustomize)dialog;
            custom.AddCheckButton(OpenAfterId, "Open file after publishing", openAfter);

            var hwnd = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
            int hr = dialog.Show(hwnd);
            if (hr == unchecked((int)0x800704C7)) return null; // cancelled
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);
            custom.GetCheckButtonState(OpenAfterId, out var check);
            openAfter = check;
            dialog.GetResult(out var item);
            item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var pathPtr);
            try { return Marshal.PtrToStringUni(pathPtr); }
            finally { Marshal.FreeCoTaskMem(pathPtr); }
        }
        finally { Marshal.FinalReleaseComObject(dialog); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);

    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
    private class FileSaveDialogCoClass { }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
    }

    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
        void SetFileTypes(uint cFileTypes, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
    }

    [ComImport, Guid("e6fdd21a-163f-4975-9c8c-a69f1ba37034"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogCustomize
    {
        void EnableOpenDropDown(int dwIDCtl);
        void AddMenu(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void AddPushButton(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void AddComboBox(int dwIDCtl);
        void AddRadioButtonList(int dwIDCtl);
        void AddCheckButton(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel, [MarshalAs(UnmanagedType.Bool)] bool bChecked);
        void AddEditBox(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void AddSeparator(int dwIDCtl);
        void AddText(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetControlLabel(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetControlState(int dwIDCtl, out int pdwState);
        void SetControlState(int dwIDCtl, int dwState);
        void GetEditBoxText(int dwIDCtl, out IntPtr ppszText);
        void SetEditBoxText(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void GetCheckButtonState(int dwIDCtl, [MarshalAs(UnmanagedType.Bool)] out bool pbChecked);
        void SetCheckButtonState(int dwIDCtl, [MarshalAs(UnmanagedType.Bool)] bool bChecked);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }
}
