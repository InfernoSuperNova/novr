"""Per-frame CPU execution estimates in paired far-terrain omission blocks."""
from bisect import bisect_left
import csv
from pathlib import Path
import re
import runpy
from statistics import median, mean
import sys


def analyze(root):
    if (root/'exit-code.txt').read_text().strip() != '0' or (root/'interrupted.txt').exists():
        raise ValueError('Incomplete diagnostic')
    frames = runpy.run_path(str(Path(__file__).with_name('loop-times.py')))['read'](root)
    info = dict(re.findall(r'(\w+)=(\d+)',(root/'submission.txt').read_text()))
    if len(frames) != int(info['frames']) or int(info['far']) <= 0 or int(info['block']) != 24:
        raise ValueError('Incorrect trial metadata')
    start = (root/'measurement-start.txt').stat().st_mtime_ns
    with (root/'submission-cpu.csv').open() as f:
        reader = csv.reader(f)
        header = next(reader)
        if set(header) != {'UnityGfxDeviceW','dxvk-cs','main','time_ns'} or header.count('main') != 1:
            raise ValueError('Unexpected thread population')
        # DXVK can have separate contexts with identical thread names.
        data = []
        for row in reader:
            sample = {}
            for key,value in zip(header,row,strict=True):
                sample[key] = sample.get(key,0)+int(value)
            data.append(sample)
    stamps = [(int(row['time_ns'])-start)/1e6 for row in data]
    if min(b-a for a,b in zip(stamps,stamps[1:])) <= 0:
        raise ValueError('Clock discontinuity')
    cycles = []
    for base in range(0,len(frames)-95,96):
        blocks = []
        for i in range(base,base+96,24):
            # Leave four frames for the pipeline and omit both interval edges.
            lo,hi = i+4,i+20
            def sample(index):
                t = frames[index-1]['end']
                k = bisect_left(stamps,t)
                if not 0 < k < len(stamps) or stamps[k]-stamps[k-1] > 8:
                    raise ValueError('Missing CPU sample at block boundary')
                return min([k-1,k],key=lambda n:abs(stamps[n]-t))
            a,b = sample(lo),sample(hi)
            values = [(int(data[b][key])-int(data[a][key]))/1e6/(hi-lo)
                      for key in ('main','UnityGfxDeviceW','dxvk-cs')]
            values.append(mean(f['FinishFrameRendering'] for f in frames[lo:hi]))
            blocks.append(values)
        cycles.append(blocks)
    if len(cycles) < 5:
        raise ValueError('Too few complete cycles')
    print(f"{info['far']} far tiles, {len(cycles)} cycles. CPU ms/frame except final elapsed stage. No FPS inference.")
    for j,label in enumerate(('main','graphics','dxvk-cs','FinishFrameRendering')):
        a = [(group[0][j]+group[3][j])*.5 for group in cycles]
        b = [(group[1][j]+group[2][j])*.5 for group in cycles]
        delta = [u-v for u,v in zip(a,b)]
        print(f'{label}: full {mean(a):.3f} omitted {mean(b):.3f} median difference {median(delta):+.3f}, '
              f'positive {sum(d>0 for d in delta)}/{len(delta)}')


if __name__ == '__main__':
    analyze(Path(sys.argv[1]))
