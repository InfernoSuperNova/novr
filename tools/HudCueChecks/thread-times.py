"""Linux CPU accounting for one isolated Wine player, leaving scheduling unchanged."""
import csv
from pathlib import Path
import os
import sys
import time


def snapshot(pid):
    rows = {}
    for task in Path('/proc', str(pid), 'task').iterdir():
        try:
            name = (task/'comm').read_text().strip()
            run,ready,_ = map(int,(task/'schedstat').read_text().split())
            rows[task.name] = name, run, ready
        except FileNotFoundError:
            continue
    return rows


def sample():
    root = Path(os.environ['NOVR_TEST_WORK'])/'results'
    pid = os.getpid()
    # Stay attached to the game process across exec. The observer waits
    # for the actual measurement marker rather than profiling Wine startup.
    if os.fork():
        os.execvp(sys.argv[1], sys.argv[1:])
    while os.getppid() == pid and not (root/'measurement-start.txt').exists():
        time.sleep(.01)
    if os.getppid() != pid:
        return
    # Proton can leave start.exe as the parent. Select the process
    # writing this private player log, never a desktop game instance.
    launcher = pid
    candidates = []
    for proc in Path('/proc').glob('[0-9]*'):
        try:
            if 'nuclearoption' not in (proc/'comm').read_text().lower():
                continue
            if any(fd.resolve() == root/'Player.log' for fd in (proc/'fd').iterdir()):
                candidates.append(int(proc.name))
        except OSError:
            continue
    if len(candidates) != 1:
        raise ValueError(f'Expected one player writing this log, found {len(candidates)}')
    pid = candidates[0]
    start = time.monotonic_ns()
    before = snapshot(pid)
    probe = os.environ.get('NOVR_TEST_SUBMISSION') == '1'
    samples = []
    tasks = {tid:Path('/proc',str(pid),'task',tid,'schedstat') for tid,(name,_,_) in before.items()
             if int(tid)==pid or name in ('UnityGfxDeviceW','dxvk-cs')}
    while os.getppid() == launcher and not (root/'measurement-end.txt').exists():
        if probe:
            stamp = time.time_ns()
            samples.append([stamp]+[int(task.read_text().split()[0]) for task in tasks.values()])
        time.sleep(.003 if probe else .01)
    if os.getppid() != launcher:
        return
    after = snapshot(pid)
    elapsed = time.monotonic_ns()-start
    if not 11.9e9 < elapsed < 12.2e9:
        raise ValueError(f'Invalid sample length {elapsed}')
    if probe:
        with (root/'submission-cpu.csv').open('w') as f:
            writer = csv.writer(f)
            writer.writerow(['time_ns']+['main' if int(tid)==pid else before[tid][0] for tid in tasks])
            writer.writerows(samples)
    with (root/'thread-times.csv').open('w') as f:
        writer = csv.writer(f)
        writer.writerow(['tid','thread','elapsed_ns','cpu_ns','ready_ns','leader'])
        for tid,(name,cpu,ready) in before.items():
            if tid not in after or name != after[tid][0]:
                continue
            writer.writerow([tid,name,elapsed,after[tid][1]-cpu,after[tid][2]-ready,int(int(tid)==pid)])


if __name__ == '__main__':
    sample()
