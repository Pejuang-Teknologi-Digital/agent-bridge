using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace AgentBridge
{
    enum AgentState { Ready, Working, Waiting, Done, Ended }

    class QueueItem
    {
        static int nextId;
        public readonly int Id = Interlocked.Increment(ref nextId);
        public string Text = "";
        public DateTime AtUtc = DateTime.UtcNow;
        // Handed to the agent (protocol 5: listed as "sent" for QueueExpireMinutes after this); MinValue = still queued
        public DateTime SentUtc = DateTime.MinValue;
        public bool Sent { get { return SentUtc > DateTime.MinValue; } }
    }

    class AgentSession
    {
        static int nextHandle;
        // Phone handle (sessions[].id): opaque, stable for the session, never the agent's own id;
        // restored sessions keep theirs (sessions.json)
        public int Handle = Interlocked.Increment(ref nextHandle);
        // New handles start above every restored one
        public static void Reserve(int handle)
        {
            int cur;
            while ((cur = Volatile.Read(ref nextHandle)) < handle && Interlocked.CompareExchange(ref nextHandle, handle, cur) != cur) { }
        }
        // Claude Code transcript (hook transcript_path or found on disk), for liveness without hooks
        public string Transcript = "";
        // Restored or found at start, no hook since: "idle" on the phone, "diam" here
        public bool Dormant;
        public bool Idle { get { return Dormant && State == AgentState.Ready; } }
        public string Id = "", Project = "", Cwd = "", Profile = "", Agent = "claude";
        public AgentState State;
        public string Tool = "", Activity = "", LastMessage = "";
        public bool Failed;
        public readonly HashSet<string> Files = new HashSet<string>();
        // Requests the user chose to always allow, this session only
        public readonly HashSet<string> Trusted = new HashSet<string>();
        // "Allow similar": pattern to end time, this session only
        public readonly Dictionary<string, DateTime> Similar = new Dictionary<string, DateTime>();
        // This turn came from the phone: its Stop may be held again
        public bool PhoneChain;
        public int Commands;
        public readonly HashSet<string> TurnFiles = new HashSet<string>();
        public int TurnCommands, TurnFailed;
        public DateTime StartedUtc = DateTime.UtcNow, LastUtc = DateTime.UtcNow, TurnStartedUtc;
        // Commands from the phone, oldest first: waiting for this session's next Stop, or sent (kept a while for the phone)
        public readonly List<QueueItem> Queue = new List<QueueItem>();
        // Only Claude Code continues from a Stop hook
        public bool TakesCommands { get { return Agent == "claude"; } }
    }

    // Permission prompt (or rich ask) held until answered
    class Approval
    {
        public string SessionId = "", Project = "", Profile = "", Tool = "", Detail = "", Note = "", Key = "", Agent = "Claude";
        public string Line = "";
        public string Trust = "";
        public string Similar;
        public bool Truncated;
        public string Risk;
        public readonly List<string> Flags = new List<string>();
        public DateTime CreatedUtc = DateTime.UtcNow;
        static int nextId;
        public readonly int Id = Interlocked.Increment(ref nextId);
        public readonly ManualResetEvent Answered = new ManualResetEvent(false);
        public string Decision; // allow, deny, or null = terminal
        public string Event = "PermissionRequest";
        public string Kind = "permission";
        public Dictionary<string, object> Input;
        public List<AskQuestion> Questions;
        public string Plan = "";
        public Dictionary<string, string> Answers;
        public string Feedback;
        // Island state: question page, picked options, "Other" text
        public int Page { get; set; }
        public readonly List<List<int>> Picked = new List<List<int>>();
        public readonly List<string> Other = new List<string>();
        int closed;

        public bool Closed { get { return closed != 0; } }
        public bool Rich { get { return Kind != "permission"; } }

        public bool Answer(string decision, Dictionary<string, string> answers = null, string feedback = null)
        {
            if (Interlocked.CompareExchange(ref closed, 1, 0) != 0) return false;
            Answers = answers;
            Feedback = feedback;
            Decision = decision;
            Answered.Set();
            return true;
        }
    }

    class HookEvent
    {
        public string Agent = "claude", Name = "", SessionId = "";
        public Dictionary<string, object> Data;
        public Approval Approval;
        // Claude Code Stop waiting for a phone reply
        public StopHold Hold;
        // Stop answered at once with a queued phone command (that text)
        public string Delivered;
    }

    // A finished agent turn, shown on the phone
    class AgentDone
    {
        static int nextId;
        public readonly int Id = Interlocked.Increment(ref nextId);
        public string SessionId = "", Agent = "", Project = "", Summary = "";
        public int Seconds;
        public bool Failed;
        public DateTime AtUtc = DateTime.UtcNow;
        public StopHold Hold;
        public bool Holding { get { return Hold != null && !Hold.Closed; } }
    }

    interface IPhoneSink
    {
        void Publish(string state);
        bool IsPaired { get; }
        bool Online { get; }
    }

    // Protocol 6: what Claude Code's statusLine told about one session (AgentBridge.exe --ab-statusline)
    class SessionUsage
    {
        public string Model = "";
        // -1 = unknown
        public long Used = -1, Size = -1;
        public int Pct = -1;
        public double Cost = double.NaN;
        public DateTime AtUtc = DateTime.UtcNow;
        // Arrival order (the oldest goes past UsageMax)
        public long Seq;

        public SessionUsage Copy() { return (SessionUsage)MemberwiseClone(); }
        public string Sig() { return Model + "|" + Used + "|" + Size + "|" + Pct + "|" + (double.IsNaN(Cost) ? "" : Cost.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); }
    }

    // Plan usage window (5 hours, 7 days); ResetUtc MinValue = unknown
    class QuotaWindow
    {
        public int Pct;
        public DateTime ResetUtc = DateTime.MinValue;
        public bool Live(DateTime now) { return ResetUtc == DateTime.MinValue || ResetUtc > now; }
    }

    // Account plan usage, newest statusLine wins; replaced whole, never changed in place
    class QuotaInfo
    {
        public QuotaWindow FiveHour, SevenDay;
        public DateTime AtUtc = DateTime.UtcNow;
    }

    // Protocol 6 "agents": what is connected on this PC
    class AgentLink
    {
        public string Kind = "";
        public bool Linked;
    }

    // Something the island shows as a toast
    class Note
    {
        public string Kind = "", Title = "", Detail = "";
        public AgentSession Session;
    }

    // Tool descriptions shared by the island, the phone and the rules
    static class Tools
    {
        public static string Describe(string tool, Dictionary<string, object> input)
        {
            if (input == null) return tool ?? "";
            switch (tool)
            {
                case "Bash":
                case "PowerShell": return Fmt.OneLine(Json.Str(input, "command"), 400);
                case "Read":
                case "Write":
                case "Edit":
                case "NotebookEdit": return LastPart(Json.Str(input, "file_path"));
                case "Grep":
                case "Glob": return Json.Str(input, "pattern");
                case "WebFetch":
                    Uri u;
                    return Uri.TryCreate(Json.Str(input, "url"), UriKind.Absolute, out u) ? u.Host + u.AbsolutePath : Json.Str(input, "url");
                case "WebSearch": return Json.Str(input, "query");
                case "Agent":
                case "Task": return Fmt.OneLine(Json.Str(input, "description"), 120);
                case "Skill": return Json.Str(input, "skill");
                case "AskUserQuestion":
                    var qs = Json.Arr(input, "questions");
                    return qs.Length > 0 ? Fmt.OneLine(Json.Str(qs[0], "question"), 160) : "";
                case "ExitPlanMode": return Fmt.OneLine((Json.Str(input, "plan") ?? "").Trim().Split('\n')[0].TrimStart('#', ' '), 120);
            }
            if (tool != null && tool.StartsWith("mcp__"))
            {
                var bits = tool.Split(new[] { "__" }, StringSplitOptions.None);
                return bits.Length >= 3 ? bits[1] + " · " + bits[2] : tool;
            }
            return "";
        }

        public static string LastPart(string path)
        {
            string p = (path ?? "").TrimEnd('\\', '/');
            return p.Substring(Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/')) + 1);
        }

        public static string Label(string tool)
        {
            switch (tool)
            {
                case "Read": return Lang.T("Baca");
                case "Write": return Lang.T("Tulis");
                case "Grep": return Lang.T("Cari");
                case "Glob": return Lang.T("Cari berkas");
                case "WebFetch": return Lang.T("Buka web");
                case "WebSearch": return Lang.T("Cari web");
                case "Agent":
                case "Task": return "Subagent";
                case "AskUserQuestion": return Lang.T("Pertanyaan");
                case "ExitPlanMode": return Lang.T("Rencana");
            }
            return tool != null && tool.StartsWith("mcp__") ? "MCP" : tool ?? "";
        }

        public static string ProfileOf(string transcriptPath)
        {
            string p = (transcriptPath ?? "").Replace('/', '\\').ToLowerInvariant();
            int i = p.IndexOf("\\.claude");
            if (i < 0) return "";
            int end = p.IndexOf('\\', i + 1);
            string dir = end > 0 ? p.Substring(i + 1, end - i - 1) : p.Substring(i + 1);
            if (dir == ".claude") return "";
            return dir.StartsWith(".claude-") ? dir.Substring(8) : dir;
        }
    }

    // Agent state machine (Tepi's island logic and the Go build's core.Manager). Thread-safe:
    // hub threads, phone threads and the UI call in; everything runs under Sync.
    class Manager
    {
        public readonly object Sync = new object();
        readonly Dictionary<string, AgentSession> sessions = new Dictionary<string, AgentSession>();
        readonly List<Approval> approvals = new List<Approval>();
        readonly List<AgentDone> finished = new List<AgentDone>();
        readonly List<Note> notes = new List<Note>();
        public IPhoneSink Phone;
        public Func<bool> ReplyOn = () => false, QueueOn = () => true, DonePhone = () => true;
        // After state changes, outside the lock (any thread)
        public event Action Changed;
        public event Action<Note> Noted;

        public const int QueueMax = 5, QueueExpireMinutes = 30, PlanMax = 30000, DetailMax = 8000;

        // Snapshots for the island (copies, safe to read without the lock)
        public List<Approval> Approvals { get { lock (Sync) return new List<Approval>(approvals); } }
        public List<AgentDone> Finished { get { lock (Sync) return new List<AgentDone>(finished); } }

        public List<AgentSession> Sessions
        {
            get
            {
                lock (Sync)
                {
                    var list = new List<AgentSession>();
                    foreach (var s in sessions.Values) if (s.State != AgentState.Ended) list.Add(s);
                    list.Sort((a, b) =>
                    {
                        int ra = Rank(a.State), rb = Rank(b.State);
                        return ra != rb ? ra.CompareTo(rb) : b.LastUtc.CompareTo(a.LastUtc);
                    });
                    return list;
                }
            }
        }

        static int Rank(AgentState s) { return s == AgentState.Waiting ? 0 : s == AgentState.Working ? 1 : s == AgentState.Done ? 2 : s == AgentState.Ready ? 3 : 4; }

        // Commands still waiting (not the sent ones)
        public List<QueueItem> QueueOf(AgentSession s)
        {
            lock (Sync)
            {
                Prune(s);
                return s.Queue.FindAll(q => !q.Sent);
            }
        }

        // Commands already handed to the agent, still listed for the phone
        public List<QueueItem> SentOf(AgentSession s)
        {
            lock (Sync)
            {
                Prune(s);
                return s.Queue.FindAll(q => q.Sent);
            }
        }

        // Run f under the lock, then publish and tell listeners
        void Locked(Action f)
        {
            List<Note> out_;
            lock (Sync)
            {
                try { f(); }
                finally
                {
                    Publish();
                    SaveSoon();
                    out_ = new List<Note>(notes);
                    notes.Clear();
                }
            }
            var n = Noted;
            if (n != null) foreach (var x in out_) try { n(x); } catch (Exception ex) { Log.Write("note: " + ex.Message); }
            var c = Changed;
            if (c != null) try { c(); } catch (Exception ex) { Log.Write("changed: " + ex.Message); }
        }

        void Say(string kind, string title, string detail, AgentSession s = null) { notes.Add(new Note { Kind = kind, Title = title, Detail = detail, Session = s }); }

        AgentSession SessionFor(HookEvent ev)
        {
            AgentSession s;
            if (!sessions.TryGetValue(ev.SessionId, out s))
            {
                s = new AgentSession { Id = ev.SessionId, State = AgentState.Ready };
                sessions[ev.SessionId] = s;
            }
            string cwd = Json.Str(ev.Data, "cwd");
            if (cwd.Length > 0)
            {
                s.Cwd = cwd;
                string name = Tools.LastPart(cwd);
                s.Project = name.Length > 0 ? name : cwd;
            }
            string transcript = Json.Str(ev.Data, "transcript_path");
            string profile = Tools.ProfileOf(transcript);
            if (profile.Length > 0 || s.Profile.Length == 0) s.Profile = profile;
            if (SessionStore.LocalFile(transcript)) s.Transcript = transcript;
            // A hook: live again
            s.Dormant = false;
            s.Agent = ev.Agent;
            if (ev.Agent != "claude") s.Profile = AgentKinds.Tag(ev.Agent);
            s.LastUtc = DateTime.UtcNow;
            return s;
        }

        // One hook event (hub thread)
        public void OnHook(HookEvent ev)
        {
            // statusLine data: never a session state change
            if (ev.Name == "Usage") { OnUsage(ev); return; }
            Locked(delegate
            {
                try { OnHookCore(ev); }
                catch (Exception ex)
                {
                    Log.Write("hook event " + ev.Name + ": " + ex);
                    if (ev.Hold != null) ev.Hold.Answer(null);
                    if (ev.Approval != null) { ev.Approval.Answer(null); approvals.Remove(ev.Approval); }
                }
            });
        }

        void OnHookCore(HookEvent ev)
        {
            if ((ev.Agent != "claude" && !AgentKinds.Normalize(ev)) || ev.SessionId.Length == 0)
            {
                if (ev.Approval != null) ev.Approval.Answer(null);
                if (ev.Hold != null) ev.Hold.Answer(null);
                return;
            }
            var s = SessionFor(ev);
            var input = Json.Obj(ev.Data, "tool_input");
            string tool = Json.Str(ev.Data, "tool_name");
            switch (ev.Name)
            {
                case "SessionStart":
                    s.State = AgentState.Ready;
                    s.Activity = Lang.T("Siap");
                    break;
                case "UserPromptSubmit":
                    SettleApprovals(s.Id, null, null);
                    // Typed at the terminal: no phone conversation now
                    s.PhoneChain = false;
                    s.State = AgentState.Working;
                    s.TurnStartedUtc = DateTime.UtcNow;
                    s.Tool = "";
                    s.Activity = Lang.T("Berpikir");
                    s.Failed = false;
                    s.TurnFiles.Clear();
                    s.TurnCommands = s.TurnFailed = 0;
                    break;
                case "PreToolUse":
                    s.State = AgentState.Working;
                    s.Tool = tool;
                    s.Activity = Tools.Describe(tool, input);
                    if (AgentKinds.TallyPre(ev.Agent)) Tally(s, tool, input);
                    if (ev.Approval != null) TakeApproval(ev, s, tool, input);
                    break;
                case "PostToolUse":
                case "PostToolUseFailure":
                    if (ev.Name == "PostToolUse") Tally(s, tool, input);
                    else if (tool == "Bash" || tool == "PowerShell") s.TurnFailed++;
                    SettleApprovals(s.Id, tool, Tools.Describe(tool, input));
                    // Queued phone commands went in mid-turn (additionalContext)
                    if (!string.IsNullOrEmpty(ev.Delivered))
                        Say("delivered", string.Format(Lang.T("Perintah dari HP ke {0}"), s.Project), Fmt.Visible(Fmt.OneLine(ev.Delivered, 120)), s);
                    if (s.State == AgentState.Waiting)
                    {
                        s.State = AgentState.Working;
                        s.Activity = Tools.Describe(tool, input);
                    }
                    break;
                case "PermissionRequest":
                    if (ev.Approval != null) TakeApproval(ev, s, tool, input);
                    break;
                case "Notification":
                    if (Json.Str(ev.Data, "notification_type") == "permission_prompt" && !HasApproval(s.Id))
                    {
                        s.State = AgentState.Waiting;
                        s.Activity = Lang.T("Menunggu izin di terminal");
                    }
                    break;
                case "Stop":
                case "StopFailure":
                    SettleApprovals(s.Id, null, null);
                    s.LastMessage = Fmt.OneLine(Json.Str(ev.Data, "last_assistant_message"), 600);
                    // A queued phone command went back at this Stop: the agent keeps going
                    if (!string.IsNullOrEmpty(ev.Delivered))
                    {
                        ContinueFromPhone(s, Lang.T("Perintah dari HP"));
                        Say("delivered", string.Format(Lang.T("Perintah dari HP ke {0}"), s.Project), Fmt.Visible(Fmt.OneLine(ev.Delivered, 120)), s);
                        break;
                    }
                    s.State = AgentState.Done;
                    s.Failed = ev.Name == "StopFailure";
                    AgentFinished(ev, s);
                    Say(s.Failed ? "failed" : "done", s.Project, DoneSummary(s), s);
                    break;
                case "SessionEnd":
                    SettleApprovals(s.Id, null, null);
                    ReleaseHolds(s.Id);
                    s.Similar.Clear();
                    s.Queue.Clear();
                    s.State = AgentState.Ended;
                    // Not stored, and never found again on disk
                    endedIds[s.Id] = DateTime.UtcNow;
                    break;
            }
            // Any hold or approval nobody took goes back to the agent
            if (ev.Approval != null && !approvals.Contains(ev.Approval) && !ev.Approval.Closed) ev.Approval.Answer(null);
            if (ev.Hold != null && !finished.Exists(d => d.Hold == ev.Hold)) ev.Hold.Answer(null);
        }

        static void Tally(AgentSession s, string tool, Dictionary<string, object> input)
        {
            if (tool == "Bash" || tool == "PowerShell") { s.Commands++; s.TurnCommands++; }
            else if (tool == "Edit" || tool == "Write" || tool == "MultiEdit" || tool == "NotebookEdit")
            {
                string f = Json.Str(input, "file_path");
                if (f.Length == 0) f = Json.Str(input, "notebook_path");
                if (f.Length > 0) { s.Files.Add(f.ToLowerInvariant()); s.TurnFiles.Add(f.ToLowerInvariant()); }
            }
        }

        void TakeApproval(HookEvent ev, AgentSession s, string tool, Dictionary<string, object> input)
        {
            var a = ev.Approval;
            a.Agent = AgentKinds.Tag(ev.Agent);
            a.Project = s.Project;
            a.Profile = s.Profile;
            a.Tool = tool;
            if (a.Rich) FillAsk(a);
            else FillApproval(a, tool, input);
            a.Key = Tools.Describe(tool, input);
            // Questions and plans are never trusted ahead
            if (!a.Rich && !a.Truncated && a.Risk == null && (s.Trusted.Contains(a.Trust) || Similar.Live(s.Similar, a.Similar, DateTime.UtcNow)))
            {
                a.Answer("allow");
                s.State = AgentState.Working;
                s.Tool = tool;
                s.Activity = a.Key;
                return;
            }
            approvals.Add(a);
            s.State = AgentState.Waiting;
            s.Tool = tool;
            s.Activity = a.Key;
            Say("ask", s.Project, a.Key, s);
        }

        static void FillAsk(Approval a)
        {
            a.Flags.Clear();
            a.Risk = null;
            if (a.Kind == "question")
            {
                int n = a.Questions.Count;
                a.Note = n > 1 ? string.Format(Lang.T("{0} pertanyaan"), n) : "";
                a.Detail = Fmt.Visible(AgentAsk.Summary(a));
                a.Truncated = false;
                a.Line = Fmt.OneLine(a.Questions[0].Question, 300);
                return;
            }
            string plan = a.Plan.Trim();
            a.Note = string.Format(Lang.T("{0} baris"), LineCount(plan));
            a.Truncated = plan.Length > PlanMax;
            a.Detail = Fmt.Visible(a.Truncated ? plan.Substring(0, PlanMax) + "…" : plan);
            a.Line = Fmt.OneLine(plan.Split('\n')[0].TrimStart('#', ' '), 300);
        }

        static void FillApproval(Approval a, string tool, Dictionary<string, object> input)
        {
            a.Note = Fmt.Visible(Fmt.OneLine(Json.Str(input, "description"), 160));
            if (a.Note.Length == 0) a.Note = ChangeSummary(tool, input);
            a.Trust = Json.Sha256(tool + "\n" + Json.Canonical(input));
            a.Similar = Similar.Pattern(tool, input);
            a.Risk = AgentRisk.Of(tool, input);
            a.Flags.Clear();
            if (input != null && (tool == "Bash" || tool == "PowerShell"))
                foreach (var kv in input)
                {
                    if (kv.Key == "command" || kv.Key == "description") continue;
                    string v = Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                    if (kv.Key == "run_in_background") { if (v == "True") a.Flags.Add(Lang.T("jalan di latar")); }
                    else if (kv.Key == "dangerouslyDisableSandbox") { if (v == "True") a.Flags.Add(Lang.T("tanpa sandbox")); }
                    else if (kv.Key == "timeout") a.Flags.Add(string.Format(Lang.T("batas {0} dtk"), (int)(Json.Num(input, "timeout", 0) / 1000)));
                    else a.Flags.Add(kv.Key + ": " + Fmt.Visible(Fmt.OneLine(v, 40)));
                }
            string d = Detail(tool, input);
            bool diff = tool == "Edit" || tool == "MultiEdit" || tool == "Write";
            a.Truncated = d.Length > DetailMax && !diff;
            a.Detail = Fmt.Visible(d.Length > DetailMax ? d.Substring(0, DetailMax) + "…" : d);
            a.Line = PhoneLine(tool, input, a.Detail);
        }

        static string Detail(string tool, Dictionary<string, object> input)
        {
            if (input == null) return "";
            string d = Plain(input, "command");
            if (tool != "Bash" && tool != "PowerShell") d = null;
            string path = Plain(input, "file_path");
            if (d == null && path != null)
            {
                if (tool == "Edit")
                    d = path + (Json.True(input, "replace_all") ? Lang.T(" · semua kemunculan") : "") + "\n" +
                        Prefix("- ", Plain(input, "old_string")) + "\n" + Prefix("+ ", Plain(input, "new_string"));
                else if (tool == "MultiEdit")
                {
                    var sb = new StringBuilder(path);
                    var edits = Json.Arr(input, "edits");
                    for (int i = 0; i < edits.Length; i++)
                    {
                        var e = edits[i] as Dictionary<string, object>;
                        if (e == null) continue;
                        sb.Append("\n@@ ").Append(i + 1).Append('/').Append(edits.Length);
                        sb.Append('\n').Append(Prefix("- ", Plain(e, "old_string"))).Append('\n').Append(Prefix("+ ", Plain(e, "new_string")));
                    }
                    d = sb.ToString();
                }
                else if (tool == "Write") d = path + "\n" + (Plain(input, "content") ?? "");
                else if (tool == "Read") d = path;
            }
            if (d == null && tool == "NotebookEdit")
                d = Json.Str(input, "notebook_path") + " · " + Json.Str(input, "edit_mode") + " " + Json.Str(input, "cell_id") + "\n" + Json.Str(input, "new_source");
            if (d == null && tool == "WebFetch") d = Plain(input, "url");
            if (d == null) d = Json.Encode(input);
            return d.Replace("\r", "");
        }

        static string Plain(Dictionary<string, object> input, string key) { object v; return input.TryGetValue(key, out v) ? v as string : null; }

        static string Prefix(string mark, string text) { return mark + (text ?? "").Replace("\r", "").Replace("\n", "\n" + mark); }

        static string ChangeSummary(string tool, Dictionary<string, object> input)
        {
            if (input == null) return "";
            if (tool == "Edit") return string.Format(Lang.T("ganti {0} baris jadi {1} baris"), LineCount(Json.Str(input, "old_string")), LineCount(Json.Str(input, "new_string")));
            if (tool == "Write") return string.Format(Lang.T("tulis {0} baris"), LineCount(Json.Str(input, "content")));
            if (tool == "MultiEdit") return string.Format(Lang.T("{0} perubahan"), Json.Arr(input, "edits").Length);
            if (tool == "NotebookEdit") return Lang.T("ubah sel notebook");
            return "";
        }

        static int LineCount(string s) { return s.Length == 0 ? 0 : s.Split('\n').Length; }

        bool HasApproval(string sessionId) { return approvals.Exists(a => a.SessionId == sessionId); }

        // Later event: answered in the terminal
        void SettleApprovals(string sessionId, string tool, string described)
        {
            for (int i = approvals.Count - 1; i >= 0; i--)
            {
                var a = approvals[i];
                if (a.SessionId != sessionId) continue;
                if (tool != null && (a.Tool != tool || a.Key != described)) continue;
                a.Answer(null);
                approvals.RemoveAt(i);
            }
        }

        void DecideCore(Approval a, string decision, Dictionary<string, string> answers = null, string feedback = null)
        {
            a.Answer(decision, answers, feedback);
            approvals.Remove(a);
            AgentSession s;
            if (sessions.TryGetValue(a.SessionId, out s) && !HasApproval(s.Id))
            {
                s.State = decision == null ? AgentState.Waiting : AgentState.Working;
                if (decision == null) s.Activity = Lang.T("Menunggu izin di terminal");
            }
        }

        void AllowAlwaysCore(Approval a)
        {
            if (a.Truncated || a.Risk != null || a.Rich) return;
            AgentSession s;
            if (sessions.TryGetValue(a.SessionId, out s)) s.Trusted.Add(a.Trust);
            DecideCore(a, "allow");
        }

        void AllowSimilarCore(Approval a)
        {
            if (a.Truncated || a.Risk != null || a.Rich || a.Similar == null) return;
            AgentSession s;
            if (!sessions.TryGetValue(a.SessionId, out s)) { DecideCore(a, "allow"); return; }
            s.Similar[a.Similar] = DateTime.UtcNow.AddMinutes(AgentBridge.Similar.Minutes);
            DecideCore(a, "allow");
            foreach (var b in approvals.FindAll(x => x.SessionId == a.SessionId && x.Similar == a.Similar && !x.Rich && !x.Truncated && x.Risk == null)) DecideCore(b, "allow");
            Say("similar", string.Format(Lang.T("Sejenis diizinkan {0} menit"), AgentBridge.Similar.Minutes), AgentBridge.Similar.Label(a.Similar), s);
        }

        Approval Find(int id) { return approvals.Find(x => x.Id == id); }

        // Island buttons: allow, deny, null = back to the terminal
        public void Decide(int id, string decision) { Locked(delegate { var a = Find(id); if (a != null) DecideCore(a, decision); }); }
        public void AllowAlways(int id) { Locked(delegate { var a = Find(id); if (a != null) AllowAlwaysCore(a); }); }
        public void AllowSimilar(int id) { Locked(delegate { var a = Find(id); if (a != null) AllowSimilarCore(a); }); }

        // Island: question answered (every question), or plan approved
        public void Answer(int id, Dictionary<string, string> answers)
        {
            Locked(delegate
            {
                var a = Find(id);
                if (a == null) return;
                if (a.Kind == "plan") { if (!a.Truncated) DecideCore(a, "allow"); return; }
                if (answers != null && answers.Count > 0) DecideCore(a, "allow", answers);
            });
        }

        // Island: keep planning, with optional feedback as the reason
        public void PlanFeedback(int id, string feedback)
        {
            Locked(delegate
            {
                var a = Find(id);
                if (a != null && a.Kind == "plan") DecideCore(a, "deny", null, AgentAsk.CleanFeedback(feedback ?? ""));
            });
        }

        // Phone: /phone/decide {id, decision, seen, similar}. Cut requests are never allowed remotely.
        public void PhoneDecide(int id, string decision, bool whole, bool similar)
        {
            Locked(delegate
            {
                var a = Find(id);
                if (a == null) return;
                if (a.Kind == "question" && (decision == "allow" || decision == "always")) { DecideCore(a, null); return; }
                if ((decision == "allow" || decision == "always") && PhoneCut(a, whole)) return;
                if (decision == "allow" && similar && a.Similar != null) AllowSimilarCore(a);
                else if (decision == "always") AllowAlwaysCore(a);
                else if (decision == "allow" || decision == "deny") DecideCore(a, decision);
            });
        }

        // Phone: answers, plan approval or feedback, back to the terminal
        public void PhoneReply(int id, Dictionary<string, object> req)
        {
            Locked(delegate
            {
                var a = Find(id);
                if (a == null) return;
                if (Json.True(req, "terminal")) { DecideCore(a, null); return; }
                if (a.Kind == "question")
                {
                    var answers = AgentAsk.FromPhone(a, Json.Obj(req, "answers"));
                    if (answers != null) DecideCore(a, "allow", answers);
                }
                else if (a.Kind == "plan" && req.ContainsKey("approve"))
                {
                    if (Json.True(req, "approve")) { if (!a.Truncated && a.Plan.Length <= AgentAsk.PlanPhoneMax) DecideCore(a, "allow"); }
                    else DecideCore(a, "deny", null, AgentAsk.CleanFeedback(Json.Str(req, "feedback")));
                }
            });
        }

        // The hub gave up waiting
        public void DropApproval(Approval a) { Locked(delegate { approvals.Remove(a); }); }

        public void ReleaseApprovals() { Locked(delegate { foreach (var a in approvals) a.Answer(null); approvals.Clear(); }); }

        // Its confirmation prints 120 characters
        const int PhoneDetail = 1500, PhoneShown = 120, PhoneRows = 4, PhoneCols = 36;

        static bool PhoneCut(Approval a, bool whole = false) { return a.Truncated || a.Detail.Length > PhoneDetail || (!whole && (a.Line.Length > PhoneShown || PhoneWrap(a.Line) > PhoneRows)); }

        static int PhoneWrap(string line)
        {
            int rows = 1, at = 0;
            foreach (var word in line.Split(' '))
            {
                if (at > 0 && at + 1 + word.Length > PhoneCols) { rows++; at = 0; }
                at += word.Length + (at > 0 ? 1 : 0);
                for (; at > PhoneCols; at -= PhoneCols) rows++;
            }
            return rows;
        }

        static string PhoneLine(string tool, Dictionary<string, object> input, string detail)
        {
            if (tool == "Edit" || tool == "Write" || tool == "MultiEdit" || tool == "NotebookEdit") return Fmt.OneLine(detail.Split('\n')[0], 300);
            string all = Fmt.OneLine(detail.Trim().Replace("\n", " ¶ "), 300), key = Tools.Describe(tool, input);
            if (tool != null && tool.StartsWith("mcp__")) return all == "{}" ? key : key + " " + all;
            return all.Length == 0 || (input != null && input.Count == 1 && input.ContainsValue(key)) ? Fmt.Visible(key) : all;
        }

        // Finished turns

        void AgentFinished(HookEvent ev, AgentSession s)
        {
            var hold = ev.Hold;
            DateTime start = s.TurnStartedUtc > DateTime.MinValue ? s.TurnStartedUtc : s.StartedUtc;
            int secs = Math.Max(0, (int)(DateTime.UtcNow - start).TotalSeconds);
            bool chained = s.PhoneChain;
            s.PhoneChain = false;
            if (Phone == null || !Phone.IsPaired || !DonePhone() || !AgentReply.ShouldNotify(secs, chained))
            {
                if (hold != null) hold.Answer(null);
                return;
            }
            var d = new AgentDone { SessionId = s.Id, Agent = AgentKinds.Tag(ev.Agent), Project = s.Project, Seconds = secs, Failed = s.Failed, Summary = DoneSummary(s) };
            if (hold != null && !s.Failed && AgentReply.ShouldHold(ReplyOn(), Phone.Online, hold.Active, chained, secs))
            {
                d.Hold = hold;
                s.Activity = Lang.T("Menunggu balasan dari HP");
            }
            else if (hold != null) hold.Answer(null);
            foreach (var old in finished.FindAll(x => x.SessionId == s.Id)) if (old.Hold != null) old.Hold.Answer(null);
            finished.RemoveAll(x => x.SessionId == s.Id);
            finished.Insert(0, d);
            TrimFinished();
        }

        static string TurnRecap(AgentSession s)
        {
            var parts = new List<string>();
            if (s.TurnFiles.Count > 0) parts.Add(string.Format(Lang.T("{0} berkas berubah"), s.TurnFiles.Count));
            if (s.TurnCommands > 0) parts.Add(string.Format(Lang.T("{0} perintah"), s.TurnCommands));
            if (s.TurnFailed > 0) parts.Add(string.Format(Lang.T("{0} gagal"), s.TurnFailed));
            return string.Join(" · ", parts.ToArray());
        }

        static string DoneSummary(AgentSession s)
        {
            if (s.LastMessage.Length > 0) return Fmt.OneLine(s.LastMessage, AgentReply.SummaryMax);
            string recap = TurnRecap(s);
            return recap.Length > 0 ? recap : Fmt.OneLine(s.Activity, AgentReply.SummaryMax);
        }

        void TrimFinished()
        {
            var cut = DateTime.UtcNow.AddMinutes(-15);
            finished.RemoveAll(x => !x.Holding && x.AtUtc < cut);
            while (finished.Count > 4)
            {
                var last = finished[finished.Count - 1];
                if (last.Hold != null) last.Hold.Answer(null);
                finished.RemoveAt(finished.Count - 1);
            }
        }

        // Phone: {done, reply} or {done, dismiss} (text null)
        public void PhoneDone(int id, string text)
        {
            Locked(delegate
            {
                var d = finished.Find(x => x.Id == id);
                if (d == null) return;
                if (text == null)
                {
                    if (d.Hold != null) d.Hold.Answer(null);
                    finished.Remove(d);
                    return;
                }
                string reply = AgentReply.Clean(text);
                // Only a held Stop can take it; nothing is ever typed
                if (reply.Length == 0 || d.Hold == null || !d.Hold.Answer(reply)) return;
                finished.Remove(d);
                AgentSession s;
                if (sessions.TryGetValue(d.SessionId, out s)) ContinueFromPhone(s, Lang.T("Balasan dari HP"));
                Say("reply", string.Format(Lang.T("Balasan dari HP ke {0}"), d.Project), Fmt.Visible(Fmt.OneLine(reply, 120)), s);
            });
        }

        void ContinueFromPhone(AgentSession s, string activity)
        {
            s.PhoneChain = true;
            s.State = AgentState.Working;
            s.TurnStartedUtc = DateTime.UtcNow;
            s.Failed = false;
            s.TurnFiles.Clear();
            s.TurnCommands = s.TurnFailed = 0;
            s.Tool = "";
            s.Activity = activity;
        }

        // Command queue from the phone

        // Sent items kept for the phone, newest
        public const int SentKeep = 10;

        static void Prune(AgentSession s)
        {
            var cut = DateTime.UtcNow.AddMinutes(-QueueExpireMinutes);
            s.Queue.RemoveAll(q => q.Sent ? q.SentUtc <= cut : q.AtUtc <= cut);
            int sent = s.Queue.FindAll(q => q.Sent).Count;
            for (int i = 0; i < s.Queue.Count && sent > SentKeep; )
            {
                if (s.Queue[i].Sent) { s.Queue.RemoveAt(i); sent--; }
                else i++;
            }
        }

        static int Pending(AgentSession s) { return s.Queue.FindAll(q => !q.Sent).Count; }

        // Handed over now: listed as sent, so the phone never shows it waiting
        static void MarkSent(AgentSession s, string text, QueueItem q = null)
        {
            if (q == null) { q = new QueueItem { Text = text }; s.Queue.Add(q); }
            q.SentUtc = DateTime.UtcNow;
            Prune(s);
        }

        // Phone: {queue:{session:<handle>, text}}. A Stop held for the phone takes it at once;
        // otherwise it waits for the session's next Stop.
        public void PhoneQueue(int handle, string text)
        {
            Locked(delegate
            {
                if (!QueueOn()) return;
                string t = AgentReply.Clean(text);
                if (t.Length == 0) return;
                AgentSession s = null;
                foreach (var x in sessions.Values) if (x.Handle == handle && x.State != AgentState.Ended) s = x;
                if (s == null || !s.TakesCommands) return;
                var held = finished.Find(d => d.SessionId == s.Id && d.Hold != null);
                if (held != null && held.Hold.Answer(t))
                {
                    finished.Remove(held);
                    MarkSent(s, t);
                    ContinueFromPhone(s, Lang.T("Perintah dari HP"));
                    Say("delivered", string.Format(Lang.T("Perintah dari HP ke {0}"), s.Project), Fmt.Visible(Fmt.OneLine(t, 120)), s);
                    return;
                }
                Prune(s);
                if (Pending(s) >= QueueMax) return;
                s.Queue.Add(new QueueItem { Text = t });
                Say("queued", string.Format(Lang.T("Antrean {0}"), s.Project), Fmt.Visible(Fmt.OneLine(t, 120)), s);
            });
        }

        // Phone {queue_cancel:<item id>}, or the island's x
        public void QueueCancel(int id)
        {
            // A sent one is gone already: nothing to take back
            Locked(delegate { foreach (var s in sessions.Values) s.Queue.RemoveAll(q => q.Id == id && !q.Sent); });
        }

        // Hub thread, at Stop: the first live command, now marked sent; null when none.
        // Published at once: the Stop event that follows may be skipped or late.
        public string TakeQueued(string sessionId)
        {
            string text = null;
            Locked(delegate
            {
                AgentSession s;
                if (sessionId == null || !sessions.TryGetValue(sessionId, out s) || !QueueOn() || !s.TakesCommands) return;
                Prune(s);
                var q = s.Queue.Find(x => !x.Sent);
                if (q == null) return;
                MarkSent(s, q.Text, q);
                text = q.Text;
            });
            return text;
        }

        // Hub thread, at a Claude PostToolUse: every live command at once (marked sent), joined by a
        // blank line, for additionalContext mid-turn; null when none. Stop stays the fallback.
        public string TakeAllQueued(string sessionId)
        {
            string text = null;
            Locked(delegate
            {
                AgentSession s;
                if (sessionId == null || !sessions.TryGetValue(sessionId, out s) || !QueueOn() || !s.TakesCommands) return;
                Prune(s);
                var parts = new List<string>();
                foreach (var q in s.Queue.FindAll(x => !x.Sent)) { MarkSent(s, q.Text, q); parts.Add(q.Text); }
                if (parts.Count > 0) text = string.Join("\n\n", parts.ToArray());
            });
            return text;
        }

        // Phone {chat:{session, after}} (protocol 5): the session's conversation from its Claude Code
        // transcript, read-only. Off, unknown, not Claude, or no local transcript: no items.
        public Func<bool> ChatOn = () => true;

        public Dictionary<string, object> Chat(int handle, long after)
        {
            var o = new Dictionary<string, object> { { "session", handle } };
            if (!ChatOn()) { o["items"] = new List<object>(); o["more"] = false; o["off"] = true; return o; }
            string path = null;
            lock (Sync)
            {
                foreach (var x in sessions.Values)
                    if (x.Handle == handle && x.State != AgentState.Ended && x.Agent == "claude") path = x.Transcript;
            }
            bool more = false, reset = false;
            var items = new List<object>();
            if (SessionStore.LocalFile(path))
                foreach (var it in AgentChat.Read(path, after, out more, out reset)) items.Add(it.ToJson());
            o["items"] = items;
            o["more"] = more;
            if (reset) o["reset"] = true;
            return o;
        }

        // Island: when the session's Stop waits for the phone, until when; MinValue when it does not
        public DateTime HeldUntil(string sessionId)
        {
            lock (Sync)
            {
                var d = finished.Find(x => x.SessionId == sessionId && x.Holding);
                return d != null && d.Hold.UntilUtc > DateTime.UtcNow ? d.Hold.UntilUtc : DateTime.MinValue;
            }
        }

        public void HoldOver(StopHold h)
        {
            Locked(delegate
            {
                var d = finished.Find(x => x.Hold == h);
                if (d == null) return;
                d.Hold = null;
                AgentSession s;
                if (h.Reply == null && sessions.TryGetValue(h.SessionId, out s) && s.State == AgentState.Done && s.Activity == Lang.T("Menunggu balasan dari HP")) s.Activity = "";
            });
        }

        void ReleaseHolds(string sessionId)
        {
            foreach (var d in finished)
                if (d.Hold != null && (sessionId == null || d.SessionId == sessionId)) d.Hold.Answer(null);
        }

        // Reply switched off, or someone at the laptop
        public void ReleaseAll() { Locked(delegate { ReleaseHolds(null); }); }
        public void Release(string sessionId) { Locked(delegate { ReleaseHolds(sessionId); }); }

        public void DismissDone(int id)
        {
            Locked(delegate
            {
                var d = finished.Find(x => x.Id == id);
                if (d == null) return;
                if (d.Hold != null) d.Hold.Answer(null);
                finished.Remove(d);
            });
        }

        // Protocol 6: statusLine usage, agents on this PC

        public const int UsageMax = 64;
        readonly Dictionary<string, SessionUsage> usage = new Dictionary<string, SessionUsage>();
        QuotaInfo quota;
        long usageSeq;
        List<AgentLink> agentLinks = new List<AgentLink>();
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Copy, or null when the status line never reported this session
        public SessionUsage UsageOf(string sessionId)
        {
            lock (Sync)
            {
                SessionUsage u;
                return sessionId != null && usage.TryGetValue(sessionId, out u) ? u.Copy() : null;
            }
        }

        // Shown only while fresh (a week)
        public QuotaInfo Quota
        {
            get
            {
                lock (Sync) return quota != null && (DateTime.UtcNow - quota.AtUtc).TotalDays <= 7 ? quota : null;
            }
        }

        public List<AgentLink> AgentLinks { get { lock (Sync) return new List<AgentLink>(agentLinks); } }

        // From the bridge (Hubungkan/Lepas, start, every few minutes): published when it changed
        public void SetAgents(List<AgentLink> list)
        {
            string a, b;
            lock (Sync)
            {
                a = LinksSig(agentLinks);
                b = LinksSig(list);
                if (a == b) return;
            }
            Locked(delegate { agentLinks = new List<AgentLink>(list); });
        }

        static string LinksSig(List<AgentLink> list)
        {
            var sb = new StringBuilder();
            foreach (var l in list) sb.Append(l.Kind).Append(l.Linked ? "+" : "-").Append(';');
            return sb.ToString();
        }

        void OnUsage(HookEvent ev)
        {
            if (ev.Agent != "claude" || ev.Data == null) return;
            var d = ev.Data;
            bool changed = false;
            lock (Sync)
            {
                if (ev.SessionId.Length > 0)
                {
                    var u = new SessionUsage { Model = Fmt.OneLine(Json.Str(d, "model"), 40), Seq = ++usageSeq };
                    var ctx = Json.Obj(d, "ctx");
                    double pct = Json.Num(ctx, "pct", double.NaN), used = Json.Num(ctx, "used", double.NaN), size = Json.Num(ctx, "size", double.NaN);
                    if (!double.IsNaN(pct)) u.Pct = (int)Math.Max(0, Math.Min(100, Math.Round(pct)));
                    if (!double.IsNaN(used) && used >= 0) u.Used = (long)used;
                    if (!double.IsNaN(size) && size > 0) u.Size = (long)size;
                    double cost = Json.Num(d, "cost", double.NaN);
                    if (!double.IsNaN(cost) && cost >= 0) u.Cost = Math.Round(cost, 4);
                    SessionUsage was;
                    changed = !usage.TryGetValue(ev.SessionId, out was) || was.Sig() != u.Sig();
                    usage[ev.SessionId] = u;
                    if (usage.Count > UsageMax)
                    {
                        string oldest = null;
                        foreach (var kv in usage) if (oldest == null || kv.Value.Seq < usage[oldest].Seq) oldest = kv.Key;
                        usage.Remove(oldest);
                    }
                }
                var five = Window(Json.Obj(d, "five_hour")) ;
                var seven = Window(Json.Obj(d, "seven_day"));
                if (five != null || seven != null)
                {
                    changed |= quota == null || QuotaSig(quota) != QuotaSig(new QuotaInfo { FiveHour = five, SevenDay = seven });
                    quota = new QuotaInfo { FiveHour = five, SevenDay = seven };
                }
            }
            // Same numbers again: nothing for the phone
            if (changed) Locked(delegate { });
        }

        static QuotaWindow Window(Dictionary<string, object> src)
        {
            double pct = Json.Num(src, "pct", double.NaN), at = Json.Num(src, "resetsAt", double.NaN);
            if (src == null || double.IsNaN(pct)) return null;
            var w = new QuotaWindow { Pct = (int)Math.Max(0, Math.Min(100, Math.Round(pct))) };
            // Sane range only: a week back to 40 days ahead
            if (!double.IsNaN(at) && at > 0)
            {
                var t = Epoch.AddMilliseconds(Math.Min(at, 4102444800000d));
                if (t > DateTime.UtcNow.AddDays(-8) && t < DateTime.UtcNow.AddDays(40)) w.ResetUtc = t;
            }
            return w;
        }

        static string QuotaSig(QuotaInfo q)
        {
            Func<QuotaWindow, string> one = w => w == null ? "-" : w.Pct + "@" + w.ResetUtc.Ticks / TimeSpan.TicksPerMinute;
            return one(q.FiveHour) + "|" + one(q.SevenDay);
        }

        // Phone fields for the quota; null when nothing current
        Dictionary<string, object> QuotaJson(DateTime now)
        {
            if (quota == null || (now - quota.AtUtc).TotalDays > 7) return null;
            var o = new Dictionary<string, object>();
            Action<string, QuotaWindow> add = (key, w) =>
            {
                if (w == null || !w.Live(now)) return;
                var x = new Dictionary<string, object> { { "pct", w.Pct } };
                if (w.ResetUtc != DateTime.MinValue) x["resetsAt"] = Fmt.UnixMs(w.ResetUtc);
                o[key] = x;
            };
            add("five_hour", quota.FiveHour);
            add("seven_day", quota.SevenDay);
            return o.Count > 0 ? o : null;
        }

        // Prunes stale sessions and old cards; every ~30 s
        public void Tick()
        {
            Locked(delegate
            {
                var now = DateTime.UtcNow;
                foreach (var id in new List<string>(sessions.Keys))
                {
                    var s = sessions[id];
                    if (s.State == AgentState.Working && (now - s.LastUtc).TotalMinutes > 15) s.State = AgentState.Ready;
                    bool idle = s.Agent != "claude" && (s.State == AgentState.Ready || s.State == AgentState.Done) && (now - s.LastUtc).TotalMinutes > 30;
                    if (idle || (s.State == AgentState.Ended && (now - s.LastUtc).TotalMinutes > 3) || (now - s.LastUtc).TotalHours > 6) { sessions.Remove(id); continue; }
                    // Restored, no hook since: the transcript tells if it still runs
                    if (s.Dormant)
                    {
                        var last = s.LastUtc;
                        var life = SessionStore.Check(s.Transcript, ref last);
                        s.LastUtc = last;
                        if (life == SessionStore.Life.Gone || (now - s.LastUtc).TotalHours > SessionStore.KeepHours) { sessions.Remove(id); continue; }
                    }
                    Prune(s);
                }
                // Status line numbers of sessions long gone
                foreach (var id in new List<string>(usage.Keys))
                    if (!sessions.ContainsKey(id) && (now - usage[id].AtUtc).TotalHours > 1) usage.Remove(id);
                TrimFinished();
            });
        }

        // sessions.json: the list survives a restart. Never approvals, holds, queue, prompts or tokens.

        // null: nothing stored (tests that do not ask for it)
        public string StorePath;
        // Claude profile folders (~/.claude, ~/.claude-*) for discovery
        public Func<List<string>> Profiles = () => new List<string>();
        readonly Dictionary<string, DateTime> endedIds = new Dictionary<string, DateTime>();
        readonly object storeLock = new object();
        Timer saveTimer;
        bool savePending;
        string storedJson;

        // Before the hub starts. discover: also Claude Code sessions that started before this app
        public void Restore(bool discover)
        {
            if (StorePath == null) return;
            Locked(delegate
            {
                var list = SessionStore.Load(StorePath, DateTime.UtcNow, endedIds);
                int max = 0;
                foreach (var r in list) max = Math.Max(max, r.Handle);
                AgentSession.Reserve(max);
                foreach (var r in list) Adopt(r, true);
            });
            if (discover) Discover(false);
        }

        // Read-only scan of transcript tails; wait: on this thread (tests)
        public void Discover(bool wait)
        {
            HashSet<string> skip;
            lock (Sync)
            {
                skip = new HashSet<string>(sessions.Keys);
                foreach (var id in endedIds.Keys) skip.Add(id);
            }
            WaitCallback scan = delegate
            {
                List<SessionRecord> found;
                try { found = SessionStore.Discover(Profiles(), DateTime.UtcNow, skip); }
                catch (Exception ex) { Log.Write("discover: " + ex.Message); return; }
                if (found.Count > 0) Locked(delegate { foreach (var r in found) Adopt(r, false); });
            };
            if (wait) scan(null);
            else ThreadPool.QueueUserWorkItem(scan);
        }

        bool Adopt(SessionRecord r, bool keepHandle)
        {
            if (sessions.ContainsKey(r.Id) || endedIds.ContainsKey(r.Id)) return false;
            var s = new AgentSession
            {
                Id = r.Id, Agent = r.Agent, Cwd = r.Cwd, Project = r.Project, Profile = r.Profile, Transcript = r.Transcript, Activity = r.Activity,
                StartedUtc = r.StartedUtc, LastUtc = r.LastUtc, State = AgentState.Ready, Dormant = true
            };
            if (keepHandle && r.Handle > 0)
            {
                bool taken = false;
                foreach (var x in sessions.Values) taken |= x.Handle == r.Handle;
                if (!taken) s.Handle = r.Handle;
            }
            sessions[r.Id] = s;
            return true;
        }

        // Under Sync
        string SessionsJsonCore()
        {
            var now = DateTime.UtcNow;
            foreach (var id in new List<string>(endedIds.Keys)) if (endedIds[id] <= now.AddHours(-SessionStore.KeepHours)) endedIds.Remove(id);
            var ordered = new List<AgentSession>(sessions.Values);
            ordered.Sort((x, y) => y.LastUtc.CompareTo(x.LastUtc));
            var list = new List<SessionRecord>();
            foreach (var s in ordered)
                if (s.State != AgentState.Ended && s.Id.Length > 0)
                    list.Add(new SessionRecord { Agent = s.Agent, Id = s.Id, Cwd = s.Cwd, Project = s.Project, Profile = s.Profile, Transcript = s.Transcript,
                        Activity = s.Dormant ? s.Activity : SessionStore.SafeActivity(s.Tool, s.Activity), LastUtc = s.LastUtc, StartedUtc = s.StartedUtc, Handle = s.Handle });
            return SessionStore.Encode(list, endedIds);
        }

        // Under Sync: one write ~1 s after the first change
        void SaveSoon()
        {
            if (StorePath == null || savePending) return;
            savePending = true;
            if (saveTimer == null) saveTimer = new Timer(delegate { SaveNow(); }, null, Timeout.Infinite, Timeout.Infinite);
            saveTimer.Change(1000, Timeout.Infinite);
        }

        // Timer, and at exit
        public void SaveNow()
        {
            if (StorePath == null) return;
            lock (storeLock)
            {
                string json;
                lock (Sync)
                {
                    savePending = false;
                    json = SessionsJsonCore();
                }
                if (json == storedJson) return;
                if (SessionStore.Save(StorePath, json)) storedJson = json;
            }
        }

        // Republish (pairing, settings)
        public void Refresh() { Locked(delegate { }); }

        void Publish()
        {
            if (Phone == null) return;
            try { Phone.Publish(StateJsonCore()); }
            catch (Exception ex) { Log.Write("publish: " + ex.Message); }
        }

        public string StateJson() { lock (Sync) return StateJsonCore(); }

        // The "s" object of /phone/events (protocol 4, same fields as the Go build)
        string StateJsonCore()
        {
            var list = new List<object>();
            foreach (var a in approvals)
            {
                bool question = a.Kind == "question";
                var o = new Dictionary<string, object> {
                    { "id", a.Id }, { "agent", a.Agent }, { "project", a.Project }, { "tool", a.Tool }, { "key", Fmt.OneLine(a.Line.Length > 0 ? a.Line : a.Key, 300) },
                    { "note", a.Note }, { "detail", a.Detail.Length > PhoneDetail ? a.Detail.Substring(0, PhoneDetail) + "…" : a.Detail },
                    { "flags", new List<object>(a.Flags) }, { "truncated", question || PhoneCut(a) }, { "cut", question || PhoneCut(a, true) }, { "risk", a.Risk ?? "" } };
                AgentAsk.Phone(a, o);
                if (!a.Rich && !a.Truncated && a.Risk == null && a.Similar != null) o["similar"] = AgentBridge.Similar.Label(a.Similar);
                list.Add(o);
            }
            var ordered = new List<AgentSession>(sessions.Values);
            ordered.Sort((x, y) => y.LastUtc.CompareTo(x.LastUtc));
            var ss = new List<object>();
            var now = DateTime.UtcNow;
            foreach (var s in ordered)
            {
                if (s.State == AgentState.Ended) continue;
                var sim = new List<object>();
                foreach (var kv in s.Similar)
                    if (kv.Value > now) sim.Add(new Dictionary<string, object> { { "label", AgentBridge.Similar.Label(kv.Key) }, { "until", Fmt.UnixMs(kv.Value) } });
                var queue = new List<object>();
                var cut = now.AddMinutes(-QueueExpireMinutes);
                foreach (var q in s.Queue)
                {
                    if (q.Sent ? q.SentUtc <= cut : q.AtUtc <= cut) continue;
                    var qo = new Dictionary<string, object> { { "id", q.Id }, { "text", q.Text }, { "at", Fmt.UnixMs(q.AtUtc) }, { "state", q.Sent ? "sent" : "queued" } };
                    if (q.Sent) qo["sentAt"] = Fmt.UnixMs(q.SentUtc);
                    queue.Add(qo);
                }
                var so = new Dictionary<string, object> {
                    // Restored, no hook yet: "idle"; a queued command waits for the next Stop
                    { "project", s.Project }, { "state", s.Idle ? "idle" : s.State.ToString().ToLowerInvariant() },
                    { "activity", s.Idle ? Lang.T("diam — dikirim saat sesi dipakai lagi") : Fmt.OneLine(s.Activity, 160) }, { "similar", sim },
                    { "id", s.Handle }, { "agent", AgentKinds.Tag(s.Agent) }, { "commands", s.TakesCommands }, { "queue", queue } };
                // Protocol 5: what a queued command waits for
                var held = finished.Find(d => d.SessionId == s.Id && d.Holding);
                if (held != null) { so["wait"] = "held"; so["waitUntil"] = Fmt.UnixMs(held.Hold.UntilUtc); }
                else if (s.State == AgentState.Done || s.State == AgentState.Ready) so["wait"] = "idle";
                // Protocol 6: model and context window from the status line
                SessionUsage u;
                if (usage.TryGetValue(s.Id, out u))
                {
                    if (u.Model.Length > 0) so["model"] = u.Model;
                    if (u.Pct >= 0)
                    {
                        var ctx = new Dictionary<string, object>();
                        if (u.Used >= 0) ctx["used"] = u.Used;
                        if (u.Size > 0) ctx["size"] = u.Size;
                        ctx["pct"] = u.Pct;
                        so["ctx"] = ctx;
                    }
                    if (!double.IsNaN(u.Cost)) so["cost"] = u.Cost;
                }
                ss.Add(so);
            }
            var fin = new List<object>();
            foreach (var d in finished)
                fin.Add(new Dictionary<string, object> {
                    { "id", d.Id }, { "agent", d.Agent }, { "project", d.Project }, { "summary", d.Summary }, { "secs", d.Seconds }, { "failed", d.Failed },
                    { "at", Fmt.UnixMs(d.AtUtc) }, { "hold", d.Holding }, { "until", d.Holding ? Fmt.UnixMs(d.Hold.UntilUtc) : 0L } });
            var state = new Dictionary<string, object> { { "pv", AgentAsk.Protocol }, { "approvals", list }, { "sessions", ss }, { "finished", fin }, { "queueOn", QueueOn() }, { "replyOn", ReplyOn() }, { "chatOn", ChatOn() } };
            // Protocol 6: plan usage and the agents connected on this PC
            var quotaJson = QuotaJson(now);
            if (quotaJson != null) state["quota"] = quotaJson;
            var links = new List<object>();
            foreach (var l in agentLinks) links.Add(new Dictionary<string, object> { { "kind", l.Kind }, { "linked", l.Linked } });
            state["agents"] = links;
            return Json.Encode(state);
        }
    }
}
