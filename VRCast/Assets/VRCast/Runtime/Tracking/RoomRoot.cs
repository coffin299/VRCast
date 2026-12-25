using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 画像上の腰位置と肩幅の実寸から、カメラ基準の腰位置（m）を復元する。
    /// MediaPipe の world 座標は腰中心が原点なので、部屋の位置はここから作る。
    /// </summary>
    public static class RoomRoot
    {
        // 画像上の肩幅の下限（潰れているときは位置を求めない）
        public const float MinImageWidth = 0.02f;

        // 実寸の肩幅の下限（m）
        public const float MinWorldWidth = 0.2f;

        // 肩幅から奥行きを出す係数（既存の歩き回りと同じ）
        public const float DepthFactor = 1.1547f;

        // 画像の縦横比が無いときの仮の値（16:9）
        public const float DefaultAspect = 16f / 9f;

        /// <summary>
        /// 画像上の腰 (x, y)、画像上の肩幅、実寸の肩幅、縦横比からカメラ基準の位置を返す。
        /// x は映像の右、y は上、z はカメラから遠ざかる向き。
        /// </summary>
        public static bool TryCameraPosition(
            float imageX, float imageY, float imageWidth, float worldWidth, float aspect, out Vector3 camera)
        {
            return TryCameraPosition(imageX, imageY, imageWidth, worldWidth, aspect, 0f, out camera);
        }

        /// <summary>
        /// 画角があるときは、画面端の見え方を角度に直してから位置を戻す。
        /// </summary>
        public static bool TryCameraPosition(
            float imageX, float imageY, float imageWidth, float worldWidth, float aspect, float fovDegrees,
            out Vector3 camera)
        {
            camera = Vector3.zero;

            // 肩幅が潰れている・実寸が短すぎるときは復元しない
            if (imageWidth < MinImageWidth || worldWidth < MinWorldWidth)
            {
                return false;
            }

            // 縦横比が不正なら 16:9 とみなす（幅 / 高さ）
            float usedAspect = aspect > 0.1f ? aspect : DefaultAspect;

            if (fovDegrees >= LensCorrection.MinFov)
            {
                return TryAngularPosition(imageX, imageY, imageWidth, worldWidth, usedAspect, fovDegrees, out camera);
            }

            // 画像の横 1.0 が何 m か。縦 1.0 は画面が横長なほど短いので縦横比で割る
            float metersPerX = worldWidth / imageWidth;
            float metersPerY = metersPerX / usedAspect;

            // 画面中央を原点にし、画像 y は下向きなので上下を反転する
            float x = (imageX - 0.5f) * metersPerX;
            float y = -(imageY - 0.5f) * metersPerY;
            float z = worldWidth / (imageWidth * DepthFactor);
            camera = new Vector3(x, y, z);
            return true;
        }

        private static bool TryAngularPosition(
            float imageX, float imageY, float imageWidth, float worldWidth, float aspect, float fovDegrees,
            out Vector3 camera)
        {
            camera = Vector3.zero;

            // 肩の左右を体の中心から振り分け、それぞれの視線角の差を肩幅の角度にする
            float half = imageWidth * 0.5f;
            float leftYaw = LensCorrection.ViewYawRadians(imageX - half, fovDegrees);
            float rightYaw = LensCorrection.ViewYawRadians(imageX + half, fovDegrees);
            float angularWidth = Mathf.Abs(rightYaw - leftYaw);
            if (angularWidth < 1e-4f)
            {
                return false;
            }

            // 実寸の肩幅と角度から、カメラからの距離を出す
            float radial = worldWidth / angularWidth;
            float yaw = LensCorrection.ViewYawRadians(imageX, fovDegrees);
            float pitch = LensCorrection.ViewPitchRadians(imageY, aspect, fovDegrees);
            float flat = radial * Mathf.Cos(pitch);
            camera = new Vector3(
                flat * Mathf.Sin(yaw),
                radial * Mathf.Sin(pitch),
                flat * Mathf.Cos(yaw));
            return true;
        }

        /// <summary>
        /// 原点からの移動量を、水平・上下それぞれの上限に収める。床下は下限で止める。
        /// </summary>
        public static Vector3 ClampOffset(Vector3 offset, float maxHorizontal, float minY, float maxY)
        {
            // 水平は距離で抑え、上下は個別に止める
            Vector3 flat = new Vector3(offset.x, 0f, offset.z);
            if (flat.magnitude > maxHorizontal && maxHorizontal > 0f)
            {
                flat = flat.normalized * maxHorizontal;
            }

            float y = Mathf.Clamp(offset.y, minY, maxY);
            return new Vector3(flat.x, y, flat.z);
        }
    }
}
