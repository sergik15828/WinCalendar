using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WinCalendar
{
    internal static class FlyoutRevealSelfTest
    {
        internal static async Task RunAsync(string directory, Action<bool, string> check)
        {
            using (CalendarPopup popup = new CalendarPopup(delegate { return new DateTime(2026, 11, 12); }, delegate { }))
            {
                popup.RevealAnimation.Enabled = true;
                popup.RevealAnimation.MotionAllowed = delegate { return true; };
                var frames = new List<Tuple<Rectangle, byte>>();
                var trace = new List<string> { "milliseconds,x,y,width,height,alpha" };
                Stopwatch clock = Stopwatch.StartNew();
                bool nativeAlphaMatches = true;
                popup.RevealAnimation.FramePresented += delegate(Rectangle bounds, byte alpha)
                {
                    frames.Add(Tuple.Create(bounds, alpha));
                    trace.Add(String.Join(",", clock.ElapsedMilliseconds, bounds.X, bounds.Y, bounds.Width, bounds.Height, alpha));
                    uint key, flags; byte actual;
                    nativeAlphaMatches &= GetLayeredWindowAttributes(popup.Handle, out key, out actual, out flags) && actual == alpha;
                };
                Point anchor = new Point(400, 500);
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                byte firstVisibleAlpha = 255;
                popup.ViewWindow.VisibleChanged += delegate
                {
                    if (!popup.Visible) return;
                    uint key, flags;
                    GetLayeredWindowAttributes(popup.Handle, out key, out firstVisibleAlpha, out flags);
                };
                popup.ShowAt(anchor, work);
                Rectangle target = CalendarPopup.Place(popup.Panel.NaturalSize, anchor, work);
                IntPtr handle = popup.Handle;
                check(popup.Visible && firstVisibleAlpha == 0 && popup.RevealAnimation.Running && popup.Bounds == target,
                    "Opening starts transparent at the final window bounds");
                int hiddenDuringOpen = 0;
                popup.ViewWindow.VisibleChanged += delegate { if (!popup.Visible) hiddenDuringOpen++; };
                await Settle(popup);
                check(popup.Visible && popup.Bounds == target && popup.RevealAnimation.Alpha == 255 && popup.Handle == handle && hiddenDuringOpen == 0,
                    "Opening settles without hiding or replacing the window: visible=" + popup.Visible + ", bounds=" + popup.Bounds
                    + ", expected=" + target + ", alpha=" + popup.RevealAnimation.Alpha + ", same handle=" + (popup.Handle == handle)
                    + ", hide count=" + hiddenDuringOpen + ", frames=" + frames.Count);
                check(frames.Count >= 2 && nativeAlphaMatches && frames.Any(f => f.Item2 > 1 && f.Item2 < 255)
                    && frames.Zip(frames.Skip(1), (a, b) => b.Item2 >= a.Item2).All(value => value)
                    && frames.All(f => f.Item1 == target),
                    "The live window fades in smoothly at a fixed size and position");
                File.WriteAllLines(Path.Combine(directory, "flyout-reveal-frames.csv"), trace);
                using (Bitmap bitmap = new Bitmap(popup.Panel.Width, popup.Panel.Height))
                { popup.Panel.DrawToBitmap(bitmap, popup.Panel.ClientRectangle); bitmap.Save(Path.Combine(directory, "flyout-reveal-settled.png"), ImageFormat.Png); }

                popup.Hide(); popup.ShowAt(anchor, work); await Task.Delay(35); popup.ViewWindow.Close();
                check(!popup.Visible && !popup.RevealAnimation.Running && !popup.ViewWindow.IsDisposed, "System close cancels the opening animation and keeps the reusable flyout alive");
                popup.ShowAt(anchor, work); await Task.Delay(35); popup.Hide();
                await Task.Delay(FlyoutReveal.Duration + 100);
                check(!popup.Visible && !popup.RevealAnimation.Running, "Closing during appearance cancels queued frames and never resurrects the popup");
                popup.ShowAt(anchor, work); await Settle(popup);
                popup.Toggle(anchor);
                check(!popup.Visible && !popup.RevealAnimation.Running, "A second widget click closes immediately");
                popup.ShowAt(anchor, work); await Task.Delay(35); popup.OpenPreferences();
                check(popup.Visible && popup.PreferencesVisible && !popup.RevealAnimation.Running && popup.RevealAnimation.Alpha == 255
                    && popup.PreferencesPage.FindForm().ClientSize == popup.PreferencesPage.NaturalSize && !popup.ViewWindow.Enabled && popup.Handle == handle,
                    "Opening the settings dialog settles flyout motion and disables its owner");
                popup.Hide(); popup.OpenPreferences();
                check(popup.PreferencesVisible && popup.PreferencesPage.FindForm().Visible && !popup.ViewWindow.Enabled,
                    "Opening preferences prepares the correct page and size before the first visible frame");
                await Settle(popup);
                popup.Hide(); popup.ShowCalendarSettings();
                check(popup.Panel.SettingsVisible && !popup.PreferencesVisible && popup.RevealAnimation.Running,
                    "Connection settings open directly without flashing the calendar first");
                await Settle(popup);
                popup.Hide(); popup.ShowCalendar();
                popup.RevealAnimation.MotionAllowed = delegate { return false; };
                popup.ShowAt(anchor, work);
                check(popup.Visible && !popup.RevealAnimation.Running && popup.RevealAnimation.Alpha == 255 && popup.Bounds == target,
                    "Reduced-motion mode shows the finished window immediately without translation or a lingering transparent state");
            }
        }

        private static async Task Settle(CalendarPopup popup)
        {
            Stopwatch timeout = Stopwatch.StartNew();
            while (popup.RevealAnimation.Running && timeout.ElapsedMilliseconds < 3000) await Task.Delay(20);
            if (popup.RevealAnimation.Running) throw new InvalidOperationException("Flyout animation did not settle.");
        }
        [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr handle, out uint key, out byte alpha, out uint flags);
    }
}
