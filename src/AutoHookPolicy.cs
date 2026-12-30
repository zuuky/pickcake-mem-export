using System;
using System.Collections.Generic;

namespace PixCakeMemExport
{
    /// <summary>
    /// Makes automatic injection one-shot per PixCake process lifetime. A new PID (or a
    /// reused PID with a new start time) is eligible once; re-observed processes, including
    /// ones the user deliberately unloaded, are left alone so the tool never starts a
    /// background re-hook loop.
    /// </summary>
    public sealed class AutoHookPolicy
    {
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        public bool TryClaim(int pid, long startTicks, bool fullyHooked)
        {
            string key = pid.ToString() + "|" + startTicks.ToString();
            if (!seen.Add(key)) return false;
            return !fullyHooked;
        }

        public int Count { get { return seen.Count; } }
    }
}