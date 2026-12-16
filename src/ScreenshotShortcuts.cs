using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WinCalendar
{
    internal sealed class ScreenshotShortcuts : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, Keys key);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
        private readonly System.Media.SoundPlayer shutter = new System.Media.SoundPlayer(typeof(ScreenshotShortcuts).Assembly.GetManifestResourceStream("shutter.wav"));
        private readonly System.Media.SoundPlayer cameraShutter = new System.Media.SoundPlayer(typeof(ScreenshotShortcuts).Assembly.GetManifestResourceStream("camera-shutter.wav"));
        private bool useMacSound;
        private bool editing;
        private const int CorrectLayout = 6;
        private const int UndoLayout = 7;
        private readonly LayoutCorrection layoutCorrection = new LayoutCorrection();

        private bool soundEnabled;
        // Keep registrations keyed by chord so two modes can exchange shortcuts atomically.
        private readonly Dictionary<int, int> registrations = new Dictionary<int, int>();
        private readonly Dictionary<int, int> modes = new Dictionary<int, int>();
        internal Func<int, bool> CaptureAssignment;
        private Dictionary<int, int> unavailable = new Dictionary<int, int>();
        internal int ConflictPage { get; private set; }
        internal string Warning
        {
            get
            {
                foreach (var entry in unavailable)
                {
                    string suffix = IsLayout(entry.Key) ? Label(" — исправление раскладки отключено", " — layout shortcuts inactive")
                        : Label(" — сочетание занято", " — shortcut unavailable");
                    return Format(entry.Value) + suffix;
                }
                return null;
            }
        }
        private static bool IsLayout(int index) { return index == 3 || index == 4; }
        internal void Restore(AppPreferences preferences) { Apply(preferences, true); }

        internal ScreenshotShortcuts(AppPreferences preferences)
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
            cameraShutter.Load();
            shutter.Load();
            Apply(preferences, true);
        }

        internal string Configure(AppPreferences preferences) { return Apply(preferences, false); }

        private string Apply(AppPreferences preferences, bool startup)
        {
            int[] chords = { preferences.FullScreenshotKey, preferences.AreaScreenshotKey, preferences.QuickScreenshotKey,
                preferences.CorrectLayoutKey, preferences.UndoLayoutKey, preferences.ScrollScreenshotKey };
            bool[] enabled = { preferences.FullScreenshot, preferences.AreaScreenshot, preferences.QuickScreenshot,
                preferences.LayoutCorrection, preferences.LayoutCorrection, preferences.ScrollScreenshot };
            var next = new Dictionary<int, int>();
            var added = new List<int>();
            var failed = new Dictionary<int, int>();
            for (int i = 0; i < chords.Length; i++)
            {
                if (!enabled[i]) continue;
                int chord = chords[i];
                bool duplicate = next.ContainsKey(chord);
                if (!duplicate && (registrations.ContainsKey(chord) || Register(chord, added)))
                    next.Add(chord, 3 + i);
                else
                {
                    int prior;
                    failed[i] = chord;
                    if (startup || (unavailable.TryGetValue(i, out prior) && prior == chord)) continue;
                    ConflictPage = IsLayout(i) ? PreferencesEditor.LayoutPage : PreferencesEditor.ScreenshotsPage;
                    foreach (int key in added) Release(key);
                    return Format(chord) + Label(duplicate ? " — назначено дважды" : " — сочетание занято",
                        duplicate ? " — assigned twice" : " — shortcut unavailable");
                }
            }
            unavailable = failed;
            foreach (int index in failed.Keys)
            {
                ConflictPage = IsLayout(index) ? PreferencesEditor.LayoutPage : PreferencesEditor.ScreenshotsPage;
                break;
            }
            bool hasLayout = next.ContainsValue(CorrectLayout) && next.ContainsValue(UndoLayout);
            if (!hasLayout)
            {
                if (next.ContainsValue(CorrectLayout)) next.Remove(preferences.CorrectLayoutKey);
                if (next.ContainsValue(UndoLayout)) next.Remove(preferences.UndoLayoutKey);
            }
            layoutCorrection.SetEnabled(hasLayout);
            foreach (int key in new List<int>(registrations.Keys))
                if (!next.ContainsKey(key)) Release(key);
            modes.Clear();
            foreach (var entry in next) modes[registrations[entry.Key]] = entry.Value;
            useMacSound = preferences.UseMacScreenshotSound;
            soundEnabled = preferences.ScreenshotSound;
            return null;
        }

        internal const int WinModifier = 0x80000;
        internal static string Format(int chord)
        {
            Keys key = (Keys)(chord & 255);
            string keyName = key == Keys.Left ? "←" : key == Keys.Right ? "→" :
                key >= Keys.D0 && key <= Keys.D9 ? ((int)key - (int)Keys.D0).ToString() : key.ToString();
            return ((chord & (int)Keys.Control) != 0 ? "Ctrl + " : "")
                + ((chord & (int)Keys.Alt) != 0 ? "Alt + " : "")
                + ((chord & (int)Keys.Shift) != 0 ? "Shift + " : "")
                + ((chord & WinModifier) != 0 ? "Win + " : "")
                + keyName;
        }

        private bool Register(int chord, List<int> added)
        {
            uint modifiers = 0x4000;
            if ((chord & (int)Keys.Alt) != 0) modifiers |= 1;
            if ((chord & (int)Keys.Control) != 0) modifiers |= 2;
            if ((chord & (int)Keys.Shift) != 0) modifiers |= 4;
            if ((chord & WinModifier) != 0) modifiers |= 8;
            int id = 1;
            while (registrations.ContainsValue(id)) id++;
            if (!RegisterHotKey(Handle, id, modifiers, (Keys)(chord & 255))) return false;
            registrations.Add(chord, id);
            added.Add(chord);
            return true;
        }

        private void Release(int chord)
        {
            UnregisterHotKey(Handle, registrations[chord]);
            registrations.Remove(chord);
        }

        internal static string Label(string ru, string en) { return UiText.English ? en : ru; }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg != 0x0312) { base.WndProc(ref message); return; }
            int id = message.WParam.ToInt32(), mode;
            if (!modes.TryGetValue(id, out mode)) return;
            if (CaptureAssignment != null)
                foreach (var pair in registrations)
                    if (pair.Value == id && CaptureAssignment(pair.Key)) return;
            if (editing) return;
            if (mode == CorrectLayout || mode == UndoLayout)
            {
                layoutCorrection.Enqueue(mode == UndoLayout);
                return;
            }
            editing = true;
            if (mode == 8) { CaptureScrollingPage(); return; }
            try
            {
                if (mode == 3) PlayShutter();
                Rectangle desktop = SystemInformation.VirtualScreen;
                using (Bitmap screen = new Bitmap(desktop.Width, desktop.Height))
                {
                    using (Graphics g = Graphics.FromImage(screen))
                        g.CopyFromScreen(desktop.Location, Point.Empty, desktop.Size);
                    Rectangle area = new Rectangle(Point.Empty, screen.Size);
                    if (mode == 4 || mode == 5)
                    {
                        using (RegionPicker picker = new RegionPicker(screen, desktop, PlayShutter))
                        {
                            if (picker.ShowDialog() != DialogResult.OK) return;
                            area = picker.Selection;
                        }
                    }
                    using (Bitmap crop = screen.Clone(area, PixelFormat.Format32bppArgb))
                    {
                        if (mode == 5) Clipboard.SetImage(crop);
                        if (mode != 5)
                            using (ScreenshotEditor editor = new ScreenshotEditor(crop))
                                editor.ShowDialog();
                    }
                }
            }
            catch (Exception error) { MessageBox.Show(error.Message, Label("Снимок экрана", "Screenshot")); }
            finally { editing = false; }
        }

        private async void CaptureScrollingPage()
        {
            try
            {
                using (Bitmap page = await ScrollingPage.Capture())
                {
                    if (page == null) return;
                    PlayShutter();
                    using (ScreenshotEditor editor = new ScreenshotEditor(page)) editor.ShowDialog();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { MessageBox.Show(error.Message, UiText.Get("Страница с прокруткой")); }
            finally { editing = false; }
        }

        private void PlayShutter()
        {
            if (!soundEnabled) return;
            try { (useMacSound ? shutter : cameraShutter).Play(); }
            catch (System.InvalidOperationException) { }
        }

        public void Dispose() { layoutCorrection.Dispose(); foreach (int id in registrations.Values) UnregisterHotKey(Handle, id); DestroyHandle(); shutter.Dispose(); cameraShutter.Dispose(); }
        internal static Rectangle Between(Point a, Point b)
        {
            return Rectangle.FromLTRB(Math.Min(a.X,b.X), Math.Min(a.Y,b.Y), Math.Max(a.X,b.X), Math.Max(a.Y,b.Y));
        }
    }

    internal sealed class RegionPicker : Form
    {
        private readonly Bitmap screen;
        private readonly Action onSelected;
        private Point start;
        private bool selecting;
        internal Rectangle Selection { get; private set; }

        internal RegionPicker(Bitmap image, Rectangle desktop, Action onSelected)
        {
            this.onSelected = onSelected;
            screen = image;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = desktop;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            TopMost = true;
            KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(screen, 0, 0);
            using (Brush shade = new SolidBrush(Color.FromArgb(90, Color.Black)))
                e.Graphics.FillRectangle(shade, ClientRectangle);
            if (Selection.Width == 0 || Selection.Height == 0) return;
            e.Graphics.DrawImage(screen, Selection, Selection, GraphicsUnit.Pixel);
            e.Graphics.DrawRectangle(Pens.White, Selection);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Selection = Rectangle.Empty; start = e.Location; Capture = true; selecting = Capture;
            }
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (selecting && !Capture) { selecting = false; Selection = Rectangle.Empty; Invalidate(); }
        }
        private void SelectTo(Point p)
        {
            Selection = ScreenshotShortcuts.Between(start, new Point(Math.Max(0, Math.Min(screen.Width,p.X)), Math.Max(0,Math.Min(screen.Height,p.Y))));
            Invalidate();
        }
        protected override void OnMouseMove(MouseEventArgs e) { if (selecting && Capture && e.Button == MouseButtons.Left) SelectTo(e.Location); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !selecting || !Capture) return;
            selecting = false;
            SelectTo(e.Location);
            Capture = false;
            if (Selection.Width > 0 && Selection.Height > 0)
            {
                onSelected();
                DialogResult = DialogResult.OK;
            }
        }
    }

    internal sealed class ScreenshotEditor : Form
    {
        private sealed class Mark { internal bool Arrow; internal Point A, B; }
        private readonly List<Mark> marks = new List<Mark>();
        private readonly Bitmap original;
        private Mark pending;
        private readonly PictureBox canvas = new PictureBox();
        private readonly ToolStrip tools = new ToolStrip();
        private readonly ToolStripButton arrow, frame;
        private static string L(string ru, string en) { return ScreenshotShortcuts.Label(ru,en); }

        internal ScreenshotEditor(Bitmap image)
        {
            original = image;
            Shown += delegate { Export(true, false); };
            Text = L("Снимок экрана", "Screenshot");
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(980,680);
            KeyPreview = true;
            arrow = Button(L("Стрелка","Arrow"), delegate { SetMode(true); });
            frame = Button(L("Рамка","Rectangle"), delegate { SetMode(false); });
            SetMode(true);
            Button(L("Отменить","Undo"), delegate { Undo(); });
            Button(L("Копировать","Copy"), delegate { Export(true); });
            Button(L("Сохранить PNG…","Save PNG…"), delegate { Export(false); });
            canvas.Dock = DockStyle.Fill;
            canvas.BackColor = Color.FromArgb(36,36,36);
            canvas.Cursor = Cursors.Cross;
            canvas.Paint += PaintCanvas;
            canvas.Resize += delegate { canvas.Invalidate(); };
            canvas.MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left || !Preview.Contains(e.Location)) return;
                Point p = Pixel(e.Location);
                pending = new Mark { Arrow = arrow.Checked, A = p, B = p };
                canvas.Capture = true;
            };
            canvas.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (pending != null) { pending.B = Pixel(e.Location); canvas.Invalidate(); }
            };
            canvas.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (pending == null || e.Button != MouseButtons.Left) return;
                pending.B = Pixel(e.Location);
                bool added = pending.A != pending.B;
                if (added) marks.Add(pending);
                pending = null;
                canvas.Capture = false;
                canvas.Invalidate();
                if (added) Export(true, false);
            };
            canvas.MouseCaptureChanged += delegate { if (!canvas.Capture) { pending = null; canvas.Invalidate(); } };
            Controls.Add(canvas);
            Controls.Add(tools);
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) Close();
                else if (e.Control && e.KeyCode == Keys.Z) Undo();
                else if (e.Control && e.KeyCode == Keys.S) Export(false);
                else if (e.Control && e.KeyCode == Keys.C) Export(true);
            };
        }
        private ToolStripButton Button(string label, EventHandler click)
        {
            ToolStripButton button = new ToolStripButton(label, null, click);
            tools.Items.Add(button);
            return button;
        }
        private void SetMode(bool useArrow) { arrow.Checked = useArrow; frame.Checked = !useArrow; }
        private void Undo()
        {
            if (marks.Count == 0) return;
            marks.RemoveAt(marks.Count - 1);
            canvas.Invalidate();
            Export(true, false);
        }
        private Rectangle Preview
        {
            get
            {
                double scale = Math.Min(1, Math.Min((double)canvas.Width / original.Width, (double)canvas.Height / original.Height));
                int w = Math.Max(1,(int)(original.Width * scale)), h = Math.Max(1,(int)(original.Height * scale));
                return new Rectangle((canvas.Width-w)/2,(canvas.Height-h)/2,w,h);
            }
        }
        private Point Pixel(Point p)
        {
            Rectangle r = Preview;
            return new Point(Math.Max(0, Math.Min(original.Width-1,(int)((p.X-r.X)*(double)original.Width/r.Width))),
                Math.Max(0, Math.Min(original.Height-1,(int)((p.Y-r.Y)*(double)original.Height/r.Height))));
        }
        private void PaintCanvas(object sender, PaintEventArgs e)
        {
            Rectangle r = Preview;
            e.Graphics.TranslateTransform(r.X,r.Y);
            e.Graphics.ScaleTransform((float)r.Width/original.Width,(float)r.Height/original.Height);
            e.Graphics.SetClip(new Rectangle(Point.Empty, original.Size));
            Draw(e.Graphics);
        }
        private void Draw(Graphics g)
        {
            g.DrawImage(original,new Rectangle(Point.Empty,original.Size),0,0,original.Width,original.Height,GraphicsUnit.Pixel);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen pen = new Pen(Color.FromArgb(235,55,45), 4))
            using (AdjustableArrowCap cap = new AdjustableArrowCap(4,5))
            {
                foreach (Mark mark in marks) DrawMark(g,pen,cap,mark);
                if (pending != null) DrawMark(g,pen,cap,pending);
            }
        }
        private static void DrawMark(Graphics g, Pen pen, AdjustableArrowCap cap, Mark mark)
        {
            if (mark.Arrow) { pen.CustomEndCap = cap; g.DrawLine(pen,mark.A,mark.B); }
            else { pen.EndCap = LineCap.Flat; g.DrawRectangle(pen,ScreenshotShortcuts.Between(mark.A,mark.B)); }
        }
        private void Export(bool copy, bool closeAfter = true)
        {
            try
            {
                using (Bitmap result = new Bitmap(original.Width, original.Height))
                {
                    using (Graphics g = Graphics.FromImage(result)) Draw(g);
                    if (copy) Clipboard.SetImage(result);
                    else using (SaveFileDialog dialog = new SaveFileDialog())
                    {
                        dialog.Filter = "PNG (*.png)|*.png";
                        dialog.FileName = "Screenshot " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
                        if (dialog.ShowDialog(this) != DialogResult.OK) return;
                        result.Save(dialog.FileName, ImageFormat.Png);
                    }
                }
                if (closeAfter) Close();
            }
            catch (Exception error) { MessageBox.Show(this,error.Message,Text); }
        }
    }
}
