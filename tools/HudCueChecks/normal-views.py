"""Audit paired terrain depth, normals and final images at identical stereo poses."""
from pathlib import Path
import struct
import sys

import numpy as np
from PIL import Image


def capture(root, view, mode, eye):
    path = root / f'{view}-{mode}-{eye}.bin'
    with path.open('rb') as f:
        w, h = struct.unpack('<II', f.read(8))
    if w * h == 0 or path.stat().st_size != 8 + 20*w*h:
        raise ValueError(f'Invalid readback {path}')
    depth = np.memmap(path, '<f4', 'r', 8, (h,w))
    normal = np.memmap(path, '<f2', 'r', 8+4*w*h, (h,w,4))
    colour = np.memmap(path, '<f2', 'r', 8+12*w*h, (h,w,4))
    png, = root.glob(f'{view}-{mode}-eye{eye}-*.png')
    with Image.open(png) as im:
        final = np.asarray(im.convert('RGB'),dtype=np.int16)
    if final.std() < 1 or not np.isfinite(depth).all() or depth.min() == depth.max():
        raise ValueError(f'Empty capture {path}')
    return depth, normal, colour, final


def motion(root):
    data = np.loadtxt(root/'normal-motion.csv', delimiter=',', skiprows=1).reshape(8,180,5)
    if (root/'exit-code.txt').read_text().strip() != '0' or not np.isfinite(data).all():
        raise ValueError('Invalid motion run')
    if not (np.all(data[:,:,0] == np.arange(8)[:,None]) and np.all(data[:,:,1] == np.arange(180))):
        raise ValueError('Incomplete motion sweep')
    if np.ptp(data[:,:,2],axis=0).max() > .05 or np.any(data[:,:,4] <= 0):
        raise ValueError('Inconsistent motion or timing')
    descent, climb = np.flatnonzero(np.diff(data[1,:,3])) + 1
    mask = (np.arange(180) < descent) | (np.arange(180) >= climb)
    if not np.all(data[:,:,3] == np.outer([0,1,1,0,0,1,1,0],mask)):
        raise ValueError('Incorrect switch states')
    print(f'Vertical clearance at switches {data[1,descent,2]:.2f}, {data[1,climb,2]:.2f} m')
    for name,idx in [('control',[0,3,4,7]),('enabled',[1,2,5,6])]:
        ms = data[idx,:,4]
        for label,values in [('all',ms),('crossing',ms[:,[descent,climb]]),
                             ('through +4',ms[:,np.add.outer([descent,climb],np.arange(5))])]:
            print(f'{name} {label} Unity frame intervals median/p95/max ms '
                  f'{np.median(values):.2f}/{np.percentile(values,95):.2f}/{values.max():.2f}, '
                  f'mean {values.mean():.2f}, over 90 Hz budget {np.sum(values>1000/90)}/{values.size}')
    for i in [descent-1,descent,climb-1,climb]:
        for eye in (0,1):
            def read(p):
                path, = root.glob(f'cross-{i}-{p}-eye{eye}-*.png')
                with Image.open(path) as im:
                    rgb = np.array(im.convert('RGB'),dtype=np.int16)
                if rgb.std() < 1:
                    raise ValueError(f'Empty capture {path}')
                return rgb
            a,b,c,d = map(read,range(4))
            delta = np.maximum(np.minimum(a,d)-np.minimum(b,c),np.maximum(b,c)-np.maximum(a,d))
            print(f'{i} eye {eye} outside repeats >5/255 {np.sum(delta.max(axis=2)>5)}/{a.shape[0]*a.shape[1]}, '
                  f'peak {delta.max()}, repeat peak {np.abs(a-d).max()}')


def compare(root):
    if 'NOVR_NORMAL_DESCENT=motion' in (root/'xr-policy.txt').read_text().splitlines():
        return motion(root)
    failures = []
    transitions = root/'normal-transition.txt'
    policy = (root/'xr-policy.txt').read_text().splitlines()
    lod = 'NOVR_DISTANT_LOD=verify' in policy
    edge = 'NOVR_LOD_EDGE=1' in policy
    if edge and (not lod or 'NOVR_INDEX_LOD=1' not in policy):
        raise ValueError('Expected shared index LOD verification')
    exercised = set()
    if lod:
        distance = 30 if 'NOVR_LOD_RANGE=30' in policy else 50
        if distance == 30 and 'minimum=30000 error=6' not in (root/'lod.txt').read_text():
            raise ValueError('Incorrect 30 km terrain trial')
        print(f'Distant LOD trial. Depth and normals can differ beyond {distance} km. Inspect the horizon and final images.')
        print((root/'lod.txt').read_text())
    hidden = 'NOVR_HIDDEN_AREA=verify' in (root/'xr-policy.txt').read_text().splitlines()
    protected = transitions.exists() or 'NOVR_COCKPIT_COVERAGE=verify' in (root/'xr-policy.txt').read_text().splitlines()
    if 'NOVR_NORMAL_DESCENT=1' in (root/'xr-policy.txt').read_text().splitlines():
        if protected:
            route = [(130,True),(90,True),(75,False),(90,False),(130,True)]
            for step,(height,active) in zip(transitions.read_text().splitlines(),route,strict=True):
                h,state = step.split()
                if not abs(float(h)-height) <= .05 or state != str(active):
                    raise ValueError(f'Unexpected transition {step}')
            print('Verified terrain material transitions on descent and climb.')
        lines = (root/'normal-clearance.txt').read_text().splitlines()
        expected = [(view,mode,metres) for view,metres in [('side',75),('bank',20),('level',3)]
                    for mode in ('stock','lite','lite2','stock2')]
        for line,(view,mode,metres) in zip(lines,expected,strict=True):
            v,m,h = line.split()
            if (v,m) != (view,mode) or not abs(float(h)-metres) <= .05:
                raise ValueError(f'Unexpected terrain clearance {line}')
        print('Verified terrain clearance of 75, 20 and 3 m at all four captures per view.')
    for view in ('side','bank','level'):
        for eye in (0,1):
            a,b,c,d = [capture(root,view,mode,eye) for mode in ('stock','lite','lite2','stock2')]
            if edge:
                # The first reduced and restored frames must already have the
                # corresponding settled depths. Check both directions independently.
                for label, first, settled in [('reduced', b, c), ('restored', d, a)]:
                    stale = np.count_nonzero(first[0] != settled[0])
                    residual = np.abs(first[3] - settled[3]).max(axis=2)
                    print(f'{view} eye {eye} first {label} depth mismatches {stale}, '
                          f'final >5 {np.count_nonzero(residual>5)}, peak {residual.max()}')
                    if stale:
                        failures.append((view, eye, label, stale))
                if np.any(a[0] != c[0]) and np.any(np.abs(a[3]-c[3])>5):
                    exercised.add(eye)
            def outside(channel):
                lo = np.minimum(a[channel],d[channel])
                hi = np.maximum(a[channel],d[channel])
                return np.maximum(0,np.maximum(lo - np.minimum(b[channel],c[channel]),
                                               np.maximum(b[channel],c[channel]) - hi))
            depth = outside(0)
            normal = np.max(outside(1)[:,:,:3],axis=2)
            colour = np.max(outside(2)[:,:,:3],axis=2)
            final = np.max(outside(3),axis=2)
            if not np.isfinite(colour).all() or not np.isfinite(normal).all():
                raise ValueError('Non-finite colour or normal')
            changed = np.count_nonzero(normal > .01)
            print(f'{view} eye {eye} depth changed {np.count_nonzero(depth)} max {depth.max():.3g}, '
                  f'normals >.01 {changed}, linear RGB >.01 {np.count_nonzero(colour>.01)}, '
                  f'final >5/255 {np.count_nonzero(final>5)}/{final.size}, peak {final.max()}')
            print(f'    mean final difference beyond controls {final.mean():.4f}/255, '
                  f'fraction >5/255 {np.mean(final>5):.4%}, '
                  f'peak repeat change {np.abs(a[3]-d[3]).max()}/255')
            if hidden:
                # Independent Monado reference. Each corner triangle has legs 1/8
                # of the target. Include boundary pixels in the visible check.
                h,w = final.shape
                if colour.shape != final.shape:
                    raise ValueError('Expected native resolution')
                y,x = np.ogrid[:h,:w]
                corner = np.minimum(x+1,w-x)/w + np.minimum(y+1,h-y)/h
                visible = corner >= .125
                exposed = final[visible]
                outside_world = np.count_nonzero(colour[visible]>.01)
                inside = np.count_nonzero(final[~visible]>5)
                print(f'    visible final >5 {np.count_nonzero(exposed>5)}, peak {exposed.max()}, '
                      f'visible opaque >.01 {outside_world}, hidden final >5 {inside}')
                if np.any(exposed>5) or outside_world or not inside:
                    failures.append((view,eye,'hidden area'))
            if lod:
                if np.any(depth):
                    print(f'    peak device depth on changed pixels {max(v[0][depth>0].max() for v in (a,b,c,d)):.7f}')
                continue
            if np.any(depth) or (changed if protected else not changed):
                failures.append((view,eye))
    if edge and exercised != {0,1}:
        failures.append(('missing visible geometry change', exercised))
    if failures or (root/'exit-code.txt').read_text().strip()!='0':
        raise ValueError(f'Check depth and normal coverage or exit status {failures}')


if __name__ == '__main__':
    compare(Path(sys.argv[1]))
