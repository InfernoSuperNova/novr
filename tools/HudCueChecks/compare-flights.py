"""Compare sustained same-aircraft delivery at like poses without cloud-dependent GPU queries."""
import argparse
from pathlib import Path
import re
import runpy
import numpy as np


def sky_sweep(root, policy, summary, poses, intervals):
    # Replay the decision independently from measured head poses. The pose
    # log rounds to five decimals, so don't require exact threshold frames.
    runtime = policy.get('NOVR_CLOUD_RUNTIME')
    active = policy.get('NOVR_TEST_SKY_ANGLE')
    verified = re.search(r'verified depth resources=(\d+)', summary)
    if policy.get('NOVR_TEST_DEPTH_STORAGE') == '1':
        if runtime != 'active' or active != '0' or not verified or not 1 <= int(verified[1]) <= 16:
            raise ValueError('Missing verified depth resources on the full shared sweep')
    elif verified:
        raise ValueError('Unexpected direct depth intervention')
    if runtime == 'default':
        active = 'stock'
        stock = total = len(intervals)
        shared = 0
    else:
        if active not in ('0','1') or runtime != 'active':
            raise ValueError('Sky comparison needs an explicit angle policy and full-grid renderer')
        counts = re.search(r'stock cloud pairs=(\d+)/(\d+), runtime clouds active .*?shared=(\d+) commands=(\d+) aligned=False fullGrid=True',summary)
        if not counts:
            raise ValueError('Missing sky dispatch evidence')
        stock,total,shared,commands = map(int,counts.groups())
        if total != len(intervals) or stock+shared != total or commands != 3*shared:
            raise ValueError('Sky dispatch count mismatch')
    down = False
    transitions = []
    predicted = 0
    for i,y in enumerate(poses[:,4]):
        new = y < (-.30 if down else -.45)
        if new != down:
            transitions.append(i)
        predicted += int(new)
        down = new
    expected = {'1': predicted, '0': 0, 'stock': total}[active]
    if len(transitions) != 20 or abs(stock - expected) > (20 if active=='1' else 0):
        raise ValueError('Unexpected sky sweep or stock pair count')
    # Use the same angle crossings in the always-sharing control. Unity
    # intervals here are a hitch diagnostic, not a compositor FPS metric.
    seconds = np.cumsum(intervals)/1000
    near = np.zeros(len(seconds),dtype=bool)
    for i in transitions:
        near |= (seconds >= seconds[i]) & (seconds < seconds[i]+.10)
    dt = intervals[near]
    depth = 'direct' if verified else ('stock' if runtime=='default' else 'staged')
    print(f'{root.parent.name} angle={active}, depth={depth}, stock {stock}/{total}, shared {shared}, '
          f'100 ms after 20 crossings, Unity interval p95/max {np.percentile(dt,95):.2f}/{dt.max():.2f} ms')


def flight(root):
    policy = dict(line.split('=',1) for line in (root/'xr-policy.txt').read_text().splitlines())
    required = ('SUSTAINED','MATCH_ROUTE','SIMULATED_MOTION',
                'SIMULATED_STEAM_LINK','INLAND_CLOSE','INLAND','PERF_OVERCAST','SIMULATED_GPU_POLL')
    if (any(policy['NOVR_'+key]!='1' for key in required) or
            policy.get('NOVR_SIMULATED_LOOK_DOWN') not in ('0','1') or
            policy['NOVR_GPU_TIMERS']!='default' or policy['NOVR_PERF_REFERENCE']!='default' or
            (root/'exit-code.txt').read_text().strip()!='0'):
        raise ValueError(f'Expected completed matched timer-free flight in {root}')
    analyzer = runpy.run_path(str(Path(__file__).with_name('monado-frames.py')))
    fps = analyzer['report'](root)
    if not analyzer['matched_duration'](root):
        raise ValueError(f'Physics duration differs from 60 seconds by more than 150 ms in {root}')
    summary = (root/'result.txt').read_text()
    requested = policy.get('NOVR_PERF_AIRCRAFT','default')
    aircraft = 'COIN'
    if requested != 'default':
        selected = (root/'fleet.txt').read_text().splitlines()[-1]
        if selected != f'Selected {requested}' or not re.fullmatch(r'[\w-]+',requested):
            raise ValueError('Unconfirmed benchmark aircraft')
        aircraft = requested
    setup = re.match(rf'(NOVR simulated OpenXR {re.escape(aircraft)}, .*?)XR separation [\d.]+m, (.*?quality 3),',summary)
    gpu = re.search(r'GPU ([\d.]+)ms\(n=(\d+)\), GPU p50 [\d.]+ p95 ([\d.]+) p99 ([\d.]+) ms',summary)
    config = dict(line.split(' = ',1) for line in (root/'performance-settings.txt').read_text().splitlines() if ' = ' in line)
    intervals = np.loadtxt(root/'frames-ms.csv',skiprows=1)
    weather = re.search(r'hour ([\d.]+), daylight True, conditions ([\d.]+),',summary)
    if not setup or not weather or not gpu or abs(int(gpu[2])-len(intervals))>5 or len(config)<25:
        raise ValueError('Missing setup, configuration or GPU samples')
    for key,flag in [('Stereo Vegetation','STEREO_DETAIL'),('Experimental Terrain Tiles','TERRAIN_RUNTIME'),
                     ('Experimental Cockpit Coverage','COCKPIT_COVERAGE'),
                     ('Experimental Cloud Reconstruction','CLOUD_RUNTIME')]:
        expected = policy['NOVR_'+flag] in ('1','active','startup')
        if config[key] != str(expected).lower():
            raise ValueError(f'Unexpected {key} in {root}')
    if config['Stereo Vegetation']=='true' and f'stereo detail frames {len(intervals)},' not in summary:
        raise ValueError('Missing stereo vegetation evidence')
    if config['Experimental Cloud Reconstruction']=='true' and 'fullGrid=True' not in summary:
        raise ValueError('Full grid preview required')
    hashes = tuple(line.split()[0] for line in (root/'input-sha256.txt').read_text().splitlines())
    if len(hashes)<2:
        raise ValueError('Missing plugin or game assembly hash')
    signature = (setup.groups(),(root/'runtime-sha256.txt').read_text(),
                 hashes, policy.get('NOVR_SIMULATED_SKY_SWEEP','default'), tuple(policy[key] for key in (
                     'NOVR_SIMULATED_LOOK_DOWN','NOVR_SIMULATED_HZ','NOVR_TEST_URP_SCALE','NOVR_JOB_WORKERS','NOVR_PLAYER_CPUS',
                     'NOVR_CPU_LOOP','NOVR_CPU_THREADS','NOVR_CPU_CANVAS','NOVR_TEST_FRAME_PROFILE',
                     'U_PACING_APP_USE_MIN_FRAME_PERIOD','U_PACING_APP_IMMEDIATE_WAIT_FRAME_RETURN')))
    poses = np.loadtxt(root/'flight-poses.csv',delimiter=',',skiprows=1)[:,1:]
    if policy.get('NOVR_SIMULATED_SKY_SWEEP') == '1':
        sky_sweep(root,policy,summary,poses,intervals)
    seconds = np.cumsum(intervals)/1000
    # Sample equal wall time rather than weighting faster views more heavily.
    samples = np.arange(.05,60,.05)
    route = np.array([np.interp(samples,seconds,v) for v in poses.T]).T
    return signature,config,route,fps,np.array(gpu.groups(),float)[[0,2,3]],np.array(weather.groups(),float)


def resolution_signature(sig,root):
    (setup,device),*rest = sig
    pattern = r'URP (\d+)x(\d+), RT max (\d+)x(\d+),'
    match = re.search(pattern,setup)
    if not match:
        raise ValueError('Missing eye and allocation sizes')
    w,h,mw,mh = map(int,match.groups())
    if w != h or w < 1 or (mw,mh) != (max(w,2560),max(h,1440)) or 'window 2560x1440,' not in setup:
        raise ValueError('Expected square eyes with a fixed 2560x1440 mirror and fresh allocation')
    policy = dict(line.split('=',1) for line in (root/'xr-policy.txt').read_text().splitlines())
    for key in ('NOVR_EXPECT_EYE_SIZE','NOVR_SIMULATED_EYE_SIZE'):
        if policy.pop(key,None) != str(w):
            raise ValueError(f'Unexpected {key} in {root}')
    policy.setdefault('NOVR_STEREO_SEAMS','default')
    lod = root/'lod-inputs.txt'
    hashes = tuple(line.split()[0] for line in lod.read_text().splitlines()) if lod.exists() else ()
    return (re.sub(pattern,'',setup),device,*rest,policy,hashes),match[0].rstrip(',')


def compare(a,b,resolution_only=False):
    sig,control,x,base,gpu,scene = flight(a)
    other,trial,y,new,cost,other_scene = flight(b)
    if resolution_only:
        sig,first = resolution_signature(sig,a)
        other,second = resolution_signature(other,b)
        if control != trial or first == second:
            raise ValueError('Resolution sweep requires identical settings and different eye sizes')
        print('Resolution sweep',first,'->',second,'including any change in viewport cropping')
    if sig!=other or control.keys()!=trial.keys() or np.max(np.abs(scene-other_scene))>.011:
        raise ValueError('Build, runtime, scene or graphics setup differs')
    print('Changed performance settings')
    for name,value in control.items():
        if trial[name]!=value:
            print(f'  {name} {value} -> {trial[name]}')
    separation = np.linalg.norm(x[:,:3]-y[:,:3],axis=1)
    angle = np.degrees(2*np.arcsin(np.linalg.norm(x[:,3:]-y[:,3:],axis=1)/2))
    good = (separation<=50)&(angle<=1.5)
    print(f'Route within 50 m and 1.5 degrees at {good.mean():.1%} of samples, '
          f'p95 {np.percentile(separation,95):.2f} m and {np.percentile(angle,95):.2f} degrees')
    if good.mean()<.95:
        raise ValueError('Insufficient route agreement')
    print(f'Distinct FPS {base:.2f} -> {new:.2f} ({new/base-1:+.1%})')
    print(f'Unity GPU ms mean/p95/p99 {gpu} -> {cost}, mean time change {cost[0]/gpu[0]-1:+.1%}')


if __name__ == '__main__':
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument('control',type=Path)
    args.add_argument('trial',type=Path)
    args.add_argument('--resolution-only',action='store_true',
                      help='Compare square eye sizes with the same settings and 2560x1440 mirror')
    opts = args.parse_args()
    compare(opts.control,opts.trial,opts.resolution_only)
