using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;
using VRCast.Core;
using VRCast.Platform;

namespace VRCast.Tracking
{
    /// <summary>
    /// 実験的 FBT の Python Sidecar を起動・停止し、プレビューと姿勢を受け取る。
    /// プロセスが落ちても本体は落とさない。待受は 127.0.0.1 だけ。
    /// </summary>
    public sealed class FbtSidecarProcess : MonoBehaviour
    {
        private const string LogCategory = "Fbt";
        private const int PreviewPort = 39740;
        private const int PosePort = 39741;
        private const float RestartInterval = 5f;
        private static readonly Regex CameraLine = new Regex(@"^\s*(\d+)\s*:\s*(.+?)\s*$");

        private readonly object _lock = new object();
        private readonly FbtPoseBuffer _poses = new FbtPoseBuffer();
        private AppSettings _settings;
        private NativeProcess _process;
        private string _mode = string.Empty;
        private float _nextStart;
        private int _parentPid;
        private Thread _previewThread;
        private Thread _poseThread;
        private volatile bool _network;
        private byte[] _jpeg;
        private int _jpegSerial;
        private int _appliedJpeg;
        private Texture2D _preview;
        private List<string> _pendingLines = new List<string>();
        private string _pendingPose;
        private List<string> _pendingCameras;
        private TcpClient _previewClient;
        private UdpClient _poseClient;
        private bool _alignHead;

        public string Status { get; private set; } = "Not started";
        public FbtStatusMessage LatestStatus { get; private set; }
        public IReadOnlyList<string> Cameras { get; private set; } = new List<string>();
        public bool IsInstalling { get; private set; }
        public string InstallProgress { get; private set; } = string.Empty;
        public Texture2D Preview => _preview;

        public void Initialize(AppSettings settings)
        {
            _settings = settings;
            using (Process current = Process.GetCurrentProcess())
            {
                _parentPid = current.Id;
            }

            // 取得済みかはメモリに残らない。ファイルが揃っていれば、再起動後も「未開始」にしない
            if (ModelsReady())
            {
                Status = "Installed";
            }
        }

        /// <summary>
        /// マニフェストと、体の推定に必要なファイルがあるか。中身の照合は取得側が行う。
        /// </summary>
        private static bool ModelsReady()
        {
            string root = ModelDirectory();
            if (!File.Exists(Path.Combine(root, "manifest.json")))
            {
                return false;
            }

            string[] required =
            {
                "weights/body_s240000.ckpt",
                "weights/body_config.json",
                "weights/yolox_humanart.onnx",
                "soma/SOMA_neutral.npz",
            };
            foreach (string relative in required)
            {
                string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 最新の姿勢。古い番号はバッファが捨てたあとなので、ここには最新だけがある。
        /// </summary>
        public bool TryGetFrame(out FbtFrame frame)
        {
            lock (_lock)
            {
                return _poses.TryGet(out frame);
            }
        }

        /// <summary>
        /// キャリブレーション時に、頭の回転を 1 回だけ OSC で送る。
        /// </summary>
        public void RequestHeadAlignment()
        {
            _alignHead = true;
        }

        /// <summary>
        /// 送り残しがあれば true を返し、フラグを消す。
        /// </summary>
        public bool ConsumeHeadAlignment()
        {
            if (!_alignHead)
            {
                return false;
            }

            _alignHead = false;
            return true;
        }

        /// <summary>
        /// 利用者がライセンスに同意したあと、公式からの取得を始める。
        /// </summary>
        public void BeginInstall()
        {
            if (IsInstalling)
            {
                return;
            }

            StopProcess();
            IsInstalling = true;
            InstallProgress = "Starting";
            StartPython(InstallArguments(), "install");
        }

        private void Update()
        {
            if (_settings == null)
            {
                return;
            }

            // JSON の解釈とログはメインスレッドで行う
            DrainLines();
            DrainPoses();
            ApplyPendingCameras();
            ApplyPreview();
            if (_process != null && _process.HasExited)
            {
                int code = _process.ExitCode;
                bool install = _mode == "install";
                StopProcess();
                IsInstalling = false;
                _nextStart = Time.unscaledTime + RestartInterval;
                // 取得が終わったあとに Exited (0) と出すと、失敗に見える
                if (install && code == 0)
                {
                    Status = "Installed";
                    VRCastLog.Info(LogCategory, Status);
                }
                else
                {
                    Status = $"Exited ({code})";
                    VRCastLog.Warning(LogCategory, Status);
                }
            }

            if (IsInstalling)
            {
                return;
            }

            if (!_settings.experimentalFbtEnabled)
            {
                if (_process != null)
                {
                    StopProcess();
                    Status = "Stopped";
                }

                return;
            }

            string key = LaunchKey();
            if (_process != null && _mode != key)
            {
                StopProcess();
            }

            // 同梱トラッカーがカメラを離した直後は、デバイスがまだ空かない
            if (_process == null && Time.unscaledTime >= _nextStart
                && Time.unscaledTime >= TrackerProcess.CameraReleasedAt + TrackerProcess.CameraReleaseDelay)
            {
                StartPython(CameraArguments(), key);
            }
        }

        private void OnDestroy()
        {
            StopProcess();
            if (_preview != null)
            {
                Destroy(_preview);
            }
        }

        private void StartPython(string arguments, string mode)
        {
            string python = PythonExecutable();
            string script = ScriptPath();
            if (python == null || !File.Exists(script))
            {
                Status = python == null ? "python_missing" : "script_missing";
                VRCastLog.Warning(LogCategory, Status);
                _nextStart = Time.unscaledTime + RestartInterval;
                IsInstalling = false;
                return;
            }

            bool launcher = Path.GetFileName(python).Equals("py.exe", StringComparison.OrdinalIgnoreCase);
            string args = (launcher ? "-3 " : string.Empty) + "\"" + script + "\" " + arguments;
            try
            {
                _process = NativeProcess.Start(python, args, Path.GetDirectoryName(script), Encoding.UTF8, OnLine);
                _mode = mode;
                Status = mode == "install" ? "Installing" : "Starting";
                if (mode != "install")
                {
                    InstallProgress = string.Empty;
                }
                VRCastLog.Info(LogCategory, $"Started {python} {args}");
                if (mode != "install")
                {
                    StartNetwork();
                }
            }
            catch (Exception error)
            {
                Status = "python_missing";
                IsInstalling = false;
                _nextStart = Time.unscaledTime + RestartInterval;
                VRCastLog.Warning(LogCategory, error.Message);
            }
        }

        private void StartNetwork()
        {
            StopNetwork();
            _network = true;
            _previewThread = new Thread(ReadPreview) { IsBackground = true, Name = "FbtPreview" };
            _poseThread = new Thread(ReadPose) { IsBackground = true, Name = "FbtPose" };
            _previewThread.Start();
            _poseThread.Start();
        }

        /// <summary>
        /// 全身トラッキングが開いているカメラをすぐ閉じる。トラッキングタブの方式へ戻すときに呼ぶ。
        /// モデル取得中は止めない。
        /// </summary>
        public void ReleaseCamera()
        {
            if (IsInstalling)
            {
                return;
            }

            StopNetwork();
            if (_process == null)
            {
                return;
            }

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch (Exception error)
            {
                VRCastLog.Warning(LogCategory, error.Message);
            }

            _process.Dispose();
            _process = null;
            _mode = string.Empty;
            TrackerProcess.MarkCameraReleased();
        }

        private void StopProcess()
        {
            StopNetwork();
            if (_process == null)
            {
                return;
            }

            try
            {
                _process.Kill();
                _process.WaitForExit(1000);
            }
            catch (Exception error)
            {
                VRCastLog.Warning(LogCategory, error.Message);
            }

            _process.Dispose();
            _process = null;
            _mode = string.Empty;
        }

        private void StopNetwork()
        {
            _network = false;
            try
            {
                _previewClient?.Close();
            }
            catch (Exception)
            {
                // 読み取りスレッドが先に閉じていても、停止は続ける
            }

            try
            {
                _poseClient?.Close();
            }
            catch (Exception)
            {
                // 姿勢の待受が先に閉じていても、停止は続ける
            }

            _previewClient = null;
            _poseClient = null;
            _previewThread = null;
            _poseThread = null;
        }

        private void OnLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            lock (_lock)
            {
                _pendingLines.Add(line);
            }
        }

        private void DrainLines()
        {
            List<string> lines;
            lock (_lock)
            {
                if (_pendingLines.Count == 0)
                {
                    return;
                }

                lines = _pendingLines;
                _pendingLines = new List<string>();
            }

            foreach (string line in lines)
            {
                HandleLine(line);
            }
        }

        private void DrainPoses()
        {
            string json;
            lock (_lock)
            {
                json = _pendingPose;
                _pendingPose = null;
            }

            // 受け取ったうち最新の 1 件だけ解釈する。古い番号はバッファが捨てる
            if (json != null && FbtPacket.TryParseFrame(json, out FbtFrame frame))
            {
                _poses.Push(frame);
            }
        }

        private void HandleLine(string line)
        {
            if (line.StartsWith("STATUS:", StringComparison.Ordinal))
            {
                if (FbtPacket.TryParseStatus(line, out FbtStatusMessage status))
                {
                    LatestStatus = status;
                    Status = string.IsNullOrEmpty(status.error) ? status.state : status.error;
                }

                return;
            }

            if (line.StartsWith("PROGRESS:", StringComparison.Ordinal))
            {
                InstallProgress = line.Substring("PROGRESS:".Length).Trim();
                return;
            }

            if (CameraLine.IsMatch(line))
            {
                lock (_lock)
                {
                    _pendingCameras ??= new List<string>();
                    _pendingCameras.Add(line.Trim());
                }

                return;
            }

            if (line.StartsWith("ERROR:", StringComparison.Ordinal) || line.StartsWith("WARN:", StringComparison.Ordinal))
            {
                VRCastLog.Warning(LogCategory, line);
                return;
            }

            VRCastLog.Detail(LogCategory, line);
        }

        private void ApplyPendingCameras()
        {
            List<string> pending;
            lock (_lock)
            {
                pending = _pendingCameras;
                _pendingCameras = null;
            }

            if (pending != null && pending.Count > 0)
            {
                Cameras = pending;
            }
        }

        private void ApplyPreview()
        {
            byte[] jpeg;
            int serial;
            lock (_lock)
            {
                if (_jpeg == null || _jpegSerial == _appliedJpeg)
                {
                    return;
                }

                jpeg = _jpeg;
                serial = _jpegSerial;
            }

            if (_preview == null)
            {
                _preview = new Texture2D(2, 2, TextureFormat.RGB24, false);
            }

            if (_preview.LoadImage(jpeg))
            {
                _appliedJpeg = serial;
            }
        }

        private void ReadPreview()
        {
            while (_network)
            {
                TcpClient client = null;
                try
                {
                    client = new TcpClient();
                    _previewClient = client;
                    client.Connect(IPAddress.Loopback, PreviewPort);
                    NetworkStream stream = client.GetStream();
                    var header = new byte[4];
                    while (_network)
                    {
                        if (!ReadExact(stream, header, 4))
                        {
                            break;
                        }

                        int length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
                        if (length <= 0 || length > 2_000_000)
                        {
                            break;
                        }

                        var body = new byte[length];
                        if (!ReadExact(stream, body, length))
                        {
                            break;
                        }

                        lock (_lock)
                        {
                            _jpeg = body;
                            _jpegSerial++;
                        }
                    }
                }
                catch (Exception)
                {
                    // まだ Sidecar が待受を始める前は、少し待ってつなぎ直す
                }
                finally
                {
                    try
                    {
                        client?.Close();
                    }
                    catch (Exception)
                    {
                        // 停止側が先に閉じていても、読み取りスレッドは終わる
                    }
                }

                if (_network)
                {
                    Thread.Sleep(300);
                }
            }
        }

        private void ReadPose()
        {
            UdpClient client = null;
            try
            {
                client = new UdpClient(new IPEndPoint(IPAddress.Loopback, PosePort));
                _poseClient = client;
                while (_network)
                {
                    if (client.Available == 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    IPEndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
                    byte[] packet = client.Receive(ref remote);
                    if (remote.Address == null || !IPAddress.IsLoopback(remote.Address))
                    {
                        continue;
                    }

                    string json = Encoding.UTF8.GetString(packet);
                    lock (_lock)
                    {
                        _pendingPose = json;
                    }
                }
            }
            catch (Exception error)
            {
                if (_network)
                {
                    lock (_lock)
                    {
                        _pendingLines.Add("WARN: " + error.Message);
                    }
                }
            }
            finally
            {
                try
                {
                    client?.Close();
                }
                catch (Exception)
                {
                    // 停止側が先に閉じていても、姿勢の待受は終わる
                }
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int length)
        {
            int offset = 0;
            while (offset < length)
            {
                int read = stream.Read(buffer, offset, length - offset);
                if (read <= 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }

        private string LaunchKey()
        {
            return _settings.experimentalFbtCameraIndex + ":" + _settings.experimentalFbtWidth + "x"
                + _settings.experimentalFbtHeight + "@" + _settings.experimentalFbtFps;
        }

        private string CameraArguments()
        {
            int index = Mathf.Max(0, _settings.experimentalFbtCameraIndex);
            return "-c " + index
                + " -w " + _settings.experimentalFbtWidth
                + " --height " + _settings.experimentalFbtHeight
                + " --fps " + _settings.experimentalFbtFps
                + " --preview-port " + PreviewPort
                + " --pose-port " + PosePort
                + " --parent-pid " + _parentPid
                + " --model-dir \"" + ModelDirectory() + "\"";
        }

        private string InstallArguments()
        {
            return "--install --model-dir \"" + ModelDirectory() + "\"";
        }

        private string PythonExecutable()
        {
            if (!string.IsNullOrWhiteSpace(_settings.experimentalFbtPython) && File.Exists(_settings.experimentalFbtPython))
            {
                return _settings.experimentalFbtPython;
            }

            // アプリでは VRCast_Data/python を先に見る。無いときは以前の %LOCALAPPDATA% を使う
            foreach (string root in PythonRoots())
            {
                foreach (int minor in new[] { 12, 13, 11, 14, 10 })
                {
                    string preferred = Path.Combine(root, "gem-x-" + minor, "Scripts", "python.exe");
                    if (IsSupportedVenv(preferred))
                    {
                        return preferred;
                    }
                }

                string legacy = Path.Combine(root, "gem-x", "Scripts", "python.exe");
                if (IsSupportedVenv(legacy))
                {
                    return legacy;
                }
            }

            foreach (string installed in InstalledPythonExecutables())
            {
                if (File.Exists(installed))
                {
                    return installed;
                }
            }

            return PyLauncher();
        }

        /// <summary>
        /// 仮想環境を探す親フォルダ。ビルドしたアプリは VRCast_Data/python が先。
        /// </summary>
        private static IEnumerable<string> PythonRoots()
        {
            if (!Application.isEditor)
            {
                yield return Path.Combine(Application.dataPath, "python");
            }

            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRCast", "python");
        }

        /// <summary>
        /// 公式の Python が入っていれば true。3.15 だけのときは py.exe が見つかるので true になり、
        /// 取得側が python_unsupported を返す。
        /// </summary>
        public bool PythonInstalled => PythonExecutable() != null;

        /// <summary>
        /// 公式インストーラーが置く python.exe。3.12、3.13、3.11、3.14、3.10 の順。
        /// </summary>
        private static IEnumerable<string> InstalledPythonExecutables()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (int minor in new[] { 12, 13, 11, 14, 10 })
            {
                string folder = "Python3" + minor;
                yield return Path.Combine(local, "Programs", "Python", folder, "python.exe");
                yield return Path.Combine(programs, folder, "python.exe");
                yield return Path.Combine("C:\\", folder, "python.exe");
            }
        }

        /// <summary>
        /// py ランチャー。全ユーザー向けは Windows フォルダ、自分だけ向けは LocalAppData。
        /// </summary>
        private static string PyLauncher()
        {
            string windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "py.exe");
            if (File.Exists(windows))
            {
                return windows;
            }

            string perUser = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Python", "Launcher", "py.exe");
            return File.Exists(perUser) ? perUser : null;
        }

        public static string ModelDirectory()
        {
            // ビルドしたアプリでは exe の隣。VRCast_Data/models/GEM-X
            if (!Application.isEditor)
            {
                return Path.Combine(Application.dataPath, "models", "GEM-X");
            }

            return Path.Combine(ModelDirectoryParent(), "models", "GEM-X");
        }

        /// <summary>
        /// pyvenv.cfg が 3.10〜3.14 なら true。3.15 には onnxruntime の wheel が無い。
        /// </summary>
        private static bool IsSupportedVenv(string pythonExe)
        {
            if (string.IsNullOrEmpty(pythonExe) || !File.Exists(pythonExe))
            {
                return false;
            }

            string scripts = Path.GetDirectoryName(pythonExe);
            string cfg = Path.Combine(Path.GetDirectoryName(scripts) ?? string.Empty, "pyvenv.cfg");
            if (!File.Exists(cfg))
            {
                return false;
            }

            foreach (string line in File.ReadAllLines(cfg))
            {
                if (!line.StartsWith("version", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq < 0)
                {
                    return false;
                }

                string[] parts = line.Substring(eq + 1).Trim().Split('.');
                if (parts.Length < 2 || parts[0] != "3" || !int.TryParse(parts[1], out int minor))
                {
                    return false;
                }

                return minor == 10 || minor == 11 || minor == 12 || minor == 13 || minor == 14;
            }

            return false;
        }

        private static string ModelDirectoryParent()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRCast");
        }

        public static string ScriptPath()
        {
            if (Application.isEditor)
            {
                return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "Tools", "GemXSidecar", "vrcast_fbt.py"));
            }

            return Path.Combine(Application.streamingAssetsPath, "GemXSidecar", "vrcast_fbt.py");
        }
    }
}
