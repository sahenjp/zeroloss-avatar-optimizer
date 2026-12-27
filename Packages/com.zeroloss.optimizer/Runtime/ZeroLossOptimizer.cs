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
        [Header("Texture VRAM (Zero UV Change)")]
        [Tooltip("Deduplicate byte-identical textures across materials and collapse solid single-color textures to 4x4 (0.0 visual diff, zero UV changes).")]
        public bool optimizeTexturesLossless = true;

        [Header("Mesh & Skinning")]
        [Tooltip("Split static vertices out of BlendShape SkinnedMeshRenderers and compact used bones/bindposes (respects VRChat Performance Rank).")]
        public bool splitSparseBlendShapes = true;

        [Tooltip("Convert rigid single-bone SkinnedMeshRenderers (not on PhysBone chains) to MeshRenderers.")]
        public bool convertRigidSkinnedMeshes = true;

        [Tooltip("Merge adjacent identical opaque submeshes, remove duplicate-vertex triangles, tighten SkinQuality (Auto -> Bone1/2), and optimize GPU vertex cache.")]
        public bool optimizeMeshTopologyAndCache = true;

        [Header("PhysBone & Animator")]
        [Tooltip("Prune static PhysBone colliders on the same rigid ancestor that are geometrically unreachable.")]
        public bool pruneUnreachableColliders = true;

        [Tooltip("Collapse redundant flat constant-value keyframes in NDMF-cloned AnimationClips.")]
        public bool optimizeConstantAnimationCurves = true;
    }
}
