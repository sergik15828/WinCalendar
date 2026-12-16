using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

namespace WinCalendar
{
    internal sealed class LayoutCorrection : IDisposable
    {
        internal const int CorrectChord = (int)(Keys.Control | Keys.Shift | Keys.Left);
        internal const int UndoChord = (int)(Keys.Control | Keys.Shift | Keys.Right);
        private const int TextLimit = 256;
        private const int ContextLimit = 32;
        private const int SelectionAttempts = 24;
        private const string EnglishKeys = "`1234567890-=qwertyuiop[]\\asdfghjkl;'zxcvbnm,./"
            + "~!@#$%^&*()_+QWERTYUIOP{}|ASDFGHJKL:\"ZXCVBNM<>?";
        private const string RussianKeys = "ё1234567890-=йцукенгшщзхъ\\фывапролджэячсмитьбю."
            + "Ё!\"№;%:?*()_+ЙЦУКЕНГШЩЗХЪ/ФЫВАПРОЛДЖЭЯЧСМИТЬБЮ,";

        private sealed class Edit
        {
            internal string Original, Corrected, Gap, PreviousPrefix;
        }

        private enum InputMethod { EditControl, Chromium, Qt, KeyboardEvents }

        // Requests are queued on the message thread. All UI Automation calls and undo state
        // belong to the serial worker so cross-process providers cannot stall the calendar.
        private readonly Stack<Edit> history = new Stack<Edit>();
        private readonly Queue<Action> waitingForModifiers = new Queue<Action>();
        private readonly System.Windows.Forms.Timer releaseTimer = new System.Windows.Forms.Timer { Interval = 15 };
        private Task worker = Task.FromResult(0);
        private bool enabled;
        private int revision, pending;
        private int historyRevision;
        private AutomationElement editor;
        private string precedingBoundary, followingCaret;

        internal LayoutCorrection()
        {
            releaseTimer.Tick += delegate
            {
                if (!MenuModifierHeld())
                    while (waitingForModifiers.Count != 0)
                        waitingForModifiers.Dequeue()();
                if (waitingForModifiers.Count == 0) releaseTimer.Stop();
            };
        }

        internal void SetEnabled(bool value)
        {
            if (enabled == value) return;
            enabled = value;
            releaseTimer.Stop();
            Interlocked.Add(ref pending, -waitingForModifiers.Count);
            waitingForModifiers.Clear();
            Interlocked.Increment(ref revision);
            worker = worker.ContinueWith(delegate { Reset(); }, TaskScheduler.Default);
        }

        internal void Enqueue(bool undo)
        {
            if (!enabled || Volatile.Read(ref pending) >= 16) return;
            IntPtr focus = FocusWindow();
            if (focus == IntPtr.Zero) return;
            int request = Volatile.Read(ref revision);
            InputMethod input = GetInputMethod(focus);
            Interlocked.Increment(ref pending);
            Action queue = delegate
            {
                worker = worker.ContinueWith(delegate
                {
                    try { Apply(request, focus, undo, input); }
                    catch (ElementNotAvailableException) { }
                    catch (InvalidOperationException) { }
                    catch (COMException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (ArgumentException) { }
                    finally { Interlocked.Decrement(ref pending); }
                }, TaskScheduler.Default);
            };
            if (waitingForModifiers.Count != 0 || MustWaitForModifiers(input))
            {
                waitingForModifiers.Enqueue(queue);
                releaseTimer.Start();
            }
            else queue();
        }

        public void Dispose()
        {
            SetEnabled(false);
            releaseTimer.Dispose();
        }

        private void Reset()
        {
            history.Clear();
            editor = null;
            precedingBoundary = followingCaret = null;
        }

        private void Apply(int request, IntPtr focus, bool undo, InputMethod input)
        {
            if (!IsCurrent(request, focus)) return;
            AutomationElement target = AutomationElement.FocusedElement;
            object pattern;
            // Menus can briefly own the focus between presses. Resume only after
            // the editor and its text context have been checked again.
            if (target == null || target.Current.IsPassword || !target.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return;

            TextPattern text = (TextPattern)pattern;
            TextPatternRange caret = Selection(text);
            if (caret == null || caret.CompareEndpoints(TextPatternRangeEndpoint.Start, caret, TextPatternRangeEndpoint.End) != 0)
                return;
            if (editor == null || editor != target || historyRevision != request)
                Reset();

            string suffix = String.Concat(history.Select(item => item.Corrected + item.Gap));
            TextPatternRange range = caret.Clone();
            if (suffix.Length != 0)
            {
                range = BoundaryBeforeSuffix(caret, suffix);
                if (range == null || ContextAt(range, true) != precedingBoundary || ContextAt(caret, false) != followingCaret)
                {
                    Reset();
                    suffix = "";
                    range = caret.Clone();
                }
            }

            Edit edit;
            string tail;
            if (undo)
            {
                if (history.Count == 0) return;
                edit = history.Peek();
                range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, edit.Corrected.Length);
                tail = suffix.Substring(edit.Corrected.Length);
            }
            else
            {
                TextPatternRange boundary = range.Clone();
                range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -TextLimit);
                string original, corrected, gap;
                if (!TryPreviousWord(range.GetText(TextLimit + 1), out original, out corrected, out gap)) return;
                range = boundary;
                range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -(original.Length + gap.Length));
                range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, -gap.Length);
                edit = new Edit { Original = original, Corrected = corrected, Gap = gap, PreviousPrefix = precedingBoundary };
                tail = gap + suffix;
            }

            string selectedText = undo ? edit.Corrected : edit.Original;
            if (range.GetText(TextLimit) != selectedText) return;
            string replacement = undo ? edit.Original : edit.Corrected;
            object readOnly = range.GetAttributeValue(TextPattern.IsReadOnlyAttribute);
            if (!(readOnly is bool) || (bool)readOnly || !IsCurrent(request, focus, target) || MustWaitForModifiers(input))
                return;
            TextPatternRange before = Selection(text);
            if (before == null || !before.Compare(caret)) return;

            string nextPrefix = edit.PreviousPrefix;
            if (!undo)
            {
                TextPatternRange start = range.Clone();
                start.MoveEndpointByRange(TextPatternRangeEndpoint.End, start, TextPatternRangeEndpoint.Start);
                nextPrefix = ContextAt(start, true);
            }
            string rightContext = history.Count == 0 ? ContextAt(caret, false) : followingCaret;
            range.Select();
            if (!WaitForSelection(text, request, focus, range, selectedText))
            {
                if (IsCurrent(request, focus, target))
                {
                    TextPatternRange remaining = Selection(text);
                    if (remaining != null && SameSpan(remaining, range)) caret.Select();
                }
                return;
            }
            bool caretRestored;
            if (!ReplaceSelection(request, focus, target, input, selectedText.Length, replacement, tail.Length, out caretRestored))
            {
                if (IsCurrent(request, focus, target)) caret.Select();
                return;
            }

            TextPatternRange position = FindReplacement(text, request, focus, replacement, tail, caretRestored);
            if (position == null && !caretRestored && IsCurrent(request, focus, target)
                && BoundaryBeforeSuffix(caret, replacement + tail) != null)
                position = caret;
            if (position == null)
            {
                if (IsCurrent(request, focus, target))
                {
                    TextPatternRange remaining = Selection(text);
                    if (remaining != null && remaining.Compare(range) && remaining.GetText(TextLimit) == selectedText)
                        caret.Select();
                }
                return;
            }

            if (!caretRestored)
            {
                if (!IsCurrent(request, focus, target)) return;
                position.Select();
                if (!WaitForSelection(text, request, focus, position, ""))
                    return;
            }
            if (undo) history.Pop();
            else history.Push(edit);

            // A browser can recreate the text node with the same contents and caret between
            // keystrokes. Keep text around the correction sequence instead of its live UIA range.
            if (history.Count == 0) { Reset(); return; }
            precedingBoundary = nextPrefix;
            followingCaret = rightContext;
            editor = target;
            historyRevision = request;
        }

        private static TextPatternRange BoundaryBeforeSuffix(TextPatternRange caret, string suffix)
        {
            if (caret == null || caret.CompareEndpoints(TextPatternRangeEndpoint.Start, caret, TextPatternRangeEndpoint.End) != 0)
                return null;
            TextPatternRange range = caret.Clone();
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -suffix.Length);
            if (range.GetText(suffix.Length + 1) != suffix) return null;
            range.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
            return range;
        }

        private static string ContextAt(TextPatternRange position, bool before)
        {
            TextPatternRange context = position.Clone();
            context.MoveEndpointByUnit(before ? TextPatternRangeEndpoint.Start : TextPatternRangeEndpoint.End,
                TextUnit.Character, before ? -ContextLimit : ContextLimit);
            return context.GetText(-1);
        }

        private bool IsCurrent(int request, IntPtr focus, AutomationElement target = null)
        {
            return request == Volatile.Read(ref revision) && FocusWindow() == focus
                && (target == null || target == AutomationElement.FocusedElement);
        }

        private static TextPatternRange Selection(TextPattern text)
        {
            TextPatternRange[] ranges = text.GetSelection();
            return ranges != null && ranges.Length == 1 ? ranges[0] : null;
        }

        private static bool SameSpan(TextPatternRange a, TextPatternRange b)
        {
            return a.CompareEndpoints(TextPatternRangeEndpoint.Start, b, TextPatternRangeEndpoint.Start) == 0
                && a.CompareEndpoints(TextPatternRangeEndpoint.End, b, TextPatternRangeEndpoint.End) == 0;
        }

        private bool WaitForSelection(TextPattern text, int request, IntPtr focus,
            TextPatternRange expected, string contents)
        {
            for (int attempt = 0; attempt < SelectionAttempts && IsCurrent(request, focus); attempt++)
            {
                TextPatternRange range = Selection(text);
                if (range != null && SameSpan(range, expected) && range.GetText(TextLimit) == contents)
                    return true;
                // Browser providers can forward Select to a separate renderer process.
                Thread.Sleep(15);
            }
            return false;
        }

        private TextPatternRange FindReplacement(TextPattern text, int request, IntPtr focus,
            string replacement, string tail, bool caretRestored)
        {
            for (int attempt = 0; attempt < SelectionAttempts; attempt++)
            {
                // Give the editor time to process the queued keystrokes before querying its selection.
                if (attempt != 0) Thread.Sleep(15);
                if (!IsCurrent(request, focus)) return null;
                TextPatternRange range = Selection(text);
                if (range != null && range.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) == 0)
                {
                    int left = replacement.Length + (caretRestored ? tail.Length : 0);
                    range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -left);
                    if (!caretRestored)
                        range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, tail.Length);
                    if (range.GetText(replacement.Length + tail.Length + 1) != replacement + tail) continue;
                    range.MoveEndpointByRange(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End);
                    return range;
                }
            }
            return null;
        }

        internal static bool TryPreviousWord(string text, out string original, out string corrected, out string gap)
        {
            original = corrected = gap = null;
            int end = text.Length;
            while (end > 0 && (text[end - 1] == ' ' || text[end - 1] == '\t')) end--;
            int start = end;
            while (start > 0 && !Char.IsWhiteSpace(text[start - 1])) start--;
            int length = end - start;
            if (length == 0 || text.Length >= TextLimit && start == 0) return false;

            original = text.Substring(start, length);
            string from = ContainsRussian(original) ? RussianKeys : EnglishKeys;
            string to = from == RussianKeys ? EnglishKeys : RussianKeys;
            bool hasLetter = false;
            char[] result = original.ToCharArray();
            for (int i = 0; i < result.Length; i++)
            {
                char c = result[i];
                int key = from.IndexOf(c);
                if (Char.IsLetter(c))
                {
                    if (key < 0) return false;
                    hasLetter = true;
                }
                if (key >= 0) result[i] = to[key];
            }
            if (!hasLetter) return false;
            corrected = new string(result);
            gap = text.Substring(end);
            return true;
        }

        private static bool ContainsRussian(string word)
        {
            foreach (char c in word)
                if (c >= 'А' && c <= 'я' || c == 'ё' || c == 'Ё') return true;
            return false;
        }

        private static IntPtr FocusWindow()
        {
            GuiThreadInfo info = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            return GetGUIThreadInfo(0, ref info) ? info.Focus : IntPtr.Zero;
        }

        private static InputMethod GetInputMethod(IntPtr focus)
        {
            var windowClass = new StringBuilder(128);
            GetClassName(focus, windowClass, windowClass.Capacity);
            string name = windowClass.ToString();
            if (name.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase))
                return InputMethod.EditControl;
            if (name.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)
                || name == "Chrome_RenderWidgetHostHWND")
                return InputMethod.Chromium;
            if (name.StartsWith("Qt", StringComparison.Ordinal) && name.Contains("QWindow"))
                return InputMethod.Qt;
            return InputMethod.KeyboardEvents;
        }

        private bool ReplaceSelection(int request, IntPtr focus, AutomationElement target, InputMethod input, int length,
            string replacement, int tailLength, out bool caretRestored)
        {
            caretRestored = false;
            if (!IsCurrent(request, focus, target)) return false;
            if (input == InputMethod.KeyboardEvents || input == InputMethod.Qt)
                return TypeText(replacement, input == InputMethod.Qt);
            const uint abortIfHung = 2;
            IntPtr result;
            if (input == InputMethod.Chromium)
            {
                // Chromium accepts character messages directly, except that Ctrl can
                // turn ASCII letters into browser commands.
                if (KeyHeld(0x11) && replacement.Any(c => c <= 0x7f))
                    return TypeText(replacement, true);
                foreach (char character in replacement)
                    if (FocusWindow() != focus
                        || SendWindowMessage(focus, 0x0102, new IntPtr(character), new IntPtr(1), abortIfHung, 200, out result) == IntPtr.Zero)
                        return false;
                return true;
            }
            // Native Edit controls can replace a verified selection as a single undoable edit.
            int start, end;
            if (ReadNativeSelection(focus, 0x00b0, out start, out end, abortIfHung, 200, out result) == IntPtr.Zero
                || end - start != length || FocusWindow() != focus
                || ReplaceNativeSelection(focus, 0x00c2, new IntPtr(1), replacement, abortIfHung, 200, out result) == IntPtr.Zero)
                return false;
            IntPtr position = new IntPtr(start + replacement.Length + tailLength);
            caretRestored = FocusWindow() == focus
                && SendWindowMessage(focus, 0x00b1, position, position, abortIfHung, 200, out result) != IntPtr.Zero;
            return true;
        }

        private static bool TypeText(string text, bool releaseControl)
        {
            if (MenuModifierHeld()) return false;
            var input = new List<Input>();
            var held = new List<ushort>();
            if (releaseControl)
                foreach (ushort key in new ushort[] { 0xa2, 0xa3 })
                    if (KeyHeld(key)) held.Add(key);
            // An unassigned key distinguishes these simulated transitions from the
            // Ctrl+Shift gesture that Windows can use to change the input language.
            if (held.Count != 0) AddNeutralKey(input);
            foreach (ushort key in held) input.Add(VirtualKey(key, true));
            foreach (char c in text)
            {
                input.Add(UnicodeKey(c, 4));
                input.Add(UnicodeKey(c, 6));
            }
            foreach (ushort key in held) input.Add(VirtualKey(key, false));
            if (held.Count != 0) AddNeutralKey(input);
            return SendInput((uint)input.Count, input.ToArray(), Marshal.SizeOf(typeof(Input))) == input.Count;
        }

        private static bool MustWaitForModifiers(InputMethod input)
        {
            return input != InputMethod.EditControl && MenuModifierHeld();
        }

        private static bool KeyHeld(int key) { return GetAsyncKeyState(key) < 0; }

        private static bool MenuModifierHeld()
        {
            return KeyHeld(0x12) || KeyHeld(0x5b) || KeyHeld(0x5c);
        }

        private static void AddNeutralKey(List<Input> input)
        {
            const ushort unassigned = 0xe8;
            input.Add(VirtualKey(unassigned, false));
            input.Add(VirtualKey(unassigned, true));
        }

        private static Input VirtualKey(ushort key, bool release)
        {
            uint flags = release ? 2u : 0u;
            if (key == 0xa3) flags |= 1; // Right Ctrl is extended.
            return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = flags } } };
        }

        private static Input UnicodeKey(ushort scan, uint flags)
        {
            return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Scan = scan, Flags = flags } } };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal int Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input { internal uint Type; internal InputData Data; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputData
        {
            [FieldOffset(0)] internal KeyboardInput Keyboard;
            [FieldOffset(0)] internal MouseInput Mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            internal ushort Key, Scan;
            internal uint Flags, Time;
            internal UIntPtr Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            internal int X, Y;
            internal uint Data, Flags, Time;
            internal UIntPtr Extra;
        }

        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr ReadNativeSelection(IntPtr window, uint message, out int start, out int end, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendWindowMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr ReplaceNativeSelection(IntPtr window, uint message, IntPtr undo, string value, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    }
}
