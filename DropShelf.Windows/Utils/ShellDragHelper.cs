using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using DropShelf.Models;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace DropShelf.Utils;

public static class ShellDragHelper
{
    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040102;

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHDoDragDrop(
        IntPtr hwnd,
        ComIDataObject pdata,
        IntPtr pdsrc,
        uint dwEffect,
        out uint pdwEffect);

    public static DragDropEffects StartDrag(DependencyObject dragSource, IReadOnlyList<ShelfItem> items)
    {
        if (items.Count == 0) return DragDropEffects.None;

        var filePaths = items
            .Where(i => !string.IsNullOrEmpty(i.FilePath) && (File.Exists(i.FilePath) || Directory.Exists(i.FilePath)))
            .Select(i => Path.GetFullPath(i.FilePath!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (filePaths.Count > 0)
        {
            try
            {
                var comDataObject = new NativeFileDataObject(filePaths);
                uint allowedEffects = (uint)(DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
                int hr = SHDoDragDrop(IntPtr.Zero, comDataObject, IntPtr.Zero, allowedEffects, out uint finalEffect);

                if (hr == DRAGDROP_S_DROP)
                {
                    return (DragDropEffects)finalEffect;
                }

                if (hr == DRAGDROP_S_CANCEL)
                {
                    return DragDropEffects.None;
                }

                if (hr >= 0)
                {
                    return finalEffect != 0 ? (DragDropEffects)finalEffect : DragDropEffects.None;
                }
            }
            catch
            {
                // Fall back to managed WPF DoDragDrop below if native shell drag fails
            }

            try
            {
                var fallback = new DataObject();
                fallback.SetData(DataFormats.FileDrop, filePaths.ToArray());
                return DragDrop.DoDragDrop(dragSource, fallback, DragDropEffects.Copy | DragDropEffects.Link);
            }
            catch
            {
                return DragDropEffects.None;
            }
        }

        // Text or URL items
        var textItems = items.Select(i => i.StringContent ?? i.Name);
        var combined = string.Join(Environment.NewLine, textItems);
        var dataObject = new DataObject();
        dataObject.SetText(combined);

        try
        {
            return DragDrop.DoDragDrop(dragSource, dataObject, DragDropEffects.Copy);
        }
        catch
        {
            return DragDropEffects.None;
        }
    }

    private sealed class NativeFileDataObject : ComIDataObject
    {
        private const int S_OK = 0;
        private const int DATA_S_SAMEFORMATETC = 0x00040130;
        private const int DV_E_FORMATETC = unchecked((int)0x80040064);
        private const int DV_E_TYMED = unchecked((int)0x80040069);
        private const int E_FAIL = unchecked((int)0x80004005);
        private const int E_NOTIMPL = unchecked((int)0x80004001);
        private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);

        private const short CF_HDROP = 15;
        private const uint GMEM_MOVEABLE = 0x0002;
        private const uint GMEM_ZEROINIT = 0x0040;
        private const uint DROPEFFECT_COPY = 1u;

        private readonly short _cfPreferredDropEffect;
        private readonly short _cfFileNameW;
        private readonly byte[] _hdropBytes;
        private readonly byte[] _preferredDropEffectBytes;
        private readonly byte[]? _fileNameWBytes;
        private readonly Dictionary<short, byte[]> _extraFormats = [];

        public NativeFileDataObject(IReadOnlyList<string> filePaths)
        {
            _cfPreferredDropEffect = unchecked((short)RegisterClipboardFormat("Preferred DropEffect"));
            _cfFileNameW = unchecked((short)RegisterClipboardFormat("FileNameW"));
            _hdropBytes = BuildHDropBytes(filePaths);
            _preferredDropEffectBytes = BitConverter.GetBytes(DROPEFFECT_COPY);
            _fileNameWBytes = filePaths.Count == 1
                ? Encoding.Unicode.GetBytes(filePaths[0] + "\0")
                : null;
        }

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;

            if (!IsSupportedAspectAndIndex(format) || !TryGetBytes(format.cfFormat, out var bytes) || bytes == null)
            {
                Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
                return;
            }

            if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0)
            {
                Marshal.ThrowExceptionForHR(DV_E_TYMED);
                return;
            }

            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = AllocateHGlobalBytes(bytes);
            medium.pUnkForRelease = null;
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        {
            if (!IsSupportedAspectAndIndex(format) || !TryGetBytes(format.cfFormat, out var bytes) || bytes == null)
            {
                Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
                return;
            }

            if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0 ||
                medium.tymed != TYMED.TYMED_HGLOBAL ||
                medium.unionmember == IntPtr.Zero)
            {
                Marshal.ThrowExceptionForHR(DV_E_TYMED);
                return;
            }

            ulong availableBytes = GlobalSize(medium.unionmember).ToUInt64();
            if (availableBytes < (ulong)bytes.Length)
            {
                Marshal.ThrowExceptionForHR(E_FAIL);
                return;
            }

            IntPtr ptr = GlobalLock(medium.unionmember);
            if (ptr == IntPtr.Zero)
            {
                Marshal.ThrowExceptionForHR(E_FAIL);
            }

            try
            {
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
            }
            finally
            {
                GlobalUnlock(medium.unionmember);
            }
        }

        public int QueryGetData(ref FORMATETC format)
        {
            if (!IsSupportedAspectAndIndex(format) || !TryGetBytes(format.cfFormat, out _))
            {
                return DV_E_FORMATETC;
            }

            if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0)
            {
                return DV_E_TYMED;
            }

            return S_OK;
        }

        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
        {
            formatOut = formatIn;
            formatOut.ptd = IntPtr.Zero;
            return DATA_S_SAMEFORMATETC;
        }

        public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
        {
            if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero)
            {
                Marshal.ThrowExceptionForHR(DV_E_TYMED);
            }

            const ulong maxBufferBytes = 16 * 1024 * 1024;
            ulong size = GlobalSize(medium.unionmember).ToUInt64();
            if (size > 0 && size <= maxBufferBytes && formatIn.cfFormat != CF_HDROP)
            {
                IntPtr ptr = GlobalLock(medium.unionmember);
                if (ptr != IntPtr.Zero)
                {
                    try
                    {
                        var buffer = new byte[(int)size];
                        Marshal.Copy(ptr, buffer, 0, buffer.Length);
                        _extraFormats[formatIn.cfFormat] = buffer;
                    }
                    finally
                    {
                        GlobalUnlock(medium.unionmember);
                    }
                }
            }

            if (release)
            {
                ReleaseStgMedium(ref medium);
            }
        }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET)
            {
                Marshal.ThrowExceptionForHR(E_NOTIMPL);
            }

            var seen = new HashSet<short>();
            var formats = new List<FORMATETC>();

            void AddFormat(short cf)
            {
                if (cf == 0 || !seen.Add(cf)) return;
                formats.Add(new FORMATETC
                {
                    cfFormat = cf,
                    ptd = IntPtr.Zero,
                    dwAspect = DVASPECT.DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = TYMED.TYMED_HGLOBAL
                });
            }

            AddFormat(CF_HDROP);
            AddFormat(_cfPreferredDropEffect);
            if (_fileNameWBytes != null)
            {
                AddFormat(_cfFileNameW);
            }
            foreach (var cf in _extraFormats.Keys)
            {
                AddFormat(cf);
            }

            int hr = SHCreateStdEnumFmtEtc((uint)formats.Count, formats.ToArray(), out var enumFormatEtc);
            Marshal.ThrowExceptionForHR(hr);
            return enumFormatEtc;
        }

        public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
        {
            connection = 0;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        public void DUnadvise(int connection)
        {
            Marshal.ThrowExceptionForHR(OLE_E_ADVISENOTSUPPORTED);
        }

        public int EnumDAdvise(out IEnumSTATDATA? enumAdvise)
        {
            enumAdvise = null;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        private static bool IsSupportedAspectAndIndex(FORMATETC format)
        {
            bool validAspect = format.dwAspect == DVASPECT.DVASPECT_CONTENT || format.dwAspect == 0;
            bool validIndex = format.lindex == -1 || format.lindex == 0;
            return validAspect && validIndex;
        }

        private bool TryGetBytes(short cfFormat, out byte[]? bytes)
        {
            if (cfFormat == CF_HDROP)
            {
                bytes = _hdropBytes;
                return true;
            }

            if (cfFormat != 0 && cfFormat == _cfPreferredDropEffect)
            {
                bytes = _preferredDropEffectBytes;
                return true;
            }

            if (cfFormat != 0 && cfFormat == _cfFileNameW && _fileNameWBytes != null)
            {
                bytes = _fileNameWBytes;
                return true;
            }

            if (_extraFormats.TryGetValue(cfFormat, out var extra))
            {
                bytes = extra;
                return true;
            }

            bytes = null;
            return false;
        }

        private static byte[] BuildHDropBytes(IReadOnlyList<string> filePaths)
        {
            using var ms = new MemoryStream();
            // DROPFILES header (20 bytes): pFiles = 20, pt = (0,0), fNC = 0, fWide = 1
            ms.Write(BitConverter.GetBytes(20), 0, 4);
            ms.Write(BitConverter.GetBytes(0), 0, 4);
            ms.Write(BitConverter.GetBytes(0), 0, 4);
            ms.Write(BitConverter.GetBytes(0), 0, 4);
            ms.Write(BitConverter.GetBytes(1), 0, 4);

            foreach (var path in filePaths)
            {
                var pathBytes = Encoding.Unicode.GetBytes(path + "\0");
                ms.Write(pathBytes, 0, pathBytes.Length);
            }

            // Double-null terminator
            ms.WriteByte(0);
            ms.WriteByte(0);
            return ms.ToArray();
        }

        private static IntPtr AllocateHGlobalBytes(byte[] data)
        {
            IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)data.Length);
            if (hGlobal == IntPtr.Zero)
            {
                throw new OutOfMemoryException("GlobalAlloc failed.");
            }

            IntPtr ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                throw new InvalidOperationException("GlobalLock failed.");
            }

            try
            {
                Marshal.Copy(data, 0, ptr, data.Length);
            }
            catch
            {
                GlobalUnlock(hGlobal);
                GlobalFree(hGlobal);
                throw;
            }

            GlobalUnlock(hGlobal);
            return hGlobal;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr GlobalSize(IntPtr hMem);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("ole32.dll")]
        private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

        [DllImport("shell32.dll", PreserveSig = true)]
        private static extern int SHCreateStdEnumFmtEtc(
            uint cfmt,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FORMATETC[] afmt,
            out IEnumFORMATETC ppenumFormatEtc);
    }
}
