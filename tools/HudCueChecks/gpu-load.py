"""Flag concurrent GPU activity inside a timed flight, without correcting FPS."""
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from statistics import mean
import sys


def report(root):
    start = (root/'measurement-start.txt').stat().st_mtime
    end = start + sum(map(float,(root/'frames-ms.csv').read_text().splitlines()[1:]))/1000
    frames = defaultdict(dict)
    for line in (root/'gpu-load.txt').read_text().splitlines():
        row = line.split()
        if len(row) < 12 or row[0].startswith('#'):
            continue
        stamp = datetime.strptime(' '.join(row[:2]),'%Y%m%d %H:%M:%S').replace(tzinfo=timezone.utc).timestamp()
        # Nominal one-second samples, integer timestamps. Exclude both edges.
        if start+1 <= stamp <= end-1 and row[5].isdigit():
            frames[stamp][row[3]] = (row[11],int(row[5]),int(row[6]) if row[6].isdigit() else None)
    player = []
    memory = []
    competitors = defaultdict(list)
    for sample in frames.values():
        for name,sm,mem in sample.values():
            if name.startswith('NuclearOption'):
                player.append(sm)
                if mem is not None:
                    memory.append(mem)
            elif sm:
                competitors[name].append(sm)
    if len(player)<(end-start)*.6:
        raise ValueError("Insufficient NVIDIA player samples on GPU 0")
    print(f'GPU 0 player SM usage {min(player)}–{max(player)}%, mean {mean(player):.1f}% over {len(player)} interior samples')
    if memory:
        print(f'Player memory activity {min(memory)}–{max(memory)}%, mean {mean(memory):.1f}% over {len(memory)} samples (pmon mem, not bandwidth)')
    for name,vals in sorted(competitors.items()):
        print(f'Concurrent GPU activity {name} in {len(vals)} samples, peak {max(vals)}% SM')


if __name__ == '__main__':
    report(Path(sys.argv[1]))
