namespace VRCast.Core
{
    /// <summary>
    /// 全身トラッキング(ベータ)の動きのなめらかさ（settings.json には数値で保存するため並び順を変えない）。
    /// 高いほど腰・脚・部屋移動・上半身の揺れを強く抑え、そのぶん表示が遅れる。
    /// </summary>
    public enum FullBodySmoothing
    {
        // なし: これまでの追従（既定）
        None = 0,

        // 低
        Low = 1,

        // 中
        Medium = 2,

        // 高
        High = 3,

        // 最高: 遅れは大きいが最も揺れを抑える
        Highest = 4,
    }
}
