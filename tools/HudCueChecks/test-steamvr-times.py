"""Exercise the live analyzer without starting SteamVR or opening a display."""
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory

analyzer = Path(__file__).with_name('steamvr-times.py')
header = 'index,vsync_s,presents,missed,dropped,flags,pre_ms,post_ms,total_ms,compositor_ms,client_ms,elevation'
records = [f'{i},{938.7+i/120:.9f},1,0,0,0,5,1,7,1,8,level' for i in range(7201)]
with TemporaryDirectory() as directory:
    root = Path(directory)

    def check(lines, *required, valid=True, status='complete'):
        (root/'frames.csv').write_text('\n'.join([header, *lines])+'\n')
        (root/'status.txt').write_text('scene pid=123 refresh=120.00 Hz\nflight requested=60s\n'
                                       f'{status} records={len(lines)}\n')
        run = subprocess.run([sys.executable, str(analyzer), '--flight', directory],
                             capture_output=True, text=True)
        assert (run.returncode == 0) == valid, run.stdout+run.stderr
        for phrase in required:
            assert phrase in run.stdout+run.stderr, run.stdout+run.stderr

    check(records, '120.00 distinct', '591/591 above 90', 'min/max 120/120')
    mixed = records.copy()
    for i in range(120, 240):
        mixed[i] = mixed[i].replace(',1,0,0,0,5', f',{2*(i%2)},0,0,0,5')
    check(mixed, '119.00 distinct', 'Extra presentations 60', 'min/max 60/120')
    check(records[:-1], 'Short sample', valid=False)
    check(records[:50]+records[51:], 'Missing frame indices', valid=False)
    check(records, 'Missing completed', valid=False, status='interrupted')
    reversed_time = records.copy()
    reversed_time[1] = '1,938.699990,1,0,0,0,5,1,7,1,8,level'
    check(reversed_time, 'Clamped 1')
    reversed_time[1] = '1,938.69,1,0,0,0,5,1,7,1,8,level'
    check(reversed_time, 'Reversed compositor timestamps', valid=False)
print('SteamVR record checks passed')
