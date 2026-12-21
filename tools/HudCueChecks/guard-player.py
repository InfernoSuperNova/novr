"""Yield the GPU if a separate Nuclear Option instance starts during a test."""
from pathlib import Path
import os
import subprocess
import sys


def foreign_player(work):
    # Proton may start a second process for the same private player.
    private = os.fsencode(work.resolve())
    for pid in subprocess.run(['pgrep', '-ix', 'NuclearOption.e|NuclearOption.exe|NuclearOption'],
                              capture_output=True, text=True).stdout.split():
        proc = Path('/proc', pid)
        try:
            if private in (proc/'cmdline').read_bytes() or (proc/'cwd').samefile(work/'player'):
                continue
        except FileNotFoundError:
            continue
        except PermissionError:
            pass
        return pid
    return None


def guard(work, command):
    def interrupted(pid):
        message = f'Benchmark invalidated by a separate game process (PID {pid})'
        (work/'results'/'interrupted.txt').write_text(message+'\n')
        print(message, file=sys.stderr)
        return 2

    pid = foreign_player(work)
    if pid:
        return interrupted(pid)
    # GNU timeout owns a dedicated process group and forwards TERM to the
    # fixture. Never signal a PID obtained from the system-wide lookup.
    with subprocess.Popen(command) as child:
        while True:
            try:
                return child.wait(timeout=.5)
            except subprocess.TimeoutExpired:
                pid = foreign_player(work)
                if pid:
                    child.terminate()
                    return interrupted(pid)


if __name__ == '__main__':
    sys.exit(guard(Path(os.environ['NOVR_TEST_WORK']), sys.argv[1:]))
