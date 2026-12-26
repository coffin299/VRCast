using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 足の接地判定と、床へのめり込み止め。閾値は調整用に定数で持つ。
    /// </summary>
    public static class FootGrounding
    {
        // 接地とみなす足首の速さの上限（m/s）
        public const float PlantSpeed = 0.18f;

        // 接地とみなす、床からの高さの上限（m）
        public const float PlantHeight = 0.04f;

        // 離地とみなす、床からの高さ（m）
        public const float LiftHeight = 0.07f;

        /// <summary>
        /// 目標が床より下なら床の高さへ上げる。
        /// </summary>
        public static Vector3 ClampAboveFloor(Vector3 target, float floorY)
        {
            // 床下へ沈まないよう Y だけ上げる
            if (target.y < floorY)
            {
                target.y = floorY;
            }

            return target;
        }

        /// <summary>
        /// 足首の速さと床からの高さから、今接地しているかを返す。
        /// 直前まで接地していたときは、離地の高さまで接地を続ける。
        /// </summary>
        public static bool IsPlanted(bool wasPlanted, float speed, float heightAboveFloor)
        {
            // 止まっていて床付近なら接地
            if (speed <= PlantSpeed && heightAboveFloor <= PlantHeight)
            {
                return true;
            }

            // 一度接地したら、少し浮くまで離さない
            if (wasPlanted && speed <= PlantSpeed * 1.5f && heightAboveFloor <= LiftHeight)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// 接地中は水平位置を固定し、高さは目標のままにする。
        /// </summary>
        public static Vector3 LockHorizontal(Vector3 target, Vector3 planted)
        {
            // 滑らないよう XZ は接地位置、Y は今の目標
            return new Vector3(planted.x, target.y, planted.z);
        }
    }
}
