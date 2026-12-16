using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WinCalendar
{
    internal static class ReleaseSelfTest
    {
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr parameter, IntPtr position);

        internal static void Run(string directory, Action<bool, string> check)
        {
            string root = Path.Combine(directory, "regression-" + Guid.NewGuid().ToString("N"));
            string language = UiText.Language;
            try
            {
                UiText.Language = "ru";
                TestRepeats(root, check);
                TestPreferences(check);
                TestShortcuts(check);
                TestCapture(check);
            }
            finally { UiText.Language = language; if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        private static CalendarEvent Event(string id, DateTimeOffset start)
        {
            return new CalendarEvent { CalendarId = "primary", Id = id, Title = id, Start = start.ToString("o"),
                End = start.AddHours(1).ToString("o"), PopupReminderMinutes = new List<int> { 10 } };
        }

        private static void TestRepeats(string root, Action<bool, string> check)
        {
            DateTimeOffset start = DateTimeOffset.Now.AddMinutes(10);
            var target = Event("A", start);
            var other = Event("B", start);
            var current = Event("Already in progress", start.AddMinutes(-20));
            foreach (int minutes in new[] { 5, 2, 1 })
            {
                string identity = "repeat-" + minutes;
                DateTimeOffset now = start.AddMinutes(-11);
                var engine = new ReminderEngine(root, identity, () => now);
                now = start.AddMinutes(-10);
                engine.Acknowledge();
                engine.Evaluate(new[] { other, target });
                check(engine.Active && engine.RepeatTarget == target.DismissalKey, "Opening at the deadline cannot swallow a reminder, case " + minutes);
                engine.Acknowledge();
                using (var popup = new CalendarPopup(() => now.LocalDateTime, delegate { }))
                {
                    popup.ShowAt(new Point(400, 500), Screen.PrimaryScreen.WorkingArea);
                    var panel = popup.Panel;
                    panel.CanRepeatBefore = engine.CanRepeatBefore;
                    panel.ReminderTimingRequested = (item, before) => item.DismissalKey == engine.RepeatTarget && engine.RepeatBefore(before);
                    panel.SetUpcoming(new[] { current, other, target }, target);
                    check(panel.Controls.OfType<Label>().Any(l => l.Visible && l.Text == start.ToLocalTime().ToString("HH:mm") + " · A"),
                        "Repeat label identifies the target even with an ongoing meeting, case " + minutes);
                    var button = panel.Controls.OfType<Button>().Single(b => b.Text == minutes + " мин");
                    button.PerformClick();
                    check(engine.RepeatTarget == other.DismissalKey && popup.Preferences.ReminderTiming == 0
                        && panel.Controls.OfType<Label>().Any(l => l.Visible && l.Text == "Напомню в " + start.ToLocalTime().AddMinutes(-minutes).ToString("HH:mm")),
                        "Real button confirms the repeat time and leaves the other meeting and global timing intact, case " + minutes);
                }
                var restored = new ReminderEngine(root, identity, () => now);
                now = start.AddMinutes(-minutes).AddSeconds(-1);
                restored.CheckOfflineRepeats();
                check(!restored.Active, "Repeat is silent a second before the deadline, case " + minutes);
                now = now.AddSeconds(1);
                restored.CheckOfflineRepeats();
                check(restored.Active && restored.RepeatTarget == target.DismissalKey, "Repeat fires after offline restart without an exact snapshot, case " + minutes);
            }
            foreach (string scenario in new[] { "cancel", "move", "decline", "offline", "partial", "outside" })
            {
                DateTimeOffset now = start.AddMinutes(-11);
                var engine = new ReminderEngine(root, scenario, () => now);
                now = start.AddMinutes(-10); engine.Evaluate(new[] { target });
                check(engine.RepeatBefore(2), "Schedule a repeat before reconciliation, case " + scenario);
                var data = new CalendarViewData { ConfirmedFromUtc = start.UtcDateTime.AddDays(-1), ConfirmedUntilUtc = start.UtcDateTime.AddDays(1) };
                if (scenario == "move") data.Events.Add(Event("A", start.AddHours(1)));
                if (scenario == "decline") { var declined = Event("A", start); declined.Declined = true; data.Events.Add(declined); }
                if (scenario == "offline") data.ConfirmedFromUtc = null;
                if (scenario == "outside") data.ConfirmedUntilUtc = start.UtcDateTime;
                if (scenario == "partial") data.UnverifiedCalendars = new List<string> { "primary" };
                engine.Reconcile(data);
                engine = new ReminderEngine(root, scenario, () => now);
                now = start.AddMinutes(-2); engine.CheckOfflineRepeats();
                check(engine.Active == (scenario == "offline" || scenario == "partial" || scenario == "outside"),
                    "Only verified changes to the original instance cancel a persisted repeat, case " + scenario);
            }
        }

        private static void TestPreferences(Action<bool, string> check)
        {
            using (var popup = new CalendarPopup(() => DateTime.Now, delegate { }))
            {
                popup.OpenPreferences();
                Form dialog = popup.PreferencesPage.FindForm();
                IntPtr handle = dialog.Handle;
                SendMessage(handle, 0x10, IntPtr.Zero, IntPtr.Zero);
                check(!dialog.IsDisposed && !popup.PreferencesVisible && !dialog.Visible, "Native WM_CLOSE hides preferences opened from the background");
                popup.OpenPreferences();
                check(dialog.Visible && dialog.Handle == handle, "A background preferences command can reuse the same dialog after native close");
                popup.ShowCalendar();
                popup.ShowAt(new Point(400, 500), Screen.PrimaryScreen.WorkingArea);
                SendMessage(popup.Handle, 0x10, IntPtr.Zero, IntPtr.Zero);
                check(!popup.Visible && !popup.ViewWindow.IsDisposed && !popup.RevealAnimation.Running, "Direct WM_CLOSE preserves the calendar flyout as well");
            }
            var transaction = new PreferenceCommit();
            bool widget = false, startup = true;
            int writes = 0;
            transaction.Apply(false, () => widget, v => writes++);
            transaction.Apply(true, () => widget, v => widget = v);
            try { transaction.Apply(false, () => startup, v => { throw new IOException(); }); }
            catch (IOException) { check(transaction.Rollback() && !widget && startup && writes == 0, "Failed startup write rolls back widget and skips unchanged flags"); }
            var work = new Rectangle(-1280, 0, 1280, 648);
            using (var editor = new PreferencesEditor())
            {
                editor.BeginEdit(new AppPreferences()); editor.SetDpi(144);
                var frame = new Size(16, 48);
                Rectangle fitted = CalendarPopup.FitPreferences(editor.NaturalSize + frame, work);
                editor.Size = fitted.Size - frame;
                check(work.Contains(fitted) && editor.ClientRectangle.Contains(editor.SaveButton.Bounds)
                    && editor.Controls.OfType<Panel>().Single(p => p.AutoScroll).Height < 276 * 144 / 96,
                    "The outer preferences window fits a 648px work area at 150% with a fixed save button");
                editor.Size = new Size(850, 560);
                check(editor.Controls.OfType<Button>().All(b => editor.ClientRectangle.Contains(b.Bounds)), "Tabs wrap inside a narrow high-DPI screen");
            }
        }

        private static void TestShortcuts(Action<bool, string> check)
        {
            var options = new AppPreferences { AreaScreenshot = false, QuickScreenshot = false, ScrollScreenshot = false,
                FullScreenshotKey = (int)(Keys.Control | Keys.Alt | Keys.Shift | Keys.F9) };
            using (var owner = new ScreenshotShortcuts(options))
            using (var second = new ScreenshotShortcuts(options))
            {
                check(second.Warning != null && second.ConflictPage == PreferencesEditor.ScreenshotsPage, "Shortcut collision at startup has a visible warning on the right page");
                options.Volume = 30;
                check(second.Configure(options) == null && second.Warning != null, "An unchanged unavailable shortcut permits unrelated settings changes");
                options.LayoutCorrection = true;
                options.CorrectLayoutKey = options.FullScreenshotKey;
                check(second.Configure(options) != null && second.ConflictPage == PreferencesEditor.LayoutPage, "A newly conflicting layout binding blocks save on its own tab");
            }
        }

        private static void TestCapture(Action<bool, string> check)
        {
            int count = 0;
            using (var bitmap = new Bitmap(100, 100))
            using (var picker = new RegionPicker(bitmap, new Rectangle(100, 100, 100, 100), delegate { count++; }))
            {
                picker.Show();
                var start = new IntPtr((10 << 16) | 10); var end = new IntPtr((50 << 16) | 60);
                SendMessage(picker.Handle, 0x202, IntPtr.Zero, end);
                check(count == 0 && picker.Selection.IsEmpty, "Orphaned button release cannot take a screenshot");
                SendMessage(picker.Handle, 0x201, new IntPtr(1), start); picker.Capture = false;
                SendMessage(picker.Handle, 0x202, IntPtr.Zero, end);
                check(count == 0 && picker.Selection.IsEmpty, "Lost mouse capture cancels an incomplete selection");
                SendMessage(picker.Handle, 0x201, new IntPtr(1), start);
                SendMessage(picker.Handle, 0x202, IntPtr.Zero, end);
                check(count == 1 && picker.Selection == new Rectangle(10, 10, 50, 40), "Normal native down and up still capture the requested rectangle");
            }
        }
    }
}
