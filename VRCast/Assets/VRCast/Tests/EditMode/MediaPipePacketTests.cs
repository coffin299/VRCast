using System;
using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    /// <summary>
    /// MediaPipe トラッカーの JSON 解析（座標変換・BlendShape の割り当て・部分的な欠けの扱い）を検証する。
    /// </summary>
    public class MediaPipePacketTests
    {
        [Test]
        public void TryParse_Face_ReadsPositionEyesAndMouth()
        {
            // 単位回転・平行移動 (1, 2, 3) cm、映像上の右目（本人の左目）を閉じ、口を最大まで開いた顔
            MediaPipePacket.Message message = CreateMessage();
            message.matrix = RowMajor(Matrix4x4.Translate(new Vector3(1f, 2f, 3f)));
            SetScore(message, "eyeBlinkRight", 1f);
            SetScore(message, "jawOpen", 0.6f);

            // 位置は z 反転・dm 単位、目は本人の左だけ閉じ、口は 1 になること
            Assert.That(Parse(message, out bool hasFace, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(hasFace, Is.True);
            Assert.That(Quaternion.Angle(face.HeadRotation, Quaternion.identity), Is.LessThan(0.01f));
            Assert.That(Vector3.Distance(face.HeadPosition, new Vector3(0.1f, 0.2f, -0.3f)), Is.LessThan(1e-5f));
            Assert.That(face.EyeOpenLeft, Is.EqualTo(0f).Within(1e-5f));
            Assert.That(face.EyeOpenRight, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(face.MouthOpen, Is.EqualTo(1f).Within(1e-5f));
        }

        [Test]
        public void TryParse_Face_ReadsCheekWiden()
        {
            // 頬の幅の広がりはそのまま読み、送られていなければ 0 になること
            MediaPipePacket.Message message = CreateMessage();
            message.cheekWiden = 0.04f;
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.CheekWiden, Is.EqualTo(0.04f).Within(1e-5f));

            Assert.That(Parse(CreateMessage(), out _, out FaceTrackingFrame missing, out _), Is.True);
            Assert.That(missing.CheekWiden, Is.EqualTo(0f));
            Assert.That(missing.CheekPuffDirect, Is.EqualTo(0f));
            Assert.That(missing.MouthShift, Is.EqualTo(0f));
        }

        [Test]
        public void TryParse_Face_ReadsMouthShift()
        {
            // 口の横ずれはそのまま読み、送られていなければ 0 になること
            MediaPipePacket.Message message = CreateMessage();
            message.mouthShift = -0.04f;
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.MouthShift, Is.EqualTo(-0.04f).Within(1e-5f));
        }

        [Test]
        public void TryParse_Face_ReadsLegacyCheekPuff()
        {
            // 初期のトラッカーが送った 0〜1 の推定は CheekPuffDirect に入ること
            MediaPipePacket.Message message = CreateMessage();
            message.cheekPuff = 0.7f;
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.CheekPuffDirect, Is.EqualTo(0.7f).Within(1e-5f));
        }

        [Test]
        public void TryParse_Face_ConvertsRotationAxes()
        {
            // MediaPipe の回転 (x, y, z, w) は Unity の (x, -y, -z, w) になること
            Quaternion source = Quaternion.Normalize(new Quaternion(0.1f, 0.2f, 0.3f, 0.927f));
            MediaPipePacket.Message message = CreateMessage();
            message.matrix = RowMajor(Matrix4x4.Rotate(source));

            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Quaternion expected = new Quaternion(source.x, -source.y, -source.z, source.w);
            Assert.That(Quaternion.Angle(face.HeadRotation, expected), Is.LessThan(0.01f));
        }

        [Test]
        public void TryParse_Face_GazeFromLookShapes()
        {
            // 本人の右を見る（左目の内寄せ・右目の外寄せ）・半分上を見る
            MediaPipePacket.Message message = CreateMessage();
            SetScore(message, "eyeLookInLeft", 1f);
            SetScore(message, "eyeLookOutRight", 1f);
            SetScore(message, "eyeLookUpLeft", 0.5f);
            SetScore(message, "eyeLookUpRight", 0.5f);

            // 右 30°・上 15° になること
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.HasGaze, Is.True);
            Assert.That(face.Gaze.x, Is.EqualTo(30f).Within(1e-4f));
            Assert.That(face.Gaze.y, Is.EqualTo(15f).Within(1e-4f));
        }

        [Test]
        public void TryParse_Face_CombinesExpressionScores()
        {
            // 口角を最大、眉を下げ切った顔
            MediaPipePacket.Message message = CreateMessage();
            SetScore(message, "mouthSmileLeft", 1f);
            SetScore(message, "mouthSmileRight", 1f);
            SetScore(message, "browDownLeft", 1f);
            SetScore(message, "browDownRight", 1f);

            // 笑顔・怒りは 1、驚き・悲しみは 0 になること
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.HasExpression, Is.True);
            Assert.That(face.Expression.Smile, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(face.Expression.Angry, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(face.Expression.Surprise, Is.EqualTo(0f).Within(1e-5f));
            Assert.That(face.Expression.Sad, Is.EqualTo(0f).Within(1e-5f));
        }

        [Test]
        public void TryParse_Face_SeparatesSurpriseFromSad()
        {
            // 眉全体を上げた顔は驚きで、悲しみにはならないこと
            MediaPipePacket.Message surprised = CreateMessage();
            SetScore(surprised, "browInnerUp", 0.8f);
            SetScore(surprised, "browOuterUpLeft", 0.8f);
            SetScore(surprised, "browOuterUpRight", 0.8f);
            Assert.That(Parse(surprised, out _, out FaceTrackingFrame surprise, out _), Is.True);
            Assert.That(surprise.Expression.Surprise, Is.EqualTo(0.8f).Within(1e-5f));
            Assert.That(surprise.Expression.Sad, Is.EqualTo(0f).Within(1e-5f));

            // 眉の内側だけ上げて口角を下げた顔は、驚きより悲しみが強いこと
            MediaPipePacket.Message sad = CreateMessage();
            SetScore(sad, "browInnerUp", 0.6f);
            SetScore(sad, "mouthFrownLeft", 0.2f);
            SetScore(sad, "mouthFrownRight", 0.2f);
            Assert.That(Parse(sad, out _, out FaceTrackingFrame sadFace, out _), Is.True);
            Assert.That(sadFace.Expression.Sad, Is.EqualTo(0.8f).Within(1e-5f));
            Assert.That(sadFace.Expression.Surprise, Is.EqualTo(0.3f).Within(1e-5f));
        }

        [Test]
        public void TryParse_Face_PoutFromPucker()
        {
            // 口を強くとがらせた顔はふくれっ面が 1 になること
            MediaPipePacket.Message message = CreateMessage();
            SetScore(message, "mouthPucker", 0.9f);
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.Expression.Pout, Is.EqualTo(1f).Within(1e-5f));
        }

        [Test]
        public void WinkScore_OneEyeClosed()
        {
            // 片目だけ閉じれば強く、両目を閉じた（まばたき）・両目を開けたままなら 0 になること
            Assert.That(ArKitFace.WinkScore(0.9f, 0.05f), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(ArKitFace.WinkScore(0.9f, 0.9f), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(ArKitFace.WinkScore(0.05f, 0.05f), Is.EqualTo(0f).Within(1e-5f));
        }

        [Test]
        public void SquintScore_HalfClosedBothEyes()
        {
            // 両目を半分閉じれば強く、閉じきり・片目だけ・下向きの視線では 0 になること
            Assert.That(ArKitFace.SquintScore(0.5f, 0.5f, 0f), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(ArKitFace.SquintScore(0.9f, 0.9f, 0f), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(ArKitFace.SquintScore(0.9f, 0.1f, 0f), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(ArKitFace.SquintScore(0.5f, 0.5f, 0.7f), Is.EqualTo(0f).Within(1e-5f));
        }

        [Test]
        public void AdjustExpression_EyeOpenOffsetSuppressesSquint()
        {
            // 両目が少し細く映る（閉じ具合 0.4）フレームを用意
            var scores = new float[ArKitFace.BlendShapeNames.Length];
            scores[ArKitFace.EyeBlinkLeft] = 0.35f;
            scores[ArKitFace.EyeBlinkRight] = 0.35f;
            var face = new FaceTrackingFrame();
            ArKitFace.Fill(scores, ArKitRange.MediaPipe, ref face);

            // 補正なしでは受信時の値のまま、補正分の半目はジト目にならないこと
            Assert.That(face.Expression.Squint, Is.GreaterThan(0.5f));
            Assert.That(ArKitFace.AdjustExpression(face, 0f).Squint, Is.EqualTo(face.Expression.Squint));
            Assert.That(ArKitFace.AdjustExpression(face, 0.5f).Squint, Is.EqualTo(0f).Within(1e-5f));

            // 閉じ切った片目（ウインク）は補正しても変わらないこと
            scores[ArKitFace.EyeBlinkLeft] = 0.9f;
            scores[ArKitFace.EyeBlinkRight] = 0.05f;
            ArKitFace.Fill(scores, ArKitRange.MediaPipe, ref face);
            Assert.That(ArKitFace.AdjustExpression(face, 0.5f).Wink, Is.EqualTo(face.Expression.Wink).Within(1e-5f));
        }

        [Test]
        public void TryParse_Face_PassesBlendShapesWithMediaPipeRange()
        {
            // パーフェクトシンク用に受信値と MediaPipe のまばたきの範囲が渡ること
            MediaPipePacket.Message message = CreateMessage();
            SetScore(message, "mouthSmileLeft", 0.4f);
            Assert.That(Parse(message, out _, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(face.BlendShapes, Is.Not.Null);
            Assert.That(face.BlendShapes[ArKitFace.IndexOf("mouthSmileLeft")], Is.EqualTo(0.4f).Within(1e-5f));
            Assert.That(face.BlendShapeRange.BlinkClosed, Is.EqualTo(ArKitRange.MediaPipe.BlinkClosed));
        }

        [Test]
        public void TryParse_BrokenFace_KeepsPacketWithoutFace()
        {
            // 行列の要素数が足りない顔は「顔なし」で、パケット自体は使えること
            MediaPipePacket.Message message = CreateMessage();
            message.matrix = new float[3];

            Assert.That(Parse(message, out bool hasFace, out _, out _), Is.True);
            Assert.That(hasFace, Is.False);
        }

        [Test]
        public void TryParse_Arms_KeepsSidesFlipsYAndChecksVisibility()
        {
            // MediaPipe ラベルの左腕は全点が見え、右腕は手首が見えていない
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.arms = new float[MediaPipePacket.ArmPointCount * 3];
            message.visibility = new[] { 1f, 1f, 1f, 1f, 1f, 0.1f };
            WritePoint(message.arms, MediaPipePacket.LeftElbow, new Vector3(0.1f, 0.2f, 0.3f));

            // ラベルの左は本人の左腕として使え、x はそのまま・y は上向きに反転していること
            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.Left.HasArm, Is.True);
            Assert.That(body.Right.HasArm, Is.False);
            Assert.That(Vector3.Distance(body.Left.Elbow, new Vector3(0.1f, -0.2f, 0.3f)), Is.LessThan(1e-5f));

            // 手首が隠れていても肩は使えること
            Assert.That(body.Left.HasShoulder, Is.True);
            Assert.That(body.Right.HasShoulder, Is.True);
            Assert.That(body.HasPose, Is.True);
            Assert.That(body.Left.HasElbow, Is.True);
            Assert.That(body.Left.HasWrist, Is.True);
        }

        [Test]
        public void TryParse_Legs_KeepsSidesFlipsYAndChecksVisibility()
        {
            // 左脚は腰・膝・足首・足先が見え、右脚は足首が見えていない
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.legs = new float[MediaPipePacket.LegPointCount * 3];
            message.legVisibility = new[] { 1f, 1f, 1f, 1f, 1f, 0.1f, 1f, 1f };
            WritePoint(message.legs, MediaPipePacket.LeftKnee, new Vector3(0.2f, 0.4f, 0.1f));

            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.LeftLeg.HasLeg, Is.True);
            Assert.That(body.LeftLeg.HasFoot, Is.True);
            Assert.That(body.LeftLeg.HasHeel, Is.False);
            Assert.That(body.RightLeg.HasLeg, Is.False);
            Assert.That(Vector3.Distance(body.LeftLeg.Knee, new Vector3(0.2f, -0.4f, 0.1f)), Is.LessThan(1e-5f));
        }

        [Test]
        public void TryParse_Root_ReadsHipImagePosition()
        {
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.root = new[] { 0.4f, 0.6f, 0.2f, 0.35f };
            message.imageAspect = 16f / 9f;

            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.HasRoot, Is.True);
            Assert.That(body.RootImageX, Is.EqualTo(0.4f).Within(0.0001f));
            Assert.That(body.RootImageY, Is.EqualTo(0.6f).Within(0.0001f));
            Assert.That(body.RootImageWidth, Is.EqualTo(0.2f).Within(0.0001f));
            Assert.That(body.RootWorldWidth, Is.EqualTo(0.35f).Within(0.0001f));
            Assert.That(body.RootFromHips, Is.True);
            Assert.That(body.ImageAspect, Is.EqualTo(16f / 9f).Within(0.0001f));
        }

        [Test]
        public void TryParse_RootWithOrigin_ReadsShoulderOrigin()
        {
            // 末尾 0 は肩と胸が原点
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.root = new[] { 0.4f, 0.6f, 0.2f, 0.35f, 0f };

            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.HasRoot, Is.True);
            Assert.That(body.RootFromHips, Is.False);
        }

        [Test]
        public void TryParse_MissingRoot_HasNoRoot()
        {
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            string json = JsonUtility.ToJson(message);
            json = json.Replace(",\"root\":null", string.Empty).Replace("\"root\":null,", string.Empty);

            Assert.That(MediaPipePacket.TryParse(json, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.HasRoot, Is.False);
        }

        [Test]
        public void TryParse_MissingLegs_HasNoLegs()
        {
            // 脚フィールドの無い古いトラッカーでも腕のパケットは読め、脚は無しになること
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.arms = new float[MediaPipePacket.ArmPointCount * 3];
            message.visibility = new float[MediaPipePacket.ArmPointCount];
            string json = JsonUtility.ToJson(message);
            json = json.Replace(",\"legs\":null", string.Empty).Replace(",\"legVisibility\":null", string.Empty);
            json = json.Replace("\"legs\":null,", string.Empty).Replace("\"legVisibility\":null,", string.Empty);

            Assert.That(MediaPipePacket.TryParse(json, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.LeftLeg.HasLeg, Is.False);
            Assert.That(body.RightLeg.HasLeg, Is.False);
            Assert.That(body.LeftLeg.HasFoot, Is.False);
            Assert.That(body.LeftLeg.HasHeel, Is.False);
        }

        [Test]
        public void TryParse_LegsWithHeels_ReadsHeelAndKeepsEightPointLayout()
        {
            // 10 点（末尾が左かかと・右かかと）。右かかとは可視度不足
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.legs = new float[MediaPipePacket.LegPointCountWithHeels * 3];
            message.legVisibility = new[] { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 0.1f };
            WritePoint(message.legs, MediaPipePacket.LeftHeel, new Vector3(0.1f, 0.2f, 0.3f));
            WritePoint(message.legs, MediaPipePacket.LeftFootIndex, new Vector3(0.4f, 0.5f, 0.6f));

            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.LeftLeg.HasLeg, Is.True);
            Assert.That(body.LeftLeg.HasFoot, Is.True);
            Assert.That(body.LeftLeg.HasHeel, Is.True);
            Assert.That(body.RightLeg.HasHeel, Is.False);
            Assert.That(Vector3.Distance(body.LeftLeg.Heel, new Vector3(0.1f, -0.2f, 0.3f)), Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(body.LeftLeg.Foot, new Vector3(0.4f, -0.5f, 0.6f)), Is.LessThan(1e-5f));
        }

        [Test]
        public void TryParse_Head_UsesEyesMidpointOrNose()
        {
            // 体が映り、両目が見えている（鼻・左目・右目の順）
            MediaPipePacket.Message message = CreateMessage();
            message.pose = true;
            message.arms = new float[MediaPipePacket.ArmPointCount * 3];
            message.visibility = new float[MediaPipePacket.ArmPointCount];
            message.head = new float[MediaPipePacket.HeadPointCount * 3];
            message.headVisibility = new[] { 1f, 1f, 1f };
            WritePoint(message.head, 0, new Vector3(0f, 0.5f, -0.1f));
            WritePoint(message.head, 1, new Vector3(0.03f, 0.4f, 0f));
            WritePoint(message.head, 2, new Vector3(-0.03f, 0.4f, 0f));

            // 両目の中点（y 反転）が顔の位置になること
            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.HasFace, Is.True);
            Assert.That(Vector3.Distance(body.Face, new Vector3(0f, -0.4f, 0f)), Is.LessThan(1e-5f));

            // 目が隠れていれば鼻を使うこと
            message.headVisibility = new[] { 1f, 0.1f, 1f };
            Assert.That(Parse(message, out _, out _, out body), Is.True);
            Assert.That(Vector3.Distance(body.Face, new Vector3(0f, -0.5f, -0.1f)), Is.LessThan(1e-5f));

            // 古いトラッカー（顔の点なし）は顔の位置なしになること
            message.head = null;
            message.headVisibility = null;
            Assert.That(Parse(message, out _, out _, out body), Is.True);
            Assert.That(body.HasFace, Is.False);
        }

        [Test]
        public void TryParse_Hands_ReadsOnlyVisibleHand()
        {
            // ラベルの左手だけ映っている（右手は空配列）
            MediaPipePacket.Message message = CreateMessage();
            message.leftHand = new float[MediaPipePacket.HandPointCount * 3];
            message.rightHand = new float[0];
            WritePoint(message.leftHand, 20, new Vector3(0.01f, 0.02f, 0.03f));

            // 本人の左手として 21 点（y 反転）、右手は無しになること
            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.Left.HasHand, Is.True);
            Assert.That(body.Left.Hand.Length, Is.EqualTo(MediaPipePacket.HandPointCount));
            Assert.That(Vector3.Distance(body.Left.Hand[20], new Vector3(0.01f, -0.02f, 0.03f)), Is.LessThan(1e-5f));
            Assert.That(body.Right.HasHand, Is.False);

            // 指先の判定が無い古い送信は、判定なしのままであること
            Assert.That(body.Left.HasFingertipInfo, Is.False);
        }

        [Test]
        public void TryParse_HandTips_ReadsEachSide()
        {
            // 左手の指先は画面内、右手は画面の端で切れている
            MediaPipePacket.Message message = CreateMessage();
            message.leftHand = new float[MediaPipePacket.HandPointCount * 3];
            message.rightHand = new float[MediaPipePacket.HandPointCount * 3];
            message.handTips = new[] { 1, 0 };

            Assert.That(Parse(message, out _, out _, out BodyTrackingFrame body), Is.True);
            Assert.That(body.Left.HasFingertipInfo, Is.True);
            Assert.That(body.Left.FingertipsVisible, Is.True);
            Assert.That(body.Right.HasFingertipInfo, Is.True);
            Assert.That(body.Right.FingertipsVisible, Is.False);
        }

        [Test]
        public void TryParse_WrongVersionOrInvalidJson_ReturnsFalse()
        {
            // 別バージョンの送信側は拒否すること
            MediaPipePacket.Message message = CreateMessage();
            message.v = MediaPipePacket.ProtocolVersion + 1;
            Assert.That(Parse(message, out _, out _, out _), Is.False);

            // JSON として読めないものは拒否すること
            Assert.That(MediaPipePacket.TryParse("{ not json", out _, out _, out _), Is.False);
            Assert.That(MediaPipePacket.TryParse(string.Empty, out _, out _, out _), Is.False);
        }

        [Test]
        public void TryParse_Face_AcceptsLegacyBlendShapeCount()
        {
            // tongueOut 追加前の 51 種の配列も読み、末尾は 0 になること
            MediaPipePacket.Message message = CreateMessage();
            message.blendshapes = new float[ArKitFace.BlendShapeNames.Length - 1];
            SetScore(message, "jawOpen", 0.6f);

            Assert.That(Parse(message, out bool hasFace, out FaceTrackingFrame face, out _), Is.True);
            Assert.That(hasFace, Is.True);
            Assert.That(face.BlendShapes.Length, Is.EqualTo(ArKitFace.BlendShapeNames.Length));
            Assert.That(face.BlendShapes[ArKitFace.IndexOf("tongueOut")], Is.EqualTo(0f));
            Assert.That(face.MouthOpen, Is.EqualTo(1f).Within(1e-5f));
        }

        private static MediaPipePacket.Message CreateMessage()
        {
            // 単位行列・全スコア 0 の顔だけを含むメッセージ
            return new MediaPipePacket.Message
            {
                v = MediaPipePacket.ProtocolVersion,
                face = true,
                matrix = RowMajor(Matrix4x4.identity),
                blendshapes = new float[ArKitFace.BlendShapeNames.Length],
            };
        }

        private static bool Parse(
            MediaPipePacket.Message message, out bool hasFace, out FaceTrackingFrame face, out BodyTrackingFrame body)
        {
            // 送信側と同じく JSON（UTF-8 バイト列）にしてから解析する
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(JsonUtility.ToJson(message));
            return MediaPipePacket.TryParse(bytes, bytes.Length, out hasFace, out face, out body);
        }

        private static void SetScore(MediaPipePacket.Message message, string name, float value)
        {
            // 名前の位置にスコアを書き込む
            message.blendshapes[Array.IndexOf(ArKitFace.BlendShapeNames, name)] = value;
        }

        private static float[] RowMajor(Matrix4x4 matrix)
        {
            // 送信側（numpy の flatten）と同じ行優先の 16 要素
            var values = new float[16];
            for (int i = 0; i < 16; i++)
            {
                values[i] = matrix[i / 4, i % 4];
            }

            return values;
        }

        private static void WritePoint(float[] values, int point, Vector3 value)
        {
            // 1 点は x, y, z の 3 要素
            values[point * 3] = value.x;
            values[point * 3 + 1] = value.y;
            values[point * 3 + 2] = value.z;
        }
    }
}
