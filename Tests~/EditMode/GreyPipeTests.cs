// Edit-mode test battery for Greypipe Shell Width and Greypipe Booleans (pipe cut by boxes).
// Not part of the project build: run through the Unity bridge. Entry point: GreyPipeTests.RunAll().
// It builds every scenario under one temporary root object "__GreyPipeTests__" in the active scene and
// leaves it there for inspection. GreyPipeTests.Cleanup() deletes the root. Nothing is saved.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

public static class GreyPipeTests
{
    public const string RootName = "__GreyPipeTests__";
    const BindingFlags k_All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    static StringBuilder s_report;
    static int s_failures, s_warnings, s_scenario;
    static Transform s_root;
    static List<string> s_logs = new List<string>();
    static System.Random s_random;

    // ─── Entry points ───────────────────────────────────────────

    public static string RunAll() => Run(null);

    /// <summary>Runs the scenarios whose name contains <paramref name="filter"/> (null = all).</summary>
    public static string Run(string filter)
    {
        s_report = new StringBuilder();
        s_failures = 0; s_warnings = 0; s_scenario = 0;
        s_random = new System.Random(12345);
        var previousSelection = Selection.objects;
        Application.logMessageReceived += OnLog;
        try
        {
            Cleanup();
            var rootGo = new GameObject(RootName);
            rootGo.transform.position = new Vector3(0f, 200f, 0f);
            rootGo.AddComponent<GreyPrimitiveManager>();
            s_root = rootGo.transform;

            foreach (var scenario in Scenarios())
            {
                if (filter != null && scenario.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                RunScenario(scenario);
            }
        }
        catch (Exception e)
        {
            s_failures++;
            s_report.AppendLine("EXCEPTION in harness: " + e);
        }
        finally
        {
            Application.logMessageReceived -= OnLog;
            Selection.objects = previousSelection;
        }
        s_report.Insert(0, $"GreyPipeTests: {s_scenario} scenarios, {s_failures} FAIL, {s_warnings} WARN\n");
        string text = s_report.ToString();
        string folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), "Library/grey-pipe-tests");
        System.IO.Directory.CreateDirectory(folder);
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "report.txt"), text);
        return text;
    }

    public static void Cleanup()
    {
        var existing = GameObject.Find(RootName);
        while (existing != null)
        {
            UnityEngine.Object.DestroyImmediate(existing);
            existing = GameObject.Find(RootName);
        }
    }

    static void OnLog(string condition, string stackTrace, LogType type)
    {
        if (type == LogType.Log) return;
        s_logs.Add(type + ": " + condition + (type == LogType.Exception || type == LogType.Error ? "\n" + FirstLines(stackTrace, 6) : ""));
    }

    static string FirstLines(string text, int count)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var lines = text.Split('\n');
        return string.Join("\n", lines, 0, Math.Min(count, lines.Length));
    }

    // ─── Scenario description ───────────────────────────────────

    class Op
    {
        public Vector3 position, euler, size = Vector3.one;
        public Op(Vector3 position, Vector3 size, Vector3 euler = default) { this.position = position; this.size = size; this.euler = euler; }
    }

    class Scenario
    {
        public string name;
        // 'arc' is the swept angle; the pipe covers arcStart to arcStart + arc.
        public float girth = 0.5f, shell, arc = 360f, arcStart, length = 5f;
        public bool startCap, endCap, doubleSided;
        public Vector3[] path;          // local positions; null = straight along Z with 'length'
        public float[] girths;          // per-vertex girth multipliers
        public Vector3 scale = Vector3.one, euler;
        public Vector3 offset;          // extra world offset of the scenario
        public float density = 1f;      // manager vertex density
        public float subdiv = 1f;       // pipe subdivision multiplier
        public List<Op> ops = new List<Op>();
        public bool pipeIsOperator;     // box - pipe instead of pipe - box (first op is the box Subject)
        public bool cutMaterial;
        public float surfaceEps = 2e-3f;
        public bool extras;             // run the interaction checks (draft, shell change, undo, explode)
        public bool ClosedResult => shell > 0f || (startCap && endCap && arc >= 360f);
    }

    static IEnumerable<Scenario> Scenarios()
    {
        var window = new Op(new Vector3(0.45f, 0f, 0f), new Vector3(0.6f, 0.6f, 1.2f));
        var through = new Op(Vector3.zero, new Vector3(1.6f, 1.6f, 1f));

        // Mesh only (no Boolean)
        yield return new Scenario { name = "M01 default pipe" };
        yield return new Scenario { name = "M02 caps no shell", startCap = true, endCap = true };
        yield return new Scenario { name = "M03 shell open ends", shell = 0.12f };
        yield return new Scenario { name = "M04 shell start cap", shell = 0.12f, startCap = true };
        yield return new Scenario { name = "M05 shell both caps", shell = 0.12f, startCap = true, endCap = true };
        yield return new Scenario { name = "M06 shell arc 180", shell = 0.1f, arc = 180f };
        yield return new Scenario { name = "M07 shell arc 270 caps", shell = 0.1f, arc = 270f, startCap = true, endCap = true };
        yield return new Scenario { name = "M08 arc 200 no shell caps", arc = 200f, startCap = true, endCap = true };
        yield return new Scenario { name = "M09 shell wider than radius", shell = 2f };
        yield return new Scenario { name = "M10 shell taper bend", shell = 0.1f, path = Bend(), girths = new[] { 1f, 0.5f, 1.4f } };
        yield return new Scenario { name = "M11 shell caps thicker than pipe", shell = 0.4f, girth = 1f, length = 0.6f, startCap = true, endCap = true };
        yield return new Scenario { name = "M12 double sided no shell", doubleSided = true };
        yield return new Scenario { name = "M13 double sided with shell", doubleSided = true, shell = 0.1f };
        yield return new Scenario { name = "M14 shell scaled rotated", shell = 0.1f, scale = new Vector3(1.6f, 0.8f, 1.2f), euler = new Vector3(20f, 40f, 10f) };
        yield return new Scenario { name = "M15 shell density 0", shell = 0.1f, density = 0f, startCap = true };
        yield return new Scenario { name = "M16 shell density 3 arc 300", shell = 0.1f, density = 3f, arc = 300f, endCap = true };
        yield return new Scenario { name = "M17 shell short cap one step", shell = 0.3f, girth = 0.8f, length = 1f, startCap = true };
        yield return new Scenario { name = "M18 shell mirrored", shell = 0.1f, scale = new Vector3(-1f, 1f, 1f), arc = 220f };
        yield return new Scenario { name = "M19 thick shell arc 240 start cap", shell = 0.3f, girth = 0.8f, arc = 240f, startCap = true };
        yield return new Scenario { name = "M20 shell arc 90 caps bend", shell = 0.08f, arc = 90f, startCap = true, endCap = true, path = Bend() };
        yield return new Scenario { name = "M21 shell arc 300 caps density 2 snake", shell = 0.1f, arc = 300f, density = 2f, startCap = true, endCap = true, path = Snake() };
        yield return new Scenario { name = "M22 shell arc 90-270 caps", shell = 0.1f, arcStart = 90f, arc = 180f, startCap = true, endCap = true };
        yield return new Scenario { name = "M23 arc 45-135 no shell caps", arcStart = 45f, arc = 90f, startCap = true, endCap = true };
        yield return new Scenario { name = "M24 shell arc 200-360 end cap bend", shell = 0.08f, arcStart = 200f, arc = 160f, endCap = true, path = Bend() };
        yield return new Scenario { name = "M25 shell arc 300-60 wraps caps", shell = 0.1f, arcStart = 300f, arc = 120f, startCap = true, endCap = true };
        yield return new Scenario { name = "M26 arc 270-30 wraps no shell caps", arcStart = 270f, arc = 120f, startCap = true, endCap = true };

        // Booleans: pipe - box
        yield return new Scenario { name = "B01 solid capped cut through", startCap = true, endCap = true, ops = { through } };
        yield return new Scenario { name = "B02 shell window", shell = 0.12f, ops = { window }, extras = true };
        yield return new Scenario { name = "B03 shell end cut tilted", shell = 0.12f, ops = { new Op(new Vector3(0f, 0f, 2.4f), new Vector3(2f, 2f, 1f), new Vector3(35f, 0f, 0f)) } };
        yield return new Scenario { name = "B04 shell caps cut cap corner", shell = 0.12f, startCap = true, endCap = true, ops = { new Op(new Vector3(0.3f, 0.3f, -2.5f), new Vector3(0.5f, 0.5f, 0.6f)) } };
        yield return new Scenario { name = "B05 shell arc 200 window", shell = 0.1f, arc = 200f, ops = { new Op(new Vector3(0f, 0.45f, 0.3f), new Vector3(0.5f, 0.6f, 1f)) } };
        yield return new Scenario { name = "B06 shell bend cut at bend", shell = 0.12f, path = Bend(), surfaceEps = 1.5e-2f, ops = { new Op(new Vector3(0.2f, 0.3f, 0.1f), new Vector3(1.2f, 0.7f, 1.2f), new Vector3(0f, 30f, 0f)) } };
        yield return new Scenario { name = "B07 shell chain two windows", shell = 0.12f, ops = { new Op(new Vector3(0.45f, 0f, -1f), new Vector3(0.6f, 0.6f, 0.8f)), new Op(new Vector3(-0.45f, 0f, 1f), new Vector3(0.6f, 0.5f, 0.9f), new Vector3(0f, 0f, 20f)) } };
        yield return new Scenario { name = "B08 shell no overlap", shell = 0.12f, ops = { new Op(new Vector3(3f, 0f, 0f), Vector3.one) } };
        yield return new Scenario { name = "B09 box inside cavity only", shell = 0.1f, girth = 1f, ops = { new Op(Vector3.zero, new Vector3(0.5f, 0.5f, 0.5f)) } };
        yield return new Scenario { name = "B10 shell taper window", shell = 0.08f, girths = new[] { 1f, 0.5f }, ops = { new Op(new Vector3(0.3f, 0f, 0.2f), new Vector3(0.5f, 0.5f, 1f)) } };
        yield return new Scenario { name = "B11 shell scaled rotated", shell = 0.1f, scale = new Vector3(1.5f, 1f, 1.2f), euler = new Vector3(20f, 40f, 10f), ops = { new Op(new Vector3(0.5f, 0.1f, 0.2f), new Vector3(0.7f, 0.6f, 1.1f), new Vector3(10f, 25f, 5f)) } };
        yield return new Scenario { name = "B12 open no shell cut through", ops = { through } };
        yield return new Scenario { name = "B13 open arc 180 no shell window", arc = 180f, ops = { new Op(new Vector3(0f, 0.4f, 0f), new Vector3(0.5f, 0.6f, 1f)) } };
        yield return new Scenario { name = "B13b arc 90-270 shell window", shell = 0.1f, arcStart = 90f, arc = 180f, ops = { new Op(new Vector3(0f, 0.45f, 0.3f), new Vector3(0.5f, 0.6f, 1f)) } };
        yield return new Scenario { name = "B14 big pipe window", girth = 3f, shell = 0.3f, length = 10f, ops = { new Op(new Vector3(3f, 0f, 0f), new Vector3(2f, 2f, 2f)) } };
        yield return new Scenario { name = "B15 shell caps lengthwise slice", shell = 0.12f, startCap = true, endCap = true, ops = { new Op(new Vector3(0f, 0.6f, 0f), new Vector3(2f, 1f, 6f)) } };
        yield return new Scenario { name = "B16 box flush with end", shell = 0.12f, ops = { new Op(new Vector3(0f, 0f, 3f), new Vector3(2f, 2f, 1f)) } };
        yield return new Scenario { name = "B17 shell mirrored window", shell = 0.12f, scale = new Vector3(-1f, 1f, 1f), ops = { window } };
        yield return new Scenario { name = "B18 box minus shell pipe", shell = 0.12f, pipeIsOperator = true, ops = { new Op(Vector3.zero, new Vector3(3f, 3f, 2f)) } };
        yield return new Scenario { name = "B19 far from origin", shell = 0.12f, offset = new Vector3(260f, -150f, 310f), ops = { window } };
        yield return new Scenario { name = "B20 cut material", shell = 0.12f, cutMaterial = true, ops = { window } };
        yield return new Scenario { name = "B21 density 3 window", shell = 0.12f, density = 3f, ops = { window } };
        yield return new Scenario { name = "B22 density 0 window", shell = 0.12f, density = 0f, ops = { window } };
        yield return new Scenario { name = "B23 start cap cut whole end off", shell = 0.12f, startCap = true, ops = { new Op(new Vector3(0f, 0f, -2.3f), new Vector3(2f, 2f, 1f)) } };
        yield return new Scenario { name = "B24 cut inside cap wall", shell = 0.3f, girth = 0.8f, startCap = true, ops = { new Op(new Vector3(0f, 0.5f, -2.35f), new Vector3(0.6f, 0.8f, 0.5f)) } };
        yield return new Scenario { name = "B25 arc 270 caps shell slice", shell = 0.1f, arc = 270f, startCap = true, endCap = true, ops = { new Op(new Vector3(0.3f, 0f, 0f), new Vector3(0.7f, 2f, 1.5f), new Vector3(0f, 0f, 15f)) } };
        yield return new Scenario { name = "B26 solid no caps arc 250 window", arc = 250f, ops = { new Op(new Vector3(0.3f, 0.3f, 0f), new Vector3(0.6f, 0.6f, 1f)) } };
        yield return new Scenario { name = "B27 chain three cuts solid caps", startCap = true, endCap = true, ops = { new Op(new Vector3(0f, 0.4f, -1.5f), new Vector3(1.5f, 0.6f, 0.5f)), new Op(new Vector3(0f, -0.4f, 0f), new Vector3(1.5f, 0.6f, 0.5f)), new Op(new Vector3(0.4f, 0f, 1.5f), new Vector3(0.6f, 1.5f, 0.5f)) } };
        yield return new Scenario { name = "B29 arc 270 caps shell cut start cap", shell = 0.1f, arc = 270f, startCap = true, endCap = true, ops = { new Op(new Vector3(0.3f, 0.2f, -2.5f), new Vector3(0.5f, 0.5f, 0.6f)) } };
        yield return new Scenario { name = "B30 shell bend notch", shell = 0.12f, path = Bend(), surfaceEps = 1.5e-2f, ops = { new Op(new Vector3(0f, 0.8f, 0f), new Vector3(0.35f, 0.35f, 0.35f)) } };
        yield return new Scenario { name = "B31 bend caps no shell cut through", startCap = true, endCap = true, path = Bend(), surfaceEps = 1.5e-2f, ops = { new Op(new Vector3(0.2f, 0.3f, 0.1f), new Vector3(0.6f, 2f, 2f), new Vector3(0f, 20f, 0f)) } };
        yield return new Scenario { name = "B32 shell snake end cut tilted", shell = 0.1f, path = Snake(), surfaceEps = 1.5e-2f, ops = { new Op(new Vector3(1.2f, 0f, 3.8f), new Vector3(2f, 2f, 1f), new Vector3(25f, 10f, 0f)) } };
        yield return new Scenario { name = "B33 thick shell arc 240 cap cut cap wall", shell = 0.3f, girth = 0.8f, arc = 240f, startCap = true, ops = { new Op(new Vector3(0f, 0.5f, -2.35f), new Vector3(0.6f, 0.8f, 0.5f)) } };
        yield return new Scenario { name = "B34 round big bend window", girth = 1.5f, shell = 0.2f, density = 2f, path = BigBend(), surfaceEps = 3e-2f, ops = { new Op(new Vector3(0.9f, 1.2f, 0.3f), new Vector3(2f, 1.6f, 2.4f), new Vector3(0f, 30f, 10f)) } };
        yield return new Scenario { name = "B35 round big bend cut through", girth = 1.5f, shell = 0.2f, density = 2f, path = BigBend(), surfaceEps = 3e-2f, extras = true, ops = { new Op(new Vector3(0.3f, 0.9f, 0.2f), new Vector3(1.2f, 5f, 5f), new Vector3(0f, 40f, 15f)) } };
        yield return new Scenario { name = "B36 round big bend no shell open notch", girth = 1.5f, density = 2f, path = BigBend(), surfaceEps = 3e-2f, ops = { new Op(new Vector3(0f, 2.2f, 0f), new Vector3(1.5f, 1.5f, 1.5f), new Vector3(0f, 20f, 0f)) } };
        yield return new Scenario { name = "B37 round big arc 200 caps shell bend slice", girth = 1.5f, shell = 0.25f, arc = 200f, startCap = true, endCap = true, density = 2f, path = BigBend(), surfaceEps = 3e-2f, ops = { new Op(new Vector3(0.5f, 1.4f, 0.4f), new Vector3(1.4f, 2f, 3f), new Vector3(0f, 35f, 0f)) } };
        yield return new Scenario { name = "B38 shell cut through on rings", shell = 0.12f, ops = { through } };
        yield return new Scenario { name = "B39 shell box face through path", shell = 0.12f, ops = { new Op(new Vector3(0f, 0.5f, 0f), new Vector3(2f, 1f, 2f)) } };
        yield return new Scenario { name = "B40 solid caps box face through path", startCap = true, endCap = true, ops = { new Op(new Vector3(0f, 0.5f, 0.5f), new Vector3(2f, 1f, 2f)) } };
        yield return new Scenario { name = "B41 shell caps box on cavity end ring", shell = 0.3f, girth = 0.8f, startCap = true, ops = { new Op(new Vector3(0f, 0f, -2.7f), new Vector3(3f, 3f, 1f)) } };
        yield return new Scenario { name = "B42 chain on rings and through path", shell = 0.12f, ops = { new Op(new Vector3(0f, 0f, -1f), new Vector3(1.6f, 1.6f, 1f)), new Op(new Vector3(0f, 0.5f, 1.5f), new Vector3(2f, 1f, 1f)) } };
        yield return new Scenario { name = "B28 thin shell bend multi segment", shell = 0.05f, path = Snake(), surfaceEps = 1.5e-2f, ops = { new Op(new Vector3(0.6f, 0.1f, 0f), new Vector3(1f, 0.5f, 1.4f), new Vector3(0f, 15f, 0f)) } };
    }

    static Vector3[] Bend() => new[] { new Vector3(-2.5f, 0f, -2f), new Vector3(0f, 0.3f, 0f), new Vector3(2.5f, 0f, 2f) };
    static Vector3[] BigBend() => new[] { new Vector3(-7.5f, 0f, -6f), new Vector3(0f, 0.9f, 0f), new Vector3(7.5f, 0f, 6f) };
    static Vector3[] Snake() => new[] { new Vector3(0f, 0f, -4f), new Vector3(1f, 0f, -1.5f), new Vector3(0f, 0.5f, 1f), new Vector3(1.2f, 0f, 4f) };

    // ─── Scenario run ───────────────────────────────────────────

    static void RunScenario(Scenario scenario)
    {
        int index = s_scenario++;
        s_logs.Clear();
        var line = new StringBuilder();
        bool fail = false, warn = false;
        try
        {
            var holder = new GameObject(scenario.name).transform;
            holder.SetParent(s_root, false);
            holder.localPosition = new Vector3((index % 8) * 14f, 0f, (index / 8) * 16f) + scenario.offset;
            SetManagerDensity(scenario.density);

            Greypipe pipe = MakePipe(scenario, holder);
            Mesh pipeMesh = pipe.GetComponent<MeshFilter>().sharedMesh;
            var pipeWorld = WorldTriangles(pipeMesh, pipe.transform);
            var solid = SolidTriangles(pipe, null, out _);
            var solidWorld = Transform(solid, pipe.transform.localToWorldMatrix);

            // The solid must be a closed, outward-facing manifold.
            var solidStats = Manifold(solid);
            float solidVolume = SignedVolume(solid);
            line.Append($"solid tris {solid.Count / 3} open {solidStats.boundary} nonManifold {solidStats.nonManifold} flipped {solidStats.misoriented} vol {solidVolume:F4}; ");
            if (solidStats.boundary != 0 || solidStats.nonManifold != 0 || solidStats.misoriented != 0 || solidVolume <= 0f) fail = true;
            string cellError = CheckCells(pipe, null, solidVolume, out int cellCount);
            line.Append($"cells {cellCount}; ");
            if (cellError != null) { fail = true; line.Append($"CELLS {cellError}; "); }

            // The part of the solid near a region, closed by internal caps, must be closed too.
            foreach (var region in TestRegions(scenario))
            {
                var part = SolidTriangles(pipe, region, out int untouched);
                if (part.Count == 0) continue;
                var partStats = Manifold(part);
                if (partStats.boundary != 0 || partStats.nonManifold != 0 || partStats.misoriented != 0 || SignedVolume(part) <= 0f)
                {
                    fail = true;
                    line.Append($"REGION {region.center} size {region.size}: open {partStats.boundary} nonManifold {partStats.nonManifold} flipped {partStats.misoriented} vol {SignedVolume(part):F4}; ");
                }
                string partCellError = CheckCells(pipe, region, SignedVolume(part), out _);
                if (partCellError != null) { fail = true; line.Append($"REGION {region.center} CELLS {partCellError}; "); }
            }

            // Render mesh.
            var meshStats = Manifold(Local(pipeMesh));
            int degenerate = Degenerate(pipeWorld);
            float normalFail = NormalMismatch(pipeMesh, pipe.transform);
            line.Append($"mesh tris {pipeMesh.triangles.Length / 3} verts {pipeMesh.vertexCount} open {meshStats.boundary} degenerate {degenerate} normalFail {normalFail:P1}; ");
            if (degenerate > 0) fail = true;
            if (!scenario.doubleSided || scenario.shell > 0f)
            {
                var details = new List<string>();
                float meshSign = Mathf.Sign(pipe.transform.localToWorldMatrix.determinant);
                float surface = SurfaceMismatch(pipeWorld, meshSign, p => Inside(p, solidWorld), scenario.surfaceEps, pipe.transform, details, out int slivers);
                line.Append($"meshOnSolid {surface:P1} slivers {slivers}; ");
                AppendDetails(line, details);
                if (surface > 0.01f || normalFail > 0.01f) fail = true;
            }
            if (scenario.shell > 0f)
            {
                float volume = SignedVolume(Local(pipeMesh));
                line.Append($"meshVol {volume:F4}; ");
                if (meshStats.boundary != 0 || meshStats.nonManifold != 0 || meshStats.misoriented != 0) fail = true;
                if (Mathf.Abs(volume - solidVolume) > 1e-3f * Mathf.Max(1f, Mathf.Abs(solidVolume))) fail = true;
            }

            if (scenario.ops.Count > 0)
                RunBoolean(scenario, holder, pipe, solidWorld, line, ref fail, ref warn);
        }
        catch (Exception e)
        {
            fail = true;
            line.Append("EXCEPTION " + e);
        }

        foreach (var log in s_logs)
        {
            if (log.StartsWith("Warning")) warn = true; else fail = true;
        }
        if (fail) s_failures++;
        else if (warn) s_warnings++;
        s_report.AppendLine($"[{(fail ? "FAIL" : warn ? "WARN" : "PASS")}] {scenario.name}: {line}");
        foreach (var log in s_logs) s_report.AppendLine("      log> " + log.Replace("\n", "\n           "));
    }

    static void RunBoolean(Scenario scenario, Transform holder, Greypipe pipe, List<Vector3> pipeSolidWorld, StringBuilder line,
        ref bool fail, ref bool warn)
    {
        var boxes = new List<Greybox>();
        var boxWorld = new List<List<Vector3>>();
        foreach (var op in scenario.ops)
        {
            var box = MakeBox("Box " + boxes.Count, holder, op);
            boxes.Add(box);
            boxWorld.Add(WorldTriangles(box.GetComponent<MeshFilter>().sharedMesh, box.transform));
        }

        GreyPrimitive subject = scenario.pipeIsOperator ? (GreyPrimitive)boxes[0] : pipe;
        GreyBooleanResult result = null;
        var watch = Stopwatch.StartNew();
        if (scenario.pipeIsOperator) result = SetOperator(subject, pipe, scenario.cutMaterial);
        else
            foreach (var box in boxes)
            {
                result = SetOperator(subject, box, scenario.cutMaterial);
                subject = result;
            }
        watch.Stop();
        if (result == null) { fail = true; line.Append("NO RESULT; "); return; }

        Func<Vector3, bool> expected;
        if (scenario.pipeIsOperator) expected = p => Inside(p, boxWorld[0]) && !Inside(p, pipeSolidWorld);
        else expected = p =>
        {
            if (!Inside(p, pipeSolidWorld)) return false;
            foreach (var box in boxWorld) if (Inside(p, box)) return false;
            return true;
        };
        bool closed = scenario.pipeIsOperator || scenario.ClosedResult;
        CheckResult("bool", result, expected, closed, scenario.surfaceEps, line, ref fail);
        line.Append($"bake {watch.ElapsedMilliseconds} ms; ");

        var filter = result.GetComponent<MeshFilter>();
        if (scenario.cutMaterial && filter.sharedMesh.subMeshCount != scenario.ops.Count + 1)
        {
            fail = true;
            line.Append($"SUBMESHES {filter.sharedMesh.subMeshCount}; ");
        }
        bool pipeHidden = !pipe.GetComponent<MeshRenderer>().enabled, resultShown = result.GetComponent<MeshRenderer>().enabled;
        if (!pipeHidden || !resultShown) { fail = true; line.Append($"VISIBILITY pipeHidden {pipeHidden} resultShown {resultShown}; "); }
        var collider = result.GetComponent<MeshCollider>();
        if (collider != null && (collider.sharedMesh == null || collider.sharedMesh.triangles.Length == 0)) { fail = true; line.Append("EMPTY COLLIDER; "); }

        if (!scenario.extras) return;

        // Draft bake during a deferred-persist scope, then the full bake when it closes.
        int fullTris = filter.sharedMesh.triangles.Length / 3;
        GreyPrimitive.BeginDeferredPersist();
        try
        {
            result.RebuildMesh();
            var draftWorld = WorldTriangles(result.GetComponent<MeshFilter>().sharedMesh, result.transform);
            float draftVolume = closed ? VolumeMismatch(draftWorld, expected, scenario.girth * 0.2f) : 0f;
            line.Append($"draft: tris {draftWorld.Count / 3} volume {draftVolume:P1}; ");
            if (draftWorld.Count == 0 || draftVolume > 0.03f) fail = true;
        }
        finally { GreyPrimitive.EndDeferredPersist(); }
        CheckResult("afterDraft", result, expected, closed, scenario.surfaceEps, line, ref fail);
        if (filter.sharedMesh.triangles.Length / 3 != fullTris) { warn = true; line.Append($"TRIS after draft {filter.sharedMesh.triangles.Length / 3} vs {fullTris}; "); }

        // Changing the shell width re-cuts the result.
        float before = SignedVolume(Local(filter.sharedMesh));
        Undo.RegisterCompleteObjectUndo(pipe, "Test Shell Width");
        pipe.ShellWidth = scenario.shell * 2f;
        Invoke("GreyPrimitiveEditor", "RebuildPrimitiveAndDependents", pipe);
        var solidAfter = Transform(SolidTriangles(pipe, null, out _), pipe.transform.localToWorldMatrix);
        Func<Vector3, bool> expectedAfter = p =>
        {
            if (!Inside(p, solidAfter)) return false;
            foreach (var box in boxWorld) if (Inside(p, box)) return false;
            return true;
        };
        CheckResult("shellChanged", result, expectedAfter, closed, scenario.surfaceEps, line, ref fail);
        float after = SignedVolume(Local(filter.sharedMesh));
        if (!(after > before * 1.2f)) { fail = true; line.Append($"SHELL CHANGE vol {before:F4} -> {after:F4}; "); }

        // Moving the Operator and re-baking follows the move.
        boxes[0].transform.position += pipe.transform.TransformVector(new Vector3(0f, 0f, 0.8f));
        Invoke("GreyBooleanOrchestrator", "ReBakeFrom", boxes[0]);
        boxWorld[0] = WorldTriangles(boxes[0].GetComponent<MeshFilter>().sharedMesh, boxes[0].transform);
        CheckResult("opMoved", result, expectedAfter, closed, scenario.surfaceEps, line, ref fail);

        // Explode restores the pipe.
        Invoke("GreyBooleanOrchestrator", "Explode", (GreyPrimitive)result);
        bool restored = pipe != null && pipe.GetComponent<MeshRenderer>().enabled && pipe.BooleanOperator == null && result == null;
        if (!restored) { fail = true; line.Append("EXPLODE did not restore the pipe; "); }
        else line.Append("explode ok; ");
    }

    static void CheckResult(string label, GreyBooleanResult result, Func<Vector3, bool> expected, bool closed, float eps,
        StringBuilder line, ref bool fail)
    {
        Mesh mesh = result.GetComponent<MeshFilter>().sharedMesh;
        var world = WorldTriangles(mesh, result.transform);
        float sign = Mathf.Sign(result.transform.localToWorldMatrix.determinant);
        var details = new List<string>();
        float surface = SurfaceMismatch(world, sign, expected, eps, result.transform, details, out int slivers);
        float normalFail = NormalMismatch(mesh, result.transform, details);
        int degenerate = Degenerate(world);
        int thin = Thin(world, 1f);
        var boundsWorld = new Bounds(world.Count > 0 ? world[0] : Vector3.zero, Vector3.zero);
        foreach (var point in world) boundsWorld.Encapsulate(point);
        line.Append($"{label}: tris {world.Count / 3} surface {surface:P1} badSlivers {slivers} normalFail {normalFail:P1} degenerate {degenerate} thin<1deg {thin}");
        if (surface > 0f || normalFail > 0f || world.Count == 0) fail = true;
        AppendDetails(line, details);
        if (closed)
        {
            float volume = VolumeMismatch(world, expected, eps * 4f);
            line.Append($" volume {volume:P1}");
            if (volume > 0.01f) fail = true;
        }
        line.Append("; ");
    }

    // ─── Scene construction ─────────────────────────────────────

    static void SetManagerDensity(float density)
    {
        var so = new SerializedObject(s_root.GetComponent<GreyPrimitiveManager>());
        so.FindProperty("_vertexDensity").floatValue = density;
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    static Greypipe MakePipe(Scenario scenario, Transform holder)
    {
        var go = Place<Greypipe>("Pipe", holder);
        go.transform.localRotation = Quaternion.Euler(scenario.euler);
        go.transform.localScale = scenario.scale;
        var pipe = go.GetComponent<Greypipe>();
        pipe.BaseGirth = scenario.girth;
        pipe.ShellWidth = scenario.shell;
        pipe.ArcStartDegrees = scenario.arcStart;
        // Past 360 the end wraps around, which is a slice across the 0/360 boundary.
        float arcEnd = scenario.arcStart + scenario.arc;
        pipe.ArcEndDegrees = arcEnd > 360f && scenario.arc < 360f ? arcEnd - 360f : arcEnd;
        pipe.StartCap = scenario.startCap;
        pipe.EndCap = scenario.endCap;
        pipe.DoubleSided = scenario.doubleSided;
        pipe.SubdivisionMultiplier = scenario.subdiv;
        pipe.Vertices.Clear();
        if (scenario.path == null) pipe.Vertices.AddRange(Greypipe.CreateDefaultVertices(scenario.length));
        else
        {
            foreach (var position in scenario.path)
                pipe.Vertices.Add(new Greypipe.SplineVertex { position = position, handleRotation = Quaternion.identity, handleLength = 1f, girthMultiplier = 1f });
            for (int i = 0; i < pipe.Vertices.Count; i++) pipe.ResetVertexHandle(i);
        }
        if (scenario.girths != null)
            for (int i = 0; i < pipe.Vertices.Count && i < scenario.girths.Length; i++)
            {
                var v = pipe.Vertices[i];
                v.girthMultiplier = scenario.girths[i];
                pipe.Vertices[i] = v;
            }
        pipe.RebuildMesh();
        return pipe;
    }

    static Greybox MakeBox(string name, Transform holder, Op op)
    {
        var go = Place<Greybox>(name, holder);
        go.transform.localPosition = op.position;
        go.transform.localRotation = Quaternion.Euler(op.euler);
        var box = go.GetComponent<Greybox>();
        var defaults = Greybox.DefaultCorners();
        Vector3 min = defaults[0], max = defaults[0];
        foreach (var corner in defaults) { min = Vector3.Min(min, corner); max = Vector3.Max(max, corner); }
        Vector3 center = (min + max) * 0.5f, extent = max - min;
        for (int i = 0; i < defaults.Length; i++)
        {
            Vector3 unit = defaults[i] - center;
            box.Corners[i] = new Vector3(unit.x / extent.x * op.size.x, unit.y / extent.y * op.size.y, unit.z / extent.z * op.size.z);
        }
        box.RebuildMesh();
        return box;
    }

    static GameObject Place<T>(string name, Transform parent) where T : GreyPrimitive
    {
        Type settings = EditorType("GreyPrimitiveSettings");
        MethodInfo place = null;
        foreach (var method in settings.GetMethods(k_All))
            if (method.Name == "PlacePrimitive" && method.IsGenericMethodDefinition) place = method;
        var parameters = place.GetParameters();
        var args = new object[parameters.Length];
        args[0] = name; args[1] = parent.position; args[2] = parent.rotation; args[3] = parent;
        for (int i = 4; i < args.Length; i++) args[i] = parameters[i].ParameterType == typeof(bool) ? (object)false : null;
        var go = (GameObject)place.MakeGenericMethod(typeof(T)).Invoke(null, args);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = Vector3.zero;
        go.transform.localRotation = Quaternion.identity;
        return go;
    }

    static GreyBooleanResult SetOperator(GreyPrimitive subject, GreyPrimitive op, bool cutMaterial)
    {
        var so = new SerializedObject(subject);
        so.FindProperty("_booleanOperator").objectReferenceValue = op;
        if (cutMaterial)
        {
            var material = new Material(Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color")) { name = "Test Cut" };
            material.hideFlags = HideFlags.DontSave;
            so.FindProperty("_booleanCutMaterial").objectReferenceValue = material;
        }
        so.ApplyModifiedPropertiesWithoutUndo();
        Invoke("GreyBooleanOrchestrator", "Reconcile", subject);
        var parent = subject.transform.parent;
        return parent != null ? parent.GetComponent<GreyBooleanResult>() : null;
    }

    static Type EditorType(string name)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "Editools.Editor" && assembly.GetName().Name != "Editools" && assembly.GetName().Name != "Editools.GreyGeometry") continue;
            var type = assembly.GetType(name);
            if (type != null) return type;
        }
        throw new Exception("Type not found: " + name);
    }

    static object Invoke(string typeName, string method, params object[] args)
    {
        Type type = EditorType(typeName);
        foreach (var candidate in type.GetMethods(k_All))
        {
            if (candidate.Name != method) continue;
            var parameters = candidate.GetParameters();
            if (parameters.Length < args.Length) continue;
            var full = new object[parameters.Length];
            bool match = true;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i < args.Length)
                {
                    if (args[i] != null && !parameters[i].ParameterType.IsInstanceOfType(args[i])) { match = false; break; }
                    full[i] = args[i];
                }
                else if (parameters[i].HasDefaultValue) full[i] = parameters[i].DefaultValue;
                else { match = false; break; }
            }
            if (match) return candidate.Invoke(null, full);
        }
        throw new Exception($"Method not found: {typeName}.{method}");
    }

    // ─── Solid access ───────────────────────────────────────────

    /// <summary>
    /// Triangles of the pipe's Boolean solid in its local space. With a region (local bounds) only the part
    /// near it, internal caps included; <paramref name="untouched"/> then counts the pieces left out.
    /// </summary>
    static List<Vector3> SolidTriangles(Greypipe pipe, Bounds? region, out int untouched)
    {
        Type patchType = System.Linq.Enumerable.First(System.AppDomain.CurrentDomain.GetAssemblies(), a=>a.GetName().Name=="Editools.GreyGeometry").GetType("CsgSourcePatch");
        Type listType = typeof(List<>).MakeGenericType(patchType);
        var inside = (IList)Activator.CreateInstance(listType);
        var outside = (IList)Activator.CreateInstance(listType);
        var method = typeof(Greypipe).GetMethod("AddSolidPatches", k_All);
        List<Bounds> regions = region.HasValue ? new List<Bounds> { region.Value } : null;
        method.Invoke(pipe, new object[] { Matrix4x4.identity, regions, false, 0f, inside, outside });
        untouched = outside.Count;
        FieldInfo p0 = patchType.GetField("p0"), p1 = patchType.GetField("p1"), p2 = patchType.GetField("p2"), p3 = patchType.GetField("p3");
        FieldInfo quad = patchType.GetField("quad");
        FieldInfo kind = patchType.GetField("kind");
        var triangles = new List<Vector3>(inside.Count * 6);
        foreach (object patch in inside)
        {
            if (kind.GetValue(patch).ToString() == "CellFace") continue;
            Vector3 a = (Vector3)p0.GetValue(patch), b = (Vector3)p1.GetValue(patch), c = (Vector3)p2.GetValue(patch);
            triangles.Add(a); triangles.Add(b); triangles.Add(c);
            if ((bool)quad.GetValue(patch))
            {
                triangles.Add(a); triangles.Add(c); triangles.Add((Vector3)p3.GetValue(patch));
            }
        }
        return triangles;
    }

    /// <summary>
    /// Checks the pipe's solid cell by cell: every cell must be closed (its area vectors sum to zero) and
    /// have a volume, and the cells together must fill <paramref name="expectedVolume"/>. Returns a
    /// description of what is wrong, or null.
    /// </summary>
    static string CheckCells(Greypipe pipe, Bounds? region, float expectedVolume, out int cellCount)
    {
        Type patchType = System.Linq.Enumerable.First(System.AppDomain.CurrentDomain.GetAssemblies(), a=>a.GetName().Name=="Editools.GreyGeometry").GetType("CsgSourcePatch");
        Type listType = typeof(List<>).MakeGenericType(patchType);
        var inside = (IList)Activator.CreateInstance(listType);
        var method = typeof(Greypipe).GetMethod("AddSolidPatches", k_All);
        List<Bounds> regions = region.HasValue ? new List<Bounds> { region.Value } : null;
        method.Invoke(pipe, new object[] { Matrix4x4.identity, regions, false, 0f, inside, null });
        FieldInfo p0 = patchType.GetField("p0"), p1 = patchType.GetField("p1"), p2 = patchType.GetField("p2"), p3 = patchType.GetField("p3");
        FieldInfo quad = patchType.GetField("quad"), cellField = patchType.GetField("cell");
        var cells = new Dictionary<int, List<Vector3>>();
        foreach (object patch in inside)
        {
            int cell = (int)cellField.GetValue(patch);
            if (!cells.TryGetValue(cell, out var triangles)) { triangles = new List<Vector3>(); cells.Add(cell, triangles); }
            Vector3 a = (Vector3)p0.GetValue(patch), b = (Vector3)p1.GetValue(patch), c = (Vector3)p2.GetValue(patch);
            triangles.Add(a); triangles.Add(b); triangles.Add(c);
            if ((bool)quad.GetValue(patch))
            {
                triangles.Add(a); triangles.Add(c); triangles.Add((Vector3)p3.GetValue(patch));
            }
        }
        cellCount = cells.Count;
        if (cells.ContainsKey(0)) return "patches without a cell";
        float total = 0f, worstOpen = 0f, smallest = float.MaxValue;
        foreach (var pair in cells)
        {
            Vector3 areaSum = Vector3.zero;
            float area = 0f;
            for (int i = 0; i < pair.Value.Count; i += 3)
            {
                Vector3 n = Vector3.Cross(pair.Value[i + 1] - pair.Value[i], pair.Value[i + 2] - pair.Value[i]) * 0.5f;
                areaSum += n;
                area += n.magnitude;
            }
            worstOpen = Mathf.Max(worstOpen, areaSum.magnitude / Mathf.Max(area, 1e-9f));
            float volume = SignedVolume(pair.Value);
            smallest = Mathf.Min(smallest, volume);
            total += volume;
        }
        if (worstOpen > 1e-4f) return $"a cell is open (area vector sum {worstOpen:E2} of its area)";
        if (smallest <= 0f) return $"a cell has volume {smallest:E2}";
        if (Mathf.Abs(total - expectedVolume) > 1e-3f * Mathf.Max(1f, Mathf.Abs(expectedVolume))) return $"cells fill {total:F4}, the solid {expectedVolume:F4}";
        return null;
    }

    static IEnumerable<Bounds> TestRegions(Scenario scenario)
    {
        float reach = scenario.girth * 3f;
        Vector3 size = new Vector3(reach, reach, 0.4f);
        if (scenario.path != null)
        {
            yield return new Bounds(scenario.path[1], Vector3.one * reach * 0.5f);
            yield return new Bounds(scenario.path[0], Vector3.one * 0.3f);
            yield break;
        }
        float half = scenario.length * 0.5f;
        yield return new Bounds(Vector3.zero, size);
        yield return new Bounds(new Vector3(0f, 0f, -half), size);
        yield return new Bounds(new Vector3(0f, 0f, half), size);
        yield return new Bounds(new Vector3(0f, 0f, -half + scenario.shell), new Vector3(reach, reach, 0.02f));
        yield return new Bounds(new Vector3(0f, 0f, half * 0.5f), new Vector3(reach, reach, half));
    }

    // ─── Geometry checks ────────────────────────────────────────

    static List<Vector3> Local(Mesh mesh)
    {
        var verts = mesh.vertices;
        var tris = mesh.triangles;
        var list = new List<Vector3>(tris.Length);
        foreach (int index in tris) list.Add(verts[index]);
        return list;
    }

    static List<Vector3> WorldTriangles(Mesh mesh, Transform transform) => Transform(Local(mesh), transform.localToWorldMatrix);

    static List<Vector3> Transform(List<Vector3> triangles, Matrix4x4 matrix)
    {
        var list = new List<Vector3>(triangles.Count);
        foreach (var p in triangles) list.Add(matrix.MultiplyPoint3x4(p));
        return list;
    }

    struct ManifoldStats { public int boundary, nonManifold, misoriented; }

    /// <summary>Edge pairing of a triangle soup, vertices welded by position.</summary>
    static ManifoldStats Manifold(List<Vector3> triangles)
    {
        var ids = new Dictionary<(long, long, long), int>();
        Func<Vector3, int> id = p =>
        {
            var key = ((long)Math.Round(p.x * 20000d), (long)Math.Round(p.y * 20000d), (long)Math.Round(p.z * 20000d));
            if (!ids.TryGetValue(key, out int index)) { index = ids.Count; ids.Add(key, index); }
            return index;
        };
        var edges = new Dictionary<(int, int), (int forward, int backward)>();
        for (int i = 0; i < triangles.Count; i += 3)
        {
            int a = id(triangles[i]), b = id(triangles[i + 1]), c = id(triangles[i + 2]);
            if (a == b || b == c || a == c) continue;
            AddEdge(edges, a, b); AddEdge(edges, b, c); AddEdge(edges, c, a);
        }
        var stats = new ManifoldStats();
        foreach (var pair in edges.Values)
        {
            int total = pair.forward + pair.backward;
            if (total == 1) stats.boundary++;
            else if (total > 2) stats.nonManifold++;
            else if (pair.forward != 1) stats.misoriented++;
        }
        return stats;
    }

    static void AddEdge(Dictionary<(int, int), (int forward, int backward)> edges, int a, int b)
    {
        bool forward = a < b;
        var key = forward ? (a, b) : (b, a);
        edges.TryGetValue(key, out var counts);
        if (forward) counts.forward++; else counts.backward++;
        edges[key] = counts;
    }

    /// <summary>Volume of a closed triangle soup wound clockwise seen from outside (Unity's front face).</summary>
    static float SignedVolume(List<Vector3> triangles)
    {
        double volume = 0d;
        Vector3 origin = triangles.Count > 0 ? triangles[0] : Vector3.zero;
        for (int i = 0; i < triangles.Count; i += 3)
        {
            Vector3 a = triangles[i] - origin, b = triangles[i + 1] - origin, c = triangles[i + 2] - origin;
            volume += Vector3.Dot(a, Vector3.Cross(b, c));
        }
        return (float)(volume / 6d);
    }

    static int Degenerate(List<Vector3> triangles)
    {
        int count = 0;
        for (int i = 0; i < triangles.Count; i += 3)
            if (Vector3.Cross(triangles[i + 1] - triangles[i], triangles[i + 2] - triangles[i]).magnitude < 1e-9f) count++;
        return count;
    }

    static int Thin(List<Vector3> triangles, float degrees)
    {
        int count = 0;
        for (int i = 0; i < triangles.Count; i += 3)
        {
            Vector3 a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            float min = Mathf.Min(Vector3.Angle(b - a, c - a), Mathf.Min(Vector3.Angle(a - b, c - b), Vector3.Angle(a - c, b - c)));
            if (min < degrees) count++;
        }
        return count;
    }

    static void AppendDetails(StringBuilder line, List<string> details)
    {
        for (int i = 0; i < details.Count && i < 14; i++) line.Append("\n        " + details[i]);
        if (details.Count > 14) line.Append($"\n        ... {details.Count - 14} more");
        if (details.Count > 0) line.Append("\n      ");
    }

    static float MinAngle(Vector3 a, Vector3 b, Vector3 c) =>
        Mathf.Min(Vector3.Angle(b - a, c - a), Mathf.Min(Vector3.Angle(a - b, c - b), Vector3.Angle(a - c, b - c)));

    static string V(Vector3 v) => $"({v.x:F3},{v.y:F3},{v.z:F3})";

    /// <summary>Share of triangles whose vertex normals point away from the side the triangle faces. Slivers are skipped.</summary>
    static float NormalMismatch(Mesh mesh, Transform transform) => NormalMismatch(mesh, transform, null);

    static float NormalMismatch(Mesh mesh, Transform transform, List<string> details)
    {
        var verts = mesh.vertices;
        var normals = mesh.normals;
        var tris = mesh.triangles;
        if (normals.Length != verts.Length) return 1f;
        int bad = 0, total = 0;
        for (int i = 0; i < tris.Length; i += 3)
        {
            Vector3 a = verts[tris[i]], b = verts[tris[i + 1]], c = verts[tris[i + 2]];
            Vector3 face = Vector3.Cross(b - a, c - a);
            if (face.magnitude < 2e-5f) continue;
            if (MinAngle(a, b, c) < 1f) continue;
            total++;
            Vector3 mean = (normals[tris[i]] + normals[tris[i + 1]] + normals[tris[i + 2]]).normalized;
            if (Vector3.Dot(face.normalized, mean) < 0.3f)
            {
                bad++;
                details?.Add($"NORMAL tri {V(a)} {V(b)} {V(c)} face {V(face.normalized)} vertexNormals {V(normals[tris[i]])} {V(normals[tris[i + 1]])} {V(normals[tris[i + 2]])} area {face.magnitude * 0.5f:E2}");
            }
        }
        return total > 0 ? bad / (float)total : 0f;
    }

    /// <summary>
    /// Share of triangles that do not lie on the boundary of the expected solid facing out of it: just in
    /// front of the triangle must be outside the solid and just behind it inside.
    /// </summary>
    static float SurfaceMismatch(List<Vector3> triangles, float windingSign, Func<Vector3, bool> expected, float eps,
        Transform space, List<string> details, out int badSlivers)
    {
        int count = triangles.Count / 3;
        int stride = Mathf.Max(1, count / 1500);
        int bad = 0, total = 0;
        badSlivers = 0;
        for (int t = 0; t < count; t += stride)
        {
            Vector3 a = triangles[t * 3], b = triangles[t * 3 + 1], c = triangles[t * 3 + 2];
            Vector3 normal = Vector3.Cross(b - a, c - a);
            if (normal.magnitude < 1e-7f) continue;
            float area = normal.magnitude * 0.5f;
            normal = normal.normalized * windingSign;
            Vector3 center = (a + b + c) / 3f;
            // Triangles too small to see are left out.
            if (area < 1e-5f) continue;
            bool frontInside = true, backOutside = true;
            foreach (float depth in new[] { eps, 4e-3f, 1e-3f, 3e-4f })
            {
                frontInside = expected(center + normal * depth);
                backOutside = !expected(center - normal * depth);
                if (!frontInside && !backOutside) break;
            }
            if (!frontInside && !backOutside) { total++; continue; }
            // A sliver's normal is not reliable; it is only counted.
            if (MinAngle(a, b, c) < 2f) { badSlivers++; continue; }
            total++;
            bad++;
            details?.Add($"SURFACE {(frontInside ? "frontInside " : "")}{(backOutside ? "backOutside " : "")}tri {V(space.InverseTransformPoint(a))} {V(space.InverseTransformPoint(b))} {V(space.InverseTransformPoint(c))} normal {V(space.InverseTransformDirection(normal))} area {area:E2} minAngle {MinAngle(a, b, c):F1}");
        }
        return total > 0 ? bad / (float)total : 0f;
    }

    /// <summary>
    /// Share of random points whose inside / outside state by the mesh differs from the expected solid.
    /// Points within <paramref name="band"/> of the expected boundary are skipped.
    /// </summary>
    static float VolumeMismatch(List<Vector3> triangles, Func<Vector3, bool> expected, float band)
    {
        if (triangles.Count == 0) return 1f;
        var bounds = new Bounds(triangles[0], Vector3.zero);
        foreach (var p in triangles) bounds.Encapsulate(p);
        bounds.Expand(0.4f);
        int bad = 0, total = 0;
        for (int i = 0; i < 700; i++)
        {
            var p = new Vector3(
                Mathf.Lerp(bounds.min.x, bounds.max.x, (float)s_random.NextDouble()),
                Mathf.Lerp(bounds.min.y, bounds.max.y, (float)s_random.NextDouble()),
                Mathf.Lerp(bounds.min.z, bounds.max.z, (float)s_random.NextDouble()));
            bool want = expected(p);
            if (expected(p + Vector3.right * band) != want || expected(p - Vector3.right * band) != want
                || expected(p + Vector3.up * band) != want || expected(p - Vector3.up * band) != want
                || expected(p + Vector3.forward * band) != want || expected(p - Vector3.forward * band) != want) continue;
            total++;
            if (Inside(p, triangles) != want) bad++;
        }
        return total > 0 ? bad / (float)total : 0f;
    }

    static readonly Vector3[] s_rays =
    {
        new Vector3(0.577f, 0.211f, 0.789f).normalized,
        new Vector3(-0.324f, 0.866f, 0.381f).normalized,
        new Vector3(0.123f, -0.456f, -0.881f).normalized,
    };

    /// <summary>Point in a closed triangle soup, by ray parity (majority of three rays).</summary>
    static bool Inside(Vector3 point, List<Vector3> triangles)
    {
        int votes = 0;
        foreach (var ray in s_rays)
        {
            int hits = 0;
            for (int i = 0; i < triangles.Count; i += 3)
                if (RayHits(point, ray, triangles[i], triangles[i + 1], triangles[i + 2])) hits++;
            if ((hits & 1) == 1) votes++;
        }
        return votes >= 2;
    }

    static bool RayHits(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 e1 = b - a, e2 = c - a;
        Vector3 p = Vector3.Cross(direction, e2);
        double det = Vector3.Dot(e1, p);
        if (det > -1e-12d && det < 1e-12d) return false;
        double inv = 1d / det;
        Vector3 s = origin - a;
        double u = Vector3.Dot(s, p) * inv;
        if (u < 0d || u > 1d) return false;
        Vector3 q = Vector3.Cross(s, e1);
        double v = Vector3.Dot(direction, q) * inv;
        if (v < 0d || u + v > 1d) return false;
        return Vector3.Dot(e2, q) * inv > 1e-7d;
    }
}
