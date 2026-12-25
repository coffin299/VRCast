using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 腰と肩の回転差を、取れている脊柱ボーンへ均等に分ける。
    /// </summary>
    public static class SpineDistribute
    {
        /// <summary>
        /// 取れたボーン数。null は数えない。
        /// </summary>
        public static int Count(Transform spine, Transform chest, Transform upperChest)
        {
            // あるボーンだけ数える
            int count = 0;
            if (spine != null)
            {
                count++;
            }

            if (chest != null)
            {
                count++;
            }

            if (upperChest != null)
            {
                count++;
            }

            return count;
        }

        /// <summary>
        /// index 番目のボーンへ載せる回転。count が 0 なら identity。
        /// </summary>
        public static Quaternion Share(Quaternion delta, int index, int count)
        {
            // ボーンが無い、または範囲外なら回さない
            if (count <= 0 || index < 0 || index >= count)
            {
                return Quaternion.identity;
            }

            // 全体の差をボーン数で割る
            float share = (index + 1f) / count;
            return Quaternion.Slerp(Quaternion.identity, delta, share)
                * Quaternion.Inverse(Quaternion.Slerp(Quaternion.identity, delta, index / (float)count));
        }
    }
}
