// Use the original vertices and keep tile boundaries fixed.
#include "meshoptimizer.h"

extern "C" __declspec(dllexport) int reduce_terrain(unsigned short* output,
    const unsigned short* indices, int count, const float* vertices,
    int vertex_count, int stride, float error, float* actual)
{
    return int(meshopt_simplify(output, indices, count, vertices, vertex_count,
        stride, count/4, error, meshopt_SimplifyLockBorder | meshopt_SimplifyErrorAbsolute, actual));
}
