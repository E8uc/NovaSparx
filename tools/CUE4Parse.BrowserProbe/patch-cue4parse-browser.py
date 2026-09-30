#!/usr/bin/env python3
from pathlib import Path
import sys

if len(sys.argv) != 2:
    raise SystemExit("usage: patch-cue4parse-browser.py <CUE4Parse repo root>")

root = Path(sys.argv[1]).resolve()
byte_archive = root / "CUE4Parse" / "UE4" / "Readers" / "FByteArchive.cs"
toc_resource = root / "CUE4Parse" / "UE4" / "IO" / "Objects" / "FIoStoreTocResource.cs"

for file in (byte_archive, toc_resource):
    if not file.is_file():
        raise SystemExit(f"missing CUE4Parse source file: {file}")

text = byte_archive.read_text(encoding="utf-8")
old = """        private readonly byte[] _data;

        public FByteArchive(string name, byte[] data, VersionContainer? versions = null) : base(versions)
"""
new = """        private readonly byte[] _data;

        // Browser IoStore parsing already owns a bounded compact TOC byte[].
        // Expose it only inside the CUE4Parse assembly so FIoStoreTocResource
        // can parse that same buffer instead of cloning tens of MiB again.
        internal byte[] BackingData => _data;

        public FByteArchive(string name, byte[] data, VersionContainer? versions = null) : base(versions)
"""
if old not in text:
    raise SystemExit("FByteArchive patch anchor not found")
byte_archive.write_text(text.replace(old, new, 1), encoding="utf-8")

text = toc_resource.read_text(encoding="utf-8")
old = """            _tocAr = Ar;
            var streamBuffer = new byte[Ar.Length];
            Ar.Read(streamBuffer, 0, streamBuffer.Length);

            if (Ar.Game is GAME_TheFinals or GAME_ArcRaiders)
"""
new = """            _tocAr = Ar;

            byte[] streamBuffer;
            if (Ar is FByteArchive byteArchive &&
                byteArchive.Position == 0 &&
                byteArchive.Length == byteArchive.BackingData.LongLength)
            {
                // BrowserTextureRuntime already fetched a bounded compact TOC
                // into this exact FByteArchive. Reuse it: cloning the buffer
                // here doubles peak WASM memory and crashes mobile WebKit on
                // large Fortnite containers such as pakchunk40.
                streamBuffer = byteArchive.BackingData;
                Ar.Position = Ar.Length;
            }
            else
            {
                streamBuffer = new byte[Ar.Length];
                Ar.Read(streamBuffer, 0, streamBuffer.Length);
            }

            if (Ar.Game is GAME_TheFinals or GAME_ArcRaiders)
"""
if old not in text:
    raise SystemExit("FIoStoreTocResource patch anchor not found")
toc_resource.write_text(text.replace(old, new, 1), encoding="utf-8")

print(f"Patched browser CUE4Parse TOC buffer ownership under {root}")
