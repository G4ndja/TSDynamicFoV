using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class BuildFoVBundle
{
    public static void Build()
    {
        const string shaderAssetPath = "Assets/Shaders/TSDynamicFoV.shader";
        const string bundleName = "tsdynamicfov_shaders.bundle";

        string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string outDir = Path.Combine(projectRoot, "BuildOutput");
        string repoAssetsBundlesDir = Path.GetFullPath(Path.Combine(projectRoot, "..", "assets", "bundles"));
        string finalBundlePath = Path.Combine(repoAssetsBundlesDir, bundleName);

        Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderAssetPath);
        if (shader == null)
        {
            Debug.LogError("[TSDynamicFoV] Shader asset not found at: " + shaderAssetPath);
            EditorApplication.Exit(1);
            return;
        }

        if (ShaderUtil.ShaderHasError(shader))
        {
            Debug.LogError("[TSDynamicFoV] Shader has compilation errors: " + shaderAssetPath);
            EditorApplication.Exit(4);
            return;
        }

        if (Directory.Exists(outDir))
            Directory.Delete(outDir, true);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(repoAssetsBundlesDir);

        var builds = new[]
        {
            new AssetBundleBuild
            {
                assetBundleName = bundleName,
                assetNames = new[] { shaderAssetPath }
            }
        };

        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
            outDir,
            builds,
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
            BuildTarget.StandaloneWindows64);

        if (manifest == null)
        {
            Debug.LogError("[TSDynamicFoV] BuildPipeline.BuildAssetBundles returned null manifest.");
            EditorApplication.Exit(2);
            return;
        }

        string builtBundlePath = Path.Combine(outDir, bundleName);
        if (!File.Exists(builtBundlePath))
        {
            Debug.LogError("[TSDynamicFoV] Built AssetBundle missing at: " + builtBundlePath);
            EditorApplication.Exit(3);
            return;
        }

        File.Copy(builtBundlePath, finalBundlePath, true);
        Debug.Log("[TSDynamicFoV] Successfully built AssetBundle: " + finalBundlePath + " (" + new FileInfo(finalBundlePath).Length + " bytes)");
    }
}
