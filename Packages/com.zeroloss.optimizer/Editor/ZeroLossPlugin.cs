using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Rendering;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

[assembly: ExportsPlugin(typeof(ZeroLoss.Editor.ZeroLossPlugin))]

namespace ZeroLoss.Editor
{
    internal struct ZeroLossPreviewStats
    {
        public int rigidMeshCandidates;
        public int blendShapeSplitCandidates;
        public int staticVertsOutOfBlendShapes;
        public int duplicateVertexTriangles;
        public int mergeableAdjacentSubmeshes;
        public int skinQualityTightenCandidates;
        public int uniformTextureCandidates;
        public int duplicateTextureCandidates;
        public bool usingRustNative;
    }

    public sealed class ZeroLossPlugin : Plugin<ZeroLossPlugin>
    {
        public override string DisplayName => "ZeroLoss Avatar Optimizer";

        // VRChat SDK Windows/Quest Performance Rank thresholds (Excellent, Good, Medium, Poor).
        private static readonly int[] SmrRankLimits = { 1, 2, 8, 16 };
        private static readonly int[] MatSlotRankLimits = { 4, 8, 16, 32 };

        protected override void Configure()
        {
            // Run AFTER Modular Avatar, VRCFury, TexTransTool, and AAO so all merging/masking/
            // outfit-removal passes finish first with zero interference.
            InPhase(BuildPhase.Optimizing)
                .AfterPlugin("nadena.dev.modular-avatar")
                .AfterPlugin("com.vrcfury.vrcfury")
                .AfterPlugin("net.rs64.tex-trans-tool")
                .AfterPlugin("com.anatawa12.avatar-optimizer")
                .Run("ZeroLoss Non-Destructive Pass", ctx =>
                {
                    var comps = ctx.AvatarRootObject.GetComponentsInChildren<ZeroLossOptimizer>(true);
                    if (comps == null || comps.Length == 0) return;

                    bool doTex = false, doSplit = false, doRigid = false, doPrune = false, doMeshOpt = false, doAnimOpt = false;
                    foreach (var c in comps)
                    {
                        doTex |= c.optimizeTexturesLossless;
                        doSplit |= c.splitSparseBlendShapes;
                        doRigid |= c.convertRigidSkinnedMeshes;
                        doPrune |= c.pruneUnreachableColliders;
                        doMeshOpt |= c.optimizeMeshTopologyAndCache;
                        doAnimOpt |= c.optimizeConstantAnimationCurves;
                    }

                    try
                    {
                        var allAnimatedPaths = CollectAnimatedPaths(ctx.AvatarRootObject, visibilityAndMaterialsOnly: false);
                        var visMatAnimatedPaths = CollectAnimatedPaths(ctx.AvatarRootObject, visibilityAndMaterialsOnly: true);

                        if (doTex)
                            SafeRun("OptimizeTexturesLossless", () => OptimizeTexturesLossless(ctx.AvatarRootObject, visMatAnimatedPaths));

                        if (doRigid)
                            SafeRun("ConvertRigidSkinnedMeshes", () => ConvertRigidSkinnedMeshes(ctx.AvatarRootObject, allAnimatedPaths));

                        if (doPrune)
                            SafeRun("PruneUnreachableColliders", () => PruneUnreachableColliders(ctx.AvatarRootObject, allAnimatedPaths));

                        if (doSplit)
                            SafeRun("SplitSparseBlendShapes", () => SplitSparseBlendShapes(ctx.AvatarRootObject, visMatAnimatedPaths));

                        if (doMeshOpt)
                            SafeRun("OptimizeMeshesForGpu", () => OptimizeMeshesForGpu(ctx.AvatarRootObject, visMatAnimatedPaths));

                        if (doAnimOpt)
                            SafeRun("OptimizeConstantAnimationCurves", () => OptimizeConstantAnimationCurves(ctx.AvatarRootObject));
                    }
                    finally
                    {
                        foreach (var c in comps)
                        {
                            if (c != null) UnityEngine.Object.DestroyImmediate(c);
                        }
                    }
                });
        }

        private static void SafeRun(string passName, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ZeroLoss] Pass '{passName}' skipped due to unexpected error (avatar upload is unaffected): {ex.Message}");
            }
        }

        private static bool AllMaterialsOpaqueAndValid(Material[] mats)
        {
            if (mats == null || mats.Length == 0) return false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null || mats[i].renderQueue >= 2500)
                    return false;
            }
            return true;
        }

        private static bool HasOnlyTransformAndSmr(GameObject go)
        {
            var comps = go.GetComponents<Component>();
            int count = 0;
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] == null) return false; // Missing script on GO -> do not touch!
                if (comps[i] is Transform || comps[i] is SkinnedMeshRenderer) count++;
                else return false;
            }
            return count == 2;
        }

        /// <summary>
        /// Walk all SerializedObject references on the avatar to find any SkinnedMeshRenderer
        /// referenced by another component (ParticleSystem Shape, Constraints, VRCSDK Descriptor, scripts).
        /// </summary>
        private static HashSet<SkinnedMeshRenderer> CollectReferencedSmrs(GameObject root)
        {
            var referenced = new HashSet<SkinnedMeshRenderer>();
            foreach (var comp in root.GetComponentsInChildren<Component>(true))
            {
                if (comp == null || comp is Transform || comp is SkinnedMeshRenderer) continue;
                try
                {
                    using (var so = new SerializedObject(comp))
                    {
                        var it = so.GetIterator();
                        while (it.Next(true))
                        {
                            if (it.propertyType == SerializedPropertyType.ObjectReference
                                && it.objectReferenceValue is SkinnedMeshRenderer smrRef)
                            {
                                referenced.Add(smrRef);
                            }
                        }
                    }
                }
                catch
                {
                    // Never fail on exotic third-party serialized components.
                }
            }
            return referenced;
        }

        private static int GetRankBucket(int value, int[] limits)
        {
            for (int i = 0; i < limits.Length; i++)
                if (value <= limits[i]) return i;
            return limits.Length;
        }

        private static bool WouldDegradeVrcRank(int curSmr, int newSmr, int curMatSlots, int newMatSlots)
        {
            return GetRankBucket(newSmr, SmrRankLimits) > GetRankBucket(curSmr, SmrRankLimits)
                || GetRankBucket(newMatSlots, MatSlotRankLimits) > GetRankBucket(curMatSlots, MatSlotRankLimits);
        }

        private static void CountAvatarRankMetrics(GameObject root, out int smrCount, out int matSlots)
        {
            smrCount = 0;
            matSlots = 0;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (r is SkinnedMeshRenderer) smrCount++;
                if (r.sharedMaterials != null) matSlots += r.sharedMaterials.Length;
            }
        }

        internal static ZeroLossPreviewStats AnalyzeReadOnly(GameObject root)
        {
            var stats = new ZeroLossPreviewStats { usingRustNative = NativeBridge.IsNativeAvailable() };
            if (root == null) return stats;

            var allAnim = CollectAnimatedPaths(root, visibilityAndMaterialsOnly: false);
            var visAnim = CollectAnimatedPaths(root, visibilityAndMaterialsOnly: true);
            var physBoneTransforms = CollectPhysBoneChainTransforms(root);
            var referencedSmrs = CollectReferencedSmrs(root);
            CountAvatarRankMetrics(root, out int curSmr, out int curSlots);

            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = smr.sharedMesh;
                if (mesh == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(smr.transform, root.transform);

                if (smr.enabled && smr.gameObject.activeInHierarchy && mesh.blendShapeCount == 0
                    && HasOnlyTransformAndSmr(smr.gameObject)
                    && !referencedSmrs.Contains(smr)
                    && AllMaterialsOpaqueAndValid(smr.sharedMaterials)
                    && !IsPathOrHierarchyAnimated(relPath, allAnim)
                    && TryGetSingleRigidBone(root, smr, mesh, physBoneTransforms, allAnim, out _))
                {
                    stats.rigidMeshCandidates++;
                }

                if (mesh.blendShapeCount > 0
                    && smr.transform != root.transform
                    && HasOnlyTransformAndSmr(smr.gameObject)
                    && !referencedSmrs.Contains(smr)
                    && !physBoneTransforms.Contains(smr.transform.parent)
                    && AllMaterialsOpaqueAndValid(smr.sharedMaterials)
                    && !IsPathOrHierarchyAnimated(relPath, visAnim)
                    && CanSafelySplit(smr, mesh))
                {
                    var activeMask = ClassifyBlendShapeVerticesStreaming(mesh);
                    if (activeMask != null)
                    {
                        int active = 0;
                        for (int i = 0; i < activeMask.Length; i++)
                            if (activeMask[i] != 0) active++;
                        int staticCount = mesh.vertexCount - active;
                        if (active > 0 && staticCount >= 256 && staticCount >= mesh.vertexCount / 20
                            && !WouldDegradeVrcRank(curSmr, curSmr + 1, curSlots, curSlots + smr.sharedMaterials.Length))
                        {
                            stats.blendShapeSplitCandidates++;
                            stats.staticVertsOutOfBlendShapes += staticCount;
                        }
                    }
                }

                if (smr.quality == SkinQuality.Auto && smr.GetComponent<Cloth>() == null && ComputeMaxBonesPerVertex(mesh) < 4)
                    stats.skinQualityTightenCandidates++;
            }

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r.GetComponent<Cloth>() != null) continue;
                var mesh = GetRendererMesh(r);
                if (mesh == null || !AllSubmeshesAreTriangles(mesh)) continue;

                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                var mats = r.sharedMaterials;
                bool canMerge = !IsPathOrHierarchyAnimated(relPath, visAnim)
                    && mats != null && mats.Length == mesh.subMeshCount;

                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    var tris = mesh.GetTriangles(s);
                    for (int i = 0; i < tris.Length; i += 3)
                    {
                        if (tris[i] == tris[i + 1] || tris[i + 1] == tris[i + 2] || tris[i + 2] == tris[i])
                            stats.duplicateVertexTriangles++;
                    }
                    if (canMerge && s > 0 && CanMergeAdjacentMaterials(mats[s - 1], mats[s]))
                        stats.mergeableAdjacentSubmeshes++;
                }
            }

            CountTextureCandidatesReadOnly(root, visAnim, out stats.uniformTextureCandidates, out stats.duplicateTextureCandidates);
            return stats;
        }

        private static bool IsHdrTextureFormat(TextureFormat fmt)
        {
            return fmt == TextureFormat.RGBAHalf
                || fmt == TextureFormat.RGBAFloat
                || fmt == TextureFormat.BC6H
                || fmt == TextureFormat.RHalf
                || fmt == TextureFormat.RGHalf
                || fmt == TextureFormat.RFloat
                || fmt == TextureFormat.RGFloat;
        }

        private static bool IsStandardColorFormat(TextureFormat fmt)
        {
            switch (fmt)
            {
                case TextureFormat.RGBA32:
                case TextureFormat.ARGB32:
                case TextureFormat.RGB24:
                case TextureFormat.BGRA32:
                case TextureFormat.DXT1:
                case TextureFormat.DXT1Crunched:
                case TextureFormat.DXT5:
                case TextureFormat.DXT5Crunched:
                case TextureFormat.BC7:
                case TextureFormat.ASTC_4x4:
                case TextureFormat.ASTC_5x5:
                case TextureFormat.ASTC_6x6:
                case TextureFormat.ASTC_8x8:
                case TextureFormat.ASTC_10x10:
                case TextureFormat.ASTC_12x12:
                    return true;
                default:
                    return false;
            }
        }

        private static TextureImporterType GetTextureImporterType(Texture2D tex)
        {
            string assetPath = AssetDatabase.GetAssetPath(tex);
            if (!string.IsNullOrEmpty(assetPath))
            {
                var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (importer != null) return importer.textureType;
            }
            return TextureImporterType.Default;
        }

        private static bool CanSafelyCollapseUniform(Texture2D tex)
        {
            if (tex == null || (tex.width <= 4 && tex.height <= 4)) return false;
            if (IsHdrTextureFormat(tex.format) || !IsStandardColorFormat(tex.format)) return false;
            if (GetTextureImporterType(tex) != TextureImporterType.Default) return false;
            return true;
        }

        /// <summary>
        /// Safely extract RGBA8 bytes from a Texture2D without mutating its importer.
        /// Uses fast CPU path when readable, or GPU RenderTexture blit when graphics device is active.
        /// </summary>
        private static byte[] TryReadRgba8Bytes(Texture2D tex)
        {
            if (tex == null || tex.width <= 0 || tex.height <= 0 || IsHdrTextureFormat(tex.format))
                return null;
            if ((long)tex.width * tex.height > 16777216L) // Cap at 4096x4096 (64 MB buffer)
                return null;

            if (tex.isReadable)
            {
                try
                {
                    var px = tex.GetPixels32();
                    var bytes = new byte[px.Length * 4];
                    for (int i = 0; i < px.Length; i++)
                    {
                        int b = i * 4;
                        bytes[b] = px[i].r;
                        bytes[b + 1] = px[i].g;
                        bytes[b + 2] = px[i].b;
                        bytes[b + 3] = px[i].a;
                    }
                    return bytes;
                }
                catch { return null; }
            }

            // Headless -nographics cannot execute GPU Blit, and reduced Editor Texture Quality
            // (masterTextureLimit > 0) would sample lower mips instead of full-resolution mip 0.
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return null;
            #pragma warning disable CS0618
            if (QualitySettings.masterTextureLimit > 0)
                return null;
            #pragma warning restore CS0618

            var rw = tex.isDataSRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;
            var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, rw);
            var prev = RenderTexture.active;
            Texture2D tmp = null;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                tmp = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false, !tex.isDataSRGB);
                tmp.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0, false);
                var px = tmp.GetPixels32();
                var bytes = new byte[px.Length * 4];
                for (int i = 0; i < px.Length; i++)
                {
                    int b = i * 4;
                    bytes[b] = px[i].r;
                    bytes[b + 1] = px[i].g;
                    bytes[b + 2] = px[i].b;
                    bytes[b + 3] = px[i].a;
                }
                return bytes;
            }
            catch
            {
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                if (tmp != null) UnityEngine.Object.DestroyImmediate(tmp);
            }
        }

        private struct TexDedupKey : IEquatable<TexDedupKey>
        {
            public int width, height;
            public bool isSrgb, hasMipmaps;
            public TextureWrapMode wrapU, wrapV;
            public FilterMode filterMode;
            public int anisoLevel;
            public float mipBias;
            public TextureFormat format;
            public TextureImporterType importerType;
            public ulong hash;

            public bool Equals(TexDedupKey o) =>
                width == o.width && height == o.height && isSrgb == o.isSrgb && hasMipmaps == o.hasMipmaps
                && wrapU == o.wrapU && wrapV == o.wrapV && filterMode == o.filterMode
                && anisoLevel == o.anisoLevel && mipBias.Equals(o.mipBias)
                && format == o.format && importerType == o.importerType && hash == o.hash;

            public override bool Equals(object obj) => obj is TexDedupKey k && Equals(k);
            public override int GetHashCode() => HashCode.Combine(width, height, isSrgb, wrapU, filterMode, format, importerType, hash);
        }

        private static void CountTextureCandidatesReadOnly(
            GameObject root, HashSet<string> visMatAnimatedPaths, out int uniformCount, out int dupCount)
        {
            uniformCount = 0;
            dupCount = 0;
            var seenTex = new HashSet<Texture2D>();
            var buckets = new Dictionary<TexDedupKey, List<byte[]>>();

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                if (IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                foreach (var mat in mats)
                {
                    if (mat == null || mat.shader == null) continue;
                    int propCount = ShaderUtil.GetPropertyCount(mat.shader);
                    for (int p = 0; p < propCount; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        var tex = mat.GetTexture(ShaderUtil.GetPropertyName(mat.shader, p)) as Texture2D;
                        if (tex == null || !seenTex.Add(tex)) continue;
                        var bytes = TryReadRgba8Bytes(tex);
                        if (bytes == null) continue;

                        var solid = new byte[4];
                        if (CanSafelyCollapseUniform(tex) && NativeBridge.IsUniformRgba8(bytes, tex.width * tex.height, solid))
                        {
                            uniformCount++;
                            continue;
                        }

                        var key = new TexDedupKey
                        {
                            width = tex.width, height = tex.height, isSrgb = tex.isDataSRGB,
                            hasMipmaps = tex.mipmapCount > 1, wrapU = tex.wrapModeU, wrapV = tex.wrapModeV,
                            filterMode = tex.filterMode, anisoLevel = tex.anisoLevel, mipBias = tex.mipMapBias,
                            format = tex.format, importerType = GetTextureImporterType(tex),
                            hash = NativeBridge.HashBytes(bytes)
                        };
                        if (buckets.TryGetValue(key, out var list))
                        {
                            bool matched = false;
                            foreach (var prev in list)
                                if (NativeBridge.BytesEqualExact(prev, bytes)) { matched = true; break; }
                            if (matched) dupCount++;
                            else list.Add(bytes);
                        }
                        else
                        {
                            buckets[key] = new List<byte[]> { bytes };
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Zero-UV-change Texture VRAM optimizer:
        /// 1. Collapses 100% single-color Default Texture2D assets (>4x4) to 4x4 (0.0 pixel diff).
        /// 2. Deduplicates 100% byte-identical Texture2D instances sharing identical sampler/sRGB/format settings
        ///    to one canonical texture (preserves exact original BC7/DXT/ASTC bits).
        /// Never mutates original Material or Texture2D assets on disk.
        /// </summary>
        internal static void OptimizeTexturesLossless(GameObject root, HashSet<string> visMatAnimatedPaths)
        {
            var texReplacement = new Dictionary<Texture2D, Texture2D>();
            var analyzed = new HashSet<Texture2D>();
            var buckets = new Dictionary<TexDedupKey, List<(Texture2D tex, byte[] bytes)>>();
            var solidCache = new Dictionary<(uint rgba, bool isSrgb, bool hasMip, TextureWrapMode wu, TextureWrapMode wv, FilterMode fm, int aniso, float mipBias), Texture2D>();
            var clonedMats = new Dictionary<Material, Material>();

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                try
                {
                    if (r == null) continue;
                    string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                    if (IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;
                    var mats = r.sharedMaterials;
                    if (mats == null || mats.Length == 0) continue;

                    bool rendererMatChanged = false;
                    var newMats = (Material[])mats.Clone();

                    for (int mi = 0; mi < mats.Length; mi++)
                    {
                        var origMat = mats[mi];
                        if (origMat == null || origMat.shader == null) continue;

                        if (clonedMats.TryGetValue(origMat, out var existingClone))
                        {
                            newMats[mi] = existingClone;
                            rendererMatChanged = true;
                            continue;
                        }

                        var propSwaps = new List<(string prop, Texture2D rep)>();
                        int propCount = ShaderUtil.GetPropertyCount(origMat.shader);
                        for (int p = 0; p < propCount; p++)
                        {
                            if (ShaderUtil.GetPropertyType(origMat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                            string propName = ShaderUtil.GetPropertyName(origMat.shader, p);
                            var tex = origMat.GetTexture(propName) as Texture2D;
                            if (tex == null) continue;

                            if (!analyzed.Contains(tex))
                            {
                                analyzed.Add(tex);
                                var bytes = TryReadRgba8Bytes(tex);
                                if (bytes != null)
                                {
                                    var solid = new byte[4];
                                    if (CanSafelyCollapseUniform(tex)
                                        && NativeBridge.IsUniformRgba8(bytes, tex.width * tex.height, solid))
                                    {
                                        uint packed = (uint)(solid[0] | (solid[1] << 8) | (solid[2] << 16) | (solid[3] << 24));
                                        var skey = (packed, tex.isDataSRGB, tex.mipmapCount > 1, tex.wrapModeU, tex.wrapModeV, tex.filterMode, tex.anisoLevel, tex.mipMapBias);
                                        if (!solidCache.TryGetValue(skey, out var tiny))
                                        {
                                            tiny = new Texture2D(4, 4, TextureFormat.RGBA32, tex.mipmapCount > 1, !tex.isDataSRGB);
                                            tiny.name = tex.name + "_4x4";
                                            tiny.wrapModeU = tex.wrapModeU;
                                            tiny.wrapModeV = tex.wrapModeV;
                                            tiny.filterMode = tex.filterMode;
                                            tiny.anisoLevel = tex.anisoLevel;
                                            tiny.mipMapBias = tex.mipMapBias;
                                            var c32 = new Color32(solid[0], solid[1], solid[2], solid[3]);
                                            var fill = new Color32[16];
                                            for (int k = 0; k < 16; k++) fill[k] = c32;
                                            tiny.SetPixels32(fill);
                                            tiny.Apply(tex.mipmapCount > 1, makeNoLongerReadable: true);
                                            solidCache[skey] = tiny;
                                        }
                                        texReplacement[tex] = tiny;
                                    }
                                    else
                                    {
                                        var key = new TexDedupKey
                                        {
                                            width = tex.width, height = tex.height, isSrgb = tex.isDataSRGB,
                                            hasMipmaps = tex.mipmapCount > 1, wrapU = tex.wrapModeU, wrapV = tex.wrapModeV,
                                            filterMode = tex.filterMode, anisoLevel = tex.anisoLevel, mipBias = tex.mipMapBias,
                                            format = tex.format, importerType = GetTextureImporterType(tex),
                                            hash = NativeBridge.HashBytes(bytes)
                                        };
                                        if (buckets.TryGetValue(key, out var list))
                                        {
                                            Texture2D canonical = null;
                                            foreach (var entry in list)
                                            {
                                                if (NativeBridge.BytesEqualExact(entry.bytes, bytes))
                                                {
                                                    canonical = entry.tex;
                                                    break;
                                                }
                                            }
                                            if (canonical != null) texReplacement[tex] = canonical;
                                            else list.Add((tex, bytes));
                                        }
                                        else
                                        {
                                            buckets[key] = new List<(Texture2D, byte[])> { (tex, bytes) };
                                        }
                                    }
                                }
                            }

                            if (texReplacement.TryGetValue(tex, out var rep) && rep != tex)
                                propSwaps.Add((propName, rep));
                        }

                        if (propSwaps.Count > 0)
                        {
                            // Always instantiate a material clone so neither disk assets nor materials shared
                            // with material-animated renderers are ever mutated in place.
                            var matClone = UnityEngine.Object.Instantiate(origMat);
                            foreach (var (propName, rep) in propSwaps)
                                matClone.SetTexture(propName, rep);
                            clonedMats[origMat] = matClone;
                            newMats[mi] = matClone;
                            rendererMatChanged = true;
                        }
                    }

                    if (rendererMatChanged)
                        r.sharedMaterials = newMats;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping lossless texture pass on '{r?.name}': {ex.Message}");
                }
            }
        }

        private static HashSet<string> CollectAnimatedPaths(GameObject root, bool visibilityAndMaterialsOnly)
        {
            var paths = new HashSet<string>();

            void ScanClip(AnimationClip clip, string prefix)
            {
                if (clip == null) return;
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    if (!visibilityAndMaterialsOnly
                        || binding.propertyName == "m_IsActive"
                        || binding.propertyName == "m_Enabled"
                        || binding.propertyName.StartsWith("material."))
                    {
                        paths.Add(CombinePath(prefix, binding.path));
                    }
                }
                foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    if (!visibilityAndMaterialsOnly
                        || binding.propertyName.StartsWith("m_Materials")
                        || binding.propertyName == "m_Mesh")
                    {
                        paths.Add(CombinePath(prefix, binding.path));
                    }
                }
            }

            void ScanController(RuntimeAnimatorController rac, string prefix)
            {
                if (rac == null) return;
                if (rac is AnimatorOverrideController aoc)
                {
                    var overrides = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    aoc.GetOverrides(overrides);
                    foreach (var kv in overrides)
                    {
                        ScanClip(kv.Key, prefix);
                        ScanClip(kv.Value, prefix);
                    }
                    ScanController(aoc.runtimeAnimatorController, prefix);
                    return;
                }
                foreach (var clip in rac.animationClips)
                    ScanClip(clip, prefix);
            }

            var desc = root.GetComponent<VRCAvatarDescriptor>();
            if (desc != null)
            {
                if (desc.baseAnimationLayers != null)
                    foreach (var l in desc.baseAnimationLayers) ScanController(l.animatorController, "");
                if (desc.specialAnimationLayers != null)
                    foreach (var l in desc.specialAnimationLayers) ScanController(l.animatorController, "");
            }

            foreach (var anim in root.GetComponentsInChildren<Animator>(true))
            {
                string animPrefix = AnimationUtility.CalculateTransformPath(anim.transform, root.transform);
                ScanController(anim.runtimeAnimatorController, animPrefix);
            }

            return paths;
        }

        private static string CombinePath(string prefix, string path)
        {
            if (string.IsNullOrEmpty(prefix)) return path ?? "";
            if (string.IsNullOrEmpty(path)) return prefix;
            return prefix + "/" + path;
        }

        private static bool IsPathOrHierarchyAnimated(string relPath, HashSet<string> animatedPaths)
        {
            if (animatedPaths.Contains(relPath)) return true;
            foreach (var ap in animatedPaths)
            {
                if (string.IsNullOrEmpty(ap)) continue;
                if (relPath.StartsWith(ap + "/") || ap.StartsWith(relPath + "/"))
                    return true;
            }
            return false;
        }

        private static HashSet<Transform> CollectPhysBoneChainTransforms(GameObject root)
        {
            var set = new HashSet<Transform>();
            foreach (var pb in root.GetComponentsInChildren<VRCPhysBone>(true))
            {
                var pbRoot = pb.rootTransform != null ? pb.rootTransform : pb.transform;
                if (pbRoot == null) continue;
                var ignored = pb.ignoreTransforms != null ? new HashSet<Transform>(pb.ignoreTransforms) : null;
                CollectSubtree(pbRoot, ignored, set);
            }
            return set;
        }

        private static void CollectSubtree(Transform t, HashSet<Transform> ignored, HashSet<Transform> dst)
        {
            if (t == null || (ignored != null && ignored.Contains(t))) return;
            dst.Add(t);
            for (int i = 0; i < t.childCount; i++)
                CollectSubtree(t.GetChild(i), ignored, dst);
        }

        private static void CopyRendererSettings(Renderer src, Renderer dst)
        {
            dst.enabled = src.enabled;
            dst.sharedMaterials = src.sharedMaterials;
            dst.shadowCastingMode = src.shadowCastingMode;
            dst.receiveShadows = src.receiveShadows;
            dst.probeAnchor = src.probeAnchor;
            dst.lightProbeUsage = src.lightProbeUsage;
            dst.reflectionProbeUsage = src.reflectionProbeUsage;
            dst.renderingLayerMask = src.renderingLayerMask;
            dst.sortingLayerID = src.sortingLayerID;
            dst.sortingOrder = src.sortingOrder;
            dst.rendererPriority = src.rendererPriority;
            dst.motionVectorGenerationMode = src.motionVectorGenerationMode;
            dst.staticShadowCaster = src.staticShadowCaster;
            dst.allowOcclusionWhenDynamic = src.allowOcclusionWhenDynamic;
        }

        private static bool TryGetSingleRigidBone(
            GameObject root,
            SkinnedMeshRenderer smr,
            Mesh mesh,
            HashSet<Transform> physBoneTransforms,
            HashSet<string> allAnimatedPaths,
            out int boneIndex)
        {
            boneIndex = -1;
            if (smr.bones == null || smr.bones.Length == 0 || mesh.bindposes == null || mesh.bindposes.Length != smr.bones.Length)
                return false;

            var weights = mesh.boneWeights;
            if (weights == null || weights.Length != mesh.vertexCount || weights.Length == 0)
                return false;

            int firstBone = weights[0].boneIndex0;
            if (firstBone < 0 || firstBone >= smr.bones.Length)
                return false;

            var targetBone = smr.bones[firstBone];
            if (targetBone == null) return false;

            // Never leak generated GameObjects outside the avatar clone.
            if (!targetBone.IsChildOf(root.transform))
                return false;

            // Inactive bone would make a visible SMR disappear if reparented under it.
            if (!targetBone.gameObject.activeInHierarchy)
                return false;

            // Never parent under an animated bone/ancestor (toggles or scale animations break MeshRenderer).
            string bonePath = AnimationUtility.CalculateTransformPath(targetBone, root.transform);
            if (IsPathOrHierarchyAnimated(bonePath, allAnimatedPaths))
                return false;

            // Never parent under a PhysBone chain (alters endpoints/multi-child physics).
            if (physBoneTransforms.Contains(targetBone))
                return false;

            // Require ~unit scale & positive world determinant (prevents 100x lilToon object-space outline bloat & flipped culling).
            Vector3 ls = targetBone.lossyScale;
            if (Mathf.Abs(ls.x - 1f) > 1e-3f || Mathf.Abs(ls.y - 1f) > 1e-3f || Mathf.Abs(ls.z - 1f) > 1e-3f)
                return false;
            if (targetBone.localToWorldMatrix.determinant <= 0f)
                return false;

            if (mesh.bindposes[firstBone].determinant <= 0f)
                return false;

            for (int i = 0; i < weights.Length; i++)
            {
                var bw = weights[i];
                if (bw.boneIndex0 != firstBone
                    || !(bw.weight0 >= 0.9999f)
                    || bw.weight1 != 0f
                    || bw.weight2 != 0f
                    || bw.weight3 != 0f)
                {
                    return false;
                }
            }

            boneIndex = firstBone;
            return true;
        }

        internal static void ConvertRigidSkinnedMeshes(GameObject root, HashSet<string> animatedPaths)
        {
            var physBoneTransforms = CollectPhysBoneChainTransforms(root);
            var referencedSmrs = CollectReferencedSmrs(root);
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                try
                {
                    if (smr == null || !smr.enabled || !smr.gameObject.activeInHierarchy)
                        continue;
                    if (!HasOnlyTransformAndSmr(smr.gameObject) || referencedSmrs.Contains(smr))
                        continue;
                    var mesh = smr.sharedMesh;
                    if (mesh == null || mesh.blendShapeCount > 0)
                        continue;
                    if (!AllMaterialsOpaqueAndValid(smr.sharedMaterials))
                        continue;

                    string relPath = AnimationUtility.CalculateTransformPath(smr.transform, root.transform);
                    if (IsPathOrHierarchyAnimated(relPath, animatedPaths))
                        continue;

                    if (!TryGetSingleRigidBone(root, smr, mesh, physBoneTransforms, animatedPaths, out int firstBone))
                        continue;

                    var targetBone = smr.bones[firstBone];
                    Matrix4x4 bindpose = mesh.bindposes[firstBone];
                    Matrix4x4 normalMat = bindpose.inverse.transpose;
                    var rigidMesh = UnityEngine.Object.Instantiate(mesh);
                    var verts = rigidMesh.vertices;
                    var norms = rigidMesh.normals;
                    var tans = rigidMesh.tangents;

                    for (int i = 0; i < verts.Length; i++)
                        verts[i] = bindpose.MultiplyPoint3x4(verts[i]);

                    if (norms != null && norms.Length == verts.Length)
                    {
                        for (int i = 0; i < norms.Length; i++)
                            norms[i] = normalMat.MultiplyVector(norms[i]).normalized;
                        rigidMesh.normals = norms;
                    }

                    if (tans != null && tans.Length == verts.Length)
                    {
                        for (int i = 0; i < tans.Length; i++)
                        {
                            var t3 = bindpose.MultiplyVector(new Vector3(tans[i].x, tans[i].y, tans[i].z)).normalized;
                            tans[i] = new Vector4(t3.x, t3.y, t3.z, tans[i].w);
                        }
                        rigidMesh.tangents = tans;
                    }

                    rigidMesh.vertices = verts;
                    rigidMesh.boneWeights = null;
                    rigidMesh.bindposes = null;
                    rigidMesh.RecalculateBounds();
                    // Preserve custom expanded bounds (e.g. vertex displacement shaders) by encapsulating original SMR bounds.
                    Transform boundsSpace = smr.rootBone != null ? smr.rootBone : smr.transform;
                    Bounds expanded = rigidMesh.bounds;
                    Vector3 bc = smr.localBounds.center;
                    Vector3 be = smr.localBounds.extents;
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                Vector3 worldCorner = boundsSpace.TransformPoint(bc + new Vector3(sx * be.x, sy * be.y, sz * be.z));
                                expanded.Encapsulate(targetBone.InverseTransformPoint(worldCorner));
                            }
                    rigidMesh.bounds = expanded;

                    string hostName = GameObjectUtility.GetUniqueNameForSibling(targetBone, smr.name + "_Rigid");
                    var host = new GameObject(hostName);
                    host.layer = smr.gameObject.layer;
                    host.tag = smr.gameObject.tag;
                    host.transform.SetParent(targetBone, false);
                    host.AddComponent<MeshFilter>().sharedMesh = rigidMesh;
                    var mr = host.AddComponent<MeshRenderer>();
                    CopyRendererSettings(smr, mr);
                    if (mr.probeAnchor == null && smr.rootBone != null)
                        mr.probeAnchor = smr.rootBone;

                    ObjectRegistry.RegisterReplacedObject(smr, mr);
                    UnityEngine.Object.DestroyImmediate(smr);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping rigid conversion on '{smr?.name}': {ex.Message}");
                }
            }
        }

        private static Transform FindLowestCommonAncestor(Transform a, Transform b)
        {
            var ancestors = new HashSet<Transform>();
            for (var cur = a; cur != null; cur = cur.parent)
                ancestors.Add(cur);
            for (var cur = b; cur != null; cur = cur.parent)
                if (ancestors.Contains(cur)) return cur;
            return null;
        }

        private static HashSet<Transform> CollectConstraintTargetTransforms(GameObject root)
        {
            var set = new HashSet<Transform>();
            foreach (var vc in root.GetComponentsInChildren<VRCConstraintBase>(true))
            {
                if (vc == null) continue;
                var eff = vc.GetEffectiveTargetTransform();
                if (eff != null) set.Add(eff);
                set.Add(vc.transform);
            }
            return set;
        }

        private static bool HasMovableJointOrConstraintOnPath(
            Transform leaf,
            Transform stopAncestor,
            HashSet<Transform> humanBones,
            HashSet<Transform> physBoneTransforms,
            HashSet<Transform> constraintTargets,
            GameObject root,
            HashSet<string> animatedPaths)
        {
            for (var cur = leaf; cur != null && cur != stopAncestor; cur = cur.parent)
            {
                if (humanBones.Contains(cur)) return true;
                if (physBoneTransforms.Contains(cur)) return true;
                if (constraintTargets.Contains(cur)) return true;
                if (cur.GetComponent<IConstraint>() != null) return true;
                string p = AnimationUtility.CalculateTransformPath(cur, root.transform);
                if (animatedPaths.Contains(p)) return true;
            }
            return false;
        }

        internal static void PruneUnreachableColliders(GameObject root, HashSet<string> animatedPaths)
        {
            var anim = root.GetComponent<Animator>();
            if (anim == null || !anim.isHuman) return;

            var humanBones = new HashSet<Transform>();
            foreach (HumanBodyBones b in Enum.GetValues(typeof(HumanBodyBones)))
            {
                if (b == HumanBodyBones.LastBone) continue;
                var bt = anim.GetBoneTransform(b);
                if (bt != null) humanBones.Add(bt);
            }
            var physBoneTransforms = CollectPhysBoneChainTransforms(root);
            var constraintTargets = CollectConstraintTargetTransforms(root);

            Vector3 rootScale = root.transform.lossyScale;
            float avatarScale = Mathf.Max(0.01f, Mathf.Max(Mathf.Abs(rootScale.x), Mathf.Max(Mathf.Abs(rootScale.y), Mathf.Abs(rootScale.z))));

            foreach (var pb in root.GetComponentsInChildren<VRCPhysBone>(true))
            {
                try
                {
                    if (pb == null || pb.colliders == null || pb.colliders.Count == 0) continue;
                    if (pb.allowGrabbing != VRCPhysBoneBase.AdvancedBool.False
                        || pb.allowPosing != VRCPhysBoneBase.AdvancedBool.False
                        || pb.isAnimated)
                        continue;

                    var pbRoot = pb.rootTransform != null ? pb.rootTransform : pb.transform;
                    if (pbRoot == null) continue;
                    string pbPath = AnimationUtility.CalculateTransformPath(pb.transform, root.transform);
                    if (IsPathOrHierarchyAnimated(pbPath, animatedPaths)) continue;

                    var ignored = pb.ignoreTransforms != null ? new HashSet<Transform>(pb.ignoreTransforms) : null;
                    Vector3 pbScale = pbRoot.lossyScale;
                    float pbMaxScale = Mathf.Max(Mathf.Abs(pbScale.x), Mathf.Max(Mathf.Abs(pbScale.y), Mathf.Abs(pbScale.z)));
                    float maxRadiusMult = 1f;
                    if (pb.radiusCurve != null && pb.radiusCurve.length > 0)
                    {
                        foreach (var key in pb.radiusCurve.keys)
                            if (key.value > maxRadiusMult) maxRadiusMult = key.value;
                    }
                    float stretch = 1.0f + Mathf.Max(0f, pb.maxStretch);
                    float maxReach = (ComputeChainLength(pbRoot, ignored) + pb.endpointPosition.magnitude * pbMaxScale) * stretch
                        + pb.radius * maxRadiusMult * pbMaxScale;
                    var pbSphere = new[] { pbRoot.position.x, pbRoot.position.y, pbRoot.position.z, maxReach };

                    var colSpheres = new float[pb.colliders.Count * 4];
                    var movableFlags = new byte[pb.colliders.Count];
                    for (int i = 0; i < pb.colliders.Count; i++)
                    {
                        var c = pb.colliders[i];
                        if (c == null) continue;
                        var t = c.rootTransform != null ? c.rootTransform : c.transform;
                        Vector3 worldCenter = t.TransformPoint(c.position);
                        Vector3 ls = t.lossyScale;
                        float maxScale = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));

                        colSpheres[i * 4 + 0] = worldCenter.x;
                        colSpheres[i * 4 + 1] = worldCenter.y;
                        colSpheres[i * 4 + 2] = worldCenter.z;
                        colSpheres[i * 4 + 3] = (c.radius + c.height * 0.5f) * maxScale;

                        var lca = FindLowestCommonAncestor(pbRoot, t);
                        bool relativeMotionPossible = lca == null
                            || HasMovableJointOrConstraintOnPath(pbRoot, lca, humanBones, physBoneTransforms, constraintTargets, root, animatedPaths)
                            || HasMovableJointOrConstraintOnPath(t, lca, humanBones, physBoneTransforms, constraintTargets, root, animatedPaths);

                        bool mustKeep =
                            c.shapeType == VRCPhysBoneColliderBase.ShapeType.Plane
                            || c.insideBounds
                            || relativeMotionPossible;
                        movableFlags[i] = (byte)(mustKeep ? 1 : 0);
                    }

                    var keepMask = new byte[pb.colliders.Count];
                    if (!NativeBridge.PruneUnreachableColliders(
                            pbSphere, colSpheres, movableFlags, pb.colliders.Count, 0.25f * avatarScale, keepMask))
                        continue;

                    var kept = new List<VRCPhysBoneColliderBase>(pb.colliders.Count);
                    for (int i = 0; i < pb.colliders.Count; i++)
                    {
                        if (keepMask[i] != 0 && pb.colliders[i] != null)
                            kept.Add(pb.colliders[i]);
                    }
                    pb.colliders = kept;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping collider pruning on '{pb?.name}': {ex.Message}");
                }
            }
        }

        private static float ComputeChainLength(Transform t, HashSet<Transform> ignored)
        {
            float maxLen = 0f;
            for (int i = 0; i < t.childCount; i++)
            {
                var child = t.GetChild(i);
                if (ignored != null && ignored.Contains(child)) continue;
                float len = Vector3.Distance(t.position, child.position) + ComputeChainLength(child, ignored);
                if (len > maxLen) maxLen = len;
            }
            return maxLen;
        }

        private static bool AllSubmeshesAreTriangles(Mesh mesh)
        {
            for (int s = 0; s < mesh.subMeshCount; s++)
                if (mesh.GetTopology(s) != MeshTopology.Triangles) return false;
            return mesh.subMeshCount > 0;
        }

        private static bool CanSafelySplit(SkinnedMeshRenderer smr, Mesh mesh)
        {
            if (mesh == null || mesh.blendShapeCount == 0 || !AllSubmeshesAreTriangles(mesh))
                return false;
            if (smr.sharedMaterials == null || smr.sharedMaterials.Length != mesh.subMeshCount)
                return false;
            if (smr.bones == null || smr.bones.Length == 0 || mesh.bindposes == null || mesh.bindposes.Length != smr.bones.Length)
                return false;
            var weights = mesh.boneWeights;
            if (weights == null || weights.Length != mesh.vertexCount)
                return false;

            int boneLen = smr.bones.Length;
            for (int i = 0; i < weights.Length; i++)
            {
                var bw = weights[i];
                if ((bw.weight0 > 0f && (bw.boneIndex0 < 0 || bw.boneIndex0 >= boneLen))
                    || (bw.weight1 > 0f && (bw.boneIndex1 < 0 || bw.boneIndex1 >= boneLen))
                    || (bw.weight2 > 0f && (bw.boneIndex2 < 0 || bw.boneIndex2 >= boneLen))
                    || (bw.weight3 > 0f && (bw.boneIndex3 < 0 || bw.boneIndex3 >= boneLen)))
                    return false;
            }
            return true;
        }

        private static byte[] ClassifyBlendShapeVerticesStreaming(Mesh mesh)
        {
            int vCount = mesh.vertexCount;
            if (vCount <= 0) return null;

            var combinedMask = new byte[vCount];
            var frameMask = new byte[vCount];
            var dPos = new Vector3[vCount];
            var dNrm = new Vector3[vCount];
            var dTan = new Vector3[vCount];
            var posFlat = new float[vCount * 3];
            var nrmFlat = new float[vCount * 3];
            var tanFlat = new float[vCount * 3];

            for (int k = 0; k < mesh.blendShapeCount; k++)
            {
                int frames = mesh.GetBlendShapeFrameCount(k);
                for (int f = 0; f < frames; f++)
                {
                    mesh.GetBlendShapeFrameVertices(k, f, dPos, dNrm, dTan);
                    for (int v = 0; v < vCount; v++)
                    {
                        int b = v * 3;
                        posFlat[b] = dPos[v].x; posFlat[b + 1] = dPos[v].y; posFlat[b + 2] = dPos[v].z;
                        nrmFlat[b] = dNrm[v].x; nrmFlat[b + 1] = dNrm[v].y; nrmFlat[b + 2] = dNrm[v].z;
                        tanFlat[b] = dTan[v].x; tanFlat[b + 1] = dTan[v].y; tanFlat[b + 2] = dTan[v].z;
                    }

                    if (!NativeBridge.ClassifySparseBlendShapes(posFlat, nrmFlat, vCount, 1, 1e-6f, frameMask))
                        return null;
                    for (int v = 0; v < vCount; v++)
                        if (frameMask[v] != 0) combinedMask[v] = 1;

                    if (!NativeBridge.ClassifySparseBlendShapes(tanFlat, null, vCount, 1, 1e-6f, frameMask))
                        return null;
                    for (int v = 0; v < vCount; v++)
                        if (frameMask[v] != 0) combinedMask[v] = 1;
                }
            }
            return combinedMask;
        }

        private static (Mesh mesh, Material[] materials, Transform[] bones) BuildCompactedMesh(
            Mesh src, Material[] srcMaterials, Transform[] srcBones, List<int>[] submeshTris, bool keepBlendShapes)
        {
            var oldToNew = new Dictionary<int, int>();
            var newToOld = new List<int>();
            var nonEmptyTris = new List<int[]>();
            var keptMaterials = new List<Material>();

            for (int s = 0; s < submeshTris.Length; s++)
            {
                var tris = submeshTris[s];
                if (tris.Count == 0) continue;
                var r = new int[tris.Count];
                for (int i = 0; i < tris.Count; i++)
                {
                    int oldV = tris[i];
                    if (!oldToNew.TryGetValue(oldV, out int newV))
                    {
                        newV = newToOld.Count;
                        oldToNew[oldV] = newV;
                        newToOld.Add(oldV);
                    }
                    r[i] = newV;
                }
                nonEmptyTris.Add(r);
                keptMaterials.Add(srcMaterials[s]);
            }

            int n = newToOld.Count;
            var dst = new Mesh { name = src.name + (keepBlendShapes ? "_Dyn" : "_Static") };
            dst.indexFormat = n > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;

            var sVerts = src.vertices;
            var dVerts = new Vector3[n];
            for (int i = 0; i < n; i++) dVerts[i] = sVerts[newToOld[i]];
            dst.vertices = dVerts;

            var sNorms = src.normals;
            if (sNorms != null && sNorms.Length == sVerts.Length)
            {
                var dNorms = new Vector3[n];
                for (int i = 0; i < n; i++) dNorms[i] = sNorms[newToOld[i]];
                dst.normals = dNorms;
            }

            var sTans = src.tangents;
            if (sTans != null && sTans.Length == sVerts.Length)
            {
                var dTans = new Vector4[n];
                for (int i = 0; i < n; i++) dTans[i] = sTans[newToOld[i]];
                dst.tangents = dTans;
            }

            if (src.HasVertexAttribute(VertexAttribute.Color))
            {
                var fmt = src.GetVertexAttributeFormat(VertexAttribute.Color);
                if (fmt == VertexAttributeFormat.UNorm8)
                {
                    var sColors = src.colors32;
                    if (sColors != null && sColors.Length == sVerts.Length)
                    {
                        var dColors = new Color32[n];
                        for (int i = 0; i < n; i++) dColors[i] = sColors[newToOld[i]];
                        dst.colors32 = dColors;
                    }
                }
                else
                {
                    var sColors = src.colors;
                    if (sColors != null && sColors.Length == sVerts.Length)
                    {
                        var dColors = new Color[n];
                        for (int i = 0; i < n; i++) dColors[i] = sColors[newToOld[i]];
                        dst.colors = dColors;
                    }
                }
            }

            for (int ch = 0; ch < 8; ch++)
            {
                var attr = VertexAttribute.TexCoord0 + ch;
                if (!src.HasVertexAttribute(attr)) continue;
                int dim = src.GetVertexAttributeDimension(attr);
                if (dim == 2)
                {
                    var sUv = new List<Vector2>();
                    src.GetUVs(ch, sUv);
                    if (sUv.Count == sVerts.Length)
                    {
                        var dUv = new List<Vector2>(n);
                        for (int i = 0; i < n; i++) dUv.Add(sUv[newToOld[i]]);
                        dst.SetUVs(ch, dUv);
                    }
                }
                else if (dim == 3)
                {
                    var sUv = new List<Vector3>();
                    src.GetUVs(ch, sUv);
                    if (sUv.Count == sVerts.Length)
                    {
                        var dUv = new List<Vector3>(n);
                        for (int i = 0; i < n; i++) dUv.Add(sUv[newToOld[i]]);
                        dst.SetUVs(ch, dUv);
                    }
                }
                else if (dim == 4)
                {
                    var sUv = new List<Vector4>();
                    src.GetUVs(ch, sUv);
                    if (sUv.Count == sVerts.Length)
                    {
                        var dUv = new List<Vector4>(n);
                        for (int i = 0; i < n; i++) dUv.Add(sUv[newToOld[i]]);
                        dst.SetUVs(ch, dUv);
                    }
                }
            }

            var sWeights = src.boneWeights;
            var sBindposes = src.bindposes;
            var oldToNewBone = new Dictionary<int, int>();
            var newBones = new List<Transform>();
            var newBindposes = new List<Matrix4x4>();

            int MapBone(int oldB, float w)
            {
                if (!(w > 0f)) return 0;
                if (!oldToNewBone.TryGetValue(oldB, out int nb))
                {
                    nb = newBones.Count;
                    oldToNewBone[oldB] = nb;
                    newBones.Add(srcBones[oldB]);
                    newBindposes.Add(sBindposes[oldB]);
                }
                return nb;
            }

            var dWeights = new BoneWeight[n];
            for (int i = 0; i < n; i++)
            {
                var bw = sWeights[newToOld[i]];
                dWeights[i] = new BoneWeight
                {
                    boneIndex0 = MapBone(bw.boneIndex0, bw.weight0),
                    weight0 = bw.weight0,
                    boneIndex1 = MapBone(bw.boneIndex1, bw.weight1),
                    weight1 = bw.weight1,
                    boneIndex2 = MapBone(bw.boneIndex2, bw.weight2),
                    weight2 = bw.weight2,
                    boneIndex3 = MapBone(bw.boneIndex3, bw.weight3),
                    weight3 = bw.weight3,
                };
            }

            Transform[] keptBones;
            if (newBones.Count > 0)
            {
                dst.boneWeights = dWeights;
                dst.bindposes = newBindposes.ToArray();
                keptBones = newBones.ToArray();
            }
            else
            {
                dst.boneWeights = dWeights;
                dst.bindposes = new[] { sBindposes[0] };
                keptBones = new[] { srcBones[0] };
            }

            dst.subMeshCount = nonEmptyTris.Count;
            for (int s = 0; s < nonEmptyTris.Count; s++)
                dst.SetTriangles(nonEmptyTris[s], s);

            if (keepBlendShapes && src.blendShapeCount > 0)
            {
                var sPos = new Vector3[sVerts.Length];
                var sNrm = new Vector3[sVerts.Length];
                var sTan = new Vector3[sVerts.Length];
                var dPos = new Vector3[n];
                var dNrm = new Vector3[n];
                var dTan = new Vector3[n];

                for (int k = 0; k < src.blendShapeCount; k++)
                {
                    string name = src.GetBlendShapeName(k);
                    int frames = src.GetBlendShapeFrameCount(k);
                    for (int f = 0; f < frames; f++)
                    {
                        float weight = src.GetBlendShapeFrameWeight(k, f);
                        src.GetBlendShapeFrameVertices(k, f, sPos, sNrm, sTan);
                        bool hasNrm = false, hasTan = false;
                        for (int i = 0; i < n; i++)
                        {
                            int o = newToOld[i];
                            dPos[i] = sPos[o];
                            dNrm[i] = sNrm[o];
                            dTan[i] = sTan[o];
                            if (dNrm[i].sqrMagnitude > 0f) hasNrm = true;
                            if (dTan[i].sqrMagnitude > 0f) hasTan = true;
                        }
                        dst.AddBlendShapeFrame(name, weight, dPos, hasNrm ? dNrm : null, hasTan ? dTan : null);
                    }
                }
            }

            dst.RecalculateBounds();
            return (dst, keptMaterials.ToArray(), keptBones);
        }

        internal static void SplitSparseBlendShapes(GameObject root, HashSet<string> visMatAnimatedPaths)
        {
            var physBoneTransforms = CollectPhysBoneChainTransforms(root);
            var referencedSmrs = CollectReferencedSmrs(root);
            CountAvatarRankMetrics(root, out int curSmrCount, out int curMatSlots);

            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                try
                {
                    if (smr == null || smr.transform == root.transform || smr.transform.parent == null) continue;
                    if (!HasOnlyTransformAndSmr(smr.gameObject) || referencedSmrs.Contains(smr)) continue;
                    if (physBoneTransforms.Contains(smr.transform.parent)) continue;

                    var mesh = smr.sharedMesh;
                    if (!CanSafelySplit(smr, mesh) || !AllMaterialsOpaqueAndValid(smr.sharedMaterials)) continue;

                    string relPath = AnimationUtility.CalculateTransformPath(smr.transform, root.transform);
                    if (IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;

                    var activeMask = ClassifyBlendShapeVerticesStreaming(mesh);
                    if (activeMask == null) continue;

                    int vCount = mesh.vertexCount;
                    int activeCount = 0;
                    for (int i = 0; i < vCount; i++)
                        if (activeMask[i] != 0) activeCount++;

                    int staticCount = vCount - activeCount;
                    if (activeCount >= vCount) continue;

                    if (activeCount == 0)
                    {
                        Bounds savedBounds = smr.localBounds;
                        var stripped = UnityEngine.Object.Instantiate(mesh);
                        stripped.ClearBlendShapes();
                        smr.sharedMesh = stripped;
                        smr.localBounds = savedBounds;
                        continue;
                    }

                    // Require meaningful static yield (avoid splitting for tiny static scraps).
                    if (staticCount < 256 || staticCount < vCount / 20) continue;

                    var dynTris = new List<int>[mesh.subMeshCount];
                    var statTris = new List<int>[mesh.subMeshCount];
                    int statTriTotal = 0, dynTriTotal = 0;
                    int dynNonEmptySubs = 0, statNonEmptySubs = 0;
                    for (int s = 0; s < mesh.subMeshCount; s++)
                    {
                        var tris = mesh.GetTriangles(s);
                        dynTris[s] = new List<int>(tris.Length);
                        statTris[s] = new List<int>(tris.Length);
                        for (int i = 0; i < tris.Length; i += 3)
                        {
                            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                            if (activeMask[a] != 0 || activeMask[b] != 0 || activeMask[c] != 0)
                            {
                                dynTris[s].Add(a); dynTris[s].Add(b); dynTris[s].Add(c);
                                dynTriTotal++;
                            }
                            else
                            {
                                statTris[s].Add(a); statTris[s].Add(b); statTris[s].Add(c);
                                statTriTotal++;
                            }
                        }
                        if (dynTris[s].Count > 0) dynNonEmptySubs++;
                        if (statTris[s].Count > 0) statNonEmptySubs++;
                    }
                    if (statTriTotal == 0 || dynTriTotal == 0) continue;

                    // Strict VRChat Performance Rank protection: never degrade SMR or Material Slot rank!
                    int addedSlots = (dynNonEmptySubs + statNonEmptySubs) - mesh.subMeshCount;
                    if (WouldDegradeVrcRank(curSmrCount, curSmrCount + 1, curMatSlots, curMatSlots + addedSlots))
                        continue;

                    Bounds origLocalBounds = smr.localBounds;
                    var savedWeights = new float[mesh.blendShapeCount];
                    for (int k = 0; k < mesh.blendShapeCount; k++)
                        savedWeights[k] = smr.GetBlendShapeWeight(k);

                    var (dynMesh, dynMats, dynBones) = BuildCompactedMesh(mesh, smr.sharedMaterials, smr.bones, dynTris, keepBlendShapes: true);
                    var (statMesh, statMats, statBones) = BuildCompactedMesh(mesh, smr.sharedMaterials, smr.bones, statTris, keepBlendShapes: false);

                    string statName = GameObjectUtility.GetUniqueNameForSibling(smr.transform.parent, smr.name + "_Static");
                    var statGo = new GameObject(statName);
                    statGo.layer = smr.gameObject.layer;
                    statGo.tag = smr.gameObject.tag;
                    statGo.transform.SetParent(smr.transform.parent, false);
                    statGo.transform.SetSiblingIndex(smr.transform.GetSiblingIndex() + 1);
                    statGo.transform.localPosition = smr.transform.localPosition;
                    statGo.transform.localRotation = smr.transform.localRotation;
                    statGo.transform.localScale = smr.transform.localScale;
                    statGo.SetActive(smr.gameObject.activeSelf);

                    var statSmr = statGo.AddComponent<SkinnedMeshRenderer>();
                    statSmr.sharedMesh = statMesh;
                    statSmr.bones = statBones;
                    statSmr.rootBone = smr.rootBone;
                    statSmr.quality = smr.quality;
                    statSmr.updateWhenOffscreen = smr.updateWhenOffscreen;
                    statSmr.skinnedMotionVectors = smr.skinnedMotionVectors;
                    CopyRendererSettings(smr, statSmr);
                    statSmr.sharedMaterials = statMats;
                    statSmr.localBounds = origLocalBounds;

                    smr.sharedMesh = dynMesh;
                    smr.bones = dynBones;
                    smr.sharedMaterials = dynMats;
                    smr.localBounds = origLocalBounds;
                    for (int k = 0; k < savedWeights.Length; k++)
                        smr.SetBlendShapeWeight(k, savedWeights[k]);

                    curSmrCount++;
                    curMatSlots += addedSlots;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping BlendShape split on '{smr?.name}': {ex.Message}");
                }
            }
        }

        private static Mesh GetRendererMesh(Renderer r)
        {
            if (r is SkinnedMeshRenderer smr) return smr.sharedMesh;
            if (r is MeshRenderer)
            {
                var mf = r.GetComponent<MeshFilter>();
                return mf != null ? mf.sharedMesh : null;
            }
            return null;
        }

        private static bool CanMergeAdjacentMaterials(Material a, Material b)
        {
            return a != null && a == b && a.renderQueue < 2500;
        }

        private static int ComputeMaxBonesPerVertex(Mesh mesh)
        {
            var weights = mesh.boneWeights;
            if (weights == null || weights.Length == 0) return 4;
            int maxBones = 1;
            for (int i = 0; i < weights.Length; i++)
            {
                var bw = weights[i];
                if (!(bw.weight2 <= 0f) || !(bw.weight3 <= 0f)) return 4;
                if (!(bw.weight1 <= 0f)) maxBones = 2;
            }
            return maxBones;
        }

        internal static void OptimizeMeshesForGpu(GameObject root, HashSet<string> visMatAnimatedPaths)
        {
            var unchangedCache = new Dictionary<Mesh, Mesh>();

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                try
                {
                    if (r == null || r.GetComponent<Cloth>() != null) continue;
                    var smr = r as SkinnedMeshRenderer;
                    var mf = r is MeshRenderer ? r.GetComponent<MeshFilter>() : null;
                    var mesh = smr != null ? smr.sharedMesh : (mf != null ? mf.sharedMesh : null);
                    if (mesh == null || !AllSubmeshesAreTriangles(mesh)) continue;

                    string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                    bool matAnimated = IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths);
                    var mats = r.sharedMaterials;
                    bool canMergeMats = !matAnimated && mats != null && mats.Length == mesh.subMeshCount;
                    // Never reorder triangles on transparent/null/material-animated renderers (preserves alpha draw order).
                    bool canReorderTriangles = !matAnimated && AllMaterialsOpaqueAndValid(mats);

                    var mergedTris = new List<List<int>>();
                    var mergedMats = new List<Material>();
                    bool changed = false;

                    for (int s = 0; s < mesh.subMeshCount; s++)
                    {
                        var tris = mesh.GetTriangles(s);
                        var clean = new List<int>(tris.Length);
                        for (int i = 0; i < tris.Length; i += 3)
                        {
                            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                            if (a == b || b == c || c == a)
                            {
                                changed = true;
                                continue;
                            }
                            clean.Add(a); clean.Add(b); clean.Add(c);
                        }

                        if (canMergeMats && mergedMats.Count > 0 && CanMergeAdjacentMaterials(mergedMats[mergedMats.Count - 1], mats[s]))
                        {
                            mergedTris[mergedTris.Count - 1].AddRange(clean);
                            changed = true;
                        }
                        else if (clean.Count > 0 || !canMergeMats)
                        {
                            mergedTris.Add(clean);
                            if (mats != null && s < mats.Length) mergedMats.Add(mats[s]);
                        }
                        else
                        {
                            changed = true;
                        }
                    }

                    Mesh optMesh = mesh;
                    if (changed || canReorderTriangles)
                    {
                        if (!changed && unchangedCache.TryGetValue(mesh, out var cached))
                        {
                            optMesh = cached;
                        }
                        else
                        {
                            optMesh = UnityEngine.Object.Instantiate(mesh);
                            if (changed && mergedTris.Count > 0)
                            {
                                optMesh.subMeshCount = mergedTris.Count;
                                for (int s = 0; s < mergedTris.Count; s++)
                                    optMesh.SetTriangles(mergedTris[s], s);
                                if (canMergeMats) r.sharedMaterials = mergedMats.ToArray();
                            }
                            if (canReorderTriangles)
                                MeshUtility.Optimize(optMesh);
                            if (!changed) unchangedCache[mesh] = optMesh;
                        }
                    }

                    if (smr != null)
                    {
                        if (optMesh != mesh)
                        {
                            Bounds origBounds = smr.localBounds;
                            var savedWeights = new float[mesh.blendShapeCount];
                            for (int k = 0; k < savedWeights.Length; k++)
                                savedWeights[k] = smr.GetBlendShapeWeight(k);

                            smr.sharedMesh = optMesh;
                            smr.localBounds = origBounds;
                            for (int k = 0; k < savedWeights.Length; k++)
                                smr.SetBlendShapeWeight(k, savedWeights[k]);
                        }

                        if (smr.quality == SkinQuality.Auto)
                        {
                            int maxB = ComputeMaxBonesPerVertex(optMesh);
                            if (maxB == 1) smr.quality = SkinQuality.Bone1;
                            else if (maxB == 2) smr.quality = SkinQuality.Bone2;
                        }
                    }
                    else if (mf != null && optMesh != mesh)
                    {
                        mf.sharedMesh = optMesh;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping GPU mesh optimization on '{r?.name}': {ex.Message}");
                }
            }
        }

        internal static void OptimizeConstantAnimationCurves(GameObject root)
        {
            var seenControllers = new HashSet<RuntimeAnimatorController>();
            var seenClips = new HashSet<AnimationClip>();

            void ProcessClip(AnimationClip clip)
            {
                // Never mutate original project .anim assets on disk.
                if (clip == null || AssetDatabase.Contains(clip) || !seenClips.Add(clip)) return;
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    if (curve == null || curve.length <= 2) continue;

                    var keys = curve.keys;
                    float firstVal = keys[0].value;
                    bool allConstant = keys[0].outTangent == 0f;
                    for (int i = 1; i < keys.Length && allConstant; i++)
                    {
                        bool outFlat = (i == keys.Length - 1) || keys[i].outTangent == 0f;
                        if (keys[i].value != firstVal || keys[i].inTangent != 0f || !outFlat)
                            allConstant = false;
                    }
                    if (!allConstant) continue;

                    var collapsed = new AnimationCurve(
                        new Keyframe(keys[0].time, firstVal, 0f, 0f),
                        new Keyframe(keys[keys.Length - 1].time, firstVal, 0f, 0f)
                    );
                    AnimationUtility.SetEditorCurve(clip, binding, collapsed);
                }
            }

            void ProcessController(RuntimeAnimatorController rac)
            {
                if (rac == null || !seenControllers.Add(rac)) return;
                if (rac is AnimatorOverrideController aoc)
                {
                    var overrides = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    aoc.GetOverrides(overrides);
                    foreach (var kv in overrides)
                    {
                        ProcessClip(kv.Key);
                        ProcessClip(kv.Value);
                    }
                    ProcessController(aoc.runtimeAnimatorController);
                    return;
                }
                foreach (var clip in rac.animationClips)
                    ProcessClip(clip);
            }

            var desc = root.GetComponent<VRCAvatarDescriptor>();
            if (desc != null)
            {
                if (desc.baseAnimationLayers != null)
                    foreach (var l in desc.baseAnimationLayers) ProcessController(l.animatorController);
                if (desc.specialAnimationLayers != null)
                    foreach (var l in desc.specialAnimationLayers) ProcessController(l.animatorController);
            }
            foreach (var anim in root.GetComponentsInChildren<Animator>(true))
                ProcessController(anim.runtimeAnimatorController);
        }
    }
}
