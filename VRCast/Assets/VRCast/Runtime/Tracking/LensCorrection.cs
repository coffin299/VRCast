using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 広角・魚眼寄りのカメラで、画面の端ほど向きと位置が円くずれる分を直す。
    /// 画角 0 のときは補正しない。
    /// </summary>
    public static class LensCorrection
    {
        // これ未満の画角は補正なし
        public const float MinFov = 1f;

        /// <summary>
        /// 画像 x（0〜1、右が大きい）から、光軸に対する水平角（度）を返す。画面右が正。
        /// </summary>
        public static float ViewYawDegrees(float imageX, float fovDegrees)
        {
            return ViewYawRadians(imageX, fovDegrees) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// 画像 x から水平角（ラジアン）を返す。画角が無ければ 0。
        /// </summary>
        public static float ViewYawRadians(float imageX, float fovDegrees)
        {
            if (fovDegrees < MinFov)
            {
                return 0f;
            }

            // 画面中央を 0、左右端を ±1 にし、端では画角の半分になる
            float nx = Mathf.Clamp((imageX - 0.5f) * 2f, -1.5f, 1.5f);
            float halfTan = Mathf.Tan(fovDegrees * 0.5f * Mathf.Deg2Rad);
            return Mathf.Atan(nx * halfTan);
        }

        /// <summary>
        /// 画像 y（0〜1、下が大きい）から上下角（ラジアン）を返す。上が正。
        /// </summary>
        public static float ViewPitchRadians(float imageY, float aspect, float fovDegrees)
        {
            if (fovDegrees < MinFov)
            {
                return 0f;
            }

            float usedAspect = aspect > 0.1f ? aspect : RoomRoot.DefaultAspect;
            // 縦の端は、横の画角を縦横比で割った高さに合わせる
            float ny = Mathf.Clamp((0.5f - imageY) * 2f, -1.5f, 1.5f);
            float halfTan = Mathf.Tan(fovDegrees * 0.5f * Mathf.Deg2Rad) / usedAspect;
            return Mathf.Atan(ny * halfTan);
        }

        /// <summary>
        /// 画面端でカメラを向いたときに乗る向きを、測った yaw から引く。
        /// </summary>
        public static float CorrectYaw(float yawDegrees, float imageX, float fovDegrees, bool mirror)
        {
            float view = ViewYawDegrees(imageX, fovDegrees);
            // 通常は画面右でカメラを向くと yaw が正。鏡像では左右が逆
            float avatarView = mirror ? -view : view;
            return yawDegrees - avatarView;
        }
    }
}
