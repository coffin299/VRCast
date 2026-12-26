using System;
using System.Text;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// 同梱の MediaPipe トラッカー（Tools/MediaPipeTracker/vrcast_tracker.py）が送る JSON（UTF-8、1 パケット 1 フレーム）を解析する。
    /// 座標変換:
    /// - 頭の変換行列は MediaPipe の右手系（x = 映像の右、y = 上、z = カメラ側、単位 cm）。
    ///   回転は z 反転（カメラ基準の Unity 座標）とアバター正面への 180° 回転をまとめて (x, -y, -z, w)、位置は (x, y, -z)。
    /// - 腕・手・脚の点は MediaPipe の world 座標（x = 映像の右、y = 下、z = 奥）→ カメラ基準の Unity 座標 (x, -y, z)。
    /// </summary>
    public static class MediaPipePacket
    {
        // 送信側と一致させるプロトコル番号（互換性のない変更時に両方で増やす）
        public const int ProtocolVersion = 1;

        // 腕の点の数と並び（MediaPipe ラベルの左肩・右肩・左肘・右肘・左手首・右手首。本人の左右とは逆）
        public const int ArmPointCount = 6;
        public const int LeftShoulder = 0;
        public const int RightShoulder = 1;
        public const int LeftElbow = 2;
        public const int RightElbow = 3;
        public const int LeftWrist = 4;
        public const int RightWrist = 5;

        // 体の推定の顔の点の数と並び（鼻・左目・右目）
        public const int HeadPointCount = 3;
        private const int Nose = 0;
        private const int LeftEye = 1;
        private const int RightEye = 2;

        // 手の点の数
        public const int HandPointCount = 21;

        // 脚の点の数と並び（左腰・右腰・左膝・右膝・左足首・右足首・左足先・右足先。古いトラッカーは送らない）
        // かかと付きは末尾に左かかと・右かかとを足した 10 点。先頭 8 点の並びは変えない
        public const int LegPointCount = 8;
        public const int LegPointCountWithHeels = 10;
        public const int LeftHip = 0;
        public const int RightHip = 1;
        public const int RootValueCount = 4;

        // 新しいトラッカーが末尾に足す原点の種類（1 = 腰、0 = 肩と胸）
        public const int RootValueCountWithOrigin = 5;
        public const int LeftKnee = 2;
        public const int RightKnee = 3;
        public const int LeftAnkle = 4;
        public const int RightAnkle = 5;
        public const int LeftFootIndex = 6;
        public const int RightFootIndex = 7;
        public const int LeftHeel = 8;
        public const int RightHeel = 9;

        // 変換行列の要素数（4×4、行優先）
        private const int MatrixSize = 16;

        // 頭の位置の単位変換（cm → dm。OpenSeeFace と同程度の値にして Body lean の強さを共通にする）
        private const float PositionScale = 0.1f;

        // 腕の点を使う可視度の下限（画面外の推定値で腕が暴れないように）
        private const float MinVisibility = 0.5f;

        /// <summary>
        /// 送信される JSON の形（フィールド名は送信側と一致させる。欠けた配列は null）。
        /// </summary>
        [Serializable]
        public class Message
        {
            public int v;

            // 顔: 変換行列（4×4 行優先）と ArKitFace.BlendShapeNames 順のスコア
            public bool face;
            public float[] matrix;
            public float[] blendshapes;

            // 頬の幅の真顔の基準からの広がり（割合。古いトラッカーは送らず 0）
            public float cheekWiden;

            // 顔の点から推定した頬のふくらみ 0〜1（初期の送信。cheekWiden が無ければこれを使う）
            public float cheekPuff;

            // 口の左右のずれ（正 = 映像の右、両目幅に対する割合。古いトラッカーは送らず 0）
            public float mouthShift;

            // 腕: ArmPointCount 点の world 座標（x, y, z の繰り返し）と可視度
            public bool pose;
            public float[] arms;
            public float[] visibility;

            // 体の推定の顔の点: HeadPointCount 点の world 座標と可視度（古いトラッカーは送らず null）
            public float[] head;
            public float[] headVisibility;

            // 脚: 8 点、または末尾にかかとを足した 10 点の world 座標と可視度（古いトラッカーは送らず null）
            public float[] legs;
            public float[] legVisibility;

            // 歩き回る位置（画像上の原点 x・y、画像上の肩幅、実寸の肩幅 m。新しいトラッカーは末尾に腰原点なら 1。古いトラッカーは送らず null）
            public float[] root;

            // 映像の縦横比（幅/高さ。古いトラッカーは送らず 0）
            public float imageAspect;

            // 手: 本人の左手・右手の 21 点の world 座標（映っていなければ空）
            public float[] leftHand;
            public float[] rightHand;

            // 指先が画面内か（[左手, 右手] の 1/0。古いトラッカーは送らず null）
            public int[] handTips;
        }

        /// <summary>
        /// buffer[0..length) の UTF-8 JSON を解析する。
        /// </summary>
        public static bool TryParse(
            byte[] buffer, int length, out bool hasFace, out FaceTrackingFrame face, out BodyTrackingFrame body)
        {
            // 範囲外の長さは不正
            if (buffer == null || length <= 0 || length > buffer.Length)
            {
                hasFace = false;
                face = default;
                body = default;
                return false;
            }

            return TryParse(Encoding.UTF8.GetString(buffer, 0, length), out hasFace, out face, out body);
        }

        /// <summary>
        /// JSON 1 フレームを解析する。JSON 不正・プロトコル不一致なら false。
        /// 顔・腕・手は個別に検証し、壊れた部分だけ「無し」扱いにする（hasFace / HasArm / HasHand）。
        /// </summary>
        public static bool TryParse(string json, out bool hasFace, out FaceTrackingFrame face, out BodyTrackingFrame body)
        {
            hasFace = false;
            face = default;
            body = default;

            // 空文字は不正
            if (string.IsNullOrEmpty(json))
            {
                return false;
            }

            Message message;
            try
            {
                message = JsonUtility.FromJson<Message>(json);
            }
            catch (ArgumentException)
            {
                // JSON として読めない
                return false;
            }

            // 別バージョンの送信側とは値の並びが違うため使わない
            if (message == null || message.v != ProtocolVersion)
            {
                return false;
            }

            // 顔・腕・手をそれぞれ読み取る
            hasFace = message.face && TryReadFace(message, out face);
            if (message.pose)
            {
                // 体の推定があった印。各関節の認識は可視度で別に見る
                body.HasPose = true;
                ReadArms(message.arms, message.visibility, ref body);
                ReadHead(message.head, message.headVisibility, ref body);
                ReadLegs(message.legs, message.legVisibility, ref body);
                ReadRoot(message.root, ref body);
                body.ImageAspect = TrackingMath.AllFinite(message.imageAspect) ? message.imageAspect : 0f;
            }

            // 手の左右は体のラベル（本人基準）に合わせて送られてくるため、そのまま使う
            body.Left.Hand = ReadHand(message.leftHand);
            body.Right.Hand = ReadHand(message.rightHand);
            ReadHandTips(message.handTips, ref body);
            return true;
        }

        private static bool TryReadFace(Message message, out FaceTrackingFrame face)
        {
            face = default;
            float[] m = message.matrix;
            float[] scores = message.blendshapes;

            // 要素数の不一致・非有限値を含む顔は使わない（古いトラッカーの 51 種は末尾 tongueOut = 0 を足す）
            int shapeCount = ArKitFace.BlendShapeNames.Length;
            bool sized = m != null && m.Length == MatrixSize && scores != null
                && (scores.Length == shapeCount || scores.Length == shapeCount - 1);
            if (!sized || !TrackingMath.AllFinite(m) || !TrackingMath.AllFinite(scores))
            {
                return false;
            }

            if (scores.Length == shapeCount - 1)
            {
                var padded = new float[shapeCount];
                Array.Copy(scores, padded, scores.Length);
                scores = padded;
            }

            // 回転部分の Z 列（顔の正面）と Y 列（顔の上）。潰れた行列は使えない
            var forward = new Vector3(m[2], m[6], m[10]);
            var up = new Vector3(m[1], m[5], m[9]);
            if (forward.sqrMagnitude < 1e-8f || up.sqrMagnitude < 1e-8f)
            {
                return false;
            }

            // 行列の回転（右手系のまま四元数へ）を Unity のアバター基準へ変換
            Quaternion q = Quaternion.LookRotation(forward, up);
            face.HeadRotation = Quaternion.Normalize(new Quaternion(q.x, -q.y, -q.z, q.w));

            // 平行移動（cm）をカメラ基準の Unity 座標（dm）へ
            face.HeadPosition = new Vector3(m[3], m[7], -m[11]) * PositionScale;

            // 目・口・視線・表情とパーフェクトシンク用の値（MediaPipe の左右は映像基準のまま。受信ごとに新しい配列のため複製しない）
            ArKitFace.Fill(scores, ArKitRange.MediaPipe, ref face);

            // 頬の幅の広がり（非有限値は広がり無し扱い）と、古いトラッカーの 0〜1 推定
            face.CheekWiden = TrackingMath.AllFinite(message.cheekWiden) ? message.cheekWiden : 0f;
            face.CheekPuffDirect = TrackingMath.AllFinite(message.cheekPuff) ? Mathf.Clamp01(message.cheekPuff) : 0f;
            face.MouthShift = TrackingMath.AllFinite(message.mouthShift) ? message.mouthShift : 0f;
            return true;
        }

        private static void ReadArms(float[] points, float[] visibility, ref BodyTrackingFrame body)
        {
            // 要素数の不一致・非有限値は腕なし
            bool sized = points != null && points.Length == ArmPointCount * 3
                && visibility != null && visibility.Length == ArmPointCount;
            if (!sized || !TrackingMath.AllFinite(points) || !TrackingMath.AllFinite(visibility))
            {
                return;
            }

            // MediaPipe の体の左右ラベルは本人基準なので、そのまま本人の左腕・右腕にする
            body.Left = ReadArm(points, visibility, LeftShoulder, LeftElbow, LeftWrist);
            body.Right = ReadArm(points, visibility, RightShoulder, RightElbow, RightWrist);
        }

        private static ArmTrackingData ReadArm(float[] points, float[] visibility, int shoulder, int elbow, int wrist)
        {
            // 肩・肘・手首がすべて映っているときだけ腕の向きを使う
            return new ArmTrackingData
            {
                HasArm = visibility[shoulder] >= MinVisibility && visibility[elbow] >= MinVisibility
                    && visibility[wrist] >= MinVisibility,
                HasShoulder = visibility[shoulder] >= MinVisibility,
                HasElbow = visibility[elbow] >= MinVisibility,
                HasWrist = visibility[wrist] >= MinVisibility,
                Shoulder = ToUnity(points, shoulder),
                Elbow = ToUnity(points, elbow),
                Wrist = ToUnity(points, wrist),
            };
        }

        private static void ReadHead(float[] points, float[] visibility, ref BodyTrackingFrame body)
        {
            // 要素数の不一致・非有限値（古いトラッカーは null）は顔の位置なし
            bool sized = points != null && points.Length == HeadPointCount * 3
                && visibility != null && visibility.Length == HeadPointCount;
            if (!sized || !TrackingMath.AllFinite(points) || !TrackingMath.AllFinite(visibility))
            {
                return;
            }

            // 両目が映っていればその中点、無ければ鼻を顔の位置にする
            if (visibility[LeftEye] >= MinVisibility && visibility[RightEye] >= MinVisibility)
            {
                body.HasFace = true;
                body.Face = (ToUnity(points, LeftEye) + ToUnity(points, RightEye)) * 0.5f;
            }
            else if (visibility[Nose] >= MinVisibility)
            {
                body.HasFace = true;
                body.Face = ToUnity(points, Nose);
            }
        }

        private static void ReadLegs(float[] points, float[] visibility, ref BodyTrackingFrame body)
        {
            // 8 点（かかとなし）と 10 点（末尾がかかと）だけ読む。それ以外・非有限値は脚なし
            bool withHeels = points != null && points.Length == LegPointCountWithHeels * 3
                && visibility != null && visibility.Length == LegPointCountWithHeels;
            bool legacy = points != null && points.Length == LegPointCount * 3
                && visibility != null && visibility.Length == LegPointCount;
            if ((!withHeels && !legacy) || !TrackingMath.AllFinite(points) || !TrackingMath.AllFinite(visibility))
            {
                return;
            }

            // 体の左右ラベルは本人基準なので、そのまま本人の左脚・右脚にする
            int leftHeel = withHeels ? LeftHeel : -1;
            int rightHeel = withHeels ? RightHeel : -1;
            body.LeftLeg = ReadLeg(points, visibility, LeftHip, LeftKnee, LeftAnkle, LeftFootIndex, leftHeel);
            body.RightLeg = ReadLeg(points, visibility, RightHip, RightKnee, RightAnkle, RightFootIndex, rightHeel);
        }

        private static void ReadRoot(float[] root, ref BodyTrackingFrame body)
        {
            // 要素数の不一致・非有限値・肩幅が潰れているときは位置なし（古いトラッカーは null）
            bool withOrigin = root != null && root.Length == RootValueCountWithOrigin;
            if (root == null || (root.Length != RootValueCount && !withOrigin)
                || !TrackingMath.AllFinite(root) || root[2] < 0.02f)
            {
                return;
            }

            body.HasRoot = true;
            body.RootImageX = root[0];
            body.RootImageY = root[1];
            body.RootImageWidth = root[2];
            body.RootWorldWidth = root[3];
            // 4 要素の古い送信は腰が見えているときだけ届くので、腰原点とみなす
            body.RootFromHips = !withOrigin || root[4] >= 0.5f;
        }

        private static LegTrackingData ReadLeg(
            float[] points, float[] visibility, int hip, int knee, int ankle, int foot, int heel)
        {
            // 腰・膝・足首がすべて映っているときだけ脚の曲げを使う
            bool hasLeg = visibility[hip] >= MinVisibility && visibility[knee] >= MinVisibility
                && visibility[ankle] >= MinVisibility;
            bool hasFoot = hasLeg && visibility[foot] >= MinVisibility;
            bool hasHeel = heel >= 0 && hasLeg && visibility[heel] >= MinVisibility;
            return new LegTrackingData
            {
                HasLeg = hasLeg,
                HasFoot = hasFoot,
                HasHeel = hasHeel,
                Hip = ToUnity(points, hip),
                Knee = ToUnity(points, knee),
                Ankle = ToUnity(points, ankle),
                Foot = ToUnity(points, foot),
                Heel = hasHeel ? ToUnity(points, heel) : default,
                HipVisibility = visibility[hip],
                KneeVisibility = visibility[knee],
                AnkleVisibility = visibility[ankle],
                FootVisibility = visibility[foot],
                HeelVisibility = heel >= 0 ? visibility[heel] : 0f,
            };
        }

        private static void ReadHandTips(int[] tips, ref BodyTrackingFrame body)
        {
            // 2 要素以外（古いトラッカーの null を含む）は判定なし
            if (tips == null || tips.Length != 2)
            {
                return;
            }

            body.Left.HasFingertipInfo = true;
            body.Left.FingertipsVisible = tips[0] != 0;
            body.Right.HasFingertipInfo = true;
            body.Right.FingertipsVisible = tips[1] != 0;
        }

        private static Vector3[] ReadHand(float[] values)
        {
            // 21 点そろった有限値のときだけ手あり（空配列 = 映っていない）
            if (values == null || values.Length != HandPointCount * 3 || !TrackingMath.AllFinite(values))
            {
                return null;
            }

            var hand = new Vector3[HandPointCount];
            for (int i = 0; i < HandPointCount; i++)
            {
                hand[i] = ToUnity(values, i);
            }

            return hand;
        }

        private static Vector3 ToUnity(float[] values, int point)
        {
            // MediaPipe の world 座標（x = 映像の右、y = 下）をカメラ基準の Unity 座標（x = 映像の右、y = 上）へ
            int index = point * 3;
            return new Vector3(values[index], -values[index + 1], values[index + 2]);
        }
    }
}
