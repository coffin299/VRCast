using System;
using System.Net.Sockets;
using System.Text;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>
    /// VRChat の OSC トラッカーへ、ワールドの位置とオイラー角を送る。
    /// 追加トラッカーは 8 個まで。頭のアドレスは位置合わせ専用で、常時は送らない。
    /// </summary>
    public sealed class FbtOscSender : IDisposable
    {
        // 公式のスロット。1 腰、2 胸、3 左足、4 右足、5 左膝、6 右膝、7 左肘、8 右肘。
        public static readonly (int Slot, HumanBodyBones Bone)[] Slots =
        {
            (1, HumanBodyBones.Hips),
            (2, HumanBodyBones.Chest),
            (3, HumanBodyBones.LeftFoot),
            (4, HumanBodyBones.RightFoot),
            (5, HumanBodyBones.LeftLowerLeg),
            (6, HumanBodyBones.RightLowerLeg),
            (7, HumanBodyBones.LeftLowerArm),
            (8, HumanBodyBones.RightLowerArm),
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
        /// 8 点の今のワールド姿勢を送る。ボーンが無いスロットは飛ばす。
        /// </summary>
        public void SendBody(Transform[] bones)
        {
            if (_client == null || bones == null)
            {
                return;
            }

            foreach ((int slot, HumanBodyBones bone) in Slots)
            {
                Transform transform = bones[(int)bone];
                if (transform == null)
                {
                    continue;
                }

                // ローカル回転ではなく、アバターへ書いたあとのワールド値を送る
                Send($"/tracking/trackers/{slot}/position", transform.position);
                Send($"/tracking/trackers/{slot}/rotation", transform.rotation.eulerAngles);
            }
        }

        /// <summary>
        /// 頭の回転を 1 回だけ送り、VRChat のヨー合わせに使う。9 個目のトラッカーにはしない。
        /// </summary>
        public void SendHeadAlignment(Transform head)
        {
            if (_client == null || head == null)
            {
                return;
            }

            Send("/tracking/trackers/head/rotation", head.rotation.eulerAngles);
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
