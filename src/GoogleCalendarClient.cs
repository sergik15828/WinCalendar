using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace WinCalendar
{
    internal sealed class GoogleFailure : Exception
    {
        internal readonly bool NeedsLogin;
        internal GoogleFailure(string message, bool needsLogin) : base(message) { NeedsLogin = needsLogin; }
    }

    internal sealed class CalendarLoad
    {
        internal readonly HashSet<string> Disabled = new HashSet<string>();
        internal readonly List<string> Failed = new List<string>();
    }

    internal interface ICalendarSource
    {
        bool Connected { get; }
        string CacheIdentity { get; }
        Task<List<CalendarEvent>> LoadAsync(DateTime first, DateTime end, TimeZoneInfo zone, CancellationToken cancellation, CalendarLoad load = null);
    }

    internal sealed class GoogleCalendarClient : ICalendarSource, IDisposable
    {
        internal const string Scope = "https://www.googleapis.com/auth/calendar.events.readonly";
        internal const string CalendarListScope = "https://www.googleapis.com/auth/calendar.calendarlist.readonly";
        internal const string AuthorizationScopes = Scope + " " + CalendarListScope;
        internal const string ResponseScope = "https://www.googleapis.com/auth/calendar.events";
        private string grantedScopes;
        internal bool CanRespond { get { return HasResponseScope(grantedScopes); } }
        internal static bool HasResponseScope(string scopes)
        { return (scopes ?? "").Split(' ').Any(s => s == ResponseScope || s == "https://www.googleapis.com/auth/calendar"); }
        private const string ClientCredential = "WinCalendar/Google/DesktopClient";
        private const string SessionCredential = "WinCalendar/Google/Session";
        private readonly ICredentialStore credentials;
        private readonly HttpClient http;
        private readonly SemaphoreSlim tokenLock = new SemaphoreSlim(1, 1);
        internal GoogleCalendarEntry[] LastCalendars = new GoogleCalendarEntry[0];
        private string clientId, clientSecret, refreshToken, accessToken, cacheIdentity;
        private DateTime accessExpires;
        private bool needsLogin;
        private string primaryId;
        private readonly object throttleLock = new object();
        private DateTime retryAt;
        private int rateFailures;
        private const string LimitMessage = "Google временно ограничил запросы. Обновление повторится позже.";
        internal bool Configured { get { return !String.IsNullOrEmpty(clientId); } }
        internal bool HasClientSecret { get { return !String.IsNullOrWhiteSpace(clientSecret); } }
        internal string ConfiguredClientId { get { return clientId; } }
        public bool Connected { get { return !String.IsNullOrEmpty(refreshToken) && !needsLogin; } }
        public string CacheIdentity { get { return cacheIdentity == null ? null : cacheIdentity + ":all-calendars-reminders-v2"; } }

        internal GoogleCalendarClient(ICredentialStore store) : this(store, new HttpClientHandler { AllowAutoRedirect = false }) { }
        internal GoogleCalendarClient(ICredentialStore store, HttpMessageHandler handler)
        {
            credentials = store;
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            string config = store.Read(ClientCredential);
            if (config != null)
            {
                Dictionary<string, object> data = Json.Object(config);
                clientId = Json.Text(data, "client_id"); clientSecret = Json.Text(data, "client_secret");
            }
            string session = store.Read(SessionCredential);
            if (session != null)
            {
                Dictionary<string, object> data = Json.Object(session);
                refreshToken = Json.Text(data, "refresh_token"); cacheIdentity = Json.Text(data, "cache_id");
                grantedScopes = Json.Text(data, "scopes"); primaryId = Json.Text(data, "primary_calendar");
            }
        }

        internal async Task ConfigureAsync(string id, string secret, CancellationToken cancellation)
        {
            id = id.Trim();
            if (id.Length > 512 || !id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) || id.Any(c => Char.IsWhiteSpace(c)))
                throw new GoogleFailure(UiText.Get("Нужен Client ID OAuth-клиента типа Desktop app из Google Cloud."), false);
            await tokenLock.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (clientId == id && String.IsNullOrEmpty(secret)) secret = clientSecret;
                if (String.IsNullOrWhiteSpace(secret)) throw new GoogleFailure(UiText.Get("Введите Client secret этого Desktop-клиента Google. Он нужен для завершения входа."), false);
                if (clientId == id && clientSecret == secret) return;
                string previous = credentials.Read(ClientCredential);
                credentials.Write(ClientCredential, Json.Serialize(new Dictionary<string, object> { { "client_id", id }, { "client_secret", secret } }));
                try { credentials.Delete(SessionCredential); }
                catch
                {
                    if (previous == null) credentials.Delete(ClientCredential); else credentials.Write(ClientCredential, previous);
                    throw;
                }
                ClearMemory();
                clientId = id; clientSecret = secret;
            }
            finally { tokenLock.Release(); }
        }

        internal async Task ConnectAsync(CancellationToken cancellation, bool allowResponses = false)
        {
            if (!Configured) throw new GoogleFailure(UiText.Get("Сначала настройте OAuth-клиент Google."), false);
            if (String.IsNullOrWhiteSpace(clientSecret)) throw new GoogleFailure(UiText.Get("Введите Client secret этого Desktop-клиента Google. Он нужен для завершения входа."), false);
            await tokenLock.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                string requestedScopes = allowResponses ? ResponseScope + " " + CalendarListScope : AuthorizationScopes;
                OAuthCode code = await GoogleOAuth.AuthorizeAsync(clientId, cancellation, null, requestedScopes).ConfigureAwait(false);
                Dictionary<string, string> fields = ClientFields();
                fields.Add("grant_type", "authorization_code"); fields.Add("code", code.Code);
                fields.Add("redirect_uri", code.RedirectUri); fields.Add("code_verifier", code.Verifier);
                Dictionary<string, object> token = await TokenAsync(fields, cancellation).ConfigureAwait(false);
                string refresh = Json.Text(token, "refresh_token");
                if (String.IsNullOrEmpty(refresh)) throw new GoogleFailure(UiText.Get("Google не выдал доступ для фоновой работы. Повторите вход и разрешите чтение календаря."), true);
                string candidate = Json.Text(token, "access_token");
                if (String.IsNullOrEmpty(candidate)) throw new GoogleFailure(UiText.Get("Google не вернул доступ. Повторите вход."), true);
                var calendars = await ListCalendarsAsync(cancellation, candidate).ConfigureAwait(false);
                string primary = calendars.Where(c => c.Primary).Select(c => c.Id).FirstOrDefault();
                if (String.IsNullOrEmpty(primary)) throw new GoogleFailure(UiText.Get("Не удалось получить полный список календарей. Повторите обновление."), false);
                string identity = IdentityFor(primary);
                cancellation.ThrowIfCancellationRequested();
                string granted = Json.Text(token, "scope") ?? requestedScopes;
                credentials.Write(SessionCredential, Json.Serialize(new Dictionary<string, object> { { "refresh_token", refresh }, { "cache_id", identity }, { "scopes", granted }, { "primary_calendar", primary } }));
                primaryId = primary; LastCalendars = calendars.ToArray();
                refreshToken = refresh; cacheIdentity = identity; needsLogin = false;
                grantedScopes = granted;
                SetAccess(token);
            }
            finally { tokenLock.Release(); }
        }

        internal async Task<bool> DisconnectAsync(CancellationToken cancellation)
        {
            await tokenLock.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                string token = refreshToken;
                credentials.Delete(SessionCredential); ClearMemory();
                if (String.IsNullOrEmpty(token)) return true;
                try
                {
                    using (HttpResponseMessage response = await http.PostAsync("https://oauth2.googleapis.com/revoke",
                        new FormUrlEncodedContent(new Dictionary<string, string> { { "token", token } }), cancellation).ConfigureAwait(false))
                        return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.BadRequest;
                }
                catch (HttpRequestException) { return false; }
                catch (OperationCanceledException) { return false; }
            }
            finally { tokenLock.Release(); }
        }

        internal string IdentityFor(string primary)
        {
            string previous = primaryId ?? LastCalendars.Where(c => c.Primary).Select(c => c.Id).FirstOrDefault();
            return !String.IsNullOrEmpty(cacheIdentity) && !String.IsNullOrEmpty(primary) && String.Equals(previous, primary, StringComparison.OrdinalIgnoreCase)
                ? cacheIdentity : Guid.NewGuid().ToString("N");
        }

        private void ClearMemory()
        {
            refreshToken = accessToken = cacheIdentity = grantedScopes = primaryId = null;
            LastCalendars = new GoogleCalendarEntry[0]; accessExpires = DateTime.MinValue; needsLogin = false;
        }

        private Dictionary<string, string> ClientFields()
        {
            Dictionary<string, string> fields = new Dictionary<string, string> { { "client_id", clientId } };
            if (!String.IsNullOrEmpty(clientSecret)) fields.Add("client_secret", clientSecret);
            return fields;
        }

        private async Task<Dictionary<string, object>> TokenAsync(Dictionary<string, string> fields, CancellationToken cancellation)
        {
            using (HttpResponseMessage response = await http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(fields), cancellation).ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string code = null;
                    try { code = Json.Text(Json.Object(body), "error"); } catch (ArgumentException) { }
                    if (code == "invalid_grant") { if (fields["grant_type"] == "refresh_token") { needsLogin = true; accessToken = null; } throw new GoogleFailure(UiText.Get("Доступ Google истёк или отозван. Войдите снова."), true); }
                    if (code == "invalid_client" || code == "unauthorized_client") throw new GoogleFailure(UiText.Get("Google не принял OAuth-клиент. Проверьте Client ID и Client secret в настройках."), true);
                    throw new GoogleFailure(UiText.Get("Не удалось получить доступ Google. Повторите вход позже."), true);
                }
                Dictionary<string, object> result = Json.Object(body);
                string granted = Json.Text(result, "scope");
                if (granted != null && !HasRequiredScopes(granted))
                {
                    if (fields["grant_type"] == "refresh_token") needsLogin = true;
                    throw new GoogleFailure(UiText.Get("Нужно разрешение на список календарей. Нажмите «Войти в Google» и подтвердите доступ."), true);
                }
                return result;
            }
        }

        private void SetAccess(Dictionary<string, object> token)
        {
            accessToken = Json.Text(token, "access_token");
            if (String.IsNullOrEmpty(accessToken)) throw new GoogleFailure(UiText.Get("Google не вернул доступ. Повторите вход."), true);
            object seconds;
            int duration = token.TryGetValue("expires_in", out seconds) ? Convert.ToInt32(seconds, CultureInfo.InvariantCulture) : 3600;
            accessExpires = DateTime.UtcNow.AddSeconds(Math.Max(0, duration - 60));
        }

        private async Task<string> AccessAsync(CancellationToken cancellation)
        {
            await tokenLock.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (!Connected) throw new GoogleFailure(UiText.Get("Войдите в Google, чтобы видеть встречи."), true);
                if (!String.IsNullOrEmpty(accessToken) && DateTime.UtcNow < accessExpires) return accessToken;
                Dictionary<string, string> fields = ClientFields();
                fields.Add("grant_type", "refresh_token"); fields.Add("refresh_token", refreshToken);
                Dictionary<string, object> token = await TokenAsync(fields, cancellation).ConfigureAwait(false);
                SetAccess(token);
                if (Json.Text(token, "scope") != null) grantedScopes = Json.Text(token, "scope");
                string rotated = Json.Text(token, "refresh_token");
                if (!String.IsNullOrEmpty(rotated))
                {
                    credentials.Write(SessionCredential, Json.Serialize(new Dictionary<string, object> { { "refresh_token", rotated }, { "cache_id", cacheIdentity }, { "scopes", grantedScopes }, { "primary_calendar", primaryId } }));
                    refreshToken = rotated;
                }
                return accessToken;
            }
            finally { tokenLock.Release(); }
        }

        internal static bool HasRequiredScopes(string granted)
        {
            HashSet<string> scopes = new HashSet<string>(granted.Split(' '));
            bool all = scopes.Contains("https://www.googleapis.com/auth/calendar") || scopes.Contains("https://www.googleapis.com/auth/calendar.readonly");
            return all || ((scopes.Contains(Scope) || scopes.Contains(ResponseScope)) && scopes.Contains(CalendarListScope));
        }

        internal static string EventsUrl(DateTime first, DateTime end, TimeZoneInfo zone, string page, string calendarId = "primary")
        {
            string url = "https://www.googleapis.com/calendar/v3/calendars/" + Uri.EscapeDataString(calendarId) + "/events?singleEvents=true&orderBy=startTime&showDeleted=false&maxResults=250&timeZone=UTC"
                + "&timeMin=" + Uri.EscapeDataString(CalendarEvent.Boundary(first, zone).ToString("o", CultureInfo.InvariantCulture))
                + "&timeMax=" + Uri.EscapeDataString(CalendarEvent.Boundary(end, zone).ToString("o", CultureInfo.InvariantCulture))
                + "&fields=" + Uri.EscapeDataString("nextPageToken,defaultReminders,items(id,status,summary,htmlLink,hangoutLink,location,iCalUID,organizer(self),attendees(email,self,organizer,responseStatus),conferenceData(entryPoints(entryPointType,uri)),start,end,reminders)");
            if (!String.IsNullOrEmpty(page)) url += "&pageToken=" + Uri.EscapeDataString(page);
            return url;
        }

        public async Task<List<CalendarEvent>> LoadAsync(DateTime first, DateTime end, TimeZoneInfo zone, CancellationToken cancellation, CalendarLoad load = null)
        {
            List<CalendarEvent> events = new List<CalendarEvent>();
            List<GoogleCalendarEntry> calendars = await ListCalendarsAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            LastCalendars = calendars.ToArray();
            load = load ?? new CalendarLoad();
            int successes = 0;
            Exception lastFailure = null;
            foreach (GoogleCalendarEntry calendar in calendars.Where(c => !load.Disabled.Contains(c.Id)).OrderByDescending(c => c.Primary))
            {
                List<CalendarEvent> items;
                try { items = await LoadCalendarAsync(calendar, first, end, zone, cancellation).ConfigureAwait(false); }
                catch (Exception error)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var failure = error as GoogleFailure;
                    if (failure != null && failure.NeedsLogin) throw;
                    if (failure == null && !(error is HttpRequestException) && !(error is OperationCanceledException)
                        && !(error is ArgumentException) && !(error is InvalidOperationException) && !(error is FormatException)) throw;
                    load.Failed.Add(calendar.Id); lastFailure = error; continue;
                }
                successes++;
                foreach (CalendarEvent item in items) { item.CalendarId = calendar.Id; item.CalendarName = calendar.Name; item.CalendarTimeZone = calendar.TimeZone; item.CalendarColor = calendar.Color; item.PrimaryCalendar = calendar.Primary; }
                events.AddRange(items);
            }
            if (successes == 0 && lastFailure != null) throw lastFailure;
            lock (throttleLock) { if (lastFailure == null) rateFailures = 0; }
            return events.GroupBy(e => new { e.CalendarId, Key = e.Id ?? e.Start + e.Title }).Select(group => group.First()).ToList();
        }

        internal async Task<List<GoogleCalendarEntry>> ListCalendarsAsync(CancellationToken cancellation, string candidate = null)
        {
            string account = cacheIdentity;
            List<GoogleCalendarEntry> calendars = new List<GoogleCalendarEntry>();
            HashSet<string> pages = new HashSet<string>();
            string page = null;
            do
            {
                string url = "https://www.googleapis.com/calendar/v3/users/me/calendarList?minAccessRole=reader&maxResults=250&showHidden=false&showDeleted=false"
                    + "&fields=" + Uri.EscapeDataString("nextPageToken,items(id,summary,summaryOverride,accessRole,hidden,deleted,primary,timeZone,backgroundColor,defaultReminders)");
                if (!String.IsNullOrEmpty(page)) url += "&pageToken=" + Uri.EscapeDataString(page);
                GoogleCalendarList parsed = GoogleCalendarList.Parse(await ReadJsonAsync(url, true, cancellation, candidate).ConfigureAwait(false));
                calendars.AddRange(parsed.Calendars); page = parsed.NextPage;
                if (!String.IsNullOrEmpty(page) && !pages.Add(page)) throw new GoogleFailure(UiText.Get("Не удалось получить полный список календарей. Повторите обновление."), false);
            } while (!String.IsNullOrEmpty(page));
            if (calendars.Count == 0) throw new GoogleFailure(UiText.Get("Google не вернул доступных календарей. Проверьте аккаунт или войдите снова."), true);
            string primary = calendars.Where(c => c.Primary).Select(c => c.Id).FirstOrDefault();
            if (candidate == null && primary != null && primaryId == null)
            {
                await tokenLock.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    if (cacheIdentity != account) throw new OperationCanceledException();
                    if (primaryId == null && Connected)
                    {
                        credentials.Write(SessionCredential, Json.Serialize(new Dictionary<string, object> {
                            { "refresh_token", refreshToken }, { "cache_id", account }, { "scopes", grantedScopes }, { "primary_calendar", primary } }));
                        primaryId = primary;
                    }
                }
                finally { tokenLock.Release(); }
            }
            return calendars.GroupBy(c => c.Id).Select(group => group.First()).ToList();
        }

        private async Task<List<CalendarEvent>> LoadCalendarAsync(GoogleCalendarEntry calendar, DateTime first, DateTime end, TimeZoneInfo zone, CancellationToken cancellation)
        {
            List<CalendarEvent> events = new List<CalendarEvent>();
            HashSet<string> pages = new HashSet<string>();
            string page = null;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                string url = EventsUrl(first, end, zone, page, calendar.Id);
                CalendarPage parsed = CalendarPage.Parse(await ReadJsonAsync(url, false, cancellation).ConfigureAwait(false), calendar.DefaultReminders);
                events.AddRange(parsed.Events); page = parsed.NextPage;
                if (!String.IsNullOrEmpty(page) && !pages.Add(page)) throw new GoogleFailure(UiText.Get("Google вернул неполный список. Повторите обновление."), false);
            } while (!String.IsNullOrEmpty(page));
            return events.GroupBy(e => e.Id ?? e.Start + e.Title).Select(group => group.First()).ToList();
        }

        internal async Task DeclineAsync(CalendarEvent item, CancellationToken cancellation)
        {
            if (!CanRespond || !item.CanDecline) throw new GoogleFailure(UiText.Get("Ответ Google недоступен. Можно только скрыть встречу."), false);
            string identity = CacheIdentity;
            string url = "https://www.googleapis.com/calendar/v3/calendars/" + Uri.EscapeDataString(item.CalendarId) + "/events/" + Uri.EscapeDataString(item.Id);
            string json = await ReadJsonAsync(url, false, cancellation).ConfigureAwait(false);
            var live = Json.Object(json);
            CalendarEvent current = CalendarPage.Parse("{\"items\":[" + json + "]}").Events.SingleOrDefault();
            if (current == null || current.OrganizerSelf || !String.Equals(current.SelfEmail, item.SelfEmail, StringComparison.OrdinalIgnoreCase)
                || current.ReminderStart != item.ReminderStart || identity != CacheIdentity)
                throw new GoogleFailure(UiText.Get("Встреча изменилась. Обновите список и повторите действие."), false);
            if (current.Declined) return;
            // attendeesOmitted keeps the other guests intact. Patch the expanded
            // instance ID, never its recurring series or another guest's reply.
            string body = Json.Serialize(new { attendeesOmitted = true, attendees = new[] { new { email = current.SelfEmail, responseStatus = "declined" } } });
            for (int attempt = 0; attempt < 2; attempt++)
            {
                string access = await AccessAsync(cancellation).ConfigureAwait(false);
                if (identity != CacheIdentity) throw new OperationCanceledException();
                using (var request = new HttpRequestMessage(new HttpMethod("PATCH"), url + "?sendUpdates=all"))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                    string etag = Json.Text(live, "etag");
                    if (!String.IsNullOrEmpty(etag)) request.Headers.TryAddWithoutValidation("If-Match", etag);
                    request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    using (var response = await http.SendAsync(request, cancellation).ConfigureAwait(false))
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { accessExpires = DateTime.MinValue; continue; }
                        if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.Unauthorized)
                            throw new GoogleFailure(UiText.Get("Google не разрешил отправить ответ. Войдите снова или скройте встречу без ответа."), false);
                        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                            throw new GoogleFailure(UiText.Get("Встреча изменилась. Обновите список и повторите действие."), false);
                        if (!response.IsSuccessStatusCode) throw new GoogleFailure(UiText.Get("Ответ не отправлен. Проверьте интернет или скройте встречу без ответа."), false);
                        return;
                    }
                }
            }
        }

        private async Task<string> ReadJsonAsync(string url, bool calendarList, CancellationToken cancellation, string candidate = null)
        {
            lock (throttleLock) { if (DateTime.UtcNow < retryAt) throw new GoogleFailure(UiText.Get(LimitMessage), false); }
            for (int attempt = 0; attempt < 2; attempt++)
            {
                string access = candidate ?? await AccessAsync(cancellation).ConfigureAwait(false);
                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                    using (HttpResponseMessage response = await http.SendAsync(request, cancellation).ConfigureAwait(false))
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized && candidate == null && attempt == 0) { accessExpires = DateTime.MinValue; continue; }
                        if (response.StatusCode == HttpStatusCode.Unauthorized) { if (candidate == null) needsLogin = true; throw new GoogleFailure(UiText.Get("Доступ к Google отозван. Войдите снова."), true); }
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if ((int)response.StatusCode == 429 || (response.StatusCode == HttpStatusCode.Forbidden && IsRateLimit(body)))
                        {
                            lock (throttleLock)
                            {
                                int seconds = 30 << Math.Min(5, rateFailures++);
                                DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
                                var delay = response.Headers.RetryAfter;
                                if (delay != null)
                                {
                                    DateTime suggested = delay.Date.HasValue ? delay.Date.Value.UtcDateTime : DateTime.UtcNow.Add(delay.Delta ?? TimeSpan.Zero);
                                    if (suggested > deadline) deadline = suggested;
                                }
                                if (deadline > retryAt) retryAt = deadline;
                            }
                            throw new GoogleFailure(UiText.Get(LimitMessage), false);
                        }
                        if (response.StatusCode == HttpStatusCode.Forbidden && IsCalendarApiDisabled(body))
                            throw new GoogleFailure(UiText.Get("В Google Cloud не включён Google Calendar API. Включите его в проекте этого OAuth-клиента и обновите встречи."), false);
                        if (response.StatusCode == HttpStatusCode.Forbidden && calendarList)
                        {
                            if (candidate == null) needsLogin = true;
                            throw new GoogleFailure(UiText.Get("Нужно разрешение на список календарей. Нажмите «Войти в Google» и подтвердите доступ."), true);
                        }
                        if (response.StatusCode == HttpStatusCode.Forbidden) throw new GoogleFailure(UiText.Get("Google запретил чтение одного из календарей. Проверьте разрешения аккаунта."), false);
                        if (!response.IsSuccessStatusCode) throw new GoogleFailure(UiText.Get("Google Calendar временно недоступен. Попробуйте позже."), false);
                        return body;
                    }
                }
            }
            throw new GoogleFailure(UiText.Get("Не удалось обновить доступ Google. Войдите снова."), true);
        }

        public void Dispose() { http.Dispose(); accessToken = refreshToken = clientSecret = null; }

        internal static bool IsCalendarApiDisabled(string json)
        { return HasReason(json, "accessNotConfigured", "SERVICE_DISABLED", "API_DISABLED"); }

        internal static bool IsRateLimit(string json)
        { return HasReason(json, "rateLimitExceeded", "userRateLimitExceeded", "quotaExceeded", "dailyLimitExceeded",
            "calendarUsageLimitsExceeded", "RATE_LIMIT_EXCEEDED", "QUOTA_EXCEEDED", "RESOURCE_EXHAUSTED"); }

        private static bool HasReason(string json, params string[] reasons)
        {
            try
            {
                object errorValue, entries;
                var root = Json.Object(json);
                var error = root.TryGetValue("error", out errorValue) ? errorValue as Dictionary<string, object> : null;
                if (error == null) return false;
                if (reasons.Contains(Json.Text(error, "status"))) return true;
                foreach (string field in new[] { "errors", "details" })
                    if (error.TryGetValue(field, out entries) && entries is System.Collections.IEnumerable)
                        foreach (object entry in (System.Collections.IEnumerable)entries)
                        {
                            var data = entry as Dictionary<string, object>;
                            if (data == null) continue;
                            string reason = Json.Text(data, "reason");
                            if (reasons.Contains(reason)) return true;
                        }
            }
            catch (ArgumentException) { } catch (InvalidOperationException) { }
            return false;
        }
    }
}
