using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace WinCalendar
{
    internal static class ScrollingPage
    {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        internal static async Task<Bitmap> Capture()
        {
            Point point = Cursor.Position;
            IntPtr window = GetForegroundWindow();
            if (GetAncestor(WindowFromPoint(point), 2) != window)
                throw Error("Наведите курсор на страницу в активном окне.", "Point at the page in the active window.");
            AutomationElement element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            ScrollPattern scroll = null;
            while (element != null)
            {
                object pattern;
                if (element.TryGetCurrentPattern(ScrollPattern.Pattern, out pattern) && ((ScrollPattern)pattern).Current.VerticallyScrollable)
                {
                    scroll = (ScrollPattern)pattern;
                    break;
                }
                if (element.Current.NativeWindowHandle == window.ToInt64()) break;
                element = TreeWalker.RawViewWalker.GetParent(element);
            }
            if (scroll == null)
                throw Error("Под курсором нет области с доступной вертикальной прокруткой.", "No accessible vertical scrolling area under the pointer.");
            var bounds = element.Current.BoundingRectangle;
            Rectangle area = Rectangle.FromLTRB((int)Math.Ceiling(bounds.Left), (int)Math.Ceiling(bounds.Top),
                (int)Math.Floor(bounds.Right), (int)Math.Floor(bounds.Bottom));
            if (area.Width < 16 || area.Height < 32 || !Screen.FromPoint(point).Bounds.Contains(area))
                throw Error("Разместите область прокрутки целиком на одном экране.", "Place the entire scrolling area on one display.");

            double originalPosition = scroll.Current.VerticalScrollPercent;
            Bitmap result = null;
            try
            {
                await Move(scroll, 0, window);
                double view = scroll.Current.VerticalViewSize;
                if (view <= 0 || view >= 100) throw Changed();
                double travel = area.Height * (100 / view - 1);
                double height = area.Height + Math.Ceiling(travel);
                if (height > 32767 || height * area.Width > 32000000)
                    throw Error("Страница слишком длинная. Уменьшите масштаб и повторите.", "Page is too long. Zoom out and try again.");
                result = new Bitmap(area.Width, (int)height, PixelFormat.Format32bppRgb);
                using (Graphics output = Graphics.FromImage(result))
                using (Bitmap frame = new Bitmap(area.Width, area.Height))
                using (Graphics grab = Graphics.FromImage(frame))
                {
                    int offset = 0;
                    while (true)
                    {
                        CheckActive(window);
                        grab.CopyFromScreen(area.Location, Point.Empty, area.Size);
                        int seam = offset == 0 ? 0 : area.Height / 4;
                        Rectangle strip = new Rectangle(0, seam, area.Width, area.Height - seam);
                        output.DrawImage(frame, new Rectangle(0, offset + seam, strip.Width, strip.Height), strip, GraphicsUnit.Pixel);
                        if (offset + area.Height >= result.Height) break;
                        double target = Math.Min(100, (offset + area.Height * 0.5) * 100 / travel);
                        double position = await Move(scroll, target, window);
                        if (Math.Abs(scroll.Current.VerticalViewSize - view) > 0.05 || !element.Current.BoundingRectangle.Equals(bounds)) throw Changed();
                        int next = target == 100 ? result.Height - area.Height : (int)Math.Round(position * travel / 100);
                        if (next <= offset || next - offset > area.Height * 0.75) throw Changed();
                        offset = next;
                    }
                }
                Bitmap complete = result;
                result = null;
                return complete;
            }
            finally
            {
                if (result != null) result.Dispose();
                try { scroll.SetScrollPercent(ScrollPattern.NoScroll, originalPosition); }
                catch (InvalidOperationException) { }
                catch (ElementNotAvailableException) { }
            }
        }

        private static async Task<double> Move(ScrollPattern scroll, double target, IntPtr window)
        {
            CheckActive(window);
            scroll.SetScrollPercent(ScrollPattern.NoScroll, target);
            for (int attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(80);
                CheckActive(window);
                double position = scroll.Current.VerticalScrollPercent;
                if (Math.Abs(position - target) <= 0.2)
                {
                    await Task.Delay(80);
                    return scroll.Current.VerticalScrollPercent;
                }
            }
            throw Changed();
        }

        private static void CheckActive(IntPtr window)
        {
            if (GetForegroundWindow() != window || GetAsyncKeyState((int)Keys.Escape) < 0)
                throw new OperationCanceledException();
        }

        private static Exception Changed()
        {
            return Error("Не удалось собрать всю страницу. Проверьте, что содержимое загрузилось и размер страницы стабилен.",
                "Could not capture the whole page. Wait for the content and page size to settle.");
        }

        private static Exception Error(string ru, string en) { return new InvalidOperationException(ScreenshotShortcuts.Label(ru, en)); }
    }
}
