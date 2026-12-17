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
        /// MediaPipe world coordinates use a different vertical/depth basis from the legacy camera packet.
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
    }
}
