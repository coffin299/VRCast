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

# 取得先の説明（確認画面と同じ名前を、保存先の NOTICE にも残す）
NOTICE = """\
VRCast does not redistribute these files. They were downloaded by the user
from the official locations below.

- GEM-X code: Apache License 2.0 (installed into the local virtual environment).
  Some upstream hand-processing files keep OpenMDW License Agreement 1.1 and
  stay in that environment only.
- GEM-X Body Pose / Body Motion weights, including vitpose.pth:
  NVIDIA Open Model License. body_s240000.ckpt and vitpose.pth were initialized
  from SAM 3D Body and remain subject to the SAM License as well.
- EgoHand weights (egohand_s060000.ckpt): OpenMDW License Agreement 1.1.
  The model card also mentions Apache License 2.0 as additional information.
- SOMA v0.3.3 geometry: nvidia/SOMA-X revision v0.3.3.
- Person detector: OpenMMLab YOLOX-X HumanArt ONNX archive. Not redistributed
  by VRCast. The Human-Art training annotations are distributed for research.
- Hand detector: nvidia/RT-DETR-Hand-Detector-v1 hand_detector.onnx, under the
  license shipped with that repository.

Sources:
https://github.com/NVlabs/GEM-X
https://huggingface.co/nvidia/GEM-X
https://huggingface.co/nvidia/SOMA-X
https://huggingface.co/nvidia/EgoHand-v1
https://huggingface.co/nvidia/RT-DETR-Hand-Detector-v1
https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/yolox_x_8xb8-300e_humanart-a39d44ed.zip
"""

# (保存相対パス, URL, ライセンス名, zip 内の onnx を取り出すか)
FILES = [
    ("weights/body_s240000.ckpt",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/body_s240000.ckpt",
     "NVIDIA Open Model License; SAM License", False),
    ("weights/body_config.json",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/body_config.json",
     "NVIDIA Open Model License", False),
    ("weights/motion_native77_e774_s292175.ckpt",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/motion_native77_e774_s292175.ckpt",
     "NVIDIA Open Model License", False),
    ("weights/motion_stats_raw.npz",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/motion_stats_raw.npz",
     "NVIDIA Open Model License", False),
    ("weights/motion_native77.yaml",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/motion_native77.yaml",
     "NVIDIA Open Model License", False),
    ("weights/body_video_native77.yaml",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/body_video_native77.yaml",
     "NVIDIA Open Model License", False),
    ("weights/vitpose.pth",
     "https://huggingface.co/nvidia/GEM-X/resolve/main/vitpose.pth",
     "NVIDIA Open Model License; SAM License", False),
    ("weights/yolox_humanart.onnx",
     "https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/yolox_x_8xb8-300e_humanart-a39d44ed.zip",
     "OpenMMLab YOLOX HumanArt archive (not redistributed by VRCast)", True),
    ("soma/SOMA_neutral.npz",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/SOMA_neutral.npz",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/SOMA_template_rig.usda",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/SOMA_template_rig.usda",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/SOMA_procedural_transforms.json",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/SOMA_procedural_transforms.json",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/correctives_model.pt",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/correctives_model.pt",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/SOMAHand.npz",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/SOMAHand.npz",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/MHR/mhr_model_lod1.pt",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/MHR/mhr_model_lod1.pt",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/MHR/base_body_lod1.obj",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/MHR/base_body_lod1.obj",
     "nvidia/SOMA-X v0.3.3", False),
    ("soma/MHR/SOMA_wrap_lod1.obj",
     "https://huggingface.co/nvidia/SOMA-X/resolve/v0.3.3/MHR/SOMA_wrap_lod1.obj",
     "nvidia/SOMA-X v0.3.3", False),
    ("weights/egohand_s060000.ckpt",
     "https://huggingface.co/nvidia/EgoHand-v1/resolve/main/egohand_s060000.ckpt",
     "OpenMDW-1.1", False),
    ("weights/hand_detector.onnx",
     "https://huggingface.co/nvidia/RT-DETR-Hand-Detector-v1/resolve/main/hand_detector.onnx",
     "nvidia/RT-DETR-Hand-Detector-v1", False),
]


# onnxruntime の Windows 用 wheel がある版。3.15 には 2026-12 時点で無い。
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
    """ビルドしたアプリなら VRCast_Data/models/GEM-X。エディターのスクリプトなら None。"""
    data = player_data_dir()
    if data is None:
        return None
    return data / "models" / "GEM-X"


def model_dir(explicit):
    """保存先。アプリの本体では exe の隣の VRCast_Data。それ以外は指定か %LOCALAPPDATA%。"""
    player = player_model_dir()
    if player is not None:
        return player
    if explicit:
        return Path(explicit)
    root = os.environ.get("LOCALAPPDATA") or str(Path.home())
    return Path(root) / "VRCast" / "models" / "GEM-X"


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
    "weights/body_s240000.ckpt": "体の姿勢",
    "weights/body_config.json": "体の設定",
    "weights/motion_native77_e774_s292175.ckpt": "体の動き",
    "weights/motion_stats_raw.npz": "動きの統計",
    "weights/motion_native77.yaml": "動きの設定",
    "weights/body_video_native77.yaml": "映像の設定",
    "weights/vitpose.pth": "姿勢の補助",
    "weights/yolox_humanart.onnx": "人の検出",
    "soma/SOMA_neutral.npz": "体の形",
    "soma/SOMA_template_rig.usda": "体の骨格",
    "soma/SOMA_procedural_transforms.json": "体の補正",
    "soma/correctives_model.pt": "体の補正モデル",
    "soma/SOMAHand.npz": "手の形",
    "soma/MHR/mhr_model_lod1.pt": "体のモデル",
    "soma/MHR/base_body_lod1.obj": "体の外形",
    "soma/MHR/SOMA_wrap_lod1.obj": "体の外形",
    "weights/egohand_s060000.ckpt": "指の姿勢",
    "weights/hand_detector.onnx": "手の検出",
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


# CUDA 12.6 の組。上から試し、この Python に wheel があるものを入れる。
# GEM は torch 2.10 以上 3 未満。既定の Python 3.15 には 2.10 の wheel が無く、2.14 だけがある。
CUDA_TORCH = (
    ("torch==2.14.1+cu126", "torchvision==0.29.1+cu126"),
    ("torch==2.10.0+cu126", "torchvision==0.25.0+cu126"),
)


def ensure_camera_packages():
    """プレビューに必要な OpenCV と、カメラ一覧用の pygrabber を今の Python へ入れる。"""
    missing = []
    try:
        import cv2  # noqa: F401
    except ImportError:
        missing.append("opencv-python>=4.8,<5")
    try:
        import pygrabber  # noqa: F401
    except ImportError:
        missing.append("pygrabber>=0.2")
    if not missing:
        return
    log("INFO", "installing " + " ".join(missing))
    run_checked(pip_command(sys.executable, "install", *missing))


def install_cuda_torch(python):
    """この Python で取れる CUDA 版 PyTorch を入れる。どれも無ければ失敗させる。"""
    index = "https://download.pytorch.org/whl/cu126"
    for packages in CUDA_TORCH:
        progress(_state["index"], _state["count"], "PyTorch を取得しています", force=True)
        code = stream_command(pip_command(python, "install", *packages, "--index-url", index))
        if code == 0:
            log("INFO", " ".join(packages))
            return
    raise RuntimeError("torch_unavailable")


def environment_imports(python):
    """取得に必要な部品が、その python で既に入っていれば True。"""
    if python is None or not Path(python).exists():
        return False
    completed = subprocess.run(
        [str(python), "-c", "import torch, cv2, onnxruntime"],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        check=False,
    )
    return completed.returncode == 0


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
    """仮想環境を作り、CUDA 版 PyTorch のあと GEM を入れる。render extra は入れない。"""
    python = venv_python()
    index = _state["index"]
    count = _state["count"]
    source = Path(root) / "src" / "GEM-X"
    # 再起動のあとに取得を押しても、入っている環境を最初から落とさない
    if environment_imports(python) and ((source / "pyproject.toml").exists() or (source / "setup.py").exists()):
        progress(index, count, "Python の環境は準備済みです", force=True)
        log("INFO", "python environment already ready")
        return python
    if not python.exists():
        _minor, base = base_python()
        if base is None:
            raise RuntimeError("python_unsupported")
        log("INFO", "creating the GEM-X virtual environment")
        progress(index, count, "Python の環境を作っています", force=True)
        run_checked([str(base), "-m", "venv", str(python.parent.parent)])
    if venv_minor(python) not in SUPPORTED_MINORS:
        raise RuntimeError("python_unsupported")
    progress(index, count, "pip を更新しています", force=True)
    run_checked(pip_command(python, "install", "--upgrade", "pip"))
    # 更新後の pip は raw を知っているので、次の取得から割合を出す
    _raw_progress.pop(os.path.normcase(str(python)), None)
    # カメラは PyTorch が無くても開く。先に入れて、取得が途中で止まってもプレビューは動くようにする
    progress(index, count, "カメラ用のパッケージを入れています", force=True)
    run_checked(pip_command(python, "install", "opencv-python>=4.8,<5", "pygrabber>=0.2"))
    # GEM を入れる前に CUDA 版を入れる（後から CPU 版で上書きされないようにする）
    install_cuda_torch(python)
    progress(index, count, "追加のパッケージを入れています", force=True)
    run_checked(pip_command(python, "install", "huggingface_hub", "onnxruntime>=1.20,<2"))
    if not (source / "pyproject.toml").exists() and not (source / "setup.py").exists():
        source.parent.mkdir(parents=True, exist_ok=True)
        progress(index, count, "GEM-X を取得しています", force=True)
        run_checked(["git", "clone", "--depth", "1", "https://github.com/NVlabs/GEM-X.git", str(source)])
    # Hand 用の追加依存は仮想環境内に留める。Open3D の render は Windows では入れない
    progress(index, count, "GEM-X を入れています", force=True)
    run_checked(pip_command(python, "install", "-e", ".[video,hand]"), cwd=str(source))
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
    if verify(explicit_dir)[0] and environment_imports(venv_python()):
        progress(total, total, "取得済みです", "100%", force=True)
        log("INFO", "model install already complete")
        return 0
    progress(1, total, "Python の環境を準備しています", force=True)
    ensure_environment(root)
    manifest = {"files": {}}
    previous = saved_files(root)
    for index, (relative, url, license_name, zipped) in enumerate(FILES, start=2):
        name = label_of(relative)
        progress(index, total, name, force=True)
        destination = root / relative
        key = relative.replace("\\", "/")
        # 前回の SHA-256 と一致するファイルは落とさない
        if file_matches(destination, previous.get(key)):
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
        manifest["files"][key] = {
            "sha256": sha256_file(destination),
            "url": url,
            "license": license_name,
        }
        log("INFO", f"saved {relative}")
    (root / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    progress(total, total, "取得が完了しました", "100%", force=True)
    log("INFO", "model install finished")
    return 0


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
    required = (
        "weights/body_s240000.ckpt",
        "weights/body_config.json",
        "weights/yolox_humanart.onnx",
        "soma/SOMA_neutral.npz",
    )
    for relative in required:
        if relative not in files:
            return False, "model_missing"
    return True, "ready"
