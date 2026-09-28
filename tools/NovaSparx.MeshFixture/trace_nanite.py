"""Instrument pinned upstream source for the isolated mesh probe; never production."""
from pathlib import Path
import sys
root = Path(sys.argv[1]) / 'CUE4Parse/UE4/Assets/Exports'
p = root / 'Nanite/NaniteResources.cs'
s = p.read_text()
old = '        Archive = Ar;'
assert s.count(old) == 1
s = s.replace(old, '''        Archive = Ar;
        var tracePosition = Ar.Position;
        var traceBytes = Ar.ReadBytes((int)System.Math.Min(96, Ar.Length - Ar.Position));
        Ar.Position = tracePosition;
        System.Console.WriteLine($"NANITE_ENTER pos={tracePosition} length={Ar.Length} game={Ar.Game} ver={Ar.Ver} bytes={System.Convert.ToHexString(traceBytes)}");''')
old = '            RootData = Ar.ReadArray<byte>();'
assert s.count(old) == 1
s = s.replace(old, '''            var rootPosition = Ar.Position;
            var rootLength = Ar.Read<int>();
            Ar.Position = rootPosition;
            System.Console.WriteLine($"NANITE_ROOT pos={rootPosition} count={rootLength} flags={ResourceFlags} bulkFlags={StreamablePages.Header.BulkDataFlags} bulkSize={StreamablePages.Header.ElementCount} bulkOffset={StreamablePages.Header.OffsetInFile}");
''' + old)
p.write_text(s)
p = root / 'StaticMesh/FStaticMeshRenderData.cs'
s = p.read_text()
old = '            NaniteResources = new FNaniteResources(Ar);'
assert s.count(old) == 1
s = s.replace(old, '''            System.Console.WriteLine($"MESH_LODS pos={Ar.Position} count={LODs.Length}");
            foreach (var traceLod in LODs)
                System.Console.WriteLine($"MESH_LOD skipped={traceLod.SkipLod} vertices={traceLod.PositionVertexBuffer?.Verts.Length} indices={traceLod.IndexBuffer?.Buffer?.Length}");
''' + old)
p.write_text(s)
