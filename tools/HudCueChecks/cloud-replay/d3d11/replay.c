// Private diagnostic module. Unity owns all textures and the device.
// The command buffer calls dispatch on Unity's render thread between passes.
#define COBJMACROS
#include <windows.h>
#include <d3d11_1.h>
#define API __declspec(dllexport)
#define DROP(type,x) do { if (x) { type##_Release(x); x=NULL; } } while(0)
static ID3D11DeviceContext *ctx;
#ifndef NOVR_TIMERS_ONLY
static const unsigned char spatial[] = {
#include "Reconstruct.inc"
};
static const unsigned char interleaved[] = {
#include "Interleave.inc"
};

static const unsigned char adaptive[] = {
#include "Adaptive.inc"
};
static ID3D11ShaderResourceView *fine;
static D3D11_TEXTURE2D_DESC packedSize, fullSize, sceneSize;
static ID3D11ComputeShader *shader;
static ID3D11ShaderResourceView *inputs[2];
static ID3D11UnorderedAccessView *output, *traceDepth;
static volatile LONG calls, directCalls;
// Unity can deliver a recorded event after the main thread retires its
// renderer. Never let that event use the next renderer's textures.
static SRWLOCK resources = SRWLOCK_INIT;
static LONG64 generation;


static void close_history(void);
API void close_trial(void) {
    AcquireSRWLockExclusive(&resources);
    ++generation;
    close_history();
    DROP(ID3D11ShaderResourceView,fine);
    DROP(ID3D11ShaderResourceView,inputs[0]);
    DROP(ID3D11ShaderResourceView,inputs[1]);
    DROP(ID3D11UnorderedAccessView,traceDepth);
    DROP(ID3D11UnorderedAccessView,output);
    DROP(ID3D11ComputeShader,shader);
    DROP(ID3D11DeviceContext,ctx);
    ReleaseSRWLockExclusive(&resources);
}

API int horizontal_sky_version(void) {return 3;}
API int aligned_depth_version(void) {return 1;}
API int dispatches(void) {return InterlockedCompareExchange(&calls,0,0);}

API HRESULT prepare_cloud(ID3D11Texture2D *clouds, ID3D11Texture2D *depth, ID3D11Texture2D *result,
                    int history, ID3D11Texture2D *detail) {
    ID3D11Device *dev=NULL;
    if (!clouds || !depth || !result || ctx) return E_INVALIDARG;
    ID3D11Texture2D_GetDesc(clouds,&packedSize);
    ID3D11Texture2D_GetDesc(result,&fullSize);
    ID3D11Texture2D_GetDesc(depth,&sceneSize);
    UINT scale=detail ? 4 : (history && packedSize.Width==fullSize.Width ? 1 : 2);
    if (fullSize.Width*4!=sceneSize.Width || fullSize.Height*4!=sceneSize.Height ||
        packedSize.Width!=(fullSize.Width+scale-1)/scale || packedSize.Height!=(fullSize.Height+scale-1)/scale)
        return E_INVALIDARG;
    // Unity can provide typeless storage. An inferred UNORM view preserves
    // bits on a straight copy but interpolates encoded halves across the sky.
    D3D11_SHADER_RESOURCE_VIEW_DESC colorRead={.Format=DXGI_FORMAT_R16G16B16A16_FLOAT,
        .ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D};
    colorRead.Texture2D.MipLevels=1;
    D3D11_SHADER_RESOURCE_VIEW_DESC depthRead=colorRead;
    depthRead.Format=DXGI_FORMAT_R32_FLOAT;
    D3D11_UNORDERED_ACCESS_VIEW_DESC colorWrite={.Format=DXGI_FORMAT_R16G16B16A16_FLOAT,
        .ViewDimension=D3D11_UAV_DIMENSION_TEXTURE2D};
    ID3D11Texture2D_GetDevice(clouds,&dev);
    calls=directCalls=0;
    HRESULT hr=ID3D11Device_CreateComputeShader(dev,detail ? adaptive : history ? interleaved : spatial,
        detail ? sizeof(adaptive) : history ? sizeof(interleaved) : sizeof(spatial),NULL,&shader);
    if (SUCCEEDED(hr)) hr=ID3D11Device_CreateShaderResourceView(dev,(ID3D11Resource*)clouds,&colorRead,&inputs[0]);
    if (SUCCEEDED(hr)) hr=ID3D11Device_CreateShaderResourceView(dev,(ID3D11Resource*)depth,&depthRead,&inputs[1]);
    if (SUCCEEDED(hr)) hr=ID3D11Device_CreateUnorderedAccessView(dev,(ID3D11Resource*)result,&colorWrite,&output);
    if (detail && SUCCEEDED(hr)) hr=ID3D11Device_CreateShaderResourceView(dev,(ID3D11Resource*)detail,&colorRead,&fine);
    if (SUCCEEDED(hr)) ID3D11Device_GetImmediateContext(dev,&ctx);
    ID3D11Device_Release(dev);
    if (FAILED(hr)) close_trial();
    return hr;
}
static void WINAPI dispatch(int id) {
    if (!ctx || (id!=0 && id!=1)) return;
    const D3D11_TEXTURE2D_DESC *size=id ? &packedSize : &fullSize;
    ID3D11ComputeShader *prior=NULL;
    ID3D11ShaderResourceView *srvs[2]={NULL,NULL};
    ID3D11UnorderedAccessView *uav=NULL;
    ID3D11DeviceContext_CSGetShader(ctx,&prior,NULL,NULL);
    ID3D11DeviceContext_CSGetShaderResources(ctx,0,2,srvs);
    ID3D11DeviceContext_CSGetUnorderedAccessViews(ctx,0,1,&uav);
    ID3D11DeviceContext_CSSetShader(ctx,shader,NULL,0);
    ID3D11DeviceContext_CSSetShaderResources(ctx,0,2,inputs);
    ID3D11DeviceContext_CSSetUnorderedAccessViews(ctx,0,1,&output,NULL);
    ID3D11DeviceContext_Dispatch(ctx,(size->Width+7)/8,(size->Height+7)/8,1);
    ID3D11DeviceContext_CSSetUnorderedAccessViews(ctx,0,1,&uav,NULL);
    ID3D11DeviceContext_CSSetShaderResources(ctx,0,2,srvs);
    ID3D11DeviceContext_CSSetShader(ctx,prior,NULL,0);
    DROP(ID3D11ShaderResourceView,srvs[0]);
    DROP(ID3D11ShaderResourceView,srvs[1]);
    DROP(ID3D11UnorderedAccessView,uav);
    DROP(ID3D11ComputeShader,prior);
    InterlockedIncrement(&calls);
}
API void *callback(void) {return (void*)dispatch;}

typedef struct { float data[20]; } Projection;
static ID3D11Buffer *uniforms;
static ID3D11Texture2D *eyes[2], *scratch;
static ID3D11ShaderResourceView *previous[2];
static ID3D11UnorderedAccessView *next;
// The full High grid only reuses left-eye sky in the same frame.
static int singleSky;
static void close_history(void) {
    singleSky=0;
    DROP(ID3D11UnorderedAccessView,next);
    DROP(ID3D11Texture2D,scratch);
    for(int i=0;i<2;i++){
        DROP(ID3D11ShaderResourceView,previous[i]);
        DROP(ID3D11Texture2D,eyes[i]);
    }
    DROP(ID3D11Buffer,uniforms);
}
static HRESULT init_history(ID3D11Texture2D *mask, int skyOnly) {
    if(!ctx || uniforms) return E_INVALIDARG;
    ID3D11Device *dev=NULL;
    ID3D11DeviceContext_GetDevice(ctx,&dev);
    D3D11_BUFFER_DESC cb={.ByteWidth=sizeof(Projection),.BindFlags=D3D11_BIND_CONSTANT_BUFFER};
    HRESULT hr=ID3D11Device_CreateBuffer(dev,&cb,NULL,&uniforms);
    D3D11_UNORDERED_ACCESS_VIEW_DESC maskWrite={.Format=DXGI_FORMAT_R32_FLOAT,
        .ViewDimension=D3D11_UAV_DIMENSION_TEXTURE2D};
    if(mask && SUCCEEDED(hr)) hr=ID3D11Device_CreateUnorderedAccessView(dev,(ID3D11Resource*)mask,&maskWrite,&traceDepth);
    D3D11_TEXTURE2D_DESC desc={.Width=fullSize.Width,.Height=fullSize.Height,.MipLevels=1,.ArraySize=1,
        .Format=DXGI_FORMAT_R16G16B16A16_FLOAT,.SampleDesc.Count=1,.BindFlags=D3D11_BIND_SHADER_RESOURCE};
    if(skyOnly) desc.BindFlags |= D3D11_BIND_UNORDERED_ACCESS;
    for(int i=0;i<(skyOnly ? 1 : 2) && SUCCEEDED(hr);i++){
        hr=ID3D11Device_CreateTexture2D(dev,&desc,NULL,&eyes[i]);
        if(SUCCEEDED(hr)) hr=ID3D11Device_CreateShaderResourceView(dev,(ID3D11Resource*)eyes[i],NULL,&previous[i]);
    }
    desc.BindFlags=D3D11_BIND_UNORDERED_ACCESS;
    if(!skyOnly && SUCCEEDED(hr)) hr=ID3D11Device_CreateTexture2D(dev,&desc,NULL,&scratch);
    if(SUCCEEDED(hr)) hr=ID3D11Device_CreateUnorderedAccessView(dev,(ID3D11Resource*)(skyOnly ? eyes[0] : scratch),NULL,&next);
    ID3D11Device_Release(dev);
    if(FAILED(hr)) close_history();
    else singleSky=skyOnly;
    return hr;
}
API HRESULT history_init(ID3D11Texture2D *mask) {return init_history(mask,0);}
API HRESULT shared_grid_init(ID3D11Texture2D *mask) {
    if(!mask || fine || packedSize.Width!=fullSize.Width || packedSize.Height!=fullSize.Height)
        return E_INVALIDARG;
    return init_history(mask,1);
}
// The fixed-size trial keeps these views alive until all queued frames drain.
// Never swap the live depth resource on the main thread while rendering.
API int direct_dispatches(void) {return InterlockedCompareExchange(&directCalls,0,0);}
API HRESULT view_depth(ID3D11Texture2D *texture, ID3D11ShaderResourceView **view) {
    if (!texture || !view || !ctx) return E_INVALIDARG;
    D3D11_TEXTURE2D_DESC desc;
    ID3D11Texture2D_GetDesc(texture,&desc);
    if (desc.Width!=sceneSize.Width || desc.Height!=sceneSize.Height || desc.ArraySize!=1 ||
        desc.SampleDesc.Count!=1 || !(desc.BindFlags&D3D11_BIND_SHADER_RESOURCE))
        return E_INVALIDARG;
    D3D11_SHADER_RESOURCE_VIEW_DESC info={.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D};
    info.Texture2D.MipLevels=1;
    if(desc.Format==DXGI_FORMAT_R32G8X24_TYPELESS) info.Format=DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;
    else if(desc.Format==DXGI_FORMAT_R32_TYPELESS || desc.Format==DXGI_FORMAT_R32_FLOAT)
        info.Format=DXGI_FORMAT_R32_FLOAT;
    else return DXGI_ERROR_UNSUPPORTED;
    ID3D11Device *dev=NULL;
    ID3D11Texture2D_GetDevice(texture,&dev);
    HRESULT hr=ID3D11Device_CreateShaderResourceView(dev,(ID3D11Resource*)texture,&info,view);
    ID3D11Device_Release(dev);
    return hr;
}
API void release_depth(ID3D11ShaderResourceView *view) {DROP(ID3D11ShaderResourceView,view);}
typedef struct { Projection pose; ID3D11ShaderResourceView *depth; LONG64 generation; } Command;
API void *new_pose(const Projection *p,ID3D11ShaderResourceView *depth) {
    if (!p) return NULL;
    Command *copy=HeapAlloc(GetProcessHeap(),0,sizeof(*copy));
    if (!copy) return NULL;
    AcquireSRWLockShared(&resources);
    if (!ctx || !uniforms) {
        ReleaseSRWLockShared(&resources);
        HeapFree(GetProcessHeap(),0,copy);
        return NULL;
    }
    if (depth) ID3D11ShaderResourceView_AddRef(depth);
    *copy=(Command){*p,depth,generation};
    ReleaseSRWLockShared(&resources);
    return copy;
}
static void WINAPI reproject(int eye,void *data) {
    Command *command=data;
    if (!command) return;
    AcquireSRWLockShared(&resources);
    if (command->generation==generation && ctx && uniforms && (eye==0 || eye==1 || (eye==2 && traceDepth))) {
        ID3D11Buffer *prior=NULL;
        ID3D11ShaderResourceView *srv=NULL;
        ID3D11UnorderedAccessView *uav=NULL;
        ID3D11DeviceContext_CSGetConstantBuffers(ctx,0,1,&prior);
        ID3D11DeviceContext_CSGetShaderResources(ctx,2,1,&srv);
        ID3D11DeviceContext_CSGetUnorderedAccessViews(ctx,1,1,&uav);
        // Bind the sky resource for writing on the left, reading on the right.
        // Phase.w is unused on the native High grid.
        ID3D11ShaderResourceView *priorEye=singleSky ? NULL : previous[eye&1];
        ID3D11ShaderResourceView *sky=(singleSky && eye==0) ? NULL : (fine ? fine : previous[0]);
        ID3D11UnorderedAccessView *save=(singleSky && eye!=0) ? NULL : next;
        if(singleSky) ((Command*)data)->pose.data[19]=(eye==0 ? -1.f : -2.f);
        ID3D11DeviceContext_UpdateSubresource(ctx,(ID3D11Resource*)uniforms,0,NULL,data,0,0);
        ID3D11DeviceContext_CSSetConstantBuffers(ctx,0,1,&uniforms);
        ID3D11DeviceContext_CSSetShaderResources(ctx,2,1,&priorEye);
        ID3D11DeviceContext_CSSetUnorderedAccessViews(ctx,1,1,&save,NULL);
        ID3D11ShaderResourceView *left=NULL;
        ID3D11UnorderedAccessView *mask=NULL;
        ID3D11DeviceContext_CSGetShaderResources(ctx,3,1,&left);
        ID3D11DeviceContext_CSGetUnorderedAccessViews(ctx,2,1,&mask);
        ID3D11DeviceContext_CSSetShaderResources(ctx,3,1,&sky);
        ID3D11DeviceContext_CSSetUnorderedAccessViews(ctx,2,1,&traceDepth,NULL);
        ID3D11ShaderResourceView *staged=inputs[1];
        if(command->depth) {
            inputs[1]=command->depth;
            InterlockedIncrement(&directCalls);
        }
        dispatch(eye==2);
        inputs[1]=staged;
        ID3D11DeviceContext_CSSetUnorderedAccessViews(ctx,2,1,&mask,NULL);
        ID3D11DeviceContext_CSSetShaderResources(ctx,3,1,&left);
        DROP(ID3D11UnorderedAccessView,mask);
        DROP(ID3D11ShaderResourceView,left);
        ID3D11DeviceContext_CSSetUnorderedAccessViews(ctx,1,1,&uav,NULL);
        ID3D11DeviceContext_CSSetShaderResources(ctx,2,1,&srv);
        ID3D11DeviceContext_CSSetConstantBuffers(ctx,0,1,&prior);
        if(!singleSky && eye!=2 && (!fine || command->pose.data[11]==0)) ID3D11DeviceContext_CopyResource(ctx,(ID3D11Resource*)eyes[eye],(ID3D11Resource*)scratch);
        DROP(ID3D11Buffer,prior);
        DROP(ID3D11ShaderResourceView,srv);
        DROP(ID3D11UnorderedAccessView,uav);
    }
    ReleaseSRWLockShared(&resources);
    DROP(ID3D11ShaderResourceView,command->depth);
    HeapFree(GetProcessHeap(),0,command);
}
API void *history_callback(void) {return (void*)reproject;}
#endif

// Sparse whole-graph measurements. Read only on the render thread after
// the timed window and a GPU readback fence. No polling during the sweep.
#define MAX_SAMPLES 128
#define MAX_MARKS 160
typedef struct {
    ID3D11Query *frequency, *stamp[MAX_MARKS];
    ID3D11Query *pipeline[2];
    D3D11_QUERY_DATA_PIPELINE_STATISTICS stats[2];
    UINT count, active, done;
    int state;
    double us[MAX_MARKS];
} Timing;
static Timing timing[MAX_SAMPLES];
// Optional D3D11 markers for Nsight under DXVK. Each label is registered
// once, before the render thread receives its index through the command buffer.
static ID3DUserDefinedAnnotation *labels;
static WCHAR labelText[256][128];
static void WINAPI annotate_pass(int id) {
    if (!labels) return;
    if (id==0) ID3DUserDefinedAnnotation_EndEvent(labels);
    else if (id>0 && id<256) ID3DUserDefinedAnnotation_BeginEvent(labels,labelText[id]);
}
API void *annotation_callback(void) {
    static const GUID iid={0xb2daad8b,0x03d4,0x4dbf,{0x95,0xeb,0x32,0xab,0x4b,0x63,0xd0,0xab}};
    if (!ctx || FAILED(ID3D11DeviceContext_QueryInterface(ctx,&iid,(void**)&labels))) return NULL;
    return (void*)annotate_pass;
}
API void annotation_name(int id, const WCHAR *name) {
    if (id>0 && id<256) lstrcpynW(labelText[id],name,128);
}
API void free_timers(void) {
    DROP(ID3DUserDefinedAnnotation,labels);
    for(int i=0;i<MAX_SAMPLES;i++) {
        for(int j=0;j<2;j++) DROP(ID3D11Query,timing[i].pipeline[j]);
        DROP(ID3D11Query,timing[i].frequency);
        for(int j=0;j<MAX_MARKS;j++) DROP(ID3D11Query,timing[i].stamp[j]);
    }
    memset(timing,0,sizeof(timing));
#ifdef NOVR_TIMERS_ONLY
    DROP(ID3D11DeviceContext,ctx);
#endif
}
API HRESULT create_timers(int stats) {
    if(!ctx || timing[0].frequency) return E_INVALIDARG;
    ID3D11Device *dev=NULL;
    ID3D11DeviceContext_GetDevice(ctx,&dev);
    HRESULT hr=S_OK;
    for(int i=0;i<MAX_SAMPLES && SUCCEEDED(hr);i++) {
        D3D11_QUERY_DESC d={.Query=D3D11_QUERY_TIMESTAMP_DISJOINT};
        hr=ID3D11Device_CreateQuery(dev,&d,&timing[i].frequency);
        d.Query=D3D11_QUERY_PIPELINE_STATISTICS;
        for(int j=0;stats && j<2 && SUCCEEDED(hr);j++)
            hr=ID3D11Device_CreateQuery(dev,&d,&timing[i].pipeline[j]);
        d.Query=D3D11_QUERY_TIMESTAMP;
        for(int j=0;j<MAX_MARKS && SUCCEEDED(hr);j++)
            hr=ID3D11Device_CreateQuery(dev,&d,&timing[i].stamp[j]);
    }
    ID3D11Device_Release(dev);
    if(FAILED(hr)) free_timers();
    return hr;
}
#ifdef NOVR_TIMERS_ONLY
// Borrow a Unity-owned texture solely to acquire the D3D11 device.
API HRESULT create_stock_timers(ID3D11Texture2D *texture) {
    if (!texture || ctx) return E_INVALIDARG;
    ID3D11Device *device=NULL;
    ID3D11Texture2D_GetDevice(texture,&device);
    ID3D11Device_GetImmediateContext(device,&ctx);
    ID3D11Device_Release(device);
    return create_timers(0);
}
#endif
static void WINAPI timestamp(int code) {
    if (!ctx || !timing[0].frequency) return;
    if(code==0x10000) {
        for(int i=0;i<MAX_SAMPLES;i++){
            Timing *t=&timing[i];
            if(t->state!=2) continue;
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT d;
            if(ID3D11DeviceContext_GetData(ctx,(ID3D11Asynchronous*)t->frequency,&d,sizeof(d),0)!=S_OK ||
               d.Disjoint || !d.Frequency) { t->state=-2; continue; }
            if(t->pipeline[0]) {
                if(t->done!=3 || t->active) {t->state=-6;continue;}
                for(int j=0;j<2;j++)
                    if(ID3D11DeviceContext_GetData(ctx,(ID3D11Asynchronous*)t->pipeline[j],
                        &t->stats[j],sizeof(t->stats[j]),0)!=S_OK) t->state=-7;
                if(t->state<0) continue;
            }
            UINT64 start=0,last=0;
            t->state=3;
            for(UINT k=0;k<t->count;k++){
                UINT64 value=0;
                if(ID3D11DeviceContext_GetData(ctx,(ID3D11Asynchronous*)t->stamp[k],&value,sizeof(value),0)!=S_OK ||
                   value<last) {t->state=-3;break;}
                if(!k) start=value;
                t->us[k]=(value-start)*1000000.0/d.Frequency;
                last=value;
            }
        }
        return;
    }
    int i=code>>8, k=code&255;
    if(i<0 || i>=MAX_SAMPLES) return;
    Timing *t=&timing[i];
    if(k>=200 && k<204) {
        int eye=(k-200)/2;
        UINT bit=1u<<eye;
        if(t->state!=1 || !t->pipeline[eye] || (t->done&bit)) {t->state=-8;return;}
        if(!(k&1) && !t->active) {
            ID3D11DeviceContext_Begin(ctx,(ID3D11Asynchronous*)t->pipeline[eye]);
            t->active=bit;
        } else if((k&1) && t->active==bit) {
            ID3D11DeviceContext_End(ctx,(ID3D11Asynchronous*)t->pipeline[eye]);
            t->active=0;
            t->done|=bit;
        } else t->state=-9;
        return;
    }
    if(!k && t->state==0) {
        ID3D11DeviceContext_Begin(ctx,(ID3D11Asynchronous*)t->frequency);
        t->state=1;
    }
    if(k==255 && t->state==1) {
        ID3D11DeviceContext_End(ctx,(ID3D11Asynchronous*)t->frequency);
        t->state=2;
    } else if(t->state==1 && k<MAX_MARKS && k==t->count) {
        ID3D11DeviceContext_End(ctx,(ID3D11Asynchronous*)t->stamp[k]);
        t->count++;
    } else t->state=-1;
}
API void *timer_callback(void) {return (void*)timestamp;}
API int read_timers(int i,double *times) {
    if(i<0 || i>=MAX_SAMPLES) return -4;
    Timing *t=&timing[i];
    if(t->state!=3) return t->state<=0 ? t->state : -5;
    memcpy(times,t->us,t->count*sizeof(double));
    return t->count;
}

API int read_pipeline(int i,int eye,UINT64 *counts) {
    if(i<0 || i>=MAX_SAMPLES || eye<0 || eye>1 ||
        timing[i].state!=3 || timing[i].done!=3) return 0;
    D3D11_QUERY_DATA_PIPELINE_STATISTICS *s=&timing[i].stats[eye];
    counts[0]=s->IAPrimitives;
    counts[1]=s->VSInvocations;
    counts[2]=s->CInvocations;
    counts[3]=s->CPrimitives;
    counts[4]=s->PSInvocations;
    return 1;
}
