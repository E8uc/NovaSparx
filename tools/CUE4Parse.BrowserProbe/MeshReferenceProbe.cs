using System.Runtime.InteropServices.JavaScript;

internal static partial class MeshReferenceProbe
{
    [JSImport(
        "reportMeshMaterialReferences",
        "texture-view")]
    internal static partial void Report(
        string path,
        string referencesJson);
}
