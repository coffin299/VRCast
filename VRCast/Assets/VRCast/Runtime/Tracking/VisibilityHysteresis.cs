namespace VRCast.Tracking
{
    /// <summary>
    /// 可視度の取得と解放で別の閾値を使い、境界での点滅を抑える。
    /// </summary>
    public static class VisibilityHysteresis
    {
        // 見え始めたとみなす可視度
        public const float Acquire = 0.6f;

        // 見えなくなったとみなす可視度
        public const float Release = 0.4f;

        /// <summary>
        /// 直前まで見えていたかと今の可視度から、今も見えているかを返す。
        /// </summary>
        public static bool Next(bool wasVisible, float visibility)
        {
            // 一度見えたあとは、解放閾値を下回るまで見えたままにする
            if (wasVisible)
            {
                return visibility >= Release;
            }

            // まだ見えていないときは、取得閾値を超えてから見え始める
            return visibility >= Acquire;
        }
    }
}
