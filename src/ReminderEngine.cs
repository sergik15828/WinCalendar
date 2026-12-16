using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace WinCalendar
{
    internal sealed class ReminderState
    {
        public DateTime LastCheckUtc { get; set; }
        public Dictionary<string, DateTime> Seen { get; set; }
        public Dictionary<string, DateTime> Pending { get; set; }
        public Dictionary<string, DateTime> Acknowledged { get; set; }
        public Dictionary<string, DateTime> Snoozed { get; set; }
        public DateTime? SnoozeAtUtc { get; set; }
        public DateTime AcknowledgedAtUtc { get; set; }
        public int TimingMode { get; set; }
    }

    internal sealed class ReminderEngine
    {
        private readonly Func<DateTimeOffset> clock;
        private readonly string path;
        private ReminderState state;
        private DateTime savedAt;
        private DateTime timingChangedUtc;
        internal bool Active { get { return state.Pending.Count > 0; } }
        internal bool CanSnooze { get { return Active || (state.Acknowledged.Count > 0 && clock().UtcDateTime - state.AcknowledgedAtUtc < TimeSpan.FromMinutes(15)); } }
        internal DateTime LastCheckUtc { get { return state.LastCheckUtc; } }

        internal ReminderEngine(string directory, string identity, Func<DateTimeOffset> now, int timingMode = 0)
        {
            clock = now;
            using (SHA256 hash = SHA256.Create())
                path = Path.Combine(directory, BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "") + ".bin");
            try
            {
                if (File.Exists(path)) state = new JavaScriptSerializer().Deserialize<ReminderState>(Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser)));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            if (state == null || state.Seen == null || state.Pending == null)
                state = new ReminderState { LastCheckUtc = now().UtcDateTime, Seen = new Dictionary<string, DateTime>(), Pending = new Dictionary<string, DateTime>() };
            if (state.Acknowledged == null) state.Acknowledged = new Dictionary<string, DateTime>();
            if (state.Snoozed == null) state.Snoozed = new Dictionary<string, DateTime>();
            SetTiming(timingMode);
        }
        internal void SetTiming(int mode)
        {
            mode = Math.Max(0, Math.Min(3, mode));
            if (state.TimingMode == mode) return;
            state.TimingMode = mode; timingChangedUtc = state.LastCheckUtc = clock().UtcDateTime; Save();
        }
        internal static IEnumerable<int> MinutesFor(CalendarEvent item, int mode)
        { return mode == 0 || item.AllDay ? (IEnumerable<int>)(item.PopupReminderMinutes ?? new List<int>()) : new[] { mode == 1 ? 5 : mode == 2 ? 2 : 1 }; }

        internal void CheckOfflineRepeats()
        {
            if (PromoteRepeats(clock().UtcDateTime)) Save();
        }

        private bool PromoteRepeats(DateTime now)
        {
            bool changed = false;
            if (state.SnoozeAtUtc.HasValue && state.SnoozeAtUtc.Value <= now)
            {
                foreach (var entry in state.Snoozed) state.Pending[entry.Key] = entry.Value;
                state.Snoozed.Clear(); state.SnoozeAtUtc = null; changed = true;
            }
            if (!state.SnoozeAtUtc.HasValue)
                foreach (var entry in state.Snoozed.Where(pair => pair.Value <= now).ToArray())
                {
                    if (StartTicks(entry.Key) > now.Ticks) state.Pending[entry.Key] = entry.Value;
                    state.Snoozed.Remove(entry.Key);
                    changed = true;
                }
            return changed;
        }

        internal void Evaluate(IEnumerable<CalendarEvent> events, DateTime? includeSince = null)
        {
            DateTime now = clock().UtcDateTime;
            DateTime after = state.LastCheckUtc > now ? now : state.LastCheckUtc < now.AddDays(-1) ? now.AddDays(-1) : state.LastCheckUtc;
            if (includeSince.HasValue && includeSince.Value < after) after = includeSince.Value < now.AddDays(-1) ? now.AddDays(-1) : includeSince.Value;
            if (timingChangedUtc > after) after = timingChangedUtc > now ? now : timingChangedUtc;
            bool changed = PromoteRepeats(now);
            foreach (CalendarEvent item in events)
            {
                if (item.ReminderEnd.UtcDateTime <= now) continue;
                DateTime start = item.ReminderStart.UtcDateTime;
                foreach (int minutes in MinutesFor(item, state.TimingMode))
                {
                    DateTime due = start.AddMinutes(-minutes);
                    if (due > now || due <= after) continue;
                    string key = (item.CalendarId ?? "") + "\u001f" + item.Id + "\u001f" + start.Ticks + "\u001f" + minutes;
                    if (state.Seen.ContainsKey(key)) continue;
                    state.Seen[key] = due; state.Pending[key] = due; changed = true;
                }
            }
            state.LastCheckUtc = now;
            foreach (string key in state.Seen.Where(p => p.Value < now.AddDays(-60) && !state.Pending.ContainsKey(p.Key)).Select(p => p.Key).ToArray()) state.Seen.Remove(key);
            if (changed || now - savedAt >= TimeSpan.FromMinutes(1)) Save();
        }

        internal void Acknowledge()
        {
            if (state.Pending.Count > 0)
            {
                state.Acknowledged = new Dictionary<string, DateTime>(state.Pending);
                state.AcknowledgedAtUtc = clock().UtcDateTime;
                state.Pending.Clear(); Save();
            }
        }

        private static long StartTicks(string key)
        {
            string[] parts = key.Split('\u001f');
            long ticks;
            return parts.Length >= 4 && long.TryParse(parts[parts.Length - 2], out ticks) ? ticks : 0;
        }

        private string TargetReminder()
        {
            if (!CanSnooze) return null;
            return (Active ? state.Pending : state.Acknowledged).Keys
                .Where(key => StartTicks(key) > clock().UtcDateTime.Ticks)
                .OrderBy(StartTicks).ThenBy(key => key, StringComparer.Ordinal).FirstOrDefault();
        }

        internal string RepeatTarget
        {
            get
            {
                string key = TargetReminder();
                return key == null ? null : key.Substring(0, key.LastIndexOf('\u001f'));
            }
        }

        internal bool CanRepeatBefore(int minutes)
        {
            string target = TargetReminder();
            return target != null && StartTicks(target) > clock().AddMinutes(minutes).UtcDateTime.Ticks;
        }

        internal bool RepeatBefore(int minutes)
        {
            if ((minutes != 1 && minutes != 2 && minutes != 5) || !CanRepeatBefore(minutes)) return false;
            string target = TargetReminder();
            string prefix = target.Substring(0, target.LastIndexOf('\u001f') + 1);
            if (state.SnoozeAtUtc.HasValue)
            {
                foreach (string key in state.Snoozed.Keys.ToArray()) state.Snoozed[key] = state.SnoozeAtUtc.Value;
                state.SnoozeAtUtc = null;
            }
            foreach (var entries in new[] { state.Pending, state.Acknowledged, state.Snoozed })
                foreach (string key in entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                    entries.Remove(key);
            state.Snoozed[target] = new DateTime(StartTicks(target), DateTimeKind.Utc).AddMinutes(-minutes);
            Save();
            return true;
        }

        internal void Reconcile(CalendarViewData data)
        {
            if (!data.ConfirmedFromUtc.HasValue || !data.ConfirmedUntilUtc.HasValue) return;
            var live = new HashSet<string>(data.Events.Where(e => !e.Declined).Select(e => e.DismissalKey));
            var unverified = new HashSet<string>(data.UnverifiedCalendars ?? new List<string>());
            var removed = new HashSet<string>();
            foreach (var entries in new[] { state.Pending, state.Acknowledged, state.Snoozed })
                foreach (string key in entries.Keys)
                {
                    long start = StartTicks(key);
                    if (start < data.ConfirmedFromUtc.Value.Ticks || start >= data.ConfirmedUntilUtc.Value.Ticks
                        || unverified.Contains(key.Split('\u001f')[0])) continue;
                    string instance = key.Substring(0, key.LastIndexOf('\u001f'));
                    if (!live.Contains(instance)) removed.Add(instance);
                }
            if (removed.Count > 0) RemoveDismissed(removed);
        }

        internal void RemoveDisabled(IEnumerable<string> calendars)
        {
            HashSet<string> disabled = new HashSet<string>(calendars);
            bool changed = false;
            foreach (var collection in new[] { state.Pending, state.Acknowledged, state.Snoozed })
                foreach (string key in collection.Keys.Where(k => disabled.Contains(k.Split('\u001f')[0])).ToArray())
                { collection.Remove(key); changed = true; }
            if (state.Snoozed.Count == 0) state.SnoozeAtUtc = null;
            if (changed) Save();
        }

        internal void RemoveDismissed(IEnumerable<string> meetings)
        {
            HashSet<string> hidden = new HashSet<string>(meetings);
            bool changed = false;
            foreach (var collection in new[] { state.Pending, state.Acknowledged, state.Snoozed })
                foreach (string key in collection.Keys.Where(k => k.LastIndexOf('\u001f') > 0 && hidden.Contains(k.Substring(0, k.LastIndexOf('\u001f')))).ToArray())
                { collection.Remove(key); changed = true; }
            if (state.Snoozed.Count == 0) state.SnoozeAtUtc = null;
            if (changed) Save();
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(state)), encrypted;
                try { encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
                finally { Array.Clear(bytes, 0, bytes.Length); }
                string temporary = path + ".tmp"; File.WriteAllBytes(temporary, encrypted);
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
                savedAt = clock().UtcDateTime;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
        }
    }
}
