"""Estimate gaps in the isolated DXVK graphics queue, never global device idle."""
import csv
from bisect import bisect_right
from pathlib import Path
from statistics import median
import runpy
import sys

records = runpy.run_path(str(Path(__file__).resolve().parents[1]/'monado-frames.py'))['records']


def analyze(root):
    if (root/'exit-code.txt').read_text().strip() != '0' or (root/'interrupted.txt').exists():
        raise ValueError('Incomplete or interrupted flight')
    start = (root/'measurement-start.txt').stat().st_mtime_ns-int((root/'clock-offset-ns.txt').read_text())
    intervals = list(map(float,(root/'frames-ms.csv').read_text().splitlines()[1:]))
    end = start+round(sum(intervals)*1e6)
    if end-start < 11e9:
        raise ValueError('Short flight')
    queues = []
    for path in root.glob('queue-*.csv'):
        with path.open() as f:
            lines = f.readlines()
        # The player may exit without flushing the final shutdown records.
        if lines and not lines[-1].endswith('\n'):
            lines.pop()
        rows = [(kind,*map(int,fields)) for kind,*fields in list(csv.reader(lines))[1:]]
        batches = [row for row in rows if row[0]!='clock']
        if not any(start < r[1] < end for r in batches):
            continue
        clocks = [(cpu,cpu-gpu,dev) for k,gpu,cpu,dev,_,_ in rows if k=='clock']
        queues.append((batches,clocks))
    if len(queues)!=1:
        raise ValueError(f'Expected one active instrumented graphics queue, found {len(queues)}')
    batches,clocks = queues[0]
    if batches[0][1]>start or batches[-1][1]<end or len(clocks)<2:
        raise ValueError('Missing queue trace boundaries')
    # Clock samples bracket the submissions with a rolling query readback delay.
    # Interpolate offsets in integer nanoseconds to avoid epoch precision loss.
    def offset(t):
        i=bisect_right(clocks,(t,))-1
        if not 0<=i<len(clocks)-1:
            raise ValueError('Uncalibrated timestamp')
        a,x,u=clocks[i]
        b,y,v=clocks[i+1]
        if max(u,v)>20000 or b-a>1e9 or abs(x-y)>50000:
            raise ValueError('Unstable device clock correlation')
        return x+(y-x)*(t-a)//(b-a)

    waits=sorted((f[9],f[10]) for kind,f in records((root/'monado.pb').read_bytes())
                 if kind==2 and not f.get(14,0) and 9 in f and 10 in f)
    if abs(sum(start<=b<end for _,b in waits)-len(intervals))>3 or any(
            b>c for (_,b),(c,_) in zip(waits,waits[1:])):
        raise ValueError('Missing or overlapping XR waits')
    def waiting(a,b):
        i=max(0,bisect_right(waits,(a,))-1)
        total=0
        while i<len(waits) and waits[i][0]<b:
            x,y=waits[i]
            total+=max(0,min(b,y)-max(a,x))
            i+=1
        return total

    uncovered=[]
    gaps=host=driver=queued=paced=0
    count=0
    last=0
    for kind,enter,leave,top,bottom,n in batches:
        if enter<start-100000000 or enter>end+100000000:
            continue
        if kind!='batch' or leave<enter or top>bottom:
            raise ValueError('Lost or invalid timestamp')
        delta=offset(enter)
        top+=delta
        bottom+=delta
        if top<enter-20000 or bottom<last-20000:
            raise ValueError('Out-of-order GPU times')
        if not last and bottom>start:
            raise ValueError('No preceding completion')
        a=max(last,start)
        b=min(top,end)
        last=max(last,bottom)
        if b>a:
            gaps+=b-a
            h=max(a,min(b,enter))
            d=max(h,min(b,leave))
            uncovered.append((a,h,d,b))
            host+=h-a
            driver+=d-h
            queued+=b-d
            paced+=waiting(a,h)
        count+=start<=enter<end
    if last<end or count<len(intervals):
        raise ValueError('Incomplete submission coverage')
    print(f'{count} submissions, {len(intervals)} Unity frames, {(end-start)/1e9:.3f}s')
    for label,ns in [('GPU batch spans',end-start-gaps),('Between GPU batches',gaps),
                     ('  Before next submit',host),('    Overlaps XR prediction to wait return',paced),
                     ('    Outside XR wait',host-paced),('  Inside submit call',driver),
                     ('  After submit returned',queued)]:
        print(f'{label:43s} {ns/len(intervals)/1e6:6.3f} ms/frame {ns/(end-start):6.2%}')


    # Compare identical display periods. Separate missed system wakeups
    # from repeated app frames, and avoid assigning submissions to a frame.
    policy = (root/'xr-policy.txt').read_text().splitlines()
    if 'NOVR_SIMULATED_HZ=90' not in policy:
        return
    slots = sorted((f[4], f.get(1,0), f.get(2,0)) for kind,f in records((root/'monado.pb').read_bytes())
                   if kind == 3 and start <= f[4] < end)
    samples = {False:[],True:[]}
    j = excluded = 0
    for (lo,s1,f1),(hi,s2,f2) in zip(slots,slots[1:]):
        if s1 != s2 or not .9e9/90 <= hi-lo <= 1.1e9/90:
            excluded += 1
            continue
        while j < len(uncovered) and uncovered[j][3] <= lo:
            j += 1
        k = j
        before = inside = after = xr = 0
        while k < len(uncovered) and uncovered[k][0] < hi:
            a,h,d,b = (min(hi,max(lo,t)) for t in uncovered[k])
            before += h-a
            inside += d-h
            after += b-d
            xr += waiting(a,h)
            k += 1
        samples[f1==f2].append((hi-lo-before-inside-after, before-xr, xr, inside, after))
    print(f'90 Hz selection intervals within 10% of nominal, excluded {excluded} irregular intervals')
    for repeat,group in samples.items():
        if group:
            labels = ('batch spans','pre-submit outside XR wait','pre-submit during XR wait','in submit','queued gap')
            times = ', '.join(f'{key} {median(values)/1e6:.3f}' for key,values in zip(labels,zip(*group)))
            print(f'  {"repeat" if repeat else "distinct"} n={len(group)} median ms, {times}')


if __name__=='__main__':
    analyze(Path(sys.argv[1]))
