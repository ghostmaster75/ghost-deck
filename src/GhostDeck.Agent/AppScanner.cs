using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public static class AppScanner
{
    public static List<InstalledAppItem> ScanInstalledApps()
    {
        var results = new Dictionary<string, InstalledAppItem>(StringComparer.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows())
        {
            var commonBuiltins = new[]
            {
                ("calc", "Calculator", "calc.exe"),
                ("notepad", "Notepad", "notepad.exe"),
                ("mspaint", "Paint", "mspaint.exe"),
                ("explorer", "Explorer", "explorer.exe"),
                ("cmd", "Command Prompt", "cmd.exe"),
                ("wt", "Windows Terminal", "wt.exe"),
                ("taskmgr", "Task Manager", "taskmgr.exe")
            };
            foreach (var (id, name, exe) in commonBuiltins)
            {
                var full = ResolveOnPath(exe) ?? exe;
                results[id] = new InstalledAppItem(id, name, full, TryExtractWindowsIconBmpDataUri(full), "system");
            }

            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
            };

            foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
            {
                try
                {
                    foreach (var exe in Directory.EnumerateFiles(root, "*.exe", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 3,
                        IgnoreInaccessible = true
                    }))
                    {
                        var fileName = Path.GetFileNameWithoutExtension(exe);
                        if (string.IsNullOrWhiteSpace(fileName) || IsNoiseExe(fileName)) continue;
                        var id = MakeId(exe);
                        if (!results.ContainsKey(id))
                        {
                            var iconUri = TryExtractWindowsIconBmpDataUri(exe);
                            results[id] = new InstalledAppItem(id, CleanTitle(fileName), exe, iconUri, "scan");
                        }
                        if (results.Count >= 180) break;
                    }
                }
                catch { }
                if (results.Count >= 180) break;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var appDirs = new[] { "/usr/share/applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share/applications") };
            foreach (var dir in appDirs.Where(Directory.Exists))
            {
                foreach (var desktop in Directory.EnumerateFiles(dir, "*.desktop").Take(120))
                {
                    try
                    {
                        string? name = null, exec = null;
                        foreach (var line in File.ReadLines(desktop))
                        {
                            if (line.StartsWith("Name=") && name is null) name = line[5..].Trim();
                            else if (line.StartsWith("Exec=") && exec is null)
                            {
                                var raw = line[5..].Trim();
                                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length > 0) exec = parts[0];
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(exec))
                        {
                            var id = MakeId(desktop);
                            results[id] = new InstalledAppItem(id, name, exec, null, "desktop");
                        }
                    }
                    catch { }
                }
            }
        }

        return results.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsNoiseExe(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("unins") || lower.Contains("setup") || lower.Contains("crash")
            || lower.Contains("update") || lower.Contains("helper") || lower.Contains("webview2")
            || lower.StartsWith("vc_redist");
    }

    private static string CleanTitle(string raw) =>
        raw.Replace('_', ' ').Replace('-', ' ').Trim();

    private static string MakeId(string path)
    {
        var h = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..10].ToLowerInvariant();
        return $"app_{h}";
    }

    private static string? ResolveOnPath(string exe)
    {
        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var cand = Path.Combine(dir.Trim(), exe);
                if (File.Exists(cand)) return cand;
            }
        }
        catch { }
        return null;
    }

    private static string? TryExtractWindowsIconBmpDataUri(string filePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        IntPtr hLarge = IntPtr.Zero;
        try
        {
            uint count = ExtractIconEx(filePath, 0, out hLarge, out IntPtr hSmall, 1);
            if (hSmall != IntPtr.Zero) DestroyIcon(hSmall);
            if (count == 0 || hLarge == IntPtr.Zero) return null;

            var bmp32 = IconTo32BitBmpBytes(hLarge, 32, 32);
            if (bmp32 is null) return null;
            return "data:image/bmp;base64," + Convert.ToBase64String(bmp32);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hLarge != IntPtr.Zero) DestroyIcon(hLarge);
        }
    }

    private static byte[]? IconTo32BitBmpBytes(IntPtr hIcon, int w, int h)
    {
        IntPtr hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero) return null;
        IntPtr hdcMem = CreateCompatibleDC(hdcScreen);
        IntPtr hBmp = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;

        try
        {
            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0;

            hBmp = CreateDIBSection(hdcScreen, ref bmi, 0, out IntPtr ppvBits, IntPtr.Zero, 0);
            if (hBmp == IntPtr.Zero || ppvBits == IntPtr.Zero) return null;

            hOld = SelectObject(hdcMem, hBmp);
            if (!DrawIconEx(hdcMem, 0, 0, hIcon, w, h, 0, IntPtr.Zero, 0x0003))
                return null;

            int pixelBytes = w * h * 4;
            var pixels = new byte[pixelBytes];
            Marshal.Copy(ppvBits, pixels, 0, pixelBytes);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            int fileHeaderSize = 14;
            int infoHeaderSize = 40;
            int bfOffBits = fileHeaderSize + infoHeaderSize;

            bw.Write((byte)'B'); bw.Write((byte)'M');
            bw.Write((uint)(bfOffBits + pixelBytes));
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((uint)bfOffBits);

            bw.Write((uint)infoHeaderSize);
            bw.Write(w);
            bw.Write(h);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)0);
            bw.Write((uint)pixelBytes);
            bw.Write(0);
            bw.Write(0);
            bw.Write((uint)0);
            bw.Write((uint)0);

            for (int row = h - 1; row >= 0; row--)
            {
                bw.Write(pixels, row * w * 4, w * 4);
            }
            bw.Flush();
            return ms.ToArray();
        }
        finally
        {
            if (hOld != IntPtr.Zero) SelectObject(hdcMem, hOld);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }
}
