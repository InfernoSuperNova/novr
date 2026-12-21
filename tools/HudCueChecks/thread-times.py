"""Linux CPU accounting with optional affinity for the private Wine player."""
import csv
from pathlib import Path
import os
import re
import sys
import time


def affinity_sample(pid, allowed):
    seen = set()
    count = 0
    escaped = 0
    for task in Path('/proc', str(pid), 'task').iterdir():
        try:
            mask = os.sched_getaffinity(int(task.name))
        except ProcessLookupError:
            continue
        count += 1
        seen.update(mask)
        escaped += int(not mask <= allowed)
    return count, escaped, ' '.join(map(str, sorted(seen)))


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
    selected = os.getenv('NOVR_PLAYER_CPUS')
    allowed = os.sched_getaffinity(0)
    if selected and selected != 'all':
        requested = set(map(int, selected.split(',')))
        if not requested <= allowed:
            raise ValueError('CPU list outside launcher affinity')
        allowed = requested
    # Stay attached to the game process across exec. The observer waits
    # for the actual measurement marker rather than profiling Wine startup.
    if os.fork():
        if selected and selected != 'all':
            os.sched_setaffinity(0, allowed)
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
    sustained = os.environ.get('NOVR_SUSTAINED') == '1'
    samples = []
    schedule = []
    masks = []
    next_check = start
    # DXVK can create a second device with identically named idle workers.
    workers = {('main' if int(tid)==pid else f'{name}:{tid}'): Path('/proc',str(pid),'task',tid,'schedstat')
               for tid,(name,_,_) in before.items()
               if int(tid)==pid or name in ('UnityGfxDeviceW','dxvk-cs','dxvk-submit','dxvk-queue','dxvk-frame')}
    # The in-process runtime can inherit the player's thread name under Wine.
    # Only use TIDs reported by the diagnostic runtime in this isolated run.
    if sustained:
        log = (root/'wine.log').read_text(errors='replace')
        for tid in sorted(set(re.findall(r'NOVR_COMPOSITOR tid=(\d+)', log)) & before.keys()):
            workers[f'compositor:{tid}'] = Path('/proc', str(pid), 'task', tid, 'schedstat')
    idle_samples = []
    main_index = 2+2*list(workers).index('main') if sustained else None
    origin = (root/'measurement-start.txt').stat().st_mtime_ns
    tasks = {tid:Path('/proc',str(pid),'task',tid,'schedstat') for tid,(name,_,_) in before.items()
             if int(tid)==pid or name in ('UnityGfxDeviceW','dxvk-cs')}
    while os.getppid() == launcher and not (root/'measurement-end.txt').exists():
        if selected and time.monotonic_ns() >= next_check:
            stamp = time.monotonic_ns()
            masks.append([(stamp-start)/1e9, *affinity_sample(pid, allowed)])
            next_check = stamp + 1000000000
        if probe:
            stamp = time.time_ns()
            samples.append([stamp]+[int(task.read_text().split()[0]) for task in tasks.values()])
        if sustained:
            row = [time.time_ns()-origin, time.monotonic_ns()]
            for task in workers.values():
                row.extend(map(int,task.read_text().split()[:2]))
            row.append(time.monotonic_ns()-row[1])
            schedule.append(row)
            # Only inspect sleeping threads when main has barely run in ~30 ms.
            if len(schedule)>6 and row[main_index]-schedule[-7][main_index] < 100000:
                waiting = []
                for tid,(name,_,_) in before.items():
                    if f'compositor:{tid}' not in workers and name != before[str(pid)][0] and name not in ('UnityGfxDeviceW','dxvk-cs','dxvk-submit','dxvk-queue'):
                        continue
                    try:
                        wait = Path('/proc',str(pid),'task',tid,'wchan').read_text().strip()
                    except OSError:
                        wait = 'unknown'
                    waiting.append(f'{tid}={wait}')
                idle_samples.append([row[0], ' '.join(waiting)])
        time.sleep(.003 if probe else .005 if sustained else .01)
    if os.getppid() != launcher:
        return
    after = snapshot(pid)
    elapsed = time.monotonic_ns()-start
    if selected:
        with (root/'cpu-affinity.csv').open('w') as f:
            writer = csv.writer(f)
            writer.writerow(['seconds','threads','outside','allowed_union'])
            writer.writerows(masks)
    duration = 60e9 if sustained else 12e9
    if not duration-.1e9 < elapsed < duration+.2e9:
        raise ValueError(f'Invalid sample length {elapsed}')
    if sustained:
        with (root/'idle-samples.csv').open('w') as f:
            writer = csv.writer(f)
            writer.writerow(['elapsed_ns','thread_waits'])
            writer.writerows(idle_samples)
        with (root/'schedule.csv').open('w') as f:
            writer = csv.writer(f)
            writer.writerow(['elapsed_ns','monotonic_ns'] +
                            [k+'_'+field for k in workers for field in ('run','ready')] + ['read_ns'])
            writer.writerows(schedule)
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
