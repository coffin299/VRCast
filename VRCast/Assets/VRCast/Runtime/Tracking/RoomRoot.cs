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
            camera = Vector3.zero;

            // 肩幅が潰れている・実寸が短すぎるときは復元しない
            if (imageWidth < MinImageWidth || worldWidth < MinWorldWidth)
            {
                return false;
            }

            // 縦横比が不正なら 16:9 とみなす（幅 / 高さ）
            float usedAspect = aspect > 0.1f ? aspect : DefaultAspect;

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
