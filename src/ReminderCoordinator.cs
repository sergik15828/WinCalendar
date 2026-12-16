using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Windows.Forms;

namespace WinCalendar
{
    internal sealed class ReminderCoordinator : IDisposable
    {
        private readonly GoogleCalendarClient source;
        private readonly CalendarSync sync;
        private readonly CalendarCache cache;
        private readonly System.Windows.Forms.Timer tick, refresh, previewTimer;
        private readonly ReminderOverlay overlay;
        private readonly string stateDirectory;
        private readonly CancellationToken lifetime;
        private AppPreferences preferences;
        private readonly Func<bool> popupVisible;
        private readonly TaskbarMeetingTip nextTip;
        internal event Action UpcomingChanged;
        internal List<CalendarEvent> Events { get { return events; } }
        internal bool CanSnooze { get { return !suspended && source.Connected && engine != null && engine.CanSnooze; } }
        private ReminderEngine engine;
        private List<CalendarEvent> events = new List<CalendarEvent>();
        private string identity;
        private DateTime? lastSnapshotBoundary;
        private bool disposed, suspended, preview, hasSnapshot, loading, reloadAfterCurrent, anchorLoading;

        internal ReminderCoordinator(GoogleCalendarClient source, CancellationToken cancellation, AppPreferences options = null, Func<bool> isPopupVisible = null)
        {
            this.source = source; lifetime = cancellation;
            preferences = options ?? new AppPreferences(); popupVisible = isPopupVisible ?? delegate { return false; };
            nextTip = new TaskbarMeetingTip();
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinCalendar");
            stateDirectory = Path.Combine(root, "ReminderState");
            cache = new CalendarCache(Path.Combine(root, "ReminderCache"));
            sync = new CalendarSync(source, cache) { RollingRange = true, DisabledCalendars = delegate { return preferences.DisabledCalendars; } };
            sync.Changed += delegate(CalendarViewData data)
            {
                if (!data.HasSnapshot || suspended || disposed) return;
                events = data.Events; hasSnapshot = true;
                if (engine != null && source.Connected)
                {
                    engine.Reconcile(data);
                    DateTime after = lastSnapshotBoundary ?? engine.LastCheckUtc;
                    engine.Evaluate(events.Where(preferences.Includes), after);
                    lastSnapshotBoundary = data.UpdatedUtc.HasValue && data.UpdatedUtc.Value > after ? data.UpdatedUtc : after;
                }
                Evaluate();
            };
            overlay = new ReminderOverlay { Preferences = preferences };
            previewTimer = new System.Windows.Forms.Timer { Interval = 3500 };
            previewTimer.Tick += delegate { EndDraftPreview(); };
            tick = new System.Windows.Forms.Timer { Interval = 1000 };
            refresh = new System.Windows.Forms.Timer { Interval = 120000 };
            tick.Tick += delegate { Evaluate(); };
            refresh.Tick += async delegate { if (!suspended) await RefreshAsync(true); };
        }

        internal async void Start()
        {
            tick.Start(); refresh.Start();
            WarmAnchor();
            if (!disposed) await RefreshAsync(false);
        }

        private async void WarmAnchor()
        {
            if (anchorLoading || disposed) return;
            anchorLoading = true;
            try { await TaskbarAnchor.RefreshAsync(); }
            finally { anchorLoading = false; }
        }

        internal async Task RefreshAsync(bool force)
        {
            if (disposed || lifetime.IsCancellationRequested) return;
            if (loading) { if (force) reloadAfterCurrent = true; return; }
            if (!force && suspended) return;
            if (!source.Connected) { overlay.SetActive(preview); return; }
            suspended = false;
            EnsureAccount();
            loading = true;
            try
            {
                DateTime first = DateTime.Today.AddDays(-1);
                await sync.ShowAsync(first, DateTime.Today.AddDays(35), TimeZoneInfo.Local, force);
            }
            finally { loading = false; }
            if (reloadAfterCurrent && !disposed)
            { reloadAfterCurrent = false; await RefreshAsync(true); }
        }

        private void EnsureAccount()
        {
            string account = source.CacheIdentity;
            if (account == identity && engine != null) return;
            identity = account; events.Clear(); hasSnapshot = false; lastSnapshotBoundary = null;
            engine = new ReminderEngine(stateDirectory, account, delegate { return DateTimeOffset.Now; }, preferences.ReminderTiming);
            engine.RemoveDisabled(preferences.DisabledCalendars);
            engine.RemoveDismissed(preferences.DismissedMeetings);
        }

        private void Evaluate()
        {
            if (disposed) return;
            if (preferences.ShowNextTooltip || overlay.Active) WarmAnchor();
            if (!suspended && source.Connected && engine != null)
            {
                if (hasSnapshot) engine.Evaluate(events.Where(preferences.Includes));
                else engine.CheckOfflineRepeats();
            }
            overlay.SetActive(preview || (!suspended && source.Connected && engine != null && engine.Active));
            CalendarEvent next = MeetingTools.Next(events.Where(preferences.Includes), DateTimeOffset.Now);
            nextTip.UpdateTip(preferences.ShowNextTooltip && next != null && !suspended && source.Connected
                ? MeetingTools.NextLabel(next, DateTimeOffset.Now, preferences.PrivateMode)
                : DateTime.Now.ToString("dddd, d MMMM yyyy", DateText.Culture), !popupVisible());
            if (UpcomingChanged != null) UpcomingChanged();
        }

        internal void SetPreferences(AppPreferences value)
        {
            preferences = value; overlay.Preferences = value; TaskbarAnchor.ReminderStrength = value.PulseStrength; nextTip.Hide();
            if (engine != null) engine.SetTiming(value.ReminderTiming);
            if (engine != null) engine.RemoveDisabled(value.DisabledCalendars);
            if (engine != null) engine.RemoveDismissed(value.DismissedMeetings);
            Evaluate();
        }
        internal bool CanRepeatBefore(int minutes) { return CanSnooze && engine.CanRepeatBefore(minutes); }

        internal CalendarEvent RepeatTarget
        {
            get
            {
                if (!CanRepeatBefore(1)) return null;
                string key = engine.RepeatTarget;
                return events.FirstOrDefault(e => e.DismissalKey == key && preferences.Includes(e));
            }
        }

        internal bool RepeatBefore(CalendarEvent item, int minutes)
        {
            if (!CanSnooze || item == null || engine.RepeatTarget != item.DismissalKey || !engine.RepeatBefore(minutes)) return false;
            preview = false; Evaluate(); return true;
        }

        internal void Acknowledge()
        {
            preview = false;
            if (engine == null && source.Connected && !suspended) EnsureAccount();
            if (engine != null) engine.Acknowledge(); overlay.SetActive(false); nextTip.UpdateTip(null, false);
            if (UpcomingChanged != null) UpcomingChanged();
        }
        internal void PreviewDraft(AppPreferences draft)
        {
            if (disposed) return;
            previewTimer.Stop(); overlay.Preferences = draft;
            TaskbarAnchor.ReminderStrength = draft.PulseStrength;
            preview = true; overlay.SetActive(true); previewTimer.Start();
        }

        internal void EndDraftPreview()
        {
            if (!previewTimer.Enabled) return;
            previewTimer.Stop(); preview = false;
            overlay.Preferences = preferences; TaskbarAnchor.ReminderStrength = preferences.PulseStrength;
            Evaluate();
        }

        internal void Preview() { preview = true; overlay.SetActive(true); }
        internal void Pause() { suspended = true; reloadAfterCurrent = false; sync.Cancel(); overlay.SetActive(false); }

        internal void ResetAccount()
        {
            suspended = true; preview = false; reloadAfterCurrent = false; sync.Clear(); events.Clear(); hasSnapshot = false; engine = null; identity = null; lastSnapshotBoundary = null;
            overlay.SetActive(false); nextTip.Hide();
            if (UpcomingChanged != null) UpcomingChanged();
            try
            {
                cache.Clear();
                if (Directory.Exists(stateDirectory)) foreach (string file in Directory.GetFiles(stateDirectory, "*.bin*")) File.Delete(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true; tick.Dispose(); refresh.Dispose(); previewTimer.Dispose(); sync.Dispose(); overlay.Dispose(); nextTip.Dispose();
        }
    }
}
