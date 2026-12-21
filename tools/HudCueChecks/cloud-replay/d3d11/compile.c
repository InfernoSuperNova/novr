// Build-time helper. Read NOVR's HLSL on stdin and emit a C initializer.
#define COBJMACROS
#include <windows.h>
#include <d3dcompiler.h>
#include <stdio.h>
#include <fcntl.h>
#include <io.h>

int main(void) {
    char source[65536];
    _setmode(_fileno(stdin),_O_BINARY);
    size_t len=fread(source,1,sizeof(source),stdin);
    if (!len || len==sizeof(source) || ferror(stdin)) return 1;
    ID3DBlob *code=NULL, *messages=NULL;
    HRESULT hr=D3DCompile(source,len,"Reconstruct.hlsl",NULL,NULL,"main","cs_5_0",
                          D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&code,&messages);
    if (messages) {
        fwrite(ID3D10Blob_GetBufferPointer(messages),1,ID3D10Blob_GetBufferSize(messages),stderr);
        ID3D10Blob_Release(messages);
    }
    if (FAILED(hr)) return 2;
    const unsigned char *bytes=ID3D10Blob_GetBufferPointer(code);
    for(size_t i=0;i<ID3D10Blob_GetBufferSize(code);i++)
        printf("0x%02x,%s",bytes[i],i%16==15?"\n":"");
    ID3D10Blob_Release(code);
    return fflush(stdout)!=0 || ferror(stdout);
}
