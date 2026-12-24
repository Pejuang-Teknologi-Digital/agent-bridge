// Protocol 6 on the island: model and context window per session, plan usage in the panel header
// (from Claude Code's statusLine, AgentBridge.exe --ab-statusline). Quota wording adapted from Tepi (MIT), Quota.cs.
using System;
using System.Collections.Generic;
using System.Drawing;

namespace AgentBridge
{
    partial class Island
    {
        const float CtxBarW = 18, CtxBarH = 4;
        int quotaWarned;
        DateTime quotaWarnedReset = DateTime.MinValue;

        // "Claude · Opus 4.7": the model without the agent name twice
        static string KindModel(AgentSession s, SessionUsage u)
        {
            string kind = AgentKinds.Tag(s.Agent);
            if (u == null || u.Model.Length == 0) return kind;
            return u.Model.StartsWith(kind + " ", StringComparison.OrdinalIgnoreCase) ? u.Model : kind + " " + u.Model;
        }

        static string Tokens(long n)
        {
            if (n >= 1000000) return (n / 1000000.0).ToString(n >= 10000000 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture) + "M";
            if (n >= 1000) return (n / 1000) + "k";
            return n.ToString();
        }

        // Settings and panel line: "Claude Opus 4.7 · konteks 42% (84k/200k) · $0.12"
        public static string UsageText(AgentSession s, SessionUsage u)
        {
            var parts = new List<string> { KindModel(s, u) };
            if (u != null && u.Pct >= 0)
            {
                string c = Lang.F("konteks {0}%", u.Pct);
                if (u.Used >= 0 && u.Size > 0) c += " (" + Tokens(u.Used) + "/" + Tokens(u.Size) + ")";
                parts.Add(c);
            }
            if (u != null && !double.IsNaN(u.Cost)) parts.Add("$" + u.Cost.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            return string.Join(" · ", parts.ToArray());
        }

        static string QuotaLabel(int i) { return i == 0 ? Lang.T("5 jam") : Lang.T("7 hari"); }

        static string QuotaReset(DateTime utc)
        {
            var local = utc.ToLocalTime();
            var id = System.Globalization.CultureInfo.InvariantCulture;
            if (local.Date == DateTime.Today) return Lang.T("reset ") + local.ToString("HH:mm", id);
            // Past a week a weekday misleads
            if ((local.Date - DateTime.Today).TotalDays >= 6) return Lang.T("reset ") + local.ToString("d MMM HH:mm", id);
            return Lang.T("reset ") + local.ToString("ddd HH:mm", id);
        }

        // "5 jam 30% · 7 hari 12%" (full: with reset times); "" when nothing current
        public static string QuotaText(QuotaInfo q, bool full)
        {
            if (q == null) return "";
            var now = DateTime.UtcNow;
            var parts = new List<string>();
            var ws = new[] { q.FiveHour, q.SevenDay };
            for (int i = 0; i < ws.Length; i++)
            {
                var w = ws[i];
                if (w == null || !w.Live(now)) continue;
                string t = QuotaLabel(i) + " " + w.Pct + "%";
                if (full && w.ResetUtc != DateTime.MinValue) t += " (" + QuotaReset(w.ResetUtc) + ")";
                parts.Add(t);
            }
            return string.Join(" · ", parts.ToArray());
        }

        // Tepi: worried eyes once per window past 95 %
        void QuotaMood()
        {
            var q = br.M.Quota;
            if (q == null) return;
            var now = DateTime.UtcNow;
            foreach (var w in new[] { q.FiveHour, q.SevenDay })
            {
                if (w == null || !w.Live(now) || w.Pct < 95) continue;
                if (quotaWarned >= 95 && w.ResetUtc == quotaWarnedReset) continue;
                quotaWarned = 95;
                quotaWarnedReset = w.ResetUtc;
                EyesReact(EyeMood.Worried, 0);
            }
        }

        // Small context bar: track, then the used part (the colour turns at 80 %)
        void CtxBar(float x, float cy, int pct)
        {
            var track = new RectangleF(x, cy - CtxBarH / 2, CtxBarW, CtxBarH);
            p.FillRound(track, CtxBarH / 2, p.T.Fill);
            float f = Math.Max(0, Math.Min(1, pct / 100f));
            if (f > 0.01f) p.FillRound(new RectangleF(x, track.Y, Math.Max(CtxBarH, CtxBarW * f), CtxBarH), CtxBarH / 2, pct >= 80 ? p.T.Negative : p.T.Sub);
        }

        // Bar and "42%" from x; returns the width used
        float DrawCtx(float x, float cy, int pct, Font f)
        {
            CtxBar(x, cy, pct);
            string t = pct + "%";
            p.Text(t, f, p.T.Sub, x + CtxBarW + 5, cy, 40, StringAlignment.Near);
            return CtxBarW + 5 + p.Measure(t, f);
        }

        float CtxWidth(SessionUsage u, Font f) { return u == null || u.Pct < 0 ? 0 : CtxBarW + 5 + p.Measure(u.Pct + "%", f); }
    }
}
