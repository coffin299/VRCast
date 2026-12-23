"""全身トラッキング Sidecar。既定は RTMW3D-X、実験用に MediaPipe も選べる。

カメラを 1 台開き、姿勢を 127.0.0.1 へ送る。
VRCast 本体が落ちてもこのプロセスは独立で、親が終了したら自分も終了する。
"""

import argparse
import ctypes
import json
import math
import socket
import sys
import threading
import time
from pathlib import Path

from fbt_install import ensure_camera_packages, install, log, model_dir, relaunch_if_needed, verify


def create_engine(root, args):
    """起動引数の方式で推論エンジンを作る。"""
    if args.backend == "mediapipe":
        from fbt_infer import PoseEngine
        engine = PoseEngine(root, delegate=args.delegate)
        engine.MODEL_NAME = "mediapipe_blazepose"
        return engine
    from fbt_rtmw import RtmwEngine
    return RtmwEngine(root, delegate=args.delegate)


def parse_arguments():
    """起動引数。一覧、取得、カメラのどれか 1 つ。"""
    parser = argparse.ArgumentParser(description="VRCast experimental full-body sidecar")
    parser.add_argument("-l", "--list-cameras", type=int, default=0)
    parser.add_argument("-c", "--camera", type=int, default=0)
    parser.add_argument("-w", "--width", type=int, default=1920)
    parser.add_argument("--height", type=int, default=1080)
    parser.add_argument("--fps", type=int, default=30)
    parser.add_argument("--delegate", choices=("cpu", "gpu"), default="gpu")
    parser.add_argument("--backend", choices=("rtmw", "mediapipe"), default="rtmw")
    parser.add_argument("--video", default="", help="loop a video file instead of opening a camera")
    parser.add_argument("--video-start-seconds", type=float, default=0.0,
                        help="seek to a fixed video time before playback (test mode)")
    parser.add_argument("--video-freeze", action="store_true",
                        help="repeat one video frame for stable retargeting checks")
    parser.add_argument("--export-jsonl", default="",
                        help="process a video once and write every sampled pose as JSON lines")
    parser.add_argument("--record-observations", default="",
                        help="optional local diagnostic JSONL of raw + estimated live poses (no images)")
    parser.add_argument("--sample-fps", type=float, default=15.0,
                        help="pose sampling rate for offline animation export")
    parser.add_argument("--pose-port", type=int, default=39741)
    parser.add_argument("--parent-pid", type=int, default=0)
    parser.add_argument("--model-dir", default="")
    parser.add_argument("--install", action="store_true")
    return parser.parse_args()


def parent_alive(pid):
    """親の VRCast がまだ動いていれば True。pid が 0 のときは監視しない。"""
    if pid <= 0:
        return True
    kernel = ctypes.windll.kernel32
    handle = kernel.OpenProcess(0x1000, False, pid)
    if not handle:
        return False
    code = ctypes.c_ulong()
    kernel.GetExitCodeProcess(handle, ctypes.byref(code))
    kernel.CloseHandle(handle)
    return code.value == 259


def camera_names():
    """DirectShow のカメラ名を OpenCV と同じ順で返す。"""
    from pygrabber.dshow_graph import FilterGraph
    return FilterGraph().get_input_devices()


def list_cameras():
    """番号と名前を 1 行ずつ出す。ここではパッケージを入れない（入れると一覧が止まる）。"""
    try:
        names = camera_names()
    except Exception as error:
        log("ERROR", f"camera_list_failed: {error}")
        return
    print("Available cameras:", flush=True)
    for index, name in enumerate(names):
        print(f"{index}: {name}", flush=True)


class Latest:
    """新しいフレームだけを残す。推論が遅くてもキューは積まない。"""

    def __init__(self):
        self._lock = threading.Lock()
        self.frame = None
        self.sequence = 0
        self.stamp_ns = 0
        # Keep v1 wall-clock units without allowing a clock adjustment to rewind a stream.
        self._epoch = time.time_ns() - time.monotonic_ns()

    def put(self, frame):
        """取得スレッドが最新の 1 枚で上書きする。"""
        with self._lock:
            self.frame = frame
            self.sequence += 1
            self.stamp_ns = self._epoch + time.monotonic_ns()

    def take_new(self, previous):
        """前回と違う番号のときだけコピーを返す。同じフレームは推論しない。"""
        with self._lock:
            if self.frame is None or self.sequence == previous:
                return None
            return self.sequence, self.stamp_ns, self.frame.copy()

def status_line(fields):
    """状態を 1 行の JSON で出す。"""
    print("STATUS: " + json.dumps(fields), flush=True)


def capture_loop(capture, latest, stop, parent, lost, video_fps=0.0, freeze=False):
    """カメラを読み続ける。動画入力なら元の FPS で再生し、末尾で先頭へ戻る。"""
    failures = 0
    frame_interval = 1.0 / video_fps if video_fps > 0.0 else 0.0
    next_frame_at = time.monotonic()
    while not stop.is_set():
        if not parent_alive(parent):
            stop.set()
            return
        if frame_interval:
            wait = next_frame_at - time.monotonic()
            if wait > 0.0 and stop.wait(wait):
                return

        ok, frame = capture.read()
        if not ok or frame is None:
            if frame_interval:
                import cv2
                capture.set(cv2.CAP_PROP_POS_FRAMES, 0)
                next_frame_at = time.monotonic()
                log("INFO", "video looped to first frame")
                continue

            failures += 1
            if failures > 30:
                lost["failed"] = True
                stop.set()
                return
            time.sleep(0.01)
            continue
        failures = 0
        latest.put(frame)
        if freeze:
            while not stop.wait(0.05):
                if not parent_alive(parent):
                    stop.set()
                    return
            return
        if frame_interval:
            next_frame_at += frame_interval
            next_frame_at = max(next_frame_at, time.monotonic())


def run_camera(args):
    """カメラまたはループ動画を開き、姿勢だけを送る。"""
    log("INFO", "checking camera runtime dependencies")
    ensure_camera_packages()
    import cv2

    root = model_dir(args.model_dir)
    ready, reason = verify(args.model_dir)
    video_fps = 0.0
    if args.video:
        if not Path(args.video).is_file():
            status_line({
                "version": 1, "state": "error", "error": "video_missing", "model": reason,
                "device": "none", "input_fps": 0, "infer_fps": 0, "infer_ms": 0,
                "body": "lost", "left_hand": "lost", "right_hand": "lost", "motion": "none",
            })
            log("ERROR", "video_missing")
            return 2
        capture = cv2.VideoCapture(args.video)
        if args.video_start_seconds > 0.0:
            capture.set(cv2.CAP_PROP_POS_MSEC, args.video_start_seconds * 1000.0)
        reported_fps = capture.get(cv2.CAP_PROP_FPS)
        video_fps = reported_fps if 1.0 <= reported_fps <= 120.0 else float(args.fps)
        args.camera = "video"
        args.width = int(capture.get(cv2.CAP_PROP_FRAME_WIDTH)) or args.width
        args.height = int(capture.get(cv2.CAP_PROP_FRAME_HEIGHT)) or args.height
    else:
        capture = cv2.VideoCapture(args.camera, cv2.CAP_DSHOW)
        capture.set(cv2.CAP_PROP_FRAME_WIDTH, args.width)
        capture.set(cv2.CAP_PROP_FRAME_HEIGHT, args.height)
        capture.set(cv2.CAP_PROP_FPS, args.fps)
    if not capture.isOpened():
        error = "video_open_failed" if args.video else "camera_busy"
        status_line({
            "version": 1, "state": "error", "error": error, "model": reason,
            "device": "none", "input_fps": 0, "infer_fps": 0, "infer_ms": 0,
            "body": "lost", "left_hand": "lost", "right_hand": "lost", "motion": "none",
        })
        log("ERROR", error)
        return 2
    if args.video and capture.get(cv2.CAP_PROP_FRAME_COUNT) <= 0:
        capture.release()
        status_line({
            "version": 1, "state": "error", "error": "video_empty", "model": reason,
            "device": "none", "input_fps": 0, "infer_fps": 0, "infer_ms": 0,
            "body": "lost", "left_hand": "lost", "right_hand": "lost", "motion": "none",
        })
        log("ERROR", "video_empty")
        return 2
    source_name = f"video ({video_fps:.2f} fps)" if args.video else f"camera {args.camera} ({args.fps} fps)"
    log("INFO", f"input opened: {source_name}, {args.width}x{args.height}")

    stop = threading.Event()
    latest = Latest()
    lost = {"failed": False}
    threading.Thread(
        target=capture_loop,
        args=(capture, latest, stop, args.parent_pid, lost, video_fps, args.video_freeze),
        daemon=True).start()

    status_line(current_status(
        args, reason, "none", "none", 0.0, 0.0, 0.0, "initializing"))

    engine = None
    progress_stop = None
    device = "none"
    motion = "none"
    if ready:
        try:
            engine = create_engine(root, args)
            phase = {"message": "Starting inference models", "started": time.monotonic()}
            phase_lock = threading.Lock()
            progress_stop = threading.Event()

            def report_initialization(message):
                log("INFO", message)
                with phase_lock:
                    phase["message"] = message
                    phase["started"] = time.monotonic()
                status_line(current_status(
                    args, reason, engine.status_device, motion, 0.0, 0.0, 0.0,
                    "initializing" if engine.initializing else "running", message=message))

            def progress_heartbeat():
                while not progress_stop.wait(1.0):
                    if engine is None or not engine.initializing:
                        return
                    with phase_lock:
                        message = phase["message"]
                        elapsed = time.monotonic() - phase["started"]
                    status_line(current_status(
                        args, reason, engine.status_device, motion, 0.0, 0.0, 0.0,
                        "initializing", message=f"{message} ({elapsed:.0f}s)"))

            engine.progress = report_initialization
            threading.Thread(target=progress_heartbeat, daemon=True).start()
            loaded = engine.load()
            device = engine.status_device
            motion = engine.motion
            if not loaded and engine.error:
                reason = engine.error
                log("WARN", engine.error)
            else:
                log("INFO", f"inference devices: {device}")
        except Exception as error:  # noqa: BLE001 - 推論不能でもカメラは続ける
            engine = None
            reason = "infer_failed"
            log("ERROR", f"infer_failed: {error}")
            status_line(current_status(
                args, reason, device, motion, 0.0, 0.0, 0.0, "error", message=str(error)))

    # Defer solver/numpy import until dependencies are installed in sidecar Python.
    from fbt_pipeline import diagnostic, estimate, observation
    from fbt_pose import TemporalPoseSolver
    solver = TemporalPoseSolver()
    recording = None
    pose_socket = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    read_count = 0
    infer_count = 0
    window = time.perf_counter()
    input_fps = 0.0
    infer_fps = 0.0
    infer_ms = 0.0
    body_state = "lost"
    left_hand_state = "lost"
    right_hand_state = "lost"
    frame_id = 0
    seen = 0
    last_status = 0.0
    try:
        if getattr(args, "record_observations", ""):
            recording = Path(args.record_observations).open("w", encoding="utf-8")
        while not stop.is_set():
            if not parent_alive(args.parent_pid):
                break
            taken = latest.take_new(seen)
            now = time.perf_counter()
            if taken is None:
                if now - last_status > 0.5:
                    last_status = now
                    status_line(current_status(
                        args, reason, device, motion, input_fps, infer_fps, infer_ms,
                        "running" if seen else "waiting",
                        body_state, left_hand_state, right_hand_state,
                        message="" if seen else "Waiting for a camera frame"))
                time.sleep(0.01)
                continue
            sequence, stamp_ns, frame = taken
            seen = sequence
            read_count += 1
            joints = []
            if engine is not None:
                started = time.perf_counter()
                try:
                    raw = observation(engine, frame, frame_id + 1, stamp_ns)
                    packet = estimate(solver, raw)
                    joints = packet["joints"]
                except Exception as error:  # noqa: BLE001 - 1 フレームの失敗でプロセスは落とさない
                    joints = []
                    reason = "infer_failed"
                    engine.initializing = False
                    log("ERROR", f"infer_failed: {error}")
                else:
                    reason = engine.error or "ready"
                    frame_id += 1
                    infer_ms = (time.perf_counter() - started) * 1000.0
                    packet["inference_time_ms"] = infer_ms
                    if recording is not None:
                        recording.write(json.dumps(diagnostic(raw, packet), separators=(",", ":"), allow_nan=False) + "\n")
                    # No raw duplicate or frame queue in the live datagram. Emit
                    # explicit misses so the receiver can expire stale poses.
                    payload = json.dumps(packet, separators=(",", ":"), allow_nan=False).encode("utf-8")
                    if len(payload) < 60000:
                        pose_socket.sendto(payload, ("127.0.0.1", args.pose_port))
                infer_count += 1
            body_state = "tracked" if any(
                joint.get("role") == "hips" and joint.get("tracking_state") == "tracked" for joint in joints
            ) else "lost"
            left_hand_state = "tracked" if any(
                str(joint.get("role", "")).startswith("left_thumb") for joint in joints
            ) else "lost"
            right_hand_state = "tracked" if any(
                str(joint.get("role", "")).startswith("right_thumb") for joint in joints
            ) else "lost"
            if now - window >= 1.0:
                elapsed = now - window
                input_fps = read_count / elapsed
                infer_fps = infer_count / elapsed
                read_count = 0
                infer_count = 0
                window = now
            if now - last_status > 0.5:
                last_status = now
                status_line(current_status(
                    args, reason, device, motion, input_fps, infer_fps, infer_ms, "running",
                    body_state, left_hand_state, right_hand_state))
    finally:
        stop.set()
        if recording is not None:
            recording.close()
        if progress_stop is not None:
            progress_stop.set()
        capture.release()
        pose_socket.close()
    if lost["failed"]:
        status_line(current_status(
            args, "camera_lost", device, motion, input_fps, infer_fps, infer_ms, "error"))
        log("ERROR", "camera_lost")
        return 2
    return 0


def export_video_poses(args):
    """動画を最後まで推論し、各フレームの骨格を JSONL に保存する。"""
    log("INFO", "checking offline video export dependencies")
    ensure_camera_packages()
    import cv2

    if not args.video or not Path(args.video).is_file():
        log("ERROR", "video_missing")
        return 2
    root = model_dir(args.model_dir)
    ready, reason = verify(args.model_dir)
    if not ready:
        log("ERROR", f"model_not_ready: {reason}")
        return 3

    capture = cv2.VideoCapture(args.video)
    if not capture.isOpened():
        log("ERROR", "video_open_failed")
        return 2
    source_fps = capture.get(cv2.CAP_PROP_FPS)
    if not 1.0 <= source_fps <= 120.0:
        source_fps = float(args.fps)
    total_frames = int(capture.get(cv2.CAP_PROP_FRAME_COUNT))
    sample_stride = max(1, int(round(source_fps / max(1.0, args.sample_fps))))
    output_path = Path(args.export_jsonl)
    output_path.parent.mkdir(parents=True, exist_ok=True)

    engine = create_engine(root, args)
    engine.progress = lambda message: log("INFO", message)
    if not engine.load():
        capture.release()
        log("ERROR", engine.error or "model_load_failed")
        return 4

    from fbt_pipeline import diagnostic, estimate, observation, VideoLookahead
    from fbt_pose import TemporalPoseSolver
    solver, lookahead = TemporalPoseSolver(), VideoLookahead()
    frame_index = 0
    last_stamp = -1
    sample_count = 0
    valid_count = 0
    last_progress = time.monotonic()
    try:
        with output_path.open("w", encoding="utf-8", newline="\n") as output:
            def write_estimate(raw, filled):
                nonlocal valid_count
                result = diagnostic(raw, estimate(solver, raw, filled))
                valid_count += int(result["skeleton_ok"])
                result["inference_time_ms"] = 0.0
                output.write(json.dumps(result, separators=(",", ":"), allow_nan=False) + "\n")

            while True:
                if not parent_alive(args.parent_pid):
                    log("ERROR", "parent_process_exited")
                    return 6
                ok, frame = capture.read()
                if not ok or frame is None:
                    break
                if frame_index % sample_stride == 0:
                    # Prefer presentation time (VFR); some backends return zero
                    # on every frame. Fallback advances by source frames, not inference speed.
                    pts_ms = capture.get(cv2.CAP_PROP_POS_MSEC)
                    stamp = int(pts_ms * 1e6) if math.isfinite(pts_ms) and pts_ms >= 0 else -1
                    if stamp <= last_stamp:
                        frame_step = int(sample_stride * 1e9 / source_fps)
                        stamp = last_stamp + frame_step if last_stamp >= 0 else 0
                    last_stamp = stamp
                    sample_count += 1
                    raw = observation(engine, frame, sample_count, stamp)
                    for sample in lookahead.push(raw):
                        write_estimate(*sample)
                    now = time.monotonic()
                    if now - last_progress >= 0.5:
                        percent = int(frame_index * 100 / total_frames) if total_frames > 0 else 0
                        print(f"PROGRESS: {frame_index}/{total_frames} ({percent}%)", flush=True)
                        last_progress = now
                frame_index += 1
            for sample in lookahead.finish():
                write_estimate(*sample)
    finally:
        capture.release()

    if sample_count == 0 or valid_count == 0:
        log("ERROR", "no_valid_pose_frames")
        return 5
    print(f"PROGRESS: {frame_index}/{total_frames} (100%)", flush=True)
    log("INFO", f"video export complete: {valid_count}/{sample_count} tracked pose samples")
    return 0


def current_status(args, model, device, motion, input_fps, infer_fps, infer_ms, state,
                   body="lost", left="lost", right="lost", message=""):
    """STATUS 行の中身。"""
    return {
        "version": 1,
        "state": state,
        "camera": "video" if args.video else str(args.camera),
        "input_width": args.width,
        "input_height": args.height,
        "input_fps": round(input_fps, 2),
        "infer_fps": round(infer_fps, 2),
        "infer_ms": round(infer_ms, 1),
        "device": device,
        "model": model,
        "error": "" if model in ("ready", "waiting") else model,
        "body": body,
        "left_hand": left,
        "right_hand": right,
        "motion": motion,
        "message": message,
    }


def main():
    """一覧、取得、カメラの入り口。"""
    # MediaPipe Tasks の wheel が使える Python へ切り替えてから引数を処理する。
    switched = relaunch_if_needed()
    if switched is not None:
        return switched
    args = parse_arguments()
    if args.list_cameras:
        try:
            list_cameras()
        except Exception as error:  # noqa: BLE001 - 一覧の失敗は理由を返して終了する
            log("ERROR", f"camera_list_failed: {error}")
            return 2
        return 0
    if args.install:
        try:
            return install(args.model_dir)
        except PermissionError as error:
            log("ERROR", str(error))
            return 3
        except Exception as error:  # noqa: BLE001 - 取得の失敗は本体を落とさず終了コードで返す
            log("ERROR", f"install_failed: {error}")
            return 4
    if args.export_jsonl:
        try:
            return export_video_poses(args)
        except Exception as error:  # noqa: BLE001 - 失敗理由を呼び出し元へ返す
            log("ERROR", f"video_export_failed: {error}")
            return 6
    try:
        return run_camera(args)
    except Exception as error:  # noqa: BLE001 - カメラの失敗は本体を落とさず終了コードで返す
        log("ERROR", f"camera_failed: {error}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
