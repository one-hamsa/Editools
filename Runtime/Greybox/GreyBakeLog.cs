#if UNITY_EDITOR
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// While <see cref="Enabled"/>, logs one Console line per editor update that baked grey primitives: which
/// ones, how often, and whether as a draft or live only (not persisted). An action that bakes the same
/// primitive twice shows as "x2". Off by default; not kept across a script reload.
/// </summary>
public static class GreyBakeLog
{
    struct Entry
    {
        public string name;
        public int persisted, live, draft;
    }

    static readonly List<Entry> s_entries = new List<Entry>(16);
    static readonly Dictionary<EntityId, int> s_entryOfPrimitive = new Dictionary<EntityId, int>(16);
    static bool s_scheduled;

    public static bool Enabled { get; set; }

    internal static void Record(GreyPrimitive primitive, bool draft, bool persisted)
    {
        if (!Enabled) return;
        EntityId id = primitive.GetEntityId();
        if (!s_entryOfPrimitive.TryGetValue(id, out int index))
        {
            index = s_entries.Count;
            s_entryOfPrimitive.Add(id, index);
            s_entries.Add(new Entry { name = primitive.name });
        }
        var entry = s_entries[index];
        if (draft) entry.draft++;
        else if (persisted) entry.persisted++;
        else entry.live++;
        s_entries[index] = entry;

        if (s_scheduled) return;
        s_scheduled = true;
        EditorApplication.update += Flush;
    }

    static void Flush()
    {
        EditorApplication.update -= Flush;
        s_scheduled = false;

        int total = 0;
        var text = new StringBuilder(256);
        foreach (var entry in s_entries)
        {
            int count = entry.persisted + entry.live + entry.draft;
            total += count;
            text.Append(text.Length == 0 ? "" : ", ").Append('\'').Append(entry.name).Append("' x").Append(count);
            if (entry.draft > 0) text.Append(" (").Append(entry.draft).Append(" draft)");
            if (entry.live > 0) text.Append(" (").Append(entry.live).Append(" live)");
        }
        s_entries.Clear();
        s_entryOfPrimitive.Clear();
        Debug.Log($"[GreyBake] {total} bakes this update: {text}");
    }
}
#endif
