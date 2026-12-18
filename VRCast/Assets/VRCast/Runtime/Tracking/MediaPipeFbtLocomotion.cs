using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// MediaPipe 全身のルート移動。pose_world は腰中心のため平行移動を持たないので、
    /// 支持足を接地点に固定し、腰をその足からの相対位置に置く（一歩ごとに接地点を進める）。
    /// </summary>
    public static class MediaPipeFbtLocomotion
    {
        public const int SideNone = -1;
        public const int SideLeft = 0;
        public const int SideRight = 1;

        // 支持足の切り替えに必要な画像上の縦差（px）。ちらつきで左右が入れ替わらないようにする
        public const float SupportHysteresisPixels = 12f;

        // 1 フレームあたりの腰の移動の上限（m）
        public const float MaxStepPerFrame = 0.45f;

        // 読込時の足元からの移動の上限（m）
        public const float MaxTravel = 3f;

        /// <summary>支持足の接地点と、いま使っている左右。</summary>
        public struct PlantState
        {
            public Vector3 Position;
            public int Side;
            public bool HasPlant;
            public Vector3 LastHips;
            public bool HasHips;
        }

        /// <summary>
        /// 画像で下側（Y が大きい）の足を支持足にする。ヒステリシス付き。
        /// </summary>
        public static int ChooseSupport(bool hasLeft, Vector2 leftPixel, bool hasRight, Vector2 rightPixel,
            int previous)
        {
            if (hasLeft && !hasRight) return SideLeft;
            if (hasRight && !hasLeft) return SideRight;
            if (!hasLeft && !hasRight) return SideNone;

            if (previous == SideLeft && rightPixel.y < leftPixel.y + SupportHysteresisPixels)
                return SideLeft;
            if (previous == SideRight && leftPixel.y < rightPixel.y + SupportHysteresisPixels)
                return SideRight;
            return leftPixel.y >= rightPixel.y ? SideLeft : SideRight;
        }

        /// <summary>
        /// 腰から足へのベクトル（アバタールート基準のメートル）。画像の XY と world の深さ。
        /// </summary>
        public static Vector3 FootFromHip(Vector2 hipPixel, Vector2 footPixel, Vector3 hipWorld, Vector3 footWorld,
            float metresPerPixel)
        {
            return new Vector3(
                -(footPixel.x - hipPixel.x) * metresPerPixel,
                -(footPixel.y - hipPixel.y) * metresPerPixel,
                -(footWorld.z - hipWorld.z));
        }

        /// <summary>
        /// 支持足の接地点を更新し、腰のルート位置を返す。
        /// </summary>
        public static Vector3 ResolveHips(ref PlantState plant, int support, Vector3 footFromHip,
            Vector3 restFoot, Vector3 restHips)
        {
            if (support == SideNone)
            {
                return plant.HasHips ? plant.LastHips : restHips;
            }

            if (!plant.HasPlant)
            {
                // 最初の接地は読込時のその足の位置
                plant.Position = restFoot;
                plant.Side = support;
                plant.HasPlant = true;
            }
            else if (support != plant.Side && plant.HasHips)
            {
                // 支持足が替わったら、今の腰から見た新しい足の位置を次の接地点にする（一歩進む）
                Vector3 next = plant.LastHips + footFromHip;
                Vector3 delta = Vector3.ClampMagnitude(next - plant.Position, MaxStepPerFrame);
                plant.Position += delta;
                plant.Side = support;
            }

            Vector3 hips = plant.Position - footFromHip;
            if (plant.HasHips)
                hips = plant.LastHips + Vector3.ClampMagnitude(hips - plant.LastHips, MaxStepPerFrame);

            // 読込時の腰から大きく飛びすぎない
            hips = restHips + Vector3.ClampMagnitude(hips - restHips, MaxTravel);
            plant.LastHips = hips;
            plant.HasHips = true;
            return hips;
        }

        /// <summary>途絶・再キャリブ用に接地点を忘れる。</summary>
        public static void Reset(ref PlantState plant)
        {
            plant = default;
        }
    }
}
