using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 1 本の値に対する One Euro フィルター。遅い動きは抑え、速い動きでは遅れを増やしすぎない。
    /// </summary>
    public sealed class FbtVectorSmoother
    {
        private bool _has;
        private Vector3 _value;
        private Vector3 _derivative;

        /// <summary>
        /// 見失ったあと、次の値には寄せずに合わせる。
        /// </summary>
        public void Reset()
        {
            _has = false;
        }

        /// <summary>
        /// dt 秒後の平滑化済み位置。
        /// </summary>
        public Vector3 Filter(Vector3 value, float dt, float minCutoff, float beta)
        {
            // 最初の 1 個と、時刻が戻ったときはそのまま使う
            if (!_has || dt <= 0f)
            {
                _has = true;
                _value = value;
                _derivative = Vector3.zero;
                return value;
            }

            float derivativeCutoff = 1f;
            Vector3 derivative = (value - _value) / dt;
            _derivative = Vector3.Lerp(_derivative, derivative, Alpha(derivativeCutoff, dt));
            float cutoff = minCutoff + beta * _derivative.magnitude;
            _value = Vector3.Lerp(_value, value, Alpha(cutoff, dt));
            return _value;
        }

        private static float Alpha(float cutoff, float dt)
        {
            float tau = 1f / (2f * Mathf.PI * Mathf.Max(0.01f, cutoff));
            return 1f / (1f + tau / dt);
        }
    }

    /// <summary>
    /// 回転版。角速度が大きいほど追従を速くする。
    /// </summary>
    public sealed class FbtRotationSmoother
    {
        private bool _has;
        private Quaternion _value;
        private float _speed;

        /// <summary>
        /// 見失ったあと、次の回転には寄せずに合わせる。
        /// </summary>
        public void Reset()
        {
            _has = false;
        }

        /// <summary>
        /// dt 秒後の平滑化済み回転。
        /// </summary>
        public Quaternion Filter(Quaternion value, float dt, float minCutoff, float beta)
        {
            if (!_has || dt <= 0f)
            {
                _has = true;
                _value = value;
                _speed = 0f;
                return value;
            }

            float derivative = Quaternion.Angle(_value, value) / dt;
            float alphaSpeed = 1f / (1f + (1f / (2f * Mathf.PI)) / dt);
            _speed = Mathf.Lerp(_speed, derivative, alphaSpeed);
            float cutoff = minCutoff + beta * _speed;
            float tau = 1f / (2f * Mathf.PI * Mathf.Max(0.01f, cutoff));
            _value = Quaternion.Slerp(_value, value, 1f / (1f + tau / dt));
            return _value;
        }
    }
}
