using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WinCalendar
{
    // Calendar, settings and client editor share one toolwindow. No modal loops
    // or nested native dropdowns compete for activation or taskbar ownership.
    internal sealed class CalendarPopup : IDisposable
    {
        private readonly Func<DateTime> clock;
        private readonly CalendarFlyout window;
        private readonly FlyoutReveal reveal;
        internal FlyoutReveal RevealAnimation { get { return reveal; } }
        private readonly GoogleClientEditor editor;
        private readonly PreferencesEditor preferencesPage;
        private readonly Form preferencesDialog;
        private readonly PreferenceStore preferenceStore;
        private readonly MeetingDismissPanel dismissPage;
        internal MeetingDismissPanel DismissPage { get { return dismissPage; } }
        private bool removingMeeting;
        private AppPreferences preferences;
        private bool preferencesVisible;
        private bool catalogLoading;
        private readonly GoogleCalendarClient google;
        private readonly CalendarSync sync;
        private readonly bool shell;
        private int visibilityRevision;
        private readonly System.Windows.Forms.Timer refreshTimer, closeTimer;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private CancellationTokenSource login;
        private ReminderCoordinator reminders;
        private Rectangle anchorArea;
        private DateTime closedAtPin = DateTime.MinValue;
        private bool disposed, disconnecting, configuring, editorVisible, loginAfterSave;
        internal event EventHandler ExitRequested;
        internal event Action PreferencesChanged;
        internal CalendarPanel Panel { get; private set; }
        internal bool Visible { get { return window.Visible; } }
        internal IntPtr Handle { get { return window.Handle; } }
        internal Rectangle Bounds { get { return window.Bounds; } }
        internal GoogleClientEditor Editor { get { return editor; } }
        internal bool EditorVisible { get { return editorVisible; } }
        internal bool PreferencesVisible { get { return preferencesVisible; } }
        internal AppPreferences Preferences { get { return preferences; } }
        private WeatherDetailsPanel weatherDetails;
        private bool weatherSelected;
        internal WeatherDetailsPanel WeatherDetails { get { return weatherDetails; } }
        internal Form ViewWindow { get { return window; } }

        internal CalendarPopup(Func<DateTime> now, Action openGoogle, bool connectGoogle = false, GoogleCalendarClient client = null)
        {
            clock = now; shell = connectGoogle;
            preferenceStore = shell ? new PreferenceStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinCalendar", "Preferences.bin")) : null;
            preferences = preferenceStore == null ? new AppPreferences() : preferenceStore.Load();
            if (shell) UiText.Language = preferences.Language;
            Panel = new CalendarPanel(now());
            Panel.EventList.Clock = delegate { return new DateTimeOffset(clock()); };
            Panel.SetPreferences(preferences);
            editor = new GoogleClientEditor { Dock = DockStyle.Fill, Visible = false };
            preferencesPage = new PreferencesEditor { Dock = DockStyle.Fill, Visible = false };
            dismissPage = new MeetingDismissPanel { Dock = DockStyle.Fill, Visible = false };
            window = new CalendarFlyout { Text = "WinCalendar", StartPosition = FormStartPosition.Manual, ClientSize = Panel.Size };
            reveal = new FlyoutReveal(window) { Enabled = shell };
            Panel.Dock = DockStyle.Fill;
            preferencesDialog = new Form { AutoScaleMode = AutoScaleMode.None, FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual };
            preferencesDialog.Controls.Add(preferencesPage);
            preferencesDialog.FormClosing += delegate(object sender, FormClosingEventArgs args)
            {
                if (IsDismissal(args.CloseReason)) { args.Cancel = true; ClosePreferences(); }
            };
            window.Controls.Add(Panel); window.Controls.Add(editor); window.Controls.Add(dismissPage);
            Panel.RemoveMeetingRequested += ShowDismissMeeting;
            dismissPage.CancelRequested += delegate { ShowCalendar(); };
            dismissPage.ConfirmRequested += async delegate { await RemoveMeetingAsync(); };
            dismissPage.LoginRequested += async delegate { ShowCalendar(); await ConnectAsync(true); };
            Panel.GoogleRequested += delegate { Hide(); openGoogle(); };
            Panel.EventRequested += delegate(string url) { Hide(); Program.OpenCalendarEvent(url); };
            Panel.MeetRequested += delegate(string url) { string safe = CalendarPage.SafeMeetLink(url); if (safe != null) { Hide(); Program.OpenBrowser(safe); } };
            Panel.OptionsRequested += delegate { OpenPreferences(); };
            Panel.ReminderTimingRequested = delegate(CalendarEvent item, int minutes) { return reminders != null && reminders.RepeatBefore(item, minutes); };
            Panel.CanRepeatBefore = delegate(int minutes) { return reminders != null && reminders.CanRepeatBefore(minutes); };
            preferencesPage.ConnectionRequested += delegate { ShowCalendarSettings(); };
            preferencesPage.ReminderPreviewRequested += delegate(AppPreferences draft) { StartBackgroundServices(); if (reminders != null) reminders.PreviewDraft(draft); };
            preferencesPage.CloseRequested += delegate { ClosePreferences(); };
            preferencesPage.SaveRequested += SavePreferences;
            preferencesPage.CatalogRefreshRequested += delegate { RefreshCatalog(); };
            Panel.DismissRequested += delegate { Hide(); };
            Panel.ConfigureRequested += delegate { ConfigureGoogle(); };
            Panel.PreviewRequested += delegate { Hide(); if (reminders != null) reminders.Preview(); };
            Panel.ExitRequested += delegate { if (ExitRequested != null) ExitRequested(this, EventArgs.Empty); };
            Panel.StartupRequested += delegate(bool enabled) { if (shell) ShellIntegration.StartsWithWindows = enabled; };
            Panel.SettingsOpened += delegate { if (shell) Panel.SetStartup(ShellIntegration.StartsWithWindows); };
            editor.CancelRequested += delegate { ShowCalendarSettings(); };
            editor.SaveRequested += async delegate { await SaveClientAsync(); };
            refreshTimer = new System.Windows.Forms.Timer { Interval = 120000 };
            closeTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            closeTimer.Tick += delegate { closeTimer.Stop(); closedAtPin = DateTime.UtcNow; Hide(); };
            window.DismissRequested += delegate { Hide(); };
            window.Deactivate += delegate
            {
                // Tooltip creation can temporarily change activation. Inspect
                // the settled foreground window before dismissing the flyout.
                int revision = visibilityRevision;
                window.BeginInvoke(new Action(delegate
                {
                    if (disposed || preferencesVisible || !window.Visible || revision != visibilityRevision) return;
                    uint process; GetWindowThreadProcessId(GetForegroundWindow(), out process);
                    if (process == (uint)System.Diagnostics.Process.GetCurrentProcess().Id) return;
                    if (anchorArea.Contains(Cursor.Position) && (Control.MouseButtons & MouseButtons.Left) != 0) closeTimer.Start();
                    else Hide();
                }));
            };
            window.Activated += delegate { visibilityRevision++; closeTimer.Stop(); };
            window.VisibleChanged += delegate
            {
                if (window.Visible) refreshTimer.Start(); else { refreshTimer.Stop(); closeTimer.Stop(); }
            };
            if (connectGoogle || client != null)
            {
                try
                {
                    google = client ?? new GoogleCalendarClient(new WindowsCredentialStore());
                    sync = new CalendarSync(google, new CalendarCache(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinCalendar", "GoogleCache")));
                    sync.DisabledCalendars = delegate { return preferences.DisabledCalendars; };
                    sync.Changed += Panel.SetData;
                }
                catch (Exception) { Panel.SetData(new CalendarViewData { Message = UiText.Get("Хранилище Windows недоступно. Повторите запуск приложения.") }); }
                Panel.RangeChanged += async delegate { await RefreshEventsAsync(false); };
                Panel.RefreshRequested += async delegate { await RefreshEventsAsync(true); if (reminders != null) await reminders.RefreshAsync(true); };
                Panel.ConnectRequested += async delegate { await ConnectAsync(); };
                Panel.DisconnectRequested += async delegate { await DisconnectAsync(); };
                refreshTimer.Tick += async delegate { await RefreshEventsAsync(false); };
            }
        }

        internal void StartBackgroundServices()
        {
            if (!shell || google == null || reminders != null || disposed) return;
            reminders = new ReminderCoordinator(google, lifetime.Token, preferences, delegate { return Visible; });
            reminders.UpcomingChanged += delegate { Panel.SetUpcoming(reminders.Events, reminders.RepeatTarget); };
            reminders.Start();
        }

        internal void Toggle(Point anchor)
        {
            if (preferencesVisible) { preferencesDialog.Activate(); return; }
            if (reminders != null) reminders.Acknowledge();
            if (weatherSelected)
            {
                ShowCalendar();
                if (!Visible) ShowAt(anchor, Screen.FromPoint(anchor).WorkingArea);
                return;
            }
            if (Visible) { Hide(); return; }
            if ((DateTime.UtcNow - closedAtPin).TotalMilliseconds < 800) { closedAtPin = DateTime.MinValue; return; }
            if (!editorVisible && !preferencesVisible) Panel.ShowSettings(false);
            ShowAt(anchor, Screen.FromPoint(anchor).WorkingArea);
        }

        internal async void ShowAt(Point anchor, Rectangle work)
        {
            if (disposed) return;
            visibilityRevision++; closeTimer.Stop();
            Rectangle pin = shell ? TaskbarAnchor.Current : Rectangle.Empty;
            if (!pin.IsEmpty) { anchor = new Point(pin.Left + pin.Width / 2, pin.Top + pin.Height / 2); work = Screen.FromRectangle(pin).WorkingArea; }
            anchorArea = pin.IsEmpty ? new Rectangle(anchor.X - 28, anchor.Y - 28, 56, 56) : pin;
            if (!window.Visible) window.Location = anchor;
            int dpi = (int)GetDpiForWindow(window.Handle);
            Panel.SetDpi(dpi); editor.SetDpi(dpi); preferencesPage.SetDpi(dpi);
            dismissPage.SetDpi(dpi, null);
            if (weatherDetails != null) weatherDetails.SetDpi(dpi);
            if (!editorVisible && !preferencesVisible && !weatherSelected && !Panel.SettingsVisible) Panel.Reset(clock());
            Rectangle bounds = Place(Panel.NaturalSize, anchor, work);
            window.BackColor = Panel.BackColor;
            reveal.Show(bounds);
            window.Reveal();
            if (dismissPage.Visible) dismissPage.Cancel.Select(); else if (weatherSelected) weatherDetails.Select(); else if (editorVisible) editor.Select(); else if (preferencesVisible) preferencesPage.Select(); else Panel.FocusSelectedDay();
            if (sync != null && login == null && !disconnecting) await RefreshEventsAsync(false);
        }

        internal static Rectangle Place(Size requested, Point anchor, Rectangle work)
        {
            int width = Math.Min(requested.Width, work.Width), height = Math.Min(requested.Height, work.Height);
            int x = anchor.X - Math.Min(width / 2, requested.Width / 4), y = anchor.Y - height - 10;
            if (anchor.Y >= work.Bottom) y = work.Bottom - height - 8;
            if (anchor.Y <= work.Top) y = work.Top + 10;
            if (anchor.X <= work.Left || anchor.X >= work.Right)
            { x = anchor.X <= work.Left ? work.Left + 10 : work.Right - width - 10; y = anchor.Y - height / 2; }
            return new Rectangle(Math.Max(work.Left, Math.Min(x, work.Right - width)), Math.Max(work.Top, Math.Min(y, work.Bottom - height)), width, height);
        }

        internal void UpdateToday(DateTime today) { Panel.UpdateToday(today); }
        internal void UpdateWeather(WeatherView view) { if (weatherDetails != null) weatherDetails.SetView(view); }
        internal void ShowWeather(WeatherView view)
        {
            if (preferencesVisible) { preferencesDialog.Activate(); return; }
            dismissPage.Visible = false;
            if (Visible && weatherSelected) { Hide(); return; }
            if (weatherDetails == null)
            {
                weatherDetails = new WeatherDetailsPanel { Dock = DockStyle.Fill, Visible = false };
                weatherDetails.VisibleChanged += delegate { SetProp(window.Handle, "WinCalendar.WeatherDetails", new IntPtr(weatherDetails.Visible ? 1 : 0)); };
                window.Controls.Add(weatherDetails);
                weatherDetails.BackRequested += ShowCalendar;
                weatherDetails.CloseRequested += Hide;
                weatherDetails.SettingsRequested += delegate { OpenPreferences(); preferencesPage.ShowPage(5); };
            }
            weatherSelected = true; preferencesVisible = editorVisible = false; preferencesPage.Visible = editor.Visible = Panel.Visible = false;
            weatherDetails.SetView(view); weatherDetails.Visible = true; weatherDetails.BringToFront();
            PresentSelectedPage();
        }
        internal void Hide()
        {
            ClosePreferences();
            visibilityRevision++; closeTimer.Stop();
            reveal.Cancel();
            bool clearConfirmation = dismissPage.Visible && !removingMeeting;
            window.Hide();
            if (clearConfirmation) { dismissPage.Visible = false; Panel.Visible = true; }
        }

        internal void ShowCalendarSettings()
        {
            ClosePreferences();
            dismissPage.Visible = false;
            weatherSelected = false;
            if (weatherDetails != null) weatherDetails.Visible = false;
            preferencesVisible = false; preferencesPage.Visible = false;
            editorVisible = false; editor.Visible = false; Panel.Visible = true;
            Panel.ShowSettings(true);
            if (shell) Panel.SetStartup(ShellIntegration.StartsWithWindows);
            PresentSelectedPage();
        }
        internal void ShowCalendar()
        {
            ClosePreferences();
            dismissPage.Visible = false;
            weatherSelected = false;
            if (weatherDetails != null) weatherDetails.Visible = false;
            preferencesVisible = false; editorVisible = false; preferencesPage.Visible = editor.Visible = false; Panel.Visible = true;
            Panel.ShowSettings(false);
            if (window.Visible) { ResizeForPage(); window.Reveal(); }
        }

        private void ShowDismissMeeting(CalendarEvent item)
        {
            if (removingMeeting || disposed || item.ReminderEnd <= Panel.EventList.Clock()) return;
            dismissPage.SetDpi((int)GetDpiForWindow(window.Handle), null);
            dismissPage.Begin(item, preferences, google != null && google.CanRespond);
            Panel.Visible = false; dismissPage.Visible = true; dismissPage.BringToFront(); dismissPage.Cancel.Select();
        }

        private async Task RemoveMeetingAsync()
        {
            if (removingMeeting || dismissPage.Meeting == null || disposed) return;
            CalendarEvent item = dismissPage.Meeting;
            bool notify = dismissPage.Notify.Checked;
            removingMeeting = true; dismissPage.SetBusy(true);
            try
            {
                if (notify)
                {
                    if (google == null) throw new InvalidOperationException();
                    await google.DeclineAsync(item, lifetime.Token);
                }
                if (disposed) return;
                // Save before removing the card, so a storage failure cannot
                // promise suppression that would be lost after restarting.
                bool added = !preferences.DismissedMeetings.Contains(item.DismissalKey);
                if (added) preferences.DismissedMeetings.Add(item.DismissalKey);
                try { if (preferenceStore != null) preferenceStore.Save(preferences); }
                catch { if (added) preferences.DismissedMeetings.Remove(item.DismissalKey); throw; }
                Panel.SetPreferences(preferences);
                if (reminders != null) reminders.SetPreferences(preferences);
                if (Visible && dismissPage.Visible) ShowCalendar();
                else { dismissPage.Visible = false; if (!preferencesVisible && !editorVisible && !weatherSelected) Panel.Visible = true; }
            }
            catch (OperationCanceledException) { if (!disposed) dismissPage.ShowError(UiText.Get("Действие отменено или истекло время ожидания. Повторите попытку.")); }
            catch (Exception error)
            {
                GoogleFailure failure = error as GoogleFailure;
                if (!disposed) dismissPage.ShowError(failure == null ? UiText.Get("Не удалось завершить действие. Проверьте сеть и повторите попытку.") : failure.Message);
            }
            finally { removingMeeting = false; if (!disposed) dismissPage.SetBusy(false); }
        }
        private void ResizeForPage()
        {
            reveal.Finish();
            int dpi = (int)GetDpiForWindow(window.Handle); Panel.SetDpi(dpi); editor.SetDpi(dpi); preferencesPage.SetDpi(dpi);
            dismissPage.SetDpi(dpi, null);
            if (weatherDetails != null) weatherDetails.SetDpi(dpi);
            Point anchor = new Point(anchorArea.Left + anchorArea.Width / 2, anchorArea.Top + anchorArea.Height / 2);
            window.Bounds = Place(Panel.NaturalSize, anchor, Screen.FromPoint(anchor).WorkingArea);
        }

        private void PresentSelectedPage()
        {
            if (!window.Visible) ShowAt(Cursor.Position, Screen.FromPoint(Cursor.Position).WorkingArea);
            else { ResizeForPage(); window.Reveal(); }
        }

        private async Task RefreshEventsAsync(bool force)
        {
            if (sync == null || disposed || login != null || disconnecting || configuring) return;
            DateTime[] days = Panel.State.Days();
            await sync.ShowAsync(days[0], days[days.Length - 1].AddDays(8), TimeZoneInfo.Local, force);
        }

        internal PreferencesEditor PreferencesPage { get { return preferencesPage; } }
        internal void OpenPreferences()
        {
            if (preferencesVisible) { preferencesDialog.Activate(); return; }
            closeTimer.Stop(); reveal.Finish();
            if (google != null && google.LastCalendars.Length > 0)
                preferences.Calendars = google.LastCalendars.Select(c => new CalendarChoice { Id = c.Id, Name = c.Name, Color = c.Color }).ToList();
            preferencesPage.BeginEdit(preferences);
            if (Shortcuts != null && Shortcuts.Warning != null)
            {
                preferencesPage.ShowPage(Shortcuts.ConflictPage);
                preferencesPage.ShowError(Shortcuts.Warning);
            }
            Rectangle work = (window.Visible ? Screen.FromControl(window) : Screen.FromPoint(Cursor.Position)).WorkingArea;
            preferencesDialog.Location = work.Location;
            preferencesPage.SetDpi((int)GetDpiForWindow(preferencesDialog.Handle));
            preferencesDialog.Text = UiText.Get("Параметры") + " — WinCalendar";
            preferencesDialog.ClientSize = preferencesPage.NaturalSize;
            preferencesDialog.Bounds = FitPreferences(preferencesDialog.Size, work);
            preferencesVisible = true;
            preferencesPage.Visible = true;
            window.Enabled = false;
            preferencesDialog.Show(window);
            preferencesDialog.Activate();
            if (preferences.Calendars.Count == 0 && google != null && google.Connected) RefreshCatalog();
        }
        private void ClosePreferences()
        {
            if (!preferencesVisible) return;
            preferencesVisible = false;
            if (reminders != null) reminders.EndDraftPreview();
            window.Enabled = true;
            preferencesDialog.Hide();
            if (window.Visible) window.Activate();
        }

        private async void RefreshCatalog()
        {
            if (google == null || catalogLoading || disposed || !google.Connected) return;
            catalogLoading = true; string account = google.CacheIdentity;
            try
            {
                var values = await google.ListCalendarsAsync(lifetime.Token);
                if (disposed || account != google.CacheIdentity) return;
                google.LastCalendars = values.ToArray();
                preferences.Calendars = values.Select(c => new CalendarChoice { Id = c.Id, Name = c.Name, Color = c.Color }).ToList();
                if (preferencesVisible) preferencesPage.SetCatalog(preferences.Calendars);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!disposed && preferencesVisible) preferencesPage.ShowError(UiText.Get("Не удалось загрузить список Google.")); }
            finally { catalogLoading = false; }
        }
        internal static Rectangle FitPreferences(Size desired, Rectangle work)
        {
            int width = Math.Min(desired.Width, work.Width), height = Math.Min(desired.Height, work.Height);
            return new Rectangle(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2, width, height);
        }

        internal ScreenshotShortcuts Shortcuts;

        private async void SavePreferences(AppPreferences value)
        {
            string conflict = Shortcuts == null ? null : Shortcuts.Configure(value);
            if (conflict != null)
            {
                preferencesPage.ShowPage(Shortcuts.ConflictPage);
                preferencesPage.ShowError(conflict);
                return;
            }
            bool selectionChanged = !new System.Collections.Generic.HashSet<string>(preferences.DisabledCalendars).SetEquals(value.DisabledCalendars);
            bool weatherModeChanged = preferences.WeatherEnabled != value.WeatherEnabled;
            var changes = new PreferenceCommit();
            try
            {
                if (shell)
                {
                    changes.Apply(value.WeatherWidgetChange, () => WeatherDateWindow.IsEnabled, enabled => WeatherDateWindow.IsEnabled = enabled);
                    changes.Apply(value.StartupChange, () => ShellIntegration.StartsWithWindows, enabled => ShellIntegration.StartsWithWindows = enabled);
                }
                if (preferenceStore != null) preferenceStore.Save(value);
            }
            catch (Exception)
            {
                bool restored = changes.Rollback();
                if (Shortcuts != null) Shortcuts.Restore(preferences);
                if (!restored)
                {
                    try { preferencesPage.ReadShellFlags(); } catch (Exception) { }
                    preferencesPage.ShowError(UiText.English ? "Some changes could not be undone. Check startup and the widget." : "Часть изменений осталась. Проверьте автозапуск и виджет.");
                }
                else preferencesPage.ShowError(UiText.Get("Не удалось сохранить настройки."));
                return;
            }
            preferences = value; UiText.Language = value.Language;
            UiText.Apply(Panel); UiText.Apply(editor); UiText.Apply(preferencesPage); UiText.Apply(dismissPage); Panel.SetPreferences(value);
            if (weatherDetails != null) UiText.Apply(weatherDetails);
            if (reminders != null) reminders.SetPreferences(value);
            if (PreferencesChanged != null) PreferencesChanged();
            ClosePreferences();
            if (shell && weatherModeChanged && WeatherDateWindow.IsEnabled) Program.OpenBrowser("ms-settings:taskbar");
            if (selectionChanged) { if (reminders != null) await reminders.RefreshAsync(true); await RefreshEventsAsync(true); }
        }

        internal void ConfigureGoogle() { OpenClientEditor(false); }
        internal async void ConnectGoogle() { await ConnectAsync(); }
        // Explicit support snapshot: no credentials, identifiers or meeting data.
        internal void WriteConnectionStatus()
        {
            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinCalendar");
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, "ConnectionStatus.json"), Json.Serialize(new {
                    UpdatedUtc = DateTime.UtcNow, Connected = google != null && google.Connected,
                    State = sync == null ? "Unavailable" : sync.Current.Connection.ToString(),
                    Message = Panel.StatusText,
                    LoginPending = login != null, EditorVisible = editorVisible,
                    ClientConfigured = google != null && google.Configured,
                    ClientSecretPresent = google != null && google.HasClientSecret,
                    Loading = sync != null && sync.Current.Loading,
                    EventCount = sync == null ? 0 : sync.Current.Events.Count
                }));
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        internal void PreviewReminder() { StartBackgroundServices(); Hide(); if (reminders != null) reminders.Preview(); }

        private void OpenClientEditor(bool connectAfter)
        {
            weatherSelected = false;
            if (weatherDetails != null) weatherDetails.Visible = false;
            if (disposed || login != null || disconnecting || configuring) return;
            if (google == null) { ShowCalendarSettings(); return; }
            preferencesVisible = false; preferencesPage.Visible = false;
            if (!editorVisible) { editor.BeginEdit(google.ConfiguredClientId); loginAfterSave = connectAfter; }
            editorVisible = true;
            Panel.Visible = false; editor.Visible = true; editor.BringToFront();
            PresentSelectedPage(); editor.Select();
        }

        private async Task SaveClientAsync()
        {
            if (google == null || configuring || disposed) return;
            configuring = true; editor.SetBusy(true);
            string previous = google.CacheIdentity;
            try
            {
                await google.ConfigureAsync(editor.ClientId, editor.ClientSecret, lifetime.Token);
                if (disposed) return;
                if (previous != google.CacheIdentity)
                {
                    sync.Clear();
                    if (reminders != null) reminders.ResetAccount();
                }
                editor.Clear();
                ShowCalendarSettings();
            }
            catch (Exception error)
            {
                GoogleFailure failure = error as GoogleFailure;
                if (!disposed) editor.ShowError(failure == null ? UiText.Get("Не удалось сохранить данные в хранилище Windows.") : failure.Message);
                return;
            }
            finally { configuring = false; if (!disposed) editor.SetBusy(false); }
            if (!disposed && loginAfterSave) { loginAfterSave = false; await ConnectAsync(); }
            else if (!disposed && google.Connected) { await RefreshEventsAsync(true); if (reminders != null) await reminders.RefreshAsync(true); }
        }

        private async Task ConnectAsync(bool allowResponses = false)
        {
            if (google == null || disposed || disconnecting || configuring || removingMeeting) return;
            if (editorVisible) { if (!window.Visible) ShowAt(Cursor.Position, Screen.FromPoint(Cursor.Position).WorkingArea); window.Reveal(); return; }
            if (login != null) { login.Cancel(); return; }
            if (!google.Configured) { OpenClientEditor(true); return; }
            Hide(); sync.Cancel();
            string previous = google.CacheIdentity;
            if (reminders != null) reminders.Pause();
            CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); login = cancellation;
            Panel.SetData(new CalendarViewData { Connection = CalendarConnection.Busy, Message = UiText.Get("Завершите вход в открывшемся браузере.") });
            try
            {
                await google.ConnectAsync(cancellation.Token, allowResponses);
                if (!disposed && previous != google.CacheIdentity)
                {
                    ResetCalendarPreferences(); sync.Clear();
                    if (reminders != null) reminders.ResetAccount();
                }
            }
            catch (OperationCanceledException)
            {
                if (!disposed) Panel.SetData(new CalendarViewData { Connection = google.Connected ? CalendarConnection.Connected : CalendarConnection.Disconnected, Message = UiText.Get("Вход отменён. Можно повторить.") });
            }
            catch (Exception error)
            {
                GoogleFailure failure = error as GoogleFailure;
                if (!disposed) sync.ReportSignInFailure(failure == null ? UiText.Get("Не удалось войти в Google. Проверьте сеть и настройки.") : failure.Message);
            }
            finally { login = null; cancellation.Dispose(); }
            if (!disposed && google.Connected)
            { if (reminders != null) await reminders.RefreshAsync(true); await RefreshEventsAsync(true); }
        }

        private async Task DisconnectAsync()
        {
            if (google == null || disposed || disconnecting || login != null || removingMeeting) return;
            disconnecting = true; sync.Clear();
            if (reminders != null) reminders.ResetAccount();
            Panel.SetData(new CalendarViewData { Connection = CalendarConnection.Busy, Message = UiText.Get("Отключаем Google…") });
            try
            {
                bool revoked = await google.DisconnectAsync(lifetime.Token);
                if (!disposed) ResetCalendarPreferences();
                if (!disposed) { sync.Clear(); if (reminders != null) reminders.ResetAccount(); if (!revoked) Panel.SetData(new CalendarViewData { Message = UiText.Get("Локальный доступ удалён. Отзыв в Google не выполнен: нет связи.") }); }
            }
            catch (Exception) { if (!disposed) Panel.SetData(new CalendarViewData { Connection = CalendarConnection.NeedsLogin, Message = UiText.Get("Не удалось удалить доступ. Повторите отключение.") }); }
            finally { disconnecting = false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true; lifetime.Cancel();
            if (reminders != null) reminders.Dispose();
            if (sync != null) sync.Dispose();
            refreshTimer.Dispose(); closeTimer.Dispose(); reveal.Dispose(); preferencesDialog.Dispose(); window.Dispose();
            if (google != null) google.Dispose(); lifetime.Dispose();
        }

        private void ResetCalendarPreferences()
        {
            preferences.Calendars.Clear(); preferences.DisabledCalendars.Clear(); preferences.CalendarColors.Clear();
            preferences.DismissedMeetings.Clear();
            google.LastCalendars = new GoogleCalendarEntry[0];
            if (preferenceStore != null)
                try { preferenceStore.Save(preferences); }
                catch (IOException) { } catch (UnauthorizedAccessException) { } catch (System.Security.Cryptography.CryptographicException) { }
            Panel.SetPreferences(preferences);
        }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);

        // A plain WM_CLOSE has no preceding SC_CLOSE. WinForms reports it as
        // TaskManagerClosing. Both paths must preserve the reusable windows.
        private static bool IsDismissal(CloseReason reason)
        {
            return reason == CloseReason.UserClosing || reason == CloseReason.TaskManagerClosing || reason == CloseReason.None;
        }

        private sealed class CalendarFlyout : Form
        {
            internal event EventHandler DismissRequested;
            internal CalendarFlyout()
            {
                AutoScaleMode = AutoScaleMode.None; FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false; MaximizeBox = MinimizeBox = false;
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }
            protected override CreateParams CreateParams
            {
                get { CreateParams value = base.CreateParams; value.ExStyle = (value.ExStyle | 0x80080) & ~0x40000; value.ClassStyle |= 0x20000; return value; }
            }
            protected override void OnHandleCreated(EventArgs args)
            {
                base.OnHandleCreated(args);
                SetProp(Handle, "WinCalendar.Flyout", new IntPtr(System.Diagnostics.Process.GetCurrentProcess().Id));
                SetLayeredWindowAttributes(Handle, 0, 255, 2);
                int disableSystemTransition = 1; DwmSetWindowAttribute(Handle, 3, ref disableSystemTransition, sizeof(int));
                int rounded = 2; DwmSetWindowAttribute(Handle, 33, ref rounded, sizeof(int));
            }
            protected override void OnHandleDestroyed(EventArgs args)
            { RemoveProp(Handle, "WinCalendar.Flyout"); base.OnHandleDestroyed(args); }
            internal void Reveal() { BringToFront(); Activate(); SetForegroundWindow(Handle); }
            protected override bool ProcessCmdKey(ref Message message, Keys keys)
            {
                if (keys == Keys.Escape) { if (DismissRequested != null) DismissRequested(this, EventArgs.Empty); return true; }
                return base.ProcessCmdKey(ref message, keys);
            }
            protected override void OnFormClosing(FormClosingEventArgs args)
            {
                if (IsDismissal(args.CloseReason)) { args.Cancel = true; if (DismissRequested != null) DismissRequested(this, EventArgs.Empty); return; }
                base.OnFormClosing(args);
            }
            [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
            [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool RemoveProp(IntPtr window, string name);
            [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        }
    }
}
