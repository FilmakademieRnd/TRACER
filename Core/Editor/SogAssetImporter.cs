#if UNITY_EDITOR
using System.IO;
using tracer;
using UnityEditor.AssetImporters;
using UnityEngine;

//!
//! Custom Unity ScriptedImporter that automatically imports .sog archives as placeable GameObject prefabs with compressed editor splat data.
//!
[ScriptedImporter(1, "sog")]
public class SogAssetImporter : ScriptedImporter
{
    [Range(0, 3)]
    public int MaxShDegree = 3;
    public SogCoordinateMode CoordinateSystem = SogCoordinateMode.AutoDetect;

    //!
    //! Imports a .sog file into the Unity AssetDatabase, creating a GsplatEditorAsset data sub-asset and a main GameObject prefab with GsplatRenderer.
    //!
    //! @param ctx The Unity asset import context for registering generated objects.
    //!
    public override void OnImportAsset(AssetImportContext ctx)
    {
        SogConvertedData data = SogConverterCore.ConvertSogFile(ctx.assetPath, MaxShDegree, CoordinateSystem);
        string baseName = Path.GetFileNameWithoutExtension(ctx.assetPath);

        GsplatEditorAsset editorAsset = ScriptableObject.CreateInstance<GsplatEditorAsset>();
        editorAsset.name = baseName + "_Data";
        editorAsset.count = data.count;
        editorAsset.shBands = data.shBands;
        editorAsset.shCentroidCount = data.shCentroidCount;
        editorAsset.boundsCenter = data.boundsCenter;
        editorAsset.boundsExtents = data.boundsExtents;
        editorAsset.compressedSplats = data.compressedSplats;
        editorAsset.compressedSHLabels = data.compressedSHLabels;
        editorAsset.compressedCentroids = data.compressedCentroids;

        GameObject rootObj = new GameObject(baseName);
        GsplatRenderer renderer = rootObj.AddComponent<GsplatRenderer>();
        renderer.EditorSplatAsset = editorAsset;

        ctx.AddObjectToAsset("MainPrefab", rootObj);
        ctx.AddObjectToAsset("SplatData", editorAsset);
        ctx.SetMainObject(rootObj);
    }
}
#endif