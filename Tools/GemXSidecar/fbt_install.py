"""実験的 FBT のモデルを公式の URL から利用者の PC へ取得する。

VRCast の配布物には重みを入れない。この処理は利用者が取得を選んだときだけ動く。
"""

import codecs
import ctypes
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path


def configure_stdio():
    """Windows のパイプは cp932 になる。VRCast は UTF-8 で読むので、進捗の日本語を合わせる。"""
    # 子の pip ややり直した Python も、起動時から UTF-8 で書く
    os.environ["PYTHONIOENCODING"] = "utf-8"
    os.environ["PYTHONUTF8"] = "1"
    for stream in (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if reconfigure is None:
            continue
        try:
            # このプロセスのパイプも UTF-8 に変える（途中の文字は置き換える）
            reconfigure(encoding="utf-8", errors="replace")
        except (OSError, ValueError):
            continue


configure_stdio()

# 保存先に書き出すモデル・実行時ライブラリの NOTICE。
NOTICE = """\
VRCast Full-Body Tracking uses the following models and Python packages.
Model and package files are fetched onto the user's PC when the user
selects Download Models; they are not bundled with VRCast.

Models:
- RTMW3D-X (OpenMMLab MMPose, ONNX conversion): Apache License 2.0 for the
  model code and weights as published by OpenMMLab. Training datasets,
  including COCO-WholeBody, have their own terms. COCO-WholeBody
  annotations are marked research / non-commercial by their authors.
- MediaPipe Pose Landmarker Heavy (BlazePose GHUM 3D): Apache License 2.0.
- MediaPipe Hand Landmarker: Apache License 2.0.

Python packages installed for camera capture and inference:
- onnxruntime / onnxruntime-directml: MIT License.
- mediapipe (MediaPipe Tasks): Apache License 2.0.
- opencv-python (OpenCV Python bindings): Apache License 2.0.
- pygrabber (Windows DirectShow camera enumeration): MIT License.
- numpy: BSD-3-Clause.

Transitive Python package dependencies are installed by pip. Refer to their
package metadata and included license files for their respective notices.

Sources:
https://github.com/open-mmlab/mmpose
https://huggingface.co/Soykaf/RTMW3D-x
https://huggingface.co/Hfelabs/ergocapture-models
https://github.com/microsoft/onnxruntime
https://github.com/google-ai-edge/mediapipe
https://github.com/opencv/opencv-python
https://pypi.org/project/pygrabber/
https://github.com/jin-s13/COCO-WholeBody
"""

# (保存相対パス, URL, ライセンス名, zip 内の onnx を取り出すか, 期待 SHA-256。空なら初回の値を記録する)
FILES = [
    ("models/rtmw3d-x.onnx",
     "https://huggingface.co/Soykaf/RTMW3D-x/resolve/main/onnx/rtmw3d-x_8xb64_cocktail14-384x288-b0a0eab7_20240626.onnx",
     "Apache-2.0", False,
     "4a289c0e99d47eb595e99679d9d4a2d1def1b4241f9adcbafba44b9ff585ebcd"),
    ("models/rtmw3d-x-fp16w.onnx",
     "https://huggingface.co/Hfelabs/ergocapture-models/resolve/main/rtmw3d-x-fp16w.onnx",
     "Apache-2.0", False,
     "dc276b94339c17d459902baad32652606ade51df1f8b3effb96b130b4a9e5f7a"),
    ("models/pose_landmarker_heavy.task",
     "https://storage.googleapis.com/mediapipe-models/pose_landmarker/pose_landmarker_heavy/float16/latest/pose_landmarker_heavy.task",
     "Apache-2.0", False, ""),
    ("models/hand_landmarker.task",
     "https://storage.googleapis.com/mediapipe-models/hand_landmarker/hand_landmarker/float16/latest/hand_landmarker.task",
     "Apache-2.0", False, ""),
]

OBSOLETE_FILES = (
    "weights/body_s240000.ckpt",
    "weights/body_config.json",
    "weights/yolox_humanart.onnx",
    "weights/yolox_humanart.zip",
    "soma/SOMA_neutral.npz",
    "soma/SOMA_template_rig.usda",
    "soma/SOMA_procedural_transforms.json",
    "soma/correctives_model.pt",
    "weights/motion_native77_e774_s292175.ckpt",
    "weights/motion_stats_raw.npz",
    "weights/motion_native77.yaml",
    "weights/body_video_native77.yaml",
    "weights/vitpose.pth",
    "soma/SOMAHand.npz",
    "soma/MHR/mhr_model_lod1.pt",
    "soma/MHR/base_body_lod1.obj",
    "soma/MHR/SOMA_wrap_lod1.obj",
    "weights/egohand_s060000.ckpt",
    "weights/hand_detector.onnx",
)


# MediaPipe Tasks の Windows 用 Python wheel がある版。
SUPPORTED_MINORS = (12, 13, 11, 14, 10)


def version_supported(info=None):
    """この Python で取得に必要な wheel が揃うか。"""
    info = sys.version_info if info is None else info
    return info[0] == 3 and info[1] in SUPPORTED_MINORS


def player_data_dir():
    """ビルドしたアプリなら VRCast_Data。エディターのスクリプトなら None。"""
    here = Path(__file__).resolve()
    if here.parent.name != "GemXSidecar" or here.parent.parent.name != "StreamingAssets":
        return None
    data = here.parent.parent.parent
    if not data.name.endswith("_Data"):
        return None
    return data


def player_model_dir():
    """ビルドしたアプリなら VRCast_Data/models/MediaPipe。エディターなら None。"""
    data = player_data_dir()
    if data is None:
        return None
    return data / "models" / "MediaPipe"


def model_dir(explicit):
    """保存先。アプリの本体では exe の隣の VRCast_Data。それ以外は指定か %LOCALAPPDATA%。"""
    player = player_model_dir()
    if player is not None:
        return player
    if explicit:
        return Path(explicit)
    root = os.environ.get("LOCALAPPDATA") or str(Path.home())
    return Path(root) / "VRCast" / "models" / "MediaPipe"


def python_root():
    """仮想環境の親。アプリでは VRCast_Data/python。エディターでは %LOCALAPPDATA%。"""
    data = player_data_dir()
    if data is not None:
        return data / "python"
    root = os.environ.get("LOCALAPPDATA") or str(Path.home())
    return Path(root) / "VRCast" / "python"


def _inside(path, root):
    """path が root の中なら True。"""
    try:
        Path(path).resolve().relative_to(Path(root).resolve())
        return True
    except (ValueError, OSError):
        return False


def venv_python_for(minor):
    """その版の仮想環境の python.exe。"""
    return python_root() / f"gem-x-{minor}" / "Scripts" / "python.exe"


def venv_minor(python_exe):
    """pyvenv.cfg の version から 3.x の x を読む。仮想環境でなければ None。"""
    cfg = Path(python_exe).resolve().parent.parent / "pyvenv.cfg"
    if not cfg.exists():
        return None
    for line in cfg.read_text(encoding="utf-8", errors="replace").splitlines():
        if not line.lower().startswith("version"):
            continue
        parts = line.split("=", 1)[-1].strip().split(".")
        if len(parts) >= 2 and parts[0] == "3" and parts[1].isdigit():
            return int(parts[1])
    return None


def installed_pythons():
    """py -0p に出る 3.x の python.exe。"""
    py = shutil.which("py")
    if py is None:
        windows = os.environ.get("SystemRoot") or r"C:\Windows"
        candidate = Path(windows) / "py.exe"
        py = str(candidate) if candidate.exists() else None
    if py is None:
        return {}
    try:
        output = subprocess.check_output([py, "-0p"], text=True, encoding="utf-8", errors="replace")
    except (OSError, subprocess.CalledProcessError):
        return {}
    found = {}
    for line in output.splitlines():
        match = re.search(r"-V:3\.(\d+)\s+\*?\s*(.+\.exe)\s*$", line.strip(), re.IGNORECASE)
        if match:
            found[int(match.group(1))] = match.group(2).strip().strip('"')
    return found


def base_python():
    """仮想環境の元にする Python。優先は 3.12。"""
    found = installed_pythons()
    for minor in SUPPORTED_MINORS:
        path = found.get(minor)
        if path and Path(path).exists():
            return minor, Path(path)
    return None, None


def venv_python():
    """パッケージを入れる python.exe。アプリでは VRCast_Data の仮想環境を優先する。"""
    current = Path(sys.executable)
    if version_supported() and venv_minor(current) in SUPPORTED_MINORS and _inside(current, python_root()):
        return current
    for minor in SUPPORTED_MINORS:
        candidate = venv_python_for(minor)
        if candidate.exists() and venv_minor(candidate) == minor:
            return candidate
    minor, _base = base_python()
    return venv_python_for(12 if minor is None else minor)


def run_attached(command, env):
    """子を起動して待つ。このプロセスが落ちたら、できる範囲で子も終わる。"""
    process = subprocess.Popen(command, env=env)
    job = _job_killing_children()
    handle = getattr(process, "_handle", None)
    kernel = ctypes.windll.kernel32
    kernel.AssignProcessToJobObject.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    kernel.AssignProcessToJobObject.restype = ctypes.c_int
    if job is not None and handle:
        assigned = kernel.AssignProcessToJobObject(job, handle)
        if assigned:
            # 待っているあいだ閉じない。親が殺されるとハンドルごと閉じ、子も終わる
            process.vrcast_job = job
        else:
            kernel.CloseHandle(job)
    return process.wait()


def _job_killing_children():
    """子プロセスを、このプロセスの終了といっしょに止めるジョブ。失敗したら None。"""
    if os.name != "nt":
        return None
    kernel = ctypes.windll.kernel32
    kernel.CreateJobObjectW.restype = ctypes.c_void_p
    kernel.CreateJobObjectW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p]

    class Basic(ctypes.Structure):
        """JOBOBJECT_BASIC_LIMIT_INFORMATION。"""

        _fields_ = [
            ("PerProcessUserTimeLimit", ctypes.c_int64),
            ("PerJobUserTimeLimit", ctypes.c_int64),
            ("LimitFlags", ctypes.c_uint32),
            ("MinimumWorkingSetSize", ctypes.c_size_t),
            ("MaximumWorkingSetSize", ctypes.c_size_t),
            ("ActiveProcessLimit", ctypes.c_uint32),
            ("Affinity", ctypes.c_size_t),
            ("PriorityClass", ctypes.c_uint32),
            ("SchedulingClass", ctypes.c_uint32),
        ]

    class Extended(ctypes.Structure):
        """JOBOBJECT_EXTENDED_LIMIT_INFORMATION の、使う範囲。"""

        _fields_ = [
            ("Basic", Basic),
            ("IoInfo", ctypes.c_byte * 48),
            ("ProcessMemoryLimit", ctypes.c_size_t),
            ("JobMemoryLimit", ctypes.c_size_t),
            ("PeakProcessMemoryUsed", ctypes.c_size_t),
            ("PeakJobMemoryUsed", ctypes.c_size_t),
        ]

    job = kernel.CreateJobObjectW(None, None)
    if not job:
        return None
    info = Extended()
    info.Basic.LimitFlags = 0x2000
    kernel.SetInformationJobObject.argtypes = [
        ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_uint32,
    ]
    kernel.SetInformationJobObject.restype = ctypes.c_int
    if not kernel.SetInformationJobObject(job, 9, ctypes.byref(info), ctypes.sizeof(info)):
        kernel.CloseHandle(job)
        return None
    return job


def relaunch_if_needed():
    """対応外の Python、または別の場所の仮想環境なら、アプリの隣の環境で同じ引数をやり直す。

    やり直したときはその終了コード。このプロセスで続けてよいときは None。
    置き場所がまだ無く、今の Python が使えるときは、モデル取得のときだけ作り直す。
    出力はそのまま親（VRCast）へ渡す。
    """
    target = venv_python()
    current = Path(sys.executable)
    try:
        same = target.exists() and os.path.normcase(str(target.resolve())) == os.path.normcase(str(current.resolve()))
    except OSError:
        same = False
    # 今の Python が使えるなら、モデル取得のときだけアプリの隣の環境へ移す
    # （カメラ起動のたびに空の環境へ乗り換えると、その場で落ちる）
    if version_supported() and (same or "--install" not in sys.argv):
        return None
    minor, base = base_python()
    if base is None:
        if version_supported():
            return None
        log("ERROR", "python_unsupported")
        return 4
    python = venv_python_for(minor)
    if not python.exists():
        log("INFO", f"creating a Python {minor} environment")
        if "--install" in sys.argv:
            print("PROGRESS: 1/19  Python の環境を作っています", flush=True)
        created = subprocess.run([str(base), "-m", "venv", str(python.parent.parent)], check=False)
        if created.returncode != 0 or not python.exists():
            log("ERROR", "venv_failed")
            return 4
    if os.path.normcase(str(python)) == os.path.normcase(str(Path(sys.executable))):
        return None
    log("INFO", f"using Python {minor}")
    env = os.environ.copy()
    env["PYTHONUNBUFFERED"] = "1"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    # やり直した版が 3.12 でも、進捗は UTF-8 のまま親へ渡す
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONUTF8"] = "1"
    completed_code = run_attached([str(python), *sys.argv], env)
    return completed_code


def log(level, message):
    """VRCast が重要度へ振り分ける 1 行。"""
    print(f"{level}: {message}", flush=True)


# 画面に出す短い名前。パスそのものは出さない
LABELS = {
    "models/rtmw3d-x.onnx": "RTMW3D-X",
    "models/rtmw3d-x-fp16w.onnx": "RTMW3D-X（軽量）",
    "models/pose_landmarker_heavy.task": "MediaPipe BlazePose GHUM Heavy",
    "models/hand_landmarker.task": "MediaPipe の手・指",
}

# 取得中だけ進捗行を出す。カメラ起動時の追加インストールでは出さない
_report = False
_state = {"index": 0, "count": 1, "name": "", "emit": 0.0, "line": ""}

_PIP_PROGRESS = re.compile(r"^Progress\s+(\d+)\s+of\s+(\d+)\s*$")
_PERCENT = re.compile(r"(?<!\d)(\d{1,3})\s*%")
_PHASES = (
    "Collecting ",
    "Downloading ",
    "Installing ",
    "Obtaining ",
    "Cloning ",
    "Receiving ",
    "Resolving ",
    "Compressing ",
    "Using ",
    "Successfully ",
    "Building ",
    "Preparing ",
    "remote: ",
)


def label_of(relative):
    """保存パスに対応する、画面用の短い名前。"""
    return LABELS.get(relative.replace("\\", "/"), Path(relative).name)


def format_bytes(size):
    """バイト数を画面用の大きさにする。"""
    if size >= 1024 ** 3:
        return f"{size / 1024 ** 3:.1f} GB"
    if size >= 1024 ** 2:
        return f"{size / 1024 ** 2:.0f} MB"
    if size >= 1024:
        return f"{size / 1024:.0f} KB"
    return f"{size} B"


def progress(index, count, name, detail="", force=False):
    """取得の進み具合。1 行は人が読める短い文（今の項目と、分かれば割合）。"""
    if not _report:
        return
    count = max(int(count), 1)
    index = max(int(index), 0)
    detail = " ".join(str(detail).split())
    if len(detail) > 80:
        detail = detail[:77] + "..."
    line = f"{index}/{count}  {name}"
    if detail:
        line += "  " + detail
    now = time.monotonic()
    changed = index != _state["index"] or name != _state["name"]
    if line == _state["line"]:
        return
    # バイトの更新は間引き、項目が変わったときと終わりはすぐ出す
    if not force and not changed and now - _state["emit"] < 0.4:
        return
    _state.update(index=index, count=count, name=name, emit=now, line=line)
    print("PROGRESS: " + line, flush=True)


def shorten(text):
    """URL を落として、カードに収まる長さにする。"""
    for token in ("https://", "http://"):
        at = text.find(token)
        if at >= 0:
            text = text[:at].rstrip(" :(")
    text = " ".join(text.split())
    if len(text) > 64:
        return text[:61] + "..."
    return text


def detail_from_output(text):
    """子プロセスの 1 行を、画面に出してよい短い文言へする。不要なら None。"""
    stripped = " ".join(text.split())
    if not stripped or stripped.startswith("Requirement already satisfied"):
        return None
    match = _PIP_PROGRESS.match(stripped)
    if match:
        current = int(match.group(1))
        total = int(match.group(2))
        if total <= 0:
            return format_bytes(current)
        percent = min(100, current * 100 // total)
        return f"{percent}%（{format_bytes(current)} / {format_bytes(total)}）"
    percent = _PERCENT.search(stripped)
    if percent and any(word in stripped for word in ("Receiving", "Resolving", "Compressing", "remote:")):
        return f"{percent.group(1)}%  {shorten(stripped)}"
    if stripped.startswith(_PHASES):
        return shorten(stripped)
    return None


def sha256_file(path):
    """ファイルの SHA-256 を小文字 16 進で返す。"""
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            block = handle.read(1024 * 1024)
            if not block:
                break
            digest.update(block)
    return digest.hexdigest()


def download(url, destination):
    """公式 URL を destination へ書く。401/403 はアクセス権が必要な印。進み具合も出す。"""
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = destination.with_suffix(destination.suffix + ".part")
    request = urllib.request.Request(url, headers={"User-Agent": "VRCast-FBT"})
    received = 0
    total = 0
    last = 0.0
    try:
        with urllib.request.urlopen(request, timeout=120) as response, temporary.open("wb") as output:
            total = int(response.headers.get("Content-Length") or 0)
            while True:
                block = response.read(256 * 1024)
                if not block:
                    break
                output.write(block)
                received += len(block)
                now = time.monotonic()
                if now - last < 0.4:
                    continue
                last = now
                progress(_state["index"], _state["count"], _state["name"], byte_detail(received, total))
    except urllib.error.HTTPError as error:
        # 申請が必要な重みは、ファイルを残さず理由だけ返す
        if temporary.exists():
            temporary.unlink()
        if error.code in (401, 403):
            raise PermissionError(f"access_required {url}") from error
        raise
    progress(_state["index"], _state["count"], _state["name"], byte_detail(received, total), force=True)
    temporary.replace(destination)


def byte_detail(received, total):
    """受け取った大きさ。全体が分かれば割合も付ける。"""
    if total > 0:
        percent = min(100, received * 100 // total)
        return f"{percent}%（{format_bytes(received)} / {format_bytes(total)}）"
    return format_bytes(received)


def stream_command(command, cwd=None):
    """出力を改行と CR で区切り、取得中なら進捗へ載せる。終了コードを返す。"""
    env = os.environ.copy()
    env["PYTHONUNBUFFERED"] = "1"
    env["PIP_DISABLE_PIP_VERSION_CHECK"] = "1"
    # 付属の pip 23.2 は raw を知らず、環境変数があるだけで終了コード 3 になる
    env.pop("PIP_PROGRESS_BAR", None)
    try:
        process = subprocess.Popen(
            command,
            cwd=cwd,
            env=env,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            bufsize=0,
        )
    except OSError as error:
        log("ERROR", str(error))
        raise
    decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")
    pending = ""
    latest = ""
    plain = ""
    assert process.stdout is not None

    def take(piece):
        nonlocal latest, plain
        text = " ".join(piece.split())
        if text:
            # 失敗したときに、画面へ出さなかった行も理由として残す
            plain = text if len(text) <= 180 else text[:177] + "..."
        detail = detail_from_output(piece)
        if not detail:
            return
        latest = detail
        progress(_state["index"], _state["count"], _state["name"], detail)

    while True:
        chunk = process.stdout.read(512)
        if not chunk:
            break
        pending += decoder.decode(chunk)
        while True:
            cut = -1
            for separator in ("\n", "\r"):
                at = pending.find(separator)
                if at >= 0 and (cut < 0 or at < cut):
                    cut = at
            if cut < 0:
                break
            take(pending[:cut])
            pending = pending[cut + 1:]
    tail = pending + decoder.decode(b"", final=True)
    if tail.strip():
        take(tail)
    code = process.wait()
    # 間引いて捨てた最後の割合も、終わりには出す
    if latest:
        progress(_state["index"], _state["count"], _state["name"], latest, force=True)
    if code != 0:
        message = f"command failed ({code})"
        if plain:
            message += ": " + plain
        log("WARN", message)
    return code


def run_checked(command, cwd=None):
    """失敗したら例外にする。"""
    code = stream_command(command, cwd=cwd)
    if code != 0:
        raise subprocess.CalledProcessError(code, command)


# この python が pip の raw 進捗を知っているか。更新の前後で捨てる
_raw_progress = {}


def pip_reports_raw_progress(python):
    """--progress-bar raw を使える pip か。付属の 23.2 は on と off だけ。"""
    key = os.path.normcase(str(python))
    cached = _raw_progress.get(key)
    if cached is not None:
        return cached
    env = os.environ.copy()
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    env.pop("PIP_PROGRESS_BAR", None)
    try:
        output = subprocess.check_output(
            [str(python), "-m", "pip", "install", "--help"],
            env=env,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
    except (OSError, subprocess.CalledProcessError):
        output = ""
    # 説明の近くに raw があるときだけ付ける。無い pip に渡すと取得が止まる
    supported = re.search(r"--progress-bar\b[\s\S]{0,240}\braw\b", output) is not None
    _raw_progress[key] = supported
    return supported


def pip_command(python, *args):
    """割合が行で出る pip。古い pip には raw を渡さない。"""
    command = [str(python), "-m", "pip", *args]
    if pip_reports_raw_progress(python):
        command.extend(["--progress-bar", "raw"])
    return command


def extract_onnx(archive_path, destination):
    """zip の end2end.onnx だけを決まったパスへ出す。zip 内のパスでは書かない。"""
    with zipfile.ZipFile(archive_path) as archive:
        member = next((name for name in archive.namelist() if name.endswith("end2end.onnx")), None)
        if member is None or member.startswith("/") or ".." in member.split("/"):
            raise RuntimeError("onnx_missing")
        destination.parent.mkdir(parents=True, exist_ok=True)
        with archive.open(member) as source, destination.open("wb") as output:
            shutil.copyfileobj(source, output)


def ensure_camera_packages():
    """カメラと推論に必要なパッケージが無ければ、今の Python へ入れる。"""
    missing = []
    try:
        import cv2  # noqa: F401
    except ImportError:
        missing.append("opencv-python>=4.8,<5")
    try:
        import pygrabber  # noqa: F401
    except ImportError:
        missing.append("pygrabber>=0.2")
    try:
        import mediapipe  # noqa: F401
    except ImportError:
        missing.append("mediapipe>=1.4,<2")
    try:
        import onnxruntime  # noqa: F401
    except ImportError:
        missing.append(onnxruntime_package())
    if not missing:
        return
    log("INFO", "installing " + " ".join(missing))
    run_checked(pip_command(sys.executable, "install", *missing))


def environment_imports(python):
    """RTMW 用 ONNX Runtime、MediaPipe、カメラ用の最小環境が使える状態なら True。"""
    if python is None or not Path(python).exists():
        return False
    completed = subprocess.run(
        [str(python), "-c", (
            "import cv2, pygrabber, mediapipe, onnxruntime; "
            "from packaging.version import Version; "
            "assert Version(mediapipe.__version__) >= Version('1.4.0')"
        )],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        check=False,
    )
    return completed.returncode == 0


def environment_ready(python):
    """軽量環境への切替と、推論ランタイムの import が終わっていれば True。"""
    marker = Path(python).parent.parent / "fbt-rtmw-v1.complete" if python else None
    return marker is not None and marker.exists() and environment_imports(python)


def onnxruntime_package():
    """Windows では DirectML 付きを優先し、CPU でも同じパッケージで動かす。"""
    if sys.version_info >= (3, 11):
        return "onnxruntime-directml>=1.17"
    return "onnxruntime>=1.17"


def saved_files(root):
    """前回のマニフェスト。無い・壊れているときは空。"""
    path = Path(root) / "manifest.json"
    if not path.exists():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {}
    files = data.get("files")
    return files if isinstance(files, dict) else {}


def file_matches(path, record):
    """マニフェストの SHA-256 と一致するファイルなら、取り直さない。"""
    expected = record.get("sha256") if isinstance(record, dict) else None
    if not expected or not path.exists() or path.stat().st_size <= 0:
        return False
    return sha256_file(path) == expected


def ensure_environment(root):
    """MediaPipe Tasks とカメラ用の軽量環境を準備する。"""
    python = venv_python()
    index = _state["index"]
    count = _state["count"]
    source = Path(root) / "src" / "GEM-X"
    marker = Path(python).parent.parent / "fbt-rtmw-v1.complete"
    if environment_ready(python):
        if _inside(source, root) and source.exists():
            progress(index, count, "旧姿勢モデルのソースを削除しています", force=True)
            shutil.rmtree(source)
        progress(index, count, "Python の環境は準備済みです", force=True)
        log("INFO", "FBT Python environment already ready")
        return python
    if not python.exists():
        _minor, base = base_python()
        if base is None:
            raise RuntimeError("python_unsupported")
        log("INFO", "creating the MediaPipe tracking virtual environment")
        progress(index, count, "Python の環境を作っています", force=True)
        run_checked([str(base), "-m", "venv", str(python.parent.parent)])
    if venv_minor(python) not in SUPPORTED_MINORS:
        raise RuntimeError("python_unsupported")
    progress(index, count, "pip を更新しています", force=True)
    run_checked(pip_command(python, "install", "--upgrade", "pip"))
    # 更新後の pip は raw を知っているので、次の取得から割合を出す
    _raw_progress.pop(os.path.normcase(str(python)), None)
    # 専用 venv 内の大きな GEM-X / CUDA パッケージを一度だけ外し、ディスクを戻す。
    if not marker.exists():
        installed = subprocess.run(
            [str(python), "-m", "pip", "list", "--format=json"],
            capture_output=True, text=True, encoding="utf-8", errors="replace", check=False)
        if installed.returncode == 0:
            try:
                packages = json.loads(installed.stdout)
            except json.JSONDecodeError:
                packages = []
            obsolete = [
                package.get("name", "") for package in packages
                if package.get("name", "").lower().replace("_", "-").startswith((
                    "torch", "torchvision", "torchaudio", "triton", "nvidia-",
                    "huggingface-hub", "gem-x",
                ))
            ]
            if obsolete:
                progress(index, count, "旧GEM-X / CUDA Python パッケージを削除しています", force=True)
                run_checked(pip_command(python, "uninstall", "-y", *obsolete))

    progress(index, count, "推論ランタイムとカメラ用パッケージを入れています", force=True)
    run_checked(pip_command(
        python, "install", "opencv-python>=4.8,<5", "pygrabber>=0.2",
        "mediapipe>=1.4,<2", "numpy>=1.23", onnxruntime_package()))
    if not marker.exists():
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text("VRCast FBT RTMW v1\n", encoding="utf-8")

    if _inside(source, root) and source.exists():
        progress(index, count, "旧GEM-X ソースを削除しています", force=True)
        shutil.rmtree(source)
    return python


def install(explicit_dir):
    """環境と公式ファイルを揃え、マニフェストを書く。"""
    global _report
    root = model_dir(explicit_dir)
    root.mkdir(parents=True, exist_ok=True)
    log("INFO", f"model dir {root}")
    (root / "LICENSE-NOTICES.txt").write_text(NOTICE, encoding="utf-8")
    _report = True
    total = len(FILES) + 1
    progress(1, total, "取得済みか確認しています", force=True)
    # モデルも Python も揃っていれば、ここで終わる（ファイルは落とさない）
    if verify(explicit_dir)[0] and environment_ready(venv_python()):
        cleanup_legacy_model_cache(root)
        progress(total, total, "取得済みです", "100%", force=True)
        log("INFO", "model install already complete")
        return 0
    progress(1, total, "Python の環境を準備しています", force=True)
    ensure_environment(root)
    manifest = {"files": {}}
    previous = saved_files(root)
    for index, entry in enumerate(FILES, start=2):
        relative, url, license_name, zipped = entry[:4]
        expected = entry[4] if len(entry) > 4 else ""
        name = label_of(relative)
        progress(index, total, name, force=True)
        destination = root / relative
        key = relative.replace("\\", "/")
        # 前回の SHA-256 と一致するファイルは落とさない
        if file_matches(destination, previous.get(key)):
            if expected and sha256_file(destination) != expected:
                log("WARN", f"hash mismatch, downloading again {relative}")
            else:
                progress(index, total, name, "取得済み", force=True)
                manifest["files"][key] = previous[key]
                log("INFO", f"already saved {relative}")
                continue
        if zipped:
            archive = root / "weights" / "yolox_humanart.zip"
            download(url, archive)
            progress(index, total, name, "展開しています", force=True)
            extract_onnx(archive, destination)
            archive.unlink(missing_ok=True)
        else:
            download(url, destination)
        progress(index, total, name, "100%  確認しています", force=True)
        digest = sha256_file(destination)
        if expected and digest != expected:
            destination.unlink(missing_ok=True)
            raise RuntimeError(f"hash_mismatch {relative}")
        manifest["files"][key] = {
            "sha256": digest,
            "url": url,
            "license": license_name,
        }
        log("INFO", f"saved {relative}")
    (root / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    # 以前のインストーラーが取得した巨大な未使用モデルを片付ける。
    for relative in OBSOLETE_FILES:
        obsolete = root / relative
        try:
            obsolete.unlink(missing_ok=True)
        except OSError as error:
            log("WARN", f"could not remove obsolete model {relative}: {error}")
    for directory in (root / "soma" / "MHR", root / "soma", root / "weights"):
        try:
            directory.rmdir()
        except OSError:
            pass
    progress(total, total, "取得が完了しました", "100%", force=True)
    log("INFO", "model install finished")
    cleanup_legacy_model_cache(root)
    return 0


def cleanup_legacy_model_cache(root):
    """新しいモデルが揃った後、同じ models フォルダー内の旧キャッシュを削除する。"""
    legacy_root = Path(root).parent / "GEM-X"
    if legacy_root.resolve() != Path(root).resolve() and _inside(legacy_root, Path(root).parent) and legacy_root.exists():
        try:
            shutil.rmtree(legacy_root)
            log("INFO", "removed the previous GEM-X model cache")
        except OSError as error:
            log("WARN", f"could not remove previous GEM-X model cache: {error}")


def verify(explicit_dir):
    """マニフェストと SHA-256 が一致すれば True。壊れていれば理由の文字列。"""
    root = model_dir(explicit_dir)
    manifest_path = root / "manifest.json"
    if not manifest_path.exists():
        return False, "model_missing"
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return False, "model_corrupt"
    files = manifest.get("files") or {}
    for relative, record in files.items():
        path = root / relative
        expected = record.get("sha256")
        if not path.exists() or not expected or sha256_file(path) != expected:
            return False, "model_corrupt"
    has_rtmw = "models/rtmw3d-x.onnx" in files or "models/rtmw3d-x-fp16w.onnx" in files
    if not has_rtmw:
        return False, "model_missing"
    required = (
        "models/pose_landmarker_heavy.task",
        "models/hand_landmarker.task",
    )
    for relative in required:
        if relative not in files:
            return False, "model_missing"
    return True, "ready"
