using System.Text;
using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    /// <summary>
    /// 実験的 FBT の JSON、座標、役割、OSC の 8 点を検証する。
    /// </summary>
    public class FbtPacketTests
    {
        [Test]
        public void Status_ReadsVersionAndState()
        {
            // 状態行は STATUS: の後ろの JSON。版が 1 なら読む
            bool parsed = FbtPacket.TryParseStatus(
                "STATUS: {\"version\":1,\"state\":\"running\",\"model\":\"ready\",\"device\":\"cuda\",\"motion\":\"unavailable_streaming\"}",
                out FbtStatusMessage status);
            Assert.That(parsed, Is.True);
            Assert.That(status.state, Is.EqualTo("running"));
            Assert.That(status.model, Is.EqualTo("ready"));
            Assert.That(status.motion, Is.EqualTo("unavailable_streaming"));
        }

        [Test]
        public void Frame_FlipsAxesAndDropsOlderFrame()
        {
            // カメラ座標の Y と Z を反転し、古い frame_id では最新を上書きしない
            const string json = "{\"version\":1,\"frame_id\":2,\"timestamp_ns\":\"10\",\"inference_time_ms\":1.5,"
                + "\"skeleton_ok\":true,\"joints\":[{\"role\":\"hips\",\"position\":[1,2,3],\"rotation\":[0,0,0,1],"
                + "\"confidence\":1,\"tracking_state\":\"tracked\"}]}";
            Assert.That(FbtPacket.TryParseFrame(json, out FbtFrame frame), Is.True);
            Assert.That(frame.SkeletonOk, Is.True);
            Assert.That(frame.Joints[0].Position.x, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(frame.Joints[0].Position.y, Is.EqualTo(-2f).Within(1e-5f));
            Assert.That(frame.Joints[0].Position.z, Is.EqualTo(-3f).Within(1e-5f));
            Assert.That(frame.Joints[0].Tracked, Is.True);

            var buffer = new FbtPoseBuffer();
            Assert.That(buffer.Push(frame), Is.True);
            Assert.That(FbtPacket.TryParseFrame(json.Replace("\"frame_id\":2", "\"frame_id\":1"), out FbtFrame older), Is.True);
            Assert.That(buffer.Push(older), Is.False);
            Assert.That(buffer.TryGet(out FbtFrame latest), Is.True);
            Assert.That(latest.FrameId, Is.EqualTo(2));
        }

        [Test]
        public void Frame_LandmarkModelsKeepDepthSign()
        {
            // RTMW も MediaPipe と同じく Y だけ反転し、奥行きの符号は残す
            const string json = "{\"version\":1,\"model\":\"rtmw3d\",\"frame_id\":1,\"skeleton_ok\":true,"
                + "\"joints\":[{\"role\":\"hips\",\"position\":[1,2,3],\"rotation\":[0,0,0,1],"
                + "\"confidence\":1,\"tracking_state\":\"tracked\"}]}";
            Assert.That(FbtPacket.TryParseFrame(json, out FbtFrame frame), Is.True);
            Assert.That(FbtPacket.IsLandmarkModel(frame.Model), Is.True);
            Assert.That(frame.Joints[0].Position.x, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(frame.Joints[0].Position.y, Is.EqualTo(-2f).Within(1e-5f));
            Assert.That(frame.Joints[0].Position.z, Is.EqualTo(3f).Within(1e-5f));
        }

        [Test]
        public void Frame_RejectsWrongVersion()
        {
            Assert.That(FbtPacket.TryParseFrame("{\"version\":2,\"frame_id\":1}", out _), Is.False);
        }

        [Test]
        public void InstallProgress_ReadsStepAndPercent()
        {
            // 取得中の 1 行は「項目番号 / 全体  名前  割合」
            bool parsed = FbtPacket.TryParseInstallProgress(
                "1/19  PyTorch を取得しています  35%（0.8 / 2.4 GB）",
                out FbtInstallProgress progress);
            Assert.That(parsed, Is.True);
            Assert.That(progress.Index, Is.EqualTo(1));
            Assert.That(progress.Count, Is.EqualTo(19));
            Assert.That(progress.ItemFraction, Is.EqualTo(0.35f).Within(1e-4f));
            Assert.That(progress.Label, Does.Contain("PyTorch"));
        }

        [Test]
        public void InstallProgress_WithoutPercentHasNoFraction()
        {
            Assert.That(FbtPacket.TryParseInstallProgress("4/19  体の姿勢", out FbtInstallProgress progress), Is.True);
            Assert.That(progress.ItemFraction, Is.LessThan(0f));
            Assert.That(progress.Label, Is.EqualTo("体の姿勢"));
        }

        [Test]
        public void InstallProgress_ReadsLegacyJson()
        {
            // 古い sidecar は JSON のまま出していた
            bool parsed = FbtPacket.TryParseInstallProgress(
                "{\"index\": 0, \"count\": 19, \"name\": \"python\"}",
                out FbtInstallProgress progress);
            Assert.That(parsed, Is.True);
            Assert.That(progress.Index, Is.EqualTo(0));
            Assert.That(progress.Count, Is.EqualTo(19));
            Assert.That(progress.ItemFraction, Is.LessThan(0f));
            Assert.That(progress.Label, Is.EqualTo("python"));
        }

        [Test]
        public void Roles_MapHipsAndIndexFinger()
        {
            Assert.That(FbtDriver.TryBone("hips", out HumanBodyBones hips), Is.True);
            Assert.That(hips, Is.EqualTo(HumanBodyBones.Hips));
            Assert.That(FbtDriver.TryBone("left_index_proximal", out HumanBodyBones finger), Is.True);
            Assert.That(finger, Is.EqualTo(HumanBodyBones.LeftIndexProximal));
            Assert.That(FbtDriver.TryBone("not_a_joint", out _), Is.False);
        }

        [Test]
        public void Osc_UsesEightSlotsAndBigEndianFloats()
        {
            // 頭は含めず、腰から右肘までの 8 点。float は OSC のビッグエンディアン
            Assert.That(FbtOscSender.Slots, Has.Length.EqualTo(8));
            Assert.That(FbtOscSender.Slots[0].Slot, Is.EqualTo(1));
            Assert.That(FbtOscSender.Slots[0].Role, Is.EqualTo("hips"));
            Assert.That(FbtOscSender.Slots[7].Slot, Is.EqualTo(8));
            Assert.That(FbtOscSender.Slots[7].Role, Is.EqualTo("right_lower_arm"));

            byte[] packet = FbtOscSender.Message("/tracking/trackers/1/position", new Vector3(1f, 0f, 0f));
            string text = Encoding.ASCII.GetString(packet);
            Assert.That(text, Does.Contain("/tracking/trackers/1/position"));
            Assert.That(text, Does.Contain(",fff"));
            Assert.That(packet[packet.Length - 12], Is.EqualTo(0x3f));
            Assert.That(packet[packet.Length - 11], Is.EqualTo(0x80));
        }
    }
}
