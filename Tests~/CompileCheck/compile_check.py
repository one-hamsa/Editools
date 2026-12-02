"""Compile-checks the Editools assemblies outside Unity.

Reads the sources, references and defines from the Unity-generated Editools.csproj and
Editools.Editor.csproj at the project root and feeds them to Roslyn. Files under
Runtime/GreyGeometry are compiled first as their own assembly, as their asmdef does.

    py compile_check.py [--shadow <dir>] [--deletions <file>]

--shadow     a folder that mirrors the project root (a defer shadow). A source that exists
             there replaces the project's copy; .cs files that exist only there are added.
--deletions  a text file of project-relative paths to leave out.

Checks compilation only. Exit code 0 when all three assemblies compile.
"""
import argparse
import os
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

EDITOOLS = "Assets/Standard Assets/Editools"
GEOMETRY = EDITOOLS + "/Runtime/GreyGeometry/"
RUNTIME = EDITOOLS + "/Runtime/"
EDITOR = EDITOOLS + "/Editor/"


def project_root():
    folder = os.path.dirname(os.path.abspath(__file__))
    while not os.path.isfile(os.path.join(folder, "ProjectSettings", "ProjectVersion.txt")):
        parent = os.path.dirname(folder)
        if parent == folder:
            sys.exit("no Unity project root above " + __file__)
        folder = parent
    return folder


def read_csproj(path):
    ns = {"m": "http://schemas.microsoft.com/developer/msbuild/2003"}
    tree = ET.parse(path)
    defines = ""
    for node in tree.iterfind(".//m:DefineConstants", ns):
        if node.text and len(node.text) > len(defines):
            defines = node.text
    lang = tree.find(".//m:LangVersion", ns).text
    sources = [n.get("Include").replace("\\", "/") for n in tree.iterfind(".//m:Compile", ns)]
    references = [n.text for n in tree.iterfind(".//m:Reference/m:HintPath", ns)]
    return defines, lang, sources, references


def csc_path():
    listing = subprocess.run(["dotnet", "--list-sdks"], capture_output=True, text=True, check=True).stdout
    sdks = re.findall(r"^(\S+) \[(.+)\]$", listing, re.M)
    version, folder = sorted(sdks, key=lambda s: [int(p) for p in re.findall(r"\d+", s[0])])[-1]
    return os.path.join(folder, version, "Roslyn", "bincore", "csc.dll")


def compile_assembly(name, sources, references, defines, lang, out_dir, csc):
    out = os.path.join(out_dir, name + ".dll")
    lines = ["-target:library", "-nologo", "-nostdlib+", "-warn:0", "-langversion:" + lang,
             '-define:"' + defines + '"', '-out:"' + out + '"']
    lines += ['-r:"' + r + '"' for r in references]
    lines += ['"' + s + '"' for s in sources]
    rsp = os.path.join(out_dir, name + ".rsp")
    with open(rsp, "w", encoding="utf-8") as f:
        f.write("\n".join(lines))
    result = subprocess.run(["dotnet", csc, "@" + rsp], capture_output=True, text=True)
    errors = [l for l in result.stdout.splitlines() if ": error " in l]
    print(f"{name}: {len(sources)} sources, {'OK' if result.returncode == 0 else str(len(errors)) + ' errors'}")
    for line in errors[:80]:
        print("  " + line)
    return out if result.returncode == 0 else None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--shadow")
    parser.add_argument("--deletions")
    args = parser.parse_args()

    root = project_root()
    os.chdir(root)
    deleted = set()
    if args.deletions:
        with open(args.deletions, encoding="utf-8") as f:
            deleted = {l.strip().replace("\\", "/") for l in f if l.strip()}

    defines, lang, runtime_sources, runtime_refs = read_csproj("Editools.csproj")
    editor_defines, _, editor_sources, editor_refs = read_csproj("Editools.Editor.csproj")
    geometry_csproj = "Editools.GreyGeometry.csproj"
    if os.path.isfile(geometry_csproj):
        runtime_sources += read_csproj(geometry_csproj)[2]

    def with_shadow(sources, prefix):
        present = {s for s in sources if s not in deleted}
        if args.shadow:
            shadow_prefix = os.path.join(args.shadow, prefix)
            for folder, _, files in os.walk(shadow_prefix):
                for name in files:
                    if name.endswith(".cs"):
                        rel = os.path.relpath(os.path.join(folder, name), args.shadow).replace("\\", "/")
                        if "~/" not in rel:
                            present.add(rel)
        resolved = []
        for rel in sorted(present):
            shadow = os.path.join(args.shadow, rel) if args.shadow else None
            resolved.append(shadow if shadow and os.path.isfile(shadow) else rel)
        return present, resolved

    runtime_present, _ = with_shadow(runtime_sources, RUNTIME)
    geometry = sorted(s for s in runtime_present if s.startswith(GEOMETRY))
    runtime = sorted(s for s in runtime_present if not s.startswith(GEOMETRY))
    _, editor = with_shadow(editor_sources, EDITOR)

    def resolve(rels):
        out = []
        for rel in rels:
            shadow = os.path.join(args.shadow, rel) if args.shadow else None
            out.append(shadow if shadow and os.path.isfile(shadow) else rel)
        return out

    csc = csc_path()
    out_dir = tempfile.mkdtemp(prefix="editools-compile-")
    ok = True
    refs = list(runtime_refs)
    if geometry:
        geometry_dll = compile_assembly("Editools.GreyGeometry", resolve(geometry), runtime_refs, defines, lang, out_dir, csc)
        if not geometry_dll:
            return 1
        refs.append(geometry_dll)
    runtime_dll = compile_assembly("Editools", resolve(runtime), refs, defines, lang, out_dir, csc)
    if not runtime_dll:
        return 1
    editor_refs = [r for r in editor_refs if os.path.basename(r) not in ("Editools.dll", "Editools.GreyGeometry.dll")]
    editor_dll = compile_assembly("Editools.Editor", editor, editor_refs + refs[len(runtime_refs):] + [runtime_dll],
                                  editor_defines, lang, out_dir, csc)
    return 0 if ok and editor_dll else 1


if __name__ == "__main__":
    sys.exit(main())
