using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

/// <summary>
/// Records what every loaded grey primitive holds (its saved meshes) and what a rebuild would bake
/// (generated into temporary meshes; the primitive's own meshes, MeshFilter and MeshCollider are not
/// touched), so two versions of the code can be compared on the same scene.
/// Compiled and run in the editor through the Unity bridge (see RunScript.cs).
///   Run("capture label")      writes Library/GreyReference/label.txt
///   Run("drift label")        saved against rebuilt inside one capture
///   Run("compare labelA labelB")  rebuilt against rebuilt across two captures
/// A compound is generated from its parts' saved meshes, as a rebuild of the compound alone does.
/// </summary>
public static class GreyMeshReference
{
    const BindingFlags k_Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags k_Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    const double k_PositionQuantum = 1e-4;
    const double k_NormalQuantum = 1e-3;
    const double k_RelativeTolerance = 1e-3;
    const double k_AbsoluteTolerance = 1e-3;
    const int k_MaxListed = 60;

    static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

    public static string Run(string args)
    {
        var parts = (args ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0] == "capture") return Capture(parts[1], false);
        if (parts.Length == 3 && parts[0] == "capture" && parts[2] == "reference") return Capture(parts[1], true);
        if (parts.Length == 2 && parts[0] == "drift") return Drift(parts[1]);
        if (parts.Length == 3 && parts[0] == "compare") return Compare(parts[1], parts[2]);
        return "usage: capture <label> [reference] | drift <label> | compare <labelA> <labelB>";
    }

    static string Folder
    {
        get
        {
            string folder = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Library", "GreyReference");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    // ─── Capture ─────────────────────────────────────────────────

    /// <summary>
    /// With <paramref name="referenceCut"/> every Boolean is cut by the chained CsgSolid.Subtract the cell
    /// subtraction replaced (GreyBooleanBake.UseReferenceSubtraction), for a capture to compare against.
    /// </summary>
    static string Capture(string label, bool referenceCut)
    {
        var primitives = UnityEngine.Object.FindObjectsByType<GreyPrimitive>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        var lines = new List<string>(primitives.Length);
        var slowest = new List<KeyValuePair<double, string>>(primitives.Length);
        int errors = 0;
        var total = Stopwatch.StartNew();

        var referenceSwitch = typeof(GreyPrimitive).Assembly.GetType("GreyBooleanBake").GetField("UseReferenceSubtraction", k_Static);
        if (referenceCut && referenceSwitch == null) return "this build has no GreyBooleanBake.UseReferenceSubtraction";
        var invalidate = typeof(GreyPrimitive).GetMethod("InvalidateBooleanBake", k_Instance);
        try
        {
            if (referenceCut) referenceSwitch.SetValue(null, true);
            // A bake that is an input of another keeps its solid; drop them all so every solid is cut in this mode.
            foreach (var primitive in primitives) invalidate.Invoke(primitive, null);
            CaptureAll(primitives, lines, slowest, ref errors);
        }
        finally
        {
            if (referenceCut)
            {
                referenceSwitch.SetValue(null, false);
                foreach (var primitive in primitives) invalidate.Invoke(primitive, null);
            }
        }

        lines.Sort(StringComparer.Ordinal);
        string path = Path.Combine(Folder, label + ".txt");
        File.WriteAllLines(path, lines);

        slowest.Sort((a, b) => b.Key.CompareTo(a.Key));
        var report = new StringBuilder();
        report.Append("captured ").Append(lines.Count).Append(" primitives, ").Append(errors).Append(" errors, ")
            .Append(total.Elapsed.TotalSeconds.ToString("F1", k_Culture)).Append(" s -> ").AppendLine(path);
        report.AppendLine("slowest:");
        for (int i = 0; i < Math.Min(10, slowest.Count); i++)
            report.Append("  ").Append(slowest[i].Key.ToString("F0", k_Culture)).Append(" ms  ").AppendLine(slowest[i].Value);
        return report.ToString();
    }

    static void CaptureAll(GreyPrimitive[] primitives, List<string> lines, List<KeyValuePair<double, string>> slowest, ref int errors)
    {
        foreach (var primitive in primitives)
        {
            string key = Key(primitive);
            var line = new StringBuilder(512);
            line.Append(key).Append('|').Append(primitive.GetType().Name);
            line.Append("|saved.render=").Append(Describe(SavedRenderMesh(primitive)));
            line.Append("|saved.collider=").Append(Describe(primitive.ColliderMesh));

            var render = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            var collider = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            string error = "";
            bool usesCollider = false;
            double ms = 0;
            try
            {
                var watch = Stopwatch.StartNew();
                usesCollider = Generate(primitive, render, collider);
                ms = watch.Elapsed.TotalMilliseconds;
                line.Append("|rebuilt.render=").Append(Describe(render));
                line.Append("|rebuilt.collider=").Append(usesCollider ? Describe(collider) : "none");
            }
            catch (Exception e)
            {
                var cause = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                error = (cause.GetType().Name + ": " + cause.Message).Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');
                errors++;
                line.Append("|rebuilt.render=error|rebuilt.collider=error");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(render);
                UnityEngine.Object.DestroyImmediate(collider);
            }

            line.Append("|ms=").Append(ms.ToString("F1", k_Culture));
            line.Append("|err=").Append(error);
            lines.Add(line.ToString());
            slowest.Add(new KeyValuePair<double, string>(ms, key));
        }
    }

    static Mesh SavedRenderMesh(GreyPrimitive primitive)
    {
        var field = typeof(GreyPrimitive).GetField("_mesh", k_Instance);
        return (Mesh)field.GetValue(primitive);
    }

    /// <summary>Generates what a rebuild bakes. Returns whether the primitive bakes a collider mesh.</summary>
    static bool Generate(GreyPrimitive primitive, Mesh render, Mesh collider)
    {
        var type = typeof(GreyPrimitive);
        var direct = type.GetMethod("GenerateMeshesInto", k_Instance);
        if (direct != null) return (bool)direct.Invoke(primitive, new object[] { render, collider });

        var shown = type.GetMethod("GenerateShownMesh", k_Instance);
        var planar = type.GetMethod("ApplyPlanarUv", k_Instance);
        var flip = type.GetMethod("ApplyFaceFlip", k_Instance);
        var strip = type.GetMethod("StripToCollisionData", k_Static);
        var suppress = type.GetField("_suppressSubdivision", k_Instance);

        type.GetMethod("OnBeforeRebuild", k_Instance).Invoke(primitive, null);
        shown.Invoke(primitive, new object[] { render });
        render.RecalculateBounds();
        planar.Invoke(primitive, new object[] { render });
        flip.Invoke(primitive, new object[] { render });
        if (!primitive.UsesColliderMesh) return false;

        suppress.SetValue(primitive, true);
        try { shown.Invoke(primitive, new object[] { collider }); }
        finally { suppress.SetValue(primitive, false); }
        collider.RecalculateBounds();
        flip.Invoke(primitive, new object[] { collider });
        strip.Invoke(null, new object[] { collider });
        return true;
    }

    static string Key(GreyPrimitive primitive)
    {
        var names = new List<string>(8);
        for (var t = primitive.transform; t != null; t = t.parent)
            names.Add(t.name.Replace('|', '/') + "[" + t.GetSiblingIndex().ToString(k_Culture) + "]");
        names.Reverse();
        return primitive.gameObject.scene.name + ":/" + string.Join("/", names);
    }

    // ─── Mesh record ─────────────────────────────────────────────

    static string Describe(Mesh mesh)
    {
        if (mesh == null) return "none";
        var vertices = mesh.vertices;
        var normals = mesh.normals;
        var uvs = mesh.uv;

        var vertexHash = new ulong[vertices.Length];
        ulong positionHash = Fnv(0);
        for (int i = 0; i < vertices.Length; i++)
        {
            ulong h = Fnv(0);
            h = Mix(h, Quantize(vertices[i].x, k_PositionQuantum));
            h = Mix(h, Quantize(vertices[i].y, k_PositionQuantum));
            h = Mix(h, Quantize(vertices[i].z, k_PositionQuantum));
            vertexHash[i] = h;
            positionHash = Mix(positionHash, (long)h);
        }

        ulong normalHash = Fnv(0);
        foreach (var n in normals)
        {
            normalHash = Mix(normalHash, Quantize(n.x, k_NormalQuantum));
            normalHash = Mix(normalHash, Quantize(n.y, k_NormalQuantum));
            normalHash = Mix(normalHash, Quantize(n.z, k_NormalQuantum));
        }

        ulong uvHash = Fnv(0);
        foreach (var uv in uvs)
        {
            uvHash = Mix(uvHash, Quantize(uv.x, k_PositionQuantum));
            uvHash = Mix(uvHash, Quantize(uv.y, k_PositionQuantum));
        }

        ulong indexHash = Fnv(0);
        ulong triangleSetHash = 0;
        double area = 0, volume = 0;
        var counts = new StringBuilder();
        for (int sm = 0; sm < mesh.subMeshCount; sm++)
        {
            var tris = mesh.GetTriangles(sm);
            if (sm > 0) counts.Append(',');
            counts.Append((tris.Length / 3).ToString(k_Culture));
            indexHash = Mix(indexHash, -1 - sm);
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                indexHash = Mix(indexHash, tris[i]);
                indexHash = Mix(indexHash, tris[i + 1]);
                indexHash = Mix(indexHash, tris[i + 2]);

                ulong a = vertexHash[tris[i]], b = vertexHash[tris[i + 1]], c = vertexHash[tris[i + 2]];
                if (a > b) { ulong s = a; a = b; b = s; }
                if (b > c) { ulong s = b; b = c; c = s; }
                if (a > b) { ulong s = a; a = b; b = s; }
                triangleSetHash += Mix(Mix(Mix(Fnv(sm), (long)a), (long)b), (long)c);

                Vector3 p0 = vertices[tris[i]], p1 = vertices[tris[i + 1]], p2 = vertices[tris[i + 2]];
                double ux = p1.x - p0.x, uy = p1.y - p0.y, uz = p1.z - p0.z;
                double vx = p2.x - p0.x, vy = p2.y - p0.y, vz = p2.z - p0.z;
                double cx = uy * vz - uz * vy, cy = uz * vx - ux * vz, cz = ux * vy - uy * vx;
                area += 0.5 * Math.Sqrt(cx * cx + cy * cy + cz * cz);
                volume += (p0.x * cx + p0.y * cy + p0.z * cz) / 6.0;
            }
        }

        var bounds = mesh.bounds;
        var record = new StringBuilder(256);
        record.Append("v=").Append(vertices.Length.ToString(k_Culture));
        record.Append(";s=").Append(mesh.subMeshCount.ToString(k_Culture));
        record.Append(";t=").Append(counts);
        record.Append(";bc=").Append(Triple(bounds.center));
        record.Append(";bs=").Append(Triple(bounds.size));
        record.Append(";ph=").Append(positionHash.ToString("x16", k_Culture));
        record.Append(";ih=").Append(indexHash.ToString("x16", k_Culture));
        record.Append(";th=").Append(triangleSetHash.ToString("x16", k_Culture));
        record.Append(";nh=").Append(normalHash.ToString("x16", k_Culture));
        record.Append(";uh=").Append(uvHash.ToString("x16", k_Culture));
        record.Append(";a=").Append(area.ToString("F4", k_Culture));
        record.Append(";vol=").Append(volume.ToString("F4", k_Culture));
        return record.ToString();
    }

    static string Triple(Vector3 v) =>
        v.x.ToString("F3", k_Culture) + "," + v.y.ToString("F3", k_Culture) + "," + v.z.ToString("F3", k_Culture);

    static long Quantize(float value, double quantum) => (long)Math.Round(value / quantum);

    static ulong Fnv(long seed) => Mix(14695981039346656037UL, seed);

    static ulong Mix(ulong hash, long value)
    {
        ulong v = (ulong)value;
        for (int i = 0; i < 8; i++)
        {
            hash ^= v & 0xff;
            hash *= 1099511628211UL;
            v >>= 8;
        }
        return hash;
    }

    // ─── Reports ─────────────────────────────────────────────────

    sealed class Entry
    {
        public string key, type, error;
        public Dictionary<string, string> savedRender, savedCollider, rebuiltRender, rebuiltCollider;
    }

    static Dictionary<string, Entry> Load(string label)
    {
        var entries = new Dictionary<string, Entry>();
        foreach (var line in File.ReadAllLines(Path.Combine(Folder, label + ".txt")))
        {
            var fields = line.Split('|');
            var entry = new Entry { key = fields[0], type = fields[1] };
            for (int i = 2; i < fields.Length; i++)
            {
                int eq = fields[i].IndexOf('=');
                string name = fields[i].Substring(0, eq), value = fields[i].Substring(eq + 1);
                if (name == "saved.render") entry.savedRender = ParseRecord(value);
                else if (name == "saved.collider") entry.savedCollider = ParseRecord(value);
                else if (name == "rebuilt.render") entry.rebuiltRender = ParseRecord(value);
                else if (name == "rebuilt.collider") entry.rebuiltCollider = ParseRecord(value);
                else if (name == "err") entry.error = value;
            }
            entries[entry.key] = entry;
        }
        return entries;
    }

    /// <summary>Null for "none"; a record holding only "error" for a failed generation.</summary>
    static Dictionary<string, string> ParseRecord(string value)
    {
        if (value == "none") return null;
        var record = new Dictionary<string, string>();
        if (value == "error") { record["error"] = "1"; return record; }
        foreach (var pair in value.Split(';'))
        {
            int eq = pair.IndexOf('=');
            record[pair.Substring(0, eq)] = pair.Substring(eq + 1);
        }
        return record;
    }

    enum Match { Identical, Reordered, Equivalent, Different, Missing, Error }

    static Match Classify(Dictionary<string, string> a, Dictionary<string, string> b, out string detail)
    {
        detail = "";
        if (a == null && b == null) return Match.Identical;
        if (a == null || b == null) { detail = a == null ? "first has no mesh" : "second has no mesh"; return Match.Missing; }
        if (a.ContainsKey("error") || b.ContainsKey("error")) { detail = "generation failed"; return Match.Error; }

        bool identical = true;
        foreach (var pair in a)
            if (b[pair.Key] != pair.Value) { identical = false; break; }
        if (identical) return Match.Identical;

        if (a["th"] == b["th"] && a["t"] == b["t"] && a["s"] == b["s"] && a["nh"] == b["nh"] && a["uh"] == b["uh"])
        {
            detail = "same triangles, other vertex or index order";
            return Match.Reordered;
        }

        bool close = a["s"] == b["s"]
            && Close(a["a"], b["a"]) && Close(a["vol"], b["vol"])
            && CloseTriple(a["bc"], b["bc"]) && CloseTriple(a["bs"], b["bs"]);
        detail = "v " + a["v"] + "->" + b["v"] + ", t " + a["t"] + "->" + b["t"] + ", s " + a["s"] + "->" + b["s"]
            + ", area " + a["a"] + "->" + b["a"] + ", vol " + a["vol"] + "->" + b["vol"]
            + ", size " + a["bs"] + "->" + b["bs"];
        return close ? Match.Equivalent : Match.Different;
    }

    static bool Close(string a, string b)
    {
        double x = double.Parse(a, k_Culture), y = double.Parse(b, k_Culture);
        return Math.Abs(x - y) <= k_AbsoluteTolerance + k_RelativeTolerance * Math.Max(Math.Abs(x), Math.Abs(y));
    }

    static bool CloseTriple(string a, string b)
    {
        var x = a.Split(',');
        var y = b.Split(',');
        return Close(x[0], y[0]) && Close(x[1], y[1]) && Close(x[2], y[2]);
    }

    static string Drift(string label)
    {
        var entries = Load(label);
        var tally = new Tally("saved against rebuilt, capture '" + label + "'");
        foreach (var entry in entries.Values)
        {
            tally.Add(entry, "render", Classify(entry.savedRender, entry.rebuiltRender, out string renderDetail), renderDetail);
            tally.Add(entry, "collider", Classify(entry.savedCollider, entry.rebuiltCollider, out string colliderDetail), colliderDetail);
        }
        return tally.Write(Path.Combine(Folder, label + ".drift.txt"));
    }

    static string Compare(string labelA, string labelB)
    {
        var a = Load(labelA);
        var b = Load(labelB);
        var tally = new Tally("rebuilt '" + labelA + "' against rebuilt '" + labelB + "'");
        foreach (var entry in a.Values)
        {
            if (!b.TryGetValue(entry.key, out var other))
            {
                tally.Note("only in " + labelA + ": " + entry.key);
                continue;
            }
            tally.Add(entry, "render", Classify(entry.rebuiltRender, other.rebuiltRender, out string renderDetail), renderDetail);
            tally.Add(entry, "collider", Classify(entry.rebuiltCollider, other.rebuiltCollider, out string colliderDetail), colliderDetail);
            if ((entry.error ?? "") != (other.error ?? ""))
                tally.Note("error changed: " + entry.key + ": '" + entry.error + "' -> '" + other.error + "'");
        }
        foreach (var key in b.Keys)
            if (!a.ContainsKey(key)) tally.Note("only in " + labelB + ": " + key);
        return tally.Write(Path.Combine(Folder, labelA + "-vs-" + labelB + ".txt"));
    }

    sealed class Tally
    {
        readonly string _title;
        readonly SortedDictionary<string, int[]> _counts = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        readonly List<string> _details = new List<string>();
        readonly List<string> _notes = new List<string>();

        public Tally(string title) { _title = title; }

        public void Note(string note) => _notes.Add(note);

        public void Add(Entry entry, string which, Match match, string detail)
        {
            string row = entry.type + " " + which;
            if (!_counts.TryGetValue(row, out var counts)) _counts[row] = counts = new int[6];
            counts[(int)match]++;
            if (match != Match.Identical)
                _details.Add(match + " " + which + " " + entry.type + " " + entry.key + (detail.Length > 0 ? " : " + detail : ""));
        }

        public string Write(string path)
        {
            _details.Sort(StringComparer.Ordinal);
            var full = new StringBuilder();
            var summary = new StringBuilder();
            summary.AppendLine(_title);
            summary.AppendLine("row: identical / reordered / equivalent / different / missing / error");
            foreach (var pair in _counts)
                summary.Append("  ").Append(pair.Key).Append(": ").AppendLine(string.Join(" / ", pair.Value));
            foreach (var note in _notes) summary.AppendLine(note);
            full.Append(summary);
            foreach (var detail in _details) full.AppendLine(detail);
            File.WriteAllText(path, full.ToString());

            int listed = 0;
            foreach (var detail in _details)
            {
                if (detail.StartsWith("Reordered", StringComparison.Ordinal) || detail.StartsWith("Equivalent", StringComparison.Ordinal)) continue;
                if (listed++ >= k_MaxListed) break;
                summary.AppendLine(detail);
            }
            summary.Append("full report: ").AppendLine(path);
            return summary.ToString();
        }
    }
}
