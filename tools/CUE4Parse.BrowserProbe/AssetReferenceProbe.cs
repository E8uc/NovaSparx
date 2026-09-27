using System.Runtime.InteropServices.JavaScript;

internal static partial class AssetReferenceProbe
{
    [JSImport("emit", "reference-view")]
    internal static partial void Emit(
        string path,
        string exportType,
        string referencesJson);
}
