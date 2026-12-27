using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ZeroLoss.Editor
{
    /// <summary>
    /// Beginner-friendly Custom Inspector & 1-click menu for ZeroLossOptimizer.
    /// Never modifies Prefab assets on disk, supports Undo and multi-select cleanly.
    /// </summary>
    [CustomEditor(typeof(ZeroLossOptimizer))]
    [CanEditMultipleObjects]
    public sealed class ZeroLossOptimizerEditor : UnityEditor.Editor
    {
        private bool _showAdvanced;
        private int _previewTargetId;
        private ZeroLossPreviewStats? _lastPreview;

        private void OnEnable()
        {
            _lastPreview = null;
            _previewTargetId = 0;
        }

        public override void OnInspectorGUI()
        {
            var opt = (ZeroLossOptimizer)target;
            var avatarRoot = FindAvatarRoot(opt.gameObject);
            int curId = avatarRoot != null ? avatarRoot.GetInstanceID() : opt.gameObject.GetInstanceID();
            if (_previewTargetId != curId)
                _lastPreview = null;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("ZeroLoss Avatar Optimizer", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "準備完了！このままVRChatにアップロードするだけで自動的に軽量化されます。\n" +
                "・元のFBX / マテリアル / アニメーション / Prefabは一切書き換えません（NDMF非破壊・完全可逆）\n" +
                "・見た目・動き・表情・ギミック・パフォーマンスランクを悪化させる箇所は自動でスキップします",
                MessageType.Info);

            if (avatarRoot == null)
            {
                EditorGUILayout.HelpBox(
                    "このオブジェクトには VRCAvatarDescriptor が見つかりません。アバターのルートに付けてください。",
                    MessageType.Warning);
            }
            else if (avatarRoot != opt.gameObject)
            {
                EditorGUILayout.HelpBox(
                    $"アバターのルート「{avatarRoot.name}」に付けるのがおすすめです。",
                    MessageType.Warning);
            }

            if (targets.Length == 1 && GUILayout.Button("このアバターの軽量化対象をチェック（読み取り専用・変更なし）", GUILayout.Height(28)))
            {
                try
                {
                    EditorUtility.DisplayProgressBar("ZeroLoss", "アバターを解析中（読み取り専用）...", 0.5f);
                    var scanRoot = avatarRoot != null ? avatarRoot : opt.gameObject;
                    _lastPreview = ZeroLossPlugin.AnalyzeReadOnly(scanRoot);
                    _previewTargetId = scanRoot.GetInstanceID();
                }
                finally
                {
                    EditorUtility.ClearProgressBar();
                }
            }

            if (_lastPreview.HasValue && _previewTargetId == curId)
            {
                var s = _lastPreview.Value;
                string backend = s.usingRustNative ? "Rust/SIMD ネイティブ" : "C# フォールバック（同等動作）";
                EditorGUILayout.HelpBox(
                    $"【事前チェック結果（シーン・アセット未変更）】\n" +
                    $"・計算エンジン: {backend}\n" +
                    $"・OFF機能/幽霊テクスチャスロット解除対象: {s.unusedMaterialTexSlots} 箇所\n" +
                    $"・単色テクスチャ4x4極小化対象: {s.uniformTextureCandidates} 枚 / 完全一致重複テクスチャ統合: {s.duplicateTextureCandidates} 枚 / 同一マテリアル統合: {s.duplicateMaterialCandidates} 個\n" +
                    $"・未使用ボーン配列圧縮対象: {s.boneCompactCandidates} メッシュ（計 {s.savedBoneMatrices} 本の余剰ボーン行列を削減）\n" +
                    $"・剛体メッシュ軽量化対象: {s.rigidMeshCandidates} 個 / SkinQuality軽量化対象: {s.skinQualityTightenCandidates} 個\n" +
                    $"・BlendShape分離対象: {s.blendShapeSplitCandidates} 個（静的 {s.staticVertsOutOfBlendShapes:N0} 頂点 / ランク非悪化時のみ実行）\n" +
                    $"・隣接不透明マテリアル統合: {s.mergeableAdjacentSubmeshes} 箇所 / 重複頂点三角形除去: {s.duplicateVertexTriangles} 個 / 死んだConstraint: {s.deadConstraintCandidates} 個",
                    MessageType.None);
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(4);
            _showAdvanced = EditorGUILayout.Foldout(_showAdvanced, "詳細設定（通常は触らなくてOK）", true);
            if (_showAdvanced)
            {
                EditorGUI.indentLevel++;
                DrawDefaultInspector();
                EditorGUI.indentLevel--;
            }
        }

        private static GameObject FindAvatarRoot(GameObject go)
        {
            if (go == null) return null;
            var desc = go.GetComponentInParent<VRCAvatarDescriptor>(true);
            return desc != null ? desc.gameObject : null;
        }

        [MenuItem("Tools/ZeroLoss/選択中のアバターを1クリック軽量化", false, 10)]
        [MenuItem("GameObject/ZeroLoss/このアバターを1クリック軽量化", false, 10)]
        public static void AddToSelectedAvatar(MenuCommand command)
        {
            // When invoked from GameObject context menu on multi-selection, run only once.
            if (command != null && command.context != null && Selection.gameObjects.Length > 1
                && command.context != Selection.gameObjects[0])
            {
                return;
            }

            var selected = Selection.gameObjects;
            if (selected == null || selected.Length == 0)
            {
                EditorUtility.DisplayDialog(
                    "ZeroLoss Avatar Optimizer",
                    "Hierarchy上でアバターを選択してから実行してください。",
                    "OK");
                return;
            }

            var roots = new HashSet<GameObject>();
            int skippedAssets = 0;
            foreach (var go in selected)
            {
                if (go == null) continue;
                // Never mutate Prefab assets on disk in the Project window.
                if (EditorUtility.IsPersistent(go))
                {
                    skippedAssets++;
                    continue;
                }
                var root = FindAvatarRoot(go);
                if (root != null) roots.Add(root);
            }

            if (roots.Count == 0)
            {
                string msg = skippedAssets > 0
                    ? "Projectウィンドウ上のPrefabアセットは直接変更しません。\nHierarchyに配置したアバターを選択してください。"
                    : "選択中のオブジェクトから VRCAvatarDescriptor が見つかりませんでした。\nHierarchy上のアバターを選択してください。";
                EditorUtility.DisplayDialog("ZeroLoss Avatar Optimizer", msg, "OK");
                return;
            }

            int added = 0;
            GameObject lastRoot = null;
            foreach (var root in roots)
            {
                lastRoot = root;
                if (root.GetComponent<ZeroLossOptimizer>() == null)
                {
                    Undo.AddComponent<ZeroLossOptimizer>(root);
                    added++;
                }
            }

            if (lastRoot != null) Selection.activeGameObject = lastRoot;
            Debug.Log(added > 0
                ? $"[ZeroLoss] {added} 体のアバターにセットしました。そのままVRChatへアップロードするだけで自動軽量化されます（Ctrl+Zで元に戻せます）。"
                : "[ZeroLoss] 選択中のアバターには既に ZeroLoss Avatar Optimizer が付いています。");
        }
    }
}
