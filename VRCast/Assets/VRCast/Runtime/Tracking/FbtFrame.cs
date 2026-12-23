using System;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// Sidecar が送る 1 関節。位置は変換前のカメラ座標、回転は xyzw。
    /// </summary>
    [Serializable]
    public sealed class FbtJointMessage
    {
        public string name;
        public string role;
        public float[] position;
        public float[] rotation;
        public float confidence;
        public string tracking_state;
        public bool pose_fallback;
        public float[] pixel;
    }

    /// <summary>
    /// 1 フレーム分の JSON。古い frame_id では新しい姿勢を上書きしない。
    /// </summary>
    [Serializable]
    public sealed class FbtFrameMessage
    {
        public int version;
        public string model;
        public int frame_id;
        public string timestamp_ns;
        public float inference_time_ms;
        public int input_width;
        public int input_height;
        public bool skeleton_ok;
        // Optional, additive v1 fields. Older producers still use the legacy path.
        public string pose_solver;
        public bool left_foot_contact;
        public bool right_foot_contact;
        public FbtJointMessage[] joints;
    }

    /// <summary>
    /// Sidecar の状態行。
    /// </summary>
    [Serializable]
    public sealed class FbtStatusMessage
    {
        public int version;
        public string state;
        public string camera;
        public int input_width;
        public int input_height;
        public float input_fps;
        public float infer_fps;
        public float infer_ms;
        public string device;
        public string model;
        public string error;
        public string body;
        public string left_hand;
        public string right_hand;
        public string motion;
        public string message;
    }

    /// <summary>
    /// 変換済みの 1 関節。Role が Humanoid への対応に使う名前。
    /// </summary>
    public struct FbtJoint
    {
        public string Role;
        public Vector3 Position;
        public Vector2 Pixel;
        // A missing image observation is not the top-left pixel. World-only v1 frames remain usable.
        public bool PixelMissing;
        public Quaternion Rotation;
        public float Confidence;
        public bool Tracked;
        public bool Inferred;
        public bool PoseFallback;
    }

    /// <summary>
    /// アバターへ渡す 1 フレーム。
    /// </summary>
    public sealed class FbtFrame
    {
        public string Model;
        public int FrameId;
        public int InputWidth;
        public int InputHeight;
        public long TimestampNs;
        public float InferenceMilliseconds;
        public bool SkeletonOk;
        public bool HumanPoseSolved;
        public bool LeftFootContact;
        public bool RightFootContact;
        public FbtJoint[] Joints = Array.Empty<FbtJoint>();
    }

    /// <summary>
    /// 新しい frame_id だけを残す。
    /// </summary>
    public sealed class FbtPoseBuffer
    {
        private FbtFrame _latest;

        /// <summary>
        /// 今までのフレームより新しければ残して true。同じ番号は最新として残す。
        /// </summary>
        public bool Push(FbtFrame frame)
        {
            // 欠落や、すでに見た番号より古い結果では上書きしない
            if (frame == null || (_latest != null && frame.FrameId < _latest.FrameId))
            {
                return false;
            }

            _latest = frame;
            return true;
        }

        /// <summary>
        /// 最新があれば true。
        /// </summary>
        public bool TryGet(out FbtFrame frame)
        {
            frame = _latest;
            return frame != null;
        }

        /// <summary>
        /// Sidecar を起動し直す前に前プロセスの番号・姿勢を捨てる。
        /// </summary>
        public void Clear()
        {
            _latest = null;
        }
    }
}
