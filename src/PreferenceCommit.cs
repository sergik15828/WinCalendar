using System;
using System.Collections.Generic;

namespace WinCalendar
{
    // Apply reversible shell changes before the atomic preferences file replacement.
    internal sealed class PreferenceCommit
    {
        private readonly Stack<Action> undo = new Stack<Action>();

        internal void Apply(bool? desired, Func<bool> read, Action<bool> write)
        {
            if (!desired.HasValue) return;
            bool before = read();
            if (before == desired.Value) return;
            undo.Push(delegate { if (read() != before) write(before); });
            write(desired.Value);
        }

        internal bool Rollback()
        {
            bool complete = true;
            while (undo.Count > 0)
            {
                try { undo.Pop()(); }
                catch (Exception) { complete = false; }
            }
            return complete;
        }
    }
}
