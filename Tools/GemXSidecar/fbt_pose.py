"""Causal human pose in sidecar camera coordinates (metres, +Y down).

The observation engines supply hip-relative positions, not the camera-space
translation of a person. The weak-perspective image torso supplies a measured
XY root displacement for contact tests; absolute depth/floor are unobservable.
No avatar proportions, transforms or Unity frame timing enter this solver.
"""
from collections import deque
from math import acos, atan2, cos, exp, hypot, isfinite, pi, sin, sqrt
from statistics import median

_ZERO = (0., 0., 0.)
_DOWN = (0., 1., 0.)
_FORWARD = (0., 0., -1.)
_SIDES = ('left', 'right')
_TORSO = ('left_shoulder', 'right_shoulder', 'left_upper_leg', 'right_upper_leg')
_CHAINS = {'arm': ('shoulder', 'upper_arm', 'lower_arm'),
           'leg': ('upper_leg', 'lower_leg', 'foot')}
_BODY = (*_TORSO, 'head', 'neck',
         *(side + '_' + part for side in _SIDES for part in
           ('upper_arm', 'lower_arm', 'lower_leg', 'foot', 'toes')))
_IDENTITY = [0., 0., 0., 1.]


def _add(a, b):
    return (a[0]+b[0], a[1]+b[1], a[2]+b[2])


def _sub(a, b):
    return (a[0]-b[0], a[1]-b[1], a[2]-b[2])


def _mul(a, k):
    return (a[0]*k, a[1]*k, a[2]*k)


def _dot(a, b):
    return a[0]*b[0] + a[1]*b[1] + a[2]*b[2]


def _cross(a, b):
    return (a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0])


def _norm(v):
    return sqrt(_dot(v, v))


def _unit(v, fallback):
    n = _norm(v)
    return _mul(v, 1/n) if n > 1e-8 else fallback


def _clip(v, lo, hi):
    return min(hi, max(lo, v))


def _bound(v, radius):
    n = _norm(v)
    return _mul(v, radius/n) if n > radius else v


def _mix(a, b, weight):
    return _add(a, _mul(_sub(b, a), weight))


def _project(v, axis):
    return _sub(v, _mul(axis, _dot(axis, v)))


def _gain(rate, dt):
    return 1. - exp(-rate*dt)


def _values(value, n):
    try:
        vec = tuple(float(x) for x in value)
    except (TypeError, ValueError, OverflowError):
        return None
    return vec if len(vec) == n and all(isfinite(x) for x in vec) else None


def _confidence(joint, key):
    value = joint.get(key, joint.get('confidence', 0.))
    return _clip(value, 0., 1.) if isinstance(value, (float, int)) and isfinite(value) else 0.


def _observed_distance(a, b, depth_weight):
    delta = _sub(a, b)
    # An untrusted Z must not veto otherwise coherent image geometry at startup.
    return _norm(delta) if depth_weight >= .25 else hypot(delta[0], delta[1])


class _Point:
    """Anisotropic adaptive update; prediction is bounded during occlusion.

    Innovation tests in the image plane and depth are independent. An outlier
    cannot teach the velocity or length model. Two consistent samples can
    introduce a fast new action, with a speed-limited catch-up.
    """
    def __init__(self, p, score, now):
        self.pos = p
        self.vel = self.acc = _ZERO
        self.seen = now
        self.score = score
        self.pending = [None, None]
        self.catch_up_until = -1e9
        self.history = [deque(maxlen=28) for _ in range(3)]
        self.ballistic = [None,None,None]
        self.noise = [.003,.003,.006]
        self.trend = [0.,0.,0.]

    @staticmethod
    def _coast_model(history):
        # Fit a quadratic only at the onset of loss, on real capture times.
        # This can continue a decelerating/reversing gesture; blindly coasting
        # at the old (lagged) filtered velocity predicts the wrong direction.
        if len(history) < 4:
            return None
        t0 = history[-1][0]
        samples = [(t-t0,p) for t,p in history if t0-t <= .19]
        if len(samples)<4 or -samples[0][0]<.085:
            return None
        span = -samples[0][0]
        xs = [t/span for t,_ in samples]
        ys = [v for _,v in samples]
        if max(ys)-min(ys) < .024:
            return None  # never amplify resting noise as acceleration
        n = len(xs)
        mx, mxx, my = sum(xs)/n, sum(x*x for x in xs)/n, sum(ys)/n
        a = b = c = d = e = 0.
        for x,y in zip(xs,ys):
            l,q,v = x-mx,x*x-mxx,y-my
            a += l*l
            b += l*q
            c += q*q
            d += l*v
            e += q*v
        det = a*c-b*b
        if det<1e-8:
            return None
        l,q = (c*d-b*e)/det,(a*e-b*d)/det
        origin = my-l*mx-q*mxx
        rms = sqrt(sum((origin+l*x+q*x*x-y)**2 for x,y in zip(xs,ys))/n)
        if rms>.012 or abs(origin-ys[-1])>.024:
            return None
        return t0,origin,_clip(l/span,-4.,4.),_clip(2.*q/(span*span),-12.,12.)

    def step(self, p, xy, z, now, dt, torso, chain_confirmed=False):
        age = now - self.seen
        previous = self.pos
        # Do not integrate the velocity estimate of a stationary, noisy joint
        # as if it were intentional motion (prediction would feed its own
        # jitter back into the next acceleration estimate).
        motion = _clip((_norm(self.vel)-.025)/.18,0.,1.)
        coast = exp(-max(0., age-.055)*15.)*(.10+.90*motion)
        self.pos = _add(previous, _mul(_add(_mul(self.vel, dt),
                                            _mul(self.acc, .5*dt*dt)), coast))
        innovation = _sub(p, self.pos) if p is not None else _ZERO
        accepted = [xy, z]
        for dim, distance in enumerate(((innovation[0]**2+innovation[1]**2)**.5, abs(innovation[2]))):
            if accepted[dim] <= .04 or p is None:
                accepted[dim] = 0.
                continue
            # Single-frame identity swaps/noise are common at self-occlusion.
            if not chain_confirmed and distance > (.12 if torso else .18) + dt*(2.5 if torso else 4.5):
                pending = self.pending[dim]
                self.pending[dim] = p
                diff = _sub(p, pending) if pending is not None else None
                same = diff is not None and ((diff[0]**2+diff[1]**2)**.5 if dim == 0
                                              else abs(diff[2])) < .07 + 3.*dt
                if not same:
                    accepted[dim] = 0.
            else:
                self.pending[dim] = None
        movement = []
        for i, d in enumerate(innovation):
            score = accepted[int(i == 2)]
            # Small resting residuals have low bandwidth; large coherent motion
            # is followed without waiting for a fixed sliding window.
            history = self.history[i]
            if score >= .35 and p is not None and len(history) >= 2:
                (t1,v1),(t2,v2) = history[-2],history[-1]
                if 0.005 < now-t2 < .12 and .005 < t2-t1 < .12:
                    ratio = _clip((now-t2)/(t2-t1),.3,3.)
                    # A constant-speed movement cancels from this irregular-
                    # time second difference; unlike raw frame motion, it
                    # mostly measures sensor noise. Bound transients at turns.
                    residual = abs(p[i]-v2-ratio*(v2-v1))
                    sigma = residual*1.2533/sqrt(1.+(1.+ratio)**2+ratio**2)
                    self.noise[i] += _gain(3.,dt)*(_clip(sigma,.001,.020)-self.noise[i])
            self.trend[i] += _gain(12.,dt)*((d if score>.1 else 0.)-self.trend[i])
            # Isolated noise has a low gain; persistent same-sign residuals
            # also raise it, so a slow reach isn't held inside a hard deadband.
            signal = max(abs(d)-3.0*self.noise[i], 1.55*(abs(self.trend[i])-1.15*self.noise[i]))
            rate = (2.0 + 72.*_clip(signal/.052,0.,1.)) * score**1.4
            limit = (3.4 if chain_confirmed else 2.4 if now < self.catch_up_until else (4. if torso else 7.))*dt
            movement.append(_clip(d*_gain(rate, dt), -limit, limit))
        self.pos = _add(self.pos, _bound(movement, (3.6 if chain_confirmed else 2.8 if now < self.catch_up_until else 7.)*dt))
        # Extrapolate only axes with a consistent recent trajectory. Integrate
        # for a bounded horizon; no acceleration can run away on long loss.
        values = list(self.pos)
        for i,score in enumerate((accepted[0],accepted[0],accepted[1])):
            history = self.history[i]
            if score >= .35 and p is not None:
                if history and now-history[-1][0]>.10:
                    history.clear()
                history.append((now,p[i]))
                self.ballistic[i] = None
            elif not torso and not score and history:
                if self.ballistic[i] is None:
                    self.ballistic[i] = self._coast_model(history) or ()
                if self.ballistic[i]:
                    t0,origin,v,a = self.ballistic[i]
                    elapsed = now-t0
                    horizon = min(.115,elapsed) + .080*(1.-exp(-max(0.,elapsed-.115)/.080))
                    values[i] = origin + v*horizon + .5*a*horizon*horizon
        self.pos = tuple(values)
        old_v = self.vel
        measured_v = _bound(_mul(_sub(self.pos, previous), 1/dt), 5.)
        self.vel = tuple((a + _gain(14.,dt)*(b-a)) if accepted[int(i == 2)] else a*exp(-11.*dt)
                         for i, (a,b) in enumerate(zip(self.vel, measured_v)))
        self.acc = _mix(self.acc, _bound(_mul(_sub(self.vel, old_v), 1/dt), 22.), _gain(8.,dt))
        if accepted[0] >= .14:
            self.seen, self.score = now, accepted[0]
        return accepted


class _Length:
    """Learn subject-specific segment lengths only from agreeing 3D evidence."""
    def __init__(self, default):
        self.value = default
        self.samples = deque(maxlen=17)

    def update(self, raw, torso, leg, dt):
        lo, hi = ((.40, 1.75) if leg else (.22, 1.50))
        if raw is None or not lo*torso < raw < hi*torso:
            return
        # No calibration pose needed. Median resists isolated mis-localization,
        # then slowly follow real scale changes rather than stretching a limb.
        self.samples.append(raw)
        if len(self.samples) == 1:
            self.value = raw
        else:
            self.value += _gain(1.2,dt)*_clip(median(self.samples)-self.value, -.045, .045)


class _Contact:
    def __init__(self):
        self.anchor = self.candidate = self.previous = None
        self.dwell = 0.
        self.seen = -1e9

    def update(self, measured, hip, reach, floor, now, dt):
        if measured is not None:
            self.seen = now
        if self.anchor is not None:
            # A planted ankle stays in the estimated camera XY world, not in
            # the translating pelvis frame. Lift, takeoff or unreachable hip
            # releases it. A raised *other* foot does not affect this anchor.
            release = (now-self.seen > .50 or _norm(_sub(hip, self.anchor)) > reach*1.085
                       or (measured is not None and
                           (_norm(_sub(measured, self.anchor)) > .068
                            or self.anchor[1]-measured[1] > .045)))
            if release:
                self.anchor = self.candidate = None
                self.dwell = 0.
        if self.anchor is None:
            near = (measured is not None and floor is not None
                    and abs(measured[1]-floor) < .060 and measured[1]-hip[1] > .40*reach)
            if not near:
                self.candidate, self.dwell = None, 0.
            elif self.candidate is None or _norm(_sub(measured, self.candidate)) > .024:
                self.candidate, self.dwell = measured, 0.
            elif self.previous is not None:
                # Tolerate centimetric jitter; do not plant during a slow walk.
                self.dwell += dt
                if self.dwell >= .115:
                    self.anchor = _mix(self.candidate, measured, .5)
        self.previous = measured
        return self.anchor


class _Chain:
    def __init__(self, leg, size):
        self.leg = leg
        self.lengths = [_Length(size*k) for k in ((.85,.82) if leg else (.59,.51))]
        self.previous = self.pole = self.flex = None

    def solve(self, base, middle, end, ages, scores, locked, lateral, forward, sign, dt, flex_observation):
        a, b = (s.value for s in self.lengths)
        down = _unit(_cross(lateral, forward), _DOWN)
        # +Y is image-down. lateral goes from anatomical right to left.
        # With a front-facing subject forward=-Z and lateral=+X.
        neutral_upper = _unit(_add(down, _mul(lateral, sign*(.07 if self.leg else .18))), _DOWN)
        neutral_lower = _unit(_add(down, _mul(forward, -.12 if self.leg else .25)), _DOWN)
        mu, ml = self.previous if self.previous else (neutral_upper, neutral_lower)
        # A hidden chain follows its moving parent. A visible knee/elbow still
        # controls a missing endpoint; do not freeze the entire limb.
        relax_m = _gain(3.5*_clip((ages[0]-.22)/.30,0.,1.),dt)
        relax_e = _gain(3.5*_clip((ages[1]-.22)/.30,0.,1.),dt)
        grace = .09 if self.leg else .235
        if middle is None or ages[0] > grace:
            middle = _add(base, _mul(_unit(_mix(mu,neutral_upper,relax_m),neutral_upper), a))
        if locked is not None:
            end = locked
        elif end is None or ages[1] > (.075 if self.leg else .235):
            end = _add(middle, _mul(_unit(_mix(ml,neutral_lower,relax_e),neutral_lower), b))
        diff = _sub(end, base)
        axis = _unit(diff, neutral_upper)
        # Anatomical knee hinge transported by torso lateral axis; remains
        # meaningful even when thigh points towards the camera. At a sideways
        # kick the hinge becomes ambiguous, so use the last stable bend plane.
        anatomical = _cross(axis,lateral) if self.leg else _project(_mul(forward,-1.),axis)
        prev = _project(self.pole,axis) if self.pole is not None else _ZERO
        fallback = _project(lateral, axis)
        if _norm(fallback) < .05:
            fallback = _project(down,axis)
        hinge = _norm(anatomical)
        ideal = _unit(anatomical, _unit(fallback, (1.,0.,0.)))
        pole = _unit(prev, ideal)
        candidate = _project(_sub(middle,base), axis)
        bend = _norm(candidate)/a
        if bend > .055 and scores[0] > .08:
            observed = _unit(candidate, pole)
            if self.leg and hinge > .45 and _dot(observed, ideal) < 0.:
                observed = _sub(observed, _mul(ideal, 2.*_dot(observed,ideal)))
            # Signed bounded rotation in the reach-normal plane cannot jump
            # through a singular (opposite poles) linear interpolation.
            turn = atan2(_dot(axis,_cross(pole,observed)), _clip(_dot(pole,observed),-1.,1.))
            w = _clip((bend-.055)/.21,0.,1.) * scores[0]
            rate = 5. + 52.*_clip((abs(turn)-.05)/.55,0.,1.)
            step = _clip(turn*w*_gain(rate,dt), -10.*dt,10.*dt) if self.pole is not None else turn*w
            pole = _add(_mul(pole,cos(step)), _mul(_cross(axis,pole),sin(step)))
        if self.leg and hinge > .45 and _dot(pole,ideal) < 0.:
            pole = _sub(pole,_mul(ideal,2.*_dot(pole,ideal)))
        # Elbow 0..160 degrees flexion, knee 0..155. Keep a tiny epsilon
        # below extension, preserving an observable plane without visible bend.
        flex = (155. if self.leg else 160.) * pi/180.
        reach = _clip(_norm(diff), sqrt(a*a+b*b+2*a*b*cos(flex)), (a+b)*(1.-1e-6))
        radial_flex = acos(_clip((reach*reach-a*a-b*b)/(2.*a*b),-1.,1.))
        # Endpoint distance is a particularly ill-conditioned estimate of
        # elbow angle at extension. Estimate the hinge angle explicitly from
        # *both* observed segment directions, then fit the endpoint subject
        # to this angular state. Do not convert wrist jitter to a large bend.
        if locked is None:
            target = radial_flex if flex_observation is None else flex_observation
            if self.flex is None:
                self.flex = target
            else:
                delta = target - self.flex
                rate = 3.8 + 46.*_clip((abs(delta)-.06)/.47,0.,1.)
                if flex_observation is None:
                    # Use reachability when the elbow is hidden, without
                    # treating unobserved depth as a measured flexion angle.
                    rate = 5. + 10.*min(1.,abs(delta)/.8)
                self.flex += _clip(_gain(rate,dt)*delta, -9.*dt,9.*dt)
            self.flex = _clip(self.flex,.002,flex)
            reach = sqrt(a*a+b*b+2.*a*b*cos(self.flex))
        else:
            self.flex = radial_flex
        along = (a*a+reach*reach-b*b)/(2.*reach)
        mid = _add(base, _add(_mul(axis,along),_mul(pole,sqrt(max(0.,a*a-along*along)))))
        tip = _add(base,_mul(axis,reach))
        self.previous = (_unit(_sub(mid,base),mu), _unit(_sub(tip,mid),ml))
        self.pole = pole
        return mid, tip


class TemporalPoseSolver:
    """One instance per capture stream. Input times are seconds, not packet arrival time."""
    def __init__(self):
        self.has_pose = False
        self.contacts = dict.fromkeys(_SIDES, False)
        self._points = {}
        self._chains = {}
        self._feet = {s: _Contact() for s in _SIDES}
        self._time = self._floor = self._scale = self._hip_pixel = None
        self._root = _ZERO
        self._torso_seen = -1e9
        self._size = .50
        self._down = _DOWN
        self._lateral, self._forward = (1.,0.,0.), _FORWARD
        self._last = []

    def _projection(self, observed, dt):
        # The relative 3D estimates and source pixels share the (right,down)
        # image axes. Robust torso-only scale; never use an occluded ankle to
        # estimate camera translation. Depth translation cannot be recovered.
        candidates = []
        for i, j in ((0,2),(1,3),(0,1),(2,3)):
            a, b = observed.get(_TORSO[i]), observed.get(_TORSO[j])
            if not a or not b or min(a[1],b[1]) < .32 or a[3] is None or b[3] is None:
                continue
            dx,dy = a[3][0]-b[3][0],a[3][1]-b[3][1]
            screen2 = dx*dx+dy*dy
            if screen2 < 64.:
                continue
            metric = _sub(a[0],b[0])
            scale = (metric[0]*dx+metric[1]*dy)/screen2
            if .00005 < scale < .045:
                candidates.append(scale)
        if candidates:
            scale = median(candidates)
            self._scale = scale if self._scale is None else self._scale + _gain(5.,dt)*(scale-self._scale)
        hips = [observed.get(name) for name in _TORSO[2:]]
        pixel = None
        if all(j is not None and j[3] is not None and j[1] >= .27 for j in hips):
            pixel = tuple((a+b)*.5 for a,b in zip(hips[0][3],hips[1][3]))
        if pixel is not None and self._hip_pixel is not None and self._scale is not None:
            dx,dy = pixel[0]-self._hip_pixel[0],pixel[1]-self._hip_pixel[1]
            delta = (dx*self._scale,dy*self._scale,0.)
            if _norm(delta) < .10 + 3.*dt:
                self._root = _add(self._root,delta)
            else:
                # A camera cut/identity change invalidates image-space contacts.
                self._feet = {s:_Contact() for s in _SIDES}
                self._floor = None
        self._hip_pixel = pixel
        return pixel

    def _output(self, role, position, src, observed, accepted, inferred_conf=.52):
        item = dict(src.get(role,{}))
        item.update(name=item.get('name',role), role=role, position=list(position))
        if not item.get('rotation'):
            item['rotation'] = list(_IDENTITY)
        xy, z = accepted.get(role,(0.,0.))
        record = observed.get(role)
        item['confidence_xy'] = record[1] if record else 0.
        item['confidence_z'] = record[2] if record else 0.
        item['tracking_state'] = 'tracked' if xy >= .25 else 'inferred'
        item['confidence'] = (max(.25, .73*xy+.27*z) if xy >= .25 else inferred_conf)
        if not record or record[3] is None or xy < .14:
            item.pop('pixel',None)
        return item

    def update(self, joints, capture_seconds):
        """Return solved role dictionaries without modifying the observation list.

        Raw pixels/axis confidences remain measurements, not hallucinated model
        output. 'inferred' denotes an estimated usable joint; fingers are never
        synthesized. After whole-body loss, has_pose becomes False.
        """
        now = float(capture_seconds)
        if not isfinite(now):
            raise ValueError('capture timestamp must be finite')
        if self._time is not None:
            if now == self._time:
                return self._last
            if now < self._time or now-self._time > .75:
                self.__init__()  # seek, camera restart or a discontinuous capture
        dt = 1/30. if self._time is None else _clip(now-self._time, .001,.20)
        self._time = now
        src = {j['role']:j for j in joints if isinstance(j,dict) and isinstance(j.get('role'),str)}
        observed = {}
        for role in _BODY:
            j = src.get(role,{})
            pos = j.get('position')
            if not isinstance(pos,(list,tuple)) or len(pos)!=3:
                continue
            planar,depth = _values(pos[:2],2),_values(pos[2:],1)
            xy, z = _confidence(j,'confidence_xy'), _confidence(j,'confidence_z')
            if planar is None or max(map(abs,planar))>2.6:
                planar,xy = (0.,0.),0.
            if depth is None or abs(depth[0])>2.6:
                depth,z = (0.,),0.
            pixel = _values(j.get('pixel'),2)
            if pixel is not None and max(map(abs,pixel))>100000.:
                pixel = None
            observed[role] = (planar+depth,xy,z,pixel)

        # Require separated upper and lower anchors to acquire a person. After
        # acquisition, a visible torso side can sustain partial occlusion, but
        # an isolated wrist/knee cannot keep a stale whole person alive.
        anchors = [observed.get(k) for k in _TORSO]
        visible = [j is not None and j[1] >= .25 for j in anchors]
        valid_pairs = [_observed_distance(a[0], b[0], min(a[2], b[2]))
                       for a in anchors[:2] for b in anchors[2:]
                       if a and b and min(a[1], b[1]) >= .25]
        torso_ok = any(.12 < d < 1.35 for d in valid_pairs)
        # A genuine waist-up capture can have *neither* hip on screen for
        # minutes. Two distinct shoulders plus a separated head or elbow are
        # enough for a coarse torso (never enough to plant an unseen ankle).
        waist_up = False
        if all(visible[:2]):
            centre = _mix(anchors[0][0], anchors[1][0], .5)
            center_z = min(anchors[0][2], anchors[1][2])
            width = _observed_distance(anchors[0][0], anchors[1][0], center_z)
            waist_up = (.08 < width < .75 and any(
                k in observed and observed[k][1] >= .28 and
                .055 < _observed_distance(observed[k][0], centre, min(center_z, observed[k][2])) < 1.
                for k in ('head','left_upper_arm','right_upper_arm')))
            if waist_up and not any(visible[2:]):
                # Some decoders subtract the coordinates of a missing hip.
                # In that unobservable gauge, retain the previous torso origin
                # instead of letting all world-space limbs jump together.
                prev = [self._points.get(k) for k in _TORSO[:2]]
                if all(prev):
                    target = _mix(prev[0].pos,prev[1].pos,.5)
                else:
                    self._size = _clip(1.29*width,.28,.72)
                    target = _mul(self._down,-self._size)
                offset = _sub(target,centre)
                if center_z < .25:
                    offset = (offset[0], offset[1], 0.)
                observed = {k:(_add(v[0],offset), *v[1:]) for k,v in observed.items()}
        if (torso_ok and (self.has_pose or all(visible))) or waist_up:
            self._torso_seen = now
            self.has_pose = True
        if now-self._torso_seen > .40:
            if self.has_pose:
                self.__init__()
                self._time = now
            self._last = []
            return self._last

        hip_pixel = self._projection(observed,dt)
        accepted = {}
        previous_pose = {j['role']: tuple(j['position']) for j in self._last}
        # A newly reappearing wrist alone could belong to someone else.
        # A complete chain whose segments agree with the learned lengths
        # supplies independent confirmation and needn't wait an extra frame.
        supported = set()
        for (side,kind),chain in self._chains.items():
            names = [side+'_'+s for s in _CHAINS[kind]]
            if all(k in observed and min(observed[k][1:3])>.48 for k in names):
                if all(abs(_norm(_sub(observed[x][0], observed[y][0]))-length.value) < .20*length.value
                       for x,y,length in zip(names,names[1:],chain.lengths)):
                    supported.update(names[1:])
        for role in _BODY:
            r = observed.get(role)
            p, xy, z, pixel = r if r else (None,0.,0.,None)
            if (p is not None and xy > .10 and pixel is not None and hip_pixel is not None
                    and self._scale is not None):
                # Image evidence also informs MediaPipe world estimates, but a
                # weak-perspective lift is not calibration. Reject inconsistent
                # projection instead of flattening foreshortened movements.
                hx = (pixel[0]-hip_pixel[0])*self._scale
                hy = (pixel[1]-hip_pixel[1])*self._scale
                if (hx-p[0])**2 + (hy-p[1])**2 < .12**2:
                    p = (p[0]+.22*(hx-p[0]),p[1]+.22*(hy-p[1]),p[2])
            if (role in previous_pose and xy > .14 and
                    (role not in self._points or now-self._points[role].seen > .11)):
                # Start reacquisition from what the viewer actually saw, not a
                # stale hidden measurement. The speed limit lasts across frames.
                if role not in self._points:
                    self._points[role] = _Point(previous_pose[role],0.,now-.3)
                point = self._points[role]
                point.pos, point.vel, point.acc = previous_pose[role], _ZERO, _ZERO
                point.catch_up_until = now+.16
            if role not in self._points:
                if p is None or xy < .15:
                    continue
                self._points[role] = _Point((p[0],p[1], p[2] if z >= .15 else 0.),xy,now)
                accepted[role] = (xy,z)
            else:
                point = self._points[role]
                accepted[role] = point.step(p,xy,z,now,dt,role in _TORSO,
                                            role in supported and now < point.catch_up_until)
        if waist_up and not all(visible[2:]):
            left, right = (self._points[k].pos for k in _TORSO[:2])
            span = _sub(left,right)
            virtual_centre = _add(_mix(left,right,.5), _mul(self._down,self._size))
            for i, sign in ((2,1.),(3,-1.)):
                if visible[i]:
                    continue
                other = 5-i
                proxy = (_add(self._points[_TORSO[other]].pos,_mul(span,sign*.71))
                         if visible[other] else _add(virtual_centre,_mul(span,sign*.355)))
                point = self._points.get(_TORSO[i])
                if point is None:
                    self._points[_TORSO[i]] = _Point(proxy,0.,now-1.)
                elif now-point.seen > .09:
                    point.pos = _mix(point.pos,proxy,_gain(12.,dt))
        pos = {k:v.pos for k,v in self._points.items()}
        if not all(k in pos for k in _TORSO):
            self.has_pose = False
            self._last = []
            return self._last
        shoulder = _mix(pos[_TORSO[0]],pos[_TORSO[1]],.5)
        hips = _mix(pos[_TORSO[2]],pos[_TORSO[3]],.5)
        up = _sub(shoulder,hips)
        self._size = _clip(_norm(up),.23,.90)
        if all(visible):
            self._down = _unit(_mul(up,-1.),self._down)
        lateral = _add(_sub(pos[_TORSO[0]],pos[_TORSO[1]]),_sub(pos[_TORSO[2]],pos[_TORSO[3]]))
        self._lateral = _unit(lateral,self._lateral)
        self._forward = _unit(_cross(self._lateral,up),self._forward)
        # Torso centers are derived from the *same* corrected body anchors,
        # not four independently lagged filters.
        pos.update(hips=hips,spine=_mix(hips,shoulder,.33),chest=_mix(hips,shoulder,.67),upper_chest=shoulder)
        for name, parts in (('hips',_TORSO[2:]),('upper_chest',_TORSO[:2]),('spine',_TORSO),('chest',_TORSO)):
            accepted[name] = tuple(min(accepted.get(p,(0.,0.))[i] for p in parts) for i in (0,1))
            j = src.get(name,{})
            observed[name] = (pos[name], *accepted[name], _values(j.get('pixel'),2))

        # Floor proxy in the image-stabilized frame. A lone raised foot cannot
        # create a floor. Lower (positive Y) visible ankles provide evidence.
        floor_samples = []
        for side in _SIDES:
            root,foot = side+'_upper_leg',side+'_foot'
            if (foot in pos and accepted.get(foot,(0.,))[0] >= .34
                    and pos[foot][1]-pos[root][1] > self._size*.94):
                floor_samples.append(pos[foot][1]+self._root[1])
        if floor_samples:
            low = max(floor_samples)
            if self._floor is None:
                self._floor = low
            else:
                self._floor += _gain(8. if low>self._floor else .35,dt)*_clip(low-self._floor,-.14,.14)

        for side, sign in (('left',1.),('right',-1.)):
            for kind, suffixes in _CHAINS.items():
                root,mid,end = [side+'_'+s for s in suffixes]
                chain = self._chains.get((side,kind))
                if chain is None:
                    chain = self._chains[(side,kind)] = _Chain(kind=='leg',self._size)
                for length, u, v in zip(chain.lengths,(root,mid),(mid,end)):
                    if min(*accepted.get(u,(0.,0.)),*accepted.get(v,(0.,0.))) >= .42:
                        length.update(_norm(_sub(observed[u][0],observed[v][0])),self._size,chain.leg,dt)
                a, b = (s.value for s in chain.lengths)
                lock = None
                if chain.leg:
                    contact = self._feet[side]
                    measured = None
                    if end in pos and accepted.get(end,(0.,))[0] >= .29:
                        measured = _add(pos[end],self._root)
                    anchor = contact.update(measured,_add(pos[root],self._root),a+b,self._floor,now,dt)
                    self.contacts[side] = anchor is not None
                    lock = _sub(anchor,self._root) if anchor is not None else None
                ages = [now-self._points[k].seen if k in self._points else 100. for k in (mid,end)]
                # Depth ambiguity makes the observed bend plane less reliable,
                # but strong XY can still contribute a visible lateral bend.
                weights = [(.55*x+.45*z) for x,z in (accepted.get(k,(0.,0.)) for k in (mid,end))]
                flex_obs = None
                if all(min(accepted.get(k,(0.,0.))) > .28 for k in (root,mid,end)):
                    u = _sub(observed[mid][0],observed[root][0])
                    v = _sub(observed[end][0],observed[mid][0])
                    if .62*a < _norm(u) < 1.45*a and .62*b < _norm(v) < 1.45*b:
                        flex_obs = acos(_clip(_dot(u,v)/(_norm(u)*_norm(v)),-1.,1.))
                pos[mid],pos[end] = chain.solve(pos[root],pos.get(mid),pos.get(end),ages,weights,
                                                lock,self._lateral,self._forward,sign,dt,flex_obs)
            foot,toe = side+'_foot',side+'_toes'
            if toe in pos and foot in self._points and now-self._points[toe].seen < .12:
                # A toe observation is relative to the ankle, not a new anchor.
                pos[toe] = _add(pos[foot],_bound(_sub(pos[toe],self._points[foot].pos),.30))
            else:
                pos.pop(toe,None)
            wrist,hand = side+'_lower_arm',side+'_hand'
            pos[hand],accepted[hand] = pos[wrist],accepted.get(wrist,(0.,0.))
            if wrist in observed:
                observed[hand] = observed[wrist]

        result = [self._output(k,p,src,observed,accepted) for k,p in pos.items()]
        for item in result:
            role = item['role']
            side = role.partition('_')[0]
            if side not in self._feet or role not in (side+'_lower_leg', side+'_foot'):
                continue
            knee, foot = self._points.get(side+'_lower_leg'), self._points.get(side+'_foot')
            no_foot = foot is None or now-foot.seen > .50
            no_knee = knee is None or now-knee.seen > .50
            # Never label an IK knee with a visible ankle as neutral fallback.
            item['pose_fallback'] = bool(not self.contacts[side] and no_foot
                                         and (role == side+'_foot' or no_knee))
        for role, j in src.items():
            if role in pos or role in _BODY:
                continue
            # Keep fine hand articulation rigidly attached to its corrected
            # wrist. Do not invent fingers from the inferred body pose.
            p = _values(j.get('position'),3)
            wrist = role.partition('_')[0]+'_lower_arm'
            if (p is not None and wrist in observed and accepted.get(wrist,(0.,))[0] >= .25
                    and role.startswith(('left_','right_')) and role.count('_') >= 2):
                raw_wrist = _values(src[wrist].get('position'),3)
                if raw_wrist is not None and _norm(_sub(p,raw_wrist)) < .42:
                    result.append(dict(j, position=list(_add(p,_sub(pos[wrist],raw_wrist)))))
        self._last = result
        return result
