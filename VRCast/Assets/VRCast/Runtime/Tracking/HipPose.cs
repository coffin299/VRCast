using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 両腰の線と、腰から肩への向きから、腰の yaw / roll / pitch を度で求める。
    /// 角度はアバタールート基準。正面で水平なら 0。
    /// </summary>
    public static class HipPose
    {
        // 腰幅・胴の長さがこれ未満なら向きを求めない（m）
        public const float MinHipWidth = 0.08f;
        public const float MinTorsoLength = 0.1f;

        /// <summary>
        /// アバター基準の腰の線（左腰→右腰）から yaw（縦軸）と roll（前後軸）を返す。
        /// </summary>
        public static bool TryGetYawRoll(Vector3 hipLine, out float yawDegrees, out float rollDegrees)
        {
            yawDegrees = 0f;
            rollDegrees = 0f;

            // 水平成分が短すぎると左右の向きが定まらない
            Vector3 flat = Vector3.ProjectOnPlane(hipLine, Vector3.up);
            if (flat.sqrMagnitude < MinHipWidth * MinHipWidth)
            {
                return false;
            }

            // 既存の腰 yaw と同じ定義（右腰が前なら正）
            yawDegrees = Mathf.Atan2(-flat.z, flat.x) * Mathf.Rad2Deg;

            // 右腰が上がると正の roll
            rollDegrees = Mathf.Atan2(hipLine.y, flat.magnitude) * Mathf.Rad2Deg;
            return true;
        }

        /// <summary>
        /// 腰中心から肩中心への向きから pitch を返す。前傾が正。
        /// </summary>
        public static bool TryGetPitch(Vector3 hipToShoulder, out float pitchDegrees)
        {
            pitchDegrees = 0f;

            // 胴が短すぎると前後の傾きが定まらない
            if (hipToShoulder.sqrMagnitude < MinTorsoLength * MinTorsoLength)
            {
                return false;
            }

            // 肩が前（アバターの -Z、カメラ側）へ倒れると正
            Vector3 flat = Vector3.ProjectOnPlane(hipToShoulder, Vector3.up);
            pitchDegrees = Mathf.Atan2(-hipToShoulder.z, Mathf.Max(flat.magnitude, 1e-4f)) * Mathf.Rad2Deg;
            return true;
        }

        /// <summary>
        /// yaw / roll / pitch（度）を腰の回転にする。強さ 0〜1 で角度を縮める。
        /// </summary>
        public static Quaternion ToRotation(float yawDegrees, float rollDegrees, float pitchDegrees, float strength)
        {
            // 強さを 0〜1 に収めてから掛ける
            float scale = Mathf.Clamp01(strength);
            return Quaternion.Euler(pitchDegrees * scale, yawDegrees * scale, rollDegrees * scale);
        }
    }
}
