using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCast.Converter.Editor
{
    /// <summary>
    /// 書き出す複製に付いた最適化ツール（AAO）の設定のうち、表情用の BlendShape を消すものと、
    /// 衣装・髪型のメッシュを 1 つにまとめてしまうものを止める。
    /// AAO の Trace and Optimize は FX で動かない BlendShape を固定・削除するため、FaceEmo で編集した後に
    /// 「アバターに適用」し直していない表情等の BlendShape が消え、アプリで表情を動かせなくなる。
    /// メッシュのマージは衣装・髪型が 1 つにまとまり、アプリの Objects タブに個別に出てこなくなるため止める。
    /// 個別の Freeze BlendShape・手動の Merge Skinned Mesh も、書き出し用の複製からは外す。
    /// 最適化ツールのアセンブリは参照せず、型名と SerializedObject で設定する（無ければ何もしない）。
    /// </summary>
    public static class OptimizerGuard
    {
        // AAO の自動最適化コンポーネント（Anatawa12.AvatarOptimizer.TraceAndOptimize。型名だけで探す）
        private const string TraceAndOptimizeTypeName = "TraceAndOptimize";

        // AAO の個別固定コンポーネント（指定した BlendShape を焼き付けて消す）
        private const string FreezeBlendShapeTypeName = "FreezeBlendShape";

        // AAO の手動のメッシュ統合コンポーネント（指定した Skinned Mesh を 1 つにまとめる）
        private const string MergeSkinnedMeshTypeName = "MergeSkinnedMesh";

        // BlendShape の最適化の設定名に含まれる語（版により optimizeBlendShape / freezeBlendShape 等）
        private const string BlendShapeKeyword = "BlendShape";

        // メッシュ統合の自動設定名に含まれる語（版により名前が違うため、Merge と Mesh の両方を含むかで判定する）
        private const string MergeKeyword = "Merge";
        private const string MeshKeyword = "Mesh";

        /// <summary>
        /// root 以下（非アクティブ含む）の BlendShape の最適化を止め、止めた設定の数を返す。NDMF の処理より前に呼ぶ。
        /// </summary>
        public static int KeepBlendShapes(GameObject root)
        {
            // 名前に BlendShape を含む ON の設定を OFF にする
            int changed = DisableSettings(root, name => Contains(name, BlendShapeKeyword));

            // 個別の Freeze BlendShape は設定を触らずコンポーネントごと外す（複製のみ）
            foreach (Component component in ReflectionUtility.FindComponents(root, FreezeBlendShapeTypeName))
            {
                Object.DestroyImmediate(component);
                changed++;
            }

            return changed;
        }

        /// <summary>
        /// root 以下（非アクティブ含む）のメッシュ統合（自動・手動）を止め、止めた設定の数を返す。NDMF の処理より前に呼ぶ。
        /// 衣装・髪型が 1 つにまとまると、アプリの Objects タブで個別に表示を切り替えられないため。
        /// </summary>
        public static int KeepMeshesSeparate(GameObject root)
        {
            // 名前に Merge と Mesh を含む ON の設定（自動のメッシュ統合）を OFF にする。ボーンの統合などは残す
            int changed = DisableSettings(root, name => Contains(name, MergeKeyword) && Contains(name, MeshKeyword));

            // 手動の Merge Skinned Mesh はコンポーネントごと外す（統合元のメッシュは元の位置に残る・複製のみ）
            foreach (Component component in ReflectionUtility.FindComponents(root, MergeSkinnedMeshTypeName))
            {
                Object.DestroyImmediate(component);
                changed++;
            }

            return changed;
        }

        /// <summary>
        /// root 以下の TraceAndOptimize の bool の設定のうち、判定に合う名前で ON のものを OFF にし、数を返す。
        /// </summary>
        private static int DisableSettings(GameObject root, Func<string, bool> isTargetName)
        {
            int changed = 0;

            // 対象の最適化コンポーネントを、非アクティブのものも含めて集める
            foreach (Component component in ReflectionUtility.FindComponents(root, TraceAndOptimizeTypeName))
            {
                // SerializedObject で設定を読み書きする（型を参照せず、名前だけで扱う）
                using (var serialized = new SerializedObject(component))
                {
                    // 直下の bool の設定を順に調べる
                    SerializedProperty property = serialized.GetIterator();
                    bool enterChildren = true;
                    while (property.NextVisible(enterChildren))
                    {
                        // 子の中には入らず、直下の設定だけを対象にする
                        enterChildren = false;

                        // bool で、ON で、判定に合う名前なら OFF にする
                        if (property.propertyType == SerializedPropertyType.Boolean && property.boolValue
                            && isTargetName(property.name))
                        {
                            // 設定を OFF にし、件数を数える
                            property.boolValue = false;
                            changed++;
                        }
                    }

                    // 複製だけを書き換える（元のアバターと Prefab には影響しない）
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
            }

            // 変えた件数を返す
            return changed;
        }

        /// <summary>
        /// 文字列が語を含むか（大文字小文字を区別しない）。
        /// </summary>
        private static bool Contains(string text, string keyword)
        {
            // 大文字小文字を無視して部分一致を調べる
            return text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
