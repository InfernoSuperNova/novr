"""Compare host pipeline creation calls with late submissions in simulated XR."""
from collections import Counter
import csv
from pathlib import Path
import runpy
import sys


def analyze(root):
    monado = runpy.run_path(str(Path(__file__).resolve().parents[1]/'monado-frames.py'))
    if (root/'exit-code.txt').read_text().strip() != '0' or (root/'interrupted.txt').exists():
        raise ValueError('Incomplete flight')
    monado['report'](root)
    start = (root/'measurement-start.txt').stat().st_mtime_ns - int((root/'clock-offset-ns.txt').read_text())
    end = start + round(sum(map(float,(root/'frames-ms.csv').read_text().splitlines()[1:]))*1e6)
    calls = []
    for path in root.glob('pipelines-*.csv'):
        with path.open() as stream:
            for row in csv.DictReader(stream):
                a,b = int(row['enter']),int(row['leave'])
                if a>b or int(row['count'])<1:
                    raise ValueError('Invalid pipeline event')
                calls.append((a,b,row['thread'],int(row['tid']),int(row['result'])))
    if not calls or not any(a<start for a,*_ in calls) or any(root.glob('queue-*.csv')):
        raise ValueError('Expected pipeline-only capture with startup calls')
    active = sorted(c for c in calls if c[1]>=start and c[0]<end)
    print(f'Pipeline creation calls {len(calls)}, during measurement {len(active)}')
    for thread,count in Counter(c[2] for c in active).most_common():
        group = [c for c in active if c[2]==thread]
        print(f'  {thread}: {count} calls, longest {max(b-a for a,b,*_ in group)/1e6:.3f} ms, '
              f'nonzero results {sum(c[-1]!=0 for c in group)}')
    slots,frames = [],{}
    for kind,f in monado['records']((root/'monado.pb').read_bytes()):
        key = f.get(1,0),f.get(2,0)
        if kind==3:
            slots.append((f[4],key))
        elif not f.get(14,0):
            frames[key] = f
    slots.sort()
    seen = set()
    print('Repeated frame successors with wait return to submit >8 ms. Overlap alone does not establish blocking.')
    for (_,prev),(t,key) in zip(slots,slots[1:]):
        if prev!=key or not start<=t<end or key in seen:
            continue
        seen.add(key)
        f = frames.get((key[0],key[1]+1))
        if not f or f[12]-f[10]<=8_000_000:
            continue
        overlap = Counter()
        for a,b,thread,tid,_ in active:
            dt = min(b,f[12])-max(a,f[10])
            if dt>0:
                overlap[thread,tid] += dt
        detail = ', '.join(f'{name}/{tid} {ns/1e6:.3f}' for (name,tid),ns in overlap.most_common())
        print(f'  +{(t-start)/1e9:.3f}s submit {(f[12]-f[10])/1e6:.2f} ms, '
              f'overlapping creation ms per thread {detail or "none"}')


if __name__ == '__main__':
    analyze(Path(sys.argv[1]))
