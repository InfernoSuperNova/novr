"""Instrument only the pinned, private Monado build for long-stall diagnosis."""
from pathlib import Path

def patch(path, edits):
    src = path.read_text()
    for marker, replacement in edits:
        if src.count(marker) != 1:
            raise ValueError(f"Expected one {marker!r} in {path}")
        src = src.replace(marker, replacement)
    path.write_text(src)


base = Path('src/xrt')
loop = base/'compositor/multi/comp_multi_system.c'
headers = '#include <stdio.h>\n#include <unistd.h>\n#include <sys/syscall.h>\n'
begin = 'os_thread_helper_name(&msc->oth, "Multi Client Module");'
edits = [
    ('static void\nwait_frame(', headers + 'static int64_t\nwait_frame('),
    ('XRT_COMPOSITOR_FRAME_POINT_WOKE, now_ns);', 'XRT_COMPOSITOR_FRAME_POINT_WOKE, now_ns);\n\treturn now_ns;'),
    (begin, begin + r'''
    const long novr_tid = syscall(SYS_gettid);
    fprintf(stderr, "NOVR_COMPOSITOR tid=%ld\n", novr_tid);
    int64_t last_end = 0;
    '''),
    ('wait_frame(&sleeper, xc, frame_id, wake_up_time_ns);',
     'int64_t actual = wait_frame(&sleeper, xc, frame_id, wake_up_time_ns);')
]
for name, marker in [
    ('start', '// Get the information for the next frame.'),
    ('predicted', '// Do this as soon as we have the new display time.'),
    ('sleep_start', '// Now we can wait.'),
    ('pacing', 'xrt_comp_begin_frame(xc, frame_id);'),
    ('transfer', 'transfer_layers_locked(msc, predicted_display_time_ns, frame_id);'),
    ('commit', 'xrt_comp_layer_commit(xc, XRT_GRAPHICS_SYNC_HANDLE_INVALID);')
]:
    edits.append((marker, f'int64_t novr_{name} = os_monotonic_get_ns();\n\t\t{marker}'))
end = '// Re-lock the thread for check in while statement.'
edits.append((end, r'''
        int64_t finished = os_monotonic_get_ns();
        if (last_end && (finished - last_end > 20000000 || actual - wake_up_time_ns > 5000000 ||
                         frame_id % 120 == 0)) {
            fprintf(stderr, "NOVR_WAKE %lld %lld %lld %lld %lld %lld %lld %lld %lld %lld %lld\n",
                    (long long)frame_id, (long long)last_end, (long long)novr_start,
                    (long long)novr_predicted, (long long)novr_sleep_start, (long long)wake_up_time_ns,
                    (long long)actual, (long long)novr_pacing, (long long)novr_transfer,
                    (long long)novr_commit, (long long)finished);
        }
        last_end = finished;
        ''' + end))
patch(loop, edits)

lock = 'os_mutex_lock(&g_file_mutex);\n\n\tfwrite'
unlock = 'os_mutex_unlock(&g_file_mutex);\n}\n\nstatic void\nwrite_version'
patch(base/'auxiliary/util/u_metrics.c', [
    ('#include <stdio.h>', headers + '#include "os/os_time.h"'),
    (lock, '''int64_t request = os_monotonic_get_ns();
    os_mutex_lock(&g_file_mutex);
    int64_t acquired = os_monotonic_get_ns();
    fwrite'''),
    (unlock, r'''int64_t done = os_monotonic_get_ns();
    os_mutex_unlock(&g_file_mutex);
    if (done - request > 5000000) {
        fprintf(stderr, "NOVR_METRIC %ld %lld %lld %lld\n", syscall(SYS_gettid),
                (long long)request, (long long)acquired, (long long)done);
    }
}

static void
write_version''')
])
