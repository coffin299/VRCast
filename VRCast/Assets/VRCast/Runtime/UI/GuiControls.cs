using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace VRCast.UI
{
    /// <summary>
    /// 各セクションで共通の IMGUI 部品（カード、ラベル付きスライダー、巡回選択、補足文）。
    /// 見た目は UiTheme.Current（未作成なら既定スキン）に従う。
    /// </summary>
    public static class GuiControls
    {
        // ラベル列と数値列の幅
        private const float LabelWidth = 130f;
        private const float ValueWidth = 44f;

        // 選択行の < > ボタン幅と、項目名の最大表示文字数
        private const float ArrowWidth = 30f;
        private const int MaxOptionLabelLength = 32;

        // コピーボタンの幅と、「コピー済み」を出しておく秒数
        private const float CopyButtonWidth = 80f;
        private const float CopiedSeconds = 1.5f;

        // 数値欄の直前のフォーカス。離したフレームだけ、入力途中の文字を値として確定する
        private static readonly Dictionary<string, bool> FieldFocus = new Dictionary<string, bool>();

        // 最後にコピーした文字列と、「コピー済み」を消す時刻（どのタブのコピーボタンでも共通）
        private static string _copied;
        private static float _copiedUntil;

        // 説明文の下の区切り線（線を含む余白の高さと線の太さ）
        private const float DividerSpacing = 12f;
        private const float DividerThickness = 1f;

        // 描画中のカード（見出しと、カード内の説明文の通し番号）。カードの外の説明文には線を引かない
        private static bool _inCard;
        private static string _cardTitle;
        private static int _hintIndex;

        // 説明文ごとに線を引くか（カードの見出し・通し番号 → 後ろに別の部品が続くか）。
        // Layout と Repaint で配置を食い違わせないよう、Repaint で調べた結果は次のフレームの最初の Layout で反映する
        private static readonly Dictionary<(string, int), bool> Dividers = new Dictionary<(string, int), bool>();
        private static readonly Dictionary<(string, int), bool> NextDividers = new Dictionary<(string, int), bool>();
        private static int _dividerFrame = -1;

        // Repaint 中の直前の説明文（後ろに何が続くかを次の説明文・カードの終わりで調べる）
        private static bool _pendingHint;
        private static (string, int) _pendingKey;
        private static Rect _pendingRect;

        /// <summary>
        /// 横に並べるボタン用の配置指定。行の幅が足りないときに文字の幅より縮めて、パネルの右へはみ出さないようにする。
        /// </summary>
        public static readonly GUILayoutOption Shrinkable = GUILayout.MinWidth(0f);

        /// <summary>
        /// 見出し付きのカードを開始する（EndCard で閉じる）。
        /// </summary>
        public static void BeginCard(string title)
        {
            UiTheme theme = UiTheme.Current;
            // カードは内容列の幅いっぱいにそろえる（短いカードだけ狭くならないように）
            GUILayout.BeginVertical(theme != null ? theme.Card : GUI.skin.box, GUILayout.ExpandWidth(true));
            GUILayout.Label(title, theme != null ? theme.SectionTitle : GUI.skin.label);
            EnterCard(title);
        }

        public static void EndCard()
        {
            // カードの最後の説明文には線を引かない（後ろに何も無いことを記録する）
            ResolvePendingHint();
            _inCard = false;
            GUILayout.EndVertical();
        }

        private static void EnterCard(string title)
        {
            // 前のフレームの Repaint で調べた結果を、このフレームの最初の Layout で反映する
            if (Event.current.type == EventType.Layout && Time.frameCount != _dividerFrame)
            {
                _dividerFrame = Time.frameCount;
                foreach (KeyValuePair<(string, int), bool> entry in NextDividers)
                {
                    Dividers[entry.Key] = entry.Value;
                }

                NextDividers.Clear();
            }

            _inCard = true;
            _cardTitle = title;
            _hintIndex = 0;
            _pendingHint = false;
        }

        private static void ResolvePendingHint()
        {
            // 直前の説明文の後ろに別の部品が描かれていれば線を引く（説明文が続く・カードの終わりなら引かない）
            if (!_pendingHint || Event.current.type != EventType.Repaint)
            {
                return;
            }

            NextDividers[_pendingKey] = GUILayoutUtility.GetLastRect() != _pendingRect;
            _pendingHint = false;
        }

        /// <summary>
        /// カード内の項目のまとまりを区切る小見出し。
        /// </summary>
        public static void SubHeading(string text)
        {
            UiTheme theme = UiTheme.Current;
            GUILayout.Label(text, theme != null ? theme.SubTitle : GUI.skin.label);
        }

        /// <summary>
        /// 手順のカードを開始する（「1. 見出し」と、右端に完了 / 未完了の表示。EndCard で閉じる）。
        /// done が null の手順（アプリ側で確認できない操作）は状態を出さない。
        /// </summary>
        public static void BeginStep(int number, string title, bool? done)
        {
            UiTheme theme = UiTheme.Current;
            GUILayout.BeginVertical(theme != null ? theme.Card : GUI.skin.box, GUILayout.ExpandWidth(true));
            EnterCard(title);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{number}. {title}", theme != null ? theme.SectionTitle : GUI.skin.label);
            GUILayout.FlexibleSpace();

            // 完了は緑、未完了は控えめな文字
            if (done == true)
            {
                GUILayout.Label(Loc.T("Done", "完了", "완료", "已完成", "已完成"), theme != null ? theme.Success : GUI.skin.label);
            }
            else if (done == false)
            {
                GUILayout.Label(Loc.T("To do", "未完了", "미완료", "未完成", "未完成"), theme != null ? theme.Hint : GUI.skin.label);
            }

            GUILayout.EndHorizontal();
        }

        /// <summary>
        /// 取り返しのつかない操作用の赤いボタン。押されたら true。
        /// </summary>
        public static bool DangerButton(string text, params GUILayoutOption[] options)
        {
            UiTheme theme = UiTheme.Current;
            return GUILayout.Button(text, theme != null ? theme.Danger : GUI.skin.button, options);
        }

        /// <summary>
        /// 補足・状態表示用の控えめな文字。カード内では、後ろに別の部品が続くとき下に区切り線を引き、
        /// 説明文がどの項目のものか（上の項目）を分かるようにする（注意文が続くときは間に線を引かない）。
        /// </summary>
        public static void Hint(string text)
        {
            DrawCardNote(text, theme => theme != null ? theme.Hint : GUI.skin.label, continuePrevious: false);
        }

        // 色タグ付きの補足。テーマが替わったら作り直す
        private static GUIStyle _richHint;
        private static UiTheme _richHintTheme;
        // テーマが無いときの色タグ付き補足
        private static GUIStyle _richHintFallback;

        /// <summary>
        /// 補足と同じ見た目で、文字の途中に色を付けられる。認識表示など一部だけ色を変えるときに使う。
        /// </summary>
        public static void HintRich(string text)
        {
            DrawCardNote(text, RichHintStyle, continuePrevious: false);
        }

        private static GUIStyle RichHintStyle(UiTheme theme)
        {
            if (theme == null)
            {
                if (_richHintFallback == null)
                {
                    // テーマが無いときも色タグだけは効かせる
                    _richHintFallback = new GUIStyle(GUI.skin.label) { richText = true };
                }

                return _richHintFallback;
            }

            if (_richHint == null || _richHintTheme != theme)
            {
                // Hint の大きさ・色を保ったまま、色タグを解釈する
                _richHint = new GUIStyle(theme.Hint) { richText = true };
                _richHintTheme = theme;
            }

            return _richHint;
        }

        /// <summary>
        /// 状態の 1 行（ok なら緑、そうでなければ控えめな文字。大きさは同じで、切り替わっても UI がずれない）。
        /// </summary>
        public static void Status(string text, bool ok)
        {
            UiTheme theme = UiTheme.Current;
            GUIStyle style = theme == null ? GUI.skin.label : ok ? theme.HintSuccess : theme.Hint;
            GUILayout.Label(text, style);
        }

        /// <summary>
        /// 注意の 1 行（黄色の太字。設定の競合など、動くが意図と違うかもしれない状態）。
        /// 直前の説明文の続きとして扱い、間に区切り線は引かない。
        /// </summary>
        public static void Warning(string text)
        {
            DrawCardNote(text, theme => theme != null ? theme.WarningText : GUI.skin.label, continuePrevious: true);
        }

        /// <summary>
        /// 制限・失敗などの 1 行（テーマの赤。折り返しあり）。
        /// 直前の説明文の続きとして扱い、間に区切り線は引かない。
        /// </summary>
        public static void Error(string text)
        {
            DrawCardNote(text, theme => theme != null ? theme.ErrorWrapped : GUI.skin.label, continuePrevious: true);
        }

        /// <summary>
        /// カード内の説明・注意。continuePrevious なら直前の説明の下に線を入れず同じまとまりにする。
        /// </summary>
        private static void DrawCardNote(string text, System.Func<UiTheme, GUIStyle> styleOf, bool continuePrevious)
        {
            if (continuePrevious && _pendingHint)
            {
                // 直前の Hint / Note の続き → 間の線は無し
                if (Event.current.type == EventType.Repaint)
                {
                    NextDividers[_pendingKey] = false;
                }

                _pendingHint = false;
            }
            else
            {
                // 直前の説明文の続きかどうかを先に調べる（説明文が続くときは間に線を引かない）
                ResolvePendingHint();
            }

            UiTheme theme = UiTheme.Current;
            // 長い説明がスクロール内容の幅を押し広げて右が見切れないよう、親の幅に合わせて折り返す
            GUILayout.Label(text, styleOf(theme), GUILayout.MinWidth(0f), GUILayout.ExpandWidth(true));
            if (!_inCard)
            {
                return;
            }

            // 前のフレームで後ろに部品が続いていた説明文だけ線の余白を取る（初めて描く説明文は線ありとみなす）
            (string, int) key = (_cardTitle, _hintIndex++);
            bool divider = !Dividers.TryGetValue(key, out bool known) || known;
            Rect label = Event.current.type == EventType.Repaint ? GUILayoutUtility.GetLastRect() : default;
            if (divider)
            {
                GUILayout.Space(DividerSpacing);
            }

            if (Event.current.type != EventType.Repaint)
            {
                return;
            }

            // 余白の中央に、説明文と同じ幅の線を引く
            if (divider)
            {
                Color previous = GUI.color;
                GUI.color = theme != null ? theme.Divider : Color.gray;
                GUIStyle style = styleOf(theme);
                float y = label.yMax + style.margin.bottom + DividerSpacing * 0.5f;
                GUI.DrawTexture(new Rect(label.x, Mathf.Round(y), label.width, DividerThickness), Texture2D.whiteTexture);
                GUI.color = previous;
            }

            // 後ろに何が続くかは次の説明文・カードの終わりで調べる
            _pendingHint = true;
            _pendingKey = key;
            _pendingRect = GUILayoutUtility.GetLastRect();
        }

        /// <summary>
        /// 直前の説明と、その後ろの部品をひとまとまりにし、まとまりの下へ区切り線を引く。
        /// </summary>
        public static void EndHintGroup()
        {
            // 説明の直下の線は消し、後ろのボタンと同じまとまりにする
            if (_pendingHint && Event.current.type == EventType.Repaint)
            {
                NextDividers[_pendingKey] = false;
            }

            // このまとまりの後ろは、次の部品が線の有無を決める
            Rect group = _pendingRect;
            _pendingHint = false;

            if (!_inCard)
            {
                return;
            }

            // ボタンの下に、説明文と同じ幅の線を引く余白を取る
            Rect last = Event.current.type == EventType.Repaint ? GUILayoutUtility.GetLastRect() : default;
            GUILayout.Space(DividerSpacing);
            if (Event.current.type != EventType.Repaint)
            {
                return;
            }

            UiTheme theme = UiTheme.Current;
            Color previous = GUI.color;
            GUI.color = theme != null ? theme.Divider : Color.gray;
            float y = last.yMax + DividerSpacing * 0.5f;
            float x = group.width > 0f ? group.x : last.x;
            float width = group.width > 0f ? group.width : last.width;
            GUI.DrawTexture(new Rect(x, Mathf.Round(y), width, DividerThickness), Texture2D.whiteTexture);
            GUI.color = previous;
        }

        /// <summary>
        /// ラベル + ボタンの 1 行を描画し、ボタンが押されたら true。
        /// </summary>
        public static bool LabeledButton(string label, string text)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            bool pressed = GUILayout.Button(text, Shrinkable);
            GUILayout.EndHorizontal();
            return pressed;
        }

        /// <summary>
        /// ラベル + 横に並べた複数のボタンの 1 行を描画し、押されたボタンの番号を返す（押されなければ -1）。
        /// </summary>
        public static int LabeledButtons(string label, IReadOnlyList<string> texts)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            int pressed = -1;
            for (int i = 0; i < texts.Count; i++)
            {
                // 幅は行の中で分け合う（数が多いほど 1 つが狭くなる）
                if (GUILayout.Button(texts[i], Shrinkable))
                {
                    pressed = i;
                }
            }

            GUILayout.EndHorizontal();
            return pressed;
        }

        /// <summary>
        /// ラベル + 横に並べた選択ボタン（選択中はアクセント色）の 1 行を描画し、選択後の番号を返す。
        /// </summary>
        public static int LabeledChoice(string label, IReadOnlyList<string> texts, int selected)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth), GUILayout.MinWidth(0f));
            for (int i = 0; i < texts.Count; i++)
            {
                // 選択中でないボタンを押したらその番号にする
                if (GUILayout.Toggle(selected == i, texts[i], GUI.skin.button, Shrinkable) && selected != i)
                {
                    selected = i;
                }
            }

            GUILayout.EndHorizontal();
            return selected;
        }

        /// <summary>
        /// value をクリップボードへコピーするボタン（押した直後だけ「コピー済み」と表示）。
        /// </summary>
        public static void CopyButton(string value)
        {
            // 同じ文字列を直前にコピーしていれば「コピー済み」を出す
            bool justCopied = _copied == value && Time.unscaledTime < _copiedUntil;
            if (GUILayout.Button(justCopied
                    ? Loc.T("Copied", "コピー済み", "복사됨", "已复制", "已複製")
                    : Loc.T("Copy", "コピー", "복사", "复制", "複製"), GUILayout.Width(CopyButtonWidth)))
            {
                // コピーして、表示を切り替える時刻を覚える
                GUIUtility.systemCopyBuffer = value;
                _copied = value;
                _copiedUntil = Time.unscaledTime + CopiedSeconds;
            }
        }

        /// <summary>
        /// ラベル + 文字の入力欄の 1 行を描画し、入力後の文字列を返す。
        /// </summary>
        public static string TextField(string label, string text, int maxLength)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            string result = GUILayout.TextField(text ?? string.Empty, maxLength);
            GUILayout.EndHorizontal();
            return result;
        }

        /// <summary>
        /// ラベル + ポート番号の入力欄の 1 行を描画する。input は入力途中の文字列（呼び出し側で保持）。
        /// 範囲内の数値になったときだけその値を、それ以外は current を返す。
        /// </summary>
        public static int PortField(string label, ref string input, int current, int min, int max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            input = GUILayout.TextField(input, 5);
            GUILayout.EndHorizontal();

            // 入力途中（空・範囲外）は今の値のまま
            return int.TryParse(input, out int port) && port >= min && port <= max ? port : current;
        }

        /// <summary>
        /// ラベル + スライダー + 数値（format の書式）の 1 行を描画し、操作後の値を返す。
        /// </summary>
        public static float Slider(string label, float value, float min, float max, string format = "F2")
        {
            UiTheme theme = UiTheme.Current;
            GUILayout.BeginHorizontal();
            // 長いラベルでも行の最小幅を押し広げない（あふれた分は Overflow で描く）
            GUILayout.Label(label, GUILayout.Width(LabelWidth), GUILayout.MinWidth(0f));
            float result = GUILayout.HorizontalSlider(value, min, max, Shrinkable);
            GUILayout.Label(result.ToString(format), theme != null ? theme.Value : GUI.skin.label, GUILayout.Width(ValueWidth));
            GUILayout.EndHorizontal();
            return result;
        }

        /// <summary>
        /// ラベル + スライダー + 数値欄。ドラッグでも、欄へ数値を入れても変えられる（Enter か欄を離すと確定）。
        /// input は入力途中の文字列（呼び出し側で保持）。controlName はフォーカス判定に使う。
        /// format は欄に出すときの書式（未指定は小数を必要な桁だけ）。
        /// labelWidth が 0 以下なら通常のラベル幅。resetButton なら 🔄 で resetTo に戻す。
        /// </summary>
        public static float SliderOrField(string label, float value, float min, float max, ref string input,
            string controlName, string format = "0.#", float labelWidth = 0f, bool resetButton = false, float resetTo = 0f)
        {
            bool focused = GUI.GetNameOfFocusedControl() == controlName;
            bool wasFocused = FieldFocus.TryGetValue(controlName, out bool previous) && previous;
            if (wasFocused && !focused && TryParseField(input, out float pending))
            {
                value = Mathf.Clamp(pending, min, max);
            }

            FieldFocus[controlName] = focused;
            if (!focused)
            {
                input = value.ToString(format, CultureInfo.CurrentCulture);
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(labelWidth > 0f ? labelWidth : LabelWidth), GUILayout.MinWidth(0f));
            float slid = GUILayout.HorizontalSlider(value, min, max, Shrinkable);
            GUI.SetNextControlName(controlName);
            input = GUILayout.TextField(input ?? string.Empty, 12, GUILayout.Width(64f));
            bool reset = resetButton && GUILayout.Button("\U0001F504", EmojiButton(), GUILayout.Width(28f));
            GUILayout.EndHorizontal();
            if (reset)
            {
                value = Mathf.Clamp(resetTo, min, max);
                GUIUtility.keyboardControl = 0;
                FieldFocus[controlName] = false;
                input = value.ToString(format, CultureInfo.CurrentCulture);
                return value;
            }

            // Enter で確定して欄を離す（範囲外は端へ寄せる）
            Event current = Event.current;
            if (focused && current != null && current.type == EventType.KeyDown
                && (current.keyCode == KeyCode.Return || current.keyCode == KeyCode.KeypadEnter))
            {
                if (TryParseField(input, out float entered))
                {
                    value = Mathf.Clamp(entered, min, max);
                }

                GUIUtility.keyboardControl = 0;
                FieldFocus[controlName] = false;
                input = value.ToString(format, CultureInfo.CurrentCulture);
                current.Use();
                return value;
            }

            if (focused && TryParseField(input, out float typed) && typed >= min && typed <= max)
            {
                return typed;
            }

            // 欄を編集中でなければ、スライダーの動きを値にする
            if (!focused && !Mathf.Approximately(slid, value))
            {
                return Mathf.Clamp(slid, min, max);
            }

            return value;
        }

        private static bool TryParseField(string input, out float value)
        {
            return float.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        }

        // 絵文字ボタン用（Yu Gothic には絵文字が無い）
        private static Font _emojiFont;
        private static GUIStyle _emojiButton;

        private static GUIStyle EmojiButton()
        {
            // 通常のフォントには絵文字が無いので、ボタンのときだけ絵文字フォントを使う
            if (_emojiFont == null)
            {
                _emojiFont = Font.CreateDynamicFontFromOSFont("Segoe UI Emoji", 13);
            }

            if (_emojiButton == null)
            {
                _emojiButton = new GUIStyle(GUI.skin.button)
                {
                    font = _emojiFont,
                    fontSize = 12,
                    alignment = TextAnchor.MiddleCenter,
                    padding = new RectOffset(0, 0, 1, 0),
                };
            }

            return _emojiButton;
        }

        /// <summary>
        /// ラベル + &lt; 候補名 &gt; の 1 行を描画し、選択後のインデックスを返す。
        /// noneLabel を渡すと -1（「なし」・既定）も選択肢に含める。候補外のインデックスは「なし」として表示する。
        /// </summary>
        public static int Selector(string label, IReadOnlyList<string> options, int index, string noneLabel)
        {
            // 巡回範囲（「なし」を含むなら -1 から）
            int min = noneLabel != null ? -1 : 0;
            int max = options.Count - 1;

            GUILayout.BeginHorizontal();
            if (label != null)
            {
                GUILayout.Label(label, GUILayout.Width(LabelWidth));
            }

            // 前の候補へ（先頭の前は末尾）
            if (GUILayout.Button("<", GUILayout.Width(ArrowWidth)) && max >= min)
            {
                index = index <= min || index > max ? max : index - 1;
            }

            // 現在の候補名（範囲外は「なし」表示、長い名前は省略）
            string text = index >= 0 && index <= max ? options[index] : noneLabel ?? "-";
            if (text.Length > MaxOptionLabelLength)
            {
                text = text.Substring(0, MaxOptionLabelLength - 1) + "…";
            }

            UiTheme theme = UiTheme.Current;
            GUILayout.Label(text, theme != null ? theme.Centered : GUI.skin.label, GUILayout.ExpandWidth(true), Shrinkable);

            // 次の候補へ（末尾の次は先頭）
            if (GUILayout.Button(">", GUILayout.Width(ArrowWidth)) && max >= min)
            {
                index = index >= max || index < min ? min : index + 1;
            }

            GUILayout.EndHorizontal();
            return index;
        }

        /// <summary>
        /// ロック中は OFF と表示して操作できない。戻り値は保存されている値のまま。
        /// </summary>
        public static bool ToggleUnlessLocked(bool value, bool locked, string label)
        {
            bool enabled = GUI.enabled;
            if (locked)
            {
                GUI.enabled = false;
            }

            bool shown = GUILayout.Toggle(locked ? false : value, label);
            GUI.enabled = enabled;
            return locked ? value : shown;
        }

        /// <summary>
        /// 列挙値を巡回選択する（labels は列挙値の並び順）。
        /// </summary>
        public static int EnumSelector(string label, string[] labels, int current)
        {
            // 範囲外の選択（「なし」）は起こらないので、変わったときだけ新しい値を返す
            int selected = Selector(label, labels, current, null);
            return selected >= 0 ? selected : current;
        }
    }
}
