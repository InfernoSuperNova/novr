"""Compare quarter-rate reconstruction with consecutive stock stereo captures."""
from pathlib import Path
import argparse
import numpy as np

N = 759
PHASE = ((0, 0), (0, 1), (1, 1), (1, 0))
Y, X = np.indices((N, N), dtype=np.float32)
U, V = (X + .5) * (2 / N) - 1, (Y + .5) * (2 / N) - 1


def load(root, size=N):
    poses = np.fromfile(root / 'history-poses.bin', dtype=[
        ('frame', '<i4'), ('time', '<f8'), ('vp', '<f4', (2, 4, 4))])
    if len(poses) != 12 or not (np.diff(poses['frame']) == 1).all() or not (np.diff(poses['time']) > 0).all():
        raise ValueError('Expected twelve consecutive frames')
    images = np.memmap(root / 'history-images.bin', mode='r', dtype=[
        ('rgba', '<f2', (size, size, 4)), ('depth', '<f4', (size, size))]).reshape(12, 2)
    for eye in range(2):
        forward = poses['vp'][:, eye, 3, :3]
        angle = np.degrees(np.arccos(np.clip(forward @ forward.T, -1, 1))).max()
        print(f"Eye {eye} spans {angle:.2f} degrees")
        if angle < 2:
            raise ValueError('Too little head movement')
    print('Frame intervals ms', np.round(np.diff(poses['time']) * 1000, 2))
    return poses, images


def footprint(x, y, shape):
    x = np.clip(x, 0, shape[1]-1)
    y = np.clip(y, 0, shape[0]-1)
    i, j = x.astype(np.int32), y.astype(np.int32)
    return i, j, np.minimum(i+1, shape[1]-1), np.minimum(j+1, shape[0]-1), (x-i).astype('f'), (y-j).astype('f')


def linear(data, fp):
    i, j, k, l, wx, wy = fp
    wx, wy = wx[..., None], wy[..., None]
    return ((1-wy)*((1-wx)*data[j, i] + wx*data[j, k]) +
            wy*((1-wx)*data[l, i] + wx*data[l, k]))


def previous_coords(current, previous, size=N):
    # Direction-only reprojection. Keep the asymmetric frustum and eye
    # rotation. Aircraft motion, wind and near clouds can invalidate it.
    def basis(vp):
        return vp[[0, 1, 3], :3]
    m = basis(previous) @ np.linalg.inv(basis(current))
    u,v = U,V
    if size != N:
        coord = (np.arange(size,dtype=np.float32)+.5)*(2/size)-1
        u,v = coord[None,:],coord[:,None]
    x, y, w = (row[0]*u + row[1]*v + row[2] for row in m)
    return (x/w + 1)*(.5*size)-.5, (y/w + 1)*(.5*size)-.5


def compare(root):
    poses, images = load(root)
    for eye in range(2):
        vp = poses['vp'][:, eye]
        errors = {key: [] for key in ('spatial', 'history', 'clamped', 'depth', 'hybrid')}
        outliers = boundaries = 0
        for frame, sample in enumerate(images[:, eye]):
            target = sample['rgba'].astype('f')
            depth = sample['depth']
            if not np.isfinite(target).all() or not ((depth >= 0) & (depth <= 1)).all():
                raise ValueError('Invalid input')
            ox, oy = PHASE[frame % 4]
            fresh = target[oy::2, ox::2]
            fp = footprint((X-ox)*.5, (Y-oy)*.5, fresh.shape)
            spatial = linear(fresh, fp)
            # Preserve edges in the current sparse image. Ignore samples
            # across sky/geometry boundaries or a large depth discontinuity.
            i, j, k, l, wx, wy = fp
            z = depth[oy::2, ox::2]
            weighted = np.zeros_like(spatial)
            total = np.zeros_like(depth)
            edge = np.zeros_like(depth, dtype=bool)
            for sx, sy, w in ((i,j,(1-wx)*(1-wy)),(k,j,wx*(1-wy)),(i,l,(1-wx)*wy),(k,l,wx*wy)):
                other = z[sy,sx]
                same = np.abs(other-depth) <= .15*(depth+6.25e-6)
                same &= (depth==0)==(other==0)
                edge |= ~same
                weight = w*same
                total += weight
                weighted += weight[...,None]*fresh[sy,sx]
            spatial_z = np.where((total>0)[...,None],weighted/np.maximum(total,.00001)[...,None],spatial)
            if frame == 0:
                # No full-rate seed. Every mode starts on the same sparse grid.
                history = clamped = spatial
                hybrid = spatial_z
                continue
            x, y = previous_coords(vp[frame], vp[frame-1])
            inside = (x >= 0) & (x < N-1) & (y >= 0) & (y < N-1)
            old = footprint(x, y, depth.shape)
            moving = linear(history, old)
            history = np.where(inside[...,None], moving, spatial)
            i, j, k, l = fp[:4]
            taps = (fresh[j,i], fresh[j,k], fresh[l,i], fresh[l,k])
            lo, hi = np.minimum.reduce(taps), np.maximum.reduce(taps)
            # A clear sky pixel must never inherit an opaque scene tap.
            i, j, k, l = old[:4]
            prior = images[frame-1, eye]['depth']
            clear = (prior[j,i]==0)&(prior[j,k]==0)&(prior[l,i]==0)&(prior[l,k]==0)
            valid = inside & clear & (depth==0)
            projected = np.clip(linear(clamped, old),lo,hi)
            clamped = np.where(valid[...,None],.8*projected+.2*spatial,spatial)
            valid_z = valid & ~edge
            old_z = np.clip(linear(hybrid,old),lo,hi)
            hybrid = np.where(valid_z[...,None], .5*old_z+.5*spatial_z, spatial_z)
            hybrid[oy::2,ox::2] = fresh
            history[oy::2,ox::2] = fresh
            clamped[oy::2,ox::2] = fresh
            if frame < 4:
                continue
            # Include holes left by stale history and all high-contrast edges.
            active = ((target[...,3] > .01) | (history[...,3] > .01) |
                      (spatial[...,3] > .01) | (clamped[...,3] > .01))
            if not active.any():
                raise ValueError('No clouds')
            bad = np.abs(spatial[...,3]-target[...,3])>.1
            outliers += bad.sum()
            boundaries += (bad & edge).sum()
            for key, result in zip(errors, (spatial, history, clamped, spatial_z, hybrid)):
                if not np.array_equal(result[oy::2,ox::2],fresh):
                    raise ValueError('Lost fresh samples')
                errors[key].append(np.abs(result[...,3]-target[...,3])[active])
        print(f'Eye {eye} spatial outliers at depth edges {boundaries}/{outliers}')
        for key, chunks in errors.items():
            diff = np.concatenate(chunks)
            print(f'eye={eye} {key} alpha MAE={diff.mean():.5f} p95={np.quantile(diff,.95):.5f} '
                  f'p99={np.quantile(diff,.99):.5f} >0.1={(diff>.1).mean():.3%}')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('results', type=Path)
    compare(parser.parse_args().results)
