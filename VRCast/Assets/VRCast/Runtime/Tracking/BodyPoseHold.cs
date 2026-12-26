namespace VRCast.Tracking
{
    /// <summary>
    /// 体の推定が一瞬消えたとき、直前の上半身・腰を短時間残す。
    /// 手の点は新しいフレームの値を使う。
    /// </summary>
    public static class BodyPoseHold
    {
        // 見失い直後に最後の体を残す秒数（脚の保持と同じ）
        public const float Seconds = 0.4f;

        /// <summary>
        /// held の体の点を latest へ写し、手だけ latest のまま残す。
        /// </summary>
        public static BodyTrackingFrame KeepPose(BodyTrackingFrame held, BodyTrackingFrame latest)
        {
            // 新しいフレームの手を残したまま、肩・腕・腰・脚・部屋位置は直前の体を使う
            latest.HasPose = true;
            latest.Left = CopyArmPose(held.Left, latest.Left);
            latest.Right = CopyArmPose(held.Right, latest.Right);
            latest.LeftLeg = held.LeftLeg;
            latest.RightLeg = held.RightLeg;
            latest.HasFace = held.HasFace;
            latest.Face = held.Face;
            latest.HasRoot = held.HasRoot;
            latest.RootImageX = held.RootImageX;
            latest.RootImageY = held.RootImageY;
            latest.RootImageWidth = held.RootImageWidth;
            latest.RootWorldWidth = held.RootWorldWidth;
            latest.RootFromHips = held.RootFromHips;
            latest.ImageAspect = held.ImageAspect;
            return latest;
        }

        /// <summary>
        /// 腕の関節だけ held から取り、手の点は latest を残す。
        /// </summary>
        private static ArmTrackingData CopyArmPose(ArmTrackingData held, ArmTrackingData latest)
        {
            latest.HasArm = held.HasArm;
            latest.HasShoulder = held.HasShoulder;
            latest.HasElbow = held.HasElbow;
            latest.HasWrist = held.HasWrist;
            latest.Shoulder = held.Shoulder;
            latest.Elbow = held.Elbow;
            latest.Wrist = held.Wrist;
            return latest;
        }
    }
}
