"""Measure post-frustum rejection opportunities. No live depth readbacks in gameplay."""
import argparse
from pathlib import Path
import numpy as np

CORNER = np.array([[bool(i & b) for b in [1,2,4]] for i in range(8)])
BOX = np.dtype([('kind','<i4'), ('triangles','<i4'), ('visible','<i4'),
                ('lo','<f4',(3,)), ('hi','<f4',(3,))])


def capture(root):
    with (root/'occlusion.bin').open('rb') as f:
        w,h = np.fromfile(f,'<i4',2)
        if w != 3036 or h != w:
            raise ValueError('Wrong depth dimensions')
        for _ in range(12):
            forward = np.fromfile(f,'<f4',3)
            vp = np.fromfile(f,'<f4',32).reshape(2,4,4).astype(float)
            near,far = map(float,np.fromfile(f,'<f4',2))
            if not 0 < near < far:
                raise ValueError('Invalid depth range')
            offset = f.tell()
            while int.from_bytes(f.read(4),'little'):
                f.seek(BOX.itemsize-4,1)
            n = (f.tell()-offset-4)//BOX.itemsize
            f.seek(offset)
            boxes = np.fromfile(f,BOX,n)
            f.seek(4,1)
            depth = np.fromfile(f,'<f4',2*h*w).reshape(2,h,w)
            if not np.isfinite(depth).all() or depth.min()!=0 or depth.max()>1:
                raise ValueError('Invalid reversed depth')
            if (depth[:,:h//2]>0).sum() <= (depth[:,h//2:]>0).sum():
                raise ValueError('Expected a level-flight depth image with the ground below')
            if not np.isin(boxes['kind'],[1,2]).all() or (boxes['lo']>boxes['hi']).any():
                raise ValueError('Invalid renderer bounds')
            yield forward,vp,near,far,boxes,depth
        if f.read(1):
            raise ValueError('Unexpected extra captures')


def test(vp, near, far, boxes, depth, pad):
    # CPU VP from Unity uses [-w,w]. Readback row zero is the bottom.
    # Test every pixel of the expanded rectangle against the nearest corner.
    # Keep any near-plane intersections or invalid projections.
    corners = np.where(CORNER,boxes['hi'][:,None,:],boxes['lo'][:,None,:])
    clip = corners @ vp[:,:3].T + vp[:,3]
    w = clip[:,:,3]
    inside = ~((clip[:,:,:3] > w[:,:,None]).all(axis=1) |
               (clip[:,:,:3] < -w[:,:,None]).all(axis=1)).any(axis=1)
    hidden = np.zeros(len(boxes),bool)
    size = np.array(depth.shape[::-1])
    indices = np.flatnonzero(inside & (w.min(axis=1)>near))
    screen = (clip[indices,:,:2]/w[indices,:,None]+1)*(.5*size)
    lo = np.maximum(0,np.floor(screen.min(axis=1))-pad).astype(int)
    hi = np.minimum(size,np.ceil(screen.max(axis=1))+pad).astype(int)
    for i,(x,y),(u,v) in zip(indices,lo,hi):
        if u<=x or v<=y:
            continue
        # Bias the box toward the eye by 1% or one metre.
        distance = w[i].min()
        closest = max(near,distance-max(1.,distance*.01))
        limit = (near/closest-near/far)/(1-near/far)
        hidden[i] = depth[y:v,x:u].min()>limit
    return inside,hidden


def analyze(root,pad):
    totals = {1:[],2:[]}
    directions = []
    for forward,vp,near,far,boxes,depth in capture(root):
        directions.append(forward)
        a,b = [test(m,near,far,boxes,d,pad) for m,d in zip(vp,depth)]
        inside = a[0]|b[0]
        hidden = inside & (~a[0]|a[1]) & (~b[0]|b[1])
        for kind in totals:
            universe = boxes['kind']==kind
            if kind==2:
                universe &= boxes['visible']>0
            row=[]
            for mask in [universe,universe&inside,universe&hidden]:
                row.extend([mask.sum(),boxes['triangles'][mask].sum()])
            totals[kind].append(row)
    sweep = np.degrees(np.arccos(np.clip(np.min(np.array(directions)@np.array(directions).T),-1,1)))
    print(f'Sweep {sweep:.1f} deg, pad {pad}px')
    if sweep<65:
        raise ValueError('Insufficient angular coverage')
    for kind,rows in totals.items():
        stats=np.array(rows)
        print('Terrain' if kind==1 else 'Other visible MeshRenderers')
        print('mean objects/triangles total, frustum, hidden',stats.mean(axis=0).round(1))
        print('hidden triangles per pose',stats[:,5])
        if stats[:,3].sum():
            print(f'additional rejection {stats[:,5].sum()/stats[:,3].sum():.2%}')



def depth_fit(depth, vp, a, b, boxes):
    # Reproject a grid of non-cockpit samples using clip W as forward metres.
    h,w = depth.shape
    y,x = np.mgrid[8:h:24,8:w:24]
    distance = b/(depth[y,x]+a)
    ok = (distance>100) & (distance<74000) & (depth[y,x]>0)
    if ok.sum()<500:
        raise ValueError('Insufficient world samples')
    clip = np.stack([2*(x+.5)/w-1,2*(y+.5)/h-1,np.ones_like(y)],-1)*distance[:,:,None]
    rows = vp[[0,1,3]]
    points = (clip[ok]-rows[:,3]) @ np.linalg.inv(rows[:,:3]).T
    inside = np.zeros(len(points),bool)
    for lo,hi in zip(boxes['lo'],boxes['hi']):
        inside |= ((points>=lo-3)&(points<=hi+3)).all(axis=1)
    return inside.mean()


def settled_eye(path, pad):
    with path.with_suffix('.bin').open('rb') as stream:
        w,h = map(int,np.fromfile(stream,'<u4',2))
        depth = np.fromfile(stream,'<f4',w*h).reshape(h,w)
    with path.open('rb') as stream:
        a,b = map(float,np.fromfile(stream,'<f4',2))
        vp = np.fromfile(stream,'<f4',16).astype(float).reshape(4,4)
        boxes = np.fromfile(stream,[('id','<i4'),('triangles','<i4'),('lo','<f4',3),('hi','<f4',3)])
    if (not 0<a<.01 or not b>0 or not np.isfinite(depth).all()
            or depth.min()<0 or depth.max()>1 or len(set(boxes['id']))!=len(boxes)
            or (boxes['lo']>boxes['hi']).any() or (boxes['triangles']<=0).any()):
        raise ValueError(f'Invalid projection, depth or bounds in {path}')
    fit = depth_fit(depth,vp,a,b,boxes)
    if fit<.9 or depth_fit(depth[::-1],vp,a,b,boxes)>fit-.2:
        raise ValueError(f'Ambiguous world depth orientation in {path}')
    inside,hidden = test(vp,b/(1+a),b/a,boxes,depth,pad)
    counts = dict(zip(boxes['id'][inside],boxes['triangles'][inside]))
    return counts,set(boxes['id'][hidden]),fit


def settled(root,pad):
    for view in ('side','bank','level'):
        (left,lh,lf),(right,rh,rf) = [
            settled_eye(root/f'{view}-lite2-{eye}.bounds',pad) for eye in range(2)]
        if any(left[k]!=right[k] for k in left.keys() & right.keys()):
            raise ValueError('Stereo index counts disagree')
        shared = lh & rh
        total = sum(left.values())+sum(right.values())
        skipped = sum(left[k]+right[k] for k in shared)
        print(f'{view} depth fit {lf:.2%}/{rf:.2%}, hidden both {len(shared)}, '
              f'stereo triangles {skipped}/{total} ({skipped/total:.2%})')


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('results',type=Path)
    parser.add_argument('--pad',type=int,default=2)
    parser.add_argument('--settled',action='store_true',help='Use shared-index terrainnormals LOD captures')
    args=parser.parse_args()
    if args.pad<0:
        parser.error('Negative guard band')
    (settled if args.settled else analyze)(args.results,args.pad)
