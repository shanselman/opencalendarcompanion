using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace OpenFilesCompanion;

static class FileIcons
{
    static readonly Dictionary<string, string> cache = new(StringComparer.OrdinalIgnoreCase);

    public static string Get(string extension)
    {
        if (cache.TryGetValue(extension, out var cached)) return cached;
        // USEFILEATTRIBUTES reads the association, not a local or remote document.
        var result = SHGetFileInfo(extension.Length == 0 ? "file" : "." + extension, 0x80, out var info,
            (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100 | 0x10);
        if (result == IntPtr.Zero || info.Icon == IntPtr.Zero)
            throw new InvalidOperationException("Windows could not load the file-type icon.");
        try
        {
            var png = IconToPng(info.Icon);
            return cache[extension] = "data:image/png;base64," + Convert.ToBase64String(png);
        }
        finally { DestroyIcon(info.Icon); }
    }

    static byte[] IconToPng(IntPtr hIcon)
    {
        if (!GetIconInfo(hIcon, out var iconInfo))
            throw new InvalidOperationException("Windows could not inspect the file-type icon.");
        try
        {
            var hBitmap = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (GetObjectW(hBitmap, Marshal.SizeOf<BITMAP>(), out var bmp) == 0 || bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
                throw new InvalidOperationException("Windows returned an empty file-type icon.");

            var width = bmp.bmWidth;
            var height = iconInfo.hbmColor != IntPtr.Zero ? bmp.bmHeight : bmp.bmHeight / 2;
            var pixels = ReadPixelsBgra(hBitmap, width, height);
            var hasAlpha = false;
            for (var i = 3; i < pixels.Length; i += 4)
                if (pixels[i] != 0) { hasAlpha = true; break; }
            if (!hasAlpha && iconInfo.hbmMask != IntPtr.Zero)
            {
                var mask = ReadPixelsBgra(iconInfo.hbmMask, width, height);
                for (var i = 0; i < pixels.Length; i += 4)
                    pixels[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
            }
            return EncodePng(width, height, pixels);
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
        }
    }

    static byte[] ReadPixelsBgra(IntPtr hBitmap, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };
        var hdc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref header, 0) == 0)
                throw new InvalidOperationException("Windows could not read the file-type icon pixels.");
        }
        finally { ReleaseDC(IntPtr.Zero, hdc); }
        return pixels;
    }

    static byte[] EncodePng(int width, int height, byte[] bgra)
    {
        var raw = new byte[height * (1 + width * 4)];
        for (var y = 0; y < height; y++)
        {
            var dst = y * (1 + width * 4);
            raw[dst++] = 0; // filter: None
            var src = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                raw[dst++] = bgra[src + 2]; // R
                raw[dst++] = bgra[src + 1]; // G
                raw[dst++] = bgra[src];     // B
                raw[dst++] = bgra[src + 3]; // A
                src += 4;
            }
        }

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            idat = compressed.ToArray();
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR"u8, ihdr);
        WriteChunk(png, "IDAT"u8, idat);
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        output.Write(buf);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(buf, Crc32(type, data));
        output.Write(buf);
    }

    static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        Update(ref crc, type);
        Update(ref crc, data);
        return ~crc;

        static void Update(ref uint c, ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                c ^= b;
                for (var bit = 0; bit < 8; bit++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO { public bool fIcon; public uint xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
    [DllImport("gdi32.dll")]
    static extern int GetObjectW(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
        [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbi, uint uUsage);
}
