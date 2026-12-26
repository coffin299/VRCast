using System;
using System.Net;
using System.Net.Sockets;
using UnityEngine;
using VRCast.Core;
using VRCast.Remote;

namespace VRCast.Tracking
{
    /// <summary>
    /// 全身トラッキング(ベータ)の姿勢を VRChat の OSC トラッカーへ送る。
    /// 送信中はアバターを動かさず、表示は骨格だけにする。
    /// </summary>
    public class VrchatOscSender : MonoBehaviour
    {
        // 見失った点を残す秒数
        private const float HoldSeconds = 0.4f;

        private IFaceTrackingProvider _face;
        private IBodyTrackingProvider _body;
        private AppSettings _settings;
        private UdpClient _client;
        private IPEndPoint _target;
        private string _openedAddress;
        private int _openedPort;

        // 正面の頭の向きと、取得済みか
        private Quaternion _headNeutral = Quaternion.identity;
        private bool _headCalibrated;

        // 送信開始を一度だけログへ出す
        private bool _loggedSend;

        // 直前に送った点と、残している秒数
        private readonly VrchatOscTracker[] _latest = new VrchatOscTracker[VrchatOscPose.Count];
        private readonly VrchatOscTracker[] _held = new VrchatOscTracker[VrchatOscPose.Count];
        private readonly float[] _heldAge = new float[VrchatOscPose.Count];

        /// <summary>
        /// 直近の状態（タブの表示用）。
        /// </summary>
        public string Status { get; private set; } = string.Empty;

        /// <summary>
        /// 全身トラッキング中に OSC 送信が ON なら true。このあいだは骨格だけを出す。
        /// </summary>
        public static bool SkeletonOnly(AppSettings settings)
        {
            return settings != null && settings.trackingVrchatOsc && settings.trackingEnabled
                && LegTrackingDriver.BlocksOtherMotion(settings);
        }

        public void Initialize(IFaceTrackingProvider face, IBodyTrackingProvider body, AppSettings settings)
        {
            _face = face;
            _body = body;
            _settings = settings;
        }

        private void LateUpdate()
        {
            // 未初期化なら何もしない
            if (_settings == null)
            {
                return;
            }

            bool active = SkeletonOnly(_settings);
            if (!active)
            {
                // 送信を止めたら正面と保持を捨てる
                Close();
                _headCalibrated = false;
                _loggedSend = false;
                Status = string.Empty;
                return;
            }

            if (!EnsureSocket())
            {
                Status = "bad-address";
                return;
            }

            SendFrame();
        }

        private void OnDestroy()
        {
            // 終了時にソケットを閉じる
            Close();
        }

        private void SendFrame()
        {
            // 体が無ければ送らない
            BodyTrackingFrame body = default;
            bool hasBody = _body != null && _body.TryGetBody(out body) && body.HasPose;
            // out の途中打ち切りでも、後で頭の向きを読むので先に空フレームを置く
            FaceTrackingFrame face = default;
            bool hasFace = _face != null && _face.TryGetFrame(out face);
            if (!hasBody)
            {
                Status = "no-body";
                HoldAndSend();
                return;
            }

            // 送信を始めた最初の顔を正面にする
            if (hasFace && !_headCalibrated)
            {
                _headNeutral = face.HeadRotation;
                _headCalibrated = true;
            }

            Quaternion headRotation = hasFace ? face.HeadRotation : _headNeutral;
            if (!VrchatOscPose.TryBuild(
                    body, hasFace, headRotation, _headNeutral, _settings.TrackingTiltCorrection,
                    _settings.trackingLensFov, _latest))
            {
                Status = "no-body";
                HoldAndSend();
                return;
            }

            // 見えた点は更新し、消えた点は短く残す
            float dt = Mathf.Max(0f, Time.unscaledDeltaTime);
            for (int i = 0; i < VrchatOscPose.Count; i++)
            {
                if (_latest[i].Valid)
                {
                    _held[i] = _latest[i];
                    _heldAge[i] = 0f;
                }
                else if (_held[i].Valid)
                {
                    _heldAge[i] += dt;
                    if (_heldAge[i] > HoldSeconds)
                    {
                        _held[i] = default;
                    }
                }
            }

            SendHeld();
            Status = "sending";
            if (!_loggedSend)
            {
                // 送り始めた宛先を一度だけ残す
                _loggedSend = true;
                VRCastLog.Info("Tracking", $"VRChat OSC sending to {_openedAddress}:{_openedPort}");
            }
        }

        private void HoldAndSend()
        {
            // 体が消えても、保持中の点は送り続ける
            float dt = Mathf.Max(0f, Time.unscaledDeltaTime);
            bool any = false;
            for (int i = 0; i < VrchatOscPose.Count; i++)
            {
                if (!_held[i].Valid)
                {
                    continue;
                }

                _heldAge[i] += dt;
                if (_heldAge[i] > HoldSeconds)
                {
                    _held[i] = default;
                    continue;
                }

                any = true;
            }

            if (any)
            {
                SendHeld();
            }
        }

        private void SendHeld()
        {
            // 頭と 1〜8 のトラッカーを、位置と回転の組で送る
            for (int i = 0; i < VrchatOscPose.Count; i++)
            {
                if (!_held[i].Valid)
                {
                    continue;
                }

                string id = i == VrchatOscPose.Head ? "head" : i.ToString();
                Send("/tracking/trackers/" + id + "/position", _held[i].Position);
                Send("/tracking/trackers/" + id + "/rotation", _held[i].Euler);
            }
        }

        private void Send(string address, Vector3 value)
        {
            // 組み立てたパケットを VRChat へ送る
            byte[] packet = OscPacket.WriteFloat3(address, value.x, value.y, value.z);
            try
            {
                _client.Send(packet, packet.Length, _target);
            }
            catch (SocketException)
            {
                // 一時的な送信失敗は次のフレームでやり直す
                Status = "send-failed";
            }
        }

        private bool EnsureSocket()
        {
            // 宛先が同じなら使い回す
            string address = (_settings.trackingVrchatOscAddress ?? string.Empty).Trim();
            int port = _settings.trackingVrchatOscPort;
            if (_client != null && _openedAddress == address && _openedPort == port)
            {
                return true;
            }

            Close();
            if (!IPAddress.TryParse(address, out IPAddress ip))
            {
                return false;
            }

            try
            {
                _client = new UdpClient();
                _target = new IPEndPoint(ip, port);
                _openedAddress = address;
                _openedPort = port;
                return true;
            }
            catch (SocketException)
            {
                Close();
                return false;
            }
        }

        private void Close()
        {
            // 開いていれば閉じる
            if (_client == null)
            {
                return;
            }

            _client.Close();
            _client = null;
            _target = null;
            _openedAddress = null;
            _openedPort = 0;
        }
    }
}
