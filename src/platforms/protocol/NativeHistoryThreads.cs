using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CodexAccountDesk;

internal static partial class NativeHistoryThreads
{
    internal sealed record Entry(string Id, string Path, string? Model);

    private static Dictionary<string, string> ResolveTitles(string home, IEnumerable<(string Id, string? Name, string? Title)> rows)
    {
        var titles = new Dictionary<string, string>();
        var fallbacks = new Dictionary<string, string>();
        foreach (var (id, name, title) in rows)
        {
            if (!string.IsNullOrWhiteSpace(name)) titles[id] = name;
            else fallbacks[id] = title ?? "";
        }
        if (fallbacks.Count > 0)
        {
            var index = Path.Combine(home, "session_index.jsonl");
            if (File.Exists(index))
            {
                using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is string line)
                {
                    // The native client can append to this index while it is read.
                    try
                    {
                        using var record = JsonDocument.Parse(line);
                        if (record.RootElement.ValueKind != JsonValueKind.Object) continue;
                        var id = JsonValue.String(record.RootElement, "id");
                        var name = JsonValue.String(record.RootElement, "thread_name");
                        if (id != null && fallbacks.ContainsKey(id) && !string.IsNullOrWhiteSpace(name)) titles[id] = name;
                    }
                    catch (JsonException) { }
                }
            }
            foreach (var fallback in fallbacks) titles.TryAdd(fallback.Key, fallback.Value);
        }
        return titles;
    }
    internal static IReadOnlyList<Entry> Read(string home, string? thread)
    {
        using var state = new ReadOnlySqlite(Path.Combine(home, "state_5.sqlite"));
        var rows = thread == null
            ? state.Read("SELECT id, rollout_path, model FROM threads WHERE model_provider = 'openai'")
            : state.Read("SELECT id, rollout_path, model FROM threads WHERE model_provider = 'openai' AND id = ?", thread);
        return rows.Select(row => new Entry(row[0]!, row[1]!, row[2])).ToArray();
    }
}
