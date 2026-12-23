using System;
using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 全身ランドマークの位置と画素を One Euro で平滑化する。
    /// 生骨格の表示とアバターの両方で、推定の細かい揺れを抑える。
    /// </summary>
    public sealed class FbtLandmarkSmoother
    {
        // 体の点。メートル単位なので、速さに応じて追従を上げる
        private const float PositionCutoff = 1.0f;
        private const float PositionBeta = 0.25f;

        // 画素は値が大きいので、速さの効きを弱くする
        private const float PixelCutoff = 1.1f;
        private const float PixelBeta = 0.004f;

        private readonly Dictionary<string, FbtVectorSmoother> _positions = new Dictionary<string, FbtVectorSmoother>();
        private readonly Dictionary<string, FbtVectorSmoother> _pixels = new Dictionary<string, FbtVectorSmoother>();
        // A missing hand is commonly omitted entirely rather than sent as "lost".
        private HashSet<string> _previousRoles = new HashSet<string>();
        private HashSet<string> _currentRoles = new HashSet<string>();
        private long _lastTimestampNs;
        private int _lastFrameId = -1;

        /// <summary>見失い・再起動のあと、次の姿勢へ寄せずに合わせる。</summary>
        public void Reset()
        {
            _positions.Clear();
            _pixels.Clear();
            _previousRoles.Clear();
            _currentRoles.Clear();
            _lastTimestampNs = 0;
            _lastFrameId = -1;
        }

        /// <summary>
        /// 1 フレームを平滑化したコピーを返す。骨格が無いフレームでは状態を捨てて元を返す。
        /// </summary>
        public FbtFrame Apply(FbtFrame source)
        {
            // 空や見失いは、次に映った姿勢をそのまま使う
            // The sidecar already filtered the actor and projected the chains to fixed lengths.
            // Filtering those joints independently again would violate the constraints.
            if (source == null || source.HumanPoseSolved || !source.SkeletonOk || source.Joints == null)
            {
                Reset();
                return source;
            }

            // A restarted recording or a long gap is not motion between two adjacent samples.
            if (source.FrameId < _lastFrameId || (_lastTimestampNs > 0 && source.TimestampNs > 0
                && (source.TimestampNs < _lastTimestampNs || source.TimestampNs - _lastTimestampNs > 3_000_000_000L)))
                Reset();
            // 同じ番号を二度掛けない
            if (source.FrameId == _lastFrameId)
            {
                return source;
            }

            float dt = 1f / 30f;
            if (_lastTimestampNs > 0 && source.TimestampNs > _lastTimestampNs)
            {
                // 推論間隔を秒にし、極端な値は 30fps 相当へ戻す
                dt = Mathf.Clamp((source.TimestampNs - _lastTimestampNs) / 1_000_000_000f, 1f / 120f, 0.25f);
            }

            var joints = new FbtJoint[source.Joints.Length];
            bool landmark = FbtPacket.IsLandmarkModel(source.Model);
            int left = -1, right = -1;
            for (int i = 0; i < joints.Length; i++)
            {
                FbtJoint joint = source.Joints[i];
                joints[i] = joint;
                if (!joint.Tracked || string.IsNullOrEmpty(joint.Role)) continue;
                if (landmark && IsFinger(joint.Role)) continue;
                joints[i] = Filter(joint, dt);
                if (joint.Role == "left_lower_arm") left = i;
                if (joint.Role == "right_lower_arm") right = i;
            }

            // Track gestures relative to the wrist. A returning finger and a
            // continuously filtered moving wrist must not come from different poses.
            if (landmark)
            {
                for (int i = 0; i < joints.Length; i++)
                {
                    FbtJoint joint = joints[i];
                    if (!joint.Tracked || string.IsNullOrEmpty(joint.Role) || !IsFinger(joint.Role)) continue;
                    int wrist = joint.Role.StartsWith("left_", StringComparison.Ordinal) ? left : right;
                    if (wrist >= 0)
                    {
                        joint.Position -= source.Joints[wrist].Position;
                        joint.PixelMissing |= source.Joints[wrist].PixelMissing;
                        if (!joint.PixelMissing) joint.Pixel -= source.Joints[wrist].Pixel;
                        joint = Filter(joint, dt);
                        joint.Position += joints[wrist].Position;
                        if (!joint.PixelMissing) joint.Pixel += joints[wrist].Pixel;
                    }
                    else joint.Tracked = false;
                    joints[i] = joint;
                }
            }

            foreach (string role in _previousRoles)
            {
                if (!_currentRoles.Contains(role))
                {
                    _positions.Remove(role);
                    _pixels.Remove(role);
                }
            }
            HashSet<string> swap = _previousRoles;
            _previousRoles = _currentRoles;
            _currentRoles = swap;
            _currentRoles.Clear();

            _lastTimestampNs = source.TimestampNs;
            _lastFrameId = source.FrameId;
            return new FbtFrame
            {
                Model = source.Model,
                FrameId = source.FrameId,
                InputWidth = source.InputWidth,
                InputHeight = source.InputHeight,
                TimestampNs = source.TimestampNs,
                InferenceMilliseconds = source.InferenceMilliseconds,
                SkeletonOk = source.SkeletonOk,
                Joints = joints,
            };
        }

        /// <summary>連続フレームを順に平滑化する。書き出し用。</summary>
        public void ApplyInPlace(IList<FbtFrame> frames)
        {
            if (frames == null)
            {
                return;
            }

            Reset();
            for (int i = 0; i < frames.Count; i++)
            {
                frames[i] = Apply(frames[i]);
            }
        }

        private static bool IsFinger(string role)
        {
            return role.EndsWith("_proximal", StringComparison.Ordinal)
                || role.EndsWith("_intermediate", StringComparison.Ordinal)
                || role.EndsWith("_distal", StringComparison.Ordinal)
                || role.EndsWith("_tip", StringComparison.Ordinal);
        }

        private FbtJoint Filter(FbtJoint joint, float dt)
        {
            _currentRoles.Add(joint.Role);
            joint.Position = FilterOf(_positions, joint.Role).Filter(joint.Position, dt, PositionCutoff, PositionBeta);
            if (joint.PixelMissing)
            {
                _pixels.Remove(joint.Role);
                return joint;
            }
            Vector3 pixel = FilterOf(_pixels, joint.Role).Filter(new Vector3(joint.Pixel.x, joint.Pixel.y, 0f), dt,
                PixelCutoff, PixelBeta);
            joint.Pixel = new Vector2(pixel.x, pixel.y);
            return joint;
        }

        private static FbtVectorSmoother FilterOf(Dictionary<string, FbtVectorSmoother> filters, string role)
        {
            if (!filters.TryGetValue(role, out FbtVectorSmoother filter))
            {
                filter = new FbtVectorSmoother();
                filters[role] = filter;
            }

            return filter;
        }
    }
}
