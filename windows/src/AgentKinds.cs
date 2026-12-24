using System;
using System.Collections.Generic;
using System.Text;

namespace AgentBridge
{
    // One hook: the agent's event, the bridge's (Claude Code) event
    class AgentHook
    {
        public string Event, As;
        public bool Tool, Reply;

        public AgentHook(string ev, string ab) { Event = ev; As = ab; }
    }

    // Adapter as data: file, shape, events (same table as desktop/internal/agents)
    class AgentKind
    {
        public string Id, Label, Tag;
        // Config file: <home>\<Dir>\<File>, or <HomeEnv>\<File>
        public string Dir, File, HomeEnv;
        public string Group = "hooks";
        public string Matcher;
        // Templates: $relay $reply $ev $exe $id
        public string Cmd = "$relay$reply";
        // Linux side: $exe is the relay prefix
        public string LinuxCmd = "$exe $id$reply";
        // Handler fields; "$cmd" "$timeout" filled in
        public object[] Handler = { "type", "command", "command", "$cmd", "timeout", "$timeout" };
        public int Timeout = 10, ReplyTimeout = 130;
        // cfgdir, cfgfile, path:<name>
        public string[] Present;
        public string NeedDir, Note = "pantau saja · berlaku di sesi baru";
        public bool KeepFile, Offered = true, Linux;
        // Payload already in Claude Code's schema
        public bool Native;
        // No PostToolUse: count at PreToolUse
        public bool TallyPre;
        public AgentHook[] Hooks;

        public AgentHook Hook(string ev)
        {
            foreach (var h in Hooks) if (h.Event == ev) return h;
            return null;
        }
    }

    static class AgentKinds
    {
        static AgentHook H(string ev, string ab) { return new AgentHook(ev, ab); }
        static AgentHook T(string ev, string ab) { return new AgentHook(ev, ab) { Tool = true }; }

        public static readonly AgentKind[] All =
        {
            new AgentKind
            {
                Id = "codex", Label = "Codex CLI", Tag = "Codex", Dir = ".codex", File = "hooks.json", HomeEnv = "CODEX_HOME",
                Matcher = "*", Present = new[] { "cfgdir" }, NeedDir = "Folder Codex tidak ditemukan", Note = "percayai lewat /hooks di Codex",
                Native = true, TallyPre = true, Linux = true,
                Hooks = new[] { H("SessionStart", "SessionStart"), H("UserPromptSubmit", "UserPromptSubmit"), T("PreToolUse", "PreToolUse"),
                                new AgentHook("PermissionRequest", "PermissionRequest") { Tool = true, Reply = true }, H("Stop", "Stop") },
            },
            // Gemini CLI has no permission event that can be answered: monitor only
            new AgentKind
            {
                Id = "gemini", Label = "Gemini CLI", Tag = "Gemini", Dir = ".gemini", File = "settings.json", KeepFile = true,
                Matcher = ".*", Cmd = "cmd /c $relay --json", LinuxCmd = "$exe $id --json", Timeout = 5000, ReplyTimeout = 5000,
                Handler = new object[] { "name", "agent-bridge", "type", "command", "command", "$cmd", "timeout", "$timeout" },
                Present = new[] { "cfgfile", "cfgdir", "path:gemini" },
                Hooks = new[] { H("SessionStart", "SessionStart"), H("BeforeAgent", "UserPromptSubmit"), T("BeforeTool", "PreToolUse"),
                                T("AfterTool", "PostToolUse"), H("Notification", "Notification"), H("AfterAgent", "Stop"), H("SessionEnd", "SessionEnd") },
            },
            // Windows uses http hooks for Claude Code; WSL and SSH use these
            new AgentKind
            {
                Id = "claude", Label = "Claude Code", Tag = "Claude", Dir = ".claude", File = "settings.json", Offered = false, KeepFile = true,
                Native = true, Linux = true, Present = new[] { "cfgdir" },
                Hooks = new[] { H("UserPromptSubmit", "UserPromptSubmit"), new AgentHook("PreToolUse", "PreToolUse") { Reply = true }, H("PostToolUse", "PostToolUse"),
                                H("PostToolUseFailure", "PostToolUseFailure"), new AgentHook("PermissionRequest", "PermissionRequest") { Reply = true },
                                H("Notification", "Notification"), H("Stop", "Stop"), H("StopFailure", "StopFailure"), H("SessionEnd", "SessionEnd") },
            },
        };

        public static AgentKind Find(string id)
        {
            foreach (var k in All) if (k.Id == id) return k;
            return null;
        }

        public static bool TallyPre(string id) { var k = Find(id); return k != null && k.TallyPre; }

        // Short label on cards
        public static string Tag(string id) { var k = Find(id); return k != null ? k.Tag : "Claude"; }


        // Other agents' events as Claude Code events; false = drop
        public static bool Normalize(HookEvent ev)
        {
            var k = Find(ev.Agent);
            if (k == null) return false;
            if (k.Native) return true;
            var h = k.Hook(ev.Name);
            if (h == null) return false;
            ev.Name = h.As;
            ev.Data["hook_event_name"] = ev.Name;
            return true;
        }

        // $words replaced once, values never rescanned
        public static string Expand(string template, Dictionary<string, string> vars)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < template.Length; i++)
            {
                if (template[i] == '$')
                {
                    int j = i + 1;
                    while (j < template.Length && char.IsLetter(template[j])) j++;
                    string v;
                    if (j > i + 1 && vars.TryGetValue(template.Substring(i + 1, j - i - 1), out v)) { sb.Append(v); i = j - 1; continue; }
                }
                sb.Append(template[i]);
            }
            return sb.ToString();
        }
    }
}
