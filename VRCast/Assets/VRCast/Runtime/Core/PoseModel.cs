namespace VRCast.Core
{
    /// <summary>
    /// 同梱 MediaPipe トラッカーの Pose モデル（settings.json には数値で保存するため並び順を変えない）。
    /// </summary>
    public enum PoseModel
    {
        // 標準: pose_landmarker_full。脚と奥行きの精度を優先する
        Full = 0,

        // 軽量: pose_landmarker_lite。配信負荷を下げたいとき
        Lite = 1,
    }
}
