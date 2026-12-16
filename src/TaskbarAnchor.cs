using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace WinCalendar
{
    internal static class TaskbarAnchor
    {
        private static readonly object Gate = new object();
        private static Rectangle cached;
        private static Task<Rectangle> pending;
        private static DateTime checkedAt;
        internal static Rectangle Prototype;
        internal static Rectangle PrototypeHitArea;
        internal static Rectangle HoverArea { get { return PrototypeHitArea.IsEmpty ? Current : PrototypeHitArea; } }
        internal static bool ReminderActive, ReminderMotion;
        internal static int ReminderStrength = 1;
        internal static Rectangle Current { get { lock (Gate) return Prototype.IsEmpty ? cached : Prototype; } }

        internal static Task<Rectangle> RefreshAsync()
        {
            lock (Gate)
            {
                if (pending != null && !pending.IsCompleted) return pending;
                if (DateTime.UtcNow - checkedAt < TimeSpan.FromSeconds(2)) return Task.FromResult(cached);
                checkedAt = DateTime.UtcNow;
                pending = Task.Run(delegate
                {
                    Rectangle found = Find();
                    lock (Gate) cached = found;
                    return found;
                });
                return pending;
            }
        }

        private static Rectangle Find()
        {
            IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
                if (taskbar == IntPtr.Zero) return Rectangle.Empty;
                AutomationElement root = AutomationElement.FromHandle(taskbar);
                AutomationElementCollection buttons = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement button in buttons)
                {
                    string name = button.Current.Name;
                    if (!IsOwnButtonName(name)) continue;
                    if (button.Current.IsOffscreen) continue;
                    System.Windows.Rect bounds = button.Current.BoundingRectangle;
                    if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) continue;
                    return Rectangle.FromLTRB((int)bounds.Left, (int)bounds.Top, (int)bounds.Right, (int)bounds.Bottom);
                }
            }
            catch (Exception) { return Rectangle.Empty; }
            finally { SetThreadDpiAwarenessContext(previous); }
            return Rectangle.Empty;
        }

        // Windows adds localized text such as "pinned" around the app name.
        // Accept only our date title or a shell button label, never an arbitrary document title.
        internal static bool IsOwnButtonName(string name)
        {
            if (String.IsNullOrWhiteSpace(name)) return false;
            const string product = @"(?:WinCalendar|WinDate)";
            const string date = @"\p{L}+,?\s+\d{1,2}\s+\p{L}+(?:\s+\d{4})?\s+—\s+";
            const string shell = @"(?:приложение\s+)?";
            const string status = @"(?:[\s,.:–—-]+(?:pinned(?: to taskbar)?|закреплен[оа]?|закреплён[оа]?|running|\d+\s+(?:running windows?|окн[ао]?))\.?)*";
            return Regex.IsMatch(name.Trim(), "^(?:" + date + "|" + shell + ")" + product + status + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }
}
