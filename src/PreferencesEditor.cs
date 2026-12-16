using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WinCalendar
{
    internal sealed class PreferencesEditor : UserControl, IMessageFilter
    {
        private readonly Panel viewport, content;
        private readonly List<Panel> pages = new List<Panel>();
        private readonly List<Button> tabs = new List<Button>();
        private int selectedPage;
        private bool? theme;
        private readonly CheckedListBox calendars;
        private readonly ComboBox color, sound, shutterChoice, strength, language, frequency;
        private readonly CheckBox audio, quiet, privacy, nextTip, weatherWidget, startup, paydayEnabled;
        private readonly CheckBox ownWeather, fullScreenshot, areaScreenshot, quickScreenshot, scrollScreenshot, screenshotSound;
        private readonly CheckBox layoutCorrection;
        private readonly TextBox cityQuery;
        private readonly ListBox cityResults;
        private readonly Label selectedCity, cityStatus;
        private WeatherLocation selectedWeatherCity;
        private WeatherClient weatherClient;
        private System.Threading.CancellationTokenSource citySearch;
        private int searchRevision;
        private readonly RadioButton eventTiming, fiveMinutes, twoMinutes, oneMinute;
        private readonly NumericUpDown firstDay, secondDay;
        private readonly TrackBar volume;
        private readonly DateTimePicker from, to;
        private readonly Label title, error, volumeLabel, paydayPreview;
        private readonly Button save, connection;
        internal const int ScreenshotsPage = 6, LayoutPage = 7;
        private static readonly int[] TabWidths = { 79, 103, 61, 78, 89, 72, 105, 93 };
        private readonly Button[] shortcutButtons = new Button[6];
        private readonly int[] shortcutKeys = new int[6];
        private int recording = -1;
        private readonly Dictionary<Control, Rectangle> bounds = new Dictionary<Control, Rectangle>();
        private readonly string[] colorCodes = { null, "#C42B36", "#247A53", "#2563A6", "#7950B3", "#A35F18", "#B03B7F" };
        private Font body, heading, sectionFont;
        private int dpi, wheel;
        private bool loading;
        private AppPreferences draft;
        internal Func<Point> PointerPosition = delegate { return Cursor.Position; };
        internal event EventHandler CloseRequested, ConnectionRequested, CatalogRefreshRequested;
        internal event Action<AppPreferences> ReminderPreviewRequested;
        internal event Action<AppPreferences> SaveRequested;
        internal AppPreferences Draft { get { return draft; } }
        internal Size NaturalSize { get { return new Size(Scale(720), Scale(460)); } }
        internal int SelectedPage { get { return selectedPage; } }
        internal int PageCount { get { return pages.Count; } }
        internal Button ConnectionButton { get { return connection; } }
        internal Button SaveButton { get { return save; } }
        internal bool LayoutFits { get { return bounds.Keys.All(c => c == content || c.Parent.ClientRectangle.Contains(c.Bounds)); } }
        internal string LayoutIssues { get { return String.Join("; ", bounds.Keys.Where(c => c != content && !c.Parent.ClientRectangle.Contains(c.Bounds)).Select(c => c.GetType().Name + " " + c.Text + " " + c.Bounds + " in " + c.Parent.ClientRectangle)); } }
        internal int ScrollOffset { get { return -viewport.AutoScrollPosition.Y; } }
        internal Bitmap CaptureFrame()
        {
            // DrawToBitmap does not preserve nested scrolling HWND clips.
            // Capture each root child in its own bounded surface instead.
            Bitmap frame = new Bitmap(Width, Height);
            using (Graphics g = Graphics.FromImage(frame))
            {
                g.Clear(BackColor);
                foreach (Control child in Controls)
                    if (child.Visible && child.Width > 0 && child.Height > 0)
                        using (Bitmap part = new Bitmap(child.Width, child.Height))
                        { child.DrawToBitmap(part, new Rectangle(Point.Empty, child.Size)); g.DrawImageUnscaled(part, child.Left, child.Top); }
            }
            return frame;
        }

        internal PreferencesEditor(WeatherClient weatherApi = null)
        {
            weatherClient = weatherApi;
            AutoScaleMode = AutoScaleMode.None; Size = new Size(720, 460);
            title = Label(this, UiText.Get("Параметры"), new Rectangle(20, 14, 660, 34)); title.Tag = "heading";
            Label version = Label(this, "WinCalendar · " + typeof(PreferencesEditor).Assembly.GetName().Version.ToString(3), new Rectangle(20, 44, 500, 16)); version.Tag = "muted";
            viewport = new BufferedPanel { Bounds = new Rectangle(20, 112, 680, 276), AutoScroll = true, TabStop = false };
            content = new BufferedPanel { Bounds = new Rectangle(0, 0, 680, 276) };
            viewport.Controls.Add(content); Controls.Add(viewport);
            Panel general = Section(UiText.Get("Основное"), new Rectangle(0, 0, 336, 264));
            Label(general, UiText.Get("Язык интерфейса"), new Rectangle(0, 32, 312, 22));
            language = Combo(general, new Rectangle(0, 58, 312, 30), new[] { "Русский", "English" }); language.AccessibleName = "Language / Язык";
            weatherWidget = Check(general, UiText.Get("Виджет в панели задач"), new Rectangle(0, 100, 324, 28));
            startup = Check(general, UiText.Get("Запускать с Windows"), new Rectangle(0, 132, 324, 28));
            privacy = Check(general, UiText.Get("Приватный режим: скрывать названия встреч и календарей"), new Rectangle(0, 168, 330, 40));
            nextTip = Check(general, UiText.Get("Ближайшая встреча при наведении на дату в панели задач"), new Rectangle(0, 216, 330, 40));
            privacy.CheckedChanged += delegate { if (draft != null) { draft.PrivateMode = privacy.Checked; calendars.Refresh(); } };

            Panel reminder = Section(UiText.Get("Напоминания"), new Rectangle(360, 0, 336, 264));
            eventTiming = Option(reminder, UiText.Get("Из настроек события"), new Rectangle(0, 36, 312, 26));
            fiveMinutes = Option(reminder, UiText.Get("За 5 минут"), new Rectangle(0, 62, 312, 26));
            twoMinutes = Option(reminder, UiText.Get("За 2 минуты"), new Rectangle(0, 88, 312, 26));
            oneMinute = Option(reminder, UiText.Get("За 1 минуту"), new Rectangle(0, 114, 312, 26));
            Label(reminder, UiText.Get("События Google не меняются.\nВесь день — по настройкам Google."), new Rectangle(0, 144, 312, 34));
            Label animationLabel = Label(reminder, UiText.Get("Анимация значка"), new Rectangle(0, 184, 312, 22));
            strength = Combo(reminder, new Rectangle(0, 208, 312, 30), new[] { UiText.Get("Деликатная"), UiText.Get("Обычная"), UiText.Get("Выразительная") });
            strength.AccessibleName = UiText.Get("Интенсивность пульсации");
            Button visualPreview = Action(reminder, UiText.Get("Проверить напоминание"), new Rectangle(0, 240, 312, 24));
            visualPreview.Click += delegate { Collect(); if (ReminderPreviewRequested != null) ReminderPreviewRequested(new JavaScriptSerializer().Deserialize<AppPreferences>(Json.Serialize(draft))); };

            Panel sounds = Section(UiText.Get("Звук"), new Rectangle(0, 288, 336, 248));
            audio = Check(sounds, UiText.Get("Звук напоминаний"), new Rectangle(0, 36, 312, 28));
            Label(sounds, UiText.Get("Мелодия"), new Rectangle(0, 76, 312, 22));
            sound = Combo(sounds, new Rectangle(0, 102, 312, 30), new[] { UiText.Get("Мягкий перезвон"), UiText.Get("Кристалл"), UiText.Get("Тёплый тон") }); sound.AccessibleName = UiText.Get("Мелодия напоминания");
            volumeLabel = Label(sounds, UiText.Get("Громкость"), new Rectangle(0, 140, 312, 22));
            volume = new TrackBar { Bounds = new Rectangle(0, 166, 312, 40), Minimum = 0, Maximum = 100, TickFrequency = 10, AccessibleName = UiText.Get("Громкость напоминания") }; sounds.Controls.Add(volume);
            volume.ValueChanged += delegate { volumeLabel.Text = UiText.Get("Громкость · ") + volume.Value + "%"; };
            Button preview = Action(sounds, UiText.Get("Прослушать"), new Rectangle(0, 214, 312, 30));
            preview.Click += async delegate
            {
                preview.Enabled = false; int style = sound.SelectedIndex, level = volume.Value;
                try { await Task.Run(delegate { using (ReminderChime chime = new ReminderChime(style, level)) chime.PlaySync(); }); }
                catch (Exception) { if (!IsDisposed) error.Text = UiText.Get("Не удалось воспроизвести звук."); }
                finally { if (!IsDisposed) preview.Enabled = true; }
            };
            Panel silence = Section(UiText.Get("Тихие часы"), new Rectangle(360, 288, 336, 248));
            quiet = Check(silence, UiText.Get("Включить тихие часы"), new Rectangle(0, 36, 312, 28));
            Label(silence, UiText.Get("С"), new Rectangle(0, 76, 140, 22)); Label(silence, UiText.Get("До"), new Rectangle(172, 76, 140, 22));
            from = Time(silence, new Rectangle(0, 102, 140, 30)); to = Time(silence, new Rectangle(172, 102, 140, 30));
            from.AccessibleName = UiText.Get("Начало тихих часов"); to.AccessibleName = UiText.Get("Конец тихих часов");
            Label(silence, UiText.Get("Звук выключен, а иконка продолжает\nподпрыгивать. Одинаковое время —\nтишина весь день. Прослушивание\nработает вручную."), new Rectangle(0, 154, 312, 82));

            Panel salary = Section(UiText.Get("Зарплата"), new Rectangle(0, 566, 696, 212));
            paydayEnabled = Check(salary, UiText.Get("Показывать дни до зарплаты"), new Rectangle(0, 36, 336, 28));
            Label(salary, UiText.Get("Выплаты"), new Rectangle(0, 76, 312, 22));
            frequency = Combo(salary, new Rectangle(0, 102, 312, 30), new[] { UiText.Get("1 раз в месяц"), UiText.Get("2 раза в месяц") });
            Label(salary, UiText.Get("В коротком месяце — последний день.\nВыходные не сдвигают дату выплаты."), new Rectangle(0, 150, 336, 52));
            Label(salary, UiText.Get("Первая дата"), new Rectangle(360, 36, 140, 22)); Label(salary, UiText.Get("Вторая дата"), new Rectangle(532, 36, 140, 22));
            firstDay = Day(salary, new Rectangle(360, 66, 140, 30)); secondDay = Day(salary, new Rectangle(532, 66, 140, 30));
            firstDay.AccessibleName = UiText.Get("Первая дата"); secondDay.AccessibleName = UiText.Get("Вторая дата");
            paydayPreview = Label(salary, "", new Rectangle(360, 118, 312, 50));
            frequency.SelectedIndexChanged += delegate { UpdateSalaryPreview(); }; paydayEnabled.CheckedChanged += delegate { UpdateSalaryPreview(); };
            firstDay.ValueChanged += delegate { UpdateSalaryPreview(); }; secondDay.ValueChanged += delegate { UpdateSalaryPreview(); };

            Panel sources = Section(UiText.Get("Календари"), new Rectangle(0, 808, 696, 236));
            calendars = new CheckedListBox { Bounds = new Rectangle(0, 42, 336, 170), CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, AccessibleName = UiText.Get("Отображаемые календари"), FormattingEnabled = true };
            calendars.Format += delegate(object sender, ListControlConvertEventArgs args)
            { if (draft != null && draft.PrivateMode) args.Value = UiText.Get("Календарь ") + Math.Max(1, calendars.Items.IndexOf(args.ListItem) + 1); };
            sources.Controls.Add(calendars);
            Label(sources, UiText.Get("Цвет выбранного календаря"), new Rectangle(360, 42, 312, 24));
            color = Combo(sources, new Rectangle(360, 76, 312, 30), new[] { UiText.Get("Цвет Google"), UiText.Get("Красный"), UiText.Get("Зелёный"), UiText.Get("Синий"), UiText.Get("Фиолетовый"), UiText.Get("Янтарный"), UiText.Get("Розовый") }); color.AccessibleName = UiText.Get("Цвет календаря");
            Label(sources, UiText.Get("Флажки влияют на встречи, отметки\nдней и напоминания. Цвета меняются\nтолько в WinCalendar."), new Rectangle(360, 116, 312, 66));
            Button refresh = Action(sources, UiText.Get("Обновить список"), new Rectangle(360, 190, 312, 30)); refresh.Click += delegate { if (CatalogRefreshRequested != null) CatalogRefreshRequested(this, EventArgs.Empty); };
            calendars.SelectedIndexChanged += delegate { LoadCalendarColor(); };
            color.SelectedIndexChanged += delegate
            { if (!loading && draft != null && calendars.SelectedIndex >= 0) { string id = ((CalendarChoice)calendars.SelectedItem).Id; if (color.SelectedIndex <= 0) draft.CalendarColors.Remove(id); else draft.CalendarColors[id] = colorCodes[color.SelectedIndex]; } };

            Panel pinned = Section(UiText.Get("Закреплённый значок"), new Rectangle(0, 1076, 696, 154));
            Label(pinned, UiText.Get("Нажмите правой кнопкой значок WinCalendar\nв панели задач → Открепить от панели задач.\nДля закрепления откройте ярлык ниже."), new Rectangle(0, 42, 336, 100));
            Button shortcut = Action(pinned, UiText.Get("Показать ярлык приложения"), new Rectangle(360, 42, 312, 34));
            shortcut.Click += delegate
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + ShellIntegration.ShortcutPath + "\"") { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { error.Text = UiText.Get("Не удалось открыть ярлык приложения."); }
            };
            Label(pinned, UiText.Get("Скрытие виджета не выключает напоминания.\nОткрыть настройки можно через меню Пуск\n→ WinCalendar Settings."), new Rectangle(360, 88, 312, 62));
            Panel account = Section("Google Calendar", new Rectangle(0, 1260, 696, 126));
            Label(account, UiText.Get("Подключение аккаунта и обновление встреч"), new Rectangle(0, 42, 336, 60));
            connection = Action(account, UiText.Get("Настроить подключение"), new Rectangle(360, 42, 312, 34));
            connection.Click += delegate { if (ConnectionRequested != null) ConnectionRequested(this, EventArgs.Empty); };

            Panel weather = Section(UiText.Get("Погода"), new Rectangle(0, 0, 680, 276));
            ownWeather = Check(weather, UiText.Get("Показывать погоду справа от даты"), new Rectangle(0, 32, 336, 28));
            Label(weather, UiText.Get("Поиск города"), new Rectangle(0, 76, 336, 22));
            cityQuery = new TextBox { Bounds = new Rectangle(0, 104, 224, 28), MaxLength = 100, AccessibleName = UiText.Get("Поиск города") }; weather.Controls.Add(cityQuery);
            Button searchCity = Action(weather, UiText.Get("Найти"), new Rectangle(232, 102, 104, 30));
            cityResults = new ListBox { Bounds = new Rectangle(0, 148, 336, 120), IntegralHeight = false, HorizontalScrollbar = true, AccessibleName = UiText.Get("Найденные города") }; weather.Controls.Add(cityResults);
            selectedCity = Label(weather, "", new Rectangle(344, 36, 312, 56));
            cityStatus = Label(weather, UiText.Get("Выберите город из результатов поиска."), new Rectangle(344, 100, 312, 44)); cityStatus.Tag = "muted";
            ownWeather.CheckedChanged += delegate
            {
                if (loading) return;
                cityStatus.Text = ownWeather.Checked ? UiText.Get("Выключите «Мини-приложения» Windows.\nПосле сохранения откроются параметры.")
                    : UiText.Get("Включите «Мини-приложения» Windows.\nКалендарь появится справа от погоды.");
            };
            Button resetCity = Action(weather, UiText.Get("Сбросить город"), new Rectangle(344, 152, 150, 30));
            resetCity.Click += delegate { selectedWeatherCity = null; cityResults.ClearSelected(); UpdateSelectedCity(); };
            Button attribution = Action(weather, "Open-Meteo · CC BY 4.0", new Rectangle(344, 190, 312, 30)); attribution.Click += delegate { Program.OpenBrowser("https://open-meteo.com/"); };
            Button taskbarSettings = Action(weather, UiText.Get("Погода Windows: настройки"), new Rectangle(344, 232, 312, 32));
            taskbarSettings.Click += delegate { Program.OpenBrowser("ms-settings:taskbar"); };
            cityResults.SelectedIndexChanged += delegate { WeatherLocation value = cityResults.SelectedItem as WeatherLocation; if (value != null) { selectedWeatherCity = value; UpdateSelectedCity(); } };
            searchCity.Click += async delegate
            {
                string query = cityQuery.Text.Trim(); if (query.Length < 2) { cityStatus.Text = UiText.Get("Введите минимум 2 символа."); return; }
                if (citySearch != null) { citySearch.Cancel(); citySearch.Dispose(); }
                citySearch = new System.Threading.CancellationTokenSource(); var token = citySearch.Token;
                int request = ++searchRevision; cityStatus.Text = UiText.Get("Поиск…"); searchCity.Enabled = false;
                try
                {
                    if (weatherClient == null) weatherClient = new WeatherClient();
                    WeatherLocation[] values = await weatherClient.SearchAsync(query, UiText.Language, token);
                    if (IsDisposed || request != searchRevision) return;
                    cityResults.Items.Clear(); cityResults.Items.AddRange(values);
                    cityStatus.Text = UiText.Get(values.Length == 0 ? "Город не найден. Уточните название." : "Выберите город из результатов поиска.");
                }
                catch (Exception) { if (!IsDisposed && request == searchRevision) cityStatus.Text = UiText.Get("Не удалось найти город. Повторите поиск."); }
                finally { if (!IsDisposed) searchCity.Enabled = true; }
            };
            cityQuery.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { searchCity.PerformClick(); e.Handled = e.SuppressKeyPress = true; } };

            AddPage(UiText.Get("Основное"), general, pinned);
            AddPage(UiText.Get("Напоминания"), reminder);
            AddPage(UiText.Get("Звук"), sounds, silence);
            AddPage(UiText.Get("Зарплата"), salary);
            AddPage(UiText.Get("Календари"), sources, account);
            AddPage(UiText.Get("Погода"), weather);
            Panel screenshots = Section(UiText.Get("Скриншоты"), new Rectangle(0, 0, 680, 250));
            fullScreenshot = Check(screenshots, UiText.Get("Весь экран с редактором"), new Rectangle(0, 38, 370, 32));
            areaScreenshot = Check(screenshots, UiText.Get("Область с редактором"), new Rectangle(0, 80, 370, 32));
            quickScreenshot = Check(screenshots, UiText.Get("Область сразу в буфер обмена"), new Rectangle(0, 122, 370, 32));
            scrollScreenshot = Check(screenshots, UiText.Get("Страница с прокруткой"), new Rectangle(0, 164, 370, 32));
            AddShortcutButton(screenshots, 5, 164);
            screenshotSound = Check(screenshots, UiText.Get("Звук затвора при снимке"), new Rectangle(0, 210, 370, 32));
            shutterChoice = Combo(screenshots, new Rectangle(386, 210, 276, 32), new[] { UiText.Get("Фотоаппарат"), "macOS" });
            shutterChoice.AccessibleName = UiText.Get("Звук затвора при снимке");
            screenshotSound.CheckedChanged += delegate { shutterChoice.Enabled = screenshotSound.Checked; };
            for (int i = 0; i < 3; i++) AddShortcutButton(screenshots, i, 38 + i * 42);
            AddPage(UiText.Get("Скриншоты"), screenshots);

            Panel typing = Section(UiText.Get("Исправление раскладки"), new Rectangle(0, 0, 680, 200));
            layoutCorrection = Check(typing, UiText.Get("Исправлять раскладку RU ↔ EN"), new Rectangle(0, 38, 365, 30));
            string correctLabel = UiText.Get("Исправить слово слева");
            string undoLabel = UiText.Get("Отменить последнее исправление");
            Label(typing, correctLabel, new Rectangle(0, 87, 365, 24));
            Label(typing, undoLabel, new Rectangle(0, 129, 365, 24));
            Button correctShortcut = AddShortcutButton(typing, 3, 82);
            correctShortcut.AccessibleName = correctLabel;
            correctShortcut.FlatAppearance.BorderSize = 1;
            Button undoShortcut = AddShortcutButton(typing, 4, 124);
            undoShortcut.AccessibleName = undoLabel;
            undoShortcut.FlatAppearance.BorderSize = 1;
            Label(typing, UiText.Get("Нажмите на сочетание, затем нажмите новые клавиши."), new Rectangle(0, 170, 655, 25)).Tag = "muted";
            AddPage(UiText.Get("Раскладка"), typing);
            general.Location = Point.Empty;
            pinned.Bounds = new Rectangle(344, 0, 336, 196);
            pinned.Controls.OfType<Label>().First(c => Object.Equals(c.Tag, "section")).Width = 336;
            pinned.Controls.OfType<Label>().First(c => c.Top == 42).Bounds = new Rectangle(0, 32, 330, 62);
            shortcut.Bounds = new Rectangle(0, 100, 312, 30);
            pinned.Controls.OfType<Label>().First(c => c.Top == 88).Bounds = new Rectangle(0, 138, 330, 54);
            account.Bounds = new Rectangle(344, 236, 336, 40);
            foreach (Label label in account.Controls.OfType<Label>().ToArray()) { account.Controls.Remove(label); label.Dispose(); }
            connection.Bounds = new Rectangle(0, 0, 312, 34);
            reminder.Bounds = new Rectangle(0, 0, 680, 264);
            animationLabel.Bounds = new Rectangle(344, 36, 312, 22);
            strength.Bounds = new Rectangle(344, 66, 312, 30);
            visualPreview.Bounds = new Rectangle(344, 112, 312, 34);
            sounds.Location = Point.Empty; silence.Location = new Point(344, 0);
            salary.Location = sources.Location = Point.Empty;
            salary.Width = sources.Width = 680;
            foreach (Panel section in new[] { salary, sources })
                foreach (Control child in section.Controls)
                { if (child.Left >= 360) child.Left -= 16; if (Object.Equals(child.Tag, "section")) child.Width = section.Width; }

            error = Label(this, "", new Rectangle(20, 406, 450, 34)); error.AutoEllipsis = true;
            save = Action(this, UiText.Get("Сохранить"), new Rectangle(496, 406, 204, 34));
            save.Cursor = Cursors.Hand;
            viewport.TabIndex = tabs.Count; save.TabIndex = tabs.Count + 1;
            save.Click += delegate { Collect(); if (SaveRequested != null) SaveRequested(draft); };
            foreach (Control control in CalendarPanel.Descendants(this)) if (!(control.Parent is NumericUpDown)) bounds[control] = control.Bounds;
            SetDpi(96); Application.AddMessageFilter(this);
        }

        private Button AddShortcutButton(Panel panel, int slot, int top)
        {
            Button button = Action(panel, "", new Rectangle(386, top, 276, 32));
            shortcutButtons[slot] = button;
            button.Click += delegate { recording = slot; button.Text = UiText.Get("Нажмите сочетание…"); };
            button.Leave += delegate { if (recording == slot) EndRecording(); };
            return button;
        }

        private void AddPage(string text, params Panel[] sections)
        {
            int index = pages.Count;
            Panel page = new BufferedPanel { Bounds = new Rectangle(0, 0, 680, 276), Visible = index == 0 };
            content.Controls.Add(page); foreach (Panel section in sections) page.Controls.Add(section); pages.Add(page);
            int left = index == 0 ? 20 : tabs[index - 1].Right;
            Button tab = Action(this, text, new Rectangle(left, 68, TabWidths[index], 32));
            tab.AccessibleRole = AccessibleRole.PageTab; tab.TabIndex = index;
            tab.Click += delegate { ShowPage(index); };
            tabs.Add(tab);
        }

        internal void BeginEdit(AppPreferences value)
        {
            searchRevision++; if (citySearch != null) citySearch.Cancel();
            draft = new JavaScriptSerializer().Deserialize<AppPreferences>(Json.Serialize(value)); draft.Normalize(); loading = true;
            ownWeather.Checked = draft.WeatherEnabled; selectedWeatherCity = draft.WeatherCity; cityResults.Items.Clear(); cityQuery.Text = ""; UpdateSelectedCity();
            cityStatus.Text = draft.WeatherEnabled ? UiText.Get("Выберите город из результатов поиска.") : UiText.Get("Включите «Мини-приложения» Windows.\nКалендарь появится справа от погоды.");
            calendars.Items.Clear(); foreach (CalendarChoice item in draft.Calendars) calendars.Items.Add(item, !draft.DisabledCalendars.Contains(item.Id));
            recording = -1;
            layoutCorrection.Checked = draft.LayoutCorrection;
            shortcutKeys[5] = draft.ScrollScreenshotKey; scrollScreenshot.Checked = draft.ScrollScreenshot;
            shortcutKeys[0] = draft.FullScreenshotKey; shortcutKeys[1] = draft.AreaScreenshotKey; shortcutKeys[2] = draft.QuickScreenshotKey;
            shortcutKeys[3] = draft.CorrectLayoutKey; shortcutKeys[4] = draft.UndoLayoutKey;
            for (int i = 0; i < shortcutKeys.Length; i++) shortcutButtons[i].Text = ScreenshotShortcuts.Format(shortcutKeys[i]);
            fullScreenshot.Checked = draft.FullScreenshot; areaScreenshot.Checked = draft.AreaScreenshot;
            quickScreenshot.Checked = draft.QuickScreenshot; screenshotSound.Checked = draft.ScreenshotSound;
            shutterChoice.SelectedIndex = draft.UseMacScreenshotSound ? 1 : 0; shutterChoice.Enabled = screenshotSound.Checked;
            audio.Checked = draft.SoundEnabled; sound.SelectedIndex = draft.SoundStyle; volume.Value = draft.Volume;
            quiet.Checked = draft.QuietEnabled; from.Value = DateTime.Today.AddMinutes(draft.QuietStart); to.Value = DateTime.Today.AddMinutes(draft.QuietEnd);
            privacy.Checked = draft.PrivateMode; nextTip.Checked = draft.ShowNextTooltip; strength.SelectedIndex = draft.PulseStrength;
            language.SelectedIndex = draft.Language == "en" ? 1 : 0; ReadShellFlags();
            eventTiming.Checked = draft.ReminderTiming == 0; fiveMinutes.Checked = draft.ReminderTiming == 1; twoMinutes.Checked = draft.ReminderTiming == 2; oneMinute.Checked = draft.ReminderTiming == 3;
            paydayEnabled.Checked = draft.PaydayEnabled; frequency.SelectedIndex = draft.PaydayFrequency == 2 ? 1 : 0; firstDay.Value = draft.PaydayFirst; secondDay.Value = draft.PaydaySecond;
            volumeLabel.Text = UiText.Get("Громкость · ") + volume.Value + "%"; error.Text = "";
            loading = false; if (calendars.Items.Count > 0) calendars.SelectedIndex = 0; LoadCalendarColor(); UpdateSalaryPreview(); ShowPage(0);
        }
        internal void ReadShellFlags()
        {
            weatherWidget.Checked = WeatherDateWindow.IsEnabled;
            startup.Checked = ShellIntegration.StartsWithWindows;
        }
        private void UpdateSelectedCity() { selectedCity.Text = UiText.Get("Выбранный город") + "\n" + (selectedWeatherCity == null ? UiText.Get("Город не выбран") : selectedWeatherCity.ToString()); }
        private void UpdateSalaryPreview()
        {
            if (paydayPreview == null) return;
            frequency.Enabled = firstDay.Enabled = paydayEnabled.Checked; secondDay.Enabled = paydayEnabled.Checked && frequency.SelectedIndex == 1;
            DateTime next = PaydaySchedule.Next(DateTime.Today, frequency.SelectedIndex == 1 ? 2 : 1, (int)firstDay.Value, (int)secondDay.Value);
            paydayPreview.Text = UiText.Get("Следующая выплата: ") + next.ToString("d MMMM", DateText.Culture);
        }
        private void LoadCalendarColor()
        {
            loading = true; string code = null; if (draft != null && calendars.SelectedIndex >= 0) draft.CalendarColors.TryGetValue(((CalendarChoice)calendars.SelectedItem).Id, out code);
            int index = Array.IndexOf(colorCodes, code); color.SelectedIndex = index < 0 ? 0 : index; color.Enabled = calendars.SelectedIndex >= 0; loading = false;
        }
        private void Collect()
        {
            draft.DisabledCalendars = calendars.Items.Cast<CalendarChoice>().Where((item, index) => !calendars.GetItemChecked(index)).Select(c => c.Id).ToList();
            draft.LayoutCorrection = layoutCorrection.Checked;
            draft.CorrectLayoutKey = shortcutKeys[3]; draft.UndoLayoutKey = shortcutKeys[4];
            draft.ScrollScreenshotKey = shortcutKeys[5]; draft.ScrollScreenshot = scrollScreenshot.Checked;
            draft.FullScreenshotKey = shortcutKeys[0]; draft.AreaScreenshotKey = shortcutKeys[1]; draft.QuickScreenshotKey = shortcutKeys[2];
            draft.FullScreenshot = fullScreenshot.Checked; draft.AreaScreenshot = areaScreenshot.Checked;
            draft.QuickScreenshot = quickScreenshot.Checked; draft.ScreenshotSound = screenshotSound.Checked;
            draft.UseMacScreenshotSound = shutterChoice.SelectedIndex == 1;
            draft.SoundEnabled = audio.Checked; draft.SoundStyle = sound.SelectedIndex; draft.Volume = volume.Value;
            draft.QuietEnabled = quiet.Checked; draft.QuietStart = from.Value.Hour * 60 + from.Value.Minute; draft.QuietEnd = to.Value.Hour * 60 + to.Value.Minute;
            draft.PrivateMode = privacy.Checked; draft.ShowNextTooltip = nextTip.Checked; draft.PulseStrength = strength.SelectedIndex;
            draft.Language = language.SelectedIndex == 1 ? "en" : "ru"; draft.WeatherWidgetChange = weatherWidget.Checked; draft.StartupChange = startup.Checked;
            draft.WeatherEnabled = ownWeather.Checked; draft.WeatherCity = selectedWeatherCity;
            draft.ReminderTiming = fiveMinutes.Checked ? 1 : twoMinutes.Checked ? 2 : oneMinute.Checked ? 3 : 0;
            draft.PaydayEnabled = paydayEnabled.Checked; draft.PaydayFrequency = frequency.SelectedIndex == 1 ? 2 : 1; draft.PaydayFirst = (int)firstDay.Value; draft.PaydaySecond = (int)secondDay.Value; draft.Normalize();
        }
        internal void ShowError(string message) { error.Text = message; }
        internal void SetCatalog(List<CalendarChoice> values)
        {
            if (draft == null) return; Collect(); draft.Calendars = values; loading = true; calendars.Items.Clear();
            foreach (CalendarChoice item in values) calendars.Items.Add(item, !draft.DisabledCalendars.Contains(item.Id));
            loading = false; if (calendars.Items.Count > 0) calendars.SelectedIndex = 0; LoadCalendarColor();
        }
        internal void ShowPage(int index)
        {
            selectedPage = Math.Max(0, Math.Min(pages.Count - 1, index));
            for (int i = 0; i < pages.Count; i++) pages[i].Visible = i == selectedPage;
            viewport.AutoScrollPosition = Point.Empty; ApplyColors(theme);
        }
        internal void SetDpi(int value, bool? dark = null)
        {
            if (dpi != value)
            {
                int oldDpi = dpi; Point scroll = viewport.AutoScrollPosition; viewport.AutoScrollPosition = Point.Empty;
                Font oldBody = body, oldHeading = heading, oldSection = sectionFont; dpi = value;
                body = new Font("Segoe UI", 9.5f * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
                heading = new Font("Segoe UI", 17 * dpi / 72f, FontStyle.Bold, GraphicsUnit.Pixel);
                sectionFont = new Font("Segoe UI Semibold", 12 * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
                SuspendLayout(); content.SuspendLayout();
                foreach (var pair in bounds)
                {
                    Rectangle r = pair.Value; pair.Key.Bounds = new Rectangle(Scale(r.X), Scale(r.Y), Scale(r.Width), Scale(r.Height));
                    pair.Key.Font = Object.Equals(pair.Key.Tag, "heading") ? heading : Object.Equals(pair.Key.Tag, "section") ? sectionFont : body;
                }
                content.ResumeLayout(); ResumeLayout(); viewport.AutoScrollMinSize = content.Size; LayoutFrame();
                if (oldDpi > 0) viewport.AutoScrollPosition = new Point(0, (int)(-scroll.Y * (double)dpi / oldDpi));
                if (oldBody != null) oldBody.Dispose(); if (oldHeading != null) oldHeading.Dispose(); if (oldSection != null) oldSection.Dispose();
            }
            theme = dark; ApplyColors(dark);
        }
        protected override void OnResize(EventArgs e) { base.OnResize(e); if (viewport != null && dpi > 0) LayoutFrame(); }
        private void LayoutFrame()
        {
            int left = Scale(20), width = Math.Max(1, Width - 2 * left);
            bool wrap = width < Scale(680) - 1;
            for (int i = 0; i < tabs.Count; i++)
            {
                int x = wrap ? left + width * (i % 4) / 4 : i == 0 ? left : tabs[i - 1].Right;
                tabs[i].Bounds = new Rectangle(x, Scale(68 + (wrap ? i / 4 * 32 : 0)),
                    wrap ? width * (i % 4 + 1) / 4 - width * (i % 4) / 4 : Scale(TabWidths[i]), Scale(32));
            }
            int top = Scale(wrap ? 144 : 112);
            viewport.Bounds = new Rectangle(left, top, width, Math.Max(1, Height - top - Scale(72)));
            save.Top = error.Top = Height - Scale(54); save.Left = Width - Scale(224);
            error.Width = Math.Max(0, save.Left - error.Left - Scale(12));
            title.Width = Math.Max(80, Width - Scale(100));
        }
        private int Scale(int value) { return (int)Math.Round(value * dpi / 96.0); }
        private void ApplyColors(bool? dark)
        {
            CalendarPalette palette = CalendarPalette.Create(dark); BackColor = palette.Surface;
            foreach (Control c in CalendarPanel.Descendants(this))
            {
                c.BackColor = c is ComboBox || c is ListBox || c is TextBox || c is NumericUpDown ? palette.EventSurface : palette.Surface; c.ForeColor = palette.Ink;
                if (Object.Equals(c.Tag, "muted")) c.ForeColor = palette.Secondary;
                Button b = c as Button;
                if (b != null)
                {
                    b.FlatAppearance.MouseOverBackColor = palette.Hover;
                    if (b.FlatAppearance.BorderSize > 0) b.FlatAppearance.BorderColor = palette.Rule;
                }
            }
            save.BackColor = palette.Accent;
            save.ForeColor = palette.OnAccent;
            bool lightText = palette.OnAccent.GetBrightness() > 0.5f;
            save.FlatAppearance.MouseOverBackColor = SystemInformation.HighContrast ? palette.Accent :
                (lightText ? Color.FromArgb(168, 30, 42) : Color.FromArgb(255, 112, 122));
            save.FlatAppearance.MouseDownBackColor = SystemInformation.HighContrast ? palette.Accent :
                (lightText ? Color.FromArgb(145, 24, 36) : Color.FromArgb(249, 98, 110));
            error.ForeColor = palette.Accent;
            for (int i = 0; i < tabs.Count; i++)
            {
                tabs[i].BackColor = i == selectedPage ? palette.Hover : palette.Surface;
                tabs[i].ForeColor = i == selectedPage ? palette.Accent : palette.Secondary;
                tabs[i].AccessibleDescription = i == selectedPage ? UiText.Get("Выбрано") : null;
            }
        }
        private Panel Section(string title, Rectangle area)
        { Panel panel = new BufferedPanel { Bounds = area }; content.Controls.Add(panel); Label label = Label(panel, title, new Rectangle(0, 0, area.Width, 28)); label.Tag = "section"; return panel; }
        private static Label Label(Control p, string text, Rectangle r) { Label c = new Label { Text = text, Bounds = r, AutoSize = false }; p.Controls.Add(c); return c; }
        private static Button Action(Control p, string text, Rectangle r) { Button c = new Button { Text = text, Bounds = r, FlatStyle = FlatStyle.Flat }; c.FlatAppearance.BorderSize = 0; p.Controls.Add(c); return c; }
        private static CheckBox Check(Control p, string text, Rectangle r) { CheckBox c = new CheckBox { Text = text, Bounds = r, AutoSize = false }; p.Controls.Add(c); return c; }
        private static RadioButton Option(Control p, string text, Rectangle r) { RadioButton c = new RadioButton { Text = text, Bounds = r, AutoSize = false }; p.Controls.Add(c); return c; }
        private static ComboBox Combo(Control p, Rectangle r, string[] choices) { ComboBox c = new ComboBox { Bounds = r, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat }; c.Items.AddRange(choices); p.Controls.Add(c); return c; }
        private static DateTimePicker Time(Control p, Rectangle r) { DateTimePicker c = new DateTimePicker { Bounds = r, Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true }; p.Controls.Add(c); return c; }
        private static NumericUpDown Day(Control p, Rectangle r) { NumericUpDown c = new NumericUpDown { Bounds = r, Minimum = 1, Maximum = 31 }; p.Controls.Add(c); return c; }
        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg != 0x20a || !Visible || FindForm() == null || GetAncestor(message.HWnd, 2) != FindForm().Handle
                || !viewport.ClientRectangle.Contains(viewport.PointToClient(PointerPosition())) || CalendarPanel.Descendants(this).OfType<ComboBox>().Any(c => c.DroppedDown)) return false;
            ListBox list = CalendarPanel.Descendants(this).OfType<ListBox>().FirstOrDefault(c => c.Visible && c.ClientRectangle.Contains(c.PointToClient(PointerPosition())));
            if (list != null)
            {
                if (message.HWnd == list.Handle) return false;
                SendMessage(list.Handle, message.Msg, message.WParam, message.LParam); return true;
            }
            wheel += (short)(message.WParam.ToInt64() >> 16); int notches = wheel / 120; wheel %= 120;
            int lines = SystemInformation.MouseWheelScrollLines;
            int step = lines < 0 ? viewport.ClientSize.Height - Scale(24) : Scale(16) * Math.Max(0, lines);
            viewport.AutoScrollPosition = new Point(-viewport.AutoScrollPosition.X, Math.Max(0, -viewport.AutoScrollPosition.Y - notches * step)); return true;
        }
        private void EndRecording()
        {
            if (recording < 0) return;
            shortcutButtons[recording].Text = ScreenshotShortcuts.Format(shortcutKeys[recording]);
            recording = -1;
        }

        internal bool CaptureShortcut(int chord)
        {
            if (recording < 0 || !ContainsFocus) return false;
            shortcutKeys[recording] = chord;
            EndRecording();
            error.Text = "";
            return true;
        }

        [DllImport("user32.dll")] private static extern short GetKeyState(int key);
        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (recording >= 0)
            {
                Keys code = key & Keys.KeyCode;
                if (key == Keys.Escape) { EndRecording(); return true; }
                if (key == Keys.Tab || key == (Keys.Shift | Keys.Tab)) EndRecording();
                else
                {
                    if (code == Keys.ControlKey || code == Keys.ShiftKey || code == Keys.Menu || code == Keys.LWin || code == Keys.RWin) return true;
                    int chord = (int)key;
                    if (GetKeyState((int)Keys.LWin) < 0 || GetKeyState((int)Keys.RWin) < 0) chord |= ScreenshotShortcuts.WinModifier;
                    if ((chord & ~255) == 0 && (code < Keys.F1 || code > Keys.F24) && code != Keys.PrintScreen)
                        error.Text = UiText.Get("Добавьте Ctrl, Alt, Shift или Win.");
                    else CaptureShortcut(chord);
                    return true;
                }
            }
            if ((key == Keys.Left || key == Keys.Right) && tabs.Any(tab => tab.Focused))
            {
                ShowPage((selectedPage + (key == Keys.Right ? 1 : tabs.Count - 1)) % tabs.Count);
                tabs[selectedPage].Focus(); return true;
            }
            if (key == Keys.Escape) { if (CloseRequested != null) CloseRequested(this, EventArgs.Empty); return true; }
            return base.ProcessCmdKey(ref msg, key);
        }
        protected override void Dispose(bool disposing)
        { if (disposing) { Application.RemoveMessageFilter(this); if (citySearch != null) { citySearch.Cancel(); citySearch.Dispose(); } if (weatherClient != null) weatherClient.Dispose(); } base.Dispose(disposing); if (disposing) { if (body != null) body.Dispose(); if (heading != null) heading.Dispose(); if (sectionFont != null) sectionFont.Dispose(); } }
        private sealed class BufferedPanel : Panel { internal BufferedPanel() { DoubleBuffered = true; } }
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr parameter, IntPtr position);
    }
}
