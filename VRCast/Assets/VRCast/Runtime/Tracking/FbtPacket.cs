using System;
using System.Globalization;
using System.Text.RegularExpressions;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// モデル取得の 1 行。ItemFraction は 0 から 1。割合が無いときは -1。
    /// </summary>
    public readonly struct FbtInstallProgress
    {
        public int Index { get; }
        public int Count { get; }
        public float ItemFraction { get; }
        public string Label { get; }

        public FbtInstallProgress(int index, int count, float itemFraction, string label)
        {
            Index = index;
            Count = count;
            ItemFraction = itemFraction;
            Label = label ?? string.Empty;
        }
    }

    /// <summary>
    /// Sidecar の STATUS 行と姿勢 JSON を読む。座標変換はここを通った結果だけを使う。
    /// </summary>
    public static class FbtPacket
    {
        private static readonly Regex StepLine = new Regex(
            @"^(?<index>\d+)\s*/\s*(?<count>\d+)(?:\s+(?<label>.*))?$",
            RegexOptions.CultureInvariant);
        private static readonly Regex PercentMark = new Regex(
            @"(?<!\d)(?<percent>\d{1,3})\s*%",
            RegexOptions.CultureInvariant);
        private static readonly Regex LegacyIndex = new Regex(
            "\"index\"\\s*:\\s*(?<index>\\d+)",
            RegexOptions.CultureInvariant);
        private static readonly Regex LegacyCount = new Regex(
            "\"count\"\\s*:\\s*(?<count>\\d+)",
            RegexOptions.CultureInvariant);
        private static readonly Regex LegacyName = new Regex(
            "\"name\"\\s*:\\s*\"(?<name>[^\"]*)\"",
            RegexOptions.CultureInvariant);
        public const int ProtocolVersion = 1;

        /// <summary>
        /// STATUS: の後ろの JSON を読む。版が違えば false。
        /// </summary>
        public static bool TryParseStatus(string line, out FbtStatusMessage status)
        {
            status = null;
            if (string.IsNullOrEmpty(line))
            {
                return false;
            }

            const string prefix = "STATUS:";
            int start = line.StartsWith(prefix, StringComparison.Ordinal) ? prefix.Length : 0;
            status = JsonUtility.FromJson<FbtStatusMessage>(line.Substring(start).Trim());
            return status != null && status.version == ProtocolVersion;
        }

        /// <summary>
        /// 取得の進捗行。新しい「1/19  名前  35%」と、古い JSON の両方を読む。
        /// </summary>
        public static bool TryParseInstallProgress(string text, out FbtInstallProgress progress)
        {
            progress = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            text = text.Trim();
            if (text.StartsWith("{", StringComparison.Ordinal))
            {
                Match index = LegacyIndex.Match(text);
                Match count = LegacyCount.Match(text);
                if (!index.Success || !count.Success)
                {
                    return false;
                }

                Match name = LegacyName.Match(text);
                progress = new FbtInstallProgress(
                    int.Parse(index.Groups["index"].Value, CultureInfo.InvariantCulture),
                    int.Parse(count.Groups["count"].Value, CultureInfo.InvariantCulture),
                    -1f,
                    name.Success ? name.Groups["name"].Value : string.Empty);
                return true;
            }

            Match step = StepLine.Match(text);
            if (!step.Success)
            {
                return false;
            }

            int stepCount = int.Parse(step.Groups["count"].Value, CultureInfo.InvariantCulture);
            if (stepCount <= 0)
            {
                return false;
            }

            string label = step.Groups["label"].Success ? step.Groups["label"].Value.Trim() : string.Empty;
            float fraction = -1f;
            Match percent = PercentMark.Match(label);
            if (percent.Success
                && int.TryParse(percent.Groups["percent"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct)
                && pct <= 100)
            {
                fraction = pct / 100f;
            }

            progress = new FbtInstallProgress(
                int.Parse(step.Groups["index"].Value, CultureInfo.InvariantCulture),
                stepCount,
                fraction,
                label);
            return true;
        }

        /// <summary>役割名と画素座標を持つ全身ランドマーク方式か。</summary>
        public static bool IsLandmarkModel(string model)
        {
            return model == "mediapipe_blazepose" || model == "rtmw3d";
        }

        /// <summary>
        /// 姿勢の JSON を Unity 座標のフレームにする。関節が無くても、版が合えば true。
        /// </summary>
        public static bool TryParseFrame(string json, out FbtFrame frame)
        {
            frame = null;
            if (string.IsNullOrEmpty(json))
            {
                return false;
            }

            FbtFrameMessage message = JsonUtility.FromJson<FbtFrameMessage>(json);
            if (message == null || message.version != ProtocolVersion)
            {
                return false;
            }

            var joints = new FbtJoint[message.joints != null ? message.joints.Length : 0];
            bool mediaPipe = IsLandmarkModel(message.model);
            bool solved = mediaPipe && message.pose_solver == "temporal_v1";
            for (int index = 0; index < joints.Length; index++)
            {
                joints[index] = Convert(message.joints[index], mediaPipe, solved);
            }

            long timestamp = 0;
            if (!string.IsNullOrEmpty(message.timestamp_ns))
            {
                long.TryParse(message.timestamp_ns, NumberStyles.Integer, CultureInfo.InvariantCulture, out timestamp);
            }

            frame = new FbtFrame
            {
                Model = message.model ?? string.Empty,
                FrameId = message.frame_id,
                InputWidth = message.input_width,
                InputHeight = message.input_height,
                TimestampNs = timestamp,
                InferenceMilliseconds = message.inference_time_ms,
                SkeletonOk = message.skeleton_ok,
                HumanPoseSolved = solved,
                LeftFootContact = solved && message.left_foot_contact,
                RightFootContact = solved && message.right_foot_contact,
                Joints = joints,
            };
            return true;
        }

        private static FbtJoint Convert(FbtJointMessage message, bool mediaPipe, bool solved)
        {
            if (message == null) return default;
            // 配列が欠けていれば、その関節は位置も回転も使わない
            bool hasPosition = HasFinite(message.position, 3);
            bool hasPixel = HasFinite(message.pixel, 2);
            Vector3 sourcePosition = hasPosition
                ? new Vector3(message.position[0], message.position[1], message.position[2])
                : Vector3.zero;
            Vector3 position = hasPosition
                ? mediaPipe ? FbtAxes.ToUnityMediaPipePosition(sourcePosition) : FbtAxes.ToUnityPosition(sourcePosition)
                : Vector3.zero;
            Quaternion rotation = HasFinite(message.rotation, 4)
                ? FbtAxes.ToUnityRotation(new Quaternion(
                    message.rotation[0], message.rotation[1], message.rotation[2], message.rotation[3]))
                : Quaternion.identity;
            Vector2 pixel = hasPixel
                ? new Vector2(message.pixel[0], message.pixel[1])
                : Vector2.zero;
            bool inferred = solved && message.tracking_state == "inferred";
            bool tracked = (message.tracking_state == "tracked" || inferred) && message.confidence >= 0.25f
                && !float.IsInfinity(message.confidence) && !string.IsNullOrEmpty(message.role)
                && (!mediaPipe || hasPosition);
            return new FbtJoint
            {
                Role = message.role ?? string.Empty,
                Position = position,
                Pixel = pixel,
                PixelMissing = !hasPixel,
                Rotation = rotation,
                Confidence = message.confidence,
                Tracked = tracked,
                Inferred = inferred,
                PoseFallback = solved && message.pose_fallback,
            };
        }

        private static bool HasFinite(float[] values, int count)
        {
            if (values == null || values.Length < count) return false;
            for (int i = 0; i < count; i++)
                if (float.IsNaN(values[i]) || float.IsInfinity(values[i])) return false;
            return true;
        }
    }
}
