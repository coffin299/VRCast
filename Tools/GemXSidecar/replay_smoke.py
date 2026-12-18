"""Run repeated end-to-end MediaPipe tracking passes from a looping video."""

import argparse
import json
import math
import os
import queue
import socket
import subprocess
import sys
import threading
import time
from pathlib import Path


def read_output(process, lines):
    for line in process.stdout:
        line = line.rstrip()
        if line:
            lines.put(line)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--video", required=True)
    parser.add_argument("--model-dir", required=True)
    parser.add_argument("--cycles", type=float, default=1.0)
    parser.add_argument("--delegate", choices=("cpu", "gpu"), default="gpu")
    args = parser.parse_args()

    import cv2

    video = Path(args.video).resolve()
    capture = cv2.VideoCapture(str(video))
    fps = capture.get(cv2.CAP_PROP_FPS)
    frames = capture.get(cv2.CAP_PROP_FRAME_COUNT)
    capture.release()
    if not video.is_file() or fps <= 0 or frames <= 0:
        raise SystemExit(f"Cannot read video metadata: {video}")

    cycle_seconds = frames / fps
    duration = cycle_seconds * max(0.1, args.cycles) + 15.0
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as receiver:
        receiver.bind(("127.0.0.1", 0))
        receiver.settimeout(0.2)
        port = receiver.getsockname()[1]
        script = Path(__file__).with_name("vrcast_fbt.py")
        command = [
            sys.executable, str(script), "--video", str(video),
            "--delegate", args.delegate, "--pose-port", str(port),
            "--parent-pid", str(os.getpid()), "--model-dir", str(Path(args.model_dir).resolve()),
        ]
        process = subprocess.Popen(
            command, cwd=str(script.parent), stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace",
            bufsize=1)
        output = queue.Queue()
        threading.Thread(target=read_output, args=(process, output), daemon=True).start()

        packets = 0
        tracked = 0
        both_hands = 0
        malformed = 0
        infer_ms = []
        started = time.monotonic()
        deadline = started + duration
        last_report = started
        try:
            print(f"Video: {video.name}, {fps:.2f} fps, {frames:.0f} frames, {cycle_seconds:.1f}s/cycle")
            print(f"Running {args.delegate.upper()} inference for {duration:.1f}s ({args.cycles:.2f} requested cycles).")
            while time.monotonic() < deadline:
                if process.poll() is not None:
                    raise RuntimeError(f"Sidecar exited with code {process.returncode}")
                try:
                    data, _ = receiver.recvfrom(65535)
                except socket.timeout:
                    data = None
                if data:
                    try:
                        frame = json.loads(data.decode("utf-8"))
                        if frame.get("model") not in ("mediapipe_blazepose", "rtmw3d"):
                            malformed += 1
                        else:
                            packets += 1
                            joints = frame.get("joints") or []
                            roles = {joint.get("role"): joint for joint in joints}
                            hip = roles.get("hips", {}).get("position")
                            head = roles.get("head", {}).get("position")
                            finite = all(
                                isinstance(value, (int, float)) and math.isfinite(value)
                                for joint in joints for value in (joint.get("position") or [])
                            )
                            if frame.get("skeleton_ok") and finite:
                                tracked += 1
                            if (roles.get("left_thumb_tip", {}).get("tracking_state") == "tracked"
                                    and roles.get("right_thumb_tip", {}).get("tracking_state") == "tracked"):
                                both_hands += 1
                            if frame.get("inference_time_ms") is not None:
                                infer_ms.append(float(frame["inference_time_ms"]))
                            if packets == 1 and hip is not None and head is not None:
                                print(f"First pose vertical delta (head - hips): {head[1] - hip[1]:.3f} m")
                    except (UnicodeDecodeError, json.JSONDecodeError, TypeError, ValueError):
                        malformed += 1

                now = time.monotonic()
                while not output.empty():
                    line = output.get_nowait()
                    if line.startswith(("ERROR:", "WARN:", "INFO: MediaPipe models ready",
                                        "INFO: video looped", "STATUS:")):
                        print(line)
                if now - last_report >= 30.0:
                    print(f"Progress: {now - started:.0f}s, {packets} packets, {tracked} tracked poses")
                    last_report = now
        finally:
            if process.poll() is None:
                process.terminate()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()

    elapsed = time.monotonic() - started
    print(f"Results: {packets} packets, {tracked} tracked poses ({tracked / max(1, packets):.1%}), "
          f"both hands {both_hands}, malformed {malformed}, {elapsed:.1f}s elapsed")
    if infer_ms:
        average = sum(infer_ms) / len(infer_ms)
        print(f"Inference: mean {average:.1f} ms, p95 {sorted(infer_ms)[int(len(infer_ms) * 0.95)]:.1f} ms")
    if packets == 0 or tracked == 0 or malformed:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
