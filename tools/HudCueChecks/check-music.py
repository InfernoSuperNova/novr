"""Verify normal dynamic playback in the private Inverno music fixture."""
from pathlib import Path
import re
import sys

previous = None
checks = 0
for line in Path(sys.argv[1]).read_text(errors='replace').splitlines():
    if '[NOVR Music] dsp=' not in line or 'inAircraft=True' not in line:
        continue
    if 'area=False' not in line or 'playing=True resumeTimer=' not in line:
        continue
    layers = re.findall(r'\[(\w+) playing=True virtual=False mute=False volume=([\d.,]+) sample=(\d+) enabled=True loaded=Loaded', line)
    if len(layers) != 3 or not any(float(volume.replace(',', '.')) > 0 for _, volume, _ in layers):
        raise SystemExit('Expected three playing layers and a nonzero mix. ' + line)
    samples = {name: int(sample) for name, _, sample in layers}
    if previous and any(previous.get(name) == sample for name, sample in samples.items()):
        raise SystemExit('Dynamic music playback is stationary. ' + line)
    previous = samples
    checks += 1
if checks < 3:
    raise SystemExit('Too few in-flight dynamic music observations')
print(f'All three music layers advancing in {checks} in-flight observations')
