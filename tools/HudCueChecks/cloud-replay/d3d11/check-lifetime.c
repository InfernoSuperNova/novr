// CPU-only test of the real command queue callbacks with a mock D3D11 context.
// No device creation or graphics driver calls.
#include "replay.c"
#include <stdio.h>

typedef ID3D11DeviceContext Ctx;
typedef ID3D11ShaderResourceView SRV;
typedef ID3D11UnorderedAccessView UAV;
static LONG dispatched, released;
static LONG depth_refs=1;
static HANDLE entered, resume, closing, closed;
static ULONG WINAPI release_context(Ctx *c) { InterlockedIncrement(&released); return 0; }
static ULONG WINAPI release_buffer(ID3D11Buffer *b) { return 0; }
static ULONG WINAPI release_mask(UAV *v) { return 0; }
static ULONG WINAPI retain_depth(SRV *v) { return InterlockedIncrement(&depth_refs); }
static ULONG WINAPI drop_depth(SRV *v) { return InterlockedDecrement(&depth_refs); }
static void WINAPI get_cb(Ctx *c, UINT start, UINT n, ID3D11Buffer **out) { *out=NULL; }
static void WINAPI set_cb(Ctx *c, UINT start, UINT n, ID3D11Buffer *const *in) {}
static void WINAPI get_srv(Ctx *c, UINT start, UINT n, SRV **out) { memset(out,0,n*sizeof(*out)); }
static void WINAPI set_srv(Ctx *c, UINT start, UINT n, SRV *const *in) {}
static void WINAPI get_uav(Ctx *c, UINT start, UINT n, UAV **out) { *out=NULL; }
static void WINAPI set_uav(Ctx *c, UINT start, UINT n, UAV *const *in, const UINT *counts) {}
static void WINAPI get_shader(Ctx *c, ID3D11ComputeShader **s, ID3D11ClassInstance **i, UINT *n) { *s=NULL; }
static void WINAPI set_shader(Ctx *c, ID3D11ComputeShader *s, ID3D11ClassInstance *const *i, UINT n) {}
static void WINAPI update(Ctx *c, ID3D11Resource *r, UINT slot, const D3D11_BOX *b, const void *p, UINT row, UINT slice) {}
static void WINAPI draw(Ctx *c, UINT x, UINT y, UINT z) {
    InterlockedIncrement(&dispatched);
    if (entered) {
        SetEvent(entered);
        if (WaitForSingleObject(resume,5000)!=WAIT_OBJECT_0) ExitProcess(8);
    }
}

static void open_mock(void) {
    static ID3D11DeviceContextVtbl methods={
        .Release=release_context, .CSGetConstantBuffers=get_cb, .CSSetConstantBuffers=set_cb,
        .CSGetShaderResources=get_srv, .CSSetShaderResources=set_srv, .CSGetShader=get_shader,
        .CSSetShader=set_shader, .CSGetUnorderedAccessViews=get_uav, .CSSetUnorderedAccessViews=set_uav,
        .UpdateSubresource=update, .Dispatch=draw
    };
    static ID3D11BufferVtbl buffers={.Release=release_buffer};
    static ID3D11UnorderedAccessViewVtbl masks={.Release=release_mask};
    static Ctx fake={&methods};
    static ID3D11Buffer cb={&buffers};
    static UAV mask={&masks};
    ctx=&fake;
    uniforms=&cb;
    traceDepth=&mask;
    singleSky=1;
}

static DWORD WINAPI rendering(void *p) { reproject(0,p); return 0; }
static DWORD WINAPI shutdown_renderer(void *p) {
    SetEvent(closing);
    close_trial();
    SetEvent(closed);
    return 0;
}

int main(void) {
    Projection pose={0};
    ID3D11ShaderResourceViewVtbl views={.AddRef=retain_depth, .Release=drop_depth};
    SRV depth={&views};
    if (new_pose(&pose,NULL)) return 9;
    open_mock();
    void *old[3];
    for(int eye=0;eye<3;eye++) if(!(old[eye]=new_pose(&pose,&depth))) return 2;
    if(depth_refs!=4) return 10;
    close_trial();
    open_mock();
    for(int eye=0;eye<3;eye++) reproject(eye,old[eye]);
    printf("Stale dispatches %ld\n",dispatched);
    if(dispatched || depth_refs!=1) return 3;
    reproject(-1,new_pose(&pose,&depth));
    for(int eye=0;eye<3;eye++) reproject(eye,new_pose(&pose,eye==0 ? &depth : NULL));
    if(dispatched!=3 || released!=1 || depth_refs!=1 || direct_dispatches()!=1) return 4;
    entered=CreateEventW(NULL,TRUE,FALSE,NULL);
    resume=CreateEventW(NULL,TRUE,FALSE,NULL);
    closing=CreateEventW(NULL,TRUE,FALSE,NULL);
    closed=CreateEventW(NULL,TRUE,FALSE,NULL);
    HANDLE threads[2];
    threads[0]=CreateThread(NULL,0,rendering,new_pose(&pose,&depth),0,NULL);
    if(WaitForSingleObject(entered,5000)!=WAIT_OBJECT_0) return 5;
    threads[1]=CreateThread(NULL,0,shutdown_renderer,NULL,0,NULL);
    if(WaitForSingleObject(closing,5000)!=WAIT_OBJECT_0 ||
       WaitForSingleObject(closed,100)!=WAIT_TIMEOUT || released!=1) return 6;
    SetEvent(resume);
    if(WaitForMultipleObjects(2,threads,TRUE,5000)!=WAIT_OBJECT_0 ||
       dispatched!=4 || released!=2 || ctx || uniforms || traceDepth || depth_refs!=1) return 7;
    puts("Current left, right and mask dispatched. Teardown waited for in-flight draw.");
    return 0;
}
