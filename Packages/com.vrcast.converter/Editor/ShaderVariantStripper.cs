using System.Collections.Generic;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace VRCast.Converter.Editor
{
    /// <summary>
    /// AssetBundle 書き出しのあいだだけ、VRCast が使わないシェーダーバリアントをコンパイル前に除く。
    /// lilToon 等はライトマップ／フォグ／ポイントライトの組み合わせで数千通りになり、
    /// 書き出しが CPU を使い切って長時間止まる。アプリは平行光源・影・ライトプローブだけを使う。
    /// 書き出し以外では何もしない（利用者のプロジェクトのビルドを変えない）。
    /// </summary>
    internal sealed class ShaderVariantStripper : IPreprocessShaders
    {
        // VRCast が実行時に立てないキーワード名（Built-in RP）
        private static readonly string[] UnusedKeywordNames =
        {
            "LIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "DYNAMICLIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "SHADOWS_SHADOWMASK",
            "FOG_LINEAR",
            "FOG_EXP",
            "FOG_EXP2",
            "POINT",
            "POINT_COOKIE",
            "SPOT",
            "DIRECTIONAL_COOKIE",
            "SHADOWS_CUBE",
            "SHADOWS_DEPTH",
            "STEREO_INSTANCING_ON",
            "STEREO_MULTIVIEW_ON",
            "STEREO_CUBEMAP_RENDER_ON",
            "UNITY_SINGLE_PASS_STEREO",
        };

        // 初回の削り込み時に作る（Editor 起動直後の型初期化で ShaderKeyword を触らない）
        private static ShaderKeyword[] _unusedKeywords;

        // 書き出し中だけ true。Unity が型を拾って常駐させるため、フラグで範囲を限る
        private static bool _active;

        // 今回の書き出しで除いたバリアント数（ログ用）
        private static int _strippedCount;

        /// <summary>
        /// ほかの前処理より後に動かし、残った組み合わせから未使用分を除く。
        /// </summary>
        public int callbackOrder => 1000;

        /// <summary>
        /// 今回の書き出しでコンパイル対象から外したバリアント数。
        /// </summary>
        public static int StrippedCount => _strippedCount;

        /// <summary>
        /// 書き出し開始時に呼び、以降の AssetBundle ビルドで削り込みを有効にする。
        /// </summary>
        public static void Begin()
        {
            // フラグを立て、件数をゼロから数え直す
            _active = true;
            _strippedCount = 0;
        }

        /// <summary>
        /// 書き出し終了時に呼び、削り込みを止める。
        /// </summary>
        public static void End()
        {
            // プロジェクトの通常ビルドへ影響を残さない
            _active = false;
        }

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            // 書き出し以外、または対象が無ければ触らない
            if (!_active || data == null || data.Count == 0)
            {
                return;
            }

            // 残す件数を先に数え、全部消えてしまう Pass は元のままにする
            int keepCount = 0;
            for (int i = 0; i < data.Count; i++)
            {
                if (!UsesUnusedKeyword(data[i].shaderKeywordSet))
                {
                    keepCount++;
                }
            }

            // 1 件も残らない、または削るものが無いときは触らない
            if (keepCount == 0 || keepCount == data.Count)
            {
                return;
            }

            // 後ろから除く（RemoveAt しても未確認の添字がずれない）
            for (int i = data.Count - 1; i >= 0; i--)
            {
                if (UsesUnusedKeyword(data[i].shaderKeywordSet))
                {
                    data.RemoveAt(i);
                    _strippedCount++;
                }
            }
        }

        private static bool UsesUnusedKeyword(ShaderKeywordSet keywordSet)
        {
            ShaderKeyword[] unused = GetUnusedKeywords();
            // 未使用キーワードが 1 つでも立っていれば、その組み合わせはアプリで使わない
            for (int i = 0; i < unused.Length; i++)
            {
                if (keywordSet.IsEnabled(unused[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static ShaderKeyword[] GetUnusedKeywords()
        {
            if (_unusedKeywords != null)
            {
                return _unusedKeywords;
            }

            // グローバルキーワードとして一度だけ生成する
            _unusedKeywords = new ShaderKeyword[UnusedKeywordNames.Length];
            for (int i = 0; i < UnusedKeywordNames.Length; i++)
            {
                _unusedKeywords[i] = new ShaderKeyword(UnusedKeywordNames[i]);
            }

            return _unusedKeywords;
        }
    }
}
