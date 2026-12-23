using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// Sidecar のカメラ座標を Unity の座標へ変える唯一の場所。
    /// 初期の仮定は、OpenCV（X 右、Y 下、Z 前）の Y と Z を反転する。
    /// 実機で前後や上下が逆なら、この変換だけを直す。
    /// </summary>
    public static class FbtAxes
    {
        // 180 度の X 回転。位置の YZ 反転と同じ基底で、自分自身が逆元になる。
        private static readonly Quaternion Basis = new Quaternion(1f, 0f, 0f, 0f);

        /// <summary>
        /// カメラ座標の位置（メートル）を Unity の位置にする。
        /// </summary>
        public static Vector3 ToUnityPosition(Vector3 camera)
        {
            return new Vector3(camera.x, -camera.y, -camera.z);
        }

        /// <summary>
        /// MediaPipe / RTMW のランドマーク座標。画像 Y 下向きを Unity の上向きへ、奥行きはそのまま。
        /// </summary>
        public static Vector3 ToUnityMediaPipePosition(Vector3 world)
        {
            return new Vector3(world.x, -world.y, world.z);
        }

        /// <summary>
        /// カメラ座標の回転を、同じ基底変換で Unity の回転にする。
        /// </summary>
        public static Quaternion ToUnityRotation(Quaternion camera)
        {
            // 親と子の両方を同じ基底で見るので、局所回転は共役で移す
            return Basis * camera * Basis;
        }

        // Position already has Y up from the packet reader. Use all three axes of the
        // same metric estimate: re-scaling pixel XY from head/feet on every frame
        // changes the apparent limb angle when a person crouches or turns sideways.
        internal static bool TryLandmarkOffset(string a, string b, Dictionary<string, Vector3> points,
            out Vector3 offset)
        {
            offset = Vector3.zero;
            if (!points.TryGetValue(a, out Vector3 from) || !points.TryGetValue(b, out Vector3 to))
                return false;
            Vector3 d = to - from;
            offset = new Vector3(-d.x, d.y, -d.z);
            float squared = offset.sqrMagnitude;
            if (squared > 1e-8f && squared < 36f) return true;
            offset = Vector3.zero;
            return false;
        }
    }
}
