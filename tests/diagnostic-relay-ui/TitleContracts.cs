using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexAccountDesk;

internal static class TitleContracts
{
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close_v2(IntPtr database);

    private static void CreateFixture(string directory, string sql)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "state_5.sqlite");
        var opened = sqlite3_open_v2(path, out var db, 2 | 4, IntPtr.Zero);
        try
        {
            if (opened != 0 || sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                throw new IOException("Could not initialize the fake native title database.");
        }
        finally { if (db != IntPtr.Zero) sqlite3_close_v2(db); }
    }

    internal static IReadOnlyDictionary<string, string> Verify(string root)
    {
        var native = Path.Combine(root, "native-titles");
        CreateFixture(native, """
            CREATE TABLE threads(id TEXT PRIMARY KEY, title TEXT, name TEXT);
            INSERT INTO threads VALUES ('chat-a', 'Original prompt preview', 'Saved Codex title');
            INSERT INTO threads VALUES ('chat-b', 'Second prompt preview', NULL);
            INSERT INTO threads VALUES ('chat-plain', 'Legacy title', '');
            INSERT INTO threads VALUES ('chat-empty', NULL, NULL);
            """);
        string Index(string id, string title) => JsonSerializer.Serialize(new { id, thread_name = title });
        File.WriteAllLines(Path.Combine(native, "session_index.jsonl"), new[]
        {
            Index("chat-a", "Outdated index title"), Index("chat-b", "Older name"),
            "[]", Index("chat-b", "Current indexed title"), Index("orphan", "Stale index entry"), "{"
        });
        var dbPath = Path.Combine(native, "state_5.sqlite");
        var before = File.ReadAllBytes(dbPath);
        var titles = NativeHistoryThreads.Sidebar(native, ["chat-a", "chat-b", "chat-plain", "chat-empty", "orphan", "ephemeral"])
            .ToDictionary(pair => pair.Key, pair => pair.Value.Title!);
        if (titles.Count != 4 || titles["chat-a"] != "Saved Codex title" || titles["chat-b"] != "Current indexed title" ||
            titles["chat-plain"] != "Legacy title" || titles["chat-empty"] != "" || !before.SequenceEqual(File.ReadAllBytes(dbPath)))
            throw new Exception("Exact native display titles, legacy fallback or read-only behavior changed.");
        var legacy = Path.Combine(root, "legacy-native-titles");
        CreateFixture(legacy, "CREATE TABLE threads(id TEXT PRIMARY KEY,title TEXT); INSERT INTO threads VALUES('chat-a','Old schema title');");
        if (NativeHistoryThreads.Sidebar(legacy, ["chat-a"])["chat-a"].Title != "Old schema title")
            throw new Exception("Legacy title lookup requires the new name column.");
        var sidebar = Path.Combine(root, "native-sidebar");
        CreateFixture(sidebar, """
            CREATE TABLE threads(id TEXT PRIMARY KEY, project_id TEXT, is_pinned INTEGER, recency_at_ms INTEGER);
            CREATE TABLE projects(id TEXT PRIMARY KEY, name TEXT, position INTEGER);
            INSERT INTO projects VALUES ('p1','First native project',0), ('p2','Second native project',1);
            INSERT INTO threads VALUES ('a','p1',0,100), ('b','p2',0,200), ('c','p2',0,300), ('d',NULL,1,400);
            """);
        File.WriteAllText(Path.Combine(sidebar, ".codex-global-state.json"), """
            {"pinned-thread-ids":["a"],"project-order":["p2","p1"],"sidebar-project-thread-orders":{"p2":{"threadIds":["b","c"]}}}
            """);
        var display = NativeHistoryThreads.Sidebar(sidebar, ["a", "b", "c", "d", "missing"]);
        if (display.Count != 4 || display["a"].PinnedRank != 0 || display["d"].PinnedRank != int.MaxValue ||
            display["b"] is not { ProjectName: "Second native project", ProjectRank: 0, ChatRank: 0 } ||
            display["c"] is not { ChatRank: 1, Recency: 300 })
            throw new Exception("Inspector order does not follow the native sidebar state.");
        return titles;
    }

    internal static IReadOnlyDictionary<string, NativeHistoryThreads.SidebarEntry> VerifyWorkspaceSidebar(string root)
    {
        var home = Path.Combine(root, "workspace-sidebar");
        var outer = Path.Combine(root, "Workspaces");
        var inner = Path.Combine(outer, "Game Studio");
        var named = Path.Combine(outer, "Apps");
        var worktree = Path.Combine(root, "Detached checkout", "Task");
        var unlinked = Path.Combine(root, "Unlinked checkout");
        var workspaceId = "local-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(inner))).ToLowerInvariant()[..32];
        string Sql(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var nestedSource = JsonSerializer.Serialize(new { subagent = new { thread_spawn = new { parent_thread_id = "child-scan", agent_role = "reviewer" } } });
        CreateFixture(home, $"""
            CREATE TABLE threads(id TEXT PRIMARY KEY, cwd TEXT, name TEXT, title TEXT, project_id TEXT,
              is_pinned INTEGER, updated_at_ms INTEGER, source TEXT, agent_nickname TEXT, agent_role TEXT, attached_thread_parent_id TEXT, thread_source TEXT);
            CREATE TABLE projects(id TEXT PRIMARY KEY, name TEXT, position INTEGER);
            CREATE TABLE project_roots(project_id TEXT, path TEXT);
            CREATE TABLE thread_spawn_edges(child_thread_id TEXT PRIMARY KEY, parent_thread_id TEXT, status TEXT);
            INSERT INTO projects VALUES ('native-named','App Family',0);
            INSERT INTO project_roots VALUES ('native-named',{Sql(named)});
            INSERT INTO threads(id,cwd,name,title,project_id,is_pinned,updated_at_ms,source,agent_nickname) VALUES
              ('main-saved',{Sql(@"\\?\" + Path.Combine(inner, "Dashboard"))},'Dashboard planning','Old prompt',NULL,0,400,'vscode',NULL),
              ('hint-worktree',{Sql(worktree)},'Hints',NULL,NULL,0,200,'vscode',NULL),
              ('ordered-worktree',{Sql(unlinked)},'Ordered workspace',NULL,NULL,0,100,'vscode',NULL),
              ('native-project',{Sql(named)},NULL,'Named project',NULL,0,50,'vscode',NULL),
              ('native-moved',{Sql(inner)},'Moved','', 'native-named',0,60,'vscode',NULL),
              ('legacy-assigned',{Sql(worktree)},'Legacy assignment','',NULL,0,70,'vscode',NULL),
              ('near-prefix',{Sql(outer + "-copy")},NULL,NULL,NULL,0,80,'vscode',NULL),
              ('projectless',{Sql(inner)},NULL,NULL,NULL,0,90,'vscode',NULL),
              ('remote',{Sql(inner)},NULL,NULL,NULL,0,91,'vscode',NULL),
              ('child-scan',{Sql(named)},NULL,'',NULL,0,500,'vscode','Scout'),
              ('child-nested',{Sql(named)},NULL,'',NULL,0,600,{Sql(nestedSource)},NULL),
              ('orphan',{Sql(named)},NULL,NULL,NULL,0,601,'vscode','Isolated agent'),
              ('attached-peer',{Sql(inner)},'Side chat',NULL,NULL,0,602,'vscode',NULL),
              ('cycle-a',{Sql(inner)},NULL,NULL,NULL,0,610,'vscode','Cycle A'),
              ('cycle-b',{Sql(inner)},NULL,NULL,NULL,0,620,'vscode','Cycle B');
            UPDATE threads SET attached_thread_parent_id = 'main-saved' WHERE id = 'attached-peer';
            INSERT INTO threads(id, thread_source) VALUES ('source-only', 'subagent');
            INSERT INTO thread_spawn_edges VALUES ('child-scan','main-saved','closed'), ('orphan','missing-parent','active'),
              ('cycle-a','cycle-b','active'), ('cycle-b','cycle-a','active');
            """);
        object Order(params string[] threadIds) => new { threadIds };
        File.WriteAllText(Path.Combine(home, ".codex-global-state.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["electron-owner-value:electron-saved-workspace-roots:fixture"] = new[] { outer, inner, named },
            ["electron-owner-value:thread-workspace-root-hints:fixture"] = new Dictionary<string, string> { ["hint-worktree"] = inner.ToUpperInvariant() },
            ["app-server-project-id-by-legacy-project-id-by-host"] = new Dictionary<string, object>
            {
                ["local:" + home.ToUpperInvariant() + Path.DirectorySeparatorChar] = new Dictionary<string, string>
                {
                    [workspaceId] = "native-inner", ["legacy-named"] = "native-legacy"
                }
            },
            ["project-order"] = new[] { workspaceId, "native-named", "legacy-named" },
            ["sidebar-project-thread-orders"] = new Dictionary<string, object> { [workspaceId] = Order("ordered-worktree", "main-saved") },
            ["projectless-thread-ids"] = new[] { "projectless" },
            ["thread-project-membership-host-ids"] = new Dictionary<string, string> { ["remote"] = "remote-fixture" },
            ["thread-project-assignments"] = new Dictionary<string, object>
            {
                ["legacy-assigned"] = new { projectKind = "local", projectId = "legacy-named" }
            },
            ["local-projects"] = new Dictionary<string, object> { ["legacy-named"] = new { name = "Legacy project", rootPaths = new[] { worktree } } },
            ["pinned-thread-ids"] = new[] { "native-project", "main-saved" }
        }));
        File.WriteAllText(Path.Combine(home, "session_index.jsonl"), """{"id":"native-project","thread_name":"Saved app title"}""");
        var requested = new[] { "child-nested", "native-project", "native-moved", "hint-worktree", "ordered-worktree", "legacy-assigned",
            "near-prefix", "projectless", "remote", "attached-peer", "orphan", "cycle-a", "source-only", "unmatched" };
        var db = Path.Combine(home, "state_5.sqlite");
        var before = File.ReadAllBytes(db);
        var sidebar = NativeHistoryThreads.Sidebar(home, requested);
        if (sidebar["main-saved"] is not { Project: "native-inner", ProjectName: "Game Studio", ProjectRank: 0, ChatRank: 1, PinnedRank: 1, Title: "Dashboard planning" } ||
            sidebar["hint-worktree"].Project != "native-inner" ||
            sidebar["ordered-worktree"] is not { Project: "native-inner", ChatRank: 0 } ||
            sidebar["native-project"] is not { ProjectName: "App Family", PinnedRank: 0, Title: "Saved app title" } ||
            sidebar["native-moved"].Project != "native-named" ||
            sidebar["legacy-assigned"] is not { Project: "native-legacy", ProjectName: "Legacy project" } ||
            new[] { "near-prefix", "projectless", "remote" }.Any(id => sidebar[id].Project != null))
            throw new Exception("Native workspace order, explicit memberships or root boundaries were lost.");
        if (sidebar["child-scan"] is not { Project: "native-inner", Agent: { ParentThreadId: "main-saved", Name: "Scout" } } ||
            sidebar["child-nested"] is not { Project: "native-inner", Agent: { ParentThreadId: "child-scan", Name: "reviewer" } } ||
            sidebar["attached-peer"].Agent != null ||
            sidebar["source-only"].Agent is not { ParentThreadId: null, Name: null } ||
            sidebar["cycle-a"].Agent?.ParentThreadId != null || sidebar["cycle-b"].Agent?.ParentThreadId != null ||
            sidebar["orphan"].Agent?.ParentThreadId != "missing-parent" || sidebar.ContainsKey("missing-parent") || sidebar.ContainsKey("unmatched") ||
            !before.SequenceEqual(File.ReadAllBytes(db)))
            throw new Exception("Exact child affiliations, missing IDs, cycles or read-only behavior changed.");
        return sidebar;
    }
}
