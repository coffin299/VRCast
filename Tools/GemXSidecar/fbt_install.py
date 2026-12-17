"""実験的 FBT のモデルを公式の URL から利用者の PC へ取得する。

VRCast の配布物には重みを入れない。この処理は利用者が取得を選んだときだけ動く。
"""

import hashlib
import json
import os
import shutil
import subprocess
import sys
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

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


def model_dir(explicit):
    """保存先。指定が無ければ %LOCALAPPDATA%/VRCast/models/GEM-X。"""
    if explicit:
        return Path(explicit)
    root = os.environ.get("LOCALAPPDATA") or str(Path.home())
    return Path(root) / "VRCast" / "models" / "GEM-X"


def venv_python():
    """GEM 用仮想環境の python.exe。"""
    root = os.environ.get("LOCALAPPDATA") or str(Path.home())
    return Path(root) / "VRCast" / "python" / "gem-x" / "Scripts" / "python.exe"


def log(level, message):
    """VRCast が重要度へ振り分ける 1 行。"""
    print(f"{level}: {message}", flush=True)


def progress(index, count, name):
    """取得の進み具合。"""
    print("PROGRESS: " + json.dumps({"index": index, "count": count, "name": name}), flush=True)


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
    """公式 URL を destination へ書く。401/403 はアクセス権が必要な印。"""
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = destination.with_suffix(destination.suffix + ".part")
    request = urllib.request.Request(url, headers={"User-Agent": "VRCast-FBT"})
    try:
        with urllib.request.urlopen(request, timeout=120) as response, temporary.open("wb") as output:
            while True:
                block = response.read(1024 * 1024)
                if not block:
                    break
                output.write(block)
    except urllib.error.HTTPError as error:
        # 申請が必要な重みは、ファイルを残さず理由だけ返す
        if temporary.exists():
            temporary.unlink()
        if error.code in (401, 403):
            raise PermissionError(f"access_required {url}") from error
        raise
    temporary.replace(destination)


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
    subprocess.check_call([sys.executable, "-m", "pip", "install", *missing])


def install_cuda_torch(python):
    """この Python で取れる CUDA 版 PyTorch を入れる。どれも無ければ失敗させる。"""
    index = "https://download.pytorch.org/whl/cu126"
    for packages in CUDA_TORCH:
        result = subprocess.run(
            [str(python), "-m", "pip", "install", *packages, "--index-url", index],
            check=False,
        )
        if result.returncode == 0:
            log("INFO", " ".join(packages))
            return
    raise RuntimeError("torch_unavailable")


def ensure_environment():
    """仮想環境を作り、CUDA 版 PyTorch のあと GEM を入れる。render extra は入れない。"""
    python = venv_python()
    if not python.exists():
        log("INFO", "creating the GEM-X virtual environment")
        subprocess.check_call([sys.executable, "-m", "venv", str(python.parent.parent)])
    subprocess.check_call([str(python), "-m", "pip", "install", "--upgrade", "pip"])
    # カメラは PyTorch が無くても開く。先に入れて、取得が途中で止まってもプレビューは動くようにする
    subprocess.check_call([
        str(python), "-m", "pip", "install",
        "opencv-python>=4.8,<5", "pygrabber>=0.2",
    ])
    # GEM を入れる前に CUDA 版を入れる（後から CPU 版で上書きされないようにする）
    install_cuda_torch(python)
    subprocess.check_call([
        str(python), "-m", "pip", "install",
        "huggingface_hub", "onnxruntime",
    ])
    source = model_dir(None) / "src" / "GEM-X"
    if not (source / "pyproject.toml").exists() and not (source / "setup.py").exists():
        source.parent.mkdir(parents=True, exist_ok=True)
        subprocess.check_call([
            "git", "clone", "--depth", "1", "https://github.com/NVlabs/GEM-X.git", str(source),
        ])
    # Hand 用の追加依存は仮想環境内に留める。Open3D の render は Windows では入れない
    subprocess.check_call([str(python), "-m", "pip", "install", "-e", ".[video,hand]"], cwd=str(source))
    return python


def install(explicit_dir):
    """環境と公式ファイルを揃え、マニフェストを書く。"""
    root = model_dir(explicit_dir)
    root.mkdir(parents=True, exist_ok=True)
    (root / "LICENSE-NOTICES.txt").write_text(NOTICE, encoding="utf-8")
    progress(0, len(FILES) + 1, "python")
    ensure_environment()
    manifest = {"files": {}}
    for index, (relative, url, license_name, zipped) in enumerate(FILES, start=1):
        progress(index, len(FILES) + 1, relative)
        destination = root / relative
        if zipped:
            archive = root / "weights" / "yolox_humanart.zip"
            download(url, archive)
            extract_onnx(archive, destination)
            archive.unlink(missing_ok=True)
        else:
            download(url, destination)
        manifest["files"][relative.replace("\\", "/")] = {
            "sha256": sha256_file(destination),
            "url": url,
            "license": license_name,
        }
        log("INFO", f"saved {relative}")
    (root / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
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
