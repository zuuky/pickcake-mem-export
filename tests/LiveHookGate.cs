using System;
using PixCakeMemExport;

internal static class LiveHookGate
{
    private static int Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
            if (string.Equals(args[i], "--force-scan", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN", "1");

        int[] pids = MemorySession.GetPixcakePids();
        Array.Sort(pids);
        if (pids.Length == 0)
        {
            Console.WriteLine("FAIL: no running pixcake.exe was found by the live gate.");
            return 1;
        }

        int failures = 0;
        foreach (int pid in pids)
        {
            HookProcessStatus status = RuntimeWatermarkHook.GetStatus(pid);
            Console.WriteLine("PID " + pid + " | version " + (status.Version ?? "?") + " | state " + status.State
                + " | entries " + status.HookedTargetCount + "/" + status.TargetCount + " | start " + status.StartTicks);
            if (status.TargetCount != RuntimeWatermarkHook.TargetCount)
            {
                Console.WriteLine("  FAIL: expected " + RuntimeWatermarkHook.TargetCount + " entries, resolved " + status.TargetCount);
                failures++;
            }
            if (status.State != "original" && status.State != "hooked")
            {
                Console.WriteLine("  FAIL: state " + status.State + " | " + (status.Error ?? ""));
                failures++;
            }
            foreach (HookTargetStatus target in status.Targets)
            {
                bool ok = (target.State == "original" || target.State == "hooked") && string.IsNullOrEmpty(target.Error);
                Console.WriteLine("  " + (ok ? "OK  " : "FAIL") + " " + target.Name + " | " + target.State + " | 0x" + target.Address.ToString("X"));
                if (!ok)
                {
                    if (!string.IsNullOrEmpty(target.Error)) Console.WriteLine("       " + target.Error);
                    failures++;
                }
            }
        }

        if (failures > 0)
        {
            Console.WriteLine("LIVE HOOK GATE FAILED: " + failures + " issue(s).");
            return 1;
        }
        Console.WriteLine("LIVE HOOK GATE PASSED: " + pids.Length + " pixcake.exe process(es) verified.");
        return 0;
    }
}