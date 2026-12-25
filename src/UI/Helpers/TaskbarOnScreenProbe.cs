using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LiteMonitor.src.UI.Helpers
{
    /// <summary>
    /// 抓取“任务栏窗口自身 DC”和“屏幕对应区域”，交给 TaskbarVisibilityProbe 比较，
    /// 用于识别“IsWindowVisible=true 但屏幕上看不见”的陈旧合成状态。
    /// </summary>
    internal static class TaskbarOnScreenProbe
    {
        private const int SRCCOPY = 0x00CC0020;
        private const int CAPTUREBLT = 0x40000000;
        private const uint DIB_RGB_COLORS = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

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

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, int rop);
        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);

        /// <summary>
        /// 屏幕坐标点是否被任务栏宿主之外的窗口遮挡。
        /// 命中任务栏宿主（Shell_TrayWnd）或其子窗口（包括我们自己的任务栏窗口、分层窗口透出到任务栏的部分）
        /// 返回 false；命中全屏程序、开始菜单、通知中心、主界面、悬浮提示、右键菜单等返回 true。
        /// 注意：分层窗口的透明色键像素会被命中测试穿透，所以不能以“必须命中自己”作为判定条件。
        /// </summary>
        public static bool IsCoveredByOtherWindow(Form form, IntPtr taskbarHandle, Point screenPoint)
        {
            if (form == null || !form.IsHandleCreated) return true;
            IntPtr hit = WindowFromPoint(new POINT { X = screenPoint.X, Y = screenPoint.Y });
            if (hit == IntPtr.Zero) return false;

            // GA_ROOT: 沿父窗口链找到顶层窗口（拥有者关系不算，弹出提示/菜单会得到其自身顶层句柄）
            IntPtr root = GetAncestor(hit, 2 /* GA_ROOT */);
            return root != taskbarHandle;
        }

        /// <summary>
        /// 比较窗口自绘内容与屏幕实际像素。抓图失败或窗口未完整落在一块屏幕内时返回 false。
        /// </summary>
        public static bool TryEvaluate(Form form, Color colorKey, out TaskbarVisibilityVerdict verdict)
        {
            verdict = default;
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return false;
            if (!GetWindowRect(form.Handle, out RECT wr)) return false;

            var rect = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
            if (rect.Width <= 0 || rect.Height <= 0) return false;

            Screen screen = Screen.FromRectangle(rect);
            if (screen == null) return false;

            // 只检查完整落在屏幕内的状态；自动隐藏/部分移出屏幕属于正常遮挡，不参与判定。
            if (Rectangle.Intersect(rect, screen.Bounds) != rect) return false;

            int width = rect.Width;
            int height = rect.Height;

            IntPtr ownDc = GetDC(form.Handle);
            if (ownDc == IntPtr.Zero) return false;

            IntPtr memDc = IntPtr.Zero;
            IntPtr bmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            Graphics? desktopGraphics = null;
            IntPtr desktopDc = IntPtr.Zero;

            try
            {
                memDc = CreateCompatibleDC(ownDc);
                if (memDc == IntPtr.Zero) return false;

                bmp = CreateCompatibleBitmap(ownDc, width, height);
                if (bmp == IntPtr.Zero) return false;

                oldBmp = SelectObject(memDc, bmp);

                // 1) 窗口自身 DC 的实际绘制内容
                if (!BitBlt(memDc, 0, 0, width, height, ownDc, 0, 0, SRCCOPY)) return false;
                var own = new byte[width * height * 4];
                if (!TryReadDib(memDc, bmp, width, height, own)) return false;

                // 2) 屏幕同一矩形区域的实际合成结果
                desktopGraphics = Graphics.FromHwnd(IntPtr.Zero);
                desktopDc = desktopGraphics.GetHdc();
                if (desktopDc == IntPtr.Zero) return false;
                if (!BitBlt(memDc, 0, 0, width, height, desktopDc, rect.Left, rect.Top, SRCCOPY | CAPTUREBLT))
                {
                    return false;
                }
                var onScreen = new byte[width * height * 4];
                if (!TryReadDib(memDc, bmp, width, height, onScreen)) return false;

                verdict = TaskbarVisibilityProbe.Compare(
                    own, onScreen, width, height, colorKey.R, colorKey.G, colorKey.B);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (desktopDc != IntPtr.Zero) desktopGraphics?.ReleaseHdc(desktopDc);
                desktopGraphics?.Dispose();
                if (oldBmp != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBmp);
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                ReleaseDC(form.Handle, ownDc);
            }
        }

        private static bool TryReadDib(IntPtr memDc, IntPtr bmp, int width, int height, byte[] buffer)
        {
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // 顶向下
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            int lines = GetDIBits(memDc, bmp, 0, (uint)height, buffer, ref bmi, DIB_RGB_COLORS);
            return lines == height;
        }
    }
}
