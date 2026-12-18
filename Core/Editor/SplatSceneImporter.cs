#if UNITY_EDITOR
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;

//!
//! Unity Editor window utility for converting compressed .sog archives directly into TRACER scene files (.header, .splats, .nodes).
//!
public class SplatSceneImporter : EditorWindow
{
    private string m_sourceSogPath = "";
    private string m_targetSceneName = "SplatScene";
    private int m_shDegree = 3;
    private Vector3 m_importPosition = Vector3.zero;
    private Vector3 m_importRotationEuler = Vector3.zero;
    private Vector3 m_importScale = Vector3.one;
    private SogCoordinateMode m_coordMode = SogCoordinateMode.AutoDetect;
    private Vector2 m_scrollPos;

    //!
    //! Opens the TRACER SOG-to-Scene converter window in the Unity Editor.
    //!
    [UnityEditor.MenuItem("TRACER/Tools/Import SOG to TRACER Format")]
    public static void ShowWindow()
    {
        GetWindow<SplatSceneImporter>("Splat Importer");
    }

    //!
    //! Renders the custom EditorWindow user interface for configuring source files, transforms, and conversion options.
    //!
    private void OnGUI()
    {
        m_scrollPos = EditorGUILayout.BeginScrollView(m_scrollPos);

        GUILayout.Label("TRACER ZIP/SOG Gaussian Splat Converter Tool", EditorStyles.boldLabel);
        EditorGUILayout.Space(4);

        EditorGUILayout.BeginHorizontal();
        m_sourceSogPath = EditorGUILayout.TextField("Source SOG File", m_sourceSogPath);
        if (GUILayout.Button("Browse", GUILayout.Width(60)))
        {
            m_sourceSogPath = EditorUtility.OpenFilePanel("Select Compressed SOG File", "", "sog");
        }
        EditorGUILayout.EndHorizontal();

        m_targetSceneName = EditorGUILayout.TextField("Target Scene Name", m_targetSceneName);
        m_shDegree = EditorGUILayout.IntSlider("Max SH Degree", m_shDegree, 0, 3);
        m_coordMode = (SogCoordinateMode)EditorGUILayout.EnumPopup("Coordinate System", m_coordMode);

        EditorGUILayout.Space(8);
        GUILayout.Label("Initial Node Transform", EditorStyles.boldLabel);

        m_importPosition = DrawVerticalVector3("Position", m_importPosition);
        m_importRotationEuler = DrawVerticalVector3("Rotation (Euler)", m_importRotationEuler);
        m_importScale = DrawVerticalVector3("Scale", m_importScale);

        EditorGUILayout.Space(6f);
        EditorGUILayout.BeginHorizontal();
        GUILayout.FlexibleSpace();
        if (GUILayout.Button("Reset Transform", GUILayout.Width(150)))
        {
            m_importPosition = Vector3.zero;
            m_importRotationEuler = Vector3.zero;
            m_importScale = Vector3.one;
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(10);
        if (GUILayout.Button("Convert and Inject into TRACER Scene Files", GUILayout.Height(30)))
        {
            ConvertSogToTracer();
        }

        EditorGUILayout.EndScrollView();
    }

    //!
    //! Draws a vertical X/Y/Z float input group for a Vector3 property in the editor window.
    //!
    //! @param label Display title shown above the X, Y, and Z fields.
    //! @param value Current Vector3 value to edit.
    //! @return Updated Vector3 value after user input.
    //!
    private Vector3 DrawVerticalVector3(string label, Vector3 value)
    {
        EditorGUILayout.LabelField(label, EditorStyles.miniBoldLabel);
        EditorGUI.indentLevel++;
        value.x = EditorGUILayout.FloatField("X", value.x);
        value.y = EditorGUILayout.FloatField("Y", value.y);
        value.z = EditorGUILayout.FloatField("Z", value.z);
        EditorGUI.indentLevel--;
        EditorGUILayout.Space(2);
        return value;
    }

    //!
    //! Converts the selected .sog archive via SogConverterCore and writes the resulting .header, .splats, and .nodes files to persistentDataPath.
    //!
    private void ConvertSogToTracer()
    {
        if (string.IsNullOrEmpty(m_sourceSogPath) || !File.Exists(m_sourceSogPath))
        {
            EditorUtility.DisplayDialog("Error", "Please select a valid source .sog file first!", "OK");
            return;
        }

        try
        {
            // 1. Write .header file
            string headerFilePath = Path.Combine(Application.persistentDataPath, m_targetSceneName + ".header");
            byte[] headerBytes = new byte[8];
            Span<byte> headerSpan = headerBytes;
            float defaultLightIntensity = 1.0f;
            MemoryMarshal.Write(headerSpan.Slice(0, 4), ref defaultLightIntensity);
            headerSpan[4] = 0;
            headerSpan[5] = 60;
            File.WriteAllBytes(headerFilePath, headerBytes);

            // 2. Convert & compress SOG payload via shared core
            SogConvertedData data = SogConverterCore.ConvertSogFile(m_sourceSogPath, m_shDegree, m_coordMode);

            // 3. Write version-101 .splats file
            int totalSplatsFileSize = (7 * sizeof(int)) + (6 * sizeof(float)) +
                                      data.compressedSplats.Length + data.compressedSHLabels.Length + data.compressedCentroids.Length;

            byte[] compiledSplatBuffer = new byte[totalSplatsFileSize];
            Span<byte> targetSpan = compiledSplatBuffer;
            int tIdx = 0;

            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), 101); tIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), data.count); tIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), data.shBands); tIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), data.shCentroidCount); tIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), data.compressedSplats.Length); tIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), data.compressedSHLabels.Length); tIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(targetSpan.Slice(tIdx, 4), data.compressedCentroids.Length); tIdx += 4;

            Span<float> boundsOut = MemoryMarshal.Cast<byte, float>(targetSpan.Slice(tIdx, 24));
            boundsOut[0] = data.boundsCenter.x;
            boundsOut[1] = data.boundsCenter.y;
            boundsOut[2] = data.boundsCenter.z;
            boundsOut[3] = data.boundsExtents.x;
            boundsOut[4] = data.boundsExtents.y;
            boundsOut[5] = data.boundsExtents.z;
            tIdx += 24;

            data.compressedSplats.AsSpan().CopyTo(targetSpan.Slice(tIdx, data.compressedSplats.Length));
            tIdx += data.compressedSplats.Length;

            if (data.compressedSHLabels.Length > 0)
            {
                data.compressedSHLabels.AsSpan().CopyTo(targetSpan.Slice(tIdx, data.compressedSHLabels.Length));
                tIdx += data.compressedSHLabels.Length;
            }

            if (data.compressedCentroids.Length > 0)
            {
                data.compressedCentroids.AsSpan().CopyTo(targetSpan.Slice(tIdx, data.compressedCentroids.Length));
                tIdx += data.compressedCentroids.Length;
            }

            string splatsDestPath = Path.Combine(Application.persistentDataPath, m_targetSceneName + ".splats");
            File.WriteAllBytes(splatsDestPath, compiledSplatBuffer);

            // 4. Write .nodes file
            string nodesFilePath = Path.Combine(Application.persistentDataPath, m_targetSceneName + ".nodes");
            byte[] nodeBlock = new byte[128];
            Span<byte> nodeSpan = nodeBlock;
            int nIdx = 0;

            BinaryPrimitives.WriteInt32LittleEndian(nodeSpan.Slice(nIdx, 4), 6); nIdx += 4; // NodeType.SPLAT
            BinaryPrimitives.WriteInt32LittleEndian(nodeSpan.Slice(nIdx, 4), 1); nIdx += 4; // editable
            BinaryPrimitives.WriteInt32LittleEndian(nodeSpan.Slice(nIdx, 4), 0); nIdx += 4; // childCount

            Vector3 targetPos = m_importPosition;
            MemoryMarshal.Write(nodeSpan.Slice(nIdx, 12), ref targetPos); nIdx += 12;

            Vector3 targetScale = m_importScale;
            MemoryMarshal.Write(nodeSpan.Slice(nIdx, 12), ref targetScale); nIdx += 12;

            Quaternion targetRot = Quaternion.Euler(m_importRotationEuler);
            MemoryMarshal.Write(nodeSpan.Slice(nIdx, 16), ref targetRot); nIdx += 16;

            string pureFileName = Path.GetFileNameWithoutExtension(m_sourceSogPath);
            Span<byte> nameFieldSpan = nodeSpan.Slice(nIdx, 64);
            nameFieldSpan.Clear();

            if (!string.IsNullOrEmpty(pureFileName))
            {
                if (pureFileName.Length > 63) pureFileName = pureFileName.Substring(0, 63);
                System.Text.Encoding.ASCII.GetBytes(pureFileName, nameFieldSpan);
            }
            nIdx += 64;

            BinaryPrimitives.WriteInt32LittleEndian(nodeSpan.Slice(nIdx, 4), 0); nIdx += 4; // gsId
            BinaryPrimitives.WriteInt32LittleEndian(nodeSpan.Slice(nIdx, 4), data.shBands); nIdx += 4;
            BinaryPrimitives.WriteInt32LittleEndian(nodeSpan.Slice(nIdx, 4), 0); nIdx += 4;

            File.WriteAllBytes(nodesFilePath, nodeBlock);

            float sizeMB = totalSplatsFileSize / (1024f * 1024f);
            EditorUtility.DisplayDialog(
                "Success",
                $"Compressed GPU Splat Import Complete!\n\nAsset: '{pureFileName}'\nSplats: {data.count:N0}\nSH Bands: {data.shBands}\nOutput Size: {sizeMB:F2} MB",
                "OK"
            );
        }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("Conversion Failed", $"SOG conversion error: {ex.Message}", "OK");
        }
    }
}
#endif
