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
        private long _lastTimestampNs;
        private int _lastFrameId = -1;

        /// <summary>見失い・再起動のあと、次の姿勢へ寄せずに合わせる。</summary>
        public void Reset()
        {
            _positions.Clear();
            _pixels.Clear();
            _lastTimestampNs = 0;
            _lastFrameId = -1;
        }

        /// <summary>
        /// 1 フレームを平滑化したコピーを返す。骨格が無いフレームでは状態を捨てて元を返す。
        /// </summary>
        public FbtFrame Apply(FbtFrame source)
        {
            // 空や見失いは、次に映った姿勢をそのまま使う
            if (source == null || !source.SkeletonOk || source.Joints == null)
            {
                Reset();
                return source;
            }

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
            for (int i = 0; i < source.Joints.Length; i++)
            {
                FbtJoint joint = source.Joints[i];
                if (!joint.Tracked || string.IsNullOrEmpty(joint.Role))
                {
                    // 外れた関節は次に映ったとき、前の位置へ引きずらない
                    if (!string.IsNullOrEmpty(joint.Role))
                    {
                        _positions.Remove(joint.Role);
                        _pixels.Remove(joint.Role);
                    }

                    joints[i] = joint;
                    continue;
                }

                FbtVectorSmoother positionFilter = FilterOf(_positions, joint.Role);
                FbtVectorSmoother pixelFilter = FilterOf(_pixels, joint.Role);
                joint.Position = positionFilter.Filter(joint.Position, dt, PositionCutoff, PositionBeta);
                Vector3 pixel = pixelFilter.Filter(new Vector3(joint.Pixel.x, joint.Pixel.y, 0f), dt, PixelCutoff, PixelBeta);
                joint.Pixel = new Vector2(pixel.x, pixel.y);
                joints[i] = joint;
            }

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
