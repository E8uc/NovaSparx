# Real Mesh reference probe

This is a bounded desktop reference, not an enabled browser Mesh viewer.

## Confirmed archive alignment defect

Build: `++Fortnite+Release-42.20-CL-58011042-Windows`.
Asset: `FortniteGame/Plugins/GameFeatures/Juno/FigureCosmetics/Content/Props/Emote/CallWaiting/Mesh/SM_CallWaiting.uasset`.
Container: `pakchunk1009-WindowsClient.utoc`.

Default CUE4Parse settings interpreted the retained desktop `minMobileLODIdx`
field as a zero LOD count. Nanite started at byte 2635 instead of 6735 and
interpreted a section header as resource flags, then attempted a 16 MiB array
inside an 8490-byte package. This was not evidence of corrupt Nanite data.

Setting `StaticMesh.KeepMobileMinLODSettingOnDesktop` through `optionOverrides`
(which survives VersionContainer.Clone) fixed this exact asset on pinned master
`eecbd416f358460e8552de93b4f6157ddd673a85`.
Runtime proof: https://github.com/E8uc/NovaSparx/actions/runs/36407105414

- 5 resident LODs, first LOD: 80 vertices, 132 indices, 44 triangles.
- 1 material slot; finite positions and UVs, checked index/section bounds.
- Positions SHA256: `859A3ADE0CE65723EC1C4D93743D807A1C729EE9D916B8A622EAC956DEB6F835`.
- Indices SHA256: `B30B26110A3250C61F1D2C04914B88653C714983612560A9925577ED9D82E86E`.
- UV0 SHA256: `D928D103428F35C1FE19C578A5EBD18139D2EE361A5F59058C6F3DB996CC9EB5`.
- Logical CAS reads: 24,337,184 bytes; no Back4App processing.

Do not generalize this setting to every Unreal game/build. Do not bypass Nanite
serialization or silently replace the mesh with a texture if parsing fails.
The trace script modifies only the isolated CI upstream checkout and restores
archive position after inspecting at most 96 bytes.

## Remaining browser proof

Register StaticMesh in the trimmed browser runtime, apply the verified setting
in its mesh-specific configuration, compare geometry hashes with this reference,
resolve the material references and textures, and render a framed elevated
three-quarter view matching the user's reference image. A working desktop
reference does not establish browser rendering or material correctness.
Keep the interactive View 3D feature disabled until separately proven.
