using System.Runtime.InteropServices;

namespace Workmate;

internal static class PdfPageSplitter
{
    private static readonly object Gate = new();
    internal static int CountPages(string source)
    {
        lock (Gate)
        {
            FPDF_InitLibrary();
            IntPtr document = IntPtr.Zero;
            try
            {
                document = FPDF_LoadDocument(source, null);
                var count = document == IntPtr.Zero ? 0 : FPDF_GetPageCount(document);
                if (count <= 0) throw new InvalidDataException("无法读取 PDF 页数，文件可能损坏或加密。");
                return count;
            }
            finally { if (document != IntPtr.Zero) FPDF_CloseDocument(document); FPDF_DestroyLibrary(); }
        }
    }
    internal static int Split(string source, string directory)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            FPDF_InitLibrary();
            IntPtr document = IntPtr.Zero;
            try
            {
                document = FPDF_LoadDocument(source, null);
                if (document == IntPtr.Zero) throw new InvalidDataException("无法读取PDF，可能已加密或损坏。");
                var count = FPDF_GetPageCount(document);
                if (count <= 0) throw new InvalidDataException("PDF没有页面。");
                for (var index = 0; index < count; index++)
                {
                    var destination = Path.Combine(directory, $"page-{index + 1}.pdf");
                    // Preserve byte-identical pages for idempotent resubmission after a restart.
                    if (File.Exists(destination)) continue;
                    var page = FPDF_CreateNewDocument();
                    try
                    {
                        if (page == IntPtr.Zero || FPDF_ImportPagesByIndex(page, document, [index], 1, 0) == 0)
                            throw new InvalidDataException($"PDF第{index + 1}页拆分失败。");
                        Exception? writeError = null;
                        using (var output = File.Create(destination + ".tmp"))
                        {
                            WriteBlock callback = (_, data, size) =>
                            {
                                try { var buffer = new byte[checked((int)size)]; Marshal.Copy(data, buffer, 0, buffer.Length); output.Write(buffer); return 1; }
                                catch (Exception ex) { writeError = ex; return 0; }
                            };
                            var writer = new FileWriter { Version = 1, Callback = callback };
                            if (FPDF_SaveAsCopy(page, ref writer, 0) == 0 || writeError is not null)
                                throw new IOException("保存PDF单页失败。", writeError);
                            GC.KeepAlive(callback);
                        }
                        File.Move(destination + ".tmp", destination, true);
                    }
                    finally { if (page != IntPtr.Zero) FPDF_CloseDocument(page); }
                }
                return count;
            }
            finally { if (document != IntPtr.Zero) FPDF_CloseDocument(document); FPDF_DestroyLibrary(); }
        }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int WriteBlock(IntPtr writer, IntPtr data, uint size);
    [StructLayout(LayoutKind.Sequential)] private struct FileWriter { public int Version; public WriteBlock Callback; }
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern void FPDF_InitLibrary();
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern void FPDF_DestroyLibrary();
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr FPDF_LoadDocument([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern int FPDF_GetPageCount(IntPtr document);
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr FPDF_CreateNewDocument();
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern int FPDF_ImportPagesByIndex(IntPtr destination, IntPtr source, int[] indexes, uint length, int index);
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern int FPDF_SaveAsCopy(IntPtr document, ref FileWriter writer, uint flags);
    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)] private static extern void FPDF_CloseDocument(IntPtr document);
}
