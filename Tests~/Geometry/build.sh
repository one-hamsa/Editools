#!/usr/bin/env bash
# Builds the offline tests of the geometry core (Runtime/GreyGeometry) against Unity's managed
# assemblies. Nothing is written into the source tree: output goes to GEOMETRY_OUT.
#   GEOMETRY_SRC   sources to compile (default: Runtime/GreyGeometry; point it at a defer shadow copy)
#   GEOMETRY_OUT   build output (default: <project>/Library/GreyGeometryTests)
#   UNITY_MANAGED  Unity's Editor/Data/Managed folder (default: the Hub install of the project's version)
set -e
T="$(cd "$(dirname "$0")" && pwd)"
EDITOOLS="$(cd "$T/../.." && pwd)"
ROOT="$EDITOOLS"
while [ ! -f "$ROOT/ProjectSettings/ProjectVersion.txt" ]; do
  PARENT="$(dirname "$ROOT")"
  [ "$PARENT" = "$ROOT" ] && { echo "no Unity project above $EDITOOLS"; exit 1; }
  ROOT="$PARENT"
done
VER="$(sed -n 's/^m_EditorVersion: //p' "$ROOT/ProjectSettings/ProjectVersion.txt" | tr -d '\r')"
case "$(uname -s)" in
  Darwin) HUB="/Applications/Unity/Hub/Editor/$VER/Unity.app/Contents/Managed" ;;
  *)      HUB="C:/Program Files/Unity/Hub/Editor/$VER/Editor/Data/Managed" ;;
esac
MANAGED="${UNITY_MANAGED:-$HUB}"
SRC="${GEOMETRY_SRC:-$EDITOOLS/Runtime/GreyGeometry}"
OUT="${GEOMETRY_OUT:-$ROOT/Library/GreyGeometryTests}"
[ -d "$MANAGED" ] || { echo "Unity managed assemblies not found at $MANAGED (set UNITY_MANAGED)"; exit 1; }
[ -d "$SRC" ] || { echo "geometry sources not found at $SRC (set GEOMETRY_SRC)"; exit 1; }
for P in CellTest CsgTests OutlineTests; do
  dotnet build "$T/$P/$P.csproj" -c Release -nologo -v q --artifacts-path "$OUT/$P" \
    -p:GeometrySrc="$SRC" -p:UnityManaged="$MANAGED"
done
echo "built into $OUT"
