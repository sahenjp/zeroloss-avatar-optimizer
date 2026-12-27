using UnityEngine;
using VRC.SDKBase;

namespace ZeroLoss
{
    /// <summary>
    /// Drop on an Avatar root in Unity (or use Tools > ZeroLoss > 1-Click Setup).
    /// Runs non-destructively via NDMF on build/play without touching project assets.
    /// Implements IEditorOnly so VRCSDK upload never fails even if NDMF is disabled.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("ZeroLoss/ZeroLoss Avatar Optimizer")]
    public sealed class ZeroLossOptimizer : MonoBehaviour, IEditorOnly
    {
        [Header("Texture VRAM (Strictly Lossless)")]
        [Tooltip("Clear textures stuck in disabled shader features (e.g. _UseOutline=0) or stale shader properties not animated by any clip.")]
        public bool stripUnusedMaterialTextures = true;

        [Tooltip("Deduplicate byte-identical textures across materials and collapse solid single-color textures to 4x4 (0.0 visual diff, zero UV changes).")]
        public bool optimizeTexturesLossless = true;

        [Tooltip("Crop exclusively-used non-tiled textures to their used UV bounding box at 1:1 texel density (0.0 close-up visual diff).")]
        public bool cropUnusedTextureUvRegions = true;

        [Header("Mesh, Bones & Memory (Zero Trade-Off)")]
        [Tooltip("Compact unused bones and bindposes on SkinnedMeshRenderers without changing mesh count or Performance Rank.")]
        public bool compactUnusedBones = true;

        [Tooltip("Split static vertices out of BlendShape SkinnedMeshRenderers (skipped whenever VRChat Performance Rank would worsen).")]
        public bool splitSparseBlendShapes = true;

        [Tooltip("Convert rigid single-bone SkinnedMeshRenderers (not on PhysBone chains) to MeshRenderers.")]
        public bool convertRigidSkinnedMeshes = true;

        [Tooltip("Merge adjacent identical opaque submeshes, remove duplicate-vertex triangles, tighten SkinQuality (Auto -> Bone1/2), and optimize GPU vertex cache.")]
        public bool optimizeMeshTopologyAndCache = true;

        [Tooltip("Release duplicate CPU RAM copies on build-cloned meshes & textures not needed by Cloth, ParticleSystem, or MeshCollider.")]
        public bool releaseCpuReadWriteCopies = true;

        [Header("PhysBone, Constraints & Animator")]
        [Tooltip("Prune static PhysBone colliders on the same rigid ancestor that are geometrically unreachable.")]
        public bool pruneUnreachableColliders = true;

        [Tooltip("Remove disabled or zero-weight VRCConstraints that are never animated or referenced.")]
        public bool pruneDeadConstraints = true;

        [Tooltip("Collapse redundant flat constant-value keyframes in NDMF-cloned AnimationClips.")]
        public bool optimizeConstantAnimationCurves = true;
    }
}
