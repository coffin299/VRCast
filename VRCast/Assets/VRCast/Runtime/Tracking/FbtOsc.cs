using System;
using System.Net.Sockets;
using System.Text;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// VRChat の OSC トラッカーへ、ワールドの位置とオイラー角を送る。
    /// 追加トラッカーは 8 個まで。頭のアドレスは位置合わせ専用で、常時は送らない。
    /// </summary>
    public sealed class FbtOscSender : IDisposable
    {
        // 公式のスロット。1 腰、2 胸、3 左足、4 右足、5 左膝、6 右膝、7 左肘、8 右肘。
        public static readonly (int Slot, string Role)[] Slots =
        {
            (1, "hips"),
            (2, "chest"),
            (3, "left_foot"),
            (4, "right_foot"),
            (5, "left_lower_leg"),
            (6, "right_lower_leg"),
            (7, "left_lower_arm"),
            (8, "right_lower_arm"),
        };

        private UdpClient _client;
        private string _host = string.Empty;
        private int _port;

        /// <summary>
        /// 宛先が変わっていれば作り直す。127.0.0.1 以外も設定できるが、既定はローカル。
        /// </summary>
        public void Ensure(string host, int port)
        {
            if (_client != null && _host == host && _port == port)
            {
                return;
            }

            Dispose();
            _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            _port = port;
            _client = new UdpClient();
        }

        /// <summary>
        /// アバターを使わず、受信した生の骨格から 8 点を送る。
        /// </summary>
        public void SendBody(FbtFrame frame, AppSettings settings)
        {
            if (_client == null || frame?.Joints == null || settings == null)
            {
                return;
            }

            if (!TryGet(frame, "hips", out FbtJoint hips) || !hips.Tracked)
            {
                return;
            }

            float scale = settings.experimentalFbtCalibrated
                ? Mathf.Max(0.25f, settings.experimentalFbtScale)
                : 1f;
            Quaternion yaw = Quaternion.Euler(0f, -settings.experimentalFbtYaw, 0f);
            Vector3 hipAnchor = Vector3.up * (settings.experimentalFbtUserHeight * 0.55f);
            foreach ((int slot, string role) in Slots)
            {
                if (!TryGet(frame, role, out FbtJoint joint) || !joint.Tracked)
                {
                    continue;
                }

                Vector3 position = hipAnchor + yaw * (joint.Position - hips.Position) * scale;
                Quaternion rotation = yaw * joint.Rotation;
                Send($"/tracking/trackers/{slot}/position", position);
                Send($"/tracking/trackers/{slot}/rotation", rotation.eulerAngles);
            }
        }

        /// <summary>
        /// 頭の回転を 1 回だけ送り、VRChat のヨー合わせに使う。9 個目のトラッカーにはしない。
        /// </summary>
        public void SendHeadAlignment(FbtFrame frame)
        {
            if (_client == null || !TryGet(frame, "head", out FbtJoint head) || !head.Tracked)
            {
                return;
            }

            Send("/tracking/trackers/head/rotation", head.Rotation.eulerAngles);
        }

        /// <summary>
        /// アドレスと float 3 つの OSC 1.0 メッセージ。
        /// </summary>
        public static byte[] Message(string address, Vector3 value)
        {
            byte[] addressBytes = Pad(Encoding.ASCII.GetBytes(address + "\0"));
            byte[] tag = Pad(Encoding.ASCII.GetBytes(",fff\0"));
            var packet = new byte[addressBytes.Length + tag.Length + 12];
            Buffer.BlockCopy(addressBytes, 0, packet, 0, addressBytes.Length);
            Buffer.BlockCopy(tag, 0, packet, addressBytes.Length, tag.Length);
            WriteFloat(packet, addressBytes.Length + tag.Length, value.x);
            WriteFloat(packet, addressBytes.Length + tag.Length + 4, value.y);
            WriteFloat(packet, addressBytes.Length + tag.Length + 8, value.z);
            return packet;
        }

        public void Dispose()
        {
            if (_client != null)
            {
                _client.Dispose();
                _client = null;
            }
        }

        private void Send(string address, Vector3 value)
        {
            byte[] packet = Message(address, value);
            _client.Send(packet, packet.Length, _host, _port);
        }

        private static bool TryGet(FbtFrame frame, string role, out FbtJoint joint)
        {
            if (frame?.Joints != null)
            {
                foreach (FbtJoint candidate in frame.Joints)
                {
                    if (candidate.Role == role)
                    {
                        joint = candidate;
                        return true;
                    }
                }
            }

            joint = default;
            return false;
        }

        private static byte[] Pad(byte[] source)
        {
            int size = (source.Length + 3) & ~3;
            if (size == source.Length)
            {
                return source;
            }

            var padded = new byte[size];
            Buffer.BlockCopy(source, 0, padded, 0, source.Length);
            return padded;
        }

        private static void WriteFloat(byte[] packet, int offset, float value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            if (BitConverter.IsLittleEndian)
            {
                Array.Reverse(bytes);
            }

            Buffer.BlockCopy(bytes, 0, packet, offset, 4);
        }
    }
}
