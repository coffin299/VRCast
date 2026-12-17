using System;
using System.Globalization;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// Sidecar の STATUS 行と姿勢 JSON を読む。座標変換はここを通った結果だけを使う。
    /// </summary>
    public static class FbtPacket
    {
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
            for (int index = 0; index < joints.Length; index++)
            {
                joints[index] = Convert(message.joints[index]);
            }

            long timestamp = 0;
            if (!string.IsNullOrEmpty(message.timestamp_ns))
            {
                long.TryParse(message.timestamp_ns, NumberStyles.Integer, CultureInfo.InvariantCulture, out timestamp);
            }

            frame = new FbtFrame
            {
                FrameId = message.frame_id,
                TimestampNs = timestamp,
                InferenceMilliseconds = message.inference_time_ms,
                SkeletonOk = message.skeleton_ok,
                Joints = joints,
            };
            return true;
        }

        private static FbtJoint Convert(FbtJointMessage message)
        {
            // 配列が欠けていれば、その関節は位置も回転も使わない
            Vector3 position = message.position != null && message.position.Length >= 3
                ? FbtAxes.ToUnityPosition(new Vector3(message.position[0], message.position[1], message.position[2]))
                : Vector3.zero;
            Quaternion rotation = message.rotation != null && message.rotation.Length >= 4
                ? FbtAxes.ToUnityRotation(new Quaternion(
                    message.rotation[0], message.rotation[1], message.rotation[2], message.rotation[3]))
                : Quaternion.identity;
            bool tracked = message.tracking_state == "tracked" && message.confidence >= 0.25f && !string.IsNullOrEmpty(message.role);
            return new FbtJoint
            {
                Role = message.role ?? string.Empty,
                Position = position,
                Rotation = rotation,
                Confidence = message.confidence,
                Tracked = tracked,
            };
        }
    }
}
