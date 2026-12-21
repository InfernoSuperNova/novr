// Standalone D3D11 regression for the captured 2480 cloud edge (frame 8, x98 y335).
// Exercise the actual DLL callbacks without Unity or a headset.
#define COBJMACROS
#include <windows.h>
#include <d3d11.h>
#include <stdio.h>
#include <stdint.h>
#include <string.h>

#define CHECK(call) do { HRESULT status=(call); if(FAILED(status)){ \
    fprintf(stderr,"line %d HRESULT %08lx\n",__LINE__,(unsigned long)status); return 2; } } while(0)
typedef ID3D11Texture2D Tex;
typedef void (WINAPI *Dispatch)(int, void*);
typedef HRESULT (*Prepare)(Tex*, Tex*, Tex*, int, Tex*);
typedef HRESULT (*Init)(Tex*);
typedef Dispatch (*GetCallback)(void);
typedef void *(*Pose)(const float*,ID3D11ShaderResourceView*);
typedef void (*Close)(void);
typedef int (*Count)(void);

int main(int argc, char **argv) {
    int restart=argc==3 && strcmp(argv[2],"--restart")==0;
    if(argc!=2 && !restart) return 2;
    HMODULE dll=LoadLibraryA(argv[1]);
    if(!dll) return 3;
    Prepare prepare=(Prepare)GetProcAddress(dll,"prepare_cloud");
    Init init=(Init)GetProcAddress(dll,"history_init");
    Init shared=(Init)GetProcAddress(dll,"shared_grid_init");
    GetCallback get=(GetCallback)GetProcAddress(dll,"history_callback");
    Pose pose=(Pose)GetProcAddress(dll,"new_pose");
    Close closeTrial=(Close)GetProcAddress(dll,"close_trial");
    Count count=(Count)GetProcAddress(dll,"dispatches");
    if(!prepare || !init || !get || !pose || !closeTrial || (restart && !count)) return 4;

    ID3D11Device *dev=NULL;
    ID3D11DeviceContext *ctx=NULL;
    CHECK(D3D11CreateDevice(NULL,D3D_DRIVER_TYPE_HARDWARE,NULL,0,NULL,0,D3D11_SDK_VERSION,&dev,NULL,&ctx));
    int errors=0;
    for(int mode=0;mode<=(shared!=NULL);mode++)
    for(int typed=0;typed<=1;typed++){
        D3D11_TEXTURE2D_DESC color={.Width=8,.Height=8,.MipLevels=1,.ArraySize=1,
            .Format=typed?DXGI_FORMAT_R16G16B16A16_FLOAT:DXGI_FORMAT_R16G16B16A16_TYPELESS,
            .SampleDesc.Count=1,.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS};
        D3D11_TEXTURE2D_DESC scene=color;
        scene.Width=scene.Height=32;
        scene.Format=typed?DXGI_FORMAT_R32_FLOAT:DXGI_FORMAT_R32_TYPELESS;
        Tex *input,*output,*depth,*mask,*read;
        CHECK(ID3D11Device_CreateTexture2D(dev,&color,NULL,&input));
        CHECK(ID3D11Device_CreateTexture2D(dev,&color,NULL,&output));
        CHECK(ID3D11Device_CreateTexture2D(dev,&scene,NULL,&depth));
        CHECK(ID3D11Device_CreateTexture2D(dev,&scene,NULL,&mask));
        color.Usage=D3D11_USAGE_STAGING;
        color.BindFlags=0;
        color.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        CHECK(ID3D11Device_CreateTexture2D(dev,&color,NULL,&read));
        CHECK(prepare(input,depth,output,1,NULL));
        CHECK((mode ? shared : init)(mask));
        Dispatch draw=get();
        float z[32*32]={0};
        uint16_t pixels[8*8*4]={0};
        // 0.409912109375 followed by clear, with a second pair over terrain.
        pixels[3]=pixels[11]=13967;
        pixels[0]=0x4000; // HDR red = 2
        float p[20]={0};
        p[12]=p[13]=p[14]=p[15]=.125f;
        ID3D11DeviceContext_UpdateSubresource(ctx,(ID3D11Resource*)depth,0,NULL,z,128,0);
        ID3D11DeviceContext_UpdateSubresource(ctx,(ID3D11Resource*)input,0,NULL,pixels,64,0);
        if (restart) {
            void *pending[3];
            for(int i=0;i<3;i++) if(!(pending[i]=pose(p,NULL))) return 5;
            closeTrial();
            CHECK(prepare(input,depth,output,1,NULL));
            CHECK((mode ? shared : init)(mask));
            for(int i=0;i<3;i++) draw(i,pending[i]);
            printf("Stale dispatches after restart: %d\n",count());
            if(count()!=0) errors++;
        }
        draw(0,pose(p,NULL));
        z[2*32+10]=.5f;
        memset(pixels,0,sizeof(pixels));
        pixels[11]=0x3800; // independent right eye at x2 = 0.5
        ID3D11DeviceContext_UpdateSubresource(ctx,(ID3D11Resource*)depth,0,NULL,z,128,0);
        ID3D11DeviceContext_UpdateSubresource(ctx,(ID3D11Resource*)input,0,NULL,pixels,64,0);
        p[3]=1; p[16]=1; p[17]=.41853333f;
        p[11]=-1; draw(2,pose(p,NULL));
        p[11]=1; draw(1,pose(p,NULL));
        if(restart && count()!=3) errors++;
        ID3D11DeviceContext_CopyResource(ctx,(ID3D11Resource*)read,(ID3D11Resource*)output);
        D3D11_MAPPED_SUBRESOURCE data;
        CHECK(ID3D11DeviceContext_Map(ctx,(ID3D11Resource*)read,0,D3D11_MAP_READ,0,&data));
        uint16_t *row=data.pData;
        printf("%s %s red=%u alpha=%u protected=%u\n",mode?"single-sky":"history",typed?"float":"typeless",row[0],row[3],row[11]);
        // Allow one half step for conversion on write.
        if(abs((int)row[0]-0x3ca7)>1 || abs((int)row[3]-0x33a1)>1 || row[11]!=0x3800) errors++;
        ID3D11DeviceContext_Unmap(ctx,(ID3D11Resource*)read,0);
        closeTrial();
        ID3D11Texture2D_Release(input); ID3D11Texture2D_Release(output);
        ID3D11Texture2D_Release(depth); ID3D11Texture2D_Release(mask); ID3D11Texture2D_Release(read);
    }
    ID3D11DeviceContext_Release(ctx);
    ID3D11Device_Release(dev);
    FreeLibrary(dll);
    return errors ? 1 : 0;
}
