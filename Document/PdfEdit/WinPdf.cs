using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenPage.Document.PdfEdit;

/*
 * The PDF renderer built into Windows 10/11 (Windows.Data.Pdf, the WinRT API that Edge's PDF viewer grew out of), called
 * through its COM ABI directly. The project stays on net8.0-windows: the C#/WinRT projection (Microsoft.Windows.SDK.NET,
 * 25 MB, +6.3 MB compressed in the single-file exe) isn't needed for the five interfaces used here. Everything is
 * offline and part of Windows. The interface IDs and vtable slots come from the Windows SDK metadata (windows.data.pdf.idl):
 *   IPdfDocumentStatics  6 LoadFromFileAsync, 7 LoadFromFileWithPasswordAsync, 8 LoadFromStreamAsync, 9 LoadFromStreamWithPasswordAsync
 *   IPdfDocument         6 GetPage, 7 get_PageCount, 8 get_IsPasswordProtected
 *   IPdfPage             6 RenderToStreamAsync, 7 RenderWithOptionsToStreamAsync, 8 PreparePageAsync, 9 get_Index, 10 get_Size,
 *                        11 get_Dimensions, 12 get_Rotation, 13 get_PreferredZoom
 *   IPdfPageRenderOptions 6/7 SourceRect, 8/9 DestinationWidth, 10/11 DestinationHeight, 12/13 BackgroundColor,
 *                        14/15 IsIgnoringHighContrast, 16/17 BitmapEncoderId
 *   IAsyncInfo           6 get_Id, 7 get_Status, 8 get_ErrorCode, 9 Cancel, 10 Close
 *   IAsyncOperation<T> / IAsyncAction   8 GetResults
 * Slots 3-5 are IInspectable's. The page is rendered into a BMP (WIC's encoder, 32 bpp BGRA) in an in-memory IStream wrapped
 * as an IRandomAccessStream (shcore CreateRandomAccessStreamOverStream) and copied into a frozen BitmapSource.
 * Async operations are waited for by polling IAsyncInfo.Status, so any thread works (PdfRenderService uses its own).
 * A WinPdfDocument is used from one thread at a time.
 */
public sealed unsafe class WinPdfDocument : IDisposable
{
    private static readonly Guid IID_IPdfDocumentStatics = new("433a0b5f-c007-4788-90f2-08143d922599");
    private static readonly Guid IID_IPdfPageRenderOptions = new("3c98056f-b7cf-4c29-9a04-52d90267f425");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IID_IRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");
    private static readonly Guid BmpEncoderId = new("69be8bb4-d66d-47c8-865a-ed1589433782");
    private const int E_ACCESSDENIED_PASSWORD = unchecked((int)0x8007052B); // HRESULT_FROM_WIN32(ERROR_WRONG_PASSWORD)

    private IntPtr _doc; // IPdfDocument*
    private readonly Size[] _sizes;

    /// <summary>Number of pages.</summary>
    public int PageCount { get; }

    private WinPdfDocument(IntPtr doc)
    {
        _doc = doc;
        uint count;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(doc, 7))(doc, &count));
        PageCount = (int)count;
        _sizes = new Size[count];
        for (int i = 0; i < count; i++) _sizes[i] = Size.Empty;
    }

    /// <summary>True when Windows' PDF renderer can be created on this PC (Windows 10/11).</summary>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                var f = Factory("Windows.Data.Pdf.PdfDocument", IID_IPdfDocumentStatics);
                Marshal.Release(f);
                return true;
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Load for showing a PDF the program may have saved itself: Windows' renderer can't open AES-256 files (what Save writes
    /// for an encrypted PDF, PdfEditWriter.SaveEncrypted). When it refuses a file that the password does open (PDFsharp), the
    /// pages are shown from an unencrypted in-memory copy (PdfEditWriter.RenderCopy; never written to disk). A wrong or missing
    /// password still throws PdfPasswordException.
    /// </summary>
    public static WinPdfDocument LoadForView(byte[] bytes, string password = null)
    {
        try { return Load(bytes, password); }
#if PDFINSPECT
        catch (Exception) { throw; } // the inspection tool (tests\PdfInspect) links this file without PdfEditWriter
#else
        catch (Exception ex) when (ex is InvalidDataException or Pdf.PdfPasswordException or COMException)
        {
            var copy = PdfEditWriter.RenderCopy(bytes, password, out var needsPassword);
            if (copy == null && needsPassword) throw new Pdf.PdfPasswordException(!string.IsNullOrEmpty(password)); // ask (again)
            if (copy == null) throw;
            return Load(copy);
        }
#endif
    }

    /// <summary>Loads a PDF from memory. Throws PdfPasswordException (wrong / missing password) or InvalidDataException.</summary>
    public static WinPdfDocument Load(byte[] bytes, string password = null)
    {
        var statics = Factory("Windows.Data.Pdf.PdfDocument", IID_IPdfDocumentStatics);
        IntPtr ras = IntPtr.Zero, op = IntPtr.Zero, hpw = IntPtr.Zero;
        try
        {
            ras = StreamFor(bytes);
            int hr;
            if (string.IsNullOrEmpty(password))
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(statics, 8))(statics, ras, &op);
            else
            {
                Check(WindowsCreateString(password, password.Length, out hpw));
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Slot(statics, 9))(statics, ras, hpw, &op);
            }
            Check(hr);
            var error = Wait(op);
            if (error != 0)
            {
                if (error is E_ACCESSDENIED_PASSWORD or unchecked((int)0x80070056)) throw new Pdf.PdfPasswordException(!string.IsNullOrEmpty(password));
                throw new InvalidDataException($"Windows couldn't read the PDF (0x{error:X8}).");
            }
            IntPtr doc;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(op, 8))(op, &doc));
            return new WinPdfDocument(doc);
        }
        finally
        {
            if (hpw != IntPtr.Zero) WindowsDeleteString(hpw);
            Release(op);
            Release(ras);
            Release(statics);
        }
    }

    /// <summary>The page's size in DIPs (1/96 in; the crop box, rotated as displayed).</summary>
    public Size PageSize(int index)
    {
        if (!_sizes[index].IsEmpty) return _sizes[index];
        var page = GetPage(index);
        try
        {
            float* size = stackalloc float[2];
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)Slot(page, 10))(page, size));
            return _sizes[index] = new Size(size[0], size[1]);
        }
        finally { Release(page); }
    }

    /// <summary>Renders a page to a frozen bitmap of the given pixel size (white background, the page's own colors).</summary>
    public BitmapSource Render(int index, int pixelWidth, int pixelHeight, double dpi = 96)
    {
        if (_doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(WinPdfDocument));
        pixelWidth = Math.Clamp(pixelWidth, 1, 12000);
        pixelHeight = Math.Clamp(pixelHeight, 1, 12000);
        var page = GetPage(index);
        IntPtr options = IntPtr.Zero, inspectable = IntPtr.Zero, mem = IntPtr.Zero, ras = IntPtr.Zero, action = IntPtr.Zero, hclass = IntPtr.Zero;
        try
        {
            Check(WindowsCreateString("Windows.Data.Pdf.PdfPageRenderOptions", 37, out hclass));
            Check(RoActivateInstance(hclass, out inspectable));
            var iid = IID_IPdfPageRenderOptions;
            Check(Marshal.QueryInterface(inspectable, in iid, out options));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(options, 9))(options, (uint)pixelWidth));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(options, 11))(options, (uint)pixelHeight));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(options, 13))(options, 0xFFFFFFFFu)); // Windows.UI.Color white {A,R,G,B}
            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte, int>)Slot(options, 15))(options, 1)); // ignore high contrast
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid, int>)Slot(options, 17))(options, BmpEncoderId));

            mem = SHCreateMemStream(null, 0);
            if (mem == IntPtr.Zero) throw new OutOfMemoryException();
            var rasIid = IID_IRandomAccessStream;
            Check(CreateRandomAccessStreamOverStream(mem, 0, ref rasIid, out ras));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Slot(page, 7))(page, ras, options, &action));
            var error = Wait(action);
            if (error != 0) throw new InvalidDataException($"Windows couldn't render page {index + 1} (0x{error:X8}).");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(action, 8))(action));
            return DecodeBmp(ReadAll(mem), dpi);
        }
        finally
        {
            if (hclass != IntPtr.Zero) WindowsDeleteString(hclass);
            Release(action);
            Release(ras);
            Release(mem);
            Release(options);
            Release(inspectable);
            Release(page);
        }
    }

    public void Dispose()
    {
        Release(_doc);
        _doc = IntPtr.Zero;
    }

    private IntPtr GetPage(int index)
    {
        if (_doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(WinPdfDocument));
        if (index < 0 || index >= PageCount) throw new ArgumentOutOfRangeException(nameof(index));
        IntPtr page;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(_doc, 6))(_doc, (uint)index, &page));
        return page;
    }

    #region COM / WinRT plumbing

    private static IntPtr Slot(IntPtr obj, int slot) => (*(IntPtr**)obj)[slot];

    private static void Release(IntPtr p)
    {
        if (p != IntPtr.Zero) Marshal.Release(p);
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    private static IntPtr Factory(string className, Guid iid)
    {
        Check(WindowsCreateString(className, className.Length, out var h));
        try
        {
            Check(RoGetActivationFactory(h, ref iid, out var factory));
            return factory;
        }
        finally { WindowsDeleteString(h); }
    }

    /// <summary>Waits for an IAsyncOperation / IAsyncAction; returns its error HRESULT (0 = completed).</summary>
    private static int Wait(IntPtr async)
    {
        var iid = IID_IAsyncInfo;
        Check(Marshal.QueryInterface(async, in iid, out var info));
        try
        {
            var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 7);
            int status;
            var spin = new SpinWait();
            var started = Environment.TickCount64;
            while (true)
            {
                Check(getStatus(info, &status));
                if (status != 0) break; // 0 Started, 1 Completed, 2 Canceled, 3 Error
                if (Environment.TickCount64 - started > 60000)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(info, 9))(info); // Cancel
                    throw new TimeoutException("Windows' PDF renderer didn't respond.");
                }
                if (spin.Count < 20) spin.SpinOnce(); else Thread.Sleep(1);
            }
            int error = 0;
            if (status == 3) Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 8))(info, &error));
            else if (status == 2) error = unchecked((int)0x800704C7); // ERROR_CANCELLED
            return status == 1 ? 0 : error == 0 ? unchecked((int)0x80004005) : error;
        }
        finally { Marshal.Release(info); }
    }

    /// <summary>An IRandomAccessStream over a copy of the bytes.</summary>
    private static IntPtr StreamFor(byte[] bytes)
    {
        var mem = SHCreateMemStream(bytes, (uint)bytes.Length);
        if (mem == IntPtr.Zero) throw new OutOfMemoryException();
        try
        {
            var iid = IID_IRandomAccessStream;
            Check(CreateRandomAccessStreamOverStream(mem, 0, ref iid, out var ras));
            return ras;
        }
        finally { Marshal.Release(mem); }
    }

    /// <summary>The whole content of an IStream (Seek 5, Read 3, Stat 12).</summary>
    private static byte[] ReadAll(IntPtr stream)
    {
        long pos;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int, long*, int>)Slot(stream, 5))(stream, 0, 2, &pos)); // STREAM_SEEK_END
        var length = pos;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int, long*, int>)Slot(stream, 5))(stream, 0, 0, &pos)); // STREAM_SEEK_SET
        var buffer = new byte[length];
        int offset = 0;
        var read = (delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, uint*, int>)Slot(stream, 3);
        fixed (byte* p = buffer)
        {
            while (offset < length)
            {
                uint got;
                Check(read(stream, p + offset, (uint)(length - offset), &got));
                if (got == 0) break;
                offset += (int)got;
            }
        }
        return buffer;
    }

    /// <summary>A 32 bpp BMP from WIC (bottom-up or top-down) as a frozen Bgr32 bitmap; other BMPs through WPF's decoder.</summary>
    internal static BitmapSource DecodeBmp(byte[] bmp, double dpi)
    {
        if (bmp.Length > 54 && bmp[0] == 'B' && bmp[1] == 'M')
        {
            int offBits = BitConverter.ToInt32(bmp, 10);
            int width = BitConverter.ToInt32(bmp, 18), height = BitConverter.ToInt32(bmp, 22);
            int bitCount = BitConverter.ToInt16(bmp, 28);
            int rows = Math.Abs(height), stride = width * 4;
            if (bitCount == 32 && width > 0 && rows > 0 && offBits + (long)stride * rows <= bmp.Length)
            {
                var pixels = new byte[stride * rows];
                if (height < 0) Buffer.BlockCopy(bmp, offBits, pixels, 0, pixels.Length);
                else
                    for (int y = 0; y < rows; y++) Buffer.BlockCopy(bmp, offBits + (rows - 1 - y) * stride, pixels, y * stride, stride);
                var source = BitmapSource.Create(width, rows, dpi, dpi, PixelFormats.Bgr32, null, pixels, stride);
                source.Freeze();
                return source;
            }
        }
        var decoder = BitmapDecoder.Create(new MemoryStream(bmp), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoActivateInstance(IntPtr activatableClassId, out IntPtr instance);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int CreateRandomAccessStreamOverStream(IntPtr stream, int options, ref Guid riid, out IntPtr ppv);

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static extern IntPtr SHCreateMemStream(byte[] pInit, uint cbInit);

    #endregion
}
