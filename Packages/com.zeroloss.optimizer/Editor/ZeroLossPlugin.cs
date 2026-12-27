using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Profiling;
using UnityEngine.Experimental.Rendering;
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
        public int boneCompactCandidates;
        public int savedBoneMatrices;
        public int blendShapeSplitCandidates;
        public int staticVertsOutOfBlendShapes;
        public int duplicateVertexTriangles;
        public int mergeableAdjacentSubmeshes;
        public int skinQualityTightenCandidates;
        public int unusedMaterialTexSlots;
        public int uniformTextureCandidates;
        public int duplicateTextureCandidates;
        public int duplicateMaterialCandidates;
        public int uvCropTextureCandidates;
        public int deadConstraintCandidates;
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

                    bool doStripTex = false, doTex = false, doCompress = false, doCrop = false;
                    bool doBoneCompact = false, doSplit = false, doRigid = false, doMeshOpt = false, doReleaseRw = false;
                    bool doPrune = false, doDeadCon = false, doAnimOpt = false;
                    foreach (var c in comps)
                    {
                        doStripTex |= c.stripUnusedMaterialTextures;
                        doTex |= c.optimizeTexturesLossless;
                        doCompress |= c.compressUncompressedTextures;
                        doCrop |= c.cropUnusedTextureUvRegions;
                        doBoneCompact |= c.compactUnusedBones;
                        doSplit |= c.splitSparseBlendShapes;
                        doRigid |= c.convertRigidSkinnedMeshes;
                        doMeshOpt |= c.optimizeMeshTopologyAndCache;
                        doReleaseRw |= c.releaseCpuReadWriteCopies;
                        doPrune |= c.pruneUnreachableColliders;
                        doDeadCon |= c.pruneDeadConstraints;
                        doAnimOpt |= c.optimizeConstantAnimationCurves;
                    }

                    try
                    {
                        var allAnimatedPaths = CollectAnimatedPaths(ctx.AvatarRootObject, visibilityAndMaterialsOnly: false);
                        var visMatAnimatedPaths = CollectAnimatedPaths(ctx.AvatarRootObject, visibilityAndMaterialsOnly: true);
                        var matSwapAnimatedPaths = CollectMaterialSwapAnimatedPaths(ctx.AvatarRootObject);
                        var animatedMatPropsByPath = CollectAnimatedMaterialPropertiesByPath(ctx.AvatarRootObject);

                        if (doStripTex)
                            SafeRun("StripUnusedMaterialTextures", () => StripUnusedMaterialTextures(ctx.AvatarRootObject, matSwapAnimatedPaths, animatedMatPropsByPath));

                        if (doTex)
                        {
                            SafeRun("OptimizeTexturesLossless", () => OptimizeTexturesLossless(ctx.AvatarRootObject, matSwapAnimatedPaths));
                            SafeRun("DownscaleLosslessHalfResTextures", () => DownscaleLosslessHalfResTextures(ctx.AvatarRootObject, matSwapAnimatedPaths));
                        }

                        if (doCompress)
                            SafeRun("CompressUncompressedTextures", () => CompressUncompressedTextures(ctx.AvatarRootObject, matSwapAnimatedPaths));

                        if (doTex)
                            SafeRun("DeduplicateIdenticalMaterials", () => DeduplicateIdenticalMaterials(ctx.AvatarRootObject, visMatAnimatedPaths));

                        if (doCrop)
                        {
                            SafeRun("RepackUnusedUvIslandsLossless", () => RepackUnusedUvIslandsLossless(ctx.AvatarRootObject, matSwapAnimatedPaths, animatedMatPropsByPath));
                            SafeRun("CropUnusedTextureUvRegions", () => CropUnusedTextureUvRegions(ctx.AvatarRootObject, matSwapAnimatedPaths, animatedMatPropsByPath));
                            SafeRun("CropSparseBorderClampTextures", () => CropSparseBorderClampTextures(ctx.AvatarRootObject, matSwapAnimatedPaths, animatedMatPropsByPath));
                        }

                        if (doTex)
                        {
                            SafeRun("PruneRedundantTopMips", () => PruneRedundantTopMips(ctx.AvatarRootObject, matSwapAnimatedPaths, animatedMatPropsByPath));
                            SafeRun("TranscodeOpaqueBc3ToBc1", () => TranscodeOpaqueBc3ToBc1(ctx.AvatarRootObject, matSwapAnimatedPaths));
                        }

                        if (doRigid)
                            SafeRun("ConvertRigidSkinnedMeshes", () => ConvertRigidSkinnedMeshes(ctx.AvatarRootObject, allAnimatedPaths));

                        if (doPrune)
                            SafeRun("PruneUnreachableColliders", () => PruneUnreachableColliders(ctx.AvatarRootObject, allAnimatedPaths));

                        if (doDeadCon)
                            SafeRun("PruneDeadConstraints", () => PruneDeadConstraints(ctx.AvatarRootObject, allAnimatedPaths));

                        if (doSplit)
                            SafeRun("SplitSparseBlendShapes", () => SplitSparseBlendShapes(ctx.AvatarRootObject, visMatAnimatedPaths));

                        if (doBoneCompact)
                            SafeRun("CompactUnusedBones", () => CompactUnusedBones(ctx.AvatarRootObject));

                        if (doMeshOpt)
                            SafeRun("OptimizeMeshesForGpu", () => OptimizeMeshesForGpu(ctx.AvatarRootObject, visMatAnimatedPaths));

                        if (doAnimOpt)
                            SafeRun("OptimizeConstantAnimationCurves", () => OptimizeConstantAnimationCurves(ctx.AvatarRootObject));

                        if (doReleaseRw)
                            SafeRun("ReleaseCpuReadWriteCopies", () => ReleaseCpuReadWriteCopies(ctx.AvatarRootObject));
                    }
                    finally
                    {
                        ReleasePendingCpuCopies();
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

        private static bool AllMaterialsOpaqueBackfaceCulled(Material[] mats)
        {
            if (!AllMaterialsOpaqueAndValid(mats)) return false;
            for (int i = 0; i < mats.Length; i++)
            {
                // Double-sided/front-culled shells rely on triangle order for ZTest LEqual ties.
                if (mats[i].HasProperty("_Cull") && Mathf.RoundToInt(mats[i].GetFloat("_Cull")) != 2)
                    return false;
            }
            return true;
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

                if (smr.GetComponent<Cloth>() == null && TryCountCompactableBones(smr, mesh, out int savedB))
                {
                    stats.boneCompactCandidates++;
                    stats.savedBoneMatrices += savedB;
                }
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

            var matSwapAnim = CollectMaterialSwapAnimatedPaths(root);
            CountTextureCandidatesReadOnly(root, matSwapAnim, out stats.uniformTextureCandidates, out stats.duplicateTextureCandidates);
            stats.duplicateMaterialCandidates = CountDuplicateMaterialsReadOnly(root, visAnim);
            var animMatPropsByPath = CollectAnimatedMaterialPropertiesByPath(root);
            stats.unusedMaterialTexSlots = CountUnusedMaterialTexSlotsReadOnly(root, matSwapAnim, animMatPropsByPath);
            stats.deadConstraintCandidates = CountDeadConstraintsReadOnly(root, allAnim);
            return stats;
        }

        private static string ComputeMaterialSignature(Material mat)
        {
            if (mat == null || mat.shader == null || mat.shader.name == "Hidden/InternalErrorShader") return null;
            var sb = new System.Text.StringBuilder(256);
            sb.Append(mat.shader.GetInstanceID()).Append('|')
              .Append(mat.renderQueue).Append('|')
              .Append(mat.enableInstancing ? '1' : '0')
              .Append(mat.doubleSidedGI ? '1' : '0').Append('|')
              .Append((int)mat.globalIlluminationFlags).Append('|')
              .Append(mat.GetTag("RenderType", false)).Append('|')
              .Append(mat.GetTag("Queue", false)).Append('|');

            int passCount = mat.passCount;
            for (int p = 0; p < passCount; p++)
            {
                string passName = mat.GetPassName(p);
                sb.Append(passName).Append(':').Append(mat.GetShaderPassEnabled(passName) ? '1' : '0').Append(',');
            }
            // Also check standard Unity LightMode pass names & serialized disabled passes/custom override tags.
            foreach (var lm in new[] { "ShadowCaster", "ForwardBase", "ForwardAdd", "Deferred", "Meta", "MotionVectors", "Always" })
                sb.Append(lm).Append(':').Append(mat.GetShaderPassEnabled(lm) ? '1' : '0').Append(',');
            try
            {
                using (var so = new SerializedObject(mat))
                {
                    var disabled = so.FindProperty("m_DisabledShaderPasses");
                    if (disabled != null && disabled.isArray)
                    {
                        sb.Append("DP[");
                        for (int i = 0; i < disabled.arraySize; i++)
                            sb.Append(disabled.GetArrayElementAtIndex(i).stringValue).Append(',');
                        sb.Append("]|");
                    }
                    var tags = so.FindProperty("stringTagMap");
                    if (tags != null && tags.isArray)
                    {
                        sb.Append("TG[");
                        for (int i = 0; i < tags.arraySize; i++)
                        {
                            var el = tags.GetArrayElementAtIndex(i);
                            sb.Append(el.FindPropertyRelative("first")?.stringValue)
                              .Append('=')
                              .Append(el.FindPropertyRelative("second")?.stringValue)
                              .Append(',');
                        }
                        sb.Append("]|");
                    }
                }
            }
            catch { }
            sb.Append('|');

            var kw = mat.shaderKeywords;
            if (kw != null && kw.Length > 0)
            {
                var sorted = (string[])kw.Clone();
                Array.Sort(sorted, StringComparer.Ordinal);
                for (int i = 0; i < sorted.Length; i++) sb.Append(sorted[i]).Append(',');
            }
            sb.Append('|');

            int propCount = ShaderUtil.GetPropertyCount(mat.shader);
            for (int i = 0; i < propCount; i++)
            {
                string name = ShaderUtil.GetPropertyName(mat.shader, i);
                var type = ShaderUtil.GetPropertyType(mat.shader, i);
                sb.Append(name).Append('=');
                switch (type)
                {
                    case ShaderUtil.ShaderPropertyType.Color:
                        var c = mat.GetColor(name);
                        sb.Append(BitConverter.SingleToInt32Bits(c.r)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(c.g)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(c.b)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(c.a));
                        break;
                    case ShaderUtil.ShaderPropertyType.Vector:
                        var v = mat.GetVector(name);
                        sb.Append(BitConverter.SingleToInt32Bits(v.x)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(v.y)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(v.z)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(v.w));
                        break;
                    case ShaderUtil.ShaderPropertyType.Float:
                    case ShaderUtil.ShaderPropertyType.Range:
                        sb.Append(BitConverter.SingleToInt32Bits(mat.GetFloat(name)));
                        break;
                    case ShaderUtil.ShaderPropertyType.Int:
                        sb.Append(mat.GetInteger(name));
                        break;
                    case ShaderUtil.ShaderPropertyType.TexEnv:
                        var tex = mat.GetTexture(name);
                        var st = mat.GetTextureScale(name);
                        var of = mat.GetTextureOffset(name);
                        sb.Append(tex != null ? tex.GetInstanceID() : 0).Append(':')
                          .Append(BitConverter.SingleToInt32Bits(st.x)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(st.y)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(of.x)).Append(',')
                          .Append(BitConverter.SingleToInt32Bits(of.y));
                        break;
                }
                sb.Append(';');
            }
            return sb.ToString();
        }

        private static int CountDuplicateMaterialsReadOnly(GameObject root, HashSet<string> visMatAnimatedPaths)
        {
            var seenMats = new HashSet<Material>();
            var sigs = new HashSet<string>();
            int dups = 0;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                if (IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                foreach (var mat in mats)
                {
                    if (mat == null || !seenMats.Add(mat)) continue;
                    string sig = ComputeMaterialSignature(mat);
                    if (sig != null && !sigs.Add(sig)) dups++;
                }
            }
            return dups;
        }

        /// <summary>
        /// Deduplicate distinct Material instances whose shader, renderQueue, keywords, flags,
        /// and every single shader property (bit-exact IEEE-754) + texture bindings are 100% identical.
        /// Skips material-animated renderers. Reduces SetPass calls and unlocks more adjacent submesh merges.
        /// </summary>
        internal static void DeduplicateIdenticalMaterials(GameObject root, HashSet<string> visMatAnimatedPaths)
        {
            // Never deduplicate materials shared with animated renderers (avoids desyncing shared-material animations).
            var blockedMats = new HashSet<Material>();
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.sharedMaterials == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                if (!IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;
                foreach (var m in r.sharedMaterials)
                    if (m != null) blockedMats.Add(m);
            }

            var sigToCanonical = new Dictionary<string, Material>();
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                try
                {
                    if (r == null) continue;
                    string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                    if (IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;
                    var mats = r.sharedMaterials;
                    if (mats == null || mats.Length == 0) continue;

                    bool changed = false;
                    var newMats = (Material[])mats.Clone();
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var mat = mats[i];
                        if (mat == null || mat.shader == null || blockedMats.Contains(mat)) continue;
                        string sig = ComputeMaterialSignature(mat);
                        if (sig == null) continue;

                        if (sigToCanonical.TryGetValue(sig, out var canonical))
                        {
                            if (canonical != mat)
                            {
                                ObjectRegistry.RegisterReplacedObject(mat, canonical);
                                newMats[i] = canonical;
                                changed = true;
                            }
                        }
                        else
                        {
                            sigToCanonical[sig] = mat;
                        }
                    }
                    if (changed)
                        r.sharedMaterials = newMats;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping material deduplication on '{r?.name}': {ex.Message}");
                }
            }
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
                case TextureFormat.ETC_RGB4:
                case TextureFormat.ETC2_RGB:
                case TextureFormat.ETC2_RGBA8:
                case TextureFormat.ETC2_RGBA8Crunched:
                    return true;
                default:
                    // Unity defines both ASTC_4x4..12x12 and legacy ASTC_RGB_* / ASTC_RGBA_* enum values.
                    string name = fmt.ToString();
                    return name.StartsWith("ASTC_", StringComparison.Ordinal)
                        && name.IndexOf("HDR", StringComparison.Ordinal) < 0;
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

        private static bool IsFiniteBounds(Bounds b)
        {
            Vector3 c = b.center, e = b.extents;
            return float.IsFinite(c.x) && float.IsFinite(c.y) && float.IsFinite(c.z)
                && float.IsFinite(e.x) && float.IsFinite(e.y) && float.IsFinite(e.z);
        }

        private static bool IsBuiltInUnityAsset(UnityEngine.Object obj)
        {
            string path = AssetDatabase.GetAssetPath(obj);
            return !string.IsNullOrEmpty(path)
                && (path.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("Library/", StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasMoreThanFourBoneWeights(Mesh mesh)
        {
            if (mesh == null) return false;
            var bpv = mesh.GetBonesPerVertex();
            if (!bpv.IsCreated || bpv.Length == 0) return false;
            for (int i = 0; i < bpv.Length; i++)
                if (bpv[i] > 4) return true;
            return false;
        }

        private static bool CanSafelyCollapseUniform(Texture2D tex)
        {
            if (tex == null || (tex.width <= 4 && tex.height <= 4)) return false;
            if (IsBuiltInUnityAsset(tex)) return false;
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
            if (tex == null || tex.width <= 0 || tex.height <= 0 || IsBuiltInUnityAsset(tex) || IsHdrTextureFormat(tex.format))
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

            // Headless -nographics cannot execute GPU Blit; reduced Texture Quality or streamed-out
            // mip levels would sample lower mips instead of full-resolution mip 0.
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return null;
            if (tex.streamingMipmaps && tex.loadedMipmapLevel > 0)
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
                            ObjectRegistry.RegisterReplacedObject(origMat, matClone);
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

        /// <summary>
        /// Parses Unity AnimationClip material property bindings, supporting both single-slot
        /// ("material._Prop") and multi-slot ("material1._Prop", "material2._Prop") bindings.
        /// </summary>
        private static bool TryExtractMaterialAnimProperty(string bindingPropertyName, out string propName)
        {
            propName = null;
            if (string.IsNullOrEmpty(bindingPropertyName) || !bindingPropertyName.StartsWith("material", StringComparison.Ordinal))
                return false;
            int idx = "material".Length;
            while (idx < bindingPropertyName.Length && bindingPropertyName[idx] >= '0' && bindingPropertyName[idx] <= '9')
                idx++;
            if (idx >= bindingPropertyName.Length || bindingPropertyName[idx] != '.')
                return false;
            string raw = bindingPropertyName.Substring(idx + 1);
            if (string.IsNullOrEmpty(raw)) return false;
            int dot = raw.IndexOf('.');
            propName = dot > 0 ? raw.Substring(0, dot) : raw;
            return true;
        }

        private static HashSet<string> CollectAnimatedPaths(GameObject root, bool visibilityAndMaterialsOnly)
        {
            var paths = new HashSet<string>();
            var visitedControllers = new HashSet<(RuntimeAnimatorController, string)>();

            void ScanClip(AnimationClip clip, string prefix)
            {
                if (clip == null) return;
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    if (!visibilityAndMaterialsOnly
                        || binding.propertyName == "m_IsActive"
                        || binding.propertyName == "m_Enabled"
                        || TryExtractMaterialAnimProperty(binding.propertyName, out _))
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
                if (rac == null || !visitedControllers.Add((rac, prefix))) return;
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
            if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0 || HasMoreThanFourBoneWeights(mesh))
                return false;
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

            // NaN-safe unit scale & positive determinant checks (NaN fails <= and > comparisons safely).
            Vector3 ls = targetBone.lossyScale;
            if (!(Mathf.Abs(ls.x - 1f) <= 1e-3f) || !(Mathf.Abs(ls.y - 1f) <= 1e-3f) || !(Mathf.Abs(ls.z - 1f) <= 1e-3f))
                return false;
            if (!(targetBone.localToWorldMatrix.determinant > 0f))
                return false;

            if (!(mesh.bindposes[firstBone].determinant > 0f))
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
            var rigidMeshCache = new Dictionary<(Mesh mesh, Matrix4x4 bindpose), Mesh>();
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
                    var cacheKey = (mesh, bindpose);
                    if (!rigidMeshCache.TryGetValue(cacheKey, out var rigidMesh))
                    {
                        Matrix4x4 normalMat = bindpose.inverse.transpose;
                        rigidMesh = UnityEngine.Object.Instantiate(mesh);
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
                        rigidMeshCache[cacheKey] = rigidMesh;
                    }

                    // Preserve custom expanded bounds (e.g. vertex displacement shaders) by encapsulating original SMR bounds.
                    if (IsFiniteBounds(smr.localBounds))
                    {
                        Transform boundsSpace = smr.rootBone != null ? smr.rootBone : smr.transform;
                        Bounds expanded = rigidMesh.bounds;
                        Vector3 bc = smr.localBounds.center;
                        Vector3 be = smr.localBounds.extents;
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sy = -1; sy <= 1; sy += 2)
                                for (int sz = -1; sz <= 1; sz += 2)
                                {
                                    Vector3 worldCorner = boundsSpace.TransformPoint(bc + new Vector3(sx * be.x, sy * be.y, sz * be.z));
                                    Vector3 localCorner = targetBone.InverseTransformPoint(worldCorner);
                                    if (float.IsFinite(localCorner.x) && float.IsFinite(localCorner.y) && float.IsFinite(localCorner.z))
                                        expanded.Encapsulate(localCorner);
                                }
                        if (IsFiniteBounds(expanded))
                            rigidMesh.bounds = expanded;
                    }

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
                        colSpheres[i * 4 + 3] = (Mathf.Abs(c.radius) + Mathf.Abs(c.height) * 0.5f) * maxScale;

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
            if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0 || mesh.blendShapeCount == 0 || !AllSubmeshesAreTriangles(mesh))
                return false;
            if (HasMoreThanFourBoneWeights(mesh))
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
            if (mesh == null || !mesh.isReadable || HasMoreThanFourBoneWeights(mesh)) return 4;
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
                    if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0 || !AllSubmeshesAreTriangles(mesh)) continue;

                    string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                    bool matAnimated = IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths);
                    var mats = r.sharedMaterials;
                    bool canMergeMats = !matAnimated && mats != null && mats.Length == mesh.subMeshCount;
                    // Never reorder triangles on transparent, material-animated, or Cull Off/Front renderers
                    // (reordering flips ZTest LEqual tie-breaking on double-sided cloth/crystal shells).
                    bool canReorderTriangles = !matAnimated && AllMaterialsOpaqueBackfaceCulled(mats);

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
                            if (IsFiniteBounds(origBounds))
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

        // =========================================================================
        // Universal Cross-Avatar Lossless Passes
        // =========================================================================

        private static readonly Dictionary<string, string> KnownMaterialFeatureGateMap = new Dictionary<string, string>
        {
            // lilToon / lilToon-PCSS explicit feature toggles (only cleared when gate == 0 and never animated)
            ["_ShadowColorTex"] = "_UseShadow",
            ["_Shadow2ndColorTex"] = "_UseShadow",
            ["_Shadow3rdColorTex"] = "_UseShadow",
            ["_ShadowBorderMask"] = "_UseShadow",
            ["_ShadowBlurMask"] = "_UseShadow",
            ["_ShadowStrengthMask"] = "_UseShadow",
            ["_BacklightColorTex"] = "_UseBacklight",
            ["_BumpMap"] = "_UseBumpMap",
            ["_Bump2ndMap"] = "_UseBump2ndMap",
            ["_Bump2ndScaleMask"] = "_UseBump2ndMap",
            ["_AnisotropyTangentMap"] = "_UseAnisotropy",
            ["_AnisotropyScaleMask"] = "_UseAnisotropy",
            ["_AnisotropyShiftNoiseMask"] = "_UseAnisotropy",
            ["_SmoothnessTex"] = "_UseReflection",
            ["_MetallicGlossMap"] = "_UseReflection",
            ["_ReflectionColorTex"] = "_UseReflection",
            ["_MatCapTex"] = "_UseMatCap",
            ["_MatCapBlendMask"] = "_UseMatCap",
            ["_MatCapBumpMap"] = "_UseMatCap",
            ["_MatCap2ndTex"] = "_UseMatCap2nd",
            ["_MatCap2ndBlendMask"] = "_UseMatCap2nd",
            ["_MatCap2ndBumpMap"] = "_UseMatCap2nd",
            ["_RimColorTex"] = "_UseRim",
            ["_RimShadeMask"] = "_UseRimShade",
            ["_GlitterColorTex"] = "_UseGlitter",
            ["_GlitterShapeTex"] = "_UseGlitter",
            ["_EmissionMap"] = "_UseEmission",
            ["_EmissionBlendMask"] = "_UseEmission",
            ["_Emission2ndMap"] = "_UseEmission2nd",
            ["_Emission2ndBlendMask"] = "_UseEmission2nd",
            ["_Main2ndTex"] = "_UseMain2ndTex",
            ["_Main2ndBlendMask"] = "_UseMain2ndTex",
            ["_Main2ndDissolveMask"] = "_UseMain2ndTex",
            ["_Main2ndDissolveNoiseMask"] = "_UseMain2ndTex",
            ["_Main3rdTex"] = "_UseMain3rdTex",
            ["_Main3rdBlendMask"] = "_UseMain3rdTex",
            ["_Main3rdDissolveMask"] = "_UseMain3rdTex",
            ["_Main3rdDissolveNoiseMask"] = "_UseMain3rdTex",
            ["_OutlineTex"] = "_UseOutline",
            ["_OutlineWidthMask"] = "_UseOutline",
            ["_OutlineVectorTex"] = "_UseOutline",
            ["_ParallaxMap"] = "_UseParallax",
            ["_AudioLinkMask"] = "_UseAudioLink",
            ["_AudioLinkLocalMap"] = "_UseAudioLink",
            ["_DissolveMask"] = "_UseDissolve",
            ["_DissolveNoiseMask"] = "_UseDissolve",
            ["_FurNoiseMask"] = "_UseFur",
            ["_FurMask"] = "_UseFur",
            ["_FurVectorTex"] = "_UseFur",
        };

        /// <summary>
        /// Collects only Renderer paths whose material/mesh object references are swapped by animations.
        /// Unlike visMatAnimatedPaths, this does NOT falsely exclude renderers toggled via m_IsActive
        /// or driven by LightLimitChanger (material._LightMinLimit), which stay 100% intact on cloned materials.
        /// </summary>
        private static HashSet<string> CollectMaterialSwapAnimatedPaths(GameObject root)
        {
            var paths = new HashSet<string>();
            var visitedControllers = new HashSet<(RuntimeAnimatorController, string)>();

            void ScanClip(AnimationClip clip, string prefix)
            {
                if (clip == null) return;
                foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    if (b.propertyName != null && (b.propertyName.StartsWith("m_Materials") || b.propertyName == "m_Mesh"))
                        paths.Add(CombinePath(prefix, b.path));
                }
            }

            void ScanController(RuntimeAnimatorController rac, string prefix)
            {
                if (rac == null || !visitedControllers.Add((rac, prefix))) return;
                if (rac is AnimatorOverrideController aoc)
                {
                    var ov = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    aoc.GetOverrides(ov);
                    foreach (var kv in ov) { ScanClip(kv.Key, prefix); ScanClip(kv.Value, prefix); }
                    ScanController(aoc.runtimeAnimatorController, prefix);
                    return;
                }
                foreach (var c in rac.animationClips) ScanClip(c, prefix);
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
                ScanController(anim.runtimeAnimatorController, AnimationUtility.CalculateTransformPath(anim.transform, root.transform));

            return paths;
        }

        /// <summary>
        /// Maps each animated Renderer path to the set of shader property names animated on that path,
        /// supporting both single-slot ("material._Prop") and multi-slot ("material1._Prop") curves
        /// and guarding against cyclic AnimatorOverrideControllers.
        /// </summary>
        private static Dictionary<string, HashSet<string>> CollectAnimatedMaterialPropertiesByPath(GameObject root)
        {
            var byPath = new Dictionary<string, HashSet<string>>();
            var visitedControllers = new HashSet<(RuntimeAnimatorController, string)>();

            void ScanClip(AnimationClip clip, string prefix)
            {
                if (clip == null) return;
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    if (TryExtractMaterialAnimProperty(b.propertyName, out string prop))
                    {
                        string fullPath = CombinePath(prefix, b.path);
                        if (!byPath.TryGetValue(fullPath, out var set)) { set = new HashSet<string>(); byPath[fullPath] = set; }
                        set.Add(prop);
                    }
                }
            }

            void ScanController(RuntimeAnimatorController rac, string prefix)
            {
                if (rac == null || !visitedControllers.Add((rac, prefix))) return;
                if (rac is AnimatorOverrideController aoc)
                {
                    var ov = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    aoc.GetOverrides(ov);
                    foreach (var kv in ov) { ScanClip(kv.Key, prefix); ScanClip(kv.Value, prefix); }
                    ScanController(aoc.runtimeAnimatorController, prefix);
                    return;
                }
                foreach (var c in rac.animationClips) ScanClip(c, prefix);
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
                ScanController(anim.runtimeAnimatorController, AnimationUtility.CalculateTransformPath(anim.transform, root.transform));

            return byPath;
        }

        private static Dictionary<Material, HashSet<string>> BuildAnimatedPropsPerMaterial(
            GameObject root, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = new Dictionary<Material, HashSet<string>>();
            if (animatedMatPropsByPath == null || animatedMatPropsByPath.Count == 0) return matAnimProps;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.sharedMaterials == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                if (!animatedMatPropsByPath.TryGetValue(relPath, out var pathProps)) continue;
                foreach (var mat in r.sharedMaterials)
                {
                    if (mat == null) continue;
                    if (!matAnimProps.TryGetValue(mat, out var set)) { set = new HashSet<string>(); matAnimProps[mat] = set; }
                    set.UnionWith(pathProps);
                }
            }
            return matAnimProps;
        }

        private static bool IsPropAnimatedOnMaterial(Material mat, string propName, Dictionary<Material, HashSet<string>> matAnimProps)
        {
            return mat != null && matAnimProps != null
                && matAnimProps.TryGetValue(mat, out var set) && set.Contains(propName);
        }

        private static bool IsDisabledFeatureTexProp(Material mat, string propName, HashSet<string> matSpecificAnimProps)
        {
            if (matSpecificAnimProps != null && matSpecificAnimProps.Contains(propName)) return false;
            // lilToon declares [HideInInspector] _BaseMap / _BaseColorMap solely for URP/HDRP
            // material-conversion compatibility; Built-in RP (VRChat) lilToon HLSL never samples them.
            if ((propName == "_BaseMap" || propName == "_BaseColorMap")
                && mat.HasProperty("_lilToonVersion")
                && mat.HasProperty("_MainTex"))
            {
                return true;
            }
            // Safety: shaders with "Outline" in their name render outlines unconditionally even if _UseOutline is 0.
            if (propName.StartsWith("_Outline") && mat.shader != null
                && mat.shader.name.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }
            // lilToonMulti hardcodes `#define _Use* true` and branches on shader keywords, ignoring _Use* floats.
            bool isLilMulti = mat.shader != null && mat.HasProperty("_lilToonVersion")
                && mat.shader.name.IndexOf("Multi", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!isLilMulti && KnownMaterialFeatureGateMap.TryGetValue(propName, out string gate))
            {
                bool gateAnim = matSpecificAnimProps != null && matSpecificAnimProps.Contains(gate);
                if (mat.HasProperty(gate) && !gateAnim && mat.GetFloat(gate) == 0f)
                    return true;
            }
            if (mat.shader != null && mat.shader.name == "Standard")
            {
                if (propName == "_BumpMap" && !mat.IsKeywordEnabled("_NORMALMAP")) return true;
                if (propName == "_EmissionMap" && !mat.IsKeywordEnabled("_EMISSION")) return true;
                if (propName == "_MetallicGlossMap" && !mat.IsKeywordEnabled("_METALLICGLOSSMAP")) return true;
                if (propName == "_ParallaxMap" && !mat.IsKeywordEnabled("_PARALLAXMAP")) return true;
                if ((propName == "_DetailAlbedoMap" || propName == "_DetailNormalMap") && !mat.IsKeywordEnabled("_DETAIL_MULX2")) return true;
            }
            return false;
        }

        private static int CountUnusedMaterialTexSlotsReadOnly(
            GameObject root, HashSet<string> visMatAnimatedPaths, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = BuildAnimatedPropsPerMaterial(root, animatedMatPropsByPath);
            int count = 0;
            var seen = new HashSet<Material>();
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                if (IsPathOrHierarchyAnimated(relPath, visMatAnimatedPaths)) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                foreach (var mat in mats)
                {
                    if (mat == null || mat.shader == null || !seen.Add(mat)) continue;
                    matAnimProps.TryGetValue(mat, out var mProps);
                    var shaderProps = new HashSet<string>();
                    int pc = ShaderUtil.GetPropertyCount(mat.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pname = ShaderUtil.GetPropertyName(mat.shader, p);
                        shaderProps.Add(pname);
                        if (mat.GetTexture(pname) != null && IsDisabledFeatureTexProp(mat, pname, mProps))
                            count++;
                    }
                    using (var so = new SerializedObject(mat))
                    {
                        var texEnvs = so.FindProperty("m_SavedProperties.m_TexEnvs");
                        if (texEnvs != null && texEnvs.isArray)
                        {
                            for (int i = 0; i < texEnvs.arraySize; i++)
                            {
                                var elem = texEnvs.GetArrayElementAtIndex(i);
                                string pname = elem.FindPropertyRelative("first")?.stringValue;
                                var tObj = elem.FindPropertyRelative("second.m_Texture")?.objectReferenceValue;
                                if (tObj != null && !shaderProps.Contains(pname))
                                    count++;
                            }
                        }
                    }
                }
            }
            return count;
        }

        /// <summary>
        /// Clears textures bound only to disabled shader features (where the toggle is 0 and never animated
        /// on any renderer using that material) and stale serialized texture properties.
        /// Always operates on cloned materials so disk assets and animated renderers are never mutated.
        /// </summary>
        internal static void StripUnusedMaterialTextures(
            GameObject root, HashSet<string> visMatAnimatedPaths, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = BuildAnimatedPropsPerMaterial(root, animatedMatPropsByPath);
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

                    bool rendererChanged = false;
                    var newMats = (Material[])mats.Clone();

                    for (int mi = 0; mi < mats.Length; mi++)
                    {
                        var origMat = mats[mi];
                        if (origMat == null || origMat.shader == null) continue;

                        if (clonedMats.TryGetValue(origMat, out var cachedClone))
                        {
                            if (cachedClone != origMat)
                            {
                                newMats[mi] = cachedClone;
                                rendererChanged = true;
                            }
                            continue;
                        }

                        matAnimProps.TryGetValue(origMat, out var mProps);
                        var shaderProps = new HashSet<string>();
                        var toClear = new List<string>();
                        int pc = ShaderUtil.GetPropertyCount(origMat.shader);
                        for (int p = 0; p < pc; p++)
                        {
                            if (ShaderUtil.GetPropertyType(origMat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                            string pname = ShaderUtil.GetPropertyName(origMat.shader, p);
                            shaderProps.Add(pname);
                            if (origMat.GetTexture(pname) != null && IsDisabledFeatureTexProp(origMat, pname, mProps))
                                toClear.Add(pname);
                        }

                        bool hasGhostProps = false;
                        using (var so = new SerializedObject(origMat))
                        {
                            var texEnvs = so.FindProperty("m_SavedProperties.m_TexEnvs");
                            if (texEnvs != null && texEnvs.isArray)
                            {
                                for (int i = 0; i < texEnvs.arraySize; i++)
                                {
                                    var elem = texEnvs.GetArrayElementAtIndex(i);
                                    string pname = elem.FindPropertyRelative("first")?.stringValue;
                                    var tObj = elem.FindPropertyRelative("second.m_Texture")?.objectReferenceValue;
                                    if (tObj != null && !shaderProps.Contains(pname))
                                    {
                                        hasGhostProps = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (toClear.Count == 0 && !hasGhostProps)
                        {
                            clonedMats[origMat] = origMat;
                            continue;
                        }

                        var matClone = UnityEngine.Object.Instantiate(origMat);
                        foreach (var pname in toClear)
                            matClone.SetTexture(pname, null);

                        if (hasGhostProps)
                        {
                            using (var so = new SerializedObject(matClone))
                            {
                                var texEnvs = so.FindProperty("m_SavedProperties.m_TexEnvs");
                                if (texEnvs != null && texEnvs.isArray)
                                {
                                    for (int i = texEnvs.arraySize - 1; i >= 0; i--)
                                    {
                                        var elem = texEnvs.GetArrayElementAtIndex(i);
                                        string pname = elem.FindPropertyRelative("first")?.stringValue;
                                        if (!shaderProps.Contains(pname))
                                            texEnvs.DeleteArrayElementAtIndex(i);
                                    }
                                    so.ApplyModifiedPropertiesWithoutUndo();
                                }
                            }
                        }

                        ObjectRegistry.RegisterReplacedObject(origMat, matClone);
                        clonedMats[origMat] = matClone;
                        newMats[mi] = matClone;
                        rendererChanged = true;
                    }

                    if (rendererChanged)
                        r.sharedMaterials = newMats;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping unused material texture strip on '{r?.name}': {ex.Message}");
                }
            }
        }

        private static int NextPow2(int v, int minVal)
        {
            int n = Math.Max(v, minVal);
            int p = 1;
            while (p < n && p < 8192) p <<= 1;
            return p;
        }

        private static bool IsNonUv0UtilityTextureProp(string propName)
        {
            switch (propName)
            {
                // View-space MatCaps; their blend masks and bump maps are UV0 textures and must stay aligned.
                case "_MatCapTex":
                case "_MatCap2ndTex":
                // Indexed by color, time, screen position or glitter cell.
                case "_MainGradationTex":
                case "_EmissionGradTex":
                case "_Emission2ndGradTex":
                case "_DitherTex":
                case "_GlitterShapeTex":
                case "_NoiseTex":
                    return true;
            }
            return propName.IndexOf("Cube", StringComparison.OrdinalIgnoreCase) >= 0
                || propName.IndexOf("AudioLink", StringComparison.OrdinalIgnoreCase) >= 0
                || propName.IndexOf("Cookie", StringComparison.OrdinalIgnoreCase) >= 0
                || propName.IndexOf("LUT", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Detects features that read raw UV0 or parameters in UV units.</summary>
        private static bool BlocksUv0Rewrite(Material mat, Dictionary<Material, HashSet<string>> matAnimProps)
        {
            if (IsAnimatedOrNonZero(mat, "_UseParallax", matAnimProps)
                || IsAnimatedOrNonZero(mat, "_ShiftBackfaceUV", matAnimProps))
                return true;

            if (IsAnimatedOrNonZero(mat, "_UseAudioLink", matAnimProps))
            {
                // Mode 2 rotates raw uv0, modes 3 and 4 read _AudioLinkMask, and the vertex pass mirrors them.
                float mode = GetFloatOr0(mat, "_AudioLinkUVMode"), vertexMode = GetFloatOr0(mat, "_AudioLinkVertexUVMode");
                if ((mode > 1.5f && mode < 4.5f) || vertexMode > 1.5f
                    || IsPropAnimatedOnMaterial(mat, "_AudioLinkUVMode", matAnimProps)
                    || IsPropAnimatedOnMaterial(mat, "_AudioLinkVertexUVMode", matAnimProps))
                    return true;
            }

            // lilGlitter hashes sparkle cells from raw uv0 when _GlitterUVMode is 0, and from uv1 otherwise.
            bool glitter = GetFloatOr0(mat, "_UseGlitter") > 0.5f || IsPropAnimatedOnMaterial(mat, "_UseGlitter", matAnimProps);
            if (glitter && (GetFloatOr0(mat, "_GlitterUVMode") < 0.5f || IsPropAnimatedOnMaterial(mat, "_GlitterUVMode", matAnimProps)))
                return true;
            if (GetFloatOr0(mat, "_IDMaskCompile") > 0.5f && GetFloatOr0(mat, "_IDMaskFrom") < 0.5f)
                return true;

            foreach (string dissolve in new[] { "_DissolveParams", "_Main2ndDissolveParams", "_Main3rdDissolveParams" })
            {
                // Dissolve mode 2 measures distance in raw uv0.
                if (mat.HasProperty(dissolve)
                    && (Mathf.RoundToInt(mat.GetVector(dissolve).x) == 2 || IsPropAnimatedOnMaterial(mat, dissolve, matAnimProps)))
                    return true;
            }

            int pc = ShaderUtil.GetPropertyCount(mat.shader);
            for (int p = 0; p < pc; p++)
            {
                var type = ShaderUtil.GetPropertyType(mat.shader, p);
                if (type != ShaderUtil.ShaderPropertyType.Float && type != ShaderUtil.ShaderPropertyType.Range
                    && type != ShaderUtil.ShaderPropertyType.Int)
                    continue;
                string pn = ShaderUtil.GetPropertyName(mat.shader, p);
                float value = type == ShaderUtil.ShaderPropertyType.Int ? mat.GetInteger(pn) : mat.GetFloat(pn);
                bool animated = IsPropAnimatedOnMaterial(mat, pn, matAnimProps);

                // AudioLink modes default to 1 and are handled above.
                if (pn.IndexOf("UVMode", StringComparison.Ordinal) >= 0 && pn != "_GlitterUVMode"
                    && !pn.StartsWith("_AudioLink", StringComparison.Ordinal) && (value != 0f || animated))
                    return true;

                // Mask LOD is a minimum derivative in UV units, so rescaled UVs would select another mip.
                if (pn.EndsWith("MaskLOD", StringComparison.Ordinal) && (value > 0.0001f || animated))
                {
                    string maskProp = pn.Substring(0, pn.Length - 3);
                    if (!mat.HasProperty(maskProp) || mat.GetTexture(maskProp) != null) return true;
                }
            }
            return false;
        }

        private static TextureFormat NormalizeCompressTargetFormat(TextureFormat fmt)
        {
            #pragma warning disable CS0618
            if (fmt == TextureFormat.ASTC_RGB_4x4 || fmt == TextureFormat.ASTC_RGBA_4x4) return TextureFormat.ASTC_4x4;
            if (fmt == TextureFormat.ASTC_RGB_5x5 || fmt == TextureFormat.ASTC_RGBA_5x5) return TextureFormat.ASTC_5x5;
            if (fmt == TextureFormat.ASTC_RGB_6x6 || fmt == TextureFormat.ASTC_RGBA_6x6) return TextureFormat.ASTC_6x6;
            if (fmt == TextureFormat.ASTC_RGB_8x8 || fmt == TextureFormat.ASTC_RGBA_8x8) return TextureFormat.ASTC_8x8;
            if (fmt == TextureFormat.ASTC_RGB_10x10 || fmt == TextureFormat.ASTC_RGBA_10x10) return TextureFormat.ASTC_10x10;
            if (fmt == TextureFormat.ASTC_RGB_12x12 || fmt == TextureFormat.ASTC_RGBA_12x12) return TextureFormat.ASTC_12x12;
            #pragma warning restore CS0618
            return fmt;
        }

        /// <summary>
        /// Estimate actual GPU VRAM bytes of a Texture2D from its dimensions, format BPP, and mipmap chain.
        /// Unlike Profiler.GetRuntimeMemorySizeLong (which often ~2x double-counts CPU+GPU in Editor),
        /// this reflects real uploaded VRAM footprint.
        /// </summary>
        internal static long EstimateGpuTextureBytes(Texture2D t)
        {
            if (t == null || t.width <= 0 || t.height <= 0) return 0;
            double bpp = GetFormatBitsPerPixel(t.format);
            double mipFactor = t.mipmapCount > 1 ? (4.0 / 3.0) : 1.0;
            return (long)Math.Ceiling((double)t.width * t.height * (bpp / 8.0) * mipFactor);
        }

        private static double GetFormatBitsPerPixel(TextureFormat fmt)
        {
            switch (fmt)
            {
                case TextureFormat.DXT1:
                case TextureFormat.DXT1Crunched:
                case TextureFormat.ETC_RGB4:
                case TextureFormat.ETC2_RGB:
                case TextureFormat.BC4:
                    return 4.0;
                case TextureFormat.DXT5:
                case TextureFormat.DXT5Crunched:
                case TextureFormat.BC5:
                case TextureFormat.BC6H:
                case TextureFormat.BC7:
                case TextureFormat.ETC2_RGBA8:
                case TextureFormat.ETC2_RGBA8Crunched:
                case TextureFormat.Alpha8:
                case TextureFormat.R8:
                    return 8.0;
                case TextureFormat.RGB565:
                case TextureFormat.RGBA4444:
                case TextureFormat.RG16:
                case TextureFormat.R16:
                case TextureFormat.RHalf:
                    return 16.0;
                case TextureFormat.RGB24:
                    return 24.0;
                case TextureFormat.RGBA32:
                case TextureFormat.ARGB32:
                case TextureFormat.BGRA32:
                case TextureFormat.RFloat:
                case TextureFormat.RGHalf:
                    return 32.0;
                case TextureFormat.RGBAHalf:
                case TextureFormat.RGFloat:
                    return 64.0;
                case TextureFormat.RGBAFloat:
                    return 128.0;
                default:
                    string n = fmt.ToString();
                    if (n.IndexOf("4x4", StringComparison.Ordinal) >= 0) return 8.0;
                    if (n.IndexOf("5x5", StringComparison.Ordinal) >= 0) return 128.0 / 25.0;
                    if (n.IndexOf("6x6", StringComparison.Ordinal) >= 0) return 128.0 / 36.0;
                    if (n.IndexOf("8x8", StringComparison.Ordinal) >= 0) return 2.0;
                    if (n.IndexOf("10x10", StringComparison.Ordinal) >= 0) return 1.28;
                    if (n.IndexOf("12x12", StringComparison.Ordinal) >= 0) return 128.0 / 144.0;
                    return 32.0;
            }
        }

        private static int Gcd(int a, int b)
        {
            a = Math.Abs(a);
            b = Math.Abs(b);
            while (b != 0) { int t = a % b; a = b; b = t; }
            return Math.Max(1, a);
        }

        private static int Lcm(int a, int b) => (a / Gcd(a, b)) * b;

        private static bool HasUnsupportedLilToonUvTransform(Material mat, string propName)
        {
            if (mat.HasProperty(propName + "_ScrollRotate") && mat.GetVector(propName + "_ScrollRotate") != Vector4.zero)
                return true;
            if (mat.HasProperty(propName + "_UVMode") && mat.GetFloat(propName + "_UVMode") != 0f)
                return true;
            if (propName == "_Main2ndTex")
            {
                if (mat.HasProperty("_Main2ndTexIsDecal") && mat.GetFloat("_Main2ndTexIsDecal") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexAngle") && mat.GetFloat("_Main2ndTexAngle") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexShouldCopy") && mat.GetFloat("_Main2ndTexShouldCopy") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexShouldFlipMirror") && mat.GetFloat("_Main2ndTexShouldFlipMirror") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexShouldFlipCopy") && mat.GetFloat("_Main2ndTexShouldFlipCopy") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexIsLeftOnly") && mat.GetFloat("_Main2ndTexIsLeftOnly") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexIsRightOnly") && mat.GetFloat("_Main2ndTexIsRightOnly") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexIsMSDF") && mat.GetFloat("_Main2ndTexIsMSDF") != 0f) return true;
                if (mat.HasProperty("_Main2ndTexDecalAnimation") && mat.GetVector("_Main2ndTexDecalAnimation") != new Vector4(1f, 1f, 1f, 30f) && mat.GetVector("_Main2ndTexDecalAnimation").x > 1f) return true;
            }
            else if (propName == "_Main3rdTex")
            {
                if (mat.HasProperty("_Main3rdTexIsDecal") && mat.GetFloat("_Main3rdTexIsDecal") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexAngle") && mat.GetFloat("_Main3rdTexAngle") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexShouldCopy") && mat.GetFloat("_Main3rdTexShouldCopy") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexShouldFlipMirror") && mat.GetFloat("_Main3rdTexShouldFlipMirror") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexShouldFlipCopy") && mat.GetFloat("_Main3rdTexShouldFlipCopy") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexIsLeftOnly") && mat.GetFloat("_Main3rdTexIsLeftOnly") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexIsRightOnly") && mat.GetFloat("_Main3rdTexIsRightOnly") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexIsMSDF") && mat.GetFloat("_Main3rdTexIsMSDF") != 0f) return true;
                if (mat.HasProperty("_Main3rdTexDecalAnimation") && mat.GetVector("_Main3rdTexDecalAnimation") != new Vector4(1f, 1f, 1f, 30f) && mat.GetVector("_Main3rdTexDecalAnimation").x > 1f) return true;
            }
            else if (propName == "_EmissionMap")
            {
                if (mat.HasProperty("_EmissionParallaxDepth") && mat.GetFloat("_EmissionParallaxDepth") != 0f) return true;
            }
            else if (propName == "_Emission2ndMap")
            {
                if (mat.HasProperty("_Emission2ndParallaxDepth") && mat.GetFloat("_Emission2ndParallaxDepth") != 0f) return true;
            }
            return false;
        }

        private static bool IsDesktopOnlyFormat(TextureFormat fmt)
        {
            return fmt == TextureFormat.DXT1 || fmt == TextureFormat.DXT1Crunched
                || fmt == TextureFormat.DXT5 || fmt == TextureFormat.DXT5Crunched
                || fmt == TextureFormat.BC4 || fmt == TextureFormat.BC5
                || fmt == TextureFormat.BC6H || fmt == TextureFormat.BC7;
        }

        private static TextureFormat ChooseHardwareCompressedFormat(Texture2D orig, bool isProvenSingleChannelR)
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            bool isMobile = target == BuildTarget.Android || target == BuildTarget.iOS;

            if (orig.format != TextureFormat.RGBA32 && orig.format != TextureFormat.ARGB32
                && orig.format != TextureFormat.RGB24 && orig.format != TextureFormat.BGRA32)
            {
                // Never emit desktop-only BC/DXT formats on Android/Quest targets.
                if (isMobile && IsDesktopOnlyFormat(orig.format))
                    return TextureFormat.ASTC_6x6;
                return NormalizeCompressTargetFormat(orig.format);
            }
            if (isMobile)
                return TextureFormat.ASTC_6x6;
            // BC4 has no sRGB hardware variant; only use BC4 on linear proven single-channel R textures.
            return (isProvenSingleChannelR && !orig.isDataSRGB) ? TextureFormat.BC4 : TextureFormat.BC7;
        }

        private static bool IsVerifiedUvRemapShader(Material mat)
        {
            if (mat == null || mat.shader == null) return false;
            if (mat.HasProperty("_lilToonVersion")) return true; // lilToon + PCSS4lilToon
            string sn = mat.shader.name;
            return sn == "Standard"
                || sn == "Standard (Specular setup)"
                || sn == "Unlit/Texture"
                || sn == "Unlit/Transparent"
                || sn == "VRChat/Mobile/Toon Lit"
                || sn == "VRChat/Mobile/Standard Lite";
        }

        private static bool IsProvenSingleChannelRProp(Material mat, string propName)
        {
            // lilToon reads only .r here in every pass; _Shadow*Mask also use .g, .b and .a.
            return IsLilToon(mat)
                && (propName == "_AlphaMask" || propName == "_SmoothnessTex" || propName == "_RimShadeMask");
        }

        /// <summary>
        /// Opt-in and lossy: re-encodes textures, so strict builds never run it.
        /// Compresses forgotten uncompressed ARGB32/RGBA32/RGB24 textures (>64x64) to native
        /// hardware block compression (BC4/BC7 on Desktop, ASTC_6x6 on Android/iOS).
        /// Skips textures shared with material-animated renderers so net VRAM never increases.
        /// Always operates on build-only clones so disk assets are never modified.
        /// </summary>
        internal static void CompressUncompressedTextures(GameObject root, HashSet<string> matSwapAnimatedPaths)
        {
            var texUsed = new Dictionary<Texture2D, bool>();
            var blockedTextures = new HashSet<Texture2D>();
            var eligibleRenderers = new List<Renderer>();

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.sharedMaterials == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                bool isBlocked = IsPathOrHierarchyAnimated(relPath, matSwapAnimatedPaths);
                if (!isBlocked) eligibleRenderers.Add(r);

                foreach (var mat in r.sharedMaterials)
                {
                    if (mat == null || mat.shader == null) continue;
                    int pc = ShaderUtil.GetPropertyCount(mat.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pn = ShaderUtil.GetPropertyName(mat.shader, p);
                        var t = mat.GetTexture(pn) as Texture2D;
                        if (t == null) continue;
                        if (isBlocked)
                        {
                            blockedTextures.Add(t);
                            continue;
                        }
                        texUsed[t] = (!texUsed.TryGetValue(t, out bool allR) || allR) && IsProvenSingleChannelRProp(mat, pn);
                    }
                }
            }

            var replacement = new Dictionary<Texture2D, Texture2D>();
            foreach (var kv in texUsed)
            {
                var t = kv.Key;
                if (t == null || blockedTextures.Contains(t) || (t.width <= 64 && t.height <= 64)) continue;
                if (t.format != TextureFormat.ARGB32 && t.format != TextureFormat.RGBA32
                    && t.format != TextureFormat.RGB24 && t.format != TextureFormat.BGRA32)
                    continue;
                if (GetTextureImporterType(t) != TextureImporterType.Default) continue;

                var bytes = TryReadRgba8Bytes(t);
                if (bytes == null) continue;

                bool allProvenR = kv.Value && !t.isDataSRGB && NativeBridge.IsSingleChannelRRgba8(bytes, t.width * t.height);

                var dstFmt = ChooseHardwareCompressedFormat(t, allProvenR);
                if (dstFmt == t.format) continue;

                var dst = new Texture2D(t.width, t.height, TextureFormat.RGBA32, t.mipmapCount > 1, !t.isDataSRGB);
                dst.name = t.name + "_Compressed";
                dst.wrapModeU = t.wrapModeU;
                dst.wrapModeV = t.wrapModeV;
                dst.filterMode = t.filterMode;
                dst.anisoLevel = t.anisoLevel;
                dst.mipMapBias = t.mipMapBias;
                var px = new Color32[t.width * t.height];
                for (int i = 0; i < px.Length; i++)
                {
                    int b = i * 4;
                    px[i] = new Color32(bytes[b], bytes[b + 1], bytes[b + 2], bytes[b + 3]);
                }
                dst.SetPixels32(px);
                dst.Apply(t.mipmapCount > 1, false);
                try { EditorUtility.CompressTexture(dst, dstFmt, TextureCompressionQuality.Normal); }
                catch { UnityEngine.Object.DestroyImmediate(dst); continue; }
                dst.Apply(false, makeNoLongerReadable: true);

                if (EstimateGpuTextureBytes(dst) < EstimateGpuTextureBytes(t))
                    replacement[t] = dst;
                else
                    UnityEngine.Object.DestroyImmediate(dst);
            }

            if (replacement.Count == 0) return;

            var clonedMats = new Dictionary<Material, Material>();
            foreach (var r in eligibleRenderers)
            {
                var mats = r.sharedMaterials;
                var newMats = (Material[])mats.Clone();
                bool rChanged = false;
                for (int mi = 0; mi < mats.Length; mi++)
                {
                    var orig = mats[mi];
                    if (orig == null || orig.shader == null) continue;
                    if (clonedMats.TryGetValue(orig, out var cm))
                    {
                        if (cm != orig) { newMats[mi] = cm; rChanged = true; }
                        continue;
                    }
                    var swaps = new List<(string prop, Texture2D rep)>();
                    int pc = ShaderUtil.GetPropertyCount(orig.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(orig.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pn = ShaderUtil.GetPropertyName(orig.shader, p);
                        var t = orig.GetTexture(pn) as Texture2D;
                        if (t != null && replacement.TryGetValue(t, out var rep))
                            swaps.Add((pn, rep));
                    }
                    if (swaps.Count == 0) { clonedMats[orig] = orig; continue; }
                    var clone = UnityEngine.Object.Instantiate(orig);
                    foreach (var (pn, rep) in swaps) clone.SetTexture(pn, rep);
                    ObjectRegistry.RegisterReplacedObject(orig, clone);
                    clonedMats[orig] = clone;
                    newMats[mi] = clone;
                    rChanged = true;
                }
                if (rChanged) r.sharedMaterials = newMats;
            }
        }

        // Generated textures stay readable until the last pass so later passes can reuse exact raw blocks.
        private static readonly List<Texture2D> PendingCpuRelease = new List<Texture2D>();

        private static void ReleasePendingCpuCopies()
        {
            foreach (var t in PendingCpuRelease)
                if (t != null && t.isReadable) t.Apply(false, makeNoLongerReadable: true);
            PendingCpuRelease.Clear();
        }

        private static bool TryGetBlockLayout(TextureFormat fmt, out BlockLayout layout)
        {
            switch (NormalizeCompressTargetFormat(fmt))
            {
                case TextureFormat.DXT1:
                case TextureFormat.BC4: layout = new BlockLayout(4, 4, 8); return true;
                case TextureFormat.DXT5:
                case TextureFormat.BC5:
                case TextureFormat.BC7:
                case TextureFormat.ASTC_4x4: layout = new BlockLayout(4, 4, 16); return true;
                case TextureFormat.ASTC_5x5: layout = new BlockLayout(5, 5, 16); return true;
                case TextureFormat.ASTC_6x6: layout = new BlockLayout(6, 6, 16); return true;
                case TextureFormat.ASTC_8x8: layout = new BlockLayout(8, 8, 16); return true;
                case TextureFormat.RGBA32:
                case TextureFormat.ARGB32:
                case TextureFormat.BGRA32: layout = new BlockLayout(1, 1, 4); return true;
                case TextureFormat.RGB24: layout = new BlockLayout(1, 1, 3); return true;
                case TextureFormat.R8: layout = new BlockLayout(1, 1, 1); return true;
                default: layout = default; return false;
            }
        }

        /// <summary>Raw mip chain of a texture plus lazily decoded RGBA8 mips.</summary>
        private sealed class SourceMips
        {
            public readonly Texture2D tex;
            public readonly BlockLayout layout;
            public readonly byte[] raw;
            public readonly int[] offsets;
            private readonly byte[][] _decoded;

            private SourceMips(Texture2D tex, BlockLayout layout, byte[] raw)
            {
                this.tex = tex;
                this.layout = layout;
                this.raw = raw;
                offsets = new int[tex.mipmapCount];
                for (int m = 1; m < offsets.Length; m++)
                    offsets[m] = offsets[m - 1] + TexelMath.MipBytes(layout, tex.width, tex.height, m - 1);
                _decoded = new byte[tex.mipmapCount][];
            }

            public int Width(int mip) => TexelMath.MipDim(tex.width, mip);
            public int Height(int mip) => TexelMath.MipDim(tex.height, mip);
            public int Bytes(int mip) => TexelMath.MipBytes(layout, tex.width, tex.height, mip);

            /// <summary>Returns null unless the raw bytes provably decode to what the GPU samples.</summary>
            public static SourceMips TryOpen(Texture2D tex)
            {
                if (tex == null || tex.width <= 0 || tex.height <= 0 || IsBuiltInUnityAsset(tex)
                    || (long)tex.width * tex.height > 16777216L || !TryGetBlockLayout(tex.format, out var layout))
                    return null;
                int total = TexelMath.ChainBytes(layout, tex.width, tex.height, tex.mipmapCount);

                if (tex.isReadable)
                {
                    var bytes = tex.GetRawTextureData();
                    return bytes != null && bytes.Length == total ? new SourceMips(tex, layout, bytes) : null;
                }

                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || (tex.streamingMipmaps && tex.loadedMipmapLevel > 0))
                    return null;
                byte[] reference = TryReadRgba8Bytes(tex);
                if (reference == null) return null;
                // CopyTexture into CPU memory is not a documented guarantee for non-readable sources.
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var bytes = attempt == 0 ? TryAsyncReadback(tex, layout, total) : TryStagingCopy(tex, total);
                    if (bytes == null) continue;
                    var candidate = new SourceMips(tex, layout, bytes);
                    var mip0 = candidate.Decode(0);
                    if (mip0 != null && NativeBridge.BytesEqualExact(mip0, reference)) return candidate;
                }
                return null;
            }

            public byte[] Decode(int mip)
            {
                if (_decoded[mip] != null) return _decoded[mip];
                var blocks = new byte[Bytes(mip)];
                Buffer.BlockCopy(raw, offsets[mip], blocks, 0, blocks.Length);
                return _decoded[mip] = DecodeBlocks(blocks, Width(mip), Height(mip), tex.format, layout, tex.isDataSRGB);
            }
        }

        private static byte[] TryAsyncReadback(Texture2D tex, BlockLayout layout, int total)
        {
            try
            {
                if (!SystemInfo.supportsAsyncGPUReadback
                    || !SystemInfo.IsFormatSupported(tex.graphicsFormat, FormatUsage.ReadPixels))
                    return null;
                var bytes = new byte[total];
                int offset = 0;
                for (int m = 0; m < tex.mipmapCount; m++)
                {
                    var req = AsyncGPUReadback.Request(tex, m);
                    req.WaitForCompletion();
                    int expected = TexelMath.MipBytes(layout, tex.width, tex.height, m);
                    if (req.hasError) return null;
                    var data = req.GetData<byte>();
                    if (data.Length != expected) return null;
                    Unity.Collections.NativeArray<byte>.Copy(data, 0, bytes, offset, expected);
                    offset += expected;
                }
                return bytes;
            }
            catch { return null; }
        }

        private static byte[] TryStagingCopy(Texture2D tex, int total)
        {
            Texture2D staging = null;
            try
            {
                staging = new Texture2D(tex.width, tex.height, tex.format, tex.mipmapCount, !tex.isDataSRGB);
                Graphics.CopyTexture(tex, staging);
                var bytes = staging.GetRawTextureData();
                return bytes != null && bytes.Length == total ? bytes : null;
            }
            catch { return null; }
            finally { if (staging != null) UnityEngine.Object.DestroyImmediate(staging); }
        }

        private static byte[] DecodeBlocks(byte[] blocks, int w, int h, TextureFormat fmt, BlockLayout l, bool srgb)
        {
            int pw = TexelMath.BlocksAcross(w, l.W) * l.W, ph = TexelMath.BlocksAcross(h, l.H) * l.H;
            Texture2D staging = null;
            try
            {
                staging = new Texture2D(pw, ph, fmt, false, !srgb) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                staging.LoadRawTextureData(blocks);
                // A non-readable staging texture forces the hardware decoder that will sample the result.
                bool useGpu = l.W > 1 && SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null;
                staging.Apply(false, makeNoLongerReadable: useGpu);
                var padded = TryReadRgba8Bytes(staging);
                if (padded == null || (pw == w && ph == h)) return padded;
                var rgba = new byte[w * h * 4];
                for (int y = 0; y < h; y++) Buffer.BlockCopy(padded, y * pw * 4, rgba, y * w * 4, w * 4);
                return rgba;
            }
            catch { return null; }
            finally { if (staging != null) UnityEngine.Object.DestroyImmediate(staging); }
        }

        // Guards against an encoder fallback; only mips below the preserved range are ever encoded.
        private const int MaxTailEncodeError = 16;

        private static byte[] EncodeTailMip(byte[] rgba, int w, int h, TextureFormat fmt, BlockLayout l, bool srgb, ref int maxErr)
        {
            if (l.W == 1)
            {
                var o = new byte[w * h * l.Bytes];
                int[] order = fmt == TextureFormat.ARGB32 ? new[] { 3, 0, 1, 2 }
                    : fmt == TextureFormat.BGRA32 ? new[] { 2, 1, 0, 3 } : new[] { 0, 1, 2, 3 };
                for (int i = 0; i < w * h; i++)
                    for (int c = 0; c < l.Bytes; c++) o[i * l.Bytes + c] = rgba[i * 4 + order[c]];
                return o;
            }

            int pw = TexelMath.BlocksAcross(w, l.W) * l.W, ph = TexelMath.BlocksAcross(h, l.H) * l.H;
            var px = new Color32[pw * ph];
            for (int y = 0; y < ph; y++)
                for (int x = 0; x < pw; x++)
                {
                    int i = (Math.Min(y, h - 1) * w + Math.Min(x, w - 1)) * 4;
                    px[y * pw + x] = new Color32(rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
                }
            var temp = new Texture2D(pw, ph, TextureFormat.RGBA32, false, !srgb);
            try
            {
                temp.SetPixels32(px);
                temp.Apply(false, false);
                EditorUtility.CompressTexture(temp, NormalizeCompressTargetFormat(fmt), TextureCompressionQuality.Best);
                var blocks = temp.GetRawTextureData();
                if (NormalizeCompressTargetFormat(temp.format) != NormalizeCompressTargetFormat(fmt)
                    || blocks.Length != TexelMath.MipBytes(l, pw, ph, 0))
                    return null;
                var check = DecodeBlocks(blocks, w, h, fmt, l, srgb);
                if (check == null) return null;
                int err = 0;
                for (int i = 0; i < check.Length; i++) err = Math.Max(err, Math.Abs(check[i] - rgba[i]));
                maxErr = Math.Max(maxErr, err);
                return err <= MaxTailEncodeError ? blocks : null;
            }
            finally { UnityEngine.Object.DestroyImmediate(temp); }
        }

        private static Texture2D CreateFromRaw(
            Texture2D like, int w, int h, TextureFormat fmt, int mipCount, byte[] raw,
            TextureWrapMode wrapU, TextureWrapMode wrapV, string suffix)
        {
            var dst = new Texture2D(w, h, fmt, mipCount, !like.isDataSRGB)
            {
                name = like.name + suffix,
                wrapModeU = wrapU,
                wrapModeV = wrapV,
                filterMode = like.filterMode,
                anisoLevel = like.anisoLevel,
                mipMapBias = like.mipMapBias
            };
            dst.LoadRawTextureData(raw);
            dst.Apply(false, makeNoLongerReadable: false);
            PendingCpuRelease.Add(dst);
            return dst;
        }

        private const int MinPreservedMip = 2;

        private struct TransplantStats
        {
            public int preservedMip, mipCount, maxTailErr;
            public string Describe() => preservedMip >= mipCount - 1
                ? "all mips verbatim"
                : $"mips 0-{preservedMip} verbatim, {preservedMip + 1}-{mipCount - 1} resampled (maxErr={maxTailErr})";
        }

        /// <summary>Moves whole compressed blocks between textures without decoding them.</summary>
        /// <remarks>Mips too small to stay block-aligned are resampled from the same source mip.</remarks>
        private static bool TryBlockTransplantRegions(
            SourceMips src, List<BlockRegion> regions, int dstW, int dstH,
            TextureWrapMode wrapU, TextureWrapMode wrapV, string suffix, out Texture2D dst, out TransplantStats stats,
            byte[] sealColor = null, bool sealU = false, bool sealV = false, int maxKeep = int.MaxValue)
        {
            dst = null;
            stats = default;
            var tex = src.tex;
            var l = src.layout;
            int mipCount = tex.mipmapCount > 1 ? Math.Min(tex.mipmapCount, TexelMath.FullMipCount(dstW, dstH)) : 1;
            int keep = Math.Min(maxKeep, TexelMath.PreservedMip(regions, l, tex.width, tex.height, dstW, dstH, mipCount));
            if (keep < Math.Min(MinPreservedMip, mipCount - 1)) return false;
            stats.preservedMip = keep;
            stats.mipCount = mipCount;

            int cellW = l.W << keep, cellH = l.H << keep;
            int gridW = TexelMath.BlocksAcross(dstW, cellW), gridH = TexelMath.BlocksAcross(dstH, cellH);
            var owner = TexelMath.BuildOwnerGrid(regions, cellW, cellH, gridW, gridH);
            if (owner == null) return false;

            // Filling the gutter with true source surroundings keeps anisotropic footprints exact.
            var copies = new List<BlockRegion>(regions);
            foreach (int cell in TexelMath.FloodOwners(owner, gridW, gridH))
            {
                var r = regions[owner[cell]];
                int dx = cell % gridW * cellW, dy = cell / gridW * cellH;
                int sx = dx - r.DstX + r.SrcX, sy = dy - r.DstY + r.SrcY;
                if (sx >= 0 && sy >= 0 && sx + cellW <= tex.width && sy + cellH <= tex.height)
                    copies.Add(new BlockRegion(sx, sy, dx, dy, Math.Min(cellW, dstW - dx), Math.Min(cellH, dstH - dy)));
            }

            var raw = new byte[TexelMath.ChainBytes(l, dstW, dstH, mipCount)];
            int offset = 0;
            for (int m = 0; m < mipCount; m++)
            {
                int mw = TexelMath.MipDim(dstW, m), mh = TexelMath.MipDim(dstH, m);
                if (m <= keep)
                {
                    // Graphics.CopyTexture never fills CPU data for compressed regions, and builds serialize CPU data.
                    foreach (var r in copies)
                        TexelMath.CopyBlocks(src.raw, src.offsets[m], src.Width(m), src.Height(m), raw, offset, mw, r, m, l);
                }
                else
                {
                    var srcMip = src.Decode(m);
                    if (srcMip == null) return false;
                    var rgba = TexelMath.ComposeMip(
                        srcMip, src.Width(m), src.Height(m), tex.width, tex.height, mw, mh, dstW, dstH,
                        regions, owner, cellW, cellH, gridW, tex.isDataSRGB);
                    if (sealColor != null)
                    {
                        for (int y = 0; y < mh; y++)
                            for (int x = 0; x < mw; x++)
                                if ((sealU && (x == 0 || x == mw - 1)) || (sealV && (y == 0 || y == mh - 1)))
                                    Buffer.BlockCopy(sealColor, 0, rgba, (y * mw + x) * 4, 4);
                    }
                    var blocks = EncodeTailMip(rgba, mw, mh, tex.format, l, tex.isDataSRGB, ref stats.maxTailErr);
                    if (blocks == null) return false;
                    Buffer.BlockCopy(blocks, 0, raw, offset, blocks.Length);
                }
                offset += TexelMath.MipBytes(l, dstW, dstH, m);
            }
            dst = CreateFromRaw(tex, dstW, dstH, tex.format, mipCount, raw, wrapU, wrapV, suffix);
            return true;
        }

        /// <summary>Renderer slots that use one material.</summary>
        private sealed class MaterialUsage
        {
            public readonly List<(Renderer r, Mesh mesh, int slot)> users = new List<(Renderer, Mesh, int)>();
            public bool swapAnimated;
            private bool _loaded;
            private float[] _triUvs;

            /// <summary>Returns UV0 per triangle corner, or null when any user cannot be proven.</summary>
            public float[] GetTriangleUvs()
            {
                if (_loaded) return _triUvs;
                _loaded = true;
                var seen = new HashSet<(Mesh, int)>();
                var acc = new List<float>();
                var uvs = new List<Vector2>();
                foreach (var (_, mesh, slot) in users)
                {
                    if (mesh == null || mesh.subMeshCount == 0) return null;
                    int sub = Math.Min(slot, mesh.subMeshCount - 1);
                    if (!seen.Add((mesh, sub))) continue;
                    if (!mesh.isReadable || !AllSubmeshesAreTriangles(mesh) || !mesh.HasVertexAttribute(VertexAttribute.TexCoord0))
                        return null;
                    mesh.GetUVs(0, uvs);
                    if (uvs.Count != mesh.vertexCount) return null;
                    foreach (int vi in mesh.GetTriangles(sub))
                    {
                        Vector2 uv = uvs[vi];
                        if (!float.IsFinite(uv.x) || !float.IsFinite(uv.y)) return null;
                        acc.Add(uv.x);
                        acc.Add(uv.y);
                    }
                }
                return _triUvs = acc.ToArray();
            }
        }

        private sealed class TextureUsageScan
        {
            public readonly Dictionary<Material, MaterialUsage> mats = new Dictionary<Material, MaterialUsage>();
            public readonly Dictionary<Texture2D, List<(Material mat, string prop)>> refs = new Dictionary<Texture2D, List<(Material, string)>>();

            public TextureUsageScan(GameObject root, HashSet<string> matSwapAnimatedPaths)
            {
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    var shared = r.sharedMaterials;
                    if (shared == null) continue;
                    bool swapAnimated = IsPathOrHierarchyAnimated(
                        AnimationUtility.CalculateTransformPath(r.transform, root.transform), matSwapAnimatedPaths);
                    Mesh mesh = GetRendererMesh(r);
                    for (int s = 0; s < shared.Length; s++)
                    {
                        var mat = shared[s];
                        if (mat == null || mat.shader == null) continue;
                        if (!mats.TryGetValue(mat, out var usage))
                        {
                            mats[mat] = usage = new MaterialUsage();
                            foreach (string pn in TexturePropertyNames(mat))
                            {
                                if (!(mat.GetTexture(pn) is Texture2D t) || t == null) continue;
                                if (!refs.TryGetValue(t, out var list)) refs[t] = list = new List<(Material, string)>();
                                list.Add((mat, pn));
                            }
                        }
                        usage.swapAnimated |= swapAnimated;
                        usage.users.Add((r, mesh, s));
                    }
                }
            }

            public bool AnySwapAnimated(List<(Material mat, string prop)> list)
            {
                foreach (var (mat, _) in list) if (mats[mat].swapAnimated) return true;
                return false;
            }
        }

        private static IEnumerable<string> TexturePropertyNames(Material mat)
        {
            int pc = ShaderUtil.GetPropertyCount(mat.shader);
            for (int p = 0; p < pc; p++)
                if (ShaderUtil.GetPropertyType(mat.shader, p) == ShaderUtil.ShaderPropertyType.TexEnv)
                    yield return ShaderUtil.GetPropertyName(mat.shader, p);
        }

        /// <summary>Texture and ST edits collected per material and applied once on clones.</summary>
        private sealed class MaterialEdits
        {
            private readonly Dictionary<Material, List<(string prop, Texture2D tex, Vector4? st)>> _edits =
                new Dictionary<Material, List<(string, Texture2D, Vector4?)>>();

            public void Add(Material mat, string prop, Texture2D tex, Vector4? st = null)
            {
                if (!_edits.TryGetValue(mat, out var list)) _edits[mat] = list = new List<(string, Texture2D, Vector4?)>();
                list.Add((prop, tex, st));
            }

            public void Apply(TextureUsageScan scan)
            {
                foreach (var kv in _edits)
                {
                    var clone = UnityEngine.Object.Instantiate(kv.Key);
                    foreach (var (prop, tex, st) in kv.Value)
                    {
                        clone.SetTexture(prop, tex);
                        if (!st.HasValue) continue;
                        clone.SetTextureScale(prop, new Vector2(st.Value.x, st.Value.y));
                        clone.SetTextureOffset(prop, new Vector2(st.Value.z, st.Value.w));
                    }
                    ObjectRegistry.RegisterReplacedObject(kv.Key, clone);
                    foreach (var (r, _, slot) in scan.mats[kv.Key].users)
                    {
                        var shared = r.sharedMaterials;
                        if (slot >= shared.Length) continue;
                        shared[slot] = clone;
                        r.sharedMaterials = shared;
                    }
                }
            }
        }

        private enum LilSampler { Own, MainTex, GlobalRepeat }

        private enum LilUv { Raw, Main }

        private readonly struct LilTexRead
        {
            public readonly LilSampler sampler;
            public readonly LilUv uv;
            public readonly bool hasSt;
            public LilTexRead(LilSampler sampler, LilUv uv, bool hasSt) { this.sampler = sampler; this.uv = uv; this.hasSt = hasSt; }
        }

        // Transcribed from lil_common_frag.hlsl, lil_common_vert.hlsl and lil_common_macro.hlsl.
        // Properties read differently per variant (_SmoothnessTex, _OutlineVectorTex) are omitted on purpose.
        private static readonly Dictionary<string, LilTexRead> LilTexReads = new Dictionary<string, LilTexRead>
        {
            ["_MainTex"] = new LilTexRead(LilSampler.Own, LilUv.Main, false),
            ["_Main2ndTex"] = new LilTexRead(LilSampler.Own, LilUv.Raw, true),
            ["_Main3rdTex"] = new LilTexRead(LilSampler.Own, LilUv.Raw, true),
            ["_EmissionMap"] = new LilTexRead(LilSampler.Own, LilUv.Raw, true),
            ["_Emission2ndMap"] = new LilTexRead(LilSampler.Own, LilUv.Raw, true),
            ["_OutlineTex"] = new LilTexRead(LilSampler.Own, LilUv.Raw, true),
            ["_MainColorAdjustMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_Main2ndBlendMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_Main3rdBlendMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_ShadowColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_Shadow2ndColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_Shadow3rdColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_RimShadeMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_FurMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, false),
            ["_BumpMap"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_Bump2ndScaleMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_AnisotropyTangentMap"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_AnisotropyScaleMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_AnisotropyShiftNoiseMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_BacklightColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_MetallicGlossMap"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_ReflectionColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_RimColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_MatCapBlendMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_MatCap2ndBlendMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_MatCapBumpMap"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_MatCap2ndBumpMap"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_GlitterColorTex"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_AlphaMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_EmissionBlendMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_Emission2ndBlendMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Main, true),
            ["_DissolveMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Raw, true),
            ["_FurNoiseMask"] = new LilTexRead(LilSampler.MainTex, LilUv.Raw, true),
            ["_Bump2ndMap"] = new LilTexRead(LilSampler.GlobalRepeat, LilUv.Raw, true),
            ["_ShadowStrengthMask"] = new LilTexRead(LilSampler.GlobalRepeat, LilUv.Main, false),
            ["_ShadowBorderMask"] = new LilTexRead(LilSampler.GlobalRepeat, LilUv.Main, false),
            ["_ShadowBlurMask"] = new LilTexRead(LilSampler.GlobalRepeat, LilUv.Main, false),
            ["_OutlineWidthMask"] = new LilTexRead(LilSampler.GlobalRepeat, LilUv.Main, false),
            ["_ParallaxMap"] = new LilTexRead(LilSampler.GlobalRepeat, LilUv.Main, false),
        };

        private static bool IsLilToon(Material mat) => mat != null && mat.HasProperty("_lilToonVersion");

        private static float GetFloatOr0(Material mat, string prop) => mat.HasProperty(prop) ? mat.GetFloat(prop) : 0f;

        private static bool HasLilOutline(Material mat)
            => mat.shader.name.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) >= 0 || GetFloatOr0(mat, "_UseOutline") != 0f;

        private static bool IsAnimatedOrNonZero(Material mat, string prop, Dictionary<Material, HashSet<string>> matAnimProps)
            => IsPropAnimatedOnMaterial(mat, prop, matAnimProps) || GetFloatOr0(mat, prop) != 0f;

        /// <summary>Affine map from mesh UV0 to texture UV, plus the parallax excursion.</summary>
        private readonly struct UvReach
        {
            public readonly Vector2 scale, offset;
            public readonly double marginU, marginV;
            public UvReach(Vector2 scale, Vector2 offset, double marginU, double marginV)
            {
                this.scale = scale; this.offset = offset; this.marginU = marginU; this.marginV = marginV;
            }

            public (double lo, double hi) Range(float[] tris, bool axisU)
            {
                double lo = double.MaxValue, hi = double.MinValue;
                double s = axisU ? scale.x : scale.y, o = axisU ? offset.x : offset.y, m = axisU ? marginU : marginV;
                for (int i = axisU ? 0 : 1; i < tris.Length; i += 2)
                {
                    double t = tris[i] * s + o;
                    if (t < lo) lo = t;
                    if (t > hi) hi = t;
                }
                return (lo - m, hi + m);
            }
        }

        /// <summary>Resolves how a lilToon material maps UV0 onto a texture, if provable.</summary>
        private static bool TryGetUvReach(
            Material mat, string prop, Dictionary<Material, HashSet<string>> matAnimProps, out UvReach reach)
        {
            reach = default;
            if (!IsLilToon(mat) || !LilTexReads.TryGetValue(prop, out var read)) return false;
            if (IsPropAnimatedOnMaterial(mat, prop + "_ST", matAnimProps)
                || IsPropAnimatedOnMaterial(mat, prop + "_ScrollRotate", matAnimProps)
                || IsPropAnimatedOnMaterial(mat, prop + "_UVMode", matAnimProps)
                || HasUnsupportedLilToonUvTransform(mat, prop)
                || IsAnimatedOrNonZero(mat, "_ShiftBackfaceUV", matAnimProps))
                return false;

            Vector2 mainSc = mat.GetTextureScale("_MainTex"), mainOf = mat.GetTextureOffset("_MainTex");
            bool mainIsUnit = mainSc == Vector2.one && mainOf == Vector2.zero;
            if (read.uv == LilUv.Main
                && (IsPropAnimatedOnMaterial(mat, "_MainTex_ST", matAnimProps)
                    || IsPropAnimatedOnMaterial(mat, "_MainTex_ScrollRotate", matAnimProps)
                    || HasUnsupportedLilToonUvTransform(mat, "_MainTex")))
                return false;
            // Emission masks switch between uv0 and uvMain by variant, so both must coincide.
            if (!mainIsUnit && (prop == "_EmissionBlendMask" || prop == "_Emission2ndBlendMask")) return false;
            // The outline pass reads _AlphaMask through _OutlineTex_ST.
            if (prop == "_AlphaMask" && HasLilOutline(mat)
                && (!mainIsUnit || !mat.HasProperty("_OutlineTex")
                    || mat.GetTextureScale("_OutlineTex") != Vector2.one || mat.GetTextureOffset("_OutlineTex") != Vector2.zero
                    || HasUnsupportedLilToonUvTransform(mat, "_OutlineTex")
                    || IsPropAnimatedOnMaterial(mat, "_OutlineTex_ST", matAnimProps)
                    || IsPropAnimatedOnMaterial(mat, "_OutlineTex_ScrollRotate", matAnimProps)))
                return false;

            Vector2 sc = read.uv == LilUv.Main ? mainSc : Vector2.one, of = read.uv == LilUv.Main ? mainOf : Vector2.zero;
            Vector2 propSc = read.hasSt ? mat.GetTextureScale(prop) : Vector2.one;
            Vector2 propOf = read.hasSt ? mat.GetTextureOffset(prop) : Vector2.zero;

            double margin = 0;
            bool animatedParallax = IsPropAnimatedOnMaterial(mat, "_UseParallax", matAnimProps);
            if (animatedParallax || GetFloatOr0(mat, "_UseParallax") > 0.5f)
            {
                // Backfaces reach the V.z = -0.5 pole of lilParallax, where the shift is unbounded.
                if (GetFloatOr0(mat, "_Cull") != 2f
                    || IsPropAnimatedOnMaterial(mat, "_Cull", matAnimProps)
                    || IsPropAnimatedOnMaterial(mat, "_Parallax", matAnimProps)
                    || IsPropAnimatedOnMaterial(mat, "_ParallaxOffset", matAnimProps))
                    return false;
                double scale = Math.Abs(GetFloatOr0(mat, "_Parallax")), bias = GetFloatOr0(mat, "_ParallaxOffset");
                double simple = 4.0 * Math.Max(Math.Abs(bias), Math.Abs(1.0 - bias));
                double pom = (Math.Abs(1.0 - bias) + 2.0) * Math.Max(1.0, Math.Max(Math.Abs(mainSc.x), Math.Abs(mainSc.y)));
                margin = scale * Math.Max(simple, pom);
            }

            reach = new UvReach(
                new Vector2(sc.x * propSc.x, sc.y * propSc.y),
                new Vector2(of.x * propSc.x + propOf.x, of.y * propSc.y + propOf.y),
                margin * Math.Abs(propSc.x), margin * Math.Abs(propSc.y));
            return true;
        }

        private static TexelAddress ToAddress(bool repeat) => repeat ? TexelAddress.Repeat : TexelAddress.Clamp;

        private static bool MarkReachable(
            float[] tris, UvReach reach, int w, int h, bool repeatU, bool repeatV, byte[] mask)
            => TexelMath.RasterizeReachable(
                tris, w, h, reach.scale.x * (double)w, reach.scale.y * (double)h, reach.offset.x * (double)w, reach.offset.y * (double)h,
                2.0 + reach.marginU * w, 2.0 + reach.marginV * h, ToAddress(repeatU), ToAddress(repeatV), mask);

        private sealed class RepackIsland
        {
            // Exact pixel extents on the group's (maxW, maxH) canvas.
            public double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            public int x0, y0, x1, y1;
            public bool atLoX, atLoY, atHiX, atHiY;
            public double deltaX, deltaY;
            public byte[] tiles;
            public readonly List<float> triUvs = new List<float>();
            public readonly Dictionary<Mesh, HashSet<int>> meshVerts = new Dictionary<Mesh, HashSet<int>>();
            public readonly HashSet<Material> tiledMats = new HashSet<Material>();

            public RepackIsland Clone()
            {
                var c = new RepackIsland { minX = minX, minY = minY, maxX = maxX, maxY = maxY };
                c.Absorb(this);
                return c;
            }

            public void Absorb(RepackIsland o)
            {
                minX = Math.Min(minX, o.minX); minY = Math.Min(minY, o.minY);
                maxX = Math.Max(maxX, o.maxX); maxY = Math.Max(maxY, o.maxY);
                atLoX |= o.atLoX; atLoY |= o.atLoY; atHiX |= o.atHiX; atHiY |= o.atHiY;
                triUvs.AddRange(o.triUvs);
                tiledMats.UnionWith(o.tiledMats);
                foreach (var kv in o.meshVerts)
                {
                    if (!meshVerts.TryGetValue(kv.Key, out var set)) meshVerts[kv.Key] = set = new HashSet<int>();
                    set.UnionWith(kv.Value);
                }
            }
        }

        private sealed class RepackPlan
        {
            public List<RepackIsland> islands;
            public readonly List<BlockRegion> regions = new List<BlockRegion>();
            public int newW, newH;
            public string kind;
        }

        /// <summary>Computes the grid that keeps whole blocks through `preserve` mips.</summary>
        /// <remarks>`need` is the texel reach of bilinear filtering at the last preserved mip.</remarks>
        private static bool TryGetBlockSnap(
            IEnumerable<Texture2D> textures, int maxW, int maxH, int preserve, out int snap, out int need)
        {
            snap = 4;
            need = 8;
            foreach (var t in textures)
            {
                if (!TryGetBlockLayout(t.format, out var l) || maxW % t.width != 0 || maxH % t.height != 0) return false;
                int k = Math.Min(preserve, t.mipmapCount - 1), rx = maxW / t.width, ry = maxH / t.height;
                snap = Lcm(snap, Lcm((l.W << k) * rx, (l.H << k) * ry));
                need = Math.Max(need, Math.Max(rx, ry) << k);
                if (snap > 256 || snap * 2 > Math.Min(maxW, maxH)) return false;
            }
            return true;
        }

        private static bool SharesTiledMaterial(RepackIsland a, RepackIsland b)
            => a.tiledMats.Count > 0 && b.tiledMats.Count > 0 && a.tiledMats.Overlaps(b.tiledMats);

        private static void MergeIslandsWhere(
            List<RepackIsland> islands, Func<RepackIsland, RepackIsland, bool> related, Action<RepackIsland, RepackIsland> merge)
        {
            for (int i = 0; i < islands.Count; i++)
            {
                for (int j = i + 1; j < islands.Count; j++)
                {
                    if (!related(islands[i], islands[j])) continue;
                    merge(islands[i], islands[j]);
                    islands.RemoveAt(j);
                    // The grown island can now touch any other, so rescan from the start.
                    i = -1;
                    break;
                }
            }
        }

        private static RepackPlan PlanIslandRects(
            List<RepackIsland> raw, int maxW, int maxH, int snap, int need, bool edgeClamps)
        {
            var islands = raw.ConvertAll(r => r.Clone());
            foreach (var isl in islands)
            {
                isl.atLoX = isl.minX < need; isl.atHiX = isl.maxX > maxW - need;
                isl.atLoY = isl.minY < need; isl.atHiY = isl.maxY > maxH - need;
                if (!edgeClamps && (isl.atLoX || isl.atHiX || isl.atLoY || isl.atHiY)) return null;
                isl.x0 = (int)Math.Floor(Math.Max(0, isl.minX - need) / snap) * snap;
                isl.y0 = (int)Math.Floor(Math.Max(0, isl.minY - need) / snap) * snap;
                isl.x1 = (int)Math.Ceiling(Math.Min(maxW, isl.maxX + need) / snap) * snap;
                isl.y1 = (int)Math.Ceiling(Math.Min(maxH, isl.maxY + need) / snap) * snap;
                if (isl.x1 > maxW || isl.y1 > maxH) return null;
            }
            MergeIslandsWhere(
                islands,
                (a, b) => (a.x0 < b.x1 && b.x0 < a.x1 && a.y0 < b.y1 && b.y0 < a.y1) || SharesTiledMaterial(a, b),
                (a, b) =>
                {
                    a.x0 = Math.Min(a.x0, b.x0); a.y0 = Math.Min(a.y0, b.y0);
                    a.x1 = Math.Max(a.x1, b.x1); a.y1 = Math.Max(a.y1, b.y1);
                    a.Absorb(b);
                });

            var widths = islands.ConvertAll(i => i.x1 - i.x0).ToArray();
            var heights = islands.ConvertAll(i => i.y1 - i.y0).ToArray();
            if (!NativeBridge.TryPackRectsPot(widths, heights, maxW, maxH, snap, Math.Max(8, snap), out var px, out var py, out int newW, out int newH))
                return null;

            var plan = new RepackPlan { islands = islands, newW = newW, newH = newH, kind = "rects" };
            for (int i = 0; i < islands.Count; i++)
            {
                var isl = islands[i];
                // Clamped borders survive only when they land on the same canvas border.
                if ((isl.atLoX && px[i] != 0) || (isl.atLoY && py[i] != 0)
                    || (isl.atHiX && px[i] + widths[i] != newW) || (isl.atHiY && py[i] + heights[i] != newH))
                    return null;
                isl.deltaX = px[i] - isl.x0;
                isl.deltaY = py[i] - isl.y0;
                plan.regions.Add(new BlockRegion(isl.x0, isl.y0, px[i], py[i], widths[i], heights[i]));
            }
            return plan;
        }

        /// <summary>Packs occupied tiles instead of boxes so concave islands can interlock.</summary>
        private static RepackPlan PlanIslandTiles(List<RepackIsland> raw, int maxW, int maxH, int tile, int need)
        {
            if (maxW % tile != 0 || maxH % tile != 0) return null;
            int gridW = maxW / tile, gridH = maxH / tile;
            double grow = Math.Max(need, tile / 2);
            var islands = raw.ConvertAll(r => r.Clone());
            foreach (var isl in islands)
            {
                if (isl.minX < need || isl.minY < need || isl.maxX > maxW - need || isl.maxY > maxH - need) return null;
                isl.x0 = Math.Max(0, (int)Math.Floor((isl.minX - grow) / tile));
                isl.y0 = Math.Max(0, (int)Math.Floor((isl.minY - grow) / tile));
                isl.x1 = Math.Min(gridW, (int)Math.Floor((isl.maxX + grow) / tile) + 1);
                isl.y1 = Math.Min(gridH, (int)Math.Floor((isl.maxY + grow) / tile) + 1);
                int w = isl.x1 - isl.x0, h = isl.y1 - isl.y0;
                isl.tiles = new byte[w * h];
                if (!TexelMath.RasterizeReachable(
                        isl.triUvs.ToArray(), w, h, gridW, gridH, -isl.x0, -isl.y0, grow / tile, grow / tile,
                        TexelAddress.Discard, TexelAddress.Discard, isl.tiles))
                    return null;
            }
            // Stacked islands move together; lightly touching ones may duplicate a shared tile instead.
            MergeIslandsWhere(islands, (a, b) => SharesTiledMaterial(a, b) || SharesMostTiles(a, b), MergeTiles);

            var masks = islands.ConvertAll(i => new NativeBridge.TileMask(i.x1 - i.x0, i.y1 - i.y0, i.tiles));
            if (!NativeBridge.PackTileMasksPot(masks, tile, maxW, maxH, 1, out var px, out var py, out int newW, out int newH))
                return null;

            var plan = new RepackPlan { islands = islands, newW = newW, newH = newH, kind = "tile masks" };
            for (int i = 0; i < islands.Count; i++)
            {
                var isl = islands[i];
                int w = isl.x1 - isl.x0;
                isl.deltaX = (double)(px[i] - isl.x0) * tile;
                isl.deltaY = (double)(py[i] - isl.y0) * tile;
                for (int y = 0; y < isl.y1 - isl.y0; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (isl.tiles[y * w + x] == 0) continue;
                        int run = 1;
                        while (x + run < w && isl.tiles[y * w + x + run] != 0) run++;
                        plan.regions.Add(new BlockRegion(
                            (isl.x0 + x) * tile, (isl.y0 + y) * tile, (px[i] + x) * tile, (py[i] + y) * tile, run * tile, tile));
                        x += run;
                    }
                }
            }
            return plan;
        }

        private static bool SharesMostTiles(RepackIsland a, RepackIsland b)
        {
            int x0 = Math.Max(a.x0, b.x0), x1 = Math.Min(a.x1, b.x1), y0 = Math.Max(a.y0, b.y0), y1 = Math.Min(a.y1, b.y1);
            if (x0 >= x1 || y0 >= y1) return false;
            int shared = 0, countA = 0, countB = 0;
            foreach (byte t in a.tiles) countA += t;
            foreach (byte t in b.tiles) countB += t;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    shared += a.tiles[(y - a.y0) * (a.x1 - a.x0) + x - a.x0] & b.tiles[(y - b.y0) * (b.x1 - b.x0) + x - b.x0];
            return shared * 2 >= Math.Min(countA, countB) && shared > 0;
        }

        private static void MergeTiles(RepackIsland a, RepackIsland b)
        {
            int x0 = Math.Min(a.x0, b.x0), x1 = Math.Max(a.x1, b.x1), y0 = Math.Min(a.y0, b.y0), y1 = Math.Max(a.y1, b.y1);
            var tiles = new byte[(x1 - x0) * (y1 - y0)];
            foreach (var s in new[] { a, b })
                for (int y = s.y0; y < s.y1; y++)
                    for (int x = s.x0; x < s.x1; x++)
                        tiles[(y - y0) * (x1 - x0) + x - x0] |= s.tiles[(y - s.y0) * (s.x1 - s.x0) + x - s.x0];
            a.x0 = x0; a.x1 = x1; a.y0 = y0; a.y1 = y1;
            a.tiles = tiles;
            a.Absorb(b);
        }

        private static readonly int[] PreserveLevels = { 3, 2 };

        private static RepackPlan PlanRepack(
            List<RepackIsland> raw, IEnumerable<Texture2D> textures, int maxW, int maxH, bool edgeClamps)
        {
            foreach (bool useTiles in new[] { false, true })
                foreach (int preserve in PreserveLevels)
                {
                    if (!TryGetBlockSnap(textures, maxW, maxH, preserve, out int snap, out int need)) continue;
                    var plan = useTiles
                        ? PlanIslandTiles(raw, maxW, maxH, snap, need)
                        : PlanIslandRects(raw, maxW, maxH, snap, need, edgeClamps);
                    if (plan != null) return plan;
                }
            return null;
        }

        /// <summary>Checks whether other texture reads depend on the wrap mode of _MainTex.</summary>
        private static bool SharesMainSampler(Material mat, int tiledPropCount)
            => IsLilToon(mat) && (tiledPropCount > 0 || mat.HasProperty("_TriMask"));

        /// <summary>Collects the materials drawn on each submesh across all renderers.</summary>
        private static Dictionary<(Mesh, int), HashSet<Material>> CollectSubmeshMaterials(GameObject root)
        {
            var map = new Dictionary<(Mesh, int), HashSet<Material>>();
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                var mesh = r != null ? GetRendererMesh(r) : null;
                var mats = r != null ? r.sharedMaterials : null;
                if (mesh == null || mesh.subMeshCount == 0 || mats == null) continue;
                for (int s = 0; s < mats.Length; s++)
                {
                    if (mats[s] == null) continue;
                    var key = (mesh, Math.Min(s, mesh.subMeshCount - 1));
                    if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<Material>();
                    set.Add(mats[s]);
                }
            }
            return map;
        }

        /// <summary>Checks that every listed texture is sampled with Clamp on both axes.</summary>
        private static bool SamplesClampAtEdges(Material mat, IEnumerable<(string prop, Texture2D tex)> props)
        {
            foreach (var (prop, tex) in props)
            {
                var sampler = tex;
                if (IsLilToon(mat) && (!TryGetSamplerSource(mat, prop, tex, out sampler, out _) || sampler == null)) return false;
                if (sampler.wrapModeU != TextureWrapMode.Clamp || sampler.wrapModeV != TextureWrapMode.Clamp) return false;
            }
            return true;
        }

        private static bool IsUniformTinyTexture(Texture2D t, Dictionary<Texture2D, bool> cache)
        {
            if (t == null || t.width > 4 || t.height > 4) return false;
            if (cache.TryGetValue(t, out bool cached)) return cached;
            var bytes = TryReadRgba8Bytes(t);
            bool uni = bytes != null && NativeBridge.IsUniformRgba8(bytes, t.width * t.height, new byte[4]);
            cache[t] = uni;
            return uni;
        }

        /// <summary>
        /// Connected-component 1:1 texel UV island repacker (translation-only, zero rotation/scaling).
        /// Islands sit on a grid that keeps whole compressed blocks intact, are packed as boxes or as
        /// occupied-tile masks, and move by block transplant. Commits only on strict net VRAM reduction.
        /// </summary>
        internal static void RepackUnusedUvIslandsLossless(
            GameObject root, HashSet<string> matSwapAnimatedPaths, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = BuildAnimatedPropsPerMaterial(root, animatedMatPropsByPath);
            var tinyUniformCache = new Dictionary<Texture2D, bool>();
            var texToMats = new Dictionary<Texture2D, HashSet<Material>>();
            var matToTex = new Dictionary<Material, HashSet<Texture2D>>();
            var matUsers = new Dictionary<Material, List<(Renderer r, Mesh mesh, int matSlot, int effSub)>>();
            var blockedMats = new HashSet<Material>();
            var submeshMats = CollectSubmeshMaterials(root);

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.sharedMaterials == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                bool isBlocked = IsPathOrHierarchyAnimated(relPath, matSwapAnimatedPaths) || r.GetComponent<Cloth>() != null;
                Mesh mesh = GetRendererMesh(r);
                bool meshValid = mesh != null && mesh.isReadable && AllSubmeshesAreTriangles(mesh)
                    && mesh.HasVertexAttribute(VertexAttribute.TexCoord0)
                    && mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) == 2;

                for (int s = 0; s < r.sharedMaterials.Length; s++)
                {
                    var mat = r.sharedMaterials[s];
                    if (mat == null || mat.shader == null) continue;
                    if (isBlocked || !meshValid) blockedMats.Add(mat);

                    if (meshValid)
                    {
                        int effSub = Math.Min(s, mesh.subMeshCount - 1);
                        if (!matUsers.TryGetValue(mat, out var ulist)) { ulist = new List<(Renderer, Mesh, int, int)>(); matUsers[mat] = ulist; }
                        ulist.Add((r, mesh, s, effSub));
                    }

                    int pc = ShaderUtil.GetPropertyCount(mat.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pn = ShaderUtil.GetPropertyName(mat.shader, p);
                        if (IsNonUv0UtilityTextureProp(pn)) continue;
                        var t = mat.GetTexture(pn) as Texture2D;
                        if (t == null || IsUniformTinyTexture(t, tinyUniformCache)) continue;
                        if (!texToMats.TryGetValue(t, out var mset)) { mset = new HashSet<Material>(); texToMats[t] = mset; }
                        mset.Add(mat);
                        if (!matToTex.TryGetValue(mat, out var tset)) { tset = new HashSet<Texture2D>(); matToTex[mat] = tset; }
                        tset.Add(t);
                    }
                }
            }

            // Build connected components of materials sharing any LARGE (>=1024) UV0 texture.
            int committedGroups = 0;
            long totalBefore = 0, totalAfter = 0;
            // Small shared helper masks (<=512) are cloned per-component if needed and accounted for
            // in the net GPU VRAM gate (origExclusiveFreedGpuBytes vs newAddedGpuBytes).
            var visitedMats = new HashSet<Material>();
            var clonedMeshes = new Dictionary<Mesh, Mesh>();
            var committedMeshSubs = new HashSet<(Mesh, int)>();

            foreach (var startMat in matUsers.Keys)
            {
                if (!visitedMats.Add(startMat)) continue;
                var compMats = new List<Material>();
                var compMatSet = new HashSet<Material>();
                var queue = new Queue<Material>();
                queue.Enqueue(startMat);
                while (queue.Count > 0)
                {
                    var m = queue.Dequeue();
                    compMats.Add(m);
                    compMatSet.Add(m);
                    if (matToTex.TryGetValue(m, out var tset))
                    {
                        foreach (var t in tset)
                        {
                            if (t.width < 1024 && t.height < 1024) continue;
                            if (!texToMats.TryGetValue(t, out var neighbors)) continue;
                            foreach (var nm in neighbors)
                                if (visitedMats.Add(nm)) queue.Enqueue(nm);
                        }
                    }
                }

                var repackedMap = new Dictionary<Texture2D, Texture2D>();
                bool committed = false;
                try
                {
                    bool compEligible = true;
                    var groupTextures = new HashSet<Texture2D>();
                    var matCropProps = new Dictionary<Material, List<(string prop, Texture2D tex)>>();
                    var matTiledProps = new Dictionary<Material, List<(string prop, Vector2 sc, Vector2 of)>>();
                    int maxW = 0, maxH = 0;

                    foreach (var mat in compMats)
                    {
                        if (blockedMats.Contains(mat) || !matUsers.ContainsKey(mat) || !IsVerifiedUvRemapShader(mat)
                            || BlocksUv0Rewrite(mat, matAnimProps))
                        {
                            compEligible = false;
                            break;
                        }

                        var cProps = new List<(string prop, Texture2D tex)>();
                        var tProps = new List<(string prop, Vector2 sc, Vector2 of)>();
                        int pc = ShaderUtil.GetPropertyCount(mat.shader);
                        for (int p = 0; p < pc; p++)
                        {
                            string pn = ShaderUtil.GetPropertyName(mat.shader, p);
                            if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                            if (IsNonUv0UtilityTextureProp(pn)) continue;
                            var t = mat.GetTexture(pn) as Texture2D;
                            if (t == null || IsUniformTinyTexture(t, tinyUniformCache)) continue;
                            if (IsPropAnimatedOnMaterial(mat, pn, matAnimProps)
                                || IsPropAnimatedOnMaterial(mat, pn + "_ST", matAnimProps)
                                || IsPropAnimatedOnMaterial(mat, pn + "_ScrollRotate", matAnimProps)
                                || HasUnsupportedLilToonUvTransform(mat, pn))
                            {
                                compEligible = false;
                                break;
                            }

                            var sc = mat.GetTextureScale(pn);
                            var of = mat.GetTextureOffset(pn);
                            if (sc != Vector2.one || of != Vector2.zero)
                            {
                                if (IsLilToon(mat) && (pn == "_BumpMap" || pn == "_Bump2ndMap"))
                                    tProps.Add((pn, sc, of));
                                else { compEligible = false; break; }
                                continue;
                            }

                            var impType = GetTextureImporterType(t);
                            if (IsBuiltInUnityAsset(t) || !TryGetBlockLayout(t.format, out _)
                                || (impType != TextureImporterType.Default && impType != TextureImporterType.NormalMap)
                                || !Mathf.IsPowerOfTwo(t.width) || !Mathf.IsPowerOfTwo(t.height))
                            {
                                compEligible = false;
                                break;
                            }
                            cProps.Add((pn, t));
                            groupTextures.Add(t);
                            if (t.width > maxW) maxW = t.width;
                            if (t.height > maxH) maxH = t.height;
                        }
                        if (!compEligible) break;
                        matCropProps[mat] = cProps;
                        matTiledProps[mat] = tProps;
                    }

                    if (!compEligible || groupTextures.Count == 0 || (maxW < 256 && maxH < 256)) continue;

                    // Gather all (mesh, submesh) pairs in this component and verify disjointness from external submeshes.
                    var compMeshSubs = new Dictionary<Mesh, HashSet<int>>();
                    var meshUvsCache = new Dictionary<Mesh, List<Vector2>>();
                    foreach (var mat in compMats)
                    {
                        foreach (var (_, origMesh, _, effSub) in matUsers[mat])
                        {
                            // A renderer keeping another material on this submesh would inherit the moved UVs.
                            if (committedMeshSubs.Contains((origMesh, effSub))
                                || !submeshMats[(origMesh, effSub)].IsSubsetOf(compMatSet)) { compEligible = false; break; }
                            if (!compMeshSubs.TryGetValue(origMesh, out var sset)) { sset = new HashSet<int>(); compMeshSubs[origMesh] = sset; }
                            sset.Add(effSub);
                        }
                        if (!compEligible) break;
                    }
                    if (!compEligible) continue;

                    bool edgeClamps = true;
                    foreach (var mat in compMats) edgeClamps &= SamplesClampAtEdges(mat, matCropProps[mat]);
                    float slack = edgeClamps ? 1e-3f : 0f;
                    float minValidU = -slack, maxValidU = 1f + slack, minValidV = -slack, maxValidV = 1f + slack;

                    foreach (var mkv in compMeshSubs)
                    {
                        Mesh origMesh = mkv.Key;
                        Mesh workMesh = clonedMeshes.TryGetValue(origMesh, out var cm) ? cm : origMesh;
                        var uvs = new List<Vector2>();
                        workMesh.GetUVs(0, uvs);
                        if (uvs.Count != workMesh.vertexCount) { compEligible = false; break; }
                        meshUvsCache[origMesh] = uvs;

                        var compVerts = new HashSet<int>();
                        foreach (int sub in mkv.Value)
                        {
                            var tris = workMesh.GetTriangles(sub);
                            for (int i = 0; i < tris.Length; i++)
                            {
                                int vi = tris[i];
                                compVerts.Add(vi);
                                Vector2 uv = uvs[vi];
                                if (float.IsNaN(uv.x) || float.IsNaN(uv.y)
                                    || uv.x < minValidU || uv.x > maxValidU
                                    || uv.y < minValidV || uv.y > maxValidV)
                                {
                                    compEligible = false;
                                    break;
                                }
                            }
                            if (!compEligible) break;
                        }
                        if (!compEligible) break;

                        for (int otherSub = 0; otherSub < workMesh.subMeshCount; otherSub++)
                        {
                            if (mkv.Value.Contains(otherSub)) continue;
                            var oTris = workMesh.GetTriangles(otherSub);
                            for (int i = 0; i < oTris.Length; i++)
                            {
                                if (compVerts.Contains(oTris[i])) { compEligible = false; break; }
                            }
                            if (!compEligible) break;
                        }
                        if (!compEligible) break;
                    }
                    if (!compEligible) continue;

                    // Union-Find per mesh across all submeshes in this component to extract UV-connected islands.
                    var islands = new List<RepackIsland>();

                    foreach (var mkv in compMeshSubs)
                    {
                        Mesh origMesh = mkv.Key;
                        Mesh workMesh = clonedMeshes.TryGetValue(origMesh, out var cm) ? cm : origMesh;
                        var uvs = meshUvsCache[origMesh];
                        int vCount = workMesh.vertexCount;
                        var parent = new int[vCount];
                        var active = new bool[vCount];
                        for (int i = 0; i < vCount; i++) parent[i] = i;

                        int Find(int a)
                        {
                            while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; }
                            return a;
                        }
                        void Union(int a, int b)
                        {
                            int ra = Find(a), rb = Find(b);
                            if (ra != rb) parent[ra] = rb;
                        }

                        var subToTiledMats = new Dictionary<int, List<Material>>();
                        foreach (var mat in compMats)
                        {
                            bool hasTiled = matTiledProps[mat].Count > 0;
                            int tiledFirstV = -1;
                            foreach (var (_, m, _, effSub) in matUsers[mat])
                            {
                                if (m != origMesh) continue;
                                var tris = workMesh.GetTriangles(effSub);
                                for (int i = 0; i < tris.Length; i += 3)
                                {
                                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                                    active[a] = active[b] = active[c] = true;
                                    Union(a, b);
                                    Union(b, c);
                                    if (hasTiled)
                                    {
                                        if (tiledFirstV < 0) tiledFirstV = a;
                                        else Union(tiledFirstV, a);
                                    }
                                }
                                if (hasTiled && tris.Length > 0)
                                {
                                    if (!subToTiledMats.TryGetValue(effSub, out var mlist)) { mlist = new List<Material>(); subToTiledMats[effSub] = mlist; }
                                    if (!mlist.Contains(mat)) mlist.Add(mat);
                                }
                            }
                        }

                        var rootToIsland = new Dictionary<int, RepackIsland>();
                        for (int v = 0; v < vCount; v++)
                        {
                            if (!active[v]) continue;
                            int rv = Find(v);
                            if (!rootToIsland.TryGetValue(rv, out var isl))
                            {
                                isl = new RepackIsland();
                                isl.meshVerts[origMesh] = new HashSet<int>();
                                rootToIsland[rv] = isl;
                                islands.Add(isl);
                            }
                            isl.meshVerts[origMesh].Add(v);
                            Vector2 uv = uvs[v];
                            isl.minX = Math.Min(isl.minX, (double)uv.x * maxW);
                            isl.maxX = Math.Max(isl.maxX, (double)uv.x * maxW);
                            isl.minY = Math.Min(isl.minY, (double)uv.y * maxH);
                            isl.maxY = Math.Max(isl.maxY, (double)uv.y * maxH);
                        }

                        foreach (int sub in mkv.Value)
                        {
                            foreach (int vi in workMesh.GetTriangles(sub))
                            {
                                var triUvs = rootToIsland[Find(vi)].triUvs;
                                triUvs.Add(uvs[vi].x);
                                triUvs.Add(uvs[vi].y);
                            }
                        }

                        foreach (var stkv in subToTiledMats)
                        {
                            var tris = workMesh.GetTriangles(stkv.Key);
                            if (tris.Length > 0 && rootToIsland.TryGetValue(Find(tris[0]), out var isl))
                            {
                                foreach (var tm in stkv.Value) isl.tiledMats.Add(tm);
                            }
                        }
                    }

                    if (islands.Count == 0) continue;

                    var plan = PlanRepack(islands, groupTextures, maxW, maxH, edgeClamps);
                    if (plan == null) continue;
                    islands = plan.islands;
                    int newMaxW = plan.newW, newMaxH = plan.newH;

                    long origExclusiveFreedGpuBytes = 0, newGpuBytes = 0;
                    bool texOk = true;
                    string detail = null;
                    // Tiled maps read sampler_MainTex, so their address mode must survive the repack.
                    bool keepWrap = compMats.Exists(m => SharesMainSampler(m, matTiledProps[m].Count));

                    foreach (var t in groupTextures)
                    {
                        int rx = maxW / t.width, ry = maxH / t.height;
                        int tNewW = newMaxW / rx, tNewH = newMaxH / ry;
                        var src = tNewW < 16 || tNewH < 16 ? null : SourceMips.TryOpen(t);
                        if (src == null) { texOk = false; break; }

                        var regions = plan.regions.ConvertAll(
                            r => new BlockRegion(r.SrcX / rx, r.SrcY / ry, r.DstX / rx, r.DstY / ry, r.W / rx, r.H / ry));
                        if (!TryBlockTransplantRegions(
                                src, regions, tNewW, tNewH, keepWrap ? t.wrapModeU : TextureWrapMode.Clamp,
                                keepWrap ? t.wrapModeV : TextureWrapMode.Clamp,
                                $"_Repack_{tNewW}x{tNewH}", out var repacked, out var stats))
                        {
                            texOk = false;
                            break;
                        }
                        detail = detail ?? stats.Describe();

                        bool ownedExclusivelyByComp = texToMats.TryGetValue(t, out var allOwners)
                            && allOwners.IsSubsetOf(compMatSet);
                        if (ownedExclusivelyByComp) origExclusiveFreedGpuBytes += EstimateGpuTextureBytes(t);
                        newGpuBytes += EstimateGpuTextureBytes(repacked);
                        repackedMap[t] = repacked;
                    }

                    if (!texOk || newGpuBytes >= origExclusiveFreedGpuBytes)
                    {
                        foreach (var rt in repackedMap.Values) UnityEngine.Object.DestroyImmediate(rt);
                        continue;
                    }

                    // Commit: shift UV0 on cloned meshes per island (each vertex moved exactly once).
                    foreach (var mkv in compMeshSubs)
                    {
                        Mesh origMesh = mkv.Key;
                        if (!clonedMeshes.TryGetValue(origMesh, out var mClone))
                        {
                            mClone = UnityEngine.Object.Instantiate(origMesh);
                            ObjectRegistry.RegisterReplacedObject(origMesh, mClone);
                            clonedMeshes[origMesh] = mClone;
                        }
                        foreach (int sub in mkv.Value) committedMeshSubs.Add((origMesh, sub));
                        var uvs = new List<Vector2>();
                        mClone.GetUVs(0, uvs);
                        var moved = new bool[uvs.Count];
                        foreach (var isl in islands)
                        {
                            if (!isl.meshVerts.TryGetValue(origMesh, out var vset)) continue;
                            double deltaX = isl.deltaX, deltaY = isl.deltaY;
                            foreach (int vi in vset)
                            {
                                if (moved[vi]) continue;
                                moved[vi] = true;
                                Vector2 uv = uvs[vi];
                                double nu = (uv.x * maxW + deltaX) / newMaxW;
                                double nv = (uv.y * maxH + deltaY) / newMaxH;
                                uvs[vi] = new Vector2((float)nu, (float)nv);
                            }
                        }
                        mClone.SetUVs(0, uvs);
                    }

                    // Clone materials, assign repacked textures + exact inverse tiled _BumpMap ST, update renderers.
                    var matClones = new Dictionary<Material, Material>();
                    foreach (var mat in compMats)
                    {
                        var clone = UnityEngine.Object.Instantiate(mat);
                        foreach (var (pn, t) in matCropProps[mat])
                            clone.SetTexture(pn, repackedMap[t]);

                        var tProps = matTiledProps[mat];
                        if (tProps.Count > 0)
                        {
                            var tiledIsland = islands.Find(i => i.tiledMats.Contains(mat));
                            if (tiledIsland != null)
                            {
                                double deltaX = tiledIsland.deltaX, deltaY = tiledIsland.deltaY;
                                double scaleRatioX = (double)newMaxW / maxW;
                                double scaleRatioY = (double)newMaxH / maxH;
                                foreach (var (pn, sc, of) in tProps)
                                {
                                    clone.SetTextureScale(pn, new Vector2((float)(sc.x * scaleRatioX), (float)(sc.y * scaleRatioY)));
                                    clone.SetTextureOffset(pn, new Vector2((float)(of.x - sc.x * deltaX / maxW), (float)(of.y - sc.y * deltaY / maxH)));
                                }
                            }
                        }
                        ObjectRegistry.RegisterReplacedObject(mat, clone);
                        matClones[mat] = clone;
                    }

                    foreach (var mat in compMats)
                    {
                        var mCloneMat = matClones[mat];
                        foreach (var (r, origMesh, matSlot, _) in matUsers[mat])
                        {
                            var matsArr = r.sharedMaterials;
                            if (matSlot < matsArr.Length)
                            {
                                matsArr[matSlot] = mCloneMat;
                                r.sharedMaterials = matsArr;
                            }
                            if (clonedMeshes.TryGetValue(origMesh, out var mClone))
                            {
                                if (r is SkinnedMeshRenderer smr && smr.sharedMesh != mClone)
                                {
                                    Bounds ob = smr.localBounds;
                                    var sw = new float[origMesh.blendShapeCount];
                                    for (int k = 0; k < sw.Length; k++) sw[k] = smr.GetBlendShapeWeight(k);
                                    smr.sharedMesh = mClone;
                                    if (IsFiniteBounds(ob)) smr.localBounds = ob;
                                    for (int k = 0; k < sw.Length; k++) smr.SetBlendShapeWeight(k, sw[k]);
                                }
                                else if (r is MeshRenderer)
                                {
                                    var mf = r.GetComponent<MeshFilter>();
                                    if (mf != null && mf.sharedMesh != mClone) mf.sharedMesh = mClone;
                                }
                            }
                        }
                    }
                    committed = true;
                    committedGroups++;
                    totalBefore += origExclusiveFreedGpuBytes;
                    totalAfter += newGpuBytes;
                    Debug.Log($"[ZeroLoss] UV repack '{startMat.name}' {maxW}x{maxH} -> {newMaxW}x{newMaxH} ({islands.Count} islands as {plan.kind}, {detail})");
                }
                catch (Exception ex)
                {
                    if (!committed)
                    {
                        foreach (var rt in repackedMap.Values)
                            if (rt != null) UnityEngine.Object.DestroyImmediate(rt);
                    }
                    Debug.LogWarning($"[ZeroLoss] Skipping UV island repack on group '{startMat?.name}': {ex.Message}");
                }
            }
            if (committedGroups > 0)
                Debug.Log($"[ZeroLoss] UV repack: {committedGroups} groups, {FormatMb(totalBefore)} -> {FormatMb(totalAfter)}");
        }

        /// <summary>
        /// Lossless 1:1 texel UV bounding-box crop across multi-resolution texture sets
        /// (with exact inverse ST adjustment for tiled detail textures like _BumpMap ST=(3,3)).
        /// Preserves exact texel density (0.0 close-up visual diff) and only commits when
        /// total GPU VRAM strictly decreases.
        /// </summary>
        internal static void CropUnusedTextureUvRegions(
            GameObject root, HashSet<string> matSwapAnimatedPaths, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = BuildAnimatedPropsPerMaterial(root, animatedMatPropsByPath);
            var tinyUniformCache = new Dictionary<Texture2D, bool>();
            var texToMats = new Dictionary<Texture2D, HashSet<Material>>();
            var matToRenderers = new Dictionary<Material, List<(Renderer r, Mesh mesh, int matSlot, int effSub)>>();
            var blockedMats = new HashSet<Material>();
            var submeshMats = CollectSubmeshMaterials(root);

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.sharedMaterials == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                bool isBlocked = IsPathOrHierarchyAnimated(relPath, matSwapAnimatedPaths) || r.GetComponent<Cloth>() != null;
                Mesh mesh = GetRendererMesh(r);

                for (int s = 0; s < r.sharedMaterials.Length; s++)
                {
                    var mat = r.sharedMaterials[s];
                    if (mat == null || mat.shader == null) continue;
                    if (isBlocked || mesh == null || mesh.subMeshCount == 0) blockedMats.Add(mat);
                    if (mesh != null && mesh.subMeshCount > 0)
                    {
                        int effSub = Math.Min(s, mesh.subMeshCount - 1);
                        if (!matToRenderers.TryGetValue(mat, out var list)) { list = new List<(Renderer, Mesh, int, int)>(); matToRenderers[mat] = list; }
                        list.Add((r, mesh, s, effSub));
                    }

                    int pc = ShaderUtil.GetPropertyCount(mat.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pn = ShaderUtil.GetPropertyName(mat.shader, p);
                        if (IsNonUv0UtilityTextureProp(pn)) continue;
                        var t = mat.GetTexture(pn) as Texture2D;
                        if (t == null || IsUniformTinyTexture(t, tinyUniformCache)) continue;
                        if (!texToMats.TryGetValue(t, out var mset)) { mset = new HashSet<Material>(); texToMats[t] = mset; }
                        mset.Add(mat);
                    }
                }
            }

            var clonedMeshes = new Dictionary<Mesh, Mesh>();
            int croppedMats = 0;
            long totalBefore = 0, totalAfter = 0;

            foreach (var kv in matToRenderers)
            {
                try
                {
                    var mat = kv.Key;
                    var users = kv.Value;
                    if (blockedMats.Contains(mat) || users.Count == 0 || !IsVerifiedUvRemapShader(mat)
                        || BlocksUv0Rewrite(mat, matAnimProps)) continue;

                    int pc = ShaderUtil.GetPropertyCount(mat.shader);
                    bool matEligible = true;

                    var cropProps = new List<(string prop, Texture2D tex, bool isExclusive)>();
                    var tiledStProps = new List<(string prop, Vector2 scale, Vector2 offset)>();
                    int maxTexW = 0, maxTexH = 0;
                    bool hasAnyExclusive = false;

                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pname = ShaderUtil.GetPropertyName(mat.shader, p);
                        if (IsNonUv0UtilityTextureProp(pname)) continue;
                        var t = mat.GetTexture(pname) as Texture2D;
                        if (t == null || IsUniformTinyTexture(t, tinyUniformCache)) continue;
                        if (IsPropAnimatedOnMaterial(mat, pname, matAnimProps)
                            || IsPropAnimatedOnMaterial(mat, pname + "_ST", matAnimProps)
                            || IsPropAnimatedOnMaterial(mat, pname + "_ScrollRotate", matAnimProps)
                            || HasUnsupportedLilToonUvTransform(mat, pname))
                        {
                            matEligible = false;
                            break;
                        }

                        var sc = mat.GetTextureScale(pname);
                        var of = mat.GetTextureOffset(pname);
                        bool isUnitSt = sc == Vector2.one && of == Vector2.zero;
                        bool isExclusive = texToMats.TryGetValue(t, out var owners) && owners.Count == 1;

                        if (!isUnitSt)
                        {
                            if (IsLilToon(mat) && (pname == "_BumpMap" || pname == "_Bump2ndMap"))
                                tiledStProps.Add((pname, sc, of));
                            else
                            {
                                matEligible = false;
                                break;
                            }
                            continue;
                        }

                        if (IsBuiltInUnityAsset(t) || !TryGetBlockLayout(t.format, out _)
                            || !Mathf.IsPowerOfTwo(t.width) || !Mathf.IsPowerOfTwo(t.height))
                        {
                            matEligible = false;
                            break;
                        }
                        cropProps.Add((pname, t, isExclusive));
                        if (isExclusive) hasAnyExclusive = true;
                        if (t.width > maxTexW) maxTexW = t.width;
                        if (t.height > maxTexH) maxTexH = t.height;
                    }
                    if (!matEligible || !hasAnyExclusive || cropProps.Count == 0 || (maxTexW < 256 && maxTexH < 256)) continue;

                    float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue;
                    var meshVertSets = new Dictionary<Mesh, HashSet<int>>();
                    bool meshesEligible = true;

                    foreach (var (r, origMesh, _, sub) in users)
                    {
                        Mesh mesh = clonedMeshes.TryGetValue(origMesh, out var cm) ? cm : origMesh;
                        if (!mesh.isReadable || !AllSubmeshesAreTriangles(mesh)
                            || !mesh.HasVertexAttribute(VertexAttribute.TexCoord0)
                            || mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) != 2
                            || submeshMats[(origMesh, sub)].Count != 1)
                        {
                            meshesEligible = false;
                            break;
                        }

                        var uvs = new List<Vector2>();
                        mesh.GetUVs(0, uvs);
                        if (uvs.Count != mesh.vertexCount) { meshesEligible = false; break; }

                        var subVerts = new HashSet<int>();
                        var tris = mesh.GetTriangles(sub);
                        for (int i = 0; i < tris.Length; i++)
                        {
                            int vi = tris[i];
                            subVerts.Add(vi);
                            Vector2 uv = uvs[vi];
                            if (float.IsNaN(uv.x) || float.IsNaN(uv.y) || uv.x < -1e-3f || uv.x > 1f + 1e-3f || uv.y < -1e-3f || uv.y > 1f + 1e-3f)
                            {
                                meshesEligible = false;
                                break;
                            }
                            float cu = uv.x;
                            float cv = uv.y;
                            if (cu < minU) minU = cu;
                            if (cu > maxU) maxU = cu;
                            if (cv < minV) minV = cv;
                            if (cv > maxV) maxV = cv;
                        }
                        if (!meshesEligible) break;

                        for (int otherSub = 0; otherSub < mesh.subMeshCount; otherSub++)
                        {
                            if (otherSub == sub) continue;
                            var oTris = mesh.GetTriangles(otherSub);
                            for (int i = 0; i < oTris.Length; i++)
                            {
                                if (subVerts.Contains(oTris[i]))
                                {
                                    meshesEligible = false;
                                    break;
                                }
                            }
                            if (!meshesEligible) break;
                        }
                        if (!meshesEligible) break;

                        if (!meshVertSets.TryGetValue(origMesh, out var acc)) { acc = new HashSet<int>(); meshVertSets[origMesh] = acc; }
                        acc.UnionWith(subVerts);
                    }
                    if (!meshesEligible || minU > maxU || minV > maxV) continue;

                    bool edgeClamps = SamplesClampAtEdges(mat, cropProps.ConvertAll(c => (c.prop, c.tex)));
                    if (!edgeClamps && (minU < 0f || maxU > 1f || minV < 0f || maxV > 1f)) continue;

                    int x0 = 0, y0 = 0, newMaxW = maxTexW, newMaxH = maxTexH;
                    foreach (int preserve in PreserveLevels)
                    {
                        if (!TryGetBlockSnap(cropProps.ConvertAll(c => c.tex), maxTexW, maxTexH, preserve, out int snap, out int need)) continue;
                        FitAxis((double)minU * maxTexW - need, (double)maxU * maxTexW + need, maxTexW, snap, 64, edgeClamps, out x0, out newMaxW);
                        FitAxis((double)minV * maxTexH - need, (double)maxV * maxTexH + need, maxTexH, snap, 64, edgeClamps, out y0, out newMaxH);
                        if ((long)newMaxW * newMaxH <= (long)maxTexW * maxTexH / 2L) break;
                    }
                    if ((long)newMaxW * newMaxH > (long)maxTexW * maxTexH / 2L) continue;

                    double u0 = (double)x0 / maxTexW;
                    double v0 = (double)y0 / maxTexH;
                    double spanU = (double)newMaxW / maxTexW;
                    double spanV = (double)newMaxH / maxTexH;

                    var croppedMap = new Dictionary<Texture2D, Texture2D>();
                    long origExclusiveFreedMem = 0, newAddedMem = 0;
                    bool ok = true;
                    string detail = null;
                    bool keepWrap = SharesMainSampler(mat, tiledStProps.Count);

                    foreach (var (_, t, isExclusive) in cropProps)
                    {
                        if (croppedMap.ContainsKey(t)) continue;
                        int rx = maxTexW / t.width, ry = maxTexH / t.height;
                        int tNewW = newMaxW / rx, tNewH = newMaxH / ry;
                        var src = tNewW < 16 || tNewH < 16 ? null : SourceMips.TryOpen(t);
                        var region = new List<BlockRegion> { new BlockRegion(x0 / rx, y0 / ry, 0, 0, tNewW, tNewH) };
                        if (src == null || !TryBlockTransplantRegions(
                                src, region, tNewW, tNewH,
                                newMaxW < maxTexW && !keepWrap ? TextureWrapMode.Clamp : t.wrapModeU,
                                newMaxH < maxTexH && !keepWrap ? TextureWrapMode.Clamp : t.wrapModeV,
                                $"_Crop_{tNewW}x{tNewH}", out var cropped, out var stats))
                        {
                            ok = false;
                            break;
                        }
                        detail = detail ?? stats.Describe();
                        if (isExclusive) origExclusiveFreedMem += EstimateGpuTextureBytes(t);
                        newAddedMem += EstimateGpuTextureBytes(cropped);
                        croppedMap[t] = cropped;
                    }

                    if (!ok || newAddedMem >= origExclusiveFreedMem)
                    {
                        foreach (var c in croppedMap.Values) UnityEngine.Object.DestroyImmediate(c);
                        continue;
                    }

                    var matClone = UnityEngine.Object.Instantiate(mat);
                    foreach (var (pname, t, _) in cropProps)
                        matClone.SetTexture(pname, croppedMap[t]);
                    foreach (var (pname, sc, of) in tiledStProps)
                    {
                        matClone.SetTextureScale(pname, new Vector2((float)(sc.x * spanU), (float)(sc.y * spanV)));
                        matClone.SetTextureOffset(pname, new Vector2((float)(of.x + sc.x * u0), (float)(of.y + sc.y * v0)));
                    }
                    ObjectRegistry.RegisterReplacedObject(mat, matClone);

                    foreach (var (origMesh, vertSet) in meshVertSets)
                    {
                        if (!clonedMeshes.TryGetValue(origMesh, out var mClone))
                        {
                            mClone = UnityEngine.Object.Instantiate(origMesh);
                            ObjectRegistry.RegisterReplacedObject(origMesh, mClone);
                            clonedMeshes[origMesh] = mClone;
                        }
                        var uvs = new List<Vector2>();
                        mClone.GetUVs(0, uvs);
                        foreach (int vi in vertSet)
                        {
                            Vector2 uv = uvs[vi];
                            uvs[vi] = new Vector2((float)((uv.x - u0) / spanU), (float)((uv.y - v0) / spanV));
                        }
                        mClone.SetUVs(0, uvs);
                    }

                    foreach (var (r, origMesh, matSlot, _) in users)
                    {
                        var matsArr = r.sharedMaterials;
                        if (matSlot < matsArr.Length)
                        {
                            matsArr[matSlot] = matClone;
                            r.sharedMaterials = matsArr;
                        }

                        if (clonedMeshes.TryGetValue(origMesh, out var mClone))
                        {
                            if (r is SkinnedMeshRenderer smr)
                            {
                                Bounds ob = smr.localBounds;
                                var sw = new float[origMesh.blendShapeCount];
                                for (int k = 0; k < sw.Length; k++) sw[k] = smr.GetBlendShapeWeight(k);
                                smr.sharedMesh = mClone;
                                if (IsFiniteBounds(ob)) smr.localBounds = ob;
                                for (int k = 0; k < sw.Length; k++) smr.SetBlendShapeWeight(k, sw[k]);
                            }
                            else if (r is MeshRenderer)
                            {
                                var mf = r.GetComponent<MeshFilter>();
                                if (mf != null) mf.sharedMesh = mClone;
                            }
                        }
                    }
                    croppedMats++;
                    totalBefore += origExclusiveFreedMem;
                    totalAfter += newAddedMem;
                    Debug.Log($"[ZeroLoss] UV crop '{mat.name}' {maxTexW}x{maxTexH} -> {newMaxW}x{newMaxH} ({detail})");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping 1:1 UV crop on '{kv.Key?.name}': {ex.Message}");
                }
            }
            if (croppedMats > 0)
                Debug.Log($"[ZeroLoss] UV crop: {croppedMats} materials, {FormatMb(totalBefore)} -> {FormatMb(totalAfter)}");
        }

        private static string FormatMb(long bytes) => $"{bytes / 1048576.0:F2} MB";

        /// <summary>Fits [lo, hi) into a POT span starting on `step`, or the full axis.</summary>
        /// <remarks>`edgeClamps` lets a span end on a border the original sampler clamps at.</remarks>
        private static void FitAxis(
            double lo, double hi, int size, int step, int minLen, bool edgeClamps, out int origin, out int len)
        {
            origin = 0;
            len = size;
            bool pastLo = lo < 0, pastHi = hi > size;
            if ((pastLo || pastHi) && !edgeClamps) return;
            int a = (int)Math.Floor(Math.Max(0, lo) / step) * step, b = (int)Math.Ceiling(Math.Min(size, hi));
            for (int n = NextPow2(b - a, minLen); n < size; n <<= 1)
            {
                int o = a + n <= size && !pastHi ? a : (size - n) / step * step;
                if (o > a || o + n < b || (pastHi && o + n != size)) continue;
                origin = o;
                len = n;
                return;
            }
        }

        private struct CropWindow
        {
            public int x, y, w, h, keep;
        }

        /// <summary>Finds the smallest aligned window holding every mip's bounds plus a margin.</summary>
        private static bool TryPlanWindow(
            List<uint[]> bounds, Texture2D tex, BlockLayout l, int margin, Func<CropWindow, bool> accept, out CropWindow best)
        {
            best = default;
            long bestArea = (long)tex.width * tex.height / 2L + 1L;
            for (int k = bounds.Count - 1; k >= Math.Min(MinPreservedMip, tex.mipmapCount - 1); k--)
            {
                long x0 = long.MaxValue, y0 = long.MaxValue, x1 = 0, y1 = 0;
                for (int m = 0; m <= k; m++)
                {
                    var b = bounds[m];
                    if (b == null) continue;
                    x0 = Math.Min(x0, (long)b[0] << m);
                    y0 = Math.Min(y0, (long)b[1] << m);
                    x1 = Math.Max(x1, ((long)b[2] + 1) << m);
                    y1 = Math.Max(y1, ((long)b[3] + 1) << m);
                }
                if (x1 == 0) continue;
                long pad = (long)margin << k;
                var win = new CropWindow { keep = k };
                FitAxis(x0 - pad, x1 + pad, tex.width, l.W << k, 32, false, out win.x, out win.w);
                FitAxis(y0 - pad, y1 + pad, tex.height, l.H << k, 32, false, out win.y, out win.h);
                long area = (long)win.w * win.h;
                if (area >= bestArea || (win.w >> k) < l.W || (win.h >> k) < l.H || !accept(win)) continue;
                best = win;
                bestArea = area;
            }
            return best.w != 0;
        }

        /// <summary>Resolves whose sampler state reads `prop`; null is a global repeat sampler.</summary>
        private static bool TryGetSamplerSource(Material mat, string prop, Texture2D tex, out Texture2D source, out bool canUnlock)
        {
            source = null;
            canUnlock = false;
            if (!LilTexReads.TryGetValue(prop, out var read)) return false;
            if (read.sampler == LilSampler.GlobalRepeat) return true;
            source = read.sampler == LilSampler.Own ? tex : mat.GetTexture("_MainTex") as Texture2D;
            if (source == null || !IsClampOrRepeat(source.wrapModeU) || !IsClampOrRepeat(source.wrapModeV)) return false;
            canUnlock = read.sampler == LilSampler.MainTex;
            if (prop == "_AlphaMask" && HasLilOutline(mat))
            {
                // The outline pass redefines sampler_MainTex as sampler_OutlineTex.
                var outline = mat.HasProperty("_OutlineTex") ? mat.GetTexture("_OutlineTex") as Texture2D : null;
                canUnlock = false;
                return outline != null && outline.wrapModeU == source.wrapModeU && outline.wrapModeV == source.wrapModeV
                    && outline.filterMode == source.filterMode;
            }
            return true;
        }

        private static bool IsClampOrRepeat(TextureWrapMode m) => m == TextureWrapMode.Clamp || m == TextureWrapMode.Repeat;

        // Mips up to this many texels per axis skip the seam proof; at 1 texel both modes coincide.
        private const int SeamExemptMipSize = 1;

        /// <summary>Replaces Repeat _MainTex by a bit-exact Clamp clone when provably equal.</summary>
        private sealed class MainSamplerUnlocker
        {
            private readonly TextureUsageScan _scan;
            private readonly Dictionary<Material, HashSet<string>> _anim;
            private readonly Dictionary<Texture2D, bool> _proven = new Dictionary<Texture2D, bool>();
            private readonly HashSet<Texture2D> _committed = new HashSet<Texture2D>();
            private readonly Dictionary<Texture2D, SourceMips> _mips = new Dictionary<Texture2D, SourceMips>();

            public MainSamplerUnlocker(TextureUsageScan scan, Dictionary<Material, HashSet<string>> anim) { _scan = scan; _anim = anim; }

            public int Count => _committed.Count;
            public bool IsUnlocked(Texture2D main) => _committed.Contains(main);

            public bool CanUnlock(Texture2D main)
            {
                if (!_proven.TryGetValue(main, out bool ok)) _proven[main] = ok = Prove(main);
                return ok;
            }

            public bool TryCommit(Texture2D main, MaterialEdits edits)
            {
                if (_committed.Contains(main)) return true;
                var src = CanUnlock(main) ? Open(main) : null;
                if (src == null) return false;
                var clone = CreateFromRaw(main, main.width, main.height, main.format, main.mipmapCount, src.raw,
                    TextureWrapMode.Clamp, TextureWrapMode.Clamp, "_Clamp");
                foreach (var (mat, prop) in _scan.refs[main]) edits.Add(mat, prop, clone);
                _committed.Add(main);
                return true;
            }

            private SourceMips Open(Texture2D t)
            {
                if (!_mips.TryGetValue(t, out var m)) _mips[t] = m = SourceMips.TryOpen(t);
                return m;
            }

            private bool Prove(Texture2D main)
            {
                // A material left on the original would keep both copies in VRAM.
                if (!IsClampOrRepeat(main.wrapModeU) || !IsClampOrRepeat(main.wrapModeV)
                    || _scan.AnySwapAnimated(_scan.refs[main])) return false;
                foreach (var (mat, prop) in _scan.refs[main])
                {
                    if (!LilTexReads.TryGetValue(prop, out var read)) return false;
                    if (prop != "_MainTex")
                    {
                        if (read.sampler == LilSampler.Own && !SeamInvisible(mat, prop, main)) return false;
                        continue;
                    }
                    if (mat.HasProperty("_TriMask")) return false; // lilToonLite samples view-space matcaps with sampler_MainTex.
                    _anim.TryGetValue(mat, out var mProps);
                    foreach (string q in TexturePropertyNames(mat))
                    {
                        if (IsNonUv0UtilityTextureProp(q) || !(mat.GetTexture(q) is Texture2D t) || t == null) continue;
                        if (LilTexReads.TryGetValue(q, out var qr) && q != "_MainTex" && qr.sampler != LilSampler.MainTex) continue;
                        if (IsDisabledFeatureTexProp(mat, q, mProps)) continue;
                        if (!SeamInvisible(mat, q, t)) return false;
                    }
                }
                return true;
            }

            private bool SeamInvisible(Material mat, string prop, Texture2D t)
            {
                var tris = _scan.mats[mat].GetTriangleUvs();
                if (tris == null || !TryGetUvReach(mat, prop, _anim, out var reach)) return false;
                if (tris.Length == 0) return true;
                var u = reach.Range(tris, true);
                var v = reach.Range(tris, false);
                if (u.lo < 0 || v.lo < 0 || u.hi > 1 || v.hi > 1) return false;
                SourceMips mips = null;
                for (int m = 0; m < t.mipmapCount; m++)
                {
                    int w = TexelMath.MipDim(t.width, m), h = TexelMath.MipDim(t.height, m);
                    bool safeU = w <= SeamExemptMipSize || (u.lo >= 0.5 / w && u.hi <= 1 - 0.5 / w);
                    bool safeV = h <= SeamExemptMipSize || (v.lo >= 0.5 / h && v.hi <= 1 - 0.5 / h);
                    if (safeU && safeV) continue;
                    mips = mips ?? Open(t);
                    var px = mips?.Decode(m);
                    if (px == null || (!safeU && !TexelMath.SeamMatches(px, w, h, true)) || (!safeV && !TexelMath.SeamMatches(px, w, h, false)))
                        return false;
                }
                return true;
            }
        }

        /// <summary>Crops lilToon masks through their own _ST by moving whole blocks.</summary>
        /// <remarks>
        /// Either the window border is pure background and sampling clamps to it, or every reachable
        /// texel lies inside the window and the address mode is irrelevant. Other shaders are skipped:
        /// Unity Standard, for one, never applies _EmissionMap_ST.
        /// </remarks>
        internal static void CropSparseBorderClampTextures(
            GameObject root, HashSet<string> matSwapAnimatedPaths, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = BuildAnimatedPropsPerMaterial(root, animatedMatPropsByPath);
            var scan = new TextureUsageScan(root, matSwapAnimatedPaths);
            var edits = new MaterialEdits();
            var unlocker = new MainSamplerUnlocker(scan, matAnimProps);
            int cropped = 0;
            long before = 0, after = 0;

            foreach (var kv in scan.refs)
            {
                var tex = kv.Key;
                try
                {
                    if (tex.width < 256 && tex.height < 256) continue;
                    if (!TryCropSparseTexture(scan, tex, kv.Value, matAnimProps, unlocker, edits, out var dst, out string detail)) continue;
                    cropped++;
                    before += EstimateGpuTextureBytes(tex);
                    after += EstimateGpuTextureBytes(dst);
                    Debug.Log($"[ZeroLoss] Sparse crop '{tex.name}' {tex.width}x{tex.height} -> {dst.width}x{dst.height} ({detail})");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping sparse border-clamp crop on '{tex?.name}': {ex.Message}");
                }
            }
            edits.Apply(scan);
            if (cropped > 0)
                Debug.Log($"[ZeroLoss] Sparse crop: {cropped} textures, {FormatMb(before)} -> {FormatMb(after)}, {unlocker.Count} _MainTex samplers switched to Clamp");
        }

        private static bool TryCropSparseTexture(
            TextureUsageScan scan, Texture2D tex, List<(Material mat, string prop)> refs,
            Dictionary<Material, HashSet<string>> matAnimProps, MainSamplerUnlocker unlocker, MaterialEdits edits,
            out Texture2D dst, out string detail)
        {
            dst = null;
            detail = null;
            var impType = GetTextureImporterType(tex);
            if ((impType != TextureImporterType.Default && impType != TextureImporterType.NormalMap)
                || !Mathf.IsPowerOfTwo(tex.width) || !Mathf.IsPowerOfTwo(tex.height)
                || !TryGetBlockLayout(tex.format, out _) || scan.AnySwapAnimated(refs))
                return false;

            var reads = new List<(float[] tris, UvReach reach, bool repeatU, bool repeatV)>();
            var toUnlock = new HashSet<Texture2D>();
            bool containedOnly = false;
            foreach (var (mat, prop) in refs)
            {
                if (!LilTexReads.TryGetValue(prop, out var read) || !read.hasSt
                    || !TryGetUvReach(mat, prop, matAnimProps, out var reach)
                    || !TryGetSamplerSource(mat, prop, tex, out var sampler, out bool canUnlock))
                    return false;
                var tris = scan.mats[mat].GetTriangleUvs();
                if (tris == null) return false;
                if (tris.Length == 0) continue;

                bool unlocked = sampler != null && sampler != tex && unlocker.IsUnlocked(sampler);
                bool repeatU = sampler == null || (!unlocked && sampler.wrapModeU == TextureWrapMode.Repeat);
                bool repeatV = sampler == null || (!unlocked && sampler.wrapModeV == TextureWrapMode.Repeat);
                var u = reach.Range(tris, true);
                var v = reach.Range(tris, false);
                if ((repeatU && (u.lo < 0 || u.hi > 1)) || (repeatV && (v.lo < 0 || v.hi > 1))) return false;
                // The replacement carries its own Clamp state, so only foreign Repeat samplers need a proof.
                if (sampler != tex && (repeatU || repeatV))
                {
                    if (canUnlock) toUnlock.Add(sampler);
                    else containedOnly = true;
                }
                reads.Add((tris, reach, repeatU, repeatV));
            }
            if (reads.Count == 0) return false;

            var src = SourceMips.TryOpen(tex);
            if (src == null) return false;
            var l = src.layout;
            var active = new List<uint[]>();
            var contained = new List<uint[]>();
            byte[] bg = null;
            uint[] anchor = null;
            for (int m = 0; m < tex.mipmapCount && m <= 6 && (l.W << m) * 4 <= Math.Min(tex.width, tex.height); m++)
            {
                int w = src.Width(m), h = src.Height(m);
                var mask = new byte[w * h];
                foreach (var (tris, reach, ru, rv) in reads)
                    if (!MarkReachable(tris, reach, w, h, ru, rv, mask)) return false;
                var bounds = new uint[4];
                if (!TexelMath.TryGetMaskBounds(mask, w, h, bounds)) return false;
                contained.Add(bounds);
                if (containedOnly) continue;

                var px = src.Decode(m);
                if (px == null) return false;
                if (bg == null)
                {
                    bg = TexelMath.DominantColor(px, mask);
                    int first = Array.FindIndex(mask, b => b != 0);
                    anchor = new[] { (uint)(first % w), (uint)(first / w), (uint)(first % w), (uint)(first / w) };
                }
                var bbox = new uint[4];
                int rc = NativeBridge.FindReachableSparseBbox(px, w, h, mask, bg[0], bg[1], bg[2], bg[3], 0, bbox);
                if (rc < 0) return false;
                active.Add(rc == 1 ? bbox : null);
            }
            if (active.Count > 0 && active.TrueForAll(b => b == null)) active[0] = anchor;

            bool BorderIsBackground(CropWindow c)
            {
                for (int m = 0; m <= c.keep; m++)
                    if (!TexelMath.PerimeterEquals(
                            src.Decode(m), src.Width(m), c.x >> m, c.y >> m, c.w >> m, c.h >> m, bg, c.w < tex.width, c.h < tex.height))
                        return false;
                return true;
            }

            bool hasContained = TryPlanWindow(contained, tex, l, 0, _ => true, out var win);
            bool sparse = false;
            if (!containedOnly && TryPlanWindow(active, tex, l, 1, BorderIsBackground, out var sparseWin)
                && (!hasContained || (long)sparseWin.w * sparseWin.h < (long)win.w * win.h))
            {
                sparse = true;
                foreach (var main in toUnlock) sparse &= unlocker.CanUnlock(main);
                if (sparse) win = sparseWin;
            }
            if (!sparse && !hasContained) return false;

            bool cropU = win.w < tex.width, cropV = win.h < tex.height;
            var region = new List<BlockRegion> { new BlockRegion(win.x, win.y, 0, 0, win.w, win.h) };
            if (!TryBlockTransplantRegions(
                    src, region, win.w, win.h, cropU ? TextureWrapMode.Clamp : tex.wrapModeU, cropV ? TextureWrapMode.Clamp : tex.wrapModeV,
                    $"_SparseCrop_{win.w}x{win.h}", out dst, out var stats, sparse ? bg : null, cropU, cropV, win.keep))
                return false;
            if (EstimateGpuTextureBytes(dst) >= EstimateGpuTextureBytes(tex))
            {
                UnityEngine.Object.DestroyImmediate(dst);
                return false;
            }
            if (sparse)
            {
                foreach (var main in toUnlock)
                    if (!unlocker.TryCommit(main, edits)) { UnityEngine.Object.DestroyImmediate(dst); return false; }
            }

            double sx = (double)tex.width / win.w, sy = (double)tex.height / win.h;
            double u0 = (double)win.x / tex.width, v0 = (double)win.y / tex.height;
            foreach (var (mat, prop) in refs)
            {
                Vector2 sc = mat.GetTextureScale(prop), of = mat.GetTextureOffset(prop);
                edits.Add(mat, prop, dst, new Vector4(
                    (float)(sc.x * sx), (float)(sc.y * sy), (float)((of.x - u0) * sx), (float)((of.y - v0) * sy)));
            }
            detail = $"{(sparse ? "constant border" : "reachable window")}, {stats.Describe()}";
            return true;
        }

        /// <summary>Drops top mips that bilinear sampling of a lower mip reproduces exactly.</summary>
        internal static void PruneRedundantTopMips(
            GameObject root, HashSet<string> matSwapAnimatedPaths, Dictionary<string, HashSet<string>> animatedMatPropsByPath)
        {
            var matAnimProps = BuildAnimatedPropsPerMaterial(root, animatedMatPropsByPath);
            var scan = new TextureUsageScan(root, matSwapAnimatedPaths);
            var edits = new MaterialEdits();
            int pruned = 0;
            long before = 0, after = 0;
            foreach (var kv in scan.refs)
            {
                var tex = kv.Key;
                try
                {
                    if (!TryFindRedundantTopMips(scan, tex, kv.Value, matAnimProps, out var src, out int drop)) continue;
                    int start = src.offsets[drop];
                    var raw = new byte[src.raw.Length - start];
                    Buffer.BlockCopy(src.raw, start, raw, 0, raw.Length);
                    var dst = CreateFromRaw(tex, tex.width >> drop, tex.height >> drop, tex.format, tex.mipmapCount - drop, raw,
                        tex.wrapModeU, tex.wrapModeV, $"_MipDrop{drop}");
                    foreach (var (mat, prop) in kv.Value) edits.Add(mat, prop, dst);
                    pruned++;
                    before += EstimateGpuTextureBytes(tex);
                    after += EstimateGpuTextureBytes(dst);
                    Debug.Log($"[ZeroLoss] Mip-drop '{tex.name}' {tex.width}x{tex.height} -> {dst.width}x{dst.height}");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping mip-drop on '{tex?.name}': {ex.Message}");
                }
            }
            edits.Apply(scan);
            if (pruned > 0) Debug.Log($"[ZeroLoss] Mip-drop: {pruned} textures, {FormatMb(before)} -> {FormatMb(after)}");
        }

        private static bool TryFindRedundantTopMips(
            TextureUsageScan scan, Texture2D tex, List<(Material mat, string prop)> refs,
            Dictionary<Material, HashSet<string>> matAnimProps, out SourceMips src, out int drop)
        {
            src = null;
            drop = 0;
            if (tex.mipmapCount < 2 || !Mathf.IsPowerOfTwo(tex.width) || !Mathf.IsPowerOfTwo(tex.height)
                || !TryGetBlockLayout(tex.format, out var l) || scan.AnySwapAnimated(refs))
                return false;
            int minSize = Math.Max(32, Math.Max(l.W, l.H));
            if (Math.Min(tex.width, tex.height) >> 1 < minSize) return false;

            var wraps = new HashSet<(bool u, bool v)>();
            var reads = new List<(float[] tris, UvReach reach, bool repeatU, bool repeatV)>();
            foreach (var (mat, prop) in refs)
            {
                // Unknown shaders may read _TexelSize or explicit LODs, which change with mip 0 dimensions.
                if (!IsVerifiedUvRemapShader(mat) || prop == "_DitherTex" || GetFloatOr0(mat, prop + "IsMSDF") != 0f) return false;
                if ((prop == "_MatCapTex" && IsAnimatedOrNonZero(mat, "_MatCapLod", matAnimProps))
                    || (prop == "_MatCap2ndTex" && IsAnimatedOrNonZero(mat, "_MatCap2ndLod", matAnimProps)))
                    return false;

                if (!IsLilToon(mat))
                {
                    if (!AddWrap(tex, wraps)) return false;
                    reads = null;
                    continue;
                }
                if (!TryGetSamplerSource(mat, prop, tex, out var sampler, out _))
                {
                    // Unresolved sampler: the drop must hold under every address mode it could use.
                    var main = mat.GetTexture("_MainTex") as Texture2D;
                    var probe = new HashSet<(bool, bool)>();
                    if (!AddWrap(tex, probe) || (main != null && !AddWrap(main, probe))) return false;
                    foreach (bool u in new[] { false, true })
                        foreach (bool v in new[] { false, true }) wraps.Add((u, v));
                    reads = null;
                    continue;
                }
                if (sampler == null) wraps.Add((true, true));
                else if (!AddWrap(sampler, wraps)) return false;

                var tris = reads == null ? null : scan.mats[mat].GetTriangleUvs();
                if (tris == null || tris.Length == 0 || !TryGetUvReach(mat, prop, matAnimProps, out var reach)) reads = null;
                else reads.Add((tris, reach, sampler == null || sampler.wrapModeU == TextureWrapMode.Repeat,
                    sampler == null || sampler.wrapModeV == TextureWrapMode.Repeat));
            }

            src = SourceMips.TryOpen(tex);
            if (src == null) return false;
            var masks = new List<byte[]>();
            // Equality of mips k and k-1 is implied by a valid drop of k, so the search can stop early.
            for (int k = 1; k < tex.mipmapCount && Math.Min(tex.width, tex.height) >> k >= minSize; k++)
            {
                int wk = src.Width(k), hk = src.Height(k);
                var lo = src.Decode(k);
                if (lo == null) break;
                masks.Add(BuildReachMask(reads, src.Width(k - 1), src.Height(k - 1)));
                bool ok = true;
                for (int m = k - 1; m >= 0 && ok; m--)
                {
                    int wm = src.Width(m), hm = src.Height(m);
                    var hi = src.Decode(m);
                    ok = hi != null;
                    foreach (var (ru, rv) in wraps)
                    {
                        if (!ok) break;
                        ok = NativeBridge.VerifyMipDropExact(hi, wm, hm, lo, wk, hk, masks[m], tex.isDataSRGB, ru, rv, 0, out _)
                            && TexelMath.MipKinksMatch(hi, wm, hm, lo, wk, hk, masks[m], tex.isDataSRGB, ru, rv);
                    }
                }
                if (!ok) break;
                drop = k;
            }
            return drop > 0;
        }

        private static bool AddWrap(Texture2D sampler, HashSet<(bool u, bool v)> wraps)
        {
            if (sampler.filterMode == FilterMode.Point || !IsClampOrRepeat(sampler.wrapModeU) || !IsClampOrRepeat(sampler.wrapModeV)) return false;
            wraps.Add((sampler.wrapModeU == TextureWrapMode.Repeat, sampler.wrapModeV == TextureWrapMode.Repeat));
            return true;
        }

        private static byte[] BuildReachMask(List<(float[] tris, UvReach reach, bool repeatU, bool repeatV)> reads, int w, int h)
        {
            if (reads == null) return null;
            var mask = new byte[w * h];
            foreach (var (tris, reach, ru, rv) in reads)
                if (!MarkReachable(tris, reach, w, h, ru, rv, mask)) return null;
            return mask;
        }

        /// <summary>Rewrites fully opaque DXT5 textures as DXT1 with identical texels.</summary>
        internal static void TranscodeOpaqueBc3ToBc1(GameObject root, HashSet<string> matSwapAnimatedPaths)
        {
            var scan = new TextureUsageScan(root, matSwapAnimatedPaths);
            var edits = new MaterialEdits();
            int converted = 0;
            long before = 0, after = 0;
            foreach (var kv in scan.refs)
            {
                var tex = kv.Key;
                try
                {
                    if (tex.format != TextureFormat.DXT5 || GetTextureImporterType(tex) == TextureImporterType.NormalMap
                        || scan.AnySwapAnimated(kv.Value) || kv.Value.Exists(r => IsNormalMapSlot(r.prop)))
                        continue;
                    var src = SourceMips.TryOpen(tex);
                    if (src == null) continue;
                    // BC3 mips concatenate at exactly twice their BC1 size, so the whole chain converts in one call.
                    var bc1 = new byte[src.raw.Length / 2];
                    if (!NativeBridge.TranscodeBc3ToBc1Exact(src.raw, src.raw.Length / 16, bc1)) continue;
                    var dst = CreateFromRaw(tex, tex.width, tex.height, TextureFormat.DXT1, tex.mipmapCount, bc1,
                        tex.wrapModeU, tex.wrapModeV, "_BC1");
                    foreach (var (mat, prop) in kv.Value) edits.Add(mat, prop, dst);
                    converted++;
                    before += EstimateGpuTextureBytes(tex);
                    after += EstimateGpuTextureBytes(dst);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping BC3 -> BC1 transcode on '{tex?.name}': {ex.Message}");
                }
            }
            edits.Apply(scan);
            if (converted > 0) Debug.Log($"[ZeroLoss] Opaque BC3 -> BC1: {converted} textures, {FormatMb(before)} -> {FormatMb(after)}");
        }

        private static bool IsNormalMapSlot(string prop)
            => prop.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0
                || prop.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Exact Bilinear-Reconstructible Half-Res Downscaler (Rust AVX2 SIMD):
        /// Runs BEFORE CompressUncompressedTextures (preventing multi-generation lossy compression)
        /// and downscales uncompressed linear textures by 2x (single step only, no composition drift)
        /// ONLY when every original texel reconstructs under GPU bilinear filtering within <=1/255
        /// (checking sampler_MainTex wrap mode for lilToon shared-sampler masks).
        /// Sharp 1px details fail immediately and are preserved untouched.
        /// </summary>
        internal static void DownscaleLosslessHalfResTextures(GameObject root, HashSet<string> matSwapAnimatedPaths)
        {
            var blockedTextures = new HashSet<Texture2D>();
            var texNeedsRepeatU = new HashSet<Texture2D>();
            var texNeedsRepeatV = new HashSet<Texture2D>();
            var candidates = new HashSet<Texture2D>();
            var eligibleRenderers = new List<Renderer>();

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.sharedMaterials == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
                bool blocked = IsPathOrHierarchyAnimated(relPath, matSwapAnimatedPaths);
                if (!blocked) eligibleRenderers.Add(r);

                foreach (var mat in r.sharedMaterials)
                {
                    if (mat == null || mat.shader == null) continue;
                    bool isLil = mat.HasProperty("_lilToonVersion");
                    var mainTex = (isLil && mat.HasProperty("_MainTex")) ? mat.GetTexture("_MainTex") as Texture2D : null;
                    int pc = ShaderUtil.GetPropertyCount(mat.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pn = ShaderUtil.GetPropertyName(mat.shader, p);
                        var t = mat.GetTexture(pn) as Texture2D;
                        if (t == null) continue;
                        if (blocked)
                        {
                            blockedTextures.Add(t);
                        }
                        else
                        {
                            candidates.Add(t);
                            if (t.wrapModeU == TextureWrapMode.Repeat) texNeedsRepeatU.Add(t);
                            if (t.wrapModeV == TextureWrapMode.Repeat) texNeedsRepeatV.Add(t);
                            if (isLil && LilTexReads.TryGetValue(pn, out var read) && read.sampler != LilSampler.Own)
                            {
                                bool global = read.sampler == LilSampler.GlobalRepeat;
                                if (global || (mainTex != null && mainTex.wrapModeU == TextureWrapMode.Repeat)) texNeedsRepeatU.Add(t);
                                if (global || (mainTex != null && mainTex.wrapModeV == TextureWrapMode.Repeat)) texNeedsRepeatV.Add(t);
                            }
                        }
                    }
                }
            }

            var replacement = new Dictionary<Texture2D, Texture2D>();
            foreach (var t in candidates)
            {
                try
                {
                    if (t == null || blockedTextures.Contains(t) || !CanSafelyCollapseUniform(t)) continue;
                    // Restrict to uncompressed linear textures (avoids sRGB Jensen convexity & multi-gen lossy recompression).
                    if (t.isDataSRGB) continue;
                    if (t.format != TextureFormat.RGBA32 && t.format != TextureFormat.ARGB32
                        && t.format != TextureFormat.RGB24 && t.format != TextureFormat.BGRA32)
                        continue;
                    if (t.filterMode == FilterMode.Point || t.width < 128 || t.height < 128
                        || ((t.width | t.height) & 1) != 0)
                        continue;

                    var bytes = TryReadRgba8Bytes(t);
                    if (bytes == null) continue;

                    bool wrapU = texNeedsRepeatU.Contains(t);
                    bool wrapV = texNeedsRepeatV.Contains(t);

                    // Single-step exact verification (strict 0-error, no multi-step composition drift).
                    if (!NativeBridge.TryLosslessHalfResRgba8(bytes, t.width, t.height, maxErr: 0, wrapU, wrapV, out var halfBytes))
                        continue;

                    int curW = t.width / 2;
                    int curH = t.height / 2;
                    var dst = new Texture2D(curW, curH, TextureFormat.RGBA32, t.mipmapCount > 1, linear: true);
                    dst.name = $"{t.name}_ExactHalf_{curW}x{curH}";
                    dst.wrapModeU = t.wrapModeU;
                    dst.wrapModeV = t.wrapModeV;
                    dst.filterMode = t.filterMode;
                    dst.anisoLevel = t.anisoLevel;
                    dst.mipMapBias = t.mipMapBias;
                    var px = new Color32[curW * curH];
                    for (int i = 0; i < px.Length; i++)
                    {
                        int b = i * 4;
                        px[i] = new Color32(halfBytes[b], halfBytes[b + 1], halfBytes[b + 2], halfBytes[b + 3]);
                    }
                    dst.SetPixels32(px);
                    dst.Apply(t.mipmapCount > 1, makeNoLongerReadable: false);

                    if (EstimateGpuTextureBytes(dst) < EstimateGpuTextureBytes(t))
                        replacement[t] = dst;
                    else
                        UnityEngine.Object.DestroyImmediate(dst);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping lossless half-res check on '{t?.name}': {ex.Message}");
                }
            }

            if (replacement.Count == 0) return;

            var clonedMats = new Dictionary<Material, Material>();
            foreach (var r in eligibleRenderers)
            {
                var mats = r.sharedMaterials;
                var newMats = (Material[])mats.Clone();
                bool changed = false;
                for (int mi = 0; mi < mats.Length; mi++)
                {
                    var orig = mats[mi];
                    if (orig == null || orig.shader == null) continue;
                    if (clonedMats.TryGetValue(orig, out var cm))
                    {
                        if (cm != orig) { newMats[mi] = cm; changed = true; }
                        continue;
                    }
                    var swaps = new List<(string pn, Texture2D rep)>();
                    int pc = ShaderUtil.GetPropertyCount(orig.shader);
                    for (int p = 0; p < pc; p++)
                    {
                        if (ShaderUtil.GetPropertyType(orig.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                        string pn = ShaderUtil.GetPropertyName(orig.shader, p);
                        var t = orig.GetTexture(pn) as Texture2D;
                        if (t != null && replacement.TryGetValue(t, out var rep))
                            swaps.Add((pn, rep));
                    }
                    if (swaps.Count == 0) { clonedMats[orig] = orig; continue; }
                    var clone = UnityEngine.Object.Instantiate(orig);
                    foreach (var (pn, rep) in swaps) clone.SetTexture(pn, rep);
                    ObjectRegistry.RegisterReplacedObject(orig, clone);
                    clonedMats[orig] = clone;
                    newMats[mi] = clone;
                    changed = true;
                }
                if (changed) r.sharedMaterials = newMats;
            }
        }

        private static bool TryCountCompactableBones(SkinnedMeshRenderer smr, Mesh mesh, out int savedBones)
        {
            savedBones = 0;
            if (mesh == null || !mesh.isReadable || smr.bones == null || smr.bones.Length <= 1
                || mesh.bindposes == null || mesh.bindposes.Length != smr.bones.Length)
                return false;
            var weights = mesh.boneWeights;
            if (weights == null || weights.Length != mesh.vertexCount || weights.Length == 0)
                return false;

            int boneLen = smr.bones.Length;
            var used = new bool[boneLen];
            int usedCount = 0;
            for (int i = 0; i < weights.Length; i++)
            {
                var bw = weights[i];
                if (bw.weight0 > 0f) { if (bw.boneIndex0 < 0 || bw.boneIndex0 >= boneLen) return false; if (!used[bw.boneIndex0]) { used[bw.boneIndex0] = true; usedCount++; } }
                if (bw.weight1 > 0f) { if (bw.boneIndex1 < 0 || bw.boneIndex1 >= boneLen) return false; if (!used[bw.boneIndex1]) { used[bw.boneIndex1] = true; usedCount++; } }
                if (bw.weight2 > 0f) { if (bw.boneIndex2 < 0 || bw.boneIndex2 >= boneLen) return false; if (!used[bw.boneIndex2]) { used[bw.boneIndex2] = true; usedCount++; } }
                if (bw.weight3 > 0f) { if (bw.boneIndex3 < 0 || bw.boneIndex3 >= boneLen) return false; if (!used[bw.boneIndex3]) { used[bw.boneIndex3] = true; usedCount++; } }
            }
            if (usedCount == 0 || usedCount >= boneLen) return false;
            savedBones = boneLen - usedCount;
            return true;
        }

        /// <summary>
        /// Compacts unused bones & bindposes on any SkinnedMeshRenderer without splitting meshes
        /// or changing VRChat Performance Rank. Huge GPU bone-matrix upload savings when AAO is not used.
        /// </summary>
        internal static void CompactUnusedBones(GameObject root)
        {
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                try
                {
                    if (smr == null || smr.GetComponent<Cloth>() != null) continue;
                    var mesh = smr.sharedMesh;
                    if (!TryCountCompactableBones(smr, mesh, out _)) continue;

                    var srcBones = smr.bones;
                    var srcBindposes = mesh.bindposes;
                    var srcWeights = mesh.boneWeights;
                    var oldToNew = new Dictionary<int, int>();
                    var newBones = new List<Transform>();
                    var newBindposes = new List<Matrix4x4>();

                    int MapBone(int oldB, float w)
                    {
                        if (!(w > 0f)) return 0;
                        if (!oldToNew.TryGetValue(oldB, out int nb))
                        {
                            nb = newBones.Count;
                            oldToNew[oldB] = nb;
                            newBones.Add(srcBones[oldB]);
                            newBindposes.Add(srcBindposes[oldB]);
                        }
                        return nb;
                    }

                    var newWeights = new BoneWeight[srcWeights.Length];
                    for (int i = 0; i < srcWeights.Length; i++)
                    {
                        var bw = srcWeights[i];
                        newWeights[i] = new BoneWeight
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
                    if (newBones.Count == 0 || newBones.Count >= srcBones.Length) continue;

                    Bounds origBounds = smr.localBounds;
                    var savedWeights = new float[mesh.blendShapeCount];
                    for (int k = 0; k < savedWeights.Length; k++)
                        savedWeights[k] = smr.GetBlendShapeWeight(k);

                    var cloneMesh = UnityEngine.Object.Instantiate(mesh);
                    cloneMesh.boneWeights = newWeights;
                    cloneMesh.bindposes = newBindposes.ToArray();

                    smr.sharedMesh = cloneMesh;
                    smr.bones = newBones.ToArray();
                    smr.localBounds = origBounds;
                    for (int k = 0; k < savedWeights.Length; k++)
                        smr.SetBlendShapeWeight(k, savedWeights[k]);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping bone compaction on '{smr?.name}': {ex.Message}");
                }
            }
        }

        private static HashSet<VRCConstraintBase> CollectReferencedConstraints(GameObject root)
        {
            var referenced = new HashSet<VRCConstraintBase>();
            foreach (var comp in root.GetComponentsInChildren<Component>(true))
            {
                if (comp == null || comp is Transform || comp is VRCConstraintBase) continue;
                try
                {
                    using (var so = new SerializedObject(comp))
                    {
                        var it = so.GetIterator();
                        while (it.Next(true))
                        {
                            if (it.propertyType == SerializedPropertyType.ObjectReference
                                && it.objectReferenceValue is VRCConstraintBase cRef)
                            {
                                referenced.Add(cRef);
                            }
                        }
                    }
                }
                catch { }
            }
            return referenced;
        }

        private static int CountDeadConstraintsReadOnly(GameObject root, HashSet<string> allAnimatedPaths)
        {
            var referenced = CollectReferencedConstraints(root);
            int count = 0;
            foreach (var vc in root.GetComponentsInChildren<VRCConstraintBase>(true))
            {
                if (vc == null || referenced.Contains(vc)) continue;
                bool dead = !vc.enabled || !vc.IsActive || vc.GlobalWeight == 0f;
                if (!dead) continue;
                string relPath = AnimationUtility.CalculateTransformPath(vc.transform, root.transform);
                if (!IsPathOrHierarchyAnimated(relPath, allAnimatedPaths))
                    count++;
            }
            return count;
        }

        /// <summary>
        /// Removes disabled or zero-weight VRCConstraints that are never animated or referenced.
        /// Cuts per-frame CPU constraint evaluation cost with 0.0 motion difference.
        /// </summary>
        internal static void PruneDeadConstraints(GameObject root, HashSet<string> allAnimatedPaths)
        {
            var referenced = CollectReferencedConstraints(root);
            foreach (var vc in root.GetComponentsInChildren<VRCConstraintBase>(true))
            {
                try
                {
                    if (vc == null || referenced.Contains(vc)) continue;
                    bool dead = !vc.enabled || !vc.IsActive || vc.GlobalWeight == 0f;
                    if (!dead) continue;
                    string relPath = AnimationUtility.CalculateTransformPath(vc.transform, root.transform);
                    if (IsPathOrHierarchyAnimated(relPath, allAnimatedPaths)) continue;
                    UnityEngine.Object.DestroyImmediate(vc);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping dead constraint pruning on '{vc?.name}': {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Final-stage pass: releases duplicate CPU-side Read/Write buffers on meshes and textures
        /// not needed by Cloth, ParticleSystem.shape, or MeshCollider.
        /// Never mutates original disk assets (clones persistent meshes first).
        /// </summary>
        internal static void ReleaseCpuReadWriteCopies(GameObject root)
        {
            var protectedMeshes = new HashSet<Mesh>();
            foreach (var cl in root.GetComponentsInChildren<Cloth>(true))
            {
                var s = cl.GetComponent<SkinnedMeshRenderer>();
                if (s != null && s.sharedMesh != null) protectedMeshes.Add(s.sharedMesh);
            }
            foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (ps.shape.mesh != null) protectedMeshes.Add(ps.shape.mesh);
                if (ps.shape.skinnedMeshRenderer != null && ps.shape.skinnedMeshRenderer.sharedMesh != null)
                    protectedMeshes.Add(ps.shape.skinnedMeshRenderer.sharedMesh);
                if (ps.shape.meshRenderer != null)
                {
                    var mf = ps.shape.meshRenderer.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null) protectedMeshes.Add(mf.sharedMesh);
                }
            }
            foreach (var mc in root.GetComponentsInChildren<MeshCollider>(true))
                if (mc.sharedMesh != null) protectedMeshes.Add(mc.sharedMesh);

            var processedMeshes = new Dictionary<Mesh, Mesh>();
            var processedTextures = new HashSet<Texture2D>();

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                try
                {
                    if (r == null) continue;
                    var smr = r as SkinnedMeshRenderer;
                    var mf = r is MeshRenderer ? r.GetComponent<MeshFilter>() : null;
                    Mesh mesh = smr != null ? smr.sharedMesh : (mf != null ? mf.sharedMesh : null);
                    if (mesh != null && mesh.isReadable && !protectedMeshes.Contains(mesh))
                    {
                        if (!processedMeshes.TryGetValue(mesh, out var targetMesh))
                        {
                            // Never mutate persistent FBX/asset meshes on disk; clone first.
                            targetMesh = AssetDatabase.Contains(mesh) ? UnityEngine.Object.Instantiate(mesh) : mesh;
                            targetMesh.UploadMeshData(markNoLongerReadable: true);
                            processedMeshes[mesh] = targetMesh;
                        }
                        if (targetMesh != mesh)
                        {
                            if (smr != null)
                            {
                                Bounds ob = smr.localBounds;
                                var sw = new float[mesh.blendShapeCount];
                                for (int k = 0; k < sw.Length; k++) sw[k] = smr.GetBlendShapeWeight(k);
                                smr.sharedMesh = targetMesh;
                                smr.localBounds = ob;
                                for (int k = 0; k < sw.Length; k++) smr.SetBlendShapeWeight(k, sw[k]);
                            }
                            else if (mf != null)
                            {
                                mf.sharedMesh = targetMesh;
                            }
                        }
                    }

                    // Release CPU copy on build-generated temporary textures only (never mutate disk textures).
                    var mats = r.sharedMaterials;
                    if (mats != null)
                    {
                        foreach (var mat in mats)
                        {
                            if (mat == null || mat.shader == null) continue;
                            int pc = ShaderUtil.GetPropertyCount(mat.shader);
                            for (int p = 0; p < pc; p++)
                            {
                                if (ShaderUtil.GetPropertyType(mat.shader, p) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                                var tex = mat.GetTexture(ShaderUtil.GetPropertyName(mat.shader, p)) as Texture2D;
                                if (tex != null && tex.isReadable && !AssetDatabase.Contains(tex) && processedTextures.Add(tex))
                                {
                                    tex.Apply(false, makeNoLongerReadable: true);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ZeroLoss] Skipping Read/Write release on '{r?.name}': {ex.Message}");
                }
            }
        }
    }
}
