using System;

namespace AgentBridge
{
    // A Claude Code Stop held for a phone reply (replyOn): the pill says how long it still waits,
    // the done toast and panel row say how to take the terminal back.
    partial class Island
    {
        static string HeldHint { get { return Lang.T("Tekan Esc di terminal untuk mengetik sendiri"); } }

        string HeldLine(AgentSession s)
        {
            int left = Math.Max(0, (int)Math.Ceiling((br.M.HeldUntil(s.Id) - DateTime.UtcNow).TotalSeconds));
            return Lang.F("Menunggu HP · {0}:{1:00}", left / 60, left % 60);
        }
    }
}
