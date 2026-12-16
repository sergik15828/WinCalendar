using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WinCalendar
{
    // Fade the live window in after laying it out at its final bounds.
    internal sealed class FlyoutReveal : IDisposable
    {
        private readonly Form window;
        private Run active;
        internal bool Enabled;
        internal Func<bool> MotionAllowed = SystemMotionAllowed;
        internal byte Alpha { get; private set; }
        internal bool Running { get { return active != null; } }
        internal event Action<Rectangle, byte> FramePresented;
        internal const int Duration = 200;

        internal FlyoutReveal(Form owner) { window = owner; Alpha = 255; }

        internal static bool SystemMotionAllowed()
        {
            int enabled;
            return !SystemInformation.HighContrast && SystemParametersInfo(0x1042, 0, out enabled, 0) && enabled != 0;
        }

        internal void Show(Rectangle target)
        {
            Cancel();
            window.Bounds = target;
            if (window.Visible || !Enabled || !MotionAllowed())
            {
                SetAlpha(255);
                if (!window.Visible) window.Show();
                return;
            }
            // Prepare the live controls before the first composited frame.
            if (!SetAlpha(0)) { SetAlpha(255); window.Show(); return; }
            window.Show();
            RedrawWindow(window.Handle, IntPtr.Zero, IntPtr.Zero, 0x181);
            // A completely transparent layered HWND can lose foreground
            // eligibility. Keep the focused window at the minimum alpha.
            if (!SetAlpha(1)) { Finish(); return; }
            Run run = new Run { Clock = Stopwatch.StartNew() };
            active = run;
            Task.Run(delegate { Pump(run); });
        }

        private void Pump(Run run)
        {
            // A per-animation high-resolution timer avoids changing Windows'
            // global timer resolution. At most one UI callback may be pending.
            IntPtr timer = CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x1f0003);
            try
            {
                long due = -80000;
                if (timer != IntPtr.Zero && !SetWaitableTimer(timer, ref due, 8, IntPtr.Zero, IntPtr.Zero, false))
                { CloseHandle(timer); timer = IntPtr.Zero; }
                while (!run.Cancelled)
                {
                    if (Interlocked.CompareExchange(ref run.Queued, 1, 0) == 0)
                    {
                        try { window.BeginInvoke(new Action(delegate { Interlocked.Exchange(ref run.Queued, 0); Present(run); })); }
                        catch (InvalidOperationException) { break; }
                    }
                    if (timer == IntPtr.Zero) Thread.Sleep(8);
                    else if (WaitForSingleObject(timer, 50) != 0) { CloseHandle(timer); timer = IntPtr.Zero; }
                }
            }
            finally { run.Cancelled = true; if (timer != IntPtr.Zero) CloseHandle(timer); }
        }

        private void Present(Run run)
        {
            if (run.Cancelled || active != run || window.IsDisposed || !window.Visible) return;
            double t = Math.Min(1, run.Clock.Elapsed.TotalMilliseconds / Duration);
            byte alpha = (byte)Math.Round(1 + 254 * (1 - (1 - t) * (1 - t)));
            if (!SetAlpha(alpha)) { Finish(); return; }
            if (FramePresented != null) FramePresented(window.Bounds, alpha);
            if (t >= 1 && active == run) Finish();
        }

        private bool SetAlpha(byte value)
        { Alpha = value; return SetLayeredWindowAttributes(window.Handle, 0, value, 2); }

        internal void Finish()
        {
            Cancel();
            if (!window.IsDisposed && window.IsHandleCreated)
                SetAlpha(255);
        }
        internal void Cancel() { if (active != null) active.Cancelled = true; active = null; }
        public void Dispose() { Cancel(); }
        private sealed class Run
        {
            internal Stopwatch Clock;
            internal volatile bool Cancelled;
            internal int Queued;
        }

        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr handle, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr handle, IntPtr rect, IntPtr region, uint flags);
        [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr completion, IntPtr argument, bool resume);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    }
}
