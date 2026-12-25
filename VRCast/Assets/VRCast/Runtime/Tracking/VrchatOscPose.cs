using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// VRChat の OSC トラッカー 1 点（位置 m、回転は度のオイラー角）。
    /// </summary>
    public struct VrchatOscTracker
    {
        // このフレームで送るなら true
        public bool Valid;
        public Vector3 Position;
        public Vector3 Euler;
    }

    /// <summary>
    /// MediaPipe の体と顔から、VRChat の OSC トラッカー（頭・腰・胸・足・膝・肘）を組み立てる。
    /// 座標は VRChat と同じ左手系（+X 右、+Y 上、+Z 前、1 = 1 m）。表示用のミラーは掛けない。
    /// </summary>
    public static class VrchatOscPose
    {
        // 頭、腰、胸、左足、右足、左膝、右膝、左肘、右肘
        public const int Head = 0;
        public const int Hip = 1;
        public const int Chest = 2;
        public const int LeftFoot = 3;
        public const int RightFoot = 4;
        public const int LeftKnee = 5;
        public const int RightKnee = 6;
        public const int LeftElbow = 7;
        public const int RightElbow = 8;
        public const int Count = 9;

        // 部位が見えているとみなす可視度
        private const float MinVisibility = 0.5f;

        /// <summary>
        /// 今のフレームからトラッカーを埋める。体が無ければ false。
        /// headNeutral は正面の頭の向き（未取得なら identity）。
        /// </summary>
        public static bool TryBuild(
            BodyTrackingFrame body, bool hasFace, Quaternion headRotation, Quaternion headNeutral,
            Quaternion tilt, float lensFov, VrchatOscTracker[] output)
        {
            // 出力先が足りなければ組み立てない
            if (output == null || output.Length < Count || !body.HasPose)
            {
                return false;
            }

            for (int i = 0; i < Count; i++)
            {
                output[i] = default;
            }

            // 部屋の原点。取れなければ腰の world 座標のまま置く
            Vector3 rootCamera = Vector3.zero;
            Vector3 rootPoint = RootPoint(body);
            bool hasRoom = body.HasRoot && RoomRoot.TryCameraPosition(
                body.RootImageX, body.RootImageY, body.RootImageWidth, body.RootWorldWidth,
                body.ImageAspect, lensFov, out rootCamera);

            // 腰と胸
            Vector3 hipCamera = HipCenter(body);
            Vector3 chestCamera = ChestPoint(body, hipCamera);
            Put(output, Hip, hipCamera, rootCamera, rootPoint, hasRoom, tilt,
                HipRotation(body, hipCamera, chestCamera, tilt));
            Put(output, Chest, chestCamera, rootCamera, rootPoint, hasRoom, tilt,
                ChestRotation(body, tilt));

            // 足・膝・肘。本人の左右のまま送る
            PutLeg(output, LeftFoot, LeftKnee, body.LeftLeg, rootCamera, rootPoint, hasRoom, tilt);
            PutLeg(output, RightFoot, RightKnee, body.RightLeg, rootCamera, rootPoint, hasRoom, tilt);
            PutArm(output, LeftElbow, body.Left, rootCamera, rootPoint, hasRoom, tilt);
            PutArm(output, RightElbow, body.Right, rootCamera, rootPoint, hasRoom, tilt);

            // 頭の位置は体の顔の点。向きは正面からの差
            if (body.HasFace)
            {
                Quaternion head = HeadRotation(headRotation, headNeutral, tilt, hasFace);
                Put(output, Head, body.Face, rootCamera, rootPoint, hasRoom, tilt, head);
            }

            return output[Hip].Valid || output[Chest].Valid || output[Head].Valid;
        }

        /// <summary>
        /// カメラ基準の点を VRChat の向きへ直す。カメラの方を向いた姿勢が +Z 正面になる。
        /// </summary>
        public static Vector3 ToVrchat(Vector3 cameraPoint, Quaternion tilt)
        {
            // 傾きを戻してから、表示と同じ 180°（ミラーなし）を掛ける
            return TrackingMath.ToAvatar(cameraPoint, false, tilt);
        }

        private static void PutLeg(
            VrchatOscTracker[] output, int footIndex, int kneeIndex, LegTrackingData leg,
            Vector3 rootCamera, Vector3 rootPoint, bool hasRoom, Quaternion tilt)
        {
            // 膝
            if (leg.KneeVisibility >= MinVisibility || leg.HasLeg)
            {
                Put(output, kneeIndex, leg.Knee, rootCamera, rootPoint, hasRoom, tilt,
                    BoneRotation(leg.Hip, leg.Knee, tilt));
            }

            // 足。足先が無ければ足首
            bool footSeen = leg.FootVisibility >= MinVisibility || leg.HasFoot || leg.HasLeg
                || leg.AnkleVisibility >= MinVisibility;
            if (!footSeen)
            {
                return;
            }

            Vector3 foot = leg.HasFoot || leg.FootVisibility >= MinVisibility ? leg.Foot : leg.Ankle;
            Vector3 heel = leg.HasHeel || leg.HeelVisibility >= MinVisibility ? leg.Heel : leg.Ankle;
            Put(output, footIndex, foot, rootCamera, rootPoint, hasRoom, tilt,
                FootRotation(heel, foot, tilt));
        }

        private static void PutArm(
            VrchatOscTracker[] output, int index, ArmTrackingData arm,
            Vector3 rootCamera, Vector3 rootPoint, bool hasRoom, Quaternion tilt)
        {
            // 肘が無ければ送らない
            if (!arm.HasElbow && !arm.HasArm)
            {
                return;
            }

            Put(output, index, arm.Elbow, rootCamera, rootPoint, hasRoom, tilt,
                BoneRotation(arm.Shoulder, arm.Elbow, tilt));
        }

        private static void Put(
            VrchatOscTracker[] output, int index, Vector3 point,
            Vector3 rootCamera, Vector3 rootPoint, bool hasRoom, Quaternion tilt, Quaternion rotation)
        {
            // 部屋位置があれば、原点との差を足してカメラ空間へ戻す
            Vector3 camera = hasRoom ? rootCamera + (point - rootPoint) : point;
            output[index] = new VrchatOscTracker
            {
                Valid = true,
                Position = ToVrchat(camera, tilt),
                Euler = rotation.eulerAngles,
            };
        }

        private static Vector3 RootPoint(BodyTrackingFrame body)
        {
            // 腰原点なら両腰の中点。そうでなければ肩と胸の中間
            Vector3 hips = HipCenter(body);
            if (body.RootFromHips)
            {
                return hips;
            }

            Vector3 shoulders = (body.Left.Shoulder + body.Right.Shoulder) * 0.5f;
            Vector3 chest = (shoulders + hips) * 0.5f;
            return (shoulders + chest) * 0.5f;
        }

        private static Vector3 HipCenter(BodyTrackingFrame body)
        {
            // world 座標の原点は腰の中点
            return (body.LeftLeg.Hip + body.RightLeg.Hip) * 0.5f;
        }

        private static Vector3 ChestPoint(BodyTrackingFrame body, Vector3 hips)
        {
            // 胸は肩の中点と腰のあいだ
            Vector3 shoulders = (body.Left.Shoulder + body.Right.Shoulder) * 0.5f;
            return Vector3.Lerp(hips, shoulders, 0.7f);
        }

        private static Quaternion HipRotation(
            BodyTrackingFrame body, Vector3 hips, Vector3 chest, Quaternion tilt)
        {
            // 右腰方向と上方向から腰の向きを作る
            Vector3 right = ToVrchat(body.RightLeg.Hip - body.LeftLeg.Hip, tilt);
            Vector3 up = ToVrchat(chest - hips, tilt);
            return Look(Vector3.Cross(right, up), up);
        }

        private static Quaternion ChestRotation(BodyTrackingFrame body, Quaternion tilt)
        {
            // 右肩方向と、腰から肩への上方向
            Vector3 right = ToVrchat(body.Right.Shoulder - body.Left.Shoulder, tilt);
            Vector3 up = ToVrchat(
                (body.Left.Shoulder + body.Right.Shoulder) * 0.5f - HipCenter(body), tilt);
            return Look(Vector3.Cross(right, up), up);
        }

        private static Quaternion FootRotation(Vector3 heel, Vector3 foot, Quaternion tilt)
        {
            // かかとから足先を前、上をワールドの上にする
            Vector3 forward = ToVrchat(foot - heel, tilt);
            return Look(forward, Vector3.up);
        }

        private static Quaternion BoneRotation(Vector3 from, Vector3 to, Quaternion tilt)
        {
            // 骨の向きを前、上はワールドの上
            return Look(ToVrchat(to - from, tilt), Vector3.up);
        }

        private static Quaternion HeadRotation(
            Quaternion headRotation, Quaternion headNeutral, Quaternion tilt, bool hasFace)
        {
            // 顔が無ければ正面のまま
            if (!hasFace)
            {
                return Quaternion.identity;
            }

            // 傾き補正後の、正面からの差を VRChat の向きへ直す
            Quaternion corrected = TrackingMath.CorrectHeadRotation(headRotation, tilt);
            Quaternion neutral = TrackingMath.CorrectHeadRotation(headNeutral, tilt);
            Quaternion delta = corrected * Quaternion.Inverse(neutral);
            Quaternion basis = Quaternion.Euler(0f, 180f, 0f);
            return basis * delta * Quaternion.Inverse(basis);
        }

        private static Quaternion Look(Vector3 forward, Vector3 up)
        {
            // 向きが潰れていたら回転なし
            if (forward.sqrMagnitude < 1e-8f || up.sqrMagnitude < 1e-8f)
            {
                return Quaternion.identity;
            }

            return Quaternion.LookRotation(forward.normalized, up.normalized);
        }
    }
}
