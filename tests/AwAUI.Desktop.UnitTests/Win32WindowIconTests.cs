using System;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwAUI.Desktop.UnitTests;

[Collection(nameof(RunRootCollection))]
public sealed class Win32WindowIconTests
{
    const uint WM_GETICON = 0x007F;
    const int ICON_SMALL = 0;
    const int ICON_BIG = 1;
    const int GCLP_HICON = -14;
    const int GCLP_HICONSM = -34;

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO
    {
        public int fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GDI_BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr GetClassLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetObjectW(IntPtr hgdiobj, int cbBuffer, out GDI_BITMAP lpvObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetBitmapBits(IntPtr hbit, int cb, byte[] lpvBits);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int DeleteObject(IntPtr ho);

    [Fact]
    public void Window_icon_sets_upright_mask_class_icons_and_persists_across_hide_show()
    {
        if (!OperatingSystem.IsWindows()) return;

        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { RunIconScenario(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        })
        {
            IsBackground = true,
            Name = "Win32WindowIconTest",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Win32 window icon test thread timed out.");
        error?.Throw();
    }

    static void RunIconScenario()
    {
        var app = new IconProbeApp();
        using var builder = AwAppBuilder.Create().UseSynchronizationContext();
        int exitCode = builder.RunApplication(app, Array.Empty<string>());

        Assert.Equal(0, exitCode);
        Assert.NotEqual(IntPtr.Zero, app.ClassIconBig);
        Assert.NotEqual(IntPtr.Zero, app.ClassIconSmall);
        Assert.NotEqual(IntPtr.Zero, app.BigIconOnShow);
        Assert.NotEqual(IntPtr.Zero, app.SmallIconOnShow);
        Assert.Equal(app.BigIconOnShow, app.BigIconAfterReshow);
        Assert.Equal(app.SmallIconOnShow, app.SmallIconAfterReshow);

        // Top quarter of source bitmap is opaque, bottom quarter is transparent:
        // AND mask bit 0 = opaque, bit 1 = transparent (top-down row order in GetBitmapBits).
        Assert.True(app.TopTransparentMaskBits < app.BottomTransparentMaskBits,
            $"Expected AND mask to be upright (fewer transparent bits in opaque top quarter than transparent bottom quarter), " +
            $"got top={app.TopTransparentMaskBits}, bottom={app.BottomTransparentMaskBits}.");
        Assert.Equal(0, app.TopTransparentMaskBits);
        Assert.True(app.BottomTransparentMaskBits > 0);
    }

    static Bitmap CreateTopHalfOpaqueBitmap(int size)
    {
        var rgba = new byte[size * size * 4];
        int opaqueRows = size / 2;
        for (int y = 0; y < opaqueRows; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int i = (y * size + x) * 4;
                rgba[i] = 0;
                rgba[i + 1] = 152;
                rgba[i + 2] = 228;
                rgba[i + 3] = 255;
            }
        }
        return Bitmap.FromRgbaUnpremultiplied(rgba, new PixelSize(size, size));
    }

    static (int TopMaskOnes, int BottomMaskOnes) MeasureMaskOrientation(IntPtr hIcon)
    {
        Assert.NotEqual(0, GetIconInfo(hIcon, out var info));
        try
        {
            Assert.NotEqual(IntPtr.Zero, info.hbmMask);
            Assert.NotEqual(0, GetObjectW(info.hbmMask, Marshal.SizeOf<GDI_BITMAP>(), out var bm));
            var bits = new byte[bm.bmWidthBytes * bm.bmHeight];
            int copied = GetBitmapBits(info.hbmMask, bits.Length, bits);
            Assert.True(copied > 0);

            int quarter = Math.Max(1, bm.bmHeight / 4);
            int topOnes = 0;
            int bottomOnes = 0;
            for (int y = 0; y < quarter; y++)
            {
                for (int x = 0; x < bm.bmWidth; x++)
                {
                    if ((bits[y * bm.bmWidthBytes + (x >> 3)] & (0x80 >> (x & 7))) != 0)
                        topOnes++;
                }
            }
            for (int y = bm.bmHeight - quarter; y < bm.bmHeight; y++)
            {
                for (int x = 0; x < bm.bmWidth; x++)
                {
                    if ((bits[y * bm.bmWidthBytes + (x >> 3)] & (0x80 >> (x & 7))) != 0)
                        bottomOnes++;
                }
            }
            return (topOnes, bottomOnes);
        }
        finally
        {
            if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
            if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
        }
    }

    sealed class IconProbeApp : Application
    {
        public IntPtr ClassIconBig { get; private set; }
        public IntPtr ClassIconSmall { get; private set; }
        public IntPtr BigIconOnShow { get; private set; }
        public IntPtr SmallIconOnShow { get; private set; }
        public IntPtr BigIconAfterReshow { get; private set; }
        public IntPtr SmallIconAfterReshow { get; private set; }
        public int TopTransparentMaskBits { get; private set; }
        public int BottomTransparentMaskBits { get; private set; }

        protected override Node CreateMainView() => new Div { Class = "w-full h-full" };

        protected override void ConfigureMainWindow(WindowOptions options)
        {
            options.Title = "AwAUI Win32 Icon Probe";
            options.Size = new Size(320, 220);
            options.Decorations = WindowDecorations.ExtendClientArea;
            options.ShowActivated = false;
            options.Icon = CreateTopHalfOpaqueBitmap(64);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            base.OnFrameworkInitializationCompleted();
            var main = WindowManager!.MainWindow!;
            main.Opened += _ =>
            {
                var hwnd = main.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                Assert.NotEqual(IntPtr.Zero, hwnd);

                ClassIconBig = GetClassLongPtrW(hwnd, GCLP_HICON);
                ClassIconSmall = GetClassLongPtrW(hwnd, GCLP_HICONSM);
                BigIconOnShow = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_BIG), IntPtr.Zero);
                SmallIconOnShow = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_SMALL), IntPtr.Zero);
                (TopTransparentMaskBits, BottomTransparentMaskBits) = MeasureMaskOrientation(BigIconOnShow);

                main.Hide();
                main.Show();
                BigIconAfterReshow = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_BIG), IntPtr.Zero);
                SmallIconAfterReshow = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_SMALL), IntPtr.Zero);

                main.Close();
            };
        }
    }
}
