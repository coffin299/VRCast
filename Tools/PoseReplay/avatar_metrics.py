"""Summarize FK trace CSVs after running ExportReplayAvatarTraces (see full-body-check.md)."""
import argparse
import csv
import json
import math
import statistics
from pathlib import Path


def trace_metrics(path, fixture):
    with path.open(encoding="utf-8-sig", newline="") as src:
        rows = [{k: float(v) for k,v in row.items()} for row in csv.DictReader(src)]
    ts = lambda r: r["timestamp_ns"]*1e-9
    speeds = [(abs(b["elbow_deg"]-a["elbow_deg"])/(ts(b)-ts(a)),
               b["upper_arm_delta_deg"]/(ts(b)-ts(a))) for a,b in zip(rows,rows[1:]) if ts(b)>ts(a)]
    def p95(axis):
        return round(sorted(v[axis] for v in speeds)[math.ceil(.95*len(speeds))-1],2) if speeds else None
    result={"frames":len(rows),"elbow_speed_p95_deg_s":p95(0),"upper_arm_speed_p95_deg_s":p95(1)}
    if fixture:
        def rms(points,keys):
            return round(1000*math.sqrt(sum(statistics.pvariance(p[k] for p in points) for k in keys)),2) if points else None
        result.update(rest_wrist_rms_mm=rms([r for r in rows if .35<ts(r)<1.9],["hand_x","hand_y","hand_z"]),
                      planted_foot_xz_rms_mm=rms([r for r in rows if ts(r)>.35],["foot_x","foot_z"]))
    return result


if __name__ == "__main__":
    ap=argparse.ArgumentParser(description=__doc__); ap.add_argument("directory",type=Path)
    directory=ap.parse_args().directory
    fixture=json.loads((directory/"metrics.json").read_text(encoding="utf-8"))["synthetic"]
    print(json.dumps({stage:trace_metrics(directory/(stage+".avatar.csv"),fixture)
                      for stage in ("baseline","live","offline")},indent=2))
