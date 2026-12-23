"""Synthetic subject in camera metres; exercise the public solver, not the filters alone."""
from copy import deepcopy
from math import acos, cos, dist, isfinite, sin
from pathlib import Path
from statistics import pstdev
from random import Random
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from fbt_pose import TemporalPoseSolver


def subject(changes=None, missing=(), root=(0.,0.), noise=None):
    pts = {'head': (0,-.68,-.03), 'neck': (0,-.56,0)}
    for s, k in (('left',1.),('right',-1.)):
        for role, p in {'shoulder':(.19,-.49,0), 'upper_arm':(.245,-.19,.08),
                        'lower_arm':(.25,.025,-.055), 'upper_leg':(.135,0,0),
                        'lower_leg':(.141,.409,-.072), 'foot':(.143,.805,0),
                        'toes':(.147,.843,-.135)}.items():
            pts[s+'_'+role] = (k*p[0],p[1],p[2])
    pts.update(changes or {})
    result = []
    for role,(x,y,z) in pts.items():
        if role in missing:
            continue
        if noise:
            dx,dy,dz = noise(role)
            x,y,z = x+dx,y+dy,z+dz
        result.append(dict(role=role, position=[x,y,z], confidence=.95,
                           confidence_xy=.95, confidence_z=.95, tracking_state='tracked',
                           pixel=[360+(x+root[0])*280,180+(y+root[1])*280]))
    return result


def roles(joints):
    return {j['role']: j for j in joints}


def p(s, r):
    return s[r]['position']


class TemporalPoseTests(unittest.TestCase):
    def test_plant_and_release_are_independent_in_translating_pelvis_frame(self):
        solver = TemporalPoseSolver()
        for i in range(15):
            frame = roles(solver.update(subject(),i/30))
        self.assertEqual(solver.contacts, {'left':True,'right':True})
        first = p(frame,'left_foot')
        for i in range(15,34):
            dx = (i-15)*.006
            raw = subject(changes={'left_foot':(.143-dx,.805,0),
                                   'left_lower_leg':(.141-dx*.44,.405,-.072),
                                   'right_foot':(-.143,.61,-.19)},root=(dx,0))
            frame = roles(solver.update(raw,i/30))
        self.assertTrue(solver.contacts['left'])
        self.assertFalse(solver.contacts['right'])
        foot = p(frame,'left_foot')
        self.assertLess(dist((foot[0]+dx,foot[1],foot[2]),first),.018)
        self.assertLess(foot[0],first[0]-.085)

    def test_subject_lengths_preserved_while_knee_drives_hidden_swing_ankle(self):
        solver = TemporalPoseSolver()
        changes = {'left_foot':(.143,.615,-.14)}
        for i in range(8):
            initial = roles(solver.update(subject(changes=changes),i/30))
        self.assertFalse(solver.contacts['left'])
        side = ['left_upper_leg','left_lower_leg','left_foot']
        lengths = [dist(p(initial,side[i]),p(initial,side[i+1])) for i in range(2)]
        for i in range(8,40):
            x = min(.13, (i-8)*.012)
            changes = {'left_lower_leg': (.141+x,.395,-.082)}
            output = roles(solver.update(subject(changes,missing=['left_foot']),i/30))
            for j in range(2):
                self.assertAlmostEqual(dist(p(output,side[j]),p(output,side[j+1])),lengths[j],delta=.008)
        self.assertGreater(p(output,'left_lower_leg')[0],p(initial,'left_lower_leg')[0]+.065)
        self.assertGreater(p(output,'left_foot')[0],p(initial,'left_foot')[0]+.055)
        self.assertTrue(output['left_foot']['pose_fallback'])
        self.assertFalse(output['left_lower_leg']['pose_fallback'])
        self.assertNotIn('pixel',output['left_foot'])
        self.assertEqual(output['left_foot']['tracking_state'],'inferred')
        self.assertTrue(solver.contacts['right'])

    def test_depth_only_outlier_does_not_remove_observed_xy_or_shift_bind_length(self):
        solver = TemporalPoseSolver()
        first = roles(solver.update(subject(),0))
        for i in range(1,15):
            raw = subject({'left_lower_arm':(.25+i*.006,.025,1.43)})
            w = roles(raw)['left_lower_arm']
            w.update(confidence=.0,confidence_z=0.,tracking_state='lost')
            output = roles(solver.update(raw,i/30))
        self.assertGreater(p(output,'left_lower_arm')[0],p(first,'left_lower_arm')[0]+.043)
        self.assertLess(abs(p(output,'left_lower_arm')[2]-p(first,'left_lower_arm')[2]),.035)
        self.assertGreater(output['left_lower_arm']['confidence'], .25)
        self.assertEqual(output['left_lower_arm']['confidence_z'],0.)
        self.assertEqual(p(output,'left_hand'),p(output,'left_lower_arm'))

    def test_dropout_reacquisition_and_timestamp_discontinuity(self):
        solver = TemporalPoseSolver()
        raw = subject()
        saved = deepcopy(raw)
        initial = roles(solver.update(raw,0.))
        self.assertEqual(raw,saved)
        for i in range(1,14):
            solver.update(subject(),i/60)
        last = roles(solver.update(subject({'left_lower_arm':(-.8,.5,.65)}),14/60))
        self.assertLess(dist(p(last,'left_lower_arm'),p(initial,'left_lower_arm')),.03)
        self.assertNotIn('pixel',last['left_lower_arm'])
        for i in range(15,50):
            before = last
            last = roles(solver.update(subject(missing=['left_lower_arm','left_upper_arm']),i/60))
        for i in range(50,77):
            before = last
            last = roles(solver.update(subject({'left_lower_arm':(.48,-.36,-.16)}),i/60))
            self.assertLess(dist(p(last,'left_lower_arm'),p(before,'left_lower_arm')),.12)
        self.assertLess(dist(p(last,'left_lower_arm'),(.48,-.36,-.16)),.07)
        # Whole-body loss expires. Do not animate a phantom body indefinitely.
        for i in range(77,117):
            solver.update([],i/60)
        self.assertFalse(solver.has_pose)
        self.assertEqual(solver.contacts,{'left':False,'right':False})
        self.assertEqual(solver.update([],0),[])
        self.assertTrue(roles(solver.update(subject(),.02)))

    def test_static_straight_arm_noise_suppressed_without_an_elbow_flip(self):
        solver = TemporalPoseSolver()
        raw_z,solved_z = [],[]
        for i in range(80):
            z = (-1)**i*.011
            raw = subject({'left_upper_arm':(.474,-.490,z),
                           'left_lower_arm':(.750,-.490,-z*.5)})
            solved = roles(solver.update(raw,i/30))
            if i>10:
                raw_z.append(z)
                solved_z.append(p(solved,'left_upper_arm')[2])
        self.assertLess(pstdev(solved_z),.55*pstdev(raw_z))
        self.assertLess(max(abs(b-a) for a,b in zip(solved_z,solved_z[1:])),.012)

    def test_step_tracks_across_capture_rates_and_preserves_finger_offsets(self):
        points = {}
        for fps in (15,30,60):
            solver = TemporalPoseSolver()
            for i in range(fps+1):
                t = i/fps
                x = .25+min(.18,max(0.,t-.30)*.6)
                raw = subject({'left_lower_arm':(x,.025,-.055)})
                raw += [dict(role='left_index_tip',position=[x,.025,-.12],confidence=.92)]
                output = roles(solver.update(raw,t))
                if i == round(.60*fps):
                    points[fps] = p(output,'left_lower_arm')[0]
                self.assertAlmostEqual(p(output,'left_index_tip')[2]-p(output,'left_hand')[2],-.065)
        self.assertLess(max(points.values())-min(points.values()),.036)
        self.assertGreater(min(points.values()),.375)

    def test_sustained_waist_up_preserves_arms_without_inventing_ground_contacts(self):
        solver = TemporalPoseSolver()
        hidden = [s+'_'+r for s in ('left','right') for r in ('upper_leg','lower_leg','foot','toes')]
        for i in range(60):
            raw = subject({'left_lower_arm': (.25+.002*i,.025,-.055)}, missing=hidden)
            # Simulate source hip-relative gauge wandering when both hips are lost.
            for j in raw:
                j['position'][0] += .006*i
            output = roles(solver.update(raw,i/30))
            self.assertTrue(solver.has_pose)
            self.assertEqual(solver.contacts,{'left':False,'right':False})
        self.assertGreater(p(output,'left_lower_arm')[0],.32)
        self.assertLess(abs(p(output,'hips')[0]),.02)
        self.assertTrue(output['left_foot']['pose_fallback'])
        self.assertNotIn('pixel',output['hips'])

    def test_fast_swing_near_extension_does_not_amplify_hinge_speed(self):
        # The lever swings, but its slight elbow bend is constant. Fitting a
        # rigid-length chain to noisy endpoint distance alone amplifies wrist
        # noise into enormous changes of elbow flex, especially near extension.
        rng = Random(224)
        solver = TemporalPoseSolver()
        series = [[],[]]
        for i in range(150):
            t = i/40.
            angle = .85*sin(5.3*t)
            c,s = cos(angle),sin(angle)
            def tip(y,z):
                return (.19+y*s,-.49+y*c,z)
            raw = subject({'left_upper_arm':tip(.29,.008),'left_lower_arm':tip(.54,-.047)},
                          noise=lambda role: tuple(rng.gauss(0,.003) for _ in range(3)))
            for points,angles in zip((roles(raw),roles(solver.update(raw,t))),series):
                b,e,w = (p(points,'left_'+k) for k in ('shoulder','upper_arm','lower_arm'))
                u = [a-b for a,b in zip(e,b)]
                v = [a-b for a,b in zip(w,e)]
                angles.append(acos(max(-1., min(1.,sum(a*b for a,b in zip(u,v))/(dist(b,e)*dist(e,w))))))
        def p95_speed(values):
            return sorted(abs(a-b)*40 for a,b in zip(values[10:],values[11:]))[-8]
        self.assertLess(p95_speed(series[1]), .70*p95_speed(series[0]))

    def test_slow_deliberate_reach_is_not_stuck_inside_a_noise_deadband(self):
        solver = TemporalPoseSolver()
        rng = Random(917)
        fps = 50
        estimates = []
        for i in range(3*fps):
            t = i/fps
            # Achievable rigid arm rotating at just 0.09 rad/s, about 4 cm/s
            # perpendicular to gravity. Per-frame displacement is below noise.
            a = max(0.,t-1.)*.09
            def turn(z,y,x):
                return (.19+x*cos(a)+y*sin(a), -.49+y*cos(a)-x*sin(a), z)
            raw = subject({'left_upper_arm':turn(.08,.30,.055),'left_lower_arm':turn(-.055,.515,.06)},
                          noise=lambda role: (rng.gauss(0,.0018),rng.gauss(0,.0018),rng.gauss(0,.003)))
            out = roles(solver.update(raw,t))
            estimates.append(p(out,'left_lower_arm')[0])
        self.assertGreater(estimates[-1]-estimates[fps],.078)
        self.assertLess(abs(estimates[-1]-turn(-.055,.515,.06)[0]),.014)
        self.assertGreater(estimates[round(1.25*fps)]-estimates[fps],.003)

    def test_hold_before_first_observation_no_nonfinite_or_person_from_isolated_joint(self):
        solver = TemporalPoseSolver()
        self.assertEqual(solver.update([dict(role='left_hand',position=[2,3,4],confidence=1)],0),[])
        data = subject()
        roles(data)['left_foot']['position'][1]=float('nan')
        roles(data)['left_lower_arm']['position'][2]=1.e250
        roles(data)['right_lower_arm']['position'][2]=float('nan')
        frame = roles(solver.update(data,.03))
        for wrist in ('left_lower_arm','right_lower_arm'):
            self.assertEqual(frame[wrist]['tracking_state'],'tracked')
            self.assertEqual(frame[wrist]['confidence_z'],0.)
            self.assertGreater(frame[wrist]['confidence_xy'],.5)
        self.assertFalse(solver.contacts['left'])
        self.assertTrue(all(all(isfinite(x) for x in j['position']) for j in frame.values()))
        self.assertTrue(frame['left_foot']['pose_fallback'])


if __name__ == '__main__':
    unittest.main()
