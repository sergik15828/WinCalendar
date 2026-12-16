using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WinCalendar
{
    internal enum CalendarConnection { Disconnected, Connected, Busy, NeedsLogin }

    internal sealed class CalendarViewData
    {
        internal List<CalendarEvent> Events = new List<CalendarEvent>();
        internal string Message;
        internal bool Loading, HasSnapshot, LoadError;
        internal DateTime? UpdatedUtc;
        internal DateTime? ConfirmedFromUtc, ConfirmedUntilUtc;
        internal List<string> UnverifiedCalendars;
        internal CalendarConnection Connection;
    }

    // All publications occur on the caller's WinForms synchronization context.
    // Only the newest range may update the view, even if a cancelled request
    // completes after a month switch or account disconnection.
    internal sealed class CalendarSync : IDisposable
    {
        private readonly ICalendarSource source;
        private readonly CalendarCache cache;
        private readonly Dictionary<string, CalendarSnapshot> memory = new Dictionary<string, CalendarSnapshot>();
        private CancellationTokenSource pending;
        private int generation;
        private bool disposed;
        private sealed class Failure { internal DateTime RetryAfter; internal string Message; }
        private readonly Dictionary<string, Failure> failures = new Dictionary<string, Failure>();
        internal Func<IEnumerable<string>> DisabledCalendars;
        internal bool RollingRange;
        internal event Action<CalendarViewData> Changed;
        internal CalendarViewData Current { get; private set; }

        internal CalendarSync(ICalendarSource source, CalendarCache cache) { this.source = source; this.cache = cache; Current = new CalendarViewData(); }

        internal async Task ShowAsync(DateTime first, DateTime end, TimeZoneInfo zone, bool force)
        {
            if (disposed) return;
            Cancel(); int request = generation;
            if (!source.Connected)
            {
                if (Current.Connection == CalendarConnection.NeedsLogin) { Publish(Current); return; }
                Publish(new CalendarViewData { Connection = CalendarConnection.Disconnected, Message = UiText.Get("Подключите Google, чтобы видеть встречи.") }); return;
            }
            string identity = source.CacheIdentity;
            string rangeIdentity = identity + ":range:" + end.ToString("yyyyMMdd");
            string key = rangeIdentity + first.ToString("o") + zone.Id;
            CalendarSnapshot snapshot;
            if (!memory.TryGetValue(key, out snapshot)) snapshot = cache.Read(rangeIdentity, first, zone);
            var load = new CalendarLoad();
            if (DisabledCalendars != null) load.Disabled.UnionWith(DisabledCalendars());
            bool exact = snapshot != null;
            if (!exact && RollingRange)
            {
                for (int days = 1; days < (end - first).Days - 1 && snapshot == null; days++)
                    snapshot = cache.Read(identity + ":range:" + end.AddDays(-days).ToString("yyyyMMdd"), first.AddDays(-days), zone);
            }
            Failure failure;
            failures.TryGetValue(key, out failure);
            bool missing = snapshot != null && snapshot.SkippedCalendars != null && snapshot.SkippedCalendars.Except(load.Disabled).Any();
            bool partial = snapshot != null && snapshot.FailedCalendars != null && snapshot.FailedCalendars.Except(load.Disabled).Any();
            bool fresh = exact && !missing && DateTime.UtcNow - snapshot.UpdatedUtc < TimeSpan.FromMinutes(2);
            bool canLoad = force || (failure != null ? DateTime.UtcNow >= failure.RetryAfter : !fresh);
            var cached = FromSnapshot(snapshot, canLoad, failure != null ? failure.Message : partial || missing ? PartialMessage() : null);
            cached.LoadError = failure != null || partial || missing || !exact && snapshot != null;
            Publish(cached);
            if (!canLoad || disposed || request != generation) return;
            CancellationTokenSource cancellation = new CancellationTokenSource(); pending = cancellation;
            try
            {
                List<CalendarEvent> events = await source.LoadAsync(first, end, zone, cancellation.Token, load);
                if (disposed || request != generation || identity != source.CacheIdentity) return;
                if (snapshot != null && load.Failed.Count > 0)
                    events.AddRange(snapshot.Events.Where(e => load.Failed.Contains(e.CalendarId)));
                snapshot = new CalendarSnapshot { UpdatedUtc = DateTime.UtcNow, Events = events,
                    FailedCalendars = load.Failed, SkippedCalendars = load.Disabled.ToList() };
                memory[key] = snapshot;
                bool saved = cache.Write(rangeIdentity, first, zone, snapshot);
                failures.Remove(key);
                var data = FromSnapshot(snapshot, false, load.Failed.Count > 0 ? PartialMessage() : saved ? null : UiText.Get("Встречи обновлены; локальный кеш недоступен."));
                data.LoadError = load.Failed.Count > 0;
                data.ConfirmedFromUtc = CalendarEvent.Boundary(first, zone).UtcDateTime;
                data.ConfirmedUntilUtc = CalendarEvent.Boundary(end, zone).UtcDateTime;
                data.UnverifiedCalendars = load.Failed.Concat(load.Disabled).ToList();
                Publish(data);
            }
            catch (OperationCanceledException)
            {
                if (!disposed && request == generation && !cancellation.IsCancellationRequested)
                {
                    CalendarViewData timedOut = FromSnapshot(snapshot, false, UiText.Get("Превышено время ожидания. Повторите обновление."));
                    RememberFailure(key, timedOut); Publish(timedOut);
                }
            }
            catch (Exception error)
            {
                if (disposed || request != generation) return;
                GoogleFailure google = error as GoogleFailure;
                string message = google != null ? google.Message : error is HttpRequestException ? UiText.Get("Нет связи с Google. Проверьте интернет.") : UiText.Get("Не удалось загрузить встречи. Повторите обновление.");
                CalendarViewData data = FromSnapshot(snapshot, false, message);
                RememberFailure(key, data);
                if (google != null && google.NeedsLogin) data.Connection = CalendarConnection.NeedsLogin;
                Publish(data);
            }
            finally { if (pending == cancellation) pending = null; cancellation.Dispose(); }
        }

        private static string PartialMessage()
        { return UiText.Get("Часть календарей не обновилась. Список встреч может быть неполным."); }

        private void RememberFailure(string key, CalendarViewData data)
        {
            data.LoadError = true;
            failures[key] = new Failure { Message = data.Message, RetryAfter = DateTime.UtcNow.AddMinutes(2) };
        }

        private static CalendarViewData FromSnapshot(CalendarSnapshot snapshot, bool loading, string message)
        {
            return new CalendarViewData { Connection = CalendarConnection.Connected, Events = snapshot == null ? new List<CalendarEvent>() : snapshot.Events,
                HasSnapshot = snapshot != null, UpdatedUtc = snapshot == null ? (DateTime?)null : snapshot.UpdatedUtc, Loading = loading,
                Message = message ?? (loading ? UiText.Get("Обновление встреч…") : snapshot == null ? UiText.Get("Обновление будет повторено позже.") : UiText.Get("Календари Google")) };
        }

        internal void ReportSignInFailure(string message)
        {
            Cancel();
            Current.Connection = CalendarConnection.NeedsLogin;
            Current.Loading = false; Current.LoadError = true; Current.Message = message;
            Publish(Current);
        }

        internal void Cancel()
        {
            generation++;
            if (pending != null) { pending.Cancel(); pending = null; }
        }

        internal void Clear()
        {
            Cancel(); memory.Clear(); failures.Clear();
            try { cache.Clear(); } catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
            Publish(new CalendarViewData { Connection = CalendarConnection.Disconnected, Message = UiText.Get("Google отключён. Локальные встречи удалены.") });
        }

        private void Publish(CalendarViewData data) { Current = data; if (Changed != null) Changed(data); }
        public void Dispose() { disposed = true; Cancel(); }
    }
}
