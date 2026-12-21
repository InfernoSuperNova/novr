"""Check paired GPU timestamp boundaries, including gaps between executed passes."""
import csv
import re
import sys
from collections import defaultdict,Counter
from pathlib import Path
from statistics import mean,median,quantiles


def category(cam, name):
    if name == 'DrawObjectsPass':
        return cam + ' draws'
    if name.startswith('Volumetric Clouds ') or name in ('NOVR Reconstruct Clouds', 'NOVR Shared Sky', 'NOVR Cloud Edges'):
        return 'clouds'
    if name in ('Draw Main Light Shadowmap', 'Draw Depth Only'):
        return 'shadows and world depth'
    if name in ('DrawSkyboxPass', 'Pre-Cloud Objects'):
        return 'skybox and pre-cloud objects'
    if name in ('Copy Depth', 'Downsample Color'):
        return 'copies and downsample'
    if name.startswith('Blit ') or name in ('FinalBlitPass', 'NOVR HUD', 'NOVR Clipped HUD'):
        return 'post, HUD and final blit'
    return 'other passes'


def analyze(root):
    policy = (root/'xr-policy.txt').read_text().splitlines()
    if {'NOVR_WORLD_COSTS=1', 'NOVR_WORLD_COSTS=solar', 'NOVR_WORLD_COSTS=depth'}.intersection(policy):
        raise ValueError("Diagnostic world groups require world-costs.py")
    bake = next((mode for mode in ('reference','active') if 'NOVR_BAKE_LIVE='+mode in policy),None)
    if bake:
        info = (root/'terrain-material.txt').read_text()
        result = (root/'result.txt').read_text()
        mode = re.search(r'terrain bake (reference|active) switches=(\d+)', result)
        tiles = re.search(r'distant baked tiles=(\d+)/558', info)
        maps = re.findall(r'bake terrain_inland1_x([0-3]y[0-3]) pass=\d+ filled=[1-9]\d*/4096', info)
        if ((root/'exit-code.txt').read_text().strip() != '0' or
                not mode or mode[1] != bake or not tiles or not 0 < int(tiles[1]) < 558 or
                len(set(maps)) != 16 or 'NOVR_TERRAIN_BAKE=1' not in policy):
            raise ValueError('Missing live terrain bake or incomplete terrain coverage')
        print(mode[0], tiles[0])
        if int(mode[2]) == 0:
            print('No distance threshold crossings. This run cannot verify transitions.')
    if 'NOVR_GPU_COVERAGE=1' in policy:
        print("Coverage experiment with incomplete draws. Exclude these timings from performance comparisons.")
    shared_volume = 'NOVR_CLOUD_VOLUME=1' in policy and 'NOVR_REBUILD_LIVE=active' in policy
    adaptive = 'NOVR_CLOUD_ADAPTIVE=1' in policy
    masked = ('NOVR_COCKPIT_COVERAGE=1' in policy or
              ('NOVR_COCKPIT_OCCLUSION=1' in policy and 'NOVR_EXPECT_NO_PANEL=1' not in policy))
    copy_world = 'NOVR_WORLD_COPY=1' in policy and not masked
    skips = {}
    inland = bool({'NOVR_LOW_INLAND=sphere','NOVR_LOW_INLAND=bounds'}.intersection(policy))
    if inland or {'NOVR_LOW_SEA=reference','NOVR_LOW_SEA=vertical'}.intersection(policy):
        route = 'inland' if inland else 'sea'
        if not copy_world or (root/'exit-code.txt').read_text().strip() != '0':
            raise ValueError('Low flight probe requires completed depth copy workload')
        with (root/f'{route}.csv').open() as f:
            rows = list(csv.DictReader(f))
        if not rows or len(rows) != len((root/'frames-ms.csv').read_text().splitlines())-1:
            raise ValueError('Missing low flight telemetry')
        threshold = 'vertical' if inland or 'NOVR_LOW_SEA=vertical' in policy else 'radial'
        blocked = ('nearby', 'crowded') if inland else ('sea level',)
        restores = resumes = 0
        for i,r in enumerate(rows):
            frame = int(r['frame'])
            height, radial, vertical = (float(r[k]) for k in ('height','radial','vertical'))
            if not (75 <= vertical <= radial < 1000 and radial >= 250):
                raise ValueError(f'Invalid clearance on frame {frame}')
            if 'NOVR_SIMULATED_STEAM_LINK=1' in policy and abs(radial - 281.75) > 1:
                raise ValueError('Unexpected change in the collider query radius')
            if r['status'] != 'clear' and r['status'] not in blocked:
                raise ValueError(f'Unexpected obstruction on frame {frame}')
            if abs(height-float(r[threshold])) > .002 and (height <= float(r[threshold])) != (r['status']=='sea level'):
                raise ValueError(f'Wrong water cutoff on frame {frame}')
            if i and rows[i-1]['skip'] != r['skip']:
                if r['skip'] == '0':
                    if r['status'] not in blocked:
                        raise ValueError(f'Shading restored away from threshold on frame {frame}')
                    restores += 1
                else:
                    resumes += 1
            if frame != i+int(rows[0]['frame']) or r['skip'] not in ('0','1'):
                raise ValueError('Incomplete low flight sequence')
            skips[frame] = r['skip']=='1'
            if skips[frame] and (r['status']!='clear' or float(r['height']) <= float(r[threshold])):
                raise ValueError('Skipped ambient occlusion below clearance')
        print(f'{route.title()} transitions restoring shading {restores}, resuming skips {resumes}')
        print(f"{route.title()} {threshold}, {sum(skips.values())}/{len(rows)} clear frames, "
              f"height {rows[0]['height']} to {rows[-1]['height']} m, "
              f"statuses {dict(Counter(r['status'] for r in rows))}")
    frames = defaultdict(list)
    invalid = 0
    with (root/'gpu-passes.csv').open() as f:
        for row in csv.DictReader(f):
            if row['frame'].startswith('#'):
                invalid += 1
                continue
            frames[int(row['frame'])].append((int(row['eye']), row['camera'], row['pass'],
                                                float(row['start_us']), float(row['end_us'])))
    if len(frames)<50 or invalid > .05*(len(frames)+invalid):
        raise ValueError(f"Incomplete timestamps {len(frames)} valid, {invalid} rejected")
    totals = []
    for frame, rows in frames.items():
        ambient = bool(skips) and not skips[frame]
        stages = Counter()
        last = 0
        marches = Counter()
        sky = set()
        for eye,cam,name,start,end in rows:
            if eye not in (0,1) or not last <= start <= end:
                raise ValueError(f"Out of order at {frame} {name}")
            stages['Gap before '+cam+' '+name] += (start-last)/1000
            label = name
            if cam == 'world' and name == 'DrawSkyboxPass':
                sky.add(eye)
            if cam == 'world' and name == 'DrawObjectsPass':
                label += ' after sky' if eye in sky else ' before sky'
            stages[cam+' '+label] += (end-start)/1000
            stages['Group '+category(cam, name)] += (end-start)/1000
            if adaptive and name == 'Volumetric Clouds Raymarch':
                phase = 'Coarse' if marches[eye] == 0 else 'Refine'
                stages[phase+' raymarch'] += (end-start)/1000
                marches[eye] += 1
            last = end
        for eye in range(2):
            for cam in ['world','cockpit']:
                names = [n for e,c,n,_,_ in rows if c==cam and e==eye]
                if names.count('DrawObjectsPass')!=2 or 'Draw Main Light Shadowmap' not in names:
                    raise ValueError(f'Incomplete geometry sequence {frame}/{eye} {names}')
                depth = 'DepthNormalOnlyPass' if ambient else 'Copy Depth' if copy_world else 'Draw Depth Only'
                expected = ([depth,'Volumetric Clouds Raymarch','NOVR Reconstruct Clouds',
                             'Volumetric Clouds Composite'] if cam=='world' else ['NOVR HUD','FinalBlitPass'])
                if any(names.count(n)!=(2 if adaptive and n=='Volumetric Clouds Raymarch' else 1) for n in expected):
                    raise ValueError(f'Unexpected {frame}/{eye} {cam} sequence {names}')
                if cam == 'world':
                    if not copy_world and 'Copy Depth' in names:
                        raise ValueError(f'Unexpected world depth resolve {frame}/{eye}')
                    if skips and (names.count('Blit SSAO') != int(ambient) or
                            names.count('DepthNormalOnlyPass') != int(ambient) or
                            names.count('Copy Depth') != int(not ambient) or 'Draw Depth Only' in names):
                        raise ValueError(f'Incorrect low flight depth path on {frame}/{eye}')
                    if copy_world and not ambient and ('Draw Depth Only' in names or
                            names.index('Copy Depth') != names.index('DrawObjectsPass') + 1 or
                            names.index('Copy Depth') >= names.index('Volumetric Clouds Raymarch')):
                        raise ValueError(f'Expected resolved depth before clouds {frame}/{eye}')
                    if adaptive:
                        start = names.index('Volumetric Clouds Raymarch')
                        if names[start:start+5] != ['Volumetric Clouds Raymarch','NOVR Cloud Edges',
                                                    'Volumetric Clouds Raymarch','NOVR Reconstruct Clouds',
                                                    'Volumetric Clouds Composite'] or 'NOVR Shared Sky' in names:
                            raise ValueError(f'Unexpected refinement sequence {frame}/{eye} {names}')
                    shared = shared_volume and eye == 1
                    if (names.count('Volumetric Clouds Depth') != int(not shared) or
                            names.count('NOVR Shared Extinction') != int(shared)):
                        raise ValueError(f'Unexpected extinction volume sequence {frame}/{eye} {names}')
        if abs(sum(v for k,v in stages.items() if not k.startswith('Group ') and
                   k not in ('Coarse raymarch','Refine raymarch')) - last/1000) > .001:
            raise ValueError('Time accounting mismatch')
        stages['Total graph'] = last/1000
        stages['Group between passes'] = sum(v for k,v in stages.items() if k.startswith('Gap'))
        totals.append(stages)
    if 'NOVR_TERRAIN_PACK=paired' in policy and 'NOVR_SIMULATED_MOTION=1' in policy:
        if (invalid or (root/'exit-code.txt').read_text().strip() != '0' or
                'verified 558 terrain buffer pairs, mixed=True' not in (root/'result.txt').read_text() or
                list(frames) != [min(frames)+10*i for i in range(len(frames))]):
            raise ValueError("Incomplete terrain format trial")
        print('Terrain format trial. Exclude mixed run from FPS comparisons.')
        groups = list(zip(*[iter(totals)]*4))
        groups = [group for group in groups if len({'world DepthNormalOnlyPass' in t for t in group}) == 1]
        if len(groups)<10:
            raise ValueError('Insufficient matched terrain groups')
        for key in ('world DepthNormalOnlyPass','world DrawObjectsPass before sky','Group clouds','Total graph'):
            delta = [(a[key]+d[key]-b[key]-c[key])*.5 for a,b,c,d in groups if key in a]
            if delta:
                print(f'{key} paired median saving {median(delta):.4f} ms, positive {sum(x>0 for x in delta)}/{len(delta)}')
    if 'NOVR_TEST_HORIZONTAL_SKY=paired' in policy:
        if invalid or (root/'exit-code.txt').read_text().strip() != '0':
            raise ValueError("Incomplete horizontal sky trial")
        for i,(frame,rows) in enumerate(frames.items()):
            shared = [eye for eye,cam,name,_,_ in rows if name == 'NOVR Shared Sky']
            if frame != min(frames)+10*i or shared != ([1] if i%4 in (1,2) else []):
                raise ValueError(f'Unexpected sharing schedule on frame {frame}')
        print('Wide right sky trial, independent vs shared. Exclude mixed run from FPS comparisons.')
        for key in ('world Volumetric Clouds Raymarch','Group clouds','Total graph'):
            groups = list(zip(*[iter([t[key] for t in totals])]*4))
            delta = [(a+d-b-c)*.5 for a,b,c,d in groups]
            print(f'{key} paired median saving {median(delta):.4f} ms, positive {sum(x>0 for x in delta)}/{len(delta)}')
    if 'NOVR_TERRAIN_SHADING=1' in policy:
        if ((root/'exit-code.txt').read_text().strip() != '0' or
                'Terrain shader cost probe' not in (root/'result.txt').read_text()):
            raise ValueError('Terrain survey did not finish')
        print("Terrain shader probe. Incomplete imagery. Exclude from delivery comparisons.")
        with (root/'terrain-shading.csv').open() as f:
            records = list(csv.DictReader(f))
        order = (0,1,2,2,1,0)
        expected = 558 if 'NOVR_INLAND=1' in policy else 576
        late = 'NOVR_LATE_TERRAIN=1' in policy
        if late and 'plainQueue=2499' not in (root/'terrain-material.txt').read_text().splitlines():
            raise ValueError('Missing late terrain control')
        if any(int(row['tiles']) != expected or int(row['arm']) != order[k%6] or
               int(row['frame']) != int(records[0]['frame'])+10*k for k,row in enumerate(records)):
            raise ValueError('Unexpected terrain survey order')
        indexed = dict(zip(frames,totals))
        if not set(frames).issubset({int(r['frame']) for r in records}):
            raise ValueError('Unmatched terrain frame')
        blocks = [[indexed.get(int(r['frame'])) for r in records[i:i+6]] for i in range(0,len(records)-5,6)]
        blocks = [b for b in blocks if all(b)]
        if len(blocks)<8:
            raise ValueError('Too few complete terrain comparisons')
        print(f'{len(blocks)} complete blocks. World draws per stereo pair in ms.')
        labels = ('late','stock','plain late') if late else ('stock','late','plain')
        if 'NOVR_TERRAIN_DISTANCE=1' in policy:
            labels = ('late', 'plain beyond 3 km', 'plain beyond 10 km')
            counts = [[int(r['plain']) for r in records if int(r['arm']) == arm] for arm in range(3)]
            if not late or any(counts[0]) or not (0 < min(counts[2]) <= max(counts[2]) < min(counts[1]) <= max(counts[1]) < expected):
                raise ValueError('Invalid distance probe tile counts')
            print('Plain tiles by arm', [(min(c),max(c)) for c in counts])
        for arm,name in enumerate(labels):
            def cost(block,j):
                return (block[j]['Group world draws'] + block[5-j]['Group world draws'])/2
            values = [cost(b,arm) for b in blocks]
            savings = [cost(b,0)-cost(b,arm) for b in blocks]
            print(f'{name} mean={mean(values):.3f} median={median(values):.3f} '
                  f'median paired saving={median(savings):+.3f} faster={sum(x>0 for x in savings)}/{len(blocks)}')
        if late:
            print('Plain late is a diagnostic substitution. Original detail is missing.')
        return
    # Attribute the difference between slow and normal graph samples by
    # conditioning every pass on the SAME frames, not summing pass p95s.
    slow = [s for s in totals if s['Total graph'] > 1000/90]
    fast = [s for s in totals if s['Total graph'] <= 1000/90]
    if slow and fast:
        def difference(key):
            return mean(s[key] for s in slow) - mean(s[key] for s in fast)
        groups = {key for s in totals for key in s if key.startswith('Group ')}
        extra = difference('Total graph')
        if abs(sum(map(difference,groups))-extra) > .001:
            raise ValueError('Conditional group accounting mismatch')
        print(f'Graph over 11.11 ms in {len(slow)}/{len(totals)} samples, mean difference {extra:.3f} ms')
        for key in sorted(groups,key=lambda k:-difference(k)):
            print(f'{key[6:]:42} {difference(key):+.4f} ms')
        print(f'  of which cloud raymarch difference {difference("world Volumetric Clouds Raymarch"):+.4f} ms')
        print(f'  world draws before sky difference {difference("world DrawObjectsPass before sky"):+.4f} ms')
    print(f'{len(frames)} stereo frames, {invalid} rejected. Times in ms per stereo pair.')
    print(f'{"Interval":48} {"mean":>8} {"p50":>8} {"p95":>8}')
    keys = set().union(*totals)
    for key in sorted(keys,key=lambda k:(k!='Total graph', not k.startswith('Group '), -sum(t[k] for t in totals), k)):
        values=[t[key] for t in totals]
        print(f'{key:48} {mean(values):8.4f} {median(values):8.4f} {quantiles(values,n=100,method="inclusive")[94]:8.4f}')


if __name__ == '__main__':
    analyze(Path(sys.argv[1]))
