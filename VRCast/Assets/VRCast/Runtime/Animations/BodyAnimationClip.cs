using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Animations
{
    /// <summary>
    /// 全身プレビュー用の .anim（Unity のテキスト形式の AnimationClip）の読み取り失敗理由。
    /// </summary>
    public enum BodyAnimationError
    {
        None,
        ReadFailed,
        TooLarge,
        NotText,
        NotAnimationClip,
        Malformed,
        NoTransformCurves,
    }

    /// <summary>
    /// .anim（Unity のテキスト形式）から読んだ、Transform のローカル回転・位置のカーブ。
    /// ビルドでは .anim を Unity の機能で読み込めないため、テキストを読んで classID 4 の
    /// m_LocalRotation / m_LocalPosition のカーブだけを使う（.anim生成の書き出し形式）。
    /// </summary>
    public sealed class BodyAnimationClip
    {
        // 読み込むファイルの大きさの上限（バイト）。
        // 全身.anim はボーン×回転4成分×全フレームの YAML になり非常に大きくなる想定。
        // File.ReadAllBytes が扱える上限（約 2 GiB）まで許可する
        public const long MaxFileBytes = int.MaxValue;

        private const int BinaryProbeBytes = 8192;
        private const int TransformClassId = 4;

        private static readonly Regex InfinityValue = new Regex(@":[ \t]+(-?)Infinity\b");
        private static readonly Regex NaNValue = new Regex(@":[ \t]+NaN\b");
        private const float InfinityStandIn = 1e38f;

        /// <summary>1 ボーン分のローカル回転・位置カーブ（無い成分は null）。</summary>
        public sealed class BoneTrack
        {
            public string Path { get; }
            public AnimationCurve RotationX { get; }
            public AnimationCurve RotationY { get; }
            public AnimationCurve RotationZ { get; }
            public AnimationCurve RotationW { get; }
            public AnimationCurve PositionX { get; }
            public AnimationCurve PositionY { get; }
            public AnimationCurve PositionZ { get; }

            public bool HasRotation => RotationX != null && RotationY != null && RotationZ != null && RotationW != null;
            public bool HasPosition => PositionX != null || PositionY != null || PositionZ != null;

            public BoneTrack(string path, AnimationCurve rx, AnimationCurve ry, AnimationCurve rz, AnimationCurve rw,
                AnimationCurve px, AnimationCurve py, AnimationCurve pz)
            {
                Path = path;
                RotationX = rx;
                RotationY = ry;
                RotationZ = rz;
                RotationW = rw;
                PositionX = px;
                PositionY = py;
                PositionZ = pz;
            }

            /// <summary>時刻 time のローカル回転（正規化済み。回転カーブが無ければ identity）。</summary>
            public Quaternion SampleRotation(float time)
            {
                if (!HasRotation) return Quaternion.identity;
                var q = new Quaternion(
                    RotationX.Evaluate(time), RotationY.Evaluate(time),
                    RotationZ.Evaluate(time), RotationW.Evaluate(time));
                float mag = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
                return mag > 1e-8f
                    ? new Quaternion(q.x / mag, q.y / mag, q.z / mag, q.w / mag)
                    : Quaternion.identity;
            }

            /// <summary>時刻 time のローカル位置（無い軸は fallback の値）。</summary>
            public Vector3 SamplePosition(float time, Vector3 fallback)
            {
                return new Vector3(
                    PositionX != null ? PositionX.Evaluate(time) : fallback.x,
                    PositionY != null ? PositionY.Evaluate(time) : fallback.y,
                    PositionZ != null ? PositionZ.Evaluate(time) : fallback.z);
            }
        }

        private readonly List<BoneTrack> _tracks;

        public IReadOnlyList<BoneTrack> Tracks => _tracks;

        /// <summary>クリップの長さ（秒。最後のキーの時刻）。</summary>
        public float Length { get; }

        private BodyAnimationClip(List<BoneTrack> tracks, float length)
        {
            _tracks = tracks;
            Length = length;
        }

        /// <summary>.anim ファイルを読む。</summary>
        public static bool TryLoad(string path, out BodyAnimationClip clip, out BodyAnimationError error)
        {
            clip = null;
            byte[] bytes;
            try
            {
                if (new FileInfo(path).Length > MaxFileBytes)
                {
                    error = BodyAnimationError.TooLarge;
                    return false;
                }

                bytes = File.ReadAllBytes(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException
                || e is NotSupportedException)
            {
                error = BodyAnimationError.ReadFailed;
                return false;
            }

            int probe = Math.Min(bytes.Length, BinaryProbeBytes);
            for (int i = 0; i < probe; i++)
            {
                if (bytes[i] == 0)
                {
                    error = BodyAnimationError.NotText;
                    return false;
                }
            }

            return TryParse(Encoding.UTF8.GetString(bytes), out clip, out error);
        }

        /// <summary>.anim のテキストを読む。Transform のカーブが 1 つも無ければ false。</summary>
        public static bool TryParse(string text, out BodyAnimationClip clip, out BodyAnimationError error)
        {
            clip = null;
            if (string.IsNullOrEmpty(text))
            {
                error = BodyAnimationError.Malformed;
                return false;
            }

            var body = new StringBuilder(text.Length);
            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.TrimStart();
                if (!trimmed.StartsWith("%", StringComparison.Ordinal) && !trimmed.StartsWith("---", StringComparison.Ordinal))
                    body.Append(line).Append('\n');
            }

            string yaml = NaNValue.Replace(InfinityValue.Replace(body.ToString(), ": ${1}1e38"), ": 0");
            if (!SimpleYaml.TryToJson(yaml, out string json))
            {
                error = BodyAnimationError.Malformed;
                return false;
            }

            if (!JsonObjectText.TryParseObject(json, out var root) || !root.Exists(member => member.Key == "AnimationClip"))
            {
                error = BodyAnimationError.NotAnimationClip;
                return false;
            }

            AnimDocument document;
            try
            {
                document = JsonUtility.FromJson<AnimDocument>(json);
            }
            catch (ArgumentException)
            {
                error = BodyAnimationError.Malformed;
                return false;
            }

            if (document?.AnimationClip == null)
            {
                error = BodyAnimationError.NotAnimationClip;
                return false;
            }

            // 実行時用（m_FloatCurves）を優先し、無ければエディター用（.anim生成の書き出し先）
            List<BoneTrack> tracks = ReadTracks(document.AnimationClip.m_FloatCurves, out float length);
            if (tracks.Count == 0)
                tracks = ReadTracks(document.AnimationClip.m_EditorCurves, out length);

            if (tracks.Count == 0)
            {
                error = BodyAnimationError.NoTransformCurves;
                return false;
            }

            clip = new BodyAnimationClip(tracks, length);
            error = BodyAnimationError.None;
            return true;
        }

        private static List<BoneTrack> ReadTracks(List<AnimFloatCurve> curves, out float length)
        {
            var byPath = new Dictionary<string, CurveSet>();
            length = 0f;
            if (curves == null) return new List<BoneTrack>();

            foreach (AnimFloatCurve entry in curves)
            {
                if (entry == null || entry.classID != TransformClassId || string.IsNullOrEmpty(entry.attribute)
                    || entry.curve?.m_Curve == null || entry.curve.m_Curve.Count == 0)
                    continue;

                string path = entry.path ?? string.Empty;
                if (!byPath.TryGetValue(path, out CurveSet set))
                {
                    set = new CurveSet();
                    byPath[path] = set;
                }

                AnimationCurve curve = ToCurve(entry.curve.m_Curve, ref length);
                switch (entry.attribute)
                {
                    case "m_LocalRotation.x": set.Rx = curve; break;
                    case "m_LocalRotation.y": set.Ry = curve; break;
                    case "m_LocalRotation.z": set.Rz = curve; break;
                    case "m_LocalRotation.w": set.Rw = curve; break;
                    case "m_LocalPosition.x": set.Px = curve; break;
                    case "m_LocalPosition.y": set.Py = curve; break;
                    case "m_LocalPosition.z": set.Pz = curve; break;
                }
            }

            var tracks = new List<BoneTrack>(byPath.Count);
            foreach (KeyValuePair<string, CurveSet> pair in byPath)
            {
                CurveSet set = pair.Value;
                bool hasRotation = set.Rx != null && set.Ry != null && set.Rz != null && set.Rw != null;
                bool hasPosition = set.Px != null || set.Py != null || set.Pz != null;
                if (!hasRotation && !hasPosition) continue;
                tracks.Add(new BoneTrack(pair.Key, set.Rx, set.Ry, set.Rz, set.Rw, set.Px, set.Py, set.Pz));
            }

            return tracks;
        }

        private static AnimationCurve ToCurve(List<AnimKey> keys, ref float length)
        {
            var frames = new Keyframe[keys.Count];
            for (int i = 0; i < keys.Count; i++)
            {
                AnimKey key = keys[i];
                frames[i] = new Keyframe(key.time, key.value, RestoreInfinity(key.inSlope), RestoreInfinity(key.outSlope),
                    key.inWeight, key.outWeight)
                {
                    weightedMode = (WeightedMode)key.weightedMode,
                };
                length = Mathf.Max(length, key.time);
            }

            return new AnimationCurve(frames);
        }

        private static float RestoreInfinity(float slope)
        {
            return slope >= InfinityStandIn * 0.5f ? float.PositiveInfinity
                : slope <= -InfinityStandIn * 0.5f ? float.NegativeInfinity
                : slope;
        }

        private sealed class CurveSet
        {
            public AnimationCurve Rx, Ry, Rz, Rw, Px, Py, Pz;
        }

#pragma warning disable 0649
        [Serializable]
        private class AnimDocument
        {
            public AnimClipData AnimationClip;
        }

        [Serializable]
        private class AnimClipData
        {
            public List<AnimFloatCurve> m_FloatCurves;
            public List<AnimFloatCurve> m_EditorCurves;
        }

        [Serializable]
        private class AnimFloatCurve
        {
            public AnimCurveData curve;
            public string attribute;
            public string path;
            public int classID;
        }

        [Serializable]
        private class AnimCurveData
        {
            public List<AnimKey> m_Curve;
        }

        [Serializable]
        private class AnimKey
        {
            public float time;
            public float value;
            public float inSlope;
            public float outSlope;
            public int weightedMode;
            public float inWeight;
            public float outWeight;
        }
#pragma warning restore 0649
    }
}
