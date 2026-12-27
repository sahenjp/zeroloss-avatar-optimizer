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
    public sealed class ZeroLossOptimizer : MonoBehaviour, IEditorOnly, ISerializationCallbackReceiver
    {
        private const int CurrentSchemaVersion = 2;

        [SerializeField, HideInInspector]
        private int schemaVersion = CurrentSchemaVersion;

        [Header("Texture VRAM (Strictly Lossless)")]
        [Tooltip("Clear textures stuck in disabled shader features (e.g. _UseOutline=0, _BaseMap) or stale shader properties not animated by any clip.")]
        public bool stripUnusedMaterialTextures = true;

        [Tooltip("Deduplicate byte-identical textures across materials, collapse solid single-color textures to 4x4, drop top mips that lower mips already reproduce, and convert opaque DXT5 to DXT1.")]
        public bool optimizeTexturesLossless = true;

        [Tooltip("Crop unused UV regions at 1:1 texel density (0.0 close-up visual diff, exact inverse ST for tiled detail maps).")]
        public bool cropUnusedTextureUvRegions = true;

        [Tooltip("Optional near-lossless: compress uncompressed RGBA32/RGB24 textures to BC7/ASTC (disabled by default in Strict Zero-Loss mode).")]
        public bool compressUncompressedTextures = false;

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

        public void OnBeforeSerialize()
        {
            if (schemaVersion < CurrentSchemaVersion)
                schemaVersion = CurrentSchemaVersion;
        }

        public void OnAfterDeserialize()
        {
            // When upgrading an existing component serialized by an older version, Unity initializes
            // newly added bool fields to false. Migrate them to their safe default (true) once.
            if (schemaVersion < 1)
            {
                stripUnusedMaterialTextures = true;
                optimizeTexturesLossless = true;
                cropUnusedTextureUvRegions = true;
                compactUnusedBones = true;
                releaseCpuReadWriteCopies = true;
                pruneDeadConstraints = true;
                schemaVersion = 1;
            }
            // Schema 1 always recompressed; upgraded components switch to strict zero-loss.
            if (schemaVersion < 2)
            {
                compressUncompressedTextures = false;
                schemaVersion = 2;
            }
        }
    }
}
