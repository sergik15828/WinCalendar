using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WinCalendar
{
    internal static class MeetingDismissSelfTest
    {
        private const string LiveEvent = "{\"id\":\"instance-1\",\"etag\":\"\\\"fixture-version\\\"\",\"organizer\":{\"self\":false},\"attendees\":[{\"email\":\"guest@example.test\",\"self\":true,\"responseStatus\":\"accepted\"},{\"email\":\"other@example.test\",\"responseStatus\":\"accepted\"}],\"start\":{\"dateTime\":\"2026-11-12T10:00:00Z\"},\"end\":{\"dateTime\":\"2026-11-12T11:00:00Z\"}}";

        internal static async Task RunAsync(string directory, Action<bool, string> check)
        {
            CalendarEvent item = CalendarPage.Parse("{\"items\":[" + LiveEvent + "]}").Events.Single();
            item.CalendarId = "guest@example.test"; item.PrimaryCalendar = true;
            item.Title = "Синтетическая встреча команды"; item.CalendarName = "Рабочий календарь";
            item.Url = "https://calendar.google.com/calendar/event?eid=fixture";
            item.MeetUrl = "https://meet.google.com/abc-defg-hij";
            check(item.CanDecline && !item.Declined, "Self attendee can decline only a non-organized invitation in the primary calendar");
            var organizer = CalendarPage.Parse("{\"items\":[" + LiveEvent.Replace("\"self\":false", "\"self\":true") + "]}").Events.Single();
            organizer.PrimaryCalendar = true; organizer.CalendarId = item.CalendarId;
            check(!organizer.CanDecline, "Organizer cannot cancel the event through the hide action");
            var shared = CalendarPage.Parse("{\"items\":[" + LiveEvent + "]}").Events.Single(); shared.CalendarId = "shared";
            check(!shared.CanDecline, "Shared-calendar copies cannot send another calendar owner's RSVP");
            var declined = CalendarPage.Parse("{\"items\":[" + LiveEvent.Replace("\"accepted\"", "\"declined\"") + "]}").Events.Single();
            var options = new AppPreferences();
            check(!options.Includes(declined), "Invitations already declined in Google are excluded from agenda and reminder filtering");
            string responseUrl = Uri.UnescapeDataString(GoogleOAuth.AuthorizationUrl("fixture.apps.googleusercontent.com", "http://127.0.0.1:1/oauth2/callback", "fixture-state", "fixture-verifier", GoogleCalendarClient.ResponseScope + " " + GoogleCalendarClient.CalendarListScope));
            check(responseUrl.Contains(GoogleCalendarClient.ResponseScope) && GoogleCalendarClient.HasRequiredScopes(GoogleCalendarClient.ResponseScope + " " + GoogleCalendarClient.CalendarListScope), "Explicit response authorization accepts an event-write grant while retaining calendar-list read access");

            int patches = 0;
            using (var client = new GoogleCalendarClient(new FixtureCredentials(true), new Handler(async delegate(HttpRequestMessage request)
            {
                if (request.RequestUri.AbsolutePath == "/token") return Response(HttpStatusCode.OK, "{\"access_token\":\"fixture-access\",\"expires_in\":3600}");
                if (request.Method == HttpMethod.Get) return Response(HttpStatusCode.OK, LiveEvent);
                patches++;
                string body = await request.Content.ReadAsStringAsync();
                var payload = Json.Object(body);
                check(request.Method.Method == "PATCH" && request.RequestUri.AbsolutePath.EndsWith("/events/instance-1", StringComparison.Ordinal)
                    && request.RequestUri.Query == "?sendUpdates=all", "Decline patches only the selected instance and requests Google notifications");
                check(CalendarPage.Flag(payload, "attendeesOmitted") && body.Contains("guest@example.test") && body.Contains("declined") && !body.Contains("other@example.test"),
                    "Decline changes only the self RSVP and preserves other guests using attendeesOmitted");
                check(request.Headers.Contains("If-Match"), "RSVP uses the live ETag to reject a concurrent event change");
                return Response(HttpStatusCode.OK, "{}");
            })))
            { await client.DeclineAsync(item, CancellationToken.None); check(patches == 1, "One confirmed decline sends exactly one mutation"); }

            using (var client = new GoogleCalendarClient(new FixtureCredentials(false), new Handler(delegate { throw new InvalidOperationException("Unexpected network access"); })))
            {
                bool blocked = false;
                try { await client.DeclineAsync(item, CancellationToken.None); } catch (GoogleFailure) { blocked = true; }
                check(blocked && !client.CanRespond, "Existing read-only sessions cannot silently acquire write access or send a reply");
            }
            foreach (HttpStatusCode status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.PreconditionFailed })
            using (var client = new GoogleCalendarClient(new FixtureCredentials(true), new Handler(delegate(HttpRequestMessage request)
            {
                return Task.FromResult(request.RequestUri.AbsolutePath == "/token" ? Response(HttpStatusCode.OK, "{\"access_token\":\"fixture-access\",\"expires_in\":3600}")
                    : request.Method == HttpMethod.Get ? Response(HttpStatusCode.OK, LiveEvent) : Response(status, "{}"));
            })))
            {
                bool failed = false;
                try { await client.DeclineAsync(item, CancellationToken.None); } catch (GoogleFailure) { failed = true; }
                check(failed, "Google " + (int)status + " is reported rather than claiming the RSVP succeeded");
            }
            using (var client = new GoogleCalendarClient(new FixtureCredentials(true), new Handler(delegate(HttpRequestMessage request)
            {
                if (request.Method.Method == "PATCH") throw new InvalidOperationException("Must not update changed invitation");
                return Task.FromResult(request.RequestUri.AbsolutePath == "/token" ? Response(HttpStatusCode.OK, "{\"access_token\":\"fixture-access\",\"expires_in\":3600}")
                    : Response(HttpStatusCode.OK, LiveEvent.Replace("guest@example.test", "changed@example.test")));
            })))
            {
                bool failed = false;
                try { await client.DeclineAsync(item, CancellationToken.None); } catch (GoogleFailure) { failed = true; }
                check(failed, "A changed attendee is rejected before any mutation");
            }

            TestReminders(directory, item, check);
            TestInterface(directory, item, check);
        }

        private static void TestReminders(string directory, CalendarEvent item, Action<bool, string> check)
        {
            DateTimeOffset now = item.ReminderStart.AddMinutes(-6);
            item.PopupReminderMinutes = new List<int> { 5, 2 };
            string root = Path.Combine(directory, "dismiss-reminder-" + Guid.NewGuid().ToString("N"));
            var engine = new ReminderEngine(root, "fixture-account", delegate { return now; });
            now = now.AddMinutes(1); engine.Evaluate(new[] { item });
            check(engine.Active && engine.RepeatBefore(2), "Fixture reminder activates and can be snoozed before hiding");
            var preferences = new AppPreferences(); preferences.DismissedMeetings.Add(item.DismissalKey);
            engine.RemoveDismissed(preferences.DismissedMeetings);
            check(!engine.Active && !engine.CanSnooze, "Hiding clears pending, acknowledged and snoozed attention for that instance");
            now = now.AddMinutes(5);
            engine.Evaluate(new[] { item }.Where(preferences.Includes));
            var restored = new ReminderEngine(root, "fixture-account", delegate { return now; });
            restored.RemoveDismissed(preferences.DismissedMeetings); restored.Evaluate(new[] { item }.Where(preferences.Includes));
            check(!engine.Active && !restored.Active, "Hidden meeting does not reactivate at a later reminder, snooze deadline or restart");
            var store = new PreferenceStore(Path.Combine(root, "preferences.bin")); store.Save(preferences);
            var reloaded = store.Load();
            var next = new CalendarEvent { Id = "instance-2", CalendarId = item.CalendarId, Start = item.ReminderStart.AddDays(1).ToString("o"), End = item.ReminderEnd.AddDays(1).ToString("o") };
            check(!reloaded.Includes(item) && reloaded.Includes(next), "Encrypted preferences persist hiding while leaving the next recurring occurrence enabled");
        }

        private static void TestInterface(string directory, CalendarEvent item, Action<bool, string> check)
        {
            DateTime date = item.ReminderStart.LocalDateTime.Date;
            using (var popup = new CalendarPopup(delegate { return date; }, delegate { }))
            {
                popup.ShowAt(new Point(400, 500), Screen.PrimaryScreen.WorkingArea);
                var prior = new CalendarEvent { Id = item.Id, CalendarId = item.CalendarId, Title = item.Title, Start = item.Start, End = item.End,
                    Url = item.Url, MeetUrl = item.MeetUrl, CalendarName = item.CalendarName };
                popup.Panel.SetData(new CalendarViewData { Connection = CalendarConnection.Connected, HasSnapshot = true, Events = new List<CalendarEvent> { prior } });
                popup.Panel.SetData(new CalendarViewData { Connection = CalendarConnection.Connected, HasSnapshot = true, Events = new List<CalendarEvent> { item } });
                IntPtr handle = popup.Handle;
                popup.Panel.EventList.RequestRemove(0);
                check(popup.DismissPage.Visible && popup.Panel.EventList.Items.Count == 1 && popup.Preferences.Includes(item), "Cross opens a confirmation without hiding or changing the meeting");
                check(popup.DismissPage.Meeting.CanDecline && Object.ReferenceEquals(popup.DismissPage.Meeting, item), "Metadata-only refresh replaces the actionable meeting without rebuilding the row");
                check(!popup.DismissPage.Notify.Checked && popup.DismissPage.Login.Visible, "Read-only session offers explicit authorization and defaults to local hiding");
                popup.DismissPage.Cancel.PerformClick();
                check(!popup.DismissPage.Visible && popup.Panel.EventList.Items.Count == 1 && popup.Handle == handle, "Cancel preserves the meeting and reuses the existing tool window");
                popup.Panel.EventList.RequestRemove(0);
                foreach (string language in new[] { "ru", "en" })
                foreach (int dpi in new[] { 96, 120, 144 })
                foreach (bool dark in new[] { false, true })
                {
                    UiText.Language = language; UiText.Apply(popup.DismissPage);
                    popup.DismissPage.SetDpi(dpi, dark); popup.ViewWindow.ClientSize = new Size(688 * dpi / 96, 380 * dpi / 96);
                    popup.DismissPage.Begin(item, popup.Preferences, false);
                    check(popup.DismissPage.Controls.Cast<Control>().All(c => popup.DismissPage.ClientRectangle.Contains(c.Bounds)), "Confirmation controls fit at " + dpi + " DPI in " + language + " " + (dark ? "dark" : "light"));
                    using (var image = new Bitmap(popup.DismissPage.Width, popup.DismissPage.Height))
                    { popup.DismissPage.DrawToBitmap(image, popup.DismissPage.ClientRectangle); image.Save(Path.Combine(directory, "dismiss-" + language + "-" + (dark ? "dark" : "light") + "-" + dpi + ".png"), ImageFormat.Png); }
                }
                UiText.Language = "ru";
                check(popup.DismissPage.Confirm.Enabled && popup.DismissPage.Visible, "Confirmation stays actionable after theme and DPI changes");
                popup.DismissPage.Confirm.PerformClick();
                check(!popup.Preferences.Includes(item), "Confirm persists the hidden instance: " + popup.DismissPage.ErrorText);
                check(popup.Panel.EventList.Items.Count == 0 && popup.Handle == handle, "Confirm hides the meeting from the agenda without creating a taskbar window");
                popup.Panel.SetData(new CalendarViewData { Connection = CalendarConnection.Connected, HasSnapshot = true, Events = new List<CalendarEvent> { item } });
                check(popup.Panel.EventList.Items.Count == 0, "A cached or refreshed snapshot cannot resurrect a hidden meeting");
            }
        }

        private static HttpResponseMessage Response(HttpStatusCode code, string body)
        { return new HttpResponseMessage(code) { Content = new StringContent(body) }; }
        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> respond;
            internal Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> callback) { respond = callback; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) { return respond(request); }
        }
        private sealed class FixtureCredentials : ICredentialStore
        {
            private readonly Dictionary<string, string> data = new Dictionary<string, string>();
            internal FixtureCredentials(bool write)
            {
                data["WinCalendar/Google/DesktopClient"] = "{\"client_id\":\"fixture.apps.googleusercontent.com\"}";
                data["WinCalendar/Google/Session"] = Json.Serialize(new Dictionary<string, string> { { "refresh_token", "fixture-refresh" }, { "cache_id", "fixture-account" },
                    { "scopes", (write ? GoogleCalendarClient.ResponseScope : GoogleCalendarClient.Scope) + " " + GoogleCalendarClient.CalendarListScope } });
            }
            public string Read(string key) { string value; return data.TryGetValue(key, out value) ? value : null; }
            public void Write(string key, string value) { data[key] = value; }
            public void Delete(string key) { data.Remove(key); }
        }
    }
}
