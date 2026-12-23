"""Local, deterministic observation replay (never opens a camera/socket). See docs/full-body-check.md."""
import argparse
import json
import math
import random
import statistics
import sys
import time
from contextlib import ExitStack
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "GemXSidecar"))
from fbt_pose import TemporalPoseSolver
from fbt_pipeline import estimate, VideoLookahead


def arm(t):
    # Known, smooth motion at 0.8 Hz after a two-second resting interval.
    a = (1 - math.cos(2*math.pi*.8*max(0., t-2))) * .69
    c, s = math.cos(a), math.sin(a)
    return {name: (.21 + c*x+s*y, -.51 - s*x+c*y, z)
            for name,x,y,z in (("left_upper_arm",.17,.20,-.07),("left_lower_arm",.32,.35,-.21))}


def fixture():
    rng = random.Random(1729)
    t = 0.
    for i in range(240):
        points = {"hips":(0,0,0), "head":(0,-.74,-.05),"neck":(0,-.56,0),"spine":(0,-.17,0),
                  "chest":(0,-.34,0),"upper_chest":(0,-.51,0)}
        for side,sgn in (("left",1),("right",-1)):
            for name,x,y,z in (("upper_leg",.105,0,0),("lower_leg",.115,.42,-.055),
                               ("foot",.115,.85,0),("toes",.115,.88,-.13),("shoulder",.21,-.51,0),
                               ("upper_arm",.38,-.31,-.07),("lower_arm",.53,-.16,-.21)):
                points[side+"_"+name] = (sgn*x,y,z)
        points.update(arm(t))
        joints = []
        for role,p in points.items():
            if role in ("left_lower_arm","left_upper_arm") and 99 <= i < 105: continue
            if role == "left_foot" and 145 <= i < 168: continue
            sigma = .004 if role in ("left_lower_arm","right_foot") else .002
            q = [v+rng.gauss(0, sigma*(1.8 if d==2 else 1)) for d,v in enumerate(p)]
            if role == "left_lower_arm" and i in (87,174): q[2] += .93
            if role == "left_upper_arm" and 180 <= i < 190: q[2] += .24
            joints.append({"role":role,"name":role,"position":q,"pixel":[320+250*q[0],210+250*q[1]],
                           "confidence":.89,"confidence_xy":.92,
                           "confidence_z":.04 if (role=="left_upper_arm" and 180<=i<190) else .80,
                           "rotation":[0,0,0,1],"tracking_state":"tracked"})
        yield {"version":1,"frame_id":i+1,"timestamp_ns":str(round(t*1e9)),"input_width":640,
               "input_height":480,"model":"rtmw3d","skeleton_ok":True,"joints":joints}
        t += (1/30)*(1+.24*math.sin(i*2.37))


def raw_input(path):
    with open(path,encoding="utf-8") as stream:
        for line in stream:
            if not line.strip(): continue
            f = json.loads(line)
            if "raw_joints" in f:
                f["joints"] = f.pop("raw_joints")
                f["skeleton_ok"] = f.pop("raw_skeleton_ok")
                for key in ("pose_solver","left_foot_contact","right_foot_contact"):
                    f.pop(key,None)
            elif f.get("pose_solver"):
                raise ValueError("Corrected-only packet: capture with --record-observations or --export-jsonl")
            if f.get("version") != 1 or f.get("model") not in ("rtmw3d","mediapipe_blazepose"):
                raise ValueError("Expected a v1 RTMW3D/MediaPipe observation")
            yield f


def percentile(values,p):
    return round(sorted(values)[max(0, math.ceil(len(values)*p)-1)],3) if values else None


class Metrics:
    """Fixture-only labels: do not call natural motion 'jitter' or a swinging foot 'slip'."""
    def __init__(self):
        self.static=[]; self.length=[]; self.foot=[]; self.omega=[]; self.cost=[]
        self.reacq=[]; self.reacq_step=[]; self.fit=[]; self.valid=0; self.wrists=0; self.prev=None

    def add(self,f,synthetic):
        self.valid += bool(f["skeleton_ok"])
        p = {j["role"]:j["position"] for j in f["joints"] if j["tracking_state"] in ("tracked","inferred")}
        t = int(f["timestamp_ns"])*1e-9
        e,w,b = (p.get(x) for x in ("left_upper_arm","left_lower_arm","left_shoulder"))
        self.wrists += w is not None
        angle = None
        if b and e and w:
            self.length.append(math.dist(e,w)*1000)
            u,v = [i-j for i,j in zip(e,b)], [i-j for i,j in zip(w,e)]
            L=math.hypot(*u)*math.hypot(*v)
            if L>1e-8: angle=math.degrees(math.acos(max(-1.,min(1.,sum(i*j for i,j in zip(u,v))/L))))
        if angle is not None and self.prev and self.prev[1] is not None and 0<t-self.prev[0]<.2:
            self.omega.append(abs(angle-self.prev[1])/(t-self.prev[0]))
        if synthetic:
            if w and .3<t<1.9: self.static.append(w)
            if w and 2.5<t<7.5: self.fit.append((t,w))
            if w and f["frame_id"]==106:
                self.reacq.append(1000*math.dist(w,arm(t)["left_lower_arm"]))
                if self.prev is not None and self.prev[2] is not None:
                    self.reacq_step.append(1000*math.dist(w,self.prev[2]))
            if .35<t and "right_foot" in p: self.foot.append(p["right_foot"])
        self.prev=(t,angle,w)

    @staticmethod
    def spread(points,dimensions):
        if not points: return None
        return round(1000*math.sqrt(sum(statistics.pvariance(p[i] for p in points) for i in dimensions)),3)

    def report(self,synthetic):
        r={"skeleton_frames":self.valid, "wrist_frames":self.wrists,
           "left_forearm_sd_mm": round(statistics.pstdev(self.length),3) if self.length else None,
           "elbow_speed_p95_deg_s":percentile(self.omega,.95)}
        if self.cost: r["solver_p95_ms"]=percentile(self.cost,.95)
        if synthetic:
            # Fit the known reference on capture time; this is not camera-to-display latency.
            lags=range(-60,201,5)
            lag=min(lags,key=lambda ms:sum(math.dist(w,arm(t-ms*.001)["left_lower_arm"])**2 for t,w in self.fit)) if self.fit else None
            r.update(rest_wrist_rms_mm=self.spread(self.static,range(3)),
                     planted_foot_xz_rms_mm=self.spread(self.foot,(0,2)),
                     first_reacquired_wrist_error_mm=percentile(self.reacq,1),
                     first_reacquired_wrist_step_mm=percentile(self.reacq_step,1),
                     motion_phase_lag_ms=lag)
        return r


def run(output,frames,synthetic):
    output.mkdir(exist_ok=False, parents=True)
    names=("baseline","live","offline")
    stats={n:Metrics() for n in names}
    solvers={}; ahead=None; count=0; previous=None
    with ExitStack() as stack:
        streams={n:stack.enter_context((output/(n+".jsonl")).open("x",encoding="utf-8")) for n in names}
        def emit(n,raw,joints=None):
            if n == "baseline": packet=raw
            else:
                start=time.perf_counter(); packet=estimate(solvers[n],raw,joints)
                stats[n].cost.append((time.perf_counter()-start)*1000)
            stats[n].add(packet,synthetic)
            streams[n].write(json.dumps(packet,separators=(",",":"),allow_nan=False)+"\n")
        for f in frames:
            key=(f["model"],f["input_width"],f["input_height"])
            ts=int(f["timestamp_ns"])
            if previous and ts<=previous[1]:
                raise ValueError("Split captures with restarts/non-monotonic timestamps into separate clips")
            if not previous or key!=previous[0] or ts-previous[1]>1_000_000_000:
                if ahead:
                    for r,j in ahead.finish(): emit("offline",r,j)
                solvers={n:TemporalPoseSolver() for n in ("live","offline")}; ahead=VideoLookahead()
            emit("baseline",f); emit("live",f)
            for r,j in ahead.push(f): emit("offline",r,j)
            count+=1; previous=(key,ts)
        if ahead:
            for r,j in ahead.finish(): emit("offline",r,j)
    if not count: raise ValueError("No observation frames")
    report={"frames":count,"synthetic":synthetic,**{n:s.report(synthetic) for n,s in stats.items()}}
    (output/"metrics.json").write_text(json.dumps(report,indent=2)+"\n",encoding="utf-8")
    return report


if __name__=="__main__":
    arg=argparse.ArgumentParser(description=__doc__)
    sel=arg.add_mutually_exclusive_group(required=True)
    sel.add_argument("--synthetic",action="store_true"); sel.add_argument("--input",type=Path)
    arg.add_argument("--out",required=True,type=Path,help="A new local directory")
    a=arg.parse_args()
    print(json.dumps(run(a.out,fixture() if a.synthetic else raw_input(a.input),a.synthetic),indent=2))
