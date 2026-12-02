// Bridge exec snippet: compiles one script of this folder in the editor and calls its
// static string Run(string). Before sending it through the bridge, replace SCRIPT_PATH with the
// script's path relative to the project root, TYPE_NAME with its class and RUN_ARGS with the argument
// (leave RUN_ARGS empty to pass null, which GreyPipeTests takes as "run everything").
var path = System.IO.Path.Combine(System.IO.Directory.GetParent(UnityEngine.Application.dataPath).FullName, @"SCRIPT_PATH");
var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(System.IO.File.ReadAllText(path),
    new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest));
var references = new System.Collections.Generic.List<Microsoft.CodeAnalysis.MetadataReference>();
foreach (var assembly in System.AppDomain.CurrentDomain.GetAssemblies())
{
    if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) continue;
    references.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(assembly.Location));
}
var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
    "GreyTest_" + System.Guid.NewGuid().ToString("N"), new[] { tree }, references,
    new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary).WithAllowUnsafe(true));
using (var stream = new System.IO.MemoryStream())
{
    var result = compilation.Emit(stream);
    if (!result.Success)
        return "COMPILE FAIL:\n" + string.Join("\n", System.Linq.Enumerable.Select(
            System.Linq.Enumerable.Where(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
            d => d.ToString()));
    var type = System.Reflection.Assembly.Load(stream.ToArray()).GetType("TYPE_NAME");
    string runArgs = "RUN_ARGS";
    return (string)type.GetMethod("Run").Invoke(null, new object[] { runArgs.Length == 0 ? null : runArgs });
}
