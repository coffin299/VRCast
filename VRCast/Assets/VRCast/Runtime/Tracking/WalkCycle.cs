using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 脚が映っていないときの歩行っぽい足の振り。位相は進んだ距離で進め、左右は半周期ずらす。
    /// </summary>
    public static class WalkCycle
    {
        // 歩きとみなす水平速度（m/s）
        public const float MinSpeed = 0.12f;

        // 脚の長さに対する歩幅と足上げ
        public const float StridePerLeg = 0.7f;
        public const float LiftPerLeg = 0.12f;

        /// <summary>
        /// 進んだ距離で位相を 0〜1 に進める。
        /// </summary>
        public static float Advance(float phase, float distance, float stride)
        {
            // 歩幅が無いときは位相を変えない
            if (stride <= 1e-4f)
            {
                return Mathf.Repeat(phase, 1f);
            }

            return Mathf.Repeat(phase + distance / stride, 1f);
        }

        /// <summary>
        /// 左右どちらかの足の、前後位置と持ち上げ量を返す。left が false なら半周期ずらす。
        /// </summary>
        public static void Foot(float phase, bool left, float stride, float lift, out float forward, out float height)
        {
            // 右足は左足の反対側で振る
            float turn = Mathf.Repeat(left ? phase : phase + 0.5f, 1f) * Mathf.PI * 2f;
            forward = Mathf.Cos(turn) * stride * 0.25f;
            height = Mathf.Max(0f, Mathf.Sin(turn)) * lift;
        }
    }
}
