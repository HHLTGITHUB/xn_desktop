using System.Runtime.InteropServices;
using IComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using FORMATETC = System.Runtime.InteropServices.ComTypes.FORMATETC;
using STGMEDIUM = System.Runtime.InteropServices.ComTypes.STGMEDIUM;
using TYMED = System.Runtime.InteropServices.ComTypes.TYMED;
using DVASPECT = System.Runtime.InteropServices.ComTypes.DVASPECT;

namespace DeskZones.Native;

/// <summary>
/// Drags files the way Explorer does: with the shell's own data object, which lets the drop target
/// (the desktop, an Explorer window) run the move or copy in the background. A plain WPF data object
/// makes Explorer finish the whole file operation before the drop returns, so the dragged image
/// froze at the drop point for a second or more.
/// </summary>
public static class ShellDrag
{
    public const int None = 0, Copy = 1, Move = 2, Link = 4;

    /// <summary>
    /// Runs the drag loop. <paramref name="feedback"/> is called as the mouse moves and returns true to keep
    /// the default cursors; <paramref name="released"/> is called once, the moment the button is let go.
    /// Returns the effect the target chose.
    /// </summary>
    public static int Run(IReadOnlyList<string> paths, int allowed, bool preferMove,
        Func<bool> feedback, Action released)
    {
        var data = Create(paths);
        if (preferMove) SetDword(data, "Preferred DropEffect", Move);
        try
        {
            if (data is IDataObjectAsyncCapability async) async.SetAsyncMode(1);
        }
        catch
        {
            // a data object without async support still works, synchronously
        }
        var source = new DropSource(feedback, released);
        DoDragDrop(data, source, allowed, out var effect);
        return effect;
    }

    /// <summary>A shell data object for these paths, rooted at the namespace root so they may sit in different folders.</summary>
    private static IComDataObject Create(IReadOnlyList<string> paths)
    {
        var pidls = new List<IntPtr>();
        IntPtr root = IntPtr.Zero;
        try
        {
            foreach (var p in paths)
                if (SHParseDisplayName(p, IntPtr.Zero, out var pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
                    pidls.Add(pidl);
            SHGetSpecialFolderLocation(IntPtr.Zero, 0 /* CSIDL_DESKTOP: the namespace root */, out root);
            var iid = typeof(IComDataObject).GUID;
            int hr = SHCreateDataObject(root, (uint)pidls.Count, pidls.Count > 0 ? pidls.ToArray() : null, null, ref iid, out var data);
            Marshal.ThrowExceptionForHR(hr);
            return data;
        }
        finally
        {
            foreach (var p in pidls) Marshal.FreeCoTaskMem(p);
            if (root != IntPtr.Zero) Marshal.FreeCoTaskMem(root);
        }
    }

    private static void SetDword(IComDataObject data, string format, int value)
    {
        var mem = Marshal.AllocHGlobal(4);
        Marshal.WriteInt32(mem, value);
        var fmt = new FORMATETC
        {
            cfFormat = (short)RegisterClipboardFormat(format),
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL,
        };
        var medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = mem };
        try
        {
            data.SetData(ref fmt, ref medium, true); // the data object owns the memory now
        }
        catch
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private sealed class DropSource : IDropSource
    {
        private const int S_OK = 0, DRAGDROP_S_DROP = 0x00040100, DRAGDROP_S_CANCEL = 0x00040101, DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
        private const int MK_LBUTTON = 1;
        private readonly Func<bool> _feedback;
        private readonly Action _released;
        private bool _done;

        public DropSource(Func<bool> feedback, Action released)
        {
            _feedback = feedback;
            _released = released;
        }

        public int QueryContinueDrag(int escapePressed, int keyState)
        {
            if (escapePressed != 0) return Finish(DRAGDROP_S_CANCEL);
            if ((keyState & MK_LBUTTON) == 0) return Finish(DRAGDROP_S_DROP);
            return S_OK;
        }

        private int Finish(int result)
        {
            if (!_done)
            {
                _done = true;
                _released();
            }
            return result;
        }

        public int GiveFeedback(int effect) => _feedback() ? DRAGDROP_S_USEDEFAULTCURSORS : S_OK;
    }

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag(int fEscapePressed, int grfKeyState);
        [PreserveSig] int GiveFeedback(int dwEffect);
    }

    [ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataObjectAsyncCapability
    {
        void SetAsyncMode(int fDoOpAsync);
        void GetAsyncMode(out int pfIsOpAsync);
        void StartOperation(IntPtr pbcReserved);
        void InOperation(out int pfInAsyncOp);
        void EndOperation(int hResult, IntPtr pbcReserved, int dwEffects);
    }

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(IComDataObject pDataObj, IDropSource pDropSource, int dwOKEffects, out int pdwEffect);

    [DllImport("shell32.dll")]
    private static extern int SHCreateDataObject(IntPtr pidlFolder, uint cidl, IntPtr[]? apidl, IComDataObject? pdtInner, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IComDataObject ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int csidl, out IntPtr ppidl);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);
}
