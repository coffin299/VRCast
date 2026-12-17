"""実験的な全身トラッキングの Sidecar。

カメラを 1 台開き、プレビューと（モデルがあるとき）GEM-X の姿勢を 127.0.0.1 へ送る。
VRCast 本体が落ちてもこのプロセスは独立で、親が終了したら自分も終了する。
"""

import argparse
import ctypes
import json
import socket
import sys
import threading
import time

from fbt_install import ensure_camera_packages, install, log, model_dir, relaunch_if_needed, verify


def parse_arguments():
    """起動引数。一覧、取得、カメラのどれか 1 つ。"""
    parser = argparse.ArgumentParser(description="VRCast experimental full-body sidecar")
    parser.add_argument("-l", "--list-cameras", type=int, default=0)
    parser.add_argument("-c", "--camera", type=int, default=0)
    parser.add_argument("-w", "--width", type=int, default=1920)
    parser.add_argument("--height", type=int, default=1080)
    parser.add_argument("--fps", type=int, default=30)
    parser.add_argument("--preview-port", type=int, default=39740)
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

    def put(self, frame):
        """取得スレッドが最新の 1 枚で上書きする。"""
        with self._lock:
            self.frame = frame
            self.sequence += 1
            self.stamp_ns = time.time_ns()

    def take_new(self, previous):
        """前回と違う番号のときだけコピーを返す。同じフレームは推論しない。"""
        with self._lock:
            if self.frame is None or self.sequence == previous:
                return None
            return self.sequence, self.stamp_ns, self.frame.copy()

    def changed(self, sequence):
        """推論中に新しいフレームが来ていれば True。"""
        with self._lock:
            return self.sequence != sequence


def status_line(fields):
    """状態を 1 行の JSON で出す。"""
    print("STATUS: " + json.dumps(fields), flush=True)


def capture_loop(capture, latest, stop, parent, lost):
    """カメラを読み続ける。連続して失敗したら停止を頼む。"""
    failures = 0
    while not stop.is_set():
        if not parent_alive(parent):
            stop.set()
            return
        ok, frame = capture.read()
        if not ok or frame is None:
            failures += 1
            if failures > 30:
                lost["failed"] = True
                stop.set()
                return
            time.sleep(0.01)
            continue
        failures = 0
        latest.put(frame)


def preview_loop(port, latest_jpeg, stop):
    """127.0.0.1 の 1 接続へ、最新 JPEG だけを長さ付きで送る。"""
    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    server.bind(("127.0.0.1", port))
    server.listen(1)
    server.settimeout(0.5)
    while not stop.is_set():
        try:
            connection, address = server.accept()
        except socket.timeout:
            continue
        if address[0] != "127.0.0.1":
            connection.close()
            continue
        connection.settimeout(0.5)
        while not stop.is_set():
            with latest_jpeg[0]:
                payload = latest_jpeg[1]
            if payload is None:
                time.sleep(0.05)
                continue
            try:
                connection.sendall(len(payload).to_bytes(4, "big") + payload)
            except OSError:
                break
            time.sleep(0.05)
        connection.close()
    server.close()


def draw_overlay(frame, points):
    """プレビュー用のコピーに関節を描く。信頼度が低い点は暗い。"""
    import cv2

    image = frame.copy()
    for x, y, confidence, _role in points:
        color = (40, 220, 80) if confidence >= 0.5 else (40, 80, 220)
        cv2.circle(image, (int(x), int(y)), 5, color, -1)
    return image


def encode_jpeg(frame):
    """表示用に長辺 640 の JPEG にする。"""
    import cv2

    height, width = frame.shape[:2]
    scale = 640.0 / max(width, height)
    if scale < 1.0:
        frame = cv2.resize(frame, (int(width * scale), int(height * scale)))
    ok, encoded = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), 70])
    return encoded.tobytes() if ok else None


def run_camera(args):
    """カメラを開き、プレビューと姿勢を送る。"""
    ensure_camera_packages()
    import cv2

    root = model_dir(args.model_dir)
    ready, reason = verify(args.model_dir)
    capture = cv2.VideoCapture(args.camera, cv2.CAP_DSHOW)
    capture.set(cv2.CAP_PROP_FRAME_WIDTH, args.width)
    capture.set(cv2.CAP_PROP_FRAME_HEIGHT, args.height)
    capture.set(cv2.CAP_PROP_FPS, args.fps)
    if not capture.isOpened():
        status_line({
            "version": 1, "state": "error", "error": "camera_busy", "model": reason,
            "device": "none", "input_fps": 0, "infer_fps": 0, "infer_ms": 0,
            "body": "lost", "left_hand": "lost", "right_hand": "lost", "motion": "none",
        })
        log("ERROR", "camera_busy")
        return 2

    stop = threading.Event()
    latest = Latest()
    jpeg_lock = threading.Lock()
    jpeg_box = [jpeg_lock, None]
    points = []
    points_lock = threading.Lock()
    lost = {"failed": False}
    threading.Thread(
        target=capture_loop, args=(capture, latest, stop, args.parent_pid, lost), daemon=True).start()
    threading.Thread(target=preview_loop, args=(args.preview_port, jpeg_box, stop), daemon=True).start()

    engine = None
    device = "none"
    motion = "none"
    if ready:
        try:
            from fbt_infer import PoseEngine
            engine = PoseEngine(root)
            loaded = engine.load()
            device = engine.device
            motion = engine.motion
            if not loaded and engine.error:
                reason = engine.error
                log("WARN", engine.error)
        except Exception as error:  # noqa: BLE001 - 推論不能でもカメラは続ける
            engine = None
            reason = "infer_failed"
            log("ERROR", f"infer_failed: {error}")

    pose_socket = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    read_count = 0
    infer_count = 0
    window = time.perf_counter()
    input_fps = 0.0
    infer_fps = 0.0
    infer_ms = 0.0
    frame_id = 0
    seen = 0
    last_status = 0.0
    try:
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
                        "running" if seen else "waiting"))
                time.sleep(0.01)
                continue
            sequence, stamp_ns, frame = taken
            seen = sequence
            read_count += 1
            joints = []
            # 推論より先にプレビューを更新し、推定が遅くても映像が止まらないようにする
            with points_lock:
                drawn = draw_overlay(frame, points) if points else frame
            encoded = encode_jpeg(drawn)
            if encoded is not None:
                with jpeg_lock:
                    jpeg_box[1] = encoded
            if engine is not None:
                started = time.perf_counter()
                # 推論中に新しいフレームが来ても、終わった結果が古ければ送らない
                try:
                    joints, skeleton_ok, overlay_points = engine.infer(frame)
                except Exception as error:  # noqa: BLE001 - 1 フレームの失敗でプロセスは落とさない
                    joints = []
                    overlay_points = []
                    reason = "infer_failed"
                    log("ERROR", f"infer_failed: {error}")
                else:
                    reason = engine.error or "ready"
                infer_ms = (time.perf_counter() - started) * 1000.0
                infer_count += 1
                if latest.changed(sequence):
                    # 推論より新しいフレームがあるので、この結果では上書きしない
                    joints = []
                elif joints:
                    frame_id += 1
                    payload = json.dumps({
                        "version": 1,
                        "frame_id": frame_id,
                        "timestamp_ns": str(stamp_ns),
                        "inference_time_ms": infer_ms,
                        "input_width": int(frame.shape[1]),
                        "input_height": int(frame.shape[0]),
                        "skeleton_ok": skeleton_ok,
                        "joints": joints,
                    }).encode("utf-8")
                    if len(payload) < 60000:
                        pose_socket.sendto(payload, ("127.0.0.1", args.pose_port))
                with points_lock:
                    points = overlay_points
            if now - window >= 1.0:
                elapsed = now - window
                input_fps = read_count / elapsed
                infer_fps = infer_count / elapsed
                read_count = 0
                infer_count = 0
                window = now
            if now - last_status > 0.5:
                last_status = now
                body = "tracked" if any(joint.get("role") == "hips" and joint.get("tracking_state") == "tracked" for joint in joints) else "lost"
                left = "tracked" if any(str(joint.get("role", "")).startswith("left_thumb") for joint in joints) else "lost"
                right = "tracked" if any(str(joint.get("role", "")).startswith("right_thumb") for joint in joints) else "lost"
                status_line(current_status(
                    args, reason, device, motion, input_fps, infer_fps, infer_ms, "running", body, left, right))
    finally:
        stop.set()
        capture.release()
        pose_socket.close()
    if lost["failed"]:
        status_line(current_status(
            args, "camera_lost", device, motion, input_fps, infer_fps, infer_ms, "error"))
        log("ERROR", "camera_lost")
        return 2
    return 0


def current_status(args, model, device, motion, input_fps, infer_fps, infer_ms, state,
                   body="lost", left="lost", right="lost"):
    """STATUS 行の中身。"""
    return {
        "version": 1,
        "state": state,
        "camera": str(args.camera),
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
        "message": "",
    }


def main():
    """一覧、取得、カメラの入り口。"""
    # 3.15 には onnxruntime が無い。対応する版で同じ引数をやり直してから続ける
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
    try:
        return run_camera(args)
    except Exception as error:  # noqa: BLE001 - カメラの失敗は本体を落とさず終了コードで返す
        log("ERROR", f"camera_failed: {error}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
