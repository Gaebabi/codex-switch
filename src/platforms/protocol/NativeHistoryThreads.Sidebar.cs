using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountDesk;

internal static partial class NativeHistoryThreads
{
    internal sealed record SidebarAgent(string? ParentThreadId, string? Name);
    internal sealed record SidebarEntry(string? Project, string? ProjectName, int ProjectRank, int PinnedRank, int ChatRank, long Recency)
    {
        internal string? Title { get; init; }
        internal SidebarAgent? Agent { get; init; }
    }

    private sealed record SidebarThread(string Id, string? ProjectId, bool Pinned, long Recency,
        string? Cwd, string? Name, string? Title, SidebarAgent? Agent);
    private sealed record SidebarProject(string Id, string Name);
    private static readonly StringComparer WorkspacePathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static IReadOnlyDictionary<string, SidebarEntry> Sidebar(string home, IEnumerable<string> ids)
    {
        var selected = ids.Distinct().Take(64).ToArray();
        if (selected.Length == 0) return new Dictionary<string, SidebarEntry>();
        var preferences = Path.Combine(home, ".codex-global-state.json");
        using var state = new ReadOnlySqlite(Path.Combine(home, "state_5.sqlite"));
        var threads = ReadSidebarThreads(state, selected);
        JsonElement settings = default;
        if (File.Exists(preferences))
        {
            using var stream = new FileStream(preferences, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var contents = JsonDocument.Parse(stream);
            settings = contents.RootElement.Clone();
        }
        var projects = new SidebarProjects(state, settings, home);
        var titles = ResolveTitles(home, threads.Values.Select(thread => (thread.Id, thread.Name, thread.Title)));
        var projectByThread = threads.Values.ToDictionary(thread => thread.Id, projects.Find);
        var pinSetting = Property(settings, "pinned-thread-ids");
        var pinOrder = Ranks(Strings(pinSetting));
        var result = new Dictionary<string, SidebarEntry>();
        foreach (var thread in threads.Values)
        {
            var owner = thread;
            var seen = new HashSet<string> { thread.Id };
            while (owner.Agent?.ParentThreadId is string parentId && threads.TryGetValue(parentId, out var parent) && seen.Add(parentId))
                owner = parent;
            var cyclic = owner.Agent?.ParentThreadId is string last && seen.Contains(last);
            var project = projectByThread[cyclic ? thread.Id : owner.Id];
            var pinned = pinOrder.GetValueOrDefault(thread.Id, pinSetting.ValueKind != JsonValueKind.Array && thread.Pinned ? 0 : int.MaxValue);
            result[thread.Id] = new(project?.Id, project?.Name, projects.ProjectRank(project), pinned, projects.ChatRank(project, thread.Id), thread.Recency)
            {
                Title = titles.GetValueOrDefault(thread.Id),
                Agent = cyclic ? thread.Agent! with { ParentThreadId = null } : thread.Agent
            };
        }
        return result;
    }

    private static Dictionary<string, SidebarThread> ReadSidebarThreads(ReadOnlySqlite state, string[] selected)
    {
        var columns = state.Read("PRAGMA table_info(threads)").Select(row => row[1]).ToHashSet();
        string Column(string name, string fallback = "NULL") => columns.Contains(name) ? "t." + name : fallback;
        var edges = state.Read("PRAGMA table_info(thread_spawn_edges)").Select(row => row[1]).ToHashSet();
        var hasEdges = edges.Contains("child_thread_id") && edges.Contains("parent_thread_id");
        var fields = new[] { "t.id", Column("project_id"), Column("is_pinned", "0"), "COALESCE(" + Column("recency_at_ms") + "," + Column("updated_at_ms") + ",0)",
            Column("cwd"), Column("name"), Column("title"), Column("source"), Column("agent_nickname"), Column("agent_role"),
            hasEdges ? "e.parent_thread_id" : "NULL", Column("thread_source") };
        var query = "SELECT " + string.Join(", ", fields) + " FROM threads AS t " +
            (hasEdges ? "LEFT JOIN thread_spawn_edges AS e ON e.child_thread_id = t.id " : "") + "WHERE t.id IN (";
        var threads = new Dictionary<string, SidebarThread>();
        var seen = selected.ToHashSet();
        var pending = selected;
        for (var depth = 0; depth <= 16 && pending.Length > 0; depth++)
        {
            var next = new List<string>();
            foreach (var row in state.Read(query + string.Join(",", pending.Select(_ => "?")) + ")", pending))
            {
                var id = row[0]!;
                _ = long.TryParse(row[3], out var recency);
                var agent = ReadAgent(id, row[10], row[7], row[8], row[9], row[11] == "subagent");
                threads[id] = new(id, row[1], row[2] == "1", recency, row[4], row[5], row[6], agent);
                if (agent?.ParentThreadId is string parent && seen.Add(parent)) next.Add(parent);
            }
            pending = next.ToArray();
        }
        return threads;
    }

    private static SidebarAgent? ReadAgent(string id, string? edge, string? source, string? nickname, string? role, bool isAgent)
    {
        isAgent |= !string.IsNullOrWhiteSpace(edge) || !string.IsNullOrWhiteSpace(nickname) || !string.IsNullOrWhiteSpace(role);
        string? sourceParent = null;
        if (source?.TrimStart().StartsWith('{') == true)
        {
            try
            {
                using var json = JsonDocument.Parse(source);
                var subagent = Property(json.RootElement, "subagent");
                if (subagent.ValueKind != JsonValueKind.Undefined)
                {
                    isAgent = true;
                    var spawn = Property(subagent, "thread_spawn");
                    sourceParent = Value(spawn, "parent_thread_id");
                    nickname ??= Value(spawn, "agent_nickname");
                    role ??= Value(spawn, "agent_role");
                }
            }
            catch (JsonException) { /* The native edge and nickname remain independent evidence. */ }
        }
        if (!isAgent) return null;
        var parent = edge ?? sourceParent;
        if (parent == id || string.IsNullOrWhiteSpace(parent) || (edge != null && sourceParent != null && edge != sourceParent))
            parent = null;
        var name = string.IsNullOrWhiteSpace(nickname) ? role : nickname;
        return new(parent, string.IsNullOrWhiteSpace(name) ? null : name);
    }

    private sealed class SidebarProjects
    {
        private readonly JsonElement _aliases, _assignments, _membershipHosts;
        private readonly HashSet<string> _projectless;
        private readonly Dictionary<string, string> _workspaceHints;
        private readonly Dictionary<string, SidebarProject> _projects = new();
        private readonly (string Path, SidebarProject? Project)[] _roots;
        private readonly Dictionary<string, int> _projectRanks;
        private readonly Dictionary<string, Dictionary<string, int>> _threadRanks;
        private readonly ILookup<string, SidebarProject> _orderedThreads;

        internal SidebarProjects(ReadOnlySqlite state, JsonElement settings, string home)
        {
            var aliases = Property(settings, "app-server-project-id-by-legacy-project-id-by-host");
            var homePath = NormalizeWorkspace(home);
            _aliases = Property(aliases, "local:" + home);
            if (_aliases.ValueKind == JsonValueKind.Undefined && homePath != null)
                _aliases = Members(aliases).FirstOrDefault(p => p.Name.StartsWith("local:", StringComparison.Ordinal) &&
                    WorkspacePathComparer.Equals(NormalizeWorkspace(p.Name[6..]), homePath)).Value;
            _assignments = Property(settings, "thread-project-assignments");
            _membershipHosts = Property(settings, "thread-project-membership-host-ids");
            _projectless = Strings(Property(settings, "projectless-thread-ids")).ToHashSet();
            _workspaceHints = DesktopValues(settings, "thread-workspace-root-hints").SelectMany(Members)
                .Where(p => p.Value.ValueKind == JsonValueKind.String)
                .Select(p => (p.Name, Path: NormalizeWorkspace(p.Value.GetString())))
                .Where(p => p.Path != null).GroupBy(p => p.Name)
                .Select(group => (group.Key, Paths: group.Select(p => p.Path!).Distinct(WorkspacePathComparer).ToArray()))
                .Where(group => group.Paths.Length == 1).ToDictionary(group => group.Key, group => group.Paths[0]);

            var roots = new List<(string Path, SidebarProject Project, bool Declared)>();
            var columns = state.Read("PRAGMA table_info(projects)").Select(row => row[1]).ToHashSet();
            var nativeOrder = new List<string>();
            if (columns.Contains("id") && columns.Contains("name"))
                foreach (var row in state.Read("SELECT id, name FROM projects ORDER BY " + (columns.Contains("position") ? "position, id" : "id")))
                    if (row[0] is string id && !string.IsNullOrWhiteSpace(row[1]))
                    {
                        _projects.Add(id, new(id, row[1]!));
                        nativeOrder.Add(id);
                    }
            var rootColumns = state.Read("PRAGMA table_info(project_roots)").Select(row => row[1]).ToHashSet();
            if (rootColumns.Contains("project_id") && rootColumns.Contains("path"))
                foreach (var row in state.Read("SELECT project_id, path FROM project_roots"))
                    if (row[0] is string id && _projects.TryGetValue(id, out var project) && NormalizeWorkspace(row[1]) is string path)
                        roots.Add((path, project, true));

            foreach (var definition in Members(Property(settings, "local-projects")))
            {
                var id = Key(definition.Name);
                var name = Value(definition.Value, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                _projects.TryAdd(id, new(id, name));
                foreach (var rawPath in Strings(Property(definition.Value, "rootPaths")))
                    if (NormalizeWorkspace(rawPath) is string path) roots.Add((path, _projects[id], true));
            }
            var workspaceOrder = new List<string>();
            foreach (var raw in DesktopValues(settings, "electron-saved-workspace-roots").SelectMany(Strings).Distinct())
            {
                if (NormalizeWorkspace(raw) is not string path) continue;
                // The desktop's saved workspace order uses the SHA-256 prefix of the original path string.
                var id = Key("local-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32]);
                var name = Path.GetFileName(path);
                _projects.TryAdd(id, new(id, name.Length > 0 ? name : path));
                workspaceOrder.Add(id);
                roots.Add((path, _projects[id], false));
            }
            _roots = roots.GroupBy(root => root.Path, WorkspacePathComparer)
                .OrderByDescending(group => group.Key.Length)
                .Select(group =>
                {
                    var declared = group.Any(root => root.Declared);
                    var choices = group.Where(root => root.Declared == declared).Select(root => root.Project).Distinct().ToArray();
                    return (group.Key, choices.Length == 1 ? choices[0] : null);
                }).ToArray();
            _projectRanks = Ranks(Strings(Property(settings, "pinned-project-ids")).Concat(Strings(Property(settings, "project-order")))
                .Select(Key).Concat(workspaceOrder).Concat(nativeOrder));
            _threadRanks = Members(Property(settings, "sidebar-project-thread-orders"))
                .GroupBy(order => Key(order.Name)).Where(group => _projects.ContainsKey(group.Key))
                .ToDictionary(group => group.Key, group => Ranks(group.OrderByDescending(order => order.Name == group.Key)
                    .SelectMany(order => Strings(Property(order.Value, "threadIds")))));
            _orderedThreads = _threadRanks.SelectMany(pair => pair.Value.Keys.Select(thread => (Thread: thread, Project: _projects[pair.Key])))
                .ToLookup(pair => pair.Thread, pair => pair.Project);
        }

        private string Key(string id) => Value(_aliases, id) ?? id;
        private SidebarProject? ById(string? id) => id == null ? null : _projects.GetValueOrDefault(Key(id));
        internal int ProjectRank(SidebarProject? project) => project == null ? int.MaxValue : _projectRanks.GetValueOrDefault(project.Id, int.MaxValue);
        internal int ChatRank(SidebarProject? project, string id) => project == null ? int.MaxValue :
            _threadRanks.GetValueOrDefault(project.Id)?.GetValueOrDefault(id, int.MaxValue) ?? int.MaxValue;

        internal SidebarProject? Find(SidebarThread thread)
        {
            if (ById(thread.ProjectId) is { } native) return native;
            var host = Value(_membershipHosts, thread.Id);
            var assignment = Property(_assignments, thread.Id);
            if (host is not (null or "local") || Value(assignment, "projectKind") is not (null or "local")) return null;
            if (ById(Value(assignment, "projectId")) is { } assigned) return assigned;
            if (_projectless.Contains(thread.Id)) return null;
            return ByPath(_workspaceHints.GetValueOrDefault(thread.Id)) ?? ByPath(NormalizeWorkspace(thread.Cwd))
                ?? (_orderedThreads[thread.Id].Take(2).ToArray() is [var ordered] ? ordered : null);
        }

        private SidebarProject? ByPath(string? path)
        {
            if (path == null) return null;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var root in _roots)
                if (path.Equals(root.Path, comparison) || path.StartsWith(Path.EndsInDirectorySeparator(root.Path) ? root.Path : root.Path + Path.DirectorySeparatorChar, comparison))
                    return root.Project;
            return null;
        }
    }

    private static string? NormalizeWorkspace(string? path)
    {
        if (path == null) return null;
        if (OperatingSystem.IsWindows())
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        }
        if (!Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private static JsonElement Property(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var member) ? member : default;
    private static string? Value(JsonElement value, string key) =>
        Property(value, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static IEnumerable<JsonProperty> Members(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? value.EnumerateObject() : Enumerable.Empty<JsonProperty>();
    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)
        : Enumerable.Empty<string>();
    private static IEnumerable<JsonElement> DesktopValues(JsonElement settings, string key)
    {
        yield return Property(settings, key);
        foreach (var property in Members(settings))
            if (property.Name.StartsWith("electron-owner-value:" + key + ":", StringComparison.Ordinal)) yield return property.Value;
    }
    private static Dictionary<string, int> Ranks(IEnumerable<string> ids) =>
        ids.Distinct().Select((id, rank) => (id, rank)).ToDictionary(pair => pair.id, pair => pair.rank);
}
