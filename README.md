# ZeroLoss Avatar Optimizer

Non-destructive [NDMF](https://github.com/bdunderscore/ndmf) avatar optimizer for VRChat (ALCOM / VCC compatible), backed by a Rust/SIMD native core with an automatic C# fallback.

元のプロジェクトファイル（FBX・マテリアル・アニメーション・Prefab等）を一切書き換えず、VRChatアップロード時のビルドコピーだけを安全に軽量化します。コンポーネントを外せばいつでも100%元に戻せます。

## Features

- **1-Click Setup**: Select an avatar in the Unity Hierarchy and run `Tools > ZeroLoss > 選択中のアバターを1クリック軽量化` (or right-click `GameObject > ZeroLoss > このアバターを1クリック軽量化`). Full `Ctrl+Z` undo support.
- **Read-Only Preview**: Inspect candidate optimizations in the Inspector without modifying the scene or assets.
- **Zero-UV-Change Texture VRAM Optimization**: Collapses 100% single-color `Default` textures (`>4x4`) to `4x4` with identical RGBA values and deduplicates 100% byte-identical `Texture2D` instances sharing identical sampler/sRGB/format settings across materials (AVX2 SIMD accelerated; skips HDR, Normal Maps, and material-animated renderers; never touches UVs or disk assets).
- **Rigid SkinnedMesh Conversion**: Converts single-bone opaque `SkinnedMeshRenderer` accessories to `MeshRenderer` when safe (unit scale, active bone inside avatar, outside PhysBone chains, no animator/component references).
- **Sparse BlendShape Splitting & Bone Compaction**: Separates static vertices out of BlendShape meshes and compacts per-SMR bone/bindpose arrays, while preserving `Float2` UVs, `localBounds`, initial BlendShape weights, and VRChat Performance Rank thresholds.
- **GPU Mesh Optimization**: Removes duplicate-vertex triangles, merges adjacent identical opaque submeshes (`renderQueue < 2500`), reorders opaque triangle caches, and tightens `SkinQuality.Auto` to `Bone1` / `Bone2` where exact.
- **Conservative PhysBone Collider Pruning**: Prunes static sphere colliders only when both PhysBone root and collider share a rigid ancestor with no intervening Humanoid joints, PhysBones, constraints, or animations.
- **Constant Animation Curve Collapse**: Collapses redundant flat constant keyframes in NDMF-cloned clips without touching original `.anim` assets.
- **Ecosystem Compatibility**: Runs after Modular Avatar, VRCFury, TexTransTool, and Avatar Optimizer (AAO). Automatically skips `Cloth`, transparent meshes, animated paths, and externally referenced `SkinnedMeshRenderer` components.

## Installation (ALCOM / Unity)

1. Clone or download this repository.
2. In **ALCOM**, open your VRChat Avatar project (`Unity 2022.3.22f1`, VRChat SDK Avatars `>= 3.7.0`, NDMF `>= 1.5.0`).
3. Add `Packages/com.zeroloss.optimizer` as a local VPM package (or copy it into your Unity project's `Packages/` folder).
4. In Unity, select your avatar in the Hierarchy and click `Tools > ZeroLoss > 選択中のアバターを1クリック軽量化`.
5. Upload your avatar to VRChat as usual.

## Platform Support

- **Linux (x86_64)**: Uses the bundled Rust AVX2/scalar native library (`Editor/Plugins/x86_64/libzeroloss_native.so`).
- **Windows / macOS / ARM64**: Automatically uses an identical managed C# fallback out of the box (no native DLL required; CI builds Windows/Linux/macOS binaries from `native/zeroloss_native/`).

## Caveats & Limits

- Unity 2022.3 stores BlendShape deltas sparsely on GPU compute skinning; BlendShape splitting reduces BlendShape-evaluated vertex count and per-SMR uploaded bone matrices rather than dense delta memory, and is automatically skipped whenever splitting would worsen VRChat Performance Rank thresholds (Skinned Mesh count or Material Slots).
- Original project `.anim` assets on disk are never modified.

## Building Native Core (Optional)

```sh
cd native/zeroloss_native
cargo test
cargo build --release
```

## License

MIT
