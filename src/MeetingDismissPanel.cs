using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace WinCalendar
{
    // Confirmation reuses the existing tool window, avoiding nested modal focus.
    internal sealed class MeetingDismissPanel : UserControl
    {
        private readonly Dictionary<Control, Rectangle> bounds = new Dictionary<Control, Rectangle>();
        private readonly Dictionary<Control, float> sizes = new Dictionary<Control, float>();
        private readonly List<Font> fonts = new List<Font>();
        private readonly Label eventTitle, details, explanation, error;
        internal readonly CheckBox Notify;
        internal readonly Button Confirm, Cancel, Login;
        internal event Action ConfirmRequested, CancelRequested, LoginRequested;
        internal CalendarEvent Meeting { get; private set; }
        internal bool Busy { get; private set; }
        private bool responseAllowed;
        private int layoutDpi;
        internal string ErrorText { get { return error.Text; } }

        internal MeetingDismissPanel()
        {
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(688, 380);
            Add(new Label { Text = UiText.Get("Убрать встречу?"), Font = new Font("Segoe UI", 16, FontStyle.Bold) }, new Rectangle(24, 22, 580, 34));
            var close = new CalendarSymbolButton { IsClose = true, AccessibleName = UiText.Get("Отмена") };
            Add(close, new Rectangle(632, 20, 32, 32));
            close.Click += delegate { if (!Busy && CancelRequested != null) CancelRequested(); };
            eventTitle = new Label { AutoEllipsis = true, Font = new Font("Segoe UI", 12, FontStyle.Bold) };
            Add(eventTitle, new Rectangle(24, 76, 640, 48));
            details = new Label(); Add(details, new Rectangle(24, 128, 640, 24));
            Add(new Label { Text = UiText.Get("Встреча исчезнет из WinCalendar. Напоминаний о ней больше не будет.\nДля повторяющихся встреч — только выбранное событие.") }, new Rectangle(24, 164, 640, 48));
            Notify = new MeetingResponseCheckBox { Text = UiText.Get("Сообщить организатору: «Не приду»"), AccessibleName = UiText.Get("Сообщить организатору: «Не приду»") };
            Add(Notify, new Rectangle(24, 214, 640, 28));
            explanation = new Label(); Add(explanation, new Rectangle(24, 247, 640, 24));
            Login = new Button { Text = UiText.Get("Разрешить ответы Google"), FlatStyle = FlatStyle.Flat };
            Add(Login, new Rectangle(24, 280, 240, 32));
            Login.Click += delegate { if (!Busy && LoginRequested != null) LoginRequested(); };
            error = new Label(); Add(error, new Rectangle(280, 278, 384, 40));
            Cancel = new Button { Text = UiText.Get("Отмена"), FlatStyle = FlatStyle.Flat };
            Add(Cancel, new Rectangle(384, 326, 120, 34));
            Cancel.Click += delegate { if (!Busy && CancelRequested != null) CancelRequested(); };
            Confirm = new Button { Text = UiText.Get("Убрать встречу"), FlatStyle = FlatStyle.Flat };
            Add(Confirm, new Rectangle(516, 326, 148, 34));
            Confirm.Click += delegate { if (!Busy && ConfirmRequested != null) ConfirmRequested(); };
            SetDpi(96, null);
        }

        private void Add(Control control, Rectangle rectangle)
        {
            if (!(control is Label && control.Font.Bold)) control.Font = new Font("Segoe UI", 9.5f);
            control.Bounds = rectangle; Controls.Add(control);
            bounds.Add(control, rectangle); sizes.Add(control, control.Font.SizeInPoints); fonts.Add(control.Font);
            control.TabIndex = Controls.Count;
        }

        internal void Begin(CalendarEvent meeting, AppPreferences preferences, bool canRespond)
        {
            Meeting = meeting;
            eventTitle.Text = preferences.PrivateMode ? UiText.Get("Занято") : meeting.Title;
            details.Text = meeting.ReminderStart.ToLocalTime().ToString("d MMMM, HH:mm", DateText.Culture);
            responseAllowed = meeting.CanDecline && canRespond;
            Notify.Enabled = responseAllowed;
            Notify.Checked = Notify.Enabled;
            Login.Visible = meeting.CanDecline && !canRespond;
            explanation.Text = !meeting.CanDecline ? UiText.Get("Вы не приглашённый участник в основном календаре. Скрытие будет локальным.")
                : !canRespond ? UiText.Get("Для отправки ответа нужно разрешение Google. Можно просто скрыть встречу.")
                : UiText.Get("Google получит отказ от участия. Событие у других участников сохранится.");
            error.Text = ""; SetBusy(false);
            Cancel.Select();
        }

        internal void SetBusy(bool busy)
        {
            Busy = busy; Confirm.Enabled = Cancel.Enabled = Login.Enabled = !busy;
            Notify.Enabled = !busy && responseAllowed;
            Confirm.Text = UiText.Get(busy ? "Отправка…" : "Убрать встречу");
        }
        internal void ShowError(string message) { error.Text = message; }

        internal void SetDpi(int dpi, bool? dark)
        {
            CalendarPalette palette = CalendarPalette.Create(dark);
            BackColor = palette.Surface; ForeColor = palette.Ink;
            Font[] old = layoutDpi != dpi ? fonts.ToArray() : new Font[0];
            if (layoutDpi != dpi) fonts.Clear();
            foreach (Control control in Controls)
            {
                Rectangle b = bounds[control];
                control.Bounds = new Rectangle(b.X * dpi / 96, b.Y * dpi / 96, b.Width * dpi / 96, b.Height * dpi / 96);
                if (layoutDpi != dpi)
                {
                    var font = new Font("Segoe UI", sizes[control] * dpi / 72f, control.Font.Style, GraphicsUnit.Pixel);
                    control.Font = font; fonts.Add(font);
                }
                control.BackColor = palette.Surface; control.ForeColor = control == details || control == explanation ? palette.Secondary : palette.Ink;
                Button button = control as Button;
                if (button != null) { button.FlatAppearance.BorderColor = palette.Rule; button.FlatAppearance.MouseOverBackColor = palette.Hover; }
                CalendarSymbolButton symbol = control as CalendarSymbolButton;
                if (symbol != null) symbol.Palette = palette;
                MeetingResponseCheckBox response = control as MeetingResponseCheckBox;
                if (response != null) response.Palette = palette;
            }
            foreach (Font font in old) font.Dispose();
            layoutDpi = dpi;
            Confirm.BackColor = palette.Accent; Confirm.ForeColor = palette.OnAccent;
            Confirm.FlatAppearance.MouseOverBackColor = palette.Accent;
            error.ForeColor = palette.Accent;
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keys)
        {
            if (keys == Keys.Escape) { if (!Busy && CancelRequested != null) CancelRequested(); return true; }
            return base.ProcessCmdKey(ref message, keys);
        }
        protected override void Dispose(bool disposing)
        { base.Dispose(disposing); if (disposing) foreach (Font font in fonts) font.Dispose(); }
    }

    internal sealed class MeetingResponseCheckBox : CheckBox
    {
        internal CalendarPalette Palette;
        internal MeetingResponseCheckBox()
        { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); }
        protected override void OnPaint(PaintEventArgs args)
        {
            if (Palette == null) return;
            args.Graphics.Clear(Palette.Surface);
            var state = !Enabled ? System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedDisabled
                : Checked ? System.Windows.Forms.VisualStyles.CheckBoxState.CheckedNormal : System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedNormal;
            Size glyph = CheckBoxRenderer.GetGlyphSize(args.Graphics, state);
            Point origin = new Point(0, (Height - glyph.Height) / 2);
            CheckBoxRenderer.DrawCheckBox(args.Graphics, origin, state);
            Rectangle text = new Rectangle(glyph.Width + Height / 4, 0, Width - glyph.Width - Height / 4, Height);
            TextRenderer.DrawText(args.Graphics, Text, Font, text, Enabled ? Palette.Ink : Palette.Secondary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(args.Graphics, text, Palette.Ink, Palette.Surface);
        }
    }
}
