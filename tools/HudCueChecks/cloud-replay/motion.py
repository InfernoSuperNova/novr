"""Inspect paired, pre-composite stock and runtime renders captured in one frame."""
from history import load, previous_coords, footprint, linear, PHASE
from pathlib import Path
import numpy as np
import argparse


def grid_size(root):
    policy = (root/'xr-policy.txt').read_text().splitlines()
    settings = dict(line.split('=', 1) for line in policy if '=' in line)
    size = settings.get('NOVR_EXPECT_EYE_SIZE', 'default')
    if size == 'default':
        size = settings.get('NOVR_SIMULATED_EYE_SIZE', '3036')
    if size in ('1920', '2160', '2480'):
        if 'NOVR_CLOUD_FULL_GRID=1' not in policy or f'URP {size}x{size}' not in (root/'result.txt').read_text():
            raise ValueError(f'Expected full High at {size} square')
        return int(size) // 4
    if size != '3036':
        raise ValueError(f'Unsupported eye size {size}')
    return 759


def matched(root):
    poses, images = load(root, grid_size(root))
    runtime = images['rgba']
    stock = np.memmap(root/'history-stock.bin', mode='r', dtype='<f2').reshape(runtime.shape)
    for data in (runtime, stock):
        for pair in data:
            if not np.isfinite(pair).all() or pair[..., 3].max(axis=(1,2)).min() < .1:
                raise ValueError('Missing or invalid cloud view')
    depth = images['depth']
    if 'NOVR_TEST_HORIZONTAL_SKY=active' in (root/'xr-policy.txt').read_text().splitlines():
        marker = (root/'history-depth.txt').read_text()
        observed = depth if marker == 'gpu-load' else np.memmap(
            root/'history-load.bin',mode='r',dtype='<f4').reshape(depth.shape)
        if not np.isfinite(observed).all() or observed.min()<0 or observed.max()>1:
            raise ValueError('Invalid shader depth capture')
        if marker == 'full-grid-load':
            different = np.count_nonzero((depth == 0) != (observed == 0))
            print(f'CPU vs GPU sky decisions differing: {different}. Using observed shader depth.')
        depth = observed
    return poses, depth, stock, runtime


def blended(root):
    # D3D11 B10G11R11_UFloatPack32, with the sky at high row indices.
    size = grid_size(root)*2
    lower = round(420*size/1518)
    words = np.memmap(root/'history-blend.bin', mode='r', dtype='<u4').reshape(12,2,2,size,size)
    # The lower scene in this level-flight fixture must survive the MSAA copy.
    # A missing background can otherwise pass the raw cloud checks.
    match = (words[:,:,0,:lower] == words[:,:,1,:lower]).mean(axis=(2,3))
    if match.min() < .90 or (words[:,:,0,:lower] == 0).mean() > .9:
        raise ValueError(f'Unmatched scene background, minimum equality {match.min():.3%}')
    print(f'Background minimum equality {match.min():.3%}')
    return words


def decode(words):
    def channel(x,n):
        return ((x & ((1 << (5+n))-1)) << (10-n)).astype('<u2').view('<f2').astype('f')
    return np.stack([channel(words,6),channel(words>>11,6),channel(words>>22,5)],-1)


def horizontal_coverage(poses, depth, stock, runtime):
    """A wider right eye needs a direction match, not equal array indices."""
    N = depth.shape[-1]
    if not np.array_equal(stock[:,0],runtime[:,0]):
        raise ValueError('Left source differs from the independent trace')
    counts = {}
    for t,pose in enumerate(poses):
        x,y = previous_coords(pose['vp'][1],pose['vp'][0],N)
        if not np.allclose(y,np.arange(N)[:,None],atol=.001,rtol=0):
            raise ValueError('Expected horizontal-only difference')
        inside = (x >= 0) & (x < N-1)
        i = np.clip(np.floor(x).astype(int),0,N-2)
        j = np.arange(N)[:,None]
        taps = (depth[t,0,j,i] == 0) & (depth[t,0,j,i+1] == 0)
        sky = depth[t,1] == 0
        cloud = stock[t,1,:,:,3] > .2
        lost = runtime[t,1,:,:,3] < .01
        changed = (stock[t,1] != runtime[t,1]).any(axis=-1)
        for region,mask in [('outside',~inside),('geometry',inside & ~sky),
                            ('occluded',inside & sky & ~taps),('overlap',inside & sky & taps)]:
            counts.setdefault(region,np.zeros(4,dtype=np.int64))
            counts[region] += [mask.sum(), (mask & changed).sum(), (mask & cloud).sum(),
                               (mask & cloud & lost).sum()]
    for name,(n,changed,visible,lost) in counts.items():
        print(f'right {name} changed={changed}/{n} missing={lost}/{visible}')
    return (counts['outside'][2] >= 1000 and counts['overlap'][2] >= 1000
            and counts['overlap'][1] > 0 and all(row[3] == 0 for row in counts.values())
            and all(counts[name][1] == 0 for name in ('outside','geometry','occluded')))


def interpolation(root):
    """Verify actual optical values rather than the presence of some cloud."""
    poses, depth, stock, runtime = matched(root)
    policy = (root/'xr-policy.txt').read_text().splitlines()
    if ('NOVR_TEST_HORIZONTAL_SKY=active' not in policy or
            (root/'history-depth.txt').read_text() != 'gpu-load'):
        raise ValueError('Requires horizontal sharing with shader depth capture')
    n = grid_size(root)
    j = np.arange(n)[:,None]
    samples = failures = legacy_matches = lost = 0
    worst = 0.
    for t, pose in enumerate(poses):
        x, y = previous_coords(pose['vp'][1], pose['vp'][0], n)
        if not np.allclose(y, j, atol=.001, rtol=0):
            raise ValueError('Expected parallel eyes')
        i = np.clip(np.floor(x).astype(int), 0, n-2)
        f = (x-i).astype('f')
        mask = ((x >= 0) & (x < n-1) & (depth[t,1] == 0) &
                (depth[t,0,j,i] == 0) & (depth[t,0,j,i+1] == 0))
        a, b = (stock[t,0,j,i+dx,3] for dx in (0,1))
        mask &= (np.maximum(a,b) > .01)
        a, b, f = a[mask], b[mask], f[mask]
        actual = runtime[t,1,:,:,3][mask]
        expected = a.astype('f')*(1-f) + b.astype('f')*f
        # Allow one binary16 step at unity plus projection rounding.
        error = np.abs(actual.astype('f') - expected)
        worst = max(worst, float(error.max(initial=0)))
        samples += len(error)
        failures += int(np.count_nonzero(error > .0012))
        lost += int(np.count_nonzero((expected > .2) & (actual < .01)))

        # Negative control. Typeless UNORM read, truncated half history,
        # then UNORM write interpolates encoded exponents instead of opacity.
        def encoded(v):
            raw = v.view('<u2').astype('f') / 65535
            h = raw.astype('<f2')
            return np.where(h > raw, np.nextafter(h, np.float16(0)), h).astype('f')
        old = np.rint((encoded(a)*(1-f) + encoded(b)*f)*65535)
        legacy_matches += int(np.count_nonzero((np.abs(old-actual.view('<u2')) <= 1) & (error > .0012)))
    print(f'Opacity mismatch {failures}/{samples}, maximum {worst:.6f}, lost {lost}, '
          f'encoded interpolation explains {legacy_matches} mismatches')
    return samples >= 1000 and failures == 0


def coverage(root):
    """Guard against copying a foreground obstruction into the other eye."""
    poses, depth, stock, runtime = matched(root)
    policy = (root/'xr-policy.txt').read_text().splitlines()
    if 'NOVR_TEST_HORIZONTAL_SKY=active' in policy:
        return horizontal_coverage(poses, depth, stock, runtime)
    if 'NOVR_TEST_CLOUD_MIRROR=1' in policy:
        result = (root/'result.txt').read_text()
        size = 4 * grid_size(root)
        direct = 'NOVR_TEST_DEPTH_STORAGE=1' in policy
        if direct and (size != 3036 or 'verified depth resources=' not in result):
            raise ValueError('Expected verified direct depth at 3036 square')
        allocation = size if direct else 2560
        if ((not direct and size not in (1920, 2160, 2480)) or f'URP {size}x{size}, RT max {allocation}x{size}' not in result or
                'fullGrid=True' not in result or
                (root/'history-depth.txt').read_text() != 'gpu-load' or
                not np.allclose(poses['vp'][:,0,:,:3],poses['vp'][:,1,:,:3],atol=1e-5,rtol=0)):
            raise ValueError('Expected matching stereo projections, allocation and shader depth')
        if (not np.isfinite(depth).all() or depth.min() < 0 or depth.max() > 1 or
                not (depth > 0).any(axis=(-2,-1)).all()):
            raise ValueError('Expected valid depth and foreground geometry in each eye')
        shared = (depth[:,0] == 0) & (depth[:,1] == 0)
        if not shared.any(axis=(-2,-1)).all():
            raise ValueError('Expected shared sky in each frame')
        exclusive = np.count_nonzero((depth[:,0] == 0) != (depth[:,1] == 0))
        print(f'One-eye-only sky samples {exclusive}' +
              (' (asymmetric occlusion untested)' if not exclusive else ''))
        sufficient = True
        for eye in (0,1):
            only = (depth[:,eye] == 0) & (depth[:,1-eye] > 0)
            dense = only & (stock[:,eye,...,3] > .2)
            altered = dense & (runtime[:,eye] != stock[:,eye]).any(axis=-1)
            print(f'eye={eye} exclusive dense changes {altered.sum()}/{dense.sum()}')
            # Use the same minimum sample count as the unpadded path.
            # A shared skyline alone cannot exercise the fallback.
            sufficient &= dense.sum() >= 1000 and not altered.any()
        changed = (runtime[:,1] != stock[:,1]).any(axis=-1)
        wrong = (runtime[:,1] != stock[:,0]).any(axis=-1)
        missing = (stock[:,1,...,3] > .2) & (runtime[:,1,...,3] < .01)
        label = 'Verified depth' if direct else 'Padded mirror'
        print(f'{label} shared changes {(changed & shared).sum()}, '
              f'protected changes {(changed & ~shared).sum()}, wrong source {(wrong & shared).sum()}, '
              f'dense losses {missing.sum()}')
        return (sufficient and np.array_equal(runtime[:,0], stock[:,0]) and (changed & shared).sum() >= 1000
                and not (changed & ~shared).any() and not (wrong & shared).any() and not missing.any())
    passed = True
    for eye in range(2):
        sky = depth[:,eye] == 0
        other = depth[:,1-eye] == 0
        cloud = stock[:,eye,...,3] > .2
        missing = runtime[:,eye,...,3] < .01
        for name, mask in (('exclusive', sky & ~other), ('shared', sky & other),
                           ('geometry', ~sky)):
            visible = mask & cloud
            count = np.count_nonzero(visible)
            lost = np.count_nonzero(visible & missing)
            rate = lost / count if count else float('nan')
            print(f'eye={eye} {name} missing={lost}/{count} ({rate:.3%})')
            # Geometry includes legitimate differences in ray termination.
            if name != 'geometry' and (count < 1000 or rate >= .05):
                passed = False
    return passed


def measure(root):
    N = grid_size(root)
    poses, depth, stock, runtime = matched(root)
    policy = (root/'xr-policy.txt').read_text().splitlines()
    fixed = 'NOVR_FIXED_CLOUDS=1' in policy
    full = 'NOVR_CLOUD_FULL_GRID=1' in policy
    if full and 'fullGrid=True' not in (root/'result.txt').read_text():
        raise ValueError("Full grid requested but not confirmed")
    colors = None
    if (root/'history-blend.bin').exists():
        colors = blended(root)
        # Compare the two blended views within each frame. Sample the same
        # scene pixel in each 2x2 block aligned with the cloud texture.
        for eye in range(2):
            differences = []
            for t in range(len(poses)):
                region = (depth[t,eye] == 0) & (stock[t,eye,:,:,3] > .2)
                values = decode(colors[t,eye,:,1::2,1::2])
                if not np.isfinite(values).all():
                    raise ValueError('Invalid scene color')
                rgb = values[1,region] - values[0,region]
                differences.append((rgb * np.array([.2126,.7152,.0722],dtype='f')).sum(axis=1))
            delta = np.concatenate(differences)
            if delta.size:
                print(f'eye={eye} blended cloud linear luminance n={delta.size} '
                      f'bias={delta.mean():.5f} MAE={abs(delta).mean():.5f} '
                      f'p99={np.quantile(abs(delta),.99):.5f}')
    for eye in range(2):
        vp = poses['vp'][:,eye]
        skyline_luma = []
        grid_errors = []
        changes = {name: [] for name in ('sky','distant geometry','skyline')}
        for t in range(len(poses)):
            # Linear green is a brightness proxy. Keep alpha separately.
            pair = np.stack([data[t,eye,...,1::2] for data in (stock,runtime)],axis=-1).astype('f')
            sky = depth[t,eye] == 0
            if t:
                x,y = previous_coords(vp[t],vp[t-1],N)
                valid = (x>=0) & (y>=0) & (x<N-1) & (y<N-1)
                fp = footprint(x,y,sky.shape)
                i,j,k,l = fp[:4]
                old_sky = clear[j,i] & clear[j,k] & clear[l,i] & clear[l,k]
                # Reversed depth in this fixture. Exclude cockpit and other
                # nearby occluders from direction-only skyline comparisons.
                distant = (depth[t,eye] > 0) & (depth[t,eye] < .001)
                far = (depth[t-1,eye] < .001)
                far_taps = far[j,i] & far[j,k] & far[l,i] & far[l,k]
                # Mark both sides of the sky/geometry boundary within two texels.
                nearby = np.lib.stride_tricks.sliding_window_view(
                    np.pad(sky,2,mode='edge'),(5,5))
                near_object = np.lib.stride_tricks.sliding_window_view(
                    np.pad(depth[t,eye] >= .001,2,mode='edge'),(5,5)).any(axis=(-2,-1))
                edge = nearby.any(axis=(-2,-1)) & ~nearby.all(axis=(-2,-1)) & ~near_object
                # Compare current-frame samples on the traced lattice to
                # stock separately from temporally reconstructed pixels.
                # Shared right-eye rays can originate in the left view.
                ox, oy = PHASE[0 if fixed else poses['frame'][t] % 4]
                active = edge & (pair[:,:,1,:].max(axis=-1) > .01)
                if full:
                    alpha = pair[:,:,1,:][active]
                else:
                    active = active[oy::2,ox::2]
                    alpha = pair[oy::2,ox::2,1,:][active]
                grid_errors.append(abs(alpha[:,0]-alpha[:,1]))
                old = linear(prev.reshape(N,N,4),fp).reshape(pair.shape)
                valid &= np.maximum(pair[:,:,1,:],old[:,:,1,:]).max(axis=-1) > .01
                diff = pair-old
                changes['sky'].append(diff[valid & sky & old_sky])
                changes['distant geometry'].append(diff[valid & distant & far_taps])
                ridge = valid & edge & (sky | distant) & far_taps
                changes['skyline'].append(diff[ridge])
                if colors is not None and ridge.any():
                    # Sample the exact same subpixel of each 2x2 scene block
                    # in both composite paths. Reproject their difference so
                    # ordinary changes in the shared background cancel out.
                    def residual(frame, rows, cols):
                        rgb = decode(colors[frame,eye,:,1::2,1::2][:,rows,cols])
                        return ((rgb[1]-rgb[0]) @ np.array([.2126,.7152,.0722],dtype='f'))
                    u, v = fp[4][ridge], fp[5][ridge]
                    a,b,c,d = (idx[ridge] for idx in fp[:4])
                    prior = ((1-v)*((1-u)*residual(t-1,b,a)+u*residual(t-1,b,c)) +
                             v*((1-u)*residual(t-1,d,a)+u*residual(t-1,d,c)))
                    skyline_luma.append(residual(t,*np.nonzero(ridge))-prior)
            prev, clear = pair, sky
        grid = np.concatenate(grid_errors)
        if len(grid):
            print(f'eye={eye} skyline traced grid n={len(grid)} '
                  f'alpha MAE={grid.mean():.5f} error>.1={np.mean(grid>.1):.3%}')
        else:
            print(f'eye={eye} skyline traced grid no active samples')
        if skyline_luma:
            error = abs(np.concatenate(skyline_luma))
            if not np.isfinite(error).all():
                raise ValueError('Nonfinite skyline color')
            print(f'eye={eye} skyline blended temporal luminance residual n={len(error)} '
                  f'MAE={error.mean():.5f} p95={np.quantile(error,.95):.5f}')
        for region, samples in changes.items():
            delta = np.concatenate(samples)
            if not len(delta):
                print(f'eye={eye} {region} no active samples')
                continue
            for c, name in enumerate(('green','alpha')):
                diff = delta[:,c,0]-delta[:,c,1]
                print(f'eye={eye} {name} active {region} n={len(diff)} mean absolute change stock/runtime '
                      f'{np.abs(delta[:,c]).mean(axis=0)} residual p99={np.quantile(abs(diff),.99):.5f} '
                      f'|residual|>.1={np.mean(abs(diff)>.1):.3%}')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('results',type=Path,nargs='+')
    parser.add_argument('--check-coverage', action='store_true',
                        help='Check stock cloud retention on shared and eye-exclusive sky')
    parser.add_argument('--check-interpolation', action='store_true',
                        help='Require linear opacity across clear horizontal taps')
    args = parser.parse_args()
    passed = True
    for root in args.results:
        print(root)
        if args.check_coverage:
            passed &= coverage(root)
        if args.check_interpolation:
            passed &= interpolation(root)
        if not args.check_coverage and not args.check_interpolation:
            measure(root)
    if not passed:
        raise SystemExit('Cloud validation failed or insufficient samples')
